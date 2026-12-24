// Native Rust CLI fast-path (Strangler pattern):
// Wave 1 (offline): overview, refs, register, hotstats
// Wave 2 (direct Unity Bridge ULB1/HTTP): status, call, tree, get, set, logs, spy, settings, editor,
//         spatial, recorder, verify (non-turn modes), check, hit (non-#id), time (non-stepping), stop.
// Any edge case (closed Editor needing auto-up, domain reload, shared multi-agent turn, licensed build,
// compile error classification, etc.) seamlessly returns NativeOutcome::Fallback to Node/cliserve.

use std::env;
use std::fs;
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::time::{Instant, SystemTime, UNIX_EPOCH};

use crate::bridge::{
    self, data_dir, has_active_shared_coordination, probe_status, read_bridge_connection,
};
use crate::bridge_wait::{
    call_with_retry, clear_kept_play, clear_play_owner, idle, wait_status_or_bridge, with_ui_ids,
};
use crate::formatters::{demangle, empty_logs_note, plural, readable_stack, time_summary};
use crate::json::{parse_json, JsonValue};
use crate::overview;
use crate::refs;
use crate::wave3_cmds;
use crate::{find_up_unity, is_unity_proj, lexical_resolve, ParsedArgs};

pub enum NativeOutcome {
    Handled(i32),
    Fallback,
}

pub(crate) fn is_repo_install(root: &Path) -> bool {
    root.join("tools")
        .join("hotpatch")
        .join("HotPatch.csproj")
        .is_file()
        && root
            .join("unity-package")
            .join("Editor")
            .join("UnityLabVersion.cs")
            .is_file()
}

pub(crate) fn resolve_project_fast(parsed: &ParsedArgs, cwd: &Path) -> Option<PathBuf> {
    if let Some(g) = parsed.get_str("game") {
        let p = lexical_resolve(cwd, g);
        return if is_unity_proj(&p) { Some(p) } else { None };
    }
    if let Ok(up) = env::var("UNITY_PROJECT") {
        let t = up.trim();
        if !t.is_empty() {
            let p = lexical_resolve(cwd, t);
            if is_unity_proj(&p) {
                return Some(p);
            }
        }
    }
    if let Some(found) = find_up_unity(cwd) {
        return Some(found);
    }
    let home = crate::unitylab_home(cwd);
    if let Ok(Some(running)) = bridge::discover_single_running_project(&home) {
        return Some(running);
    }
    None
}

pub(crate) fn cli_standalone_err(root: &Path, msg: impl AsRef<str>) -> NativeOutcome {
    if crate::has_real_node_cli(&root.join("tools")) {
        return NativeOutcome::Fallback;
    }
    eprintln!("✘ {}", msg.as_ref());
    NativeOutcome::Handled(1)
}

pub(crate) fn ensure_live_project(
    project: &Path,
    root: &Path,
    home: &Path,
    parsed: &ParsedArgs,
) -> Result<(), NativeOutcome> {
    let has_node = crate::has_real_node_cli(&root.join("tools"));
    if parsed.has_key("as") || has_active_shared_coordination(project, home) {
        if has_node {
            return Err(NativeOutcome::Fallback);
        }
    }
    if read_bridge_connection(project).is_none() {
        if has_node {
            return Err(NativeOutcome::Fallback);
        }
        if let Err(e) = crate::unity_lifecycle::auto_up_if_needed(project, root, home, |_| {}) {
            eprintln!("✘ {e}");
            return Err(NativeOutcome::Handled(1));
        }
    }
    Ok(())
}

pub(crate) fn norm_display(p: &Path) -> String {
    let s = p.to_string_lossy().into_owned();
    let clean = s.strip_prefix(r"\\?\").unwrap_or(&s);
    if clean.len() > 3 {
        clean.trim_end_matches(&['/', '\\'][..]).to_string()
    } else {
        clean.to_string()
    }
}

/// Howard Hinnant's civil_from_days: zero-dep UTC ISO-8601 timestamp (YYYY-MM-DDTHH:MM:SS.mmmZ).
pub(crate) fn utc_iso_now() -> String {
    let dur = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default();
    let total_secs = dur.as_secs() as i64;
    let millis = dur.subsec_millis();
    let days = total_secs.div_euclid(86_400);
    let secs_of_day = total_secs.rem_euclid(86_400);
    let hour = secs_of_day / 3600;
    let min = (secs_of_day % 3600) / 60;
    let sec = secs_of_day % 60;

    let z = days + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = (z - era * 146_097) as u64;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let y = (yoe as i64) + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = if m <= 2 { y + 1 } else { y };
    format!("{year:04}-{m:02}-{d:02}T{hour:02}:{min:02}:{sec:02}.{millis:03}Z")
}

/// Exact match to tools/cli/cli-helpers.mjs:bodyFromArgs
pub(crate) fn body_from_args(parsed: &ParsedArgs) -> Result<JsonValue, String> {
    let mut entries: Vec<(String, JsonValue)> = Vec::new();
    for k in &parsed.bools {
        if matches!(
            k.as_str(),
            "game" | "raw" | "json" | "no-serve" | "as" | "no-wait" | "quiet"
        ) {
            continue;
        }
        entries.push((k.clone(), JsonValue::Bool(true)));
    }
    for (k, v) in &parsed.flags {
        if matches!(
            k.as_str(),
            "game" | "raw" | "json" | "no-serve" | "as" | "no-wait" | "quiet"
        ) {
            continue;
        }
        let vt = v.trim_start();
        let looks_json = vt.starts_with('[')
            || vt.starts_with('{')
            || vt.starts_with('"')
            || vt.starts_with("true")
            || vt.starts_with("false")
            || vt.starts_with("null")
            || vt
                .as_bytes()
                .first()
                .map(|b| b.is_ascii_digit() || (*b == b'-' && vt.as_bytes().get(1).map(|c| c.is_ascii_digit()).unwrap_or(false)))
                .unwrap_or(false);
        let val = if looks_json {
            parse_json(v).unwrap_or_else(|_| JsonValue::Str(v.clone()))
        } else {
            JsonValue::Str(v.clone())
        };
        entries.push((k.clone(), val));
    }
    let mut obj = JsonValue::Object(entries);
    if let Some(jraw) = parsed.get_str("json") {
        let extra = parse_json(jraw)?;
        if let Some(extra_entries) = extra.as_object() {
            for (k, v) in extra_entries {
                obj.set(k.clone(), v.clone());
            }
        }
    }
    Ok(obj)
}

fn write_stdout_exact(s: &str) {
    let mut out = io::stdout().lock();
    let _ = out.write_all(s.as_bytes());
    let _ = out.flush();
}

pub(crate) fn print_json_pretty(v: &JsonValue) {
    println!("{}", v.to_pretty_string());
}

// ---------- Wave 1: Offline Commands ----------

fn cmd_overview(parsed: &ParsedArgs, cwd: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if has_active_shared_coordination(&project, home) {
        return NativeOutcome::Fallback;
    }
    let st = probe_status(&project, 1500);
    let text = overview::project_overview(&project, parsed.has_bool("full"), st.as_ref());
    if parsed.has_bool("raw") {
        let res = JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("project", JsonValue::Str(norm_display(&project))),
            ("text", JsonValue::Str(text)),
        ]);
        print_json_pretty(&res);
    } else {
        println!("{text}");
    }
    NativeOutcome::Handled(0)
}

fn cmd_refs(parsed: &ParsedArgs, cwd: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if has_active_shared_coordination(&project, home) {
        return NativeOutcome::Fallback;
    }
    let target = if parsed.pos.len() > 1 {
        parsed.pos[1..].join(" ")
    } else {
        parsed.get_str("target").unwrap_or("").to_string()
    };
    let uses = parsed.has_bool("uses");
    let limit = parsed
        .get_str("limit")
        .and_then(|s| s.parse::<usize>().ok())
        .filter(|&n| n > 0)
        .unwrap_or(100);
    match refs::query_refs(&project, &target, uses, limit, None) {
        Ok(r) => {
            if parsed.has_bool("raw") {
                print_json_pretty(&r.to_json());
            } else {
                for line in r.summary_lines() {
                    println!("{line}");
                }
            }
            NativeOutcome::Handled(0)
        }
        Err(msg) => {
            eprintln!("✘ {msg}");
            NativeOutcome::Handled(1)
        }
    }
}

fn cmd_register(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    // Only handle --game <project> natively; let --scan fall back to Node's recursive scanner
    if parsed.has_key("scan") {
        return NativeOutcome::Fallback;
    }
    let Some(game_arg) = parsed.get_str("game") else {
        return NativeOutcome::Fallback;
    };
    let project = lexical_resolve(cwd, game_arg);
    if !is_unity_proj(&project) {
        eprintln!(
            "✘ {} is not a Unity project (missing ProjectSettings/ProjectVersion.txt or Assets/).",
            norm_display(&project)
        );
        return NativeOutcome::Handled(1);
    }
    let proj_str = norm_display(&project);
    let target_home = if is_repo_install(root) { home } else { root };
    let installs_path = target_home.join("state").join("installs.json");
    if let Some(parent) = installs_path.parent() {
        if fs::create_dir_all(parent).is_err() {
            return NativeOutcome::Fallback;
        }
    }

    // Read existing installs.json (if lock exists, fall back to Node's locked updateJson)
    let lock_path = PathBuf::from(format!("{}.lock", installs_path.display()));
    if lock_path.exists() {
        return NativeOutcome::Fallback;
    }
    let mut obj = fs::read_to_string(&installs_path)
        .ok()
        .and_then(|raw| parse_json(&raw).ok())
        .filter(|v| v.as_object().is_some())
        .unwrap_or_else(|| JsonValue::Object(Vec::new()));

    let now = utc_iso_now();
    let proj_low = proj_str.to_ascii_lowercase();
    let mut prev_channel = "current".to_string();
    let mut prev_installed = now.clone();
    if let Some(entries) = obj.as_object_mut() {
        if let Some(pos) = entries
            .iter()
            .position(|(k, _)| k.to_ascii_lowercase() == proj_low)
        {
            let (_, prev) = entries.remove(pos);
            if let Some(ch) = prev.get_str("channel") {
                if !ch.is_empty() {
                    prev_channel = ch.to_string();
                }
            }
            if let Some(ia) = prev.get_str("installedAt") {
                if !ia.is_empty() {
                    prev_installed = ia.to_string();
                }
            }
        }
    }
    obj.set(
        proj_str.clone(),
        JsonValue::obj(vec![
            ("channel", JsonValue::Str(prev_channel)),
            ("installedAt", JsonValue::Str(prev_installed)),
            ("lastSeenAt", JsonValue::Str(now)),
        ]),
    );

    let tmp = PathBuf::from(format!(
        "{}.{}.{}.tmp",
        installs_path.display(),
        std::process::id(),
        bridge::random_hex(3)
    ));
    let body = format!("{}\n", obj.to_pretty_string());
    if fs::write(&tmp, body.as_bytes()).is_err() {
        return NativeOutcome::Fallback;
    }
    if fs::rename(&tmp, &installs_path).is_err() {
        let _ = fs::remove_file(&tmp);
        return NativeOutcome::Fallback;
    }
    println!("✔ Registered {proj_str}");
    NativeOutcome::Handled(0)
}

fn cmd_hotstats(parsed: &ParsedArgs, cwd: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if has_active_shared_coordination(&project, home) {
        return NativeOutcome::Fallback;
    }
    let file = data_dir(&project).join("hotpatch-stats.json");
    if parsed.has_bool("reset") {
        let _ = fs::remove_file(&file);
        println!("✔ hot reload stats cleared");
        return NativeOutcome::Handled(0);
    }
    let Ok(raw) = fs::read_to_string(&file) else {
        println!("no hot reload stats yet (they start with the next compile)");
        return NativeOutcome::Handled(0);
    };
    let Ok(s) = parse_json(&raw) else {
        println!("no hot reload stats yet (they start with the next compile)");
        return NativeOutcome::Handled(0);
    };
    let st = s.get("status");
    let get_cnt = |k: &str| st.and_then(|o| o.get_i64(k)).unwrap_or(0);
    let patch = get_cnt("patch");
    let restore = get_cnt("restore");
    let nochange = get_cnt("nochange");
    let fallback = get_cnt("fallback");
    let errors = get_cnt("errors");
    let total: i64 = st
        .and_then(|o| o.as_object())
        .map(|entries| entries.iter().filter_map(|(_, v)| v.as_i64()).sum())
        .unwrap_or(0);
    let pct = |n: i64| -> String {
        if total > 0 {
            let p = ((100.0 * (n as f64)) / (total as f64)).round() as i64;
            format!(" ({p}%)")
        } else {
            String::new()
        }
    };
    let since = s.get_str("since").unwrap_or("undefined");
    println!(
        "hot reload since {since}: {total} compiles · hot-patched {patch}{} · restored {restore} · no change {nochange} · full compile {fallback}{} · errors {errors}{}",
        pct(patch),
        pct(fallback),
        pct(errors)
    );
    let top_n = parsed
        .get_str("top")
        .and_then(|x| x.parse::<usize>().ok())
        .filter(|&n| n > 0)
        .unwrap_or(15);
    if let Some(reasons_obj) = s.get("reasons").and_then(|o| o.as_object()) {
        let mut rows: Vec<(&str, i64, &str)> = reasons_obj
            .iter()
            .map(|(shape, v)| {
                (
                    shape.as_str(),
                    v.get_i64("count").unwrap_or(0),
                    v.get_str("example").unwrap_or(""),
                )
            })
            .collect();
        rows.sort_by(|a, b| b.1.cmp(&a.1));
        if !rows.is_empty() {
            println!("most common reasons for a full compile:");
            for (shape, cnt, example) in rows.into_iter().take(top_n) {
                println!("  {cnt:>4} × {shape}\n         e.g. {example}");
            }
        }
    }
    NativeOutcome::Handled(0)
}

// ---------- Wave 2: Direct Unity Bridge Commands ----------

fn installed_version(project: &Path, root: &Path) -> Option<String> {
    let dest = project.join("Assets").join("UnityLab");
    if let Ok(cs) = fs::read_to_string(dest.join("Editor").join("UnityLabVersion.cs")) {
        if let Some(idx) = cs.find("Version = \"") {
            let rest = &cs[idx + "Version = \"".len()..];
            if let Some(end) = rest.find('"') {
                return Some(rest[..end].to_string());
            }
        }
    }
    if let Ok(vt) = fs::read_to_string(dest.join("version.txt")) {
        let t = vt.trim();
        if !t.is_empty() {
            return Some(t.to_string());
        }
    }
    if dest.join("Editor").join("UnityLab.Editor.dll").is_file() {
        if let Ok(vt) = fs::read_to_string(root.join("version.txt")) {
            let t = vt.trim();
            if !t.is_empty() {
                return Some(t.to_string());
            }
        }
        if let Ok(pkg) = fs::read_to_string(root.join("unity-package").join("package.json")) {
            if let Ok(j) = parse_json(&pkg) {
                if let Some(v) = j.get_str("version") {
                    return Some(v.to_string());
                }
            }
        }
        return Some("?".to_string());
    }
    None
}

fn current_release_version(root: &Path) -> Option<String> {
    let cur = root.join("current");
    let meta = fs::symlink_metadata(&cur).ok()?;
    if !meta.file_type().is_symlink() {
        // Junction on Windows also reports canonical target via fs::canonicalize
        if !cur.is_dir() {
            return None;
        }
    }
    let real = fs::canonicalize(&cur).ok()?;
    real.file_name().map(|n| n.to_string_lossy().into_owned())
}

fn cmd_status(parsed: &ParsedArgs, cwd: &Path, root: &Path, _home: &Path) -> NativeOutcome {
    if parsed.has_key("scan") {
        return NativeOutcome::Fallback;
    }
    let repo = is_repo_install(root);
    let installs_path = root.join("state").join("installs.json");
    let installs = fs::read_to_string(&installs_path)
        .ok()
        .and_then(|s| parse_json(&s).ok())
        .unwrap_or_else(|| JsonValue::Object(Vec::new()));

    let mut projects: Vec<PathBuf> = Vec::new();
    if let Some(g) = parsed.get_str("game") {
        let p = lexical_resolve(cwd, g);
        if !is_unity_proj(&p) {
            return NativeOutcome::Fallback;
        }
        projects.push(p);
    } else {
        if let Some(entries) = installs.as_object() {
            for (k, _) in entries {
                projects.push(PathBuf::from(k));
            }
        }
        if projects.is_empty() {
            if let Some(wp) = resolve_project_fast(parsed, cwd) {
                projects.push(wp);
            }
        }
    }

    // Gather statuses first; if any project has compile errors or bg-compile.json, fall back to Node
    // so activeCompileErrors + foreign-error classification stays 100% exact.
    struct Row {
        project_str: String,
        ver: Option<String>,
        status: Option<JsonValue>,
        channel: Option<String>,
    }
    let has_node = crate::has_real_node_cli(&root.join("tools"));
    let mut rows = Vec::with_capacity(projects.len());
    for proj in &projects {
        let ver = installed_version(proj, root);
        let d = data_dir(proj);
        if ver.is_some() && d.join("bg-compile.json").is_file() {
            if has_node {
                return NativeOutcome::Fallback;
            }
            crate::compile_full::settle_bg_compile(proj);
        }
        let s = if ver.is_some() {
            probe_status(proj, 3000)
        } else {
            None
        };
        if has_node {
            if let Some(ref st) = s {
                if st.get_bool("hasCompileErrors") == Some(true) {
                    return NativeOutcome::Fallback;
                }
            }
        }
        let p_str = norm_display(proj);
        let ch = installs
            .get(&p_str)
            .and_then(|v| v.get_str("channel"))
            .map(|x| x.to_string())
            .or_else(|| {
                ver.as_ref()
                    .map(|_| if repo { "?" } else { "package" }.to_string())
            });
        rows.push(Row {
            project_str: p_str,
            ver,
            status: s,
            channel: ch,
        });
    }

    let cur = if repo {
        current_release_version(root)
    } else {
        None
    };

    if repo {
        println!(
            "Current release: {}\n",
            cur.as_deref().unwrap_or("(none yet)")
        );
    } else {
        let tool_ver = fs::read_to_string(root.join("version.txt"))
            .ok()
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| "installed".to_string());
        println!(
            "UnityLab tools: {tool_ver} ({})\n",
            norm_display(root)
        );
    }

    for r in rows {
        let mut state = "not installed".to_string();
        if r.ver.is_some() && r.status.is_none() {
            state = "Editor closed or busy".to_string();
        }
        if let Some(ref s) = r.status {
            let pid = s.get_i64("processId").unwrap_or(0);
            let batch = s.get_bool("batchMode").unwrap_or(false);
            let idle_min = s.get_f64("idleDownMin").unwrap_or(0.0);
            let idle_suffix = if batch && idle_min > 0.0 {
                let rem = s.get_f64("idleRemainingSec").unwrap_or(idle_min * 60.0).max(0.0);
                let mins = (rem / 60.0).ceil() as i64;
                format!(", auto-down {mins}m")
            } else {
                String::new()
            };
            let mode_str = if batch {
                format!(", batchmode{idle_suffix}")
            } else {
                String::new()
            };
            let code_ver = s.get_str("codeVersion").unwrap_or("");
            state = format!("Editor open (PID {pid}{mode_str}) · running code {code_ver}");
            if s.get_bool("paused") == Some(true) {
                state.push_str(" · PAUSED (AI commands paused by user)");
            }
            if s.get_bool("isCompiling") == Some(true) {
                state.push_str(" · compiling");
            }
            if s.get_bool("hasCompileErrors") == Some(true) {
                let n_err = s
                    .get("compileErrors")
                    .and_then(|v| v.as_array())
                    .map(|a| a.len())
                    .unwrap_or(0);
                if n_err > 0 {
                    state.push_str(&format!(" · {} compile error(s)", n_err));
                } else {
                    state.push_str(" · compile errors");
                }
            }
        }
        let stale = match (r.channel.as_deref(), cur.as_deref(), r.ver.as_deref()) {
            (Some("current"), Some(cv), Some(v)) if v != cv => {
                format!(" (outdated, run sync to update to {cv})")
            }
            _ => String::new(),
        };
        let left = match (&r.ver, &r.channel) {
            (Some(v), Some(ch)) => format!("{ch} · copied {v}{stale}"),
            _ => "-".to_string(),
        };
        println!("{}\n    {left} · {state}", r.project_str);
    }
    NativeOutcome::Handled(0)
}

fn direct_bridge_call(
    project: &Path,
    root: &Path,
    home: &Path,
    parsed: &ParsedArgs,
    endpoint: &str,
    method: &str,
    body: Option<&JsonValue>,
    timeout_ms: u64,
) -> Result<JsonValue, NativeOutcome> {
    ensure_live_project(project, root, home, parsed)?;
    let retryable = matches!(
        endpoint,
        "status" | "tree" | "get" | "logs" | "spy" | "spatial" | "recorder" | "check" | "hit"
    );
    match call_with_retry(project, endpoint, method, body, timeout_ms, retryable) {
        Ok(data) => Ok(data),
        Err(e) => Err(cli_standalone_err(root, e.user_message())),
    }
}

fn cmd_call(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let Some(sub_cmd) = parsed.pos.get(1).map(|s| s.as_str()) else {
        return NativeOutcome::Fallback;
    };
    let body = match parsed.get_str("json") {
        Some(j) => match parse_json(j) {
            Ok(v) => Some(v),
            Err(e) => return cli_standalone_err(root, e),
        },
        None => None,
    };
    let method = if sub_cmd == "status" && body.is_none() {
        "GET"
    } else {
        "POST"
    };
    let res = match direct_bridge_call(&project, root, home, parsed, sub_cmd, method, body.as_ref(), 610_000) {
        Ok(v) => v,
        Err(out) => return out,
    };
    let code = if res.get_bool("ok") == Some(false) { 1 } else { 0 };
    print_json_pretty(&res);
    NativeOutcome::Handled(code)
}

fn cmd_core(cmd: &str, parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let body = match body_from_args(parsed) {
        Ok(b) => b,
        Err(e) => return cli_standalone_err(root, e),
    };
    let r = match direct_bridge_call(&project, root, home, parsed, cmd, "POST", Some(&body), 610_000) {
        Ok(v) => v,
        Err(out) => return out,
    };

    let ok = r.get_bool("ok") != Some(false);
    if !ok && cmd == "set" && !parsed.has_bool("raw") {
        println!("✘ {}", r.get_str("error").unwrap_or("set failed"));
        if let Some(wlines) = r
            .get("warnings")
            .and_then(|w| w.get("lines"))
            .and_then(|l| l.as_array())
        {
            for w in wlines {
                if let Some(ws) = w.as_str() {
                    println!("  {ws}");
                }
            }
        }
        if r.get_bool("rolledBack") == Some(true) {
            println!("  rolled back, nothing saved");
        }
        return NativeOutcome::Handled(1);
    }
    if parsed.has_bool("raw") || !ok {
        print_json_pretty(&r);
        return NativeOutcome::Handled(if ok { 0 } else { 1 });
    }
    if let Some(txt) = r.get_str("text") {
        write_stdout_exact(txt);
        return NativeOutcome::Handled(0);
    }
    if cmd == "logs" {
        let Some(entries) = r.get("entries").and_then(|v| v.as_array()) else {
            return NativeOutcome::Fallback;
        };
        for e in entries {
            let idx = e.get_i64("i").unwrap_or(0);
            let etype = e.get_str("type").unwrap_or("");
            let msg = demangle(e.get_str("message").unwrap_or(""));
            let file = e.get_str("file").unwrap_or("");
            let line = e.get_i64("line").unwrap_or(0);
            let loc = if !file.is_empty() {
                if line != 0 {
                    format!("  ({file}:{line})")
                } else {
                    format!("  ({file})")
                }
            } else {
                String::new()
            };
            println!("[{idx}] {etype}: {msg}{loc}");
            if let Some(st) = e.get_str("stack").filter(|s| !s.is_empty()) {
                let et_low = etype.to_ascii_lowercase();
                let formatted = if et_low.contains("error")
                    || et_low.contains("exception")
                    || et_low.contains("assert")
                {
                    readable_stack(&project, st)
                } else {
                    demangle(st)
                };
                for l in formatted.lines() {
                    println!("    {l}");
                }
            }
        }
        let total = r.get_i64("total").unwrap_or(0);
        if entries.is_empty() {
            println!("({})", empty_logs_note(&r, &body));
        }
        let next = r.get_i64("next").unwrap_or(0);
        let src_note = if r.get_str("source") == Some("buffer") {
            " · (bridge's own log buffer)"
        } else {
            ""
        };
        println!(
            "-- {} lines · Console has {total} · read more: --since {next}{src_note}",
            entries.len()
        );
        return NativeOutcome::Handled(0);
    }
    if cmd == "set" {
        if let Some(changes) = r.get("changes").and_then(|v| v.as_array()) {
            for c in changes {
                if let Some(cs) = c.as_str() {
                    println!("  {cs}");
                }
            }
        }
        if let Some(wlines) = r
            .get("warnings")
            .and_then(|w| w.get("lines"))
            .and_then(|l| l.as_array())
        {
            for w in wlines {
                if let Some(ws) = w.as_str() {
                    println!("  {ws}");
                }
            }
        }
        println!("✔ {}", r.get_str("saved").unwrap_or("saved"));
        return NativeOutcome::Handled(0);
    }
    print_json_pretty(&r);
    NativeOutcome::Handled(0)
}

fn cmd_spy(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let Ok(mut body) = body_from_args(parsed) else {
        return NativeOutcome::Fallback;
    };
    if let Some(p1) = parsed.pos.get(1) {
        if body.get("path").is_none() {
            body.set("path", JsonValue::Str(p1.clone()));
        }
    }
    let r = match direct_bridge_call(&project, root, home, parsed, "spy", "POST", Some(&body), 30_000) {
        Ok(v) => v,
        Err(out) => return out,
    };
    let code = if r.get_bool("ok") == Some(false) { 1 } else { 0 };
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
    } else if let Some(txt) = r.get_str("text").filter(|s| !s.is_empty()) {
        println!("{}", txt.trim_end());
    } else {
        print_json_pretty(&r);
    }
    NativeOutcome::Handled(code)
}

fn cmd_settings(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let Ok(mut body) = body_from_args(parsed) else {
        return NativeOutcome::Fallback;
    };
    let has_mut = [
        "addTag",
        "removeTag",
        "setLayer",
        "addSortingLayer",
        "collision",
        "buildScenes",
        "render",
        "quality",
        "graphics",
        "time",
        "player",
    ]
    .iter()
    .any(|k| body.get(k).is_some());
    if let Some(p1) = parsed.pos.get(1) {
        if body.get("section").is_none() && !has_mut {
            body.set("section", JsonValue::Str(p1.clone()));
        }
    }
    let r = match direct_bridge_call(&project, root, home, parsed, "settings", "POST", Some(&body), 30_000) {
        Ok(v) => v,
        Err(out) => return out,
    };
    let ok = r.get_bool("ok") != Some(false);
    if !parsed.has_bool("raw") && !ok {
        println!(
            "✘ {}",
            r.get_str("error")
                .or_else(|| r.get_str("message"))
                .unwrap_or("settings failed")
        );
        return NativeOutcome::Handled(1);
    }
    print_json_pretty(&r);
    NativeOutcome::Handled(if ok { 0 } else { 1 })
}

fn cmd_editor(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let Ok(mut body) = body_from_args(parsed) else {
        return NativeOutcome::Fallback;
    };
    if let Some(p1) = parsed.pos.get(1) {
        if body.get("action").is_none() {
            body.set("action", JsonValue::Str(p1.clone()));
        }
    }
    if let Some(p2) = parsed.pos.get(2) {
        if body.get("path").is_none() && body.get("asset").is_none() {
            if p2.starts_with("Assets/") {
                body.set("asset", JsonValue::Str(p2.clone()));
            } else {
                body.set("path", JsonValue::Str(p2.clone()));
            }
        }
    }
    let r = match direct_bridge_call(&project, root, home, parsed, "editor", "POST", Some(&body), 30_000) {
        Ok(v) => v,
        Err(out) => return out,
    };
    let ok = r.get_bool("ok") != Some(false);
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
        return NativeOutcome::Handled(if ok { 0 } else { 1 });
    }
    if !ok {
        println!(
            "✘ {}",
            r.get_str("error")
                .or_else(|| r.get_str("message"))
                .unwrap_or("editor command failed")
        );
        return NativeOutcome::Handled(1);
    }
    let mut parts = Vec::new();
    if let Some(tgt) = r.get_str("target").filter(|s| !s.is_empty()) {
        if let Some(tp) = r.get_str("type").filter(|s| !s.is_empty()) {
            parts.push(format!("{tgt} ({tp})"));
        } else {
            parts.push(tgt.to_string());
        }
    }
    if let Some(grp) = r.get_str("group").filter(|s| !s.is_empty()) {
        parts.push(format!("group \"{grp}\""));
    }
    if let Some(framed) = r.get_bool("framed") {
        parts.push(
            if framed {
                "framed"
            } else {
                "no active SceneView"
            }
            .to_string(),
        );
    }
    if let Some(saved) = r.get_bool("scenesSaved") {
        parts.push(
            if saved {
                "scenes saved"
            } else {
                "no dirty scenes"
            }
            .to_string(),
        );
    }
    if let Some(rel) = r.get("reloadedScenes").and_then(|v| v.as_array()).filter(|a| !a.is_empty()) {
        let names: Vec<&str> = rel.iter().filter_map(|v| v.as_str()).collect();
        if !names.is_empty() {
            parts.push(format!("reloaded {}", names.join(", ")));
        }
    }
    if let Some(skip) = r.get("skippedDirty").and_then(|v| v.as_array()).filter(|a| !a.is_empty()) {
        let names: Vec<&str> = skip.iter().filter_map(|v| v.as_str()).collect();
        if !names.is_empty() {
            parts.push(format!("skipped dirty: {}", names.join(", ")));
        }
    }
    let action = r
        .get_str("action")
        .or_else(|| body.get_str("action"))
        .unwrap_or("");
    let detail = if parts.is_empty() {
        String::new()
    } else {
        format!(" · {}", parts.join(" · "))
    };
    println!("{}", format!("✔ editor {action}{detail}").trim());
    NativeOutcome::Handled(0)
}

fn cmd_spatial(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let Ok(mut body) = body_from_args(parsed) else {
        return NativeOutcome::Fallback;
    };
    if let Some(p1) = parsed.pos.get(1) {
        if body.get("mode").is_none() {
            body.set("mode", JsonValue::Str(p1.clone()));
        }
    }
    if body.get("mode").is_none() {
        body.set("mode", JsonValue::Str("frustum".to_string()));
    }
    let r = match direct_bridge_call(&project, root, home, parsed, "spatial", "POST", Some(&body), 60_000) {
        Ok(v) => v,
        Err(out) => return out,
    };
    let ok = r.get_bool("ok") != Some(false);
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
    } else if let Some(txt) = r.get_str("text").filter(|s| !s.is_empty()) {
        println!("{txt}");
    } else {
        print_json_pretty(&r);
    }
    NativeOutcome::Handled(if ok { 0 } else { 1 })
}

fn cmd_recorder(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let Ok(mut body) = body_from_args(parsed) else {
        return NativeOutcome::Fallback;
    };
    if body.get("frames").is_none() {
        body.set("frames", JsonValue::Int(60));
    }
    let r = match direct_bridge_call(&project, root, home, parsed, "recorder", "POST", Some(&body), 30_000) {
        Ok(v) => v,
        Err(out) => return out,
    };
    let ok = r.get_bool("ok") != Some(false);
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
    } else if let Some(txt) = r.get_str("text").filter(|s| !s.is_empty()) {
        println!("{txt}");
    } else {
        print_json_pretty(&r);
    }
    NativeOutcome::Handled(if ok { 0 } else { 1 })
}

fn cmd_verify(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let Ok(mut body) = body_from_args(parsed) else {
        return NativeOutcome::Fallback;
    };
    if let Some(p1) = parsed.pos.get(1) {
        if body.get("mode").is_none() {
            body.set("mode", JsonValue::Str(p1.clone()));
        }
    }
    if let Err(out) = ensure_live_project(&project, root, home, parsed) {
        return out;
    }
    let r = match crate::png_image::verify_suite_full(&project, &body) {
        Ok(v) => v,
        Err(e) => return cli_standalone_err(root, e),
    };
    let bad = r.get_bool("ok") == Some(false) || r.get_bool("passed") == Some(false);
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
    } else if let Some(txt) = r.get_str("text").filter(|s| !s.is_empty()) {
        println!("{txt}");
    } else {
        print_json_pretty(&r);
    }
    NativeOutcome::Handled(if bad { 1 } else { 0 })
}

fn cmd_check(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let Ok(mut body) = body_from_args(parsed) else {
        return NativeOutcome::Fallback;
    };
    body.remove("strict");
    if let Some(p1) = parsed.pos.get(1) {
        if body.get("scene").is_none()
            && body.get("prefab").is_none()
            && body.get("asset").is_none()
            && body.get("all").is_none()
        {
            let low = p1.to_ascii_lowercase();
            if p1 == "all" {
                body.set("all", JsonValue::Bool(true));
            } else if low.ends_with(".unity") {
                body.set("scene", JsonValue::Str(p1.clone()));
            } else if low.ends_with(".prefab") {
                body.set("prefab", JsonValue::Str(p1.clone()));
            } else {
                body.set("asset", JsonValue::Str(p1.clone()));
            }
        }
    }
    let r = match direct_bridge_call(&project, root, home, parsed, "check", "POST", Some(&body), 610_000) {
        Ok(v) => v,
        Err(out) => return out,
    };
    let ok = r.get_bool("ok") != Some(false);
    if !ok {
        let msg = r
            .get_str("error")
            .or_else(|| r.get_str("message"))
            .unwrap_or("")
            .to_ascii_lowercase();
        if msg.contains("unknown command") || msg.contains("không có lệnh") {
            return NativeOutcome::Fallback;
        }
    }
    let broken = r.get_i64("brokenCount").unwrap_or(0);
    let unassigned = r.get_i64("unassignedCount").unwrap_or(0);
    let exit_bad = !ok || (parsed.has_bool("strict") && (broken > 0 || unassigned > 0));
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
        return NativeOutcome::Handled(if exit_bad { 1 } else { 0 });
    }
    if !ok {
        println!(
            "✘ {}",
            r.get_str("error")
                .or_else(|| r.get_str("message"))
                .unwrap_or("check failed")
        );
        return NativeOutcome::Handled(1);
    }
    let lines: Vec<String> = match r.get_str("text").filter(|s| !s.trim().is_empty()) {
        Some(t) => t.lines().map(|l| l.to_string()).collect(),
        None => vec![format!("0 wiring issues ({} ms)", r.get_i64("ms").unwrap_or(0))],
    };
    let mark = if broken > 0 { "⚠" } else { "✔" };
    if let Some((head, rest)) = lines.split_first() {
        println!("{mark} {head}");
        for l in rest {
            println!("{l}");
        }
    }
    NativeOutcome::Handled(if exit_bad { 1 } else { 0 })
}

fn cmd_stop(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let t0 = std::time::Instant::now();
    let body = JsonValue::obj(vec![("cmd", JsonValue::Str("stop".to_string()))]);
    let mut r = match direct_bridge_call(&project, root, home, parsed, "cmd", "POST", Some(&body), 610_000) {
        Ok(v) => v,
        Err(out) => return out,
    };
    let mut ok = r.get_bool("ok") != Some(false);
    if ok {
        clear_kept_play(&project);
        clear_play_owner(&project);
        let wb = JsonValue::obj(vec![("wantNotPlaying", JsonValue::Bool(true))]);
        let w = wait_status_or_bridge(
            &project,
            &wb,
            |s| s.get_bool("isPlaying") != Some(true) && idle(s),
            120_000,
            60,
        );
        if w.ok {
            let base_txt = r.get_str("text").unwrap_or("stopped Play mode").to_string();
            r.set(
                "text",
                JsonValue::Str(format!("{base_txt} · {} ms", t0.elapsed().as_millis())),
            );
        } else {
            ok = false;
            r.set("ok", JsonValue::Bool(false));
            r.set(
                "error",
                JsonValue::Str(w.error.unwrap_or_else(|| "still in Play after 120 s".to_string())),
            );
        }
    }
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
    } else {
        let label = r
            .get_str("error")
            .or_else(|| r.get_str("text"))
            .unwrap_or("stopped Play mode");
        println!("{} {label}", if ok { "✔" } else { "✘" });
    }
    NativeOutcome::Handled(if ok { 0 } else { 1 })
}

fn cmd_time(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let mut body = JsonValue::Object(Vec::new());
    if parsed.has_bool("pause") {
        body.set("pause", JsonValue::Bool(true));
    }
    if parsed.has_bool("resume") {
        body.set("pause", JsonValue::Bool(false));
    }
    if parsed.has_bool("step") {
        body.set("step", JsonValue::Int(1));
    } else if let Some(s) = parsed.get_str("step").and_then(|v| v.parse::<i64>().ok()) {
        body.set("step", JsonValue::Int(s));
    }
    if let Some(s) = parsed.get_str("scale").and_then(|v| v.parse::<f64>().ok()) {
        body.set("scale", JsonValue::Float(s));
    }
    if parsed.has_bool("fixed") {
        body.set("fixed", JsonValue::Int(60));
    } else if let Some(s) = parsed.get_str("fixed").and_then(|v| v.parse::<i64>().ok()) {
        body.set("fixed", JsonValue::Int(s));
    }
    if let Some(s) = parsed.get_str("seed").and_then(|v| v.parse::<i64>().ok()) {
        body.set("seed", JsonValue::Int(s));
    }
    if parsed.has_key("hold") {
        let val = match parsed.get_str("hold") {
            Some("false") => false,
            _ => true,
        };
        body.set("hold", JsonValue::Bool(val));
    }
    let has_advance = parsed.has_key("advance");
    if parsed.has_bool("advance") {
        body.set("advance", JsonValue::Int(1));
    } else if let Some(s) = parsed.get_str("advance").and_then(|v| v.parse::<i64>().ok()) {
        body.set("advance", JsonValue::Int(s));
    }
    let mut r = match direct_bridge_call(&project, root, home, parsed, "time", "POST", Some(&body), 30_000) {
        Ok(v) => v,
        Err(out) => return out,
    };
    if r.get_bool("ok") != Some(false) {
        let steps = r.get_i64("steps").unwrap_or(0);
        if steps > 0 {
            let f0 = r.get_i64("frame").unwrap_or(0);
            let target = f0 + steps;
            let wb = JsonValue::obj(vec![
                ("minFrame", JsonValue::Int(target)),
                ("allowNotPlaying", JsonValue::Bool(true)),
            ]);
            let w = wait_status_or_bridge(
                &project,
                &wb,
                |s| s.get_bool("isPlaying") != Some(true) || s.get_i64("frame").unwrap_or(-1) >= target,
                60_000,
                if has_advance { 8 } else { 30 },
            );
            if w.ok {
                if let Some(fa) = w.status.as_ref().and_then(|s| s.get_i64("frame")) {
                    r.set("frameAfter", JsonValue::Int(fa));
                }
            } else {
                r.set("ok", JsonValue::Bool(false));
                r.set(
                    "error",
                    JsonValue::Str(format!("did not run all {}", plural(steps, "frame"))),
                );
            }
        }
    }
    let ok = r.get_bool("ok") != Some(false);
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
        return NativeOutcome::Handled(if ok { 0 } else { 1 });
    }
    for l in time_summary(&r) {
        println!("{l}");
    }
    NativeOutcome::Handled(if ok { 0 } else { 1 })
}

fn cmd_hit(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let Ok(mut body) = body_from_args(parsed) else {
        return NativeOutcome::Fallback;
    };
    if let Some(p1) = parsed.pos.get(1) {
        if body.get("at").is_none() && body.get("path").is_none() {
            let val = parse_json(p1).unwrap_or_else(|_| JsonValue::Str(p1.clone()));
            body.set("at", val);
        }
    }
    let resolved = match with_ui_ids(&project, body) {
        Ok(v) => v,
        Err(e) => {
            if parsed.has_bool("raw") {
                print_json_pretty(&JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(false)),
                    ("error", JsonValue::Str(e)),
                ]));
            } else {
                eprintln!("✘ {e}");
            }
            return NativeOutcome::Handled(1);
        }
    };
    let r = match direct_bridge_call(&project, root, home, parsed, "hit", "POST", Some(&resolved), 60_000) {
        Ok(v) => v,
        Err(out) => return out,
    };
    let ok = r.get_bool("ok") != Some(false);
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
        return NativeOutcome::Handled(if ok { 0 } else { 1 });
    }
    if !ok {
        println!("✘ {}", r.get_str("error").unwrap_or("hit failed"));
        return NativeOutcome::Handled(1);
    }
    let mode = r.get_str("mode").unwrap_or("");
    if mode == "whyNoCollision" {
        if let Some(t) = r.get_str("text").filter(|s| !s.is_empty()) {
            println!("{t}");
        } else {
            println!(
                "whyNoCollision [{}]: {} <-> {} · canCollide={} · canTrigger={}",
                r.get_str("dimension").unwrap_or("?"),
                r.get("a").and_then(|v| v.get_str("path")).unwrap_or("?"),
                r.get("b").and_then(|v| v.get_str("path")).unwrap_or("?"),
                r.get_bool("canCollide").unwrap_or(false),
                r.get_bool("canTrigger").unwrap_or(false)
            );
            if let Some(reasons) = r.get("reasons").and_then(|v| v.as_array()) {
                for x in reasons {
                    if let Some(s) = x.as_str() {
                        println!("  - {s}");
                    }
                }
            }
        }
        return NativeOutcome::Handled(0);
    }
    if mode == "spatial" {
        let fmt_arr = |v: Option<&JsonValue>| -> String {
            match v.and_then(|a| a.as_array()) {
                Some(items) => {
                    let s: Vec<String> = items.iter().map(|x| x.to_compact_string()).collect();
                    format!("[{}]", s.join(", "))
                }
                None => "?".to_string(),
            }
        };
        let mut parts = vec![format!(
            "physics {} {} at {}",
            r.get_str("kind").unwrap_or(""),
            r.get_str("query").unwrap_or("query"),
            fmt_arr(r.get("origin"))
        )];
        if r.get("dir").and_then(|v| v.as_array()).is_some() {
            parts.push(format!("dir {}", fmt_arr(r.get("dir"))));
        }
        if let Some(rad) = r.get("radius") {
            parts.push(format!("radius {}", rad.to_compact_string()));
        }
        if let Some(md) = r.get("maxDist") {
            parts.push(format!("maxDist {}", md.to_compact_string()));
        }
        let phys = r
            .get("physicsHits")
            .and_then(|v| v.as_array())
            .unwrap_or(&[]);
        println!(
            "{} ({})",
            parts.join(" · "),
            plural(phys.len() as i64, "hit")
        );
        for p in phys.iter().take(20) {
            let mut extra = Vec::new();
            if let Some(c) = p.get_str("collider").filter(|s| !s.is_empty()) {
                extra.push(c.to_string());
            }
            if let Some(l) = p.get_str("layer").filter(|s| !s.is_empty()) {
                extra.push(format!("layer {l}"));
            }
            if p.get_bool("isTrigger") == Some(true) {
                extra.push("trigger".to_string());
            }
            if let Some(d) = p.get("distance") {
                extra.push(format!("dist {}", d.to_compact_string()));
            }
            println!(
                "  [{}] {} ({})",
                p.get_str("kind").unwrap_or(""),
                p.get_str("path").unwrap_or(""),
                extra.join(", ")
            );
        }
        return NativeOutcome::Handled(0);
    }

    let pt = match r.get("point").and_then(|v| v.as_array()) {
        Some(a) if a.len() >= 2 => {
            format!("({}, {})", a[0].to_compact_string(), a[1].to_compact_string())
        }
        _ => String::new(),
    };
    let screen = r.get_str("screen").unwrap_or("?");
    let target = r
        .get_str("target")
        .filter(|s| !s.is_empty())
        .map(|s| format!(" · target {s}"))
        .unwrap_or_default();
    println!("hit at {pt} · screen {screen}{target}");
    if let Some(diag) = r.get_str("targetDiagnosis").filter(|s| !s.is_empty()) {
        println!("  diagnosis: {diag}");
    }
    let ui_hits = r.get("uiHits").and_then(|v| v.as_array()).unwrap_or(&[]);
    if !ui_hits.is_empty() {
        println!("  UI raycast stack ({}):", ui_hits.len());
        for h in ui_hits.iter().take(12) {
            let meta = if h.get_str("backend") == Some("uitoolkit") {
                let pm = h
                    .get_str("pickingMode")
                    .filter(|s| !s.is_empty())
                    .map(|s| format!(", {s}"))
                    .unwrap_or_default();
                format!("[UI Toolkit{pm}]")
            } else {
                let rt = if h.get_bool("raycastTarget") == Some(true) {
                    ", raycastTarget"
                } else {
                    ""
                };
                let cv = h
                    .get_str("canvas")
                    .filter(|s| !s.is_empty())
                    .map(|s| format!(", canvas {s}"))
                    .unwrap_or_default();
                format!(
                    "[order {}, depth {}{rt}{cv}]",
                    h.get_i64("sortingOrder").unwrap_or(0),
                    h.get_i64("depth").unwrap_or(0)
                )
            };
            println!(
                "    #{} {}  {meta}",
                h.get_i64("rank").unwrap_or(0),
                h.get_str("path").unwrap_or("")
            );
        }
    } else {
        let es = if r.get_bool("hasEventSystem") == Some(false) {
            " — no EventSystem.current"
        } else {
            ""
        };
        println!("  UI raycast stack: (empty{es})");
    }
    let phys = r
        .get("physicsHits")
        .and_then(|v| v.as_array())
        .unwrap_or(&[]);
    if !phys.is_empty() {
        println!("  Physics raycast hits ({}):", phys.len());
        for p in phys.iter().take(10) {
            println!(
                "    [{}] {} ({}, dist {})",
                p.get_str("kind").unwrap_or(""),
                p.get_str("path").unwrap_or(""),
                p.get_str("collider").unwrap_or(""),
                p.get("distance")
                    .map(|v| v.to_compact_string())
                    .unwrap_or_default()
            );
        }
    }
    NativeOutcome::Handled(0)
}

pub fn try_run_native(
    parsed: &ParsedArgs,
    cwd: &Path,
    root: &Path,
    home: &Path,
) -> NativeOutcome {
    if env::var("UNITYLAB_NO_NATIVE_CMDS").ok().as_deref() == Some("1") {
        return NativeOutcome::Fallback;
    }
    let is_packaged = !is_repo_install(root);
    if let Some(outcome) = crate::help_errors::handle_help_or_unknown(parsed, is_packaged) {
        return outcome;
    }
    let Some(cmd) = parsed.pos.first().map(|s| s.as_str()) else {
        return NativeOutcome::Fallback;
    };

    let t0 = Instant::now();
    let outcome = match cmd {
        // Wave 1: Offline commands
        "overview" => cmd_overview(parsed, cwd, home),
        "refs" => cmd_refs(parsed, cwd, home),
        "register" => cmd_register(parsed, cwd, root, home),
        "hotstats" => cmd_hotstats(parsed, cwd, home),

        // Wave 2: Direct Unity Bridge TCP (ULB1) / HTTP commands
        "status" => cmd_status(parsed, cwd, root, home),
        "call" => cmd_call(parsed, cwd, root, home),
        "tree" | "get" | "set" | "logs" => cmd_core(cmd, parsed, cwd, root, home),
        "spy" => cmd_spy(parsed, cwd, root, home),
        "settings" => cmd_settings(parsed, cwd, root, home),
        "editor" => cmd_editor(parsed, cwd, root, home),
        "spatial" => cmd_spatial(parsed, cwd, root, home),
        "recorder" => cmd_recorder(parsed, cwd, root, home),
        "verify" => cmd_verify(parsed, cwd, root, home),
        "check" => cmd_check(parsed, cwd, root, home),
        "stop" => cmd_stop(parsed, cwd, root, home),
        "time" => cmd_time(parsed, cwd, root, home),
        "hit" => cmd_hit(parsed, cwd, root, home),

        // Wave 3A & 3B: Extended UI/Input/Probe/Profile/Reload/Dialog/HotPatch/Code/Eval/Edit/Shot/Compile/Play/Down/Usage
        "ui" => wave3_cmds::cmd_ui(parsed, cwd, root, home),
        "input" => wave3_cmds::cmd_input(parsed, cwd, root, home),
        "probe" => wave3_cmds::cmd_probe(parsed, cwd, root, home),
        "profile" => wave3_cmds::cmd_profile(parsed, cwd, root, home),
        "reload" => wave3_cmds::cmd_reload(parsed, cwd, root, home),
        "dialog" => wave3_cmds::cmd_dialog(parsed, cwd),
        "code" => wave3_cmds::cmd_code(parsed, cwd, root, home),
        "warm" => wave3_cmds::cmd_warm(parsed, cwd, root, home),
        "wait" => wave3_cmds::cmd_wait(parsed, cwd, root, home),
        "eval" => wave3_cmds::cmd_eval(parsed, cwd, root, home),
        "edit" => wave3_cmds::cmd_edit(parsed, cwd, root, home),
        "shot" => wave3_cmds::cmd_shot(parsed, cwd, root, home),
        "compile" => wave3_cmds::cmd_compile(parsed, cwd, root, home),
        "play" => wave3_cmds::cmd_play(parsed, cwd, root, home),
        "down" => wave3_cmds::cmd_down(parsed, cwd, home),
        "usage" => wave3_cmds::cmd_usage(parsed, cwd, home),

        // Wave 4A & 4C: errors, up, test, watch (frame), trace, playcheck, scenario
        "errors" => crate::help_errors::cmd_errors(parsed, home),
        "up" => crate::unity_lifecycle::cmd_up(parsed, cwd, root, home),
        "test" => crate::test_runner::cmd_test(parsed, cwd, root, home),
        "watch" => crate::watch_trace::cmd_watch(parsed, cwd, root, home),
        "trace" => crate::watch_trace::cmd_trace(parsed, cwd, root, home),
        "playcheck" => crate::watch_trace::cmd_playcheck(parsed, cwd, root, home),
        "scenario" => crate::scenario::cmd_scenario(parsed, cwd, root, home),

        // Wave 5A & 5B: project ops, multi-session & signed self-updater
        "agents" => crate::project_ops::cmd_agents(parsed, cwd, root),
        "install" => crate::project_ops::cmd_install(parsed, cwd, root),
        "sync" => crate::project_ops::cmd_sync(parsed, cwd, root),
        "uninstall" => crate::project_ops::cmd_uninstall(parsed, cwd, root),
        "import" => crate::project_ops::cmd_import(parsed, cwd),
        "queue" | "who" => crate::sessions::cmd_queue(parsed, cwd),
        "release" => crate::sessions::cmd_release(parsed, cwd),
        "worker" => crate::sessions::cmd_worker(parsed, cwd, root, home),
        "lab" => crate::sessions::cmd_lab(parsed, cwd, root, home),
        "new" => crate::sessions::cmd_new(parsed, cwd, root, home),
        "update" => crate::updater::cmd_update(parsed, cwd, root, home),

        _ => NativeOutcome::Fallback,
    };
    if let NativeOutcome::Handled(code) = outcome {
        let skip_usage = matches!(cmd, "usage" | "register" | "queue" | "who" | "help")
            || (cmd == "warm" && parsed.has_bool("quiet"));
        if !skip_usage {
            if let Some(proj) = resolve_project_fast(parsed, cwd) {
                crate::usage::log_usage(
                    &proj,
                    "cli",
                    cmd,
                    t0.elapsed().as_millis() as u64,
                    code == 0,
                    if code == 0 { "" } else { "failed" },
                );
            }
        }
    }
    outcome
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn iso_timestamp_format() {
        let ts = utc_iso_now();
        assert_eq!(ts.len(), 24);
        assert!(ts.ends_with('Z'));
        assert_eq!(&ts[4..5], "-");
        assert_eq!(&ts[10..11], "T");
    }

    #[test]
    fn body_from_args_parses_json_and_strings() {
        let argv: Vec<String> = vec![
            "tree".into(),
            "--depth".into(),
            "3".into(),
            "--path".into(),
            "Canvas/PlayButton".into(),
            "--live".into(),
            "--json".into(),
            r#"{"extra":true}"#.into(),
        ];
        let parsed = crate::parse_args(&argv);
        let body = body_from_args(&parsed).unwrap();
        assert_eq!(body.get_i64("depth"), Some(3));
        assert_eq!(body.get_str("path"), Some("Canvas/PlayButton"));
        assert_eq!(body.get_bool("live"), Some(true));
        assert_eq!(body.get_bool("extra"), Some(true));
    }
}
