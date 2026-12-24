// Native Rust port of tools/agent-docs.mjs and project management commands in tools/cli/project-cmd.mjs:
//   agents, install, sync, uninstall, import.
// Preserves @AGENTS.md / @CLAUDE.md deduplication, .git/info/exclude hiding,
// unitylab.cmd / unitylab launchers (preferring native unitylab.exe), atomic bridge deployment,
// and non-interactive CI mode (--non-interactive / UNITYLAB_NONINTERACTIVE=1).

use std::collections::HashSet;
use std::env;
use std::fs;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::thread;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use crate::bridge::{call_once, probe_status, random_hex};
use crate::bridge_wait::call_with_retry;
use crate::json::{parse_json, JsonValue};
use crate::native_cmds::{
    norm_display, print_json_pretty, resolve_project_fast, utc_iso_now, NativeOutcome,
};
use crate::{is_unity_proj, lexical_resolve, ParsedArgs};

const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const AGENT_DOC_FILES: [&str; 2] = ["AGENTS.md", "CLAUDE.md"];
pub const LAUNCHERS: [&str; 2] = ["unitylab.cmd", "unitylab"];
const END_MARK: &str = "<!-- UnityLab:end -->";
const GIT_MARK: &str = "# UnityLab (cục bộ)";
const OLD_GIT_MARK: &str = "# psd-ui-bridge (cục bộ)";
const NOT_COPIED: [&str; 2] = ["package.json", "package.json.meta"];

fn begin_mark(rel: &str) -> String {
    format!("<!-- UnityLab:begin {rel} -->")
}

pub fn real_path(p: &Path) -> PathBuf {
    match fs::canonicalize(p) {
        Ok(c) => {
            let s = c.to_string_lossy();
            if let Some(stripped) = s.strip_prefix(r"\\?\UNC\") {
                PathBuf::from(format!(r"\\{stripped}"))
            } else if let Some(stripped) = s.strip_prefix(r"\\?\") {
                PathBuf::from(stripped)
            } else {
                c
            }
        }
        Err(_) => lexical_resolve(p, "."),
    }
}

fn rel_slash(base: &Path, target: &Path) -> Option<String> {
    let b = norm_display(&real_path(base)).replace('\\', "/");
    let t = norm_display(&real_path(target)).replace('\\', "/");
    let bl = b.to_ascii_lowercase();
    let tl = t.to_ascii_lowercase();
    if tl == bl {
        return Some(".".to_string());
    }
    let pref = format!("{bl}/");
    if tl.starts_with(&pref) {
        return Some(t[b.len() + 1..].to_string());
    }
    None
}

pub fn git_info(project: &Path) -> Option<(PathBuf, PathBuf)> {
    let out = Command::new("git")
        .args([
            "-C",
            &project.to_string_lossy(),
            "rev-parse",
            "--show-toplevel",
            "--git-common-dir",
        ])
        .creation_flags(CREATE_NO_WINDOW)
        .output()
        .ok()?;
    if !out.status.success() {
        return None;
    }
    let txt = String::from_utf8_lossy(&out.stdout);
    let mut lines = txt.lines().map(|l| l.trim()).filter(|l| !l.is_empty());
    let top = lines.next()?;
    let common = lines.next()?;
    let top_p = real_path(Path::new(top));
    let common_p = real_path(&lexical_resolve(project, common));
    Some((top_p, common_p))
}

pub fn doc_root(project: &Path) -> PathBuf {
    let proj = real_path(project);
    if let Some((top, _)) = git_info(&proj) {
        if rel_slash(&top, &proj).is_some() {
            return top;
        }
    }
    proj
}

pub fn agent_block(rel: &str) -> String {
    let dir = if rel == "." {
        String::new()
    } else {
        format!("{rel}/")
    };
    let ps = format!("& \".\\{}\"", format!("{dir}unitylab.cmd").replace('/', "\\"));
    let sh = format!("./{dir}unitylab");
    let proj_hdr = if rel == "." {
        String::new()
    } else {
        format!(" (project `{rel}`)")
    };
    [
        begin_mark(rel),
        format!("## Unity Editor: use UnityLab{proj_hdr}"),
        String::new(),
        "This Unity project has UnityLab installed. Use it for all Unity Editor work: compile (hot patch, ~0.1–0.5 s), run C# in the Editor (`eval`),".into(),
        "Play / tap / screenshot checks (`scenario`), tests, and scene / prefab / UI edits (`tree`, `get`, `set`, `edit`). Do not edit `.unity` / `.prefab`".into(),
        "YAML by hand, and do not open Unity yourself: UnityLab starts a headless Editor when needed (auto-closes when idle; run `down` before external Unity batch builds), or uses the one already open.".into(),
        String::new(),
        format!("- Run from the repository root: PowerShell `{ps} <command> [--options]`, bash `{sh} <command> [--options]`."),
        "  The launcher is created on each machine by `unitylab install`; if it is missing, UnityLab is not installed on this machine.".into(),
        "- Start with `overview` (project map, ~3 KB, no Unity needed). Syntax: `help`, `help <command>` (e.g. `help scenario`, `help edit`).".into(),
        "- Loop: edit `.cs` -> verify directly with ONE `scenario` (play / wait / assert / eval / shot) or `test` — both auto-compile changed code (call `compile` directly only to check errors mid-edit or hot-patch live Play).".into(),
        "- Live Play editing (for bugs/UI that only appear while playing): keep Play open (`scenario --keep-playing`; failed `scenario` keeps Play open by default) -> inspect/edit runtime objects with `tree`/`get`/`set`/`edit`/`ui`/`eval`, hot-patch `.cs` in place via `compile` or `scenario --from N` without stopping Play, and hot-sync shaders/prefabs/Spine with `reload assets|spine` (use `compile --restart-play` only when a full compile is required).".into(),
        "- UI & Visual debugging: `ui` (semantic UI tree + `#id`), `hit` (raycast/collision debugger), `shot --annotate` (Set-of-Mark `#id` boxes), `shot --mode focus|prefab|sceneview` (`--max-dim`, `--format jpg`, `--strip` filmstrip), `spatial` (`frustum`, `navmesh`, `lighting`, `render`, `vram`, `all`).".into(),
        "- Code, Verification & Authoring: `code` (Roslyn `sym`, `xref`, `map`, `impact`, `audit`), `verify` (`sanity`, `leaks`, `preflight` player build check, `fuzz`, `ui_sweep`), `recorder` (FlightRecorder crash ring-buffer), and `edit` authoring ops (`savePrefab`, `createPrefabVariant`, `sliceSprite`, `editSpriteAtlas`, `editAnimator`, `editClip`, `editTilemap`, `setImport`).".into(),
        "- Inspection & Settings: `probe` (one-call state bundle), `get --live` / `--import` / `--overrides`, `spy` (UnityEvent & C# delegates), `settings`, `editor`, `check`, `refs`, `watch`, `trace`, `profile`.".into(),
        "- `Assets/UnityLab` is the tool, not the game: do not read, edit or search it.".into(),
        "- If MCP tools named `unity_*` are available, they are the same UnityLab (detailed guides in `unity://help/*` resources); use either.".into(),
        END_MARK.into(),
    ]
    .join("\n")
}

pub fn set_block(text: &str, rel: &str, block: Option<&str>) -> String {
    let crlf = text.contains("\r\n");
    let t = text.replace("\r\n", "\n");
    let b = begin_mark(rel);
    let out = if let Some(i) = t.find(&b) {
        let end = t[i..]
            .find(END_MARK)
            .map(|rel_j| i + rel_j + END_MARK.len())
            .unwrap_or(i + b.len());
        let before = &t[..i];
        let after = &t[end..];
        if let Some(blk) = block {
            format!("{before}{blk}{after}")
        } else {
            let b_trim = before.trim_end_matches('\n');
            let a_trim = after.trim_start_matches('\n');
            let merged = if after.trim().is_empty() {
                format!("{b_trim}\n")
            } else if b_trim.is_empty() {
                a_trim.to_string()
            } else {
                format!("{b_trim}\n\n{a_trim}")
            };
            merged.trim_start_matches('\n').to_string()
        }
    } else if let Some(blk) = block {
        if t.trim().is_empty() {
            format!("{blk}\n")
        } else {
            format!("{}\n\n{blk}\n", t.trim_end_matches('\n'))
        }
    } else {
        t
    };
    if crlf {
        out.replace('\n', "\r\n")
    } else {
        out
    }
}

pub fn imports_agent_doc(text: &str, target_name: &str) -> bool {
    if text.is_empty() || target_name.is_empty() {
        return false;
    }
    let target_low = target_name.to_ascii_lowercase();
    let mut in_fence = false;
    let mut fence_char = '\0';
    for raw_line in text.replace("\r\n", "\n").split('\n') {
        let trimmed = raw_line.trim_start();
        if trimmed.starts_with("```") || trimmed.starts_with("~~~") {
            let fc = trimmed.chars().next().unwrap_or('`');
            if !in_fence {
                in_fence = true;
                fence_char = fc;
            } else if fc == fence_char {
                in_fence = false;
                fence_char = '\0';
            }
            continue;
        }
        if !in_fence {
            let t = raw_line.trim();
            if let Some(rest) = t.strip_prefix('@') {
                let norm = rest
                    .strip_prefix("./")
                    .or_else(|| rest.strip_prefix(".\\"))
                    .unwrap_or(rest);
                if norm.eq_ignore_ascii_case(&target_low) {
                    return true;
                }
            }
        }
    }
    false
}

pub fn is_unitylab_launcher(text: &str) -> bool {
    text.lines()
        .take(3)
        .any(|l| l.starts_with("rem UnityLab launcher") || l.starts_with("# UnityLab launcher"))
}

fn launcher_text(name: &str, root: &Path) -> String {
    let exe_path = root.join("tools").join("unitylab.exe");
    let cli_path = root.join("tools").join("unitylab.mjs");
    let bundled_node = root.join("node").join("node.exe");
    let use_exe = exe_path.is_file();
    if name.ends_with(".cmd") {
        let invoke = if use_exe {
            format!("\"{}\" %*", exe_path.to_string_lossy().replace('/', "\\"))
        } else if bundled_node.is_file() {
            format!(
                "\"{}\" \"{}\" %*",
                bundled_node.to_string_lossy().replace('/', "\\"),
                cli_path.to_string_lossy().replace('/', "\\")
            )
        } else {
            format!(
                "node \"{}\" %*",
                cli_path.to_string_lossy().replace('/', "\\")
            )
        };
        [
            "@echo off",
            "rem UnityLab launcher (written by `unitylab install` on this machine; not committed). Runs UnityLab for the Unity project in this folder.",
            "setlocal",
            "set \"UNITY_PROJECT=%~dp0.\"",
            &invoke,
            "",
        ]
        .join("\r\n")
    } else {
        let invoke = if use_exe {
            format!(
                "UNITY_PROJECT=\"$here\" exec \"{}\" \"$@\"",
                norm_display(&exe_path).replace('\\', "/")
            )
        } else if bundled_node.is_file() {
            format!(
                "UNITY_PROJECT=\"$here\" exec \"{}\" \"{}\" \"$@\"",
                norm_display(&bundled_node).replace('\\', "/"),
                norm_display(&cli_path).replace('\\', "/")
            )
        } else {
            format!(
                "UNITY_PROJECT=\"$here\" exec node \"{}\" \"$@\"",
                norm_display(&cli_path).replace('\\', "/")
            )
        };
        [
            "#!/bin/sh",
            "# UnityLab launcher (written by `unitylab install` on this machine; not committed). Runs UnityLab for the Unity project in this folder.",
            "here=$(cd \"$(dirname \"$0\")\" && (pwd -W 2>/dev/null || pwd))",
            "# Windows caps a command line at 32767 characters (\"Argument list too long\" for a long --steps / eval): pass long arguments in a file",
            "n=0; for a in \"$@\"; do n=$((n + ${#a} + 3)); done",
            "if [ \"$n\" -gt 24000 ]; then",
            "  f=\"${TMPDIR:-/tmp}/unitylab-argv-$$\"",
            "  printf '%s\\0' \"$@\" > \"$f\" && set -- --argv-file \"$(cygpath -w \"$f\" 2>/dev/null || echo \"$f\")\"",
            "fi",
            &invoke,
            "",
        ]
        .join("\n")
    }
}

fn state_path(project: &Path) -> PathBuf {
    project.join("Library").join("UnityLab").join("agent-docs.json")
}

fn read_agent_state(project: &Path) -> Option<JsonValue> {
    let raw = fs::read_to_string(state_path(project)).ok()?;
    let v = parse_json(&raw).ok()?;
    let p_in = v.get_str("project")?;
    if norm_display(&real_path(Path::new(p_in))).eq_ignore_ascii_case(&norm_display(&real_path(project))) {
        Some(v)
    } else {
        None
    }
}

pub struct AgentDocsResult {
    pub root: PathBuf,
    pub changed: Vec<String>,
    pub deduped: Vec<String>,
    pub launchers: Vec<String>,
}

pub fn write_agent_docs(
    project: &Path,
    tools_root: &Path,
    refresh_only: bool,
) -> Result<Option<AgentDocsResult>, String> {
    let proj = real_path(project);
    let droot = doc_root(&proj);
    let rel = rel_slash(&droot, &proj).unwrap_or_else(|| ".".to_string());
    let st = read_agent_state(&proj);
    if refresh_only && st.is_none() {
        return Ok(None);
    }
    let mut created: HashSet<String> = st
        .as_ref()
        .and_then(|s| s.get("created"))
        .and_then(|v| v.as_array())
        .map(|a| a.iter().filter_map(|x| x.as_str().map(|s| s.to_string())).collect())
        .unwrap_or_default();
    let mut changed = Vec::new();
    let mut deduped = Vec::new();
    let mut launchers_rel = Vec::new();

    for name in LAUNCHERS {
        let f = proj.join(name);
        let rel_f = if rel == "." {
            name.to_string()
        } else {
            format!("{rel}/{name}")
        };
        launchers_rel.push(rel_f.clone());
        let want = launcher_text(name, tools_root);
        let have = fs::read_to_string(&f).ok();
        if let Some(ref h) = have {
            if !is_unitylab_launcher(h) {
                continue;
            }
        }
        if have.as_deref() != Some(want.as_str()) {
            fs::write(&f, &want).map_err(|e| format!("cannot write {}: {e}", f.display()))?;
            changed.push(rel_f);
        }
    }

    let agents_p = droot.join("AGENTS.md");
    let claude_p = droot.join("CLAUDE.md");
    let agents_exists = agents_p.is_file();
    let claude_exists = claude_p.is_file();
    let agents_txt = if agents_exists {
        fs::read_to_string(&agents_p).unwrap_or_default()
    } else {
        String::new()
    };
    let claude_txt = if claude_exists {
        fs::read_to_string(&claude_p).unwrap_or_default()
    } else {
        String::new()
    };
    let same_doc = agents_exists
        && claude_exists
        && norm_display(&real_path(&agents_p)).eq_ignore_ascii_case(&norm_display(&real_path(&claude_p)));
    let claude_imports_agents =
        claude_exists && (same_doc || imports_agent_doc(&claude_txt, "AGENTS.md"));
    let agents_imports_claude =
        !claude_imports_agents && agents_exists && imports_agent_doc(&agents_txt, "CLAUDE.md");

    let block = agent_block(&rel);
    let bmark = begin_mark(&rel);
    for name in AGENT_DOC_FILES {
        let f = droot.join(name);
        let exists = f.is_file();
        let have = if exists {
            fs::read_to_string(&f).unwrap_or_default()
        } else {
            String::new()
        };
        let redundant =
            (name == "CLAUDE.md" && claude_imports_agents) || (name == "AGENTS.md" && agents_imports_claude);
        if redundant {
            deduped.push(name.to_string());
            if !same_doc && have.contains(&bmark) {
                let cleaned = set_block(&have, &rel, None);
                if cleaned != have {
                    let _ = fs::write(&f, cleaned);
                    changed.push(format!("{name} (deduped)"));
                }
            }
            continue;
        }
        if refresh_only && (!exists || !have.contains(&bmark)) {
            continue;
        }
        let want = set_block(&have, &rel, Some(&block));
        if want != have {
            fs::write(&f, &want).map_err(|e| format!("cannot write {}: {e}", f.display()))?;
            changed.push(name.to_string());
        }
        if !exists {
            created.insert(name.to_string());
        }
    }

    let mut created_vec: Vec<JsonValue> = created.into_iter().map(JsonValue::Str).collect();
    created_vec.sort_by(|a, b| a.as_str().cmp(&b.as_str()));
    let state = JsonValue::obj(vec![
        ("project", JsonValue::Str(norm_display(&proj))),
        ("root", JsonValue::Str(norm_display(&droot))),
        ("rel", JsonValue::Str(rel)),
        ("created", JsonValue::Array(created_vec)),
        ("at", JsonValue::Str(utc_iso_now())),
    ]);
    let sp = state_path(&proj);
    if let Some(p) = sp.parent() {
        let _ = fs::create_dir_all(p);
    }
    let _ = fs::write(&sp, format!("{}\n", state.to_pretty_string()));

    Ok(Some(AgentDocsResult {
        root: droot,
        changed,
        deduped,
        launchers: launchers_rel,
    }))
}

pub fn remove_agent_docs(project: &Path) -> Vec<String> {
    let proj = real_path(project);
    let st = read_agent_state(&proj);
    let created: HashSet<String> = st
        .as_ref()
        .and_then(|s| s.get("created"))
        .and_then(|v| v.as_array())
        .map(|a| a.iter().filter_map(|x| x.as_str().map(|s| s.to_string())).collect())
        .unwrap_or_default();
    let droot = doc_root(&proj);
    let rel = rel_slash(&droot, &proj).unwrap_or_else(|| ".".to_string());
    let bmark = begin_mark(&rel);
    let mut removed = Vec::new();
    for name in AGENT_DOC_FILES {
        let f = droot.join(name);
        let Ok(have) = fs::read_to_string(&f) else {
            continue;
        };
        if !have.contains(&bmark) {
            continue;
        }
        let want = set_block(&have, &rel, None);
        if want.trim().is_empty() && created.contains(name) {
            let _ = fs::remove_file(&f);
            removed.push(format!("{name} (deleted)"));
        } else {
            let _ = fs::write(&f, want);
            removed.push(name.to_string());
        }
    }
    for name in LAUNCHERS {
        let f = proj.join(name);
        if let Ok(have) = fs::read_to_string(&f) {
            if is_unitylab_launcher(&have) {
                let _ = fs::remove_file(&f);
                removed.push(name.to_string());
            }
        }
    }
    let _ = fs::remove_file(state_path(&proj));
    removed
}

fn exclude_lines(project: &Path, top: &Path) -> Vec<String> {
    let base = rel_slash(top, project).unwrap_or_else(|| ".".to_string());
    let mk = |sub: &str| -> String {
        if base == "." {
            format!("/{sub}")
        } else {
            format!("/{base}/{sub}")
        }
    };
    vec![
        format!("{}/", mk("Assets/UnityLab")),
        format!("{}.meta", mk("Assets/UnityLab")),
        format!("{}/", mk("Temp/UnityLab")),
        mk("unitylab.cmd"),
        mk("unitylab"),
    ]
}

pub fn git_hide(project: &Path, only_launchers: bool) -> &'static str {
    let Some((top, common)) = git_info(project) else {
        return "not a git repo";
    };
    let file = common.join("info").join("exclude");
    let mut text = fs::read_to_string(&file).unwrap_or_default();
    let have: HashSet<String> = text.lines().map(|l| l.to_string()).collect();
    let want = exclude_lines(project, &top);
    let slice = if only_launchers {
        &want[want.len().saturating_sub(LAUNCHERS.len())..]
    } else {
        &want[..]
    };
    let add: Vec<&String> = slice.iter().filter(|l| !have.contains(*l)).collect();
    if !add.is_empty() {
        if let Some(p) = file.parent() {
            let _ = fs::create_dir_all(p);
        }
        if !text.is_empty() && !text.ends_with('\n') {
            text.push('\n');
        }
        text.push_str(GIT_MARK);
        text.push('\n');
        for l in add {
            text.push_str(l);
            text.push('\n');
        }
        let _ = fs::write(&file, text);
    }
    "hidden from git (.git/info/exclude)"
}

pub fn git_unhide(project: &Path) {
    let Some((top, common)) = git_info(project) else {
        return;
    };
    let file = common.join("info").join("exclude");
    let Ok(text) = fs::read_to_string(&file) else {
        return;
    };
    let drop: HashSet<String> = exclude_lines(project, &top).into_iter().collect();
    let kept: Vec<&str> = text
        .lines()
        .filter(|l| !drop.contains(*l) && *l != OLD_GIT_MARK)
        .collect();
    let mut cleaned = Vec::with_capacity(kept.len());
    for (i, &line) in kept.iter().enumerate() {
        if line == GIT_MARK
            && (i + 1 >= kept.len() || kept[i + 1] == GIT_MARK || kept[i + 1].is_empty())
        {
            continue;
        }
        cleaned.push(line);
    }
    let _ = fs::write(&file, cleaned.join("\n"));
}

// ---------- Project scanning, bridge installation & deployment ----------

pub fn has_bridge_marker(dir: &Path) -> bool {
    dir.join("Editor").join("UnityLabVersion.cs").is_file()
        || dir.join("Editor").join("UnityLab.Editor.dll").is_file()
}

pub fn unity_version(project: &Path) -> String {
    let Ok(txt) = fs::read_to_string(project.join("ProjectSettings").join("ProjectVersion.txt"))
    else {
        return "unknown".to_string();
    };
    for line in txt.lines() {
        if let Some(rest) = line.trim_start().strip_prefix("m_EditorVersion:") {
            if let Some(tok) = rest.split_whitespace().next() {
                return tok.to_string();
            }
        }
    }
    "unknown".to_string()
}

pub fn unity_version_ok(ver: &str, min_major: i32, min_minor: i32) -> bool {
    let mut parts = ver.split('.');
    let maj = parts.next().and_then(|s| s.parse::<i32>().ok()).unwrap_or(0);
    let min = parts.next().and_then(|s| s.parse::<i32>().ok()).unwrap_or(0);
    maj > min_major || (maj == min_major && min >= min_minor)
}

fn find_projects_rec(dir: &Path, depth: usize, out: &mut Vec<PathBuf>) {
    if is_unity_proj(dir) {
        out.push(real_path(dir));
        return;
    }
    if depth == 0 {
        return;
    }
    let Ok(entries) = fs::read_dir(dir) else {
        return;
    };
    const SKIP: [&str; 12] = [
        "Library",
        "Temp",
        "Logs",
        "obj",
        "Build",
        "Builds",
        "node_modules",
        ".git",
        ".vs",
        ".idea",
        "UserSettings",
        "Packages",
    ];
    for e in entries.flatten() {
        let name = e.file_name().to_string_lossy().into_owned();
        if name.starts_with('.') || name.starts_with('$') || SKIP.contains(&name.as_str()) {
            continue;
        }
        if e.file_type().map(|t| t.is_dir()).unwrap_or(false) {
            find_projects_rec(&e.path(), depth - 1, out);
        }
    }
}

fn projects_from_args(parsed: &ParsedArgs, cwd: &Path) -> Result<Vec<PathBuf>, String> {
    if let Some(g) = parsed.get_str("game") {
        let p = lexical_resolve(cwd, g);
        if !is_unity_proj(&p) {
            return Err(format!(
                "{} is not a Unity project (missing ProjectSettings/ProjectVersion.txt or Assets/).",
                p.display()
            ));
        }
        return Ok(vec![p]);
    }
    if let Some(sc) = parsed.get_str("scan") {
        let mut out = Vec::new();
        find_projects_rec(&lexical_resolve(cwd, sc), 4, &mut out);
        return Ok(out);
    }
    Err("Need --game <project> or --scan <dir>.".into())
}

pub fn copy_dir_filtered(src: &Path, dst: &Path, is_root: bool) -> Result<(), String> {
    fs::create_dir_all(dst).map_err(|e| format!("mkdir {} failed: {e}", dst.display()))?;
    let entries = fs::read_dir(src).map_err(|e| format!("readdir {} failed: {e}", src.display()))?;
    for e in entries.flatten() {
        let name = e.file_name().to_string_lossy().into_owned();
        if is_root && NOT_COPIED.contains(&name.as_str()) {
            continue;
        }
        let sp = e.path();
        let dp = dst.join(&name);
        let ft = e.file_type().map_err(|err| format!("{err}"))?;
        if ft.is_dir() {
            copy_dir_filtered(&sp, &dp, false)?;
        } else if ft.is_file() {
            fs::copy(&sp, &dp).map_err(|err| format!("copy {} -> {} failed: {err}", sp.display(), dp.display()))?;
        }
    }
    Ok(())
}

fn prune_extra_files(src: &Path, dst: &Path) {
    let Ok(entries) = fs::read_dir(dst) else {
        return;
    };
    for e in entries.flatten() {
        let name = e.file_name();
        let sp = src.join(&name);
        let dp = e.path();
        if !sp.exists() {
            let _ = if dp.is_dir() {
                fs::remove_dir_all(&dp)
            } else {
                fs::remove_file(&dp)
            };
        } else if sp.is_dir() && dp.is_dir() {
            prune_extra_files(&sp, &dp);
        }
    }
}

pub fn place_copy(project: &Path, src: &Path) -> Result<(), String> {
    if !has_bridge_marker(src) {
        return Err(format!("{} has no Editor/UnityLabVersion.cs", src.display()));
    }
    let dest = project.join("Assets").join("UnityLab");
    let tmp_root = project.join("Temp").join("UnityLab");
    let ts = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis())
        .unwrap_or(0);
    let stamp = format!("{ts:x}-{}", random_hex(3));
    let staging = tmp_root.join(format!("new-{stamp}"));
    copy_dir_filtered(src, &staging, true)?;

    let mut moved: Option<PathBuf> = None;
    if dest.exists() {
        if !has_bridge_marker(&dest) {
            let _ = fs::remove_dir_all(&staging);
            return Err(format!("{} is not a bridge install, leaving it alone.", dest.display()));
        }
        let old_p = tmp_root.join(format!("old-{stamp}"));
        let mut renamed = false;
        for _ in 0..8 {
            if fs::rename(&dest, &old_p).is_ok() {
                renamed = true;
                break;
            }
            thread::sleep(Duration::from_millis(120));
        }
        if renamed {
            moved = Some(old_p);
        } else {
            copy_dir_filtered(&staging, &dest, false)?;
            prune_extra_files(&staging, &dest);
            let _ = fs::remove_dir_all(&staging);
            return Ok(());
        }
    }
    let mut swapped = false;
    for _ in 0..8 {
        if fs::rename(&staging, &dest).is_ok() {
            swapped = true;
            break;
        }
        thread::sleep(Duration::from_millis(120));
    }
    if !swapped {
        if let Err(e) = copy_dir_filtered(&staging, &dest, false) {
            if let Some(ref old_p) = moved {
                let _ = fs::remove_dir_all(&dest);
                let _ = fs::rename(old_p, &dest);
            }
            return Err(format!("could not put the new version in {}: {e}", dest.display()));
        }
        prune_extra_files(&staging, &dest);
    }
    if let Ok(entries) = fs::read_dir(&tmp_root) {
        for e in entries.flatten() {
            let n = e.file_name().to_string_lossy().into_owned();
            if n.starts_with("old-") || n.starts_with("new-") {
                let _ = fs::remove_dir_all(e.path());
            }
        }
    }
    Ok(())
}

pub fn source_for(root: &Path, channel: &str) -> Result<PathBuf, String> {
    let is_repo = root.join("unity-package").join("Editor").join("UnityLabVersion.cs").is_file();
    if !is_repo {
        let bundled = root.join("bridge");
        if bundled.is_dir() && has_bridge_marker(&bundled) {
            return Ok(bundled);
        }
        return Err(
            "Bridge files not found in this UnityLab installation. Import the UnityLab .unitypackage in Unity instead.".into(),
        );
    }
    if channel == "dev" {
        return Ok(root.join("unity-package"));
    }
    if let Some(pin) = channel.strip_prefix("pin:") {
        let p = root.join("releases").join(pin);
        if p.is_dir() {
            return Ok(p);
        }
        return Err(format!("release {pin} not found under releases/"));
    }
    let cur = root.join("current");
    if cur.exists() {
        return Ok(real_path(&cur));
    }
    Ok(root.join("unity-package"))
}

fn version_of_source(src: &Path, is_repo: bool) -> Option<String> {
    if is_repo {
        if let Some(name) = src.file_name().and_then(|n| n.to_str()) {
            if name.chars().next().map(|c| c.is_ascii_digit()).unwrap_or(false) {
                return Some(name.to_string());
            }
        }
    }
    if let Ok(raw) = fs::read_to_string(src.join("version.txt")) {
        let t = raw.trim();
        if !t.is_empty() {
            return Some(t.to_string());
        }
    }
    if let Ok(raw) = fs::read_to_string(src.join("Editor").join("UnityLabVersion.cs")) {
        if let Some(i) = raw.find("Version = \"") {
            let rest = &raw[i + 11..];
            if let Some(j) = rest.find('"') {
                return Some(rest[..j].to_string());
            }
        }
    }
    None
}

fn is_unity_lock_held_local(project: &Path) -> bool {
    let lock = project.join("Temp").join("UnityLockfile");
    if !lock.exists() {
        return false;
    }
    fs::OpenOptions::new().write(true).open(&lock).is_err()
}

pub fn update_installs_json(root: &Path, project: &Path, entry: Option<JsonValue>) {
    let file = root.join("state").join("installs.json");
    let mut cur = fs::read_to_string(&file)
        .ok()
        .and_then(|raw| parse_json(&raw).ok())
        .filter(|v| v.as_object().is_some())
        .unwrap_or_else(|| JsonValue::Object(Vec::new()));
    let key = norm_display(project);
    if let Some(val) = entry {
        cur.set(key, val);
    } else {
        cur.remove(&key);
    }
    if let Some(p) = file.parent() {
        let _ = fs::create_dir_all(p);
    }
    let _ = fs::write(&file, format!("{}\n", cur.to_pretty_string()));
}

fn deploy_project(
    project: &Path,
    src: &Path,
    want_version: Option<&str>,
    root: &Path,
) -> Result<(bool, bool, String), String> {
    place_copy(project, src)?;
    let _ = git_hide(project, false);
    // Write Library/UnityLab/tools.json
    let tools_json = JsonValue::obj(vec![
        ("root", JsonValue::Str(norm_display(root))),
        (
            "cli",
            JsonValue::Str(norm_display(&root.join("tools").join("unitylab.mjs"))),
        ),
        (
            "exe",
            JsonValue::Str(norm_display(&root.join("tools").join("unitylab.exe"))),
        ),
    ]);
    let tj_path = project.join("Library").join("UnityLab").join("tools.json");
    if let Some(p) = tj_path.parent() {
        let _ = fs::create_dir_all(p);
    }
    let _ = fs::write(&tj_path, format!("{}\n", tools_json.to_pretty_string()));
    let _ = write_agent_docs(project, root, true);

    // If Unity Editor is not open, we're done!
    if probe_status(project, 2500).is_none() {
        if !is_unity_lock_held_local(project) {
            return Ok((true, false, "copied; Editor is closed, will compile when opened".into()));
        }
        return Ok((
            false,
            true,
            "copied; the Editor did not answer, it compiles the new version when it answers".into(),
        ));
    }

    let _ = call_once(project, "refresh", "POST", None, 130_000);
    let t0 = Instant::now();
    while t0.elapsed() < Duration::from_secs(120) {
        if let Some(s) = probe_status(project, 5_000) {
            let busy = s.get_bool("isCompiling") == Some(true) || s.get_bool("isUpdating") == Some(true);
            if !busy {
                let cv = s.get_str("codeVersion").unwrap_or("?");
                if want_version.is_none() || want_version == Some(cv) {
                    return Ok((true, false, format!("Editor running {cv}")));
                }
                if s.get_bool("isPlaying") == Some(true) {
                    return Ok((
                        false,
                        true,
                        format!(
                            "in Play mode: Unity compiles {} when Play stops (the Editor runs {cv} until then)",
                            want_version.unwrap_or("")
                        ),
                    ));
                }
            }
        } else if !is_unity_lock_held_local(project) {
            return Ok((
                false,
                true,
                "the Editor closed while updating; it compiles the new version when opened".into(),
            ));
        }
        thread::sleep(Duration::from_millis(1200));
    }
    Ok((false, true, "timed out waiting for Editor refresh".into()))
}

// ---------- CLI Commands ----------

pub fn cmd_agents(parsed: &ParsedArgs, cwd: &Path, root: &Path) -> NativeOutcome {
    let projects = match projects_from_args(parsed, cwd) {
        Ok(p) => p,
        Err(e) => {
            eprintln!("✘ {e}");
            return NativeOutcome::Handled(1);
        }
    };
    let remove = parsed.has_bool("remove");
    let refresh_only = parsed.has_bool("refresh-only");
    for project in projects {
        if remove {
            let rm = remove_agent_docs(&project);
            println!(
                "✔ {}: {}",
                norm_display(&project),
                if rm.is_empty() {
                    "nothing to remove".to_string()
                } else {
                    format!("removed UnityLab from {}", rm.join(", "))
                }
            );
            continue;
        }
        let _ = git_hide(&project, true);
        let install_dir = project.join("Assets").join("UnityLab");
        let ign = install_dir.join(".ignore");
        if install_dir.is_dir() && !ign.exists() {
            let _ = fs::write(
                &ign,
                "# UnityLab: tool folder, not game code. Search tools that honor .ignore (ripgrep, fd) skip it.\n# Use the CLI help instead of reading these sources: unitylab help <command>\n*\n",
            );
        }
        match write_agent_docs(&project, root, refresh_only) {
            Ok(None) => {
                println!(
                    "· {}: agent instructions were never written here (refresh only), skipped",
                    norm_display(&project)
                );
            }
            Ok(Some(d)) => {
                let md: Vec<&String> = d.changed.iter().filter(|c| c.ends_with(".md")).collect();
                let md_note = if md.is_empty() {
                    "AGENTS.md / CLAUDE.md already up to date".to_string()
                } else {
                    format!(
                        "UnityLab section in {} at {}",
                        md.iter().map(|s| s.as_str()).collect::<Vec<_>>().join(", "),
                        norm_display(&d.root)
                    )
                };
                let dedup_note = if d.deduped.is_empty() {
                    String::new()
                } else {
                    format!(" (skipped {} — already imports doc)", d.deduped.join(", "))
                };
                println!(
                    "✔ {}\n    AI agents: {md_note}{dedup_note} · launcher {} (hidden from git)",
                    norm_display(&project),
                    d.launchers.join(", ")
                );
            }
            Err(e) => {
                eprintln!("✘ {}: {e}", norm_display(&project));
                return NativeOutcome::Handled(1);
            }
        }
    }
    NativeOutcome::Handled(0)
}

pub fn cmd_install(parsed: &ParsedArgs, cwd: &Path, root: &Path) -> NativeOutcome {
    if parsed.has_bool("non-interactive") || parsed.has_bool("no-prompt") {
        env::set_var("UNITYLAB_NONINTERACTIVE", "1");
    }
    let projects = match projects_from_args(parsed, cwd) {
        Ok(p) if !p.is_empty() => p,
        Ok(_) => {
            eprintln!("✘ No Unity project found.");
            return NativeOutcome::Handled(1);
        }
        Err(e) => {
            eprintln!("✘ {e}");
            return NativeOutcome::Handled(1);
        }
    };
    let channel = if parsed.has_bool("dev") {
        "dev".to_string()
    } else if let Some(pin) = parsed.get_str("pin") {
        format!("pin:{pin}")
    } else {
        "current".to_string()
    };
    let src = match source_for(root, &channel) {
        Ok(s) => s,
        Err(e) => {
            eprintln!("✘ {e}");
            return NativeOutcome::Handled(1);
        }
    };
    let is_repo = root.join("unity-package").join("Editor").join("UnityLabVersion.cs").is_file();
    let want = if channel == "dev" {
        None
    } else {
        version_of_source(&src, is_repo)
    };
    let (min_maj, min_min) = (2021, 3);
    let mut exit_code = 0;

    for project in projects {
        let v = unity_version(&project);
        if !unity_version_ok(&v, min_maj, min_min) {
            eprintln!("✘ {}\n    Unity {v} is older than {min_maj}.{min_min}", norm_display(&project));
            exit_code = 1;
            continue;
        }
        let git_note = git_hide(&project, false);
        match deploy_project(&project, &src, want.as_deref(), root) {
            Ok((ok, unverified, note)) => {
                update_installs_json(
                    root,
                    &project,
                    Some(JsonValue::obj(vec![
                        ("channel", JsonValue::Str(channel.clone())),
                        ("installedAt", JsonValue::Str(utc_iso_now())),
                    ])),
                );
                if !ok && !unverified {
                    exit_code = 1;
                }
                let mark = if ok { "✔" } else if unverified { "?" } else { "✘" };
                println!(
                    "{mark} {}\n    Unity {v} · {channel} · {git_note} · {note}",
                    norm_display(&project)
                );
                if !parsed.has_bool("no-agent-docs") {
                    match write_agent_docs(&project, root, false) {
                        Ok(Some(d)) => {
                            let md: Vec<&String> = d.changed.iter().filter(|c| c.ends_with(".md")).collect();
                            let md_note = if md.is_empty() {
                                "AGENTS.md / CLAUDE.md already up to date".to_string()
                            } else {
                                format!(
                                    "UnityLab section in {} at {}",
                                    md.iter().map(|s| s.as_str()).collect::<Vec<_>>().join(", "),
                                    norm_display(&d.root)
                                )
                            };
                            println!(
                                "    AI agents: {md_note} · launcher {} (hidden from git)",
                                d.launchers.join(", ")
                            );
                        }
                        Ok(None) => {}
                        Err(e) => println!("    AI agents: could not write the agent instructions: {e}"),
                    }
                }
            }
            Err(e) => {
                exit_code = 1;
                println!("✘ {}\n    {e}", norm_display(&project));
            }
        }
    }
    NativeOutcome::Handled(exit_code)
}

pub fn cmd_sync(parsed: &ParsedArgs, cwd: &Path, root: &Path) -> NativeOutcome {
    let file = root.join("state").join("installs.json");
    let installs = fs::read_to_string(&file)
        .ok()
        .and_then(|raw| parse_json(&raw).ok())
        .unwrap_or_else(|| JsonValue::Object(Vec::new()));
    let projects: Vec<PathBuf> = if parsed.has_key("game") || parsed.has_key("scan") {
        match projects_from_args(parsed, cwd) {
            Ok(p) => p,
            Err(e) => {
                eprintln!("✘ {e}");
                return NativeOutcome::Handled(1);
            }
        }
    } else {
        installs
            .as_object()
            .map(|o| o.iter().map(|(k, _)| PathBuf::from(k)).collect())
            .unwrap_or_default()
    };
    let is_repo = root.join("unity-package").join("Editor").join("UnityLabVersion.cs").is_file();
    let mut exit_code = 0;
    for project in projects {
        let key = norm_display(&project);
        let info = installs.as_object().and_then(|o| {
            o.iter()
                .find(|(k, _)| k.replace('\\', "/").eq_ignore_ascii_case(&key))
                .map(|(_, v)| v)
        });
        let Some(info) = info else {
            println!("· {key}: not installed, skipped");
            continue;
        };
        let channel = info.get_str("channel").unwrap_or("current");
        let Ok(src) = source_for(root, channel) else {
            println!("✘ {key}: source not found for channel {channel}");
            exit_code = 1;
            continue;
        };
        let want = if channel == "dev" {
            None
        } else {
            version_of_source(&src, is_repo)
        };
        match deploy_project(&project, &src, want.as_deref(), root) {
            Ok((ok, unverified, note)) => {
                if !ok && !unverified {
                    exit_code = 1;
                }
                let mark = if ok { "✔" } else if unverified { "?" } else { "✘" };
                println!("{mark} {key}: {note}");
            }
            Err(e) => {
                exit_code = 1;
                println!("✘ {key}: {e}");
            }
        }
    }
    NativeOutcome::Handled(exit_code)
}

pub fn cmd_uninstall(parsed: &ParsedArgs, cwd: &Path, root: &Path) -> NativeOutcome {
    let projects = match projects_from_args(parsed, cwd) {
        Ok(p) => p,
        Err(e) => {
            eprintln!("✘ {e}");
            return NativeOutcome::Handled(1);
        }
    };
    let mut exit_code = 0;
    for project in projects {
        let rm = remove_agent_docs(&project);
        if !rm.is_empty() {
            println!("  AI agents: removed UnityLab from {}", rm.join(", "));
        }
        let dest = project.join("Assets").join("UnityLab");
        if dest.exists() {
            if !has_bridge_marker(&dest) {
                eprintln!(
                    "✘ {} is not a bridge install, not deleting it.",
                    dest.display()
                );
                exit_code = 1;
                continue;
            }
            if let Err(e) = fs::remove_dir_all(&dest) {
                eprintln!("✘ cannot remove {}: {e}", dest.display());
                exit_code = 1;
                continue;
            }
        }
        let meta = project.join("Assets").join("UnityLab.meta");
        if meta.exists() {
            let _ = fs::remove_file(&meta);
        }
        git_unhide(&project);
        update_installs_json(root, &project, None);
        println!(
            "✔ Removed from {} (an open Editor drops the bridge on its next refresh)",
            norm_display(&project)
        );
    }
    NativeOutcome::Handled(exit_code)
}

pub fn cmd_import(parsed: &ParsedArgs, cwd: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let Some(folder) = parsed.get_str("folder") else {
        eprintln!("✘ Need --folder <folder with *.layout.txt>");
        return NativeOutcome::Handled(1);
    };
    let mut body = JsonValue::obj(vec![
        ("cmd", JsonValue::Str("import".into())),
        ("folder", JsonValue::Str(norm_display(&lexical_resolve(cwd, folder)))),
        ("select", JsonValue::Str("0".into())),
    ]);
    if let Some(out) = parsed.get_str("out") {
        body.set("outRoot", JsonValue::Str(out.to_string()));
    }
    if let Some(shot) = parsed.get_str("shot") {
        body.set("shot", JsonValue::Str(norm_display(&lexical_resolve(cwd, shot))));
    }
    let t0 = Instant::now();
    let r = match call_with_retry(&project, "cmd", "POST", Some(&body), 610_000, false) {
        Ok(v) => v,
        Err(e) => {
            eprintln!("✘ import failed: {e:?}");
            return NativeOutcome::Handled(1);
        }
    };
    let wall = t0.elapsed().as_millis() as i64;
    let ok = r.get_bool("ok") == Some(true);
    if parsed.has_bool("raw") {
        let mut out = r.clone();
        out.set("wallMs", JsonValue::Int(wall));
        print_json_pretty(&out);
        return NativeOutcome::Handled(if ok { 0 } else { 1 });
    }
    if !ok {
        eprintln!("✘ Build failed: {}", r.get_str("error").unwrap_or("unknown"));
        return NativeOutcome::Handled(1);
    }
    let mut phases = Vec::new();
    if let Some(t) = r.get("timings").and_then(|v| v.as_object()) {
        for (k, v) in t {
            if k != "start" {
                phases.push(format!("{k} {}", v.to_compact_string()));
            }
        }
    }
    println!(
        "✔ {} · {} nodes · {} images ({} written, {} reimported) · {} texts",
        r.get_str("prefab").unwrap_or("?"),
        r.get_i64("nodes").unwrap_or(0),
        r.get_i64("sprites").unwrap_or(0),
        r.get_i64("written").unwrap_or(0),
        r.get_i64("reimported").unwrap_or(0),
        r.get_i64("texts").unwrap_or(0)
    );
    let shot_note = r
        .get_str("shot")
        .map(|s| format!(" · screenshot {s}"))
        .unwrap_or_default();
    let shot_err = r
        .get_str("shotError")
        .map(|s| format!(" · screenshot error: {s}"))
        .unwrap_or_default();
    println!(
        "  Unity {} ms ({}) · full round trip {wall} ms{shot_note}{shot_err}",
        r.get_i64("ms").unwrap_or(0),
        phases.join(" · ")
    );
    if let Some(ws) = r.get("warnings").and_then(|v| v.as_array()).filter(|a| !a.is_empty()) {
        let preview: Vec<&str> = ws.iter().take(3).filter_map(|x| x.as_str()).collect();
        let more = if ws.len() > 3 { " …" } else { "" };
        println!("  {} warnings: {}{more}", ws.len(), preview.join(" | "));
    }
    NativeOutcome::Handled(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn imports_agent_doc_dedup_and_fences() {
        assert!(imports_agent_doc("@AGENTS.md\n", "AGENTS.md"));
        assert!(imports_agent_doc("  @./AGENTS.md  \r\n", "AGENTS.md"));
        assert!(!imports_agent_doc("```md\n@AGENTS.md\n```\n", "AGENTS.md"));
        assert!(!imports_agent_doc("See AGENTS.md for details\n", "AGENTS.md"));
    }

    #[test]
    fn write_agent_docs_dedupes_claude_importing_agents() {
        let dir = env::temp_dir().join(format!("unitylab-agdoc-{}", random_hex(4)));
        let _ = fs::create_dir_all(dir.join("Assets"));
        let _ = fs::create_dir_all(dir.join("ProjectSettings"));
        let _ = fs::write(dir.join("CLAUDE.md"), "@AGENTS.md\n");
        let tools_root = dir.join("ul-root");
        let _ = fs::create_dir_all(tools_root.join("tools"));
        let _ = fs::write(tools_root.join("tools").join("unitylab.exe"), b"MZ");

        let res = write_agent_docs(&dir, &tools_root, false)
            .expect("write_agent_docs")
            .expect("some");
        assert!(res.deduped.contains(&"CLAUDE.md".to_string()));
        let agents_txt = fs::read_to_string(dir.join("AGENTS.md")).expect("AGENTS.md");
        let claude_txt = fs::read_to_string(dir.join("CLAUDE.md")).expect("CLAUDE.md");
        assert!(agents_txt.contains("<!-- UnityLab:begin . -->"));
        assert!(!claude_txt.contains("<!-- UnityLab:begin . -->"));
        let cmd_txt = fs::read_to_string(dir.join("unitylab.cmd")).expect("unitylab.cmd");
        assert!(cmd_txt.contains("unitylab.exe"));

        let removed = remove_agent_docs(&dir);
        assert!(removed.iter().any(|r| r.contains("AGENTS.md")));
        assert!(removed.iter().any(|r| r == "unitylab.cmd"));
        let _ = fs::remove_dir_all(&dir);
    }
}
