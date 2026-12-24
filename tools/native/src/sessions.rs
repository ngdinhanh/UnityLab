// Native Rust port of multi-session & project creation tooling:
//   - Shared single-Editor turn queue & lease inspection/release (tools/shared.mjs: queue, who, release, MCP unity_queue)
//   - Read-only parallel headless workers (tools/worker.mjs: worker up|down|list|rm, MCP unity_worker)
//   - Git-worktree lab & managed process registry (tools/lab.mjs: lab status|ps|config|kill|create|up|down|sync|sessions|new|done, MCP unity_lab)
//   - New Unity project creation (tools/newproject.mjs: new <folder>, MCP unity_new)

use std::collections::BTreeMap;
use std::env;
use std::fs;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::thread;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use crate::bridge::{call_once, data_dir, pid_alive, probe_status};
use crate::bridge_wait::{clear_kept_play, clear_play_owner};
use crate::compile_full::{compile_project, compile_summary, CompileOpts};
use crate::hotpatch;
use crate::json::{parse_json, JsonValue};
use crate::native_cmds::{
    norm_display, print_json_pretty, resolve_project_fast, utc_iso_now, NativeOutcome,
};
use crate::project_ops::{
    copy_dir_filtered, git_hide, git_info, has_bridge_marker, place_copy, real_path, source_for,
    unity_version_ok, update_installs_json, write_agent_docs,
};
use crate::unity_lifecycle::{unity_up, UpOpts};
use crate::{hex_lower, is_unity_proj, lexical_resolve, sha1, ParsedArgs};

const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const WORKER_FILE: &str = "UnityLabWorker.json";
const COPYING_MARK: &str = "Library.copying";

const TRIMMED_TEMPLATE_PACKAGES: [&str; 15] = [
    "com.unity.ugui",
    "com.unity.test-framework",
    "com.unity.modules.animation",
    "com.unity.modules.audio",
    "com.unity.modules.imageconversion",
    "com.unity.modules.imgui",
    "com.unity.modules.jsonserialize",
    "com.unity.modules.particlesystem",
    "com.unity.modules.physics",
    "com.unity.modules.physics2d",
    "com.unity.modules.screencapture",
    "com.unity.modules.tilemap",
    "com.unity.modules.ui",
    "com.unity.modules.uielements",
    "com.unity.modules.unitywebrequest",
];

fn now_ms() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

fn file_age_ms(p: &Path) -> u64 {
    fs::metadata(p)
        .ok()
        .and_then(|m| m.modified().ok())
        .and_then(|mt| SystemTime::now().duration_since(mt).ok())
        .map(|d| d.as_millis() as u64)
        .unwrap_or(u64::MAX)
}

fn stale_lease_ms() -> u64 {
    env::var("UNITYLAB_LEASE_STALE_MS")
        .ok()
        .and_then(|s| s.trim().parse::<u64>().ok())
        .map(|v| v.max(5_000))
        .unwrap_or(30_000)
}

fn is_unity_lock_held(project: &Path) -> bool {
    let lock = project.join("Temp").join("UnityLockfile");
    if !lock.exists() {
        return false;
    }
    fs::OpenOptions::new().write(true).open(&lock).is_err()
}

fn stop_project_editor(project: &Path, if_headless: bool) -> (bool, String) {
    let d = data_dir(project);
    let stop_hp = || {
        if let Ok(raw) = fs::read_to_string(d.join("hotpatch.json")) {
            if let Ok(hp) = parse_json(&raw) {
                if let Some(port) = hp.get_i64("port").and_then(|p| u16::try_from(p).ok()) {
                    let pid = hp
                        .get_i64("pid")
                        .and_then(|p| u32::try_from(p).ok())
                        .unwrap_or(0);
                    if pid == 0 || pid_alive(pid) {
                        let ep = hotpatch::HotEndpoint {
                            port,
                            token: hp.get_str("token").map(|s| s.to_string()),
                        };
                        let _ = hotpatch::hot_post(&ep, "quit", &JsonValue::Object(Vec::new()), 1500);
                    }
                }
            }
        }
    };
    if let Some(s) = probe_status(project, 3000) {
        if s.get_bool("batchMode") != Some(true) {
            if if_headless {
                return (true, "GUI Editor is open (left running because --if-headless)".into());
            }
            return (false, "GUI Editor is open (will not close the user's work)".into());
        }
        let pid = s
            .get_i64("processId")
            .and_then(|p| u32::try_from(p).ok())
            .unwrap_or(0);
        let _ = call_once(project, "quit", "POST", None, 10_000);
        clear_kept_play(project);
        clear_play_owner(project);
        if pid > 0 {
            let t0 = Instant::now();
            while t0.elapsed() < Duration::from_secs(12) && pid_alive(pid) {
                thread::sleep(Duration::from_millis(120));
            }
            if pid_alive(pid) {
                let _ = Command::new("taskkill")
                    .args(["/PID", &pid.to_string(), "/T", "/F"])
                    .creation_flags(CREATE_NO_WINDOW)
                    .output();
                thread::sleep(Duration::from_millis(300));
            }
        }
        stop_hp();
        return (true, "headless Unity closed".into());
    }
    if !is_unity_lock_held(project) {
        clear_kept_play(project);
        clear_play_owner(project);
        stop_hp();
        return (true, "Editor not running".into());
    }
    (false, "Editor is running but did not answer /status".into())
}

// ---------- 1. Shared Turn Queue & Lease (queue / who / release / MCP unity_queue) ----------

fn read_shared_lease(project: &Path) -> Option<JsonValue> {
    let sdir = data_dir(project).join("shared");
    let file = sdir.join("lease.json");
    let raw = fs::read_to_string(&file).ok()?;
    let mut v = parse_json(&raw).ok()?;
    if let Ok(mraw) = fs::read_to_string(sdir.join("lease-meta.json")) {
        if let Ok(meta) = parse_json(&mraw) {
            if meta.get_str("ticket") == v.get_str("ticket") {
                if let Some(d) = meta.get("detail").filter(|x| !x.is_null()) {
                    v.set("detail", d.clone());
                }
                if meta.get_bool("enteredPlay") == Some(true) {
                    v.set("enteredPlay", JsonValue::Bool(true));
                }
            }
        }
    }
    let beat_age = file_age_ms(&file);
    let pid = v
        .get_i64("pid")
        .and_then(|p| u32::try_from(p).ok())
        .unwrap_or(0);
    let alive = pid > 0 && pid_alive(pid);
    let stale = !alive || beat_age > stale_lease_ms();
    let since = v.get_i64("since").unwrap_or_else(now_ms);
    let held_ms = (now_ms() - since).max(0);
    v.set("alive", JsonValue::Bool(alive));
    v.set("beatAgeMs", JsonValue::Int(beat_age.min(i64::MAX as u64) as i64));
    v.set("heldMs", JsonValue::Int(held_ms));
    v.set("stale", JsonValue::Bool(stale));
    Some(v)
}

fn read_shared_queue(project: &Path) -> Vec<(PathBuf, JsonValue)> {
    let qdir = data_dir(project).join("shared").join("queue");
    let Ok(entries) = fs::read_dir(&qdir) else {
        return Vec::new();
    };
    let mut names: Vec<String> = entries
        .flatten()
        .map(|e| e.file_name().to_string_lossy().into_owned())
        .filter(|n| n.ends_with(".json"))
        .collect();
    names.sort();
    let max_stale = stale_lease_ms();
    let mut out = Vec::new();
    for name in names {
        let file = qdir.join(&name);
        let Ok(raw) = fs::read_to_string(&file) else {
            continue;
        };
        let Ok(mut v) = parse_json(&raw) else {
            continue;
        };
        let beat_age = file_age_ms(&file);
        let pid = v
            .get_i64("pid")
            .and_then(|p| u32::try_from(p).ok())
            .unwrap_or(0);
        let alive = pid > 0 && pid_alive(pid);
        let stale = !alive || beat_age > max_stale;
        let since = v.get_i64("since").unwrap_or_else(now_ms);
        let wait_ms = (now_ms() - since).max(0);
        v.set("ticket", JsonValue::Str(name));
        v.set("alive", JsonValue::Bool(alive));
        v.set("beatAgeMs", JsonValue::Int(beat_age.min(i64::MAX as u64) as i64));
        v.set("waitMs", JsonValue::Int(wait_ms));
        v.set("stale", JsonValue::Bool(stale));
        out.push((file, v));
    }
    out
}

pub fn shared_session_id(explicit: Option<&str>) -> String {
    if let Some(s) = explicit.map(str::trim).filter(|s| !s.is_empty()) {
        return s.to_string();
    }
    if let Ok(v) = env::var("UNITYLAB_SESSION") {
        let t = v.trim();
        if !t.is_empty() {
            return t.to_string();
        }
    }
    format!("ppid-{}", crate::current_ppid())
}

pub fn shared_queue_status(project: &Path) -> JsonValue {
    shared_queue_status_with_session(project, None)
}

pub fn shared_queue_status_with_session(
    project: &Path,
    explicit_session: Option<&str>,
) -> JsonValue {
    let lease = read_shared_lease(project);
    let q_all = read_shared_queue(project);
    let active_q: Vec<JsonValue> = q_all
        .iter()
        .filter(|(_, v)| v.get_bool("stale") != Some(true))
        .map(|(_, v)| v.clone())
        .collect();
    let stale_q_cnt = q_all.len() - active_q.len();
    let st = probe_status(project, 2000);

    let mut lines = Vec::new();
    match &lease {
        Some(h) => {
            let held_s = (h.get_i64("heldMs").unwrap_or(0) as f64) / 1000.0;
            let cmd = h.get_str("cmd").unwrap_or("?");
            let what = match h.get_str("detail").filter(|s| !s.is_empty()) {
                Some(d) => format!("{cmd} [{d}]"),
                None => cmd.to_string(),
            };
            let state_tag = if h.get_bool("stale") == Some(true) {
                if h.get_bool("alive") != Some(true) {
                    " [STALE: holder exited]"
                } else {
                    " [STALE: heartbeat timed out]"
                }
            } else {
                ""
            };
            lines.push(format!(
                "Active turn: {} (PID {}, {what}, {held_s:.1}s){state_tag}",
                h.get_str("session").unwrap_or("?"),
                h.get_i64("pid").unwrap_or(0)
            ));
        }
        None => {
            lines.push("Active turn: (idle — no session holds the Editor)".into());
        }
    }
    if active_q.is_empty() {
        lines.push("Queue: (empty)".into());
    } else {
        lines.push(format!("Queue ({} waiting):", active_q.len()));
        for (idx, q) in active_q.iter().enumerate() {
            let ws = (q.get_i64("waitMs").unwrap_or(0) as f64) / 1000.0;
            lines.push(format!(
                "  #{}: {} (PID {}, {}, waiting {ws:.1}s)",
                idx + 1,
                q.get_str("session").unwrap_or("?"),
                q.get_i64("pid").unwrap_or(0),
                q.get_str("cmd").unwrap_or("?")
            ));
        }
    }
    if stale_q_cnt > 0 {
        lines.push(format!(
            "Stale queue tickets: {stale_q_cnt} (run `release` to clean)"
        ));
    }
    if let Some(ref s) = st {
        let mut flags = Vec::new();
        if s.get_bool("isPlaying") == Some(true) {
            flags.push("Playing");
        }
        if s.get_bool("isCompiling") == Some(true) {
            flags.push("compiling");
        }
        if s.get_bool("isUpdating") == Some(true) {
            flags.push("updating");
        }
        if s.get_bool("paused") == Some(true) {
            flags.push("PAUSED");
        }
        let state = if flags.is_empty() {
            "idle".to_string()
        } else {
            flags.join(", ")
        };
        lines.push(format!(
            "Editor: PID {} · {state} · scene {}",
            s.get_i64("processId").unwrap_or(0),
            s.get_str("activeScene").unwrap_or("(none)")
        ));
    }

    let lease_val = lease.unwrap_or(JsonValue::Null);
    let mut out = JsonValue::obj(vec![
        ("ok", JsonValue::Bool(true)),
        ("project", JsonValue::Str(norm_display(project))),
        ("session", JsonValue::Str(shared_session_id(explicit_session))),
        ("holder", lease_val.clone()),
        ("activeHolder", lease_val),
        ("queue", JsonValue::Array(active_q)),
        ("staleTickets", JsonValue::Int(stale_q_cnt as i64)),
        ("text", JsonValue::Str(lines.join("\n"))),
    ]);
    if let Some(s) = st {
        out.set("editor", s);
    }
    out
}

pub fn shared_release(project: &Path, force: bool) -> JsonValue {
    let lease_file = data_dir(project).join("shared").join("lease.json");
    let cur = read_shared_lease(project);
    let mut released_lease: Option<JsonValue> = None;

    if let Some(ref h) = cur {
        let is_stale = h.get_bool("stale") == Some(true);
        if force || is_stale {
            if fs::remove_file(&lease_file).is_ok() {
                let reason = if force {
                    if is_stale { "stale" } else { "forced" }
                } else if h.get_bool("alive") != Some(true) {
                    "holder process exited"
                } else {
                    "heartbeat timed out"
                };
                released_lease = Some(JsonValue::obj(vec![
                    (
                        "session",
                        JsonValue::Str(h.get_str("session").unwrap_or("?").to_string()),
                    ),
                    ("pid", JsonValue::Int(h.get_i64("pid").unwrap_or(0))),
                    (
                        "cmd",
                        JsonValue::Str(h.get_str("cmd").unwrap_or("?").to_string()),
                    ),
                    ("reason", JsonValue::Str(reason.to_string())),
                ]));
            }
        }
    }

    let mut pruned = Vec::new();
    for (file, item) in read_shared_queue(project) {
        if force || item.get_bool("stale") == Some(true) {
            if fs::remove_file(&file).is_ok() {
                pruned.push(JsonValue::obj(vec![
                    (
                        "session",
                        JsonValue::Str(item.get_str("session").unwrap_or("?").to_string()),
                    ),
                    ("pid", JsonValue::Int(item.get_i64("pid").unwrap_or(0))),
                    (
                        "cmd",
                        JsonValue::Str(item.get_str("cmd").unwrap_or("?").to_string()),
                    ),
                ]));
            }
        }
    }

    let active_after = read_shared_lease(project);
    let msg = if let Some(ref rl) = released_lease {
        format!(
            "released {} lease held by {} (PID {}, {})",
            rl.get_str("reason").unwrap_or("stale"),
            rl.get_str("session").unwrap_or("?"),
            rl.get_i64("pid").unwrap_or(0),
            rl.get_str("cmd").unwrap_or("?")
        )
    } else if let Some(ref ah) = active_after {
        if !force {
            format!(
                "active lease held by {} (PID {}, {}) is still alive — pass --force to break it",
                ah.get_str("session").unwrap_or("?"),
                ah.get_i64("pid").unwrap_or(0),
                ah.get_str("cmd").unwrap_or("?")
            )
        } else {
            "no stale lease to release".into()
        }
    } else {
        "no stale lease to release".into()
    };
    let full_text = if pruned.is_empty() {
        msg
    } else {
        format!("{msg} · cleaned {} stale ticket(s)", pruned.len())
    };

    JsonValue::obj(vec![
        ("ok", JsonValue::Bool(true)),
        (
            "releasedLease",
            released_lease.unwrap_or(JsonValue::Null),
        ),
        ("prunedTickets", JsonValue::Array(pruned)),
        (
            "activeHolder",
            active_after.unwrap_or(JsonValue::Null),
        ),
        ("text", JsonValue::Str(full_text)),
    ])
}

pub fn cmd_queue(parsed: &ParsedArgs, cwd: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let r = shared_queue_status_with_session(&project, parsed.get_str("as"));
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
    } else if let Some(t) = r.get_str("text") {
        println!("{t}");
    }
    NativeOutcome::Handled(0)
}

pub fn cmd_release(parsed: &ParsedArgs, cwd: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let force = parsed.has_bool("force");
    let r = shared_release(&project, force);
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
    } else {
        let prefix = if r.get("releasedLease").map(|v| !v.is_null()).unwrap_or(false) {
            "✔"
        } else {
            "·"
        };
        println!("{prefix} {}", r.get_str("text").unwrap_or("done"));
    }
    NativeOutcome::Handled(0)
}

// ---------- 2. Read-only Parallel Headless Workers (worker up|down|list|rm, MCP unity_worker) ----------

fn worker_info(dir: &Path) -> Option<JsonValue> {
    let raw = fs::read_to_string(dir.join(WORKER_FILE)).ok()?;
    parse_json(&raw).ok()
}

pub fn source_of(project: &Path) -> PathBuf {
    if let Some(info) = worker_info(project) {
        if let Some(src) = info.get_str("source") {
            return PathBuf::from(src);
        }
    }
    project.to_path_buf()
}

fn workers_root(source: &Path, home: &Path) -> PathBuf {
    let base = env::var("UNITYLAB_WORKERS")
        .ok()
        .filter(|s| !s.trim().is_empty())
        .map(PathBuf::from)
        .unwrap_or_else(|| home.join("workers"));
    let src_norm = norm_display(&real_path(source));
    let hash = hex_lower(&sha1(src_norm.to_ascii_lowercase().as_bytes()));
    let base_name = source
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or("project");
    base.join(format!("{base_name}-{}", &hash[..8]))
}

fn validate_worker_name(name: &str) -> Result<(), String> {
    if name.is_empty()
        || name.len() > 32
        || !name
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_')
    {
        return Err(format!(
            "invalid worker name \"{name}\" (letters, digits, - and _, up to 32)"
        ));
    }
    Ok(())
}

fn create_junction(link_path: &Path, target: &Path) -> Result<(), String> {
    if link_path.exists() {
        return Ok(());
    }
    let out = Command::new("cmd")
        .args([
            "/C",
            "mklink",
            "/J",
            &link_path.to_string_lossy(),
            &target.to_string_lossy(),
        ])
        .creation_flags(CREATE_NO_WINDOW)
        .output()
        .map_err(|e| format!("mklink /J failed: {e}"))?;
    if !out.status.success() {
        return Err(format!(
            "mklink /J {} -> {} failed: {}",
            link_path.display(),
            target.display(),
            String::from_utf8_lossy(&out.stderr).trim()
        ));
    }
    Ok(())
}

fn copy_library_robocopy(source: &Path, dest_dir: &Path) -> Result<(), String> {
    let from = source.join("Library");
    let to = dest_dir.join("Library");
    let skip_ul = from.join("UnityLab");
    let skip_psd = from.join("PsdUiBridge");
    let out = Command::new("robocopy")
        .args([
            from.to_string_lossy().as_ref(),
            to.to_string_lossy().as_ref(),
            "/E",
            "/XD",
            skip_ul.to_string_lossy().as_ref(),
            skip_psd.to_string_lossy().as_ref(),
            "/XF",
            "ilpp.pid",
            "SourceAssetDB-lock",
            "ArtifactDB-lock",
            "/MT:16",
            "/R:1",
            "/W:1",
            "/NFL",
            "/NDL",
            "/NJH",
            "/NJS",
            "/NP",
        ])
        .creation_flags(CREATE_NO_WINDOW)
        .output()
        .map_err(|e| format!("robocopy spawn failed: {e}"))?;
    let code = out.status.code().unwrap_or(16);
    if code >= 8 {
        let _ = fs::remove_dir_all(&to);
        return Err(format!("copying Library failed (robocopy exit {code})"));
    }
    Ok(())
}

pub fn worker_list(source: &Path, home: &Path) -> Vec<JsonValue> {
    let wroot = workers_root(source, home);
    let Ok(entries) = fs::read_dir(&wroot) else {
        return Vec::new();
    };
    let mut out = Vec::new();
    for e in entries.flatten() {
        if !e.file_type().map(|t| t.is_dir()).unwrap_or(false) {
            continue;
        }
        let dir = e.path();
        let Some(info) = worker_info(&dir) else {
            continue;
        };
        let st = probe_status(&dir, 1500);
        let running = st.is_some();
        let mut item = JsonValue::obj(vec![
            ("name", JsonValue::Str(e.file_name().to_string_lossy().into_owned())),
            ("path", JsonValue::Str(norm_display(&dir))),
            ("running", JsonValue::Bool(running)),
            (
                "createdAt",
                info.get("createdAt").cloned().unwrap_or(JsonValue::Null),
            ),
        ]);
        if let Some(s) = st {
            if let Some(pid) = s.get("processId") {
                item.set("pid", pid.clone());
            }
            if let Some(cv) = s.get("codeVersion") {
                item.set("codeVersion", cv.clone());
            }
        }
        out.push(item);
    }
    out
}

pub fn worker_up(
    source: &Path,
    name: &str,
    import_fresh: bool,
    timeout_ms: u64,
    root: &Path,
    home: &Path,
) -> Result<JsonValue, String> {
    validate_worker_name(name)?;
    let src = real_path(source);
    if !is_unity_proj(&src) {
        return Err(format!("{} is not a Unity project", src.display()));
    }
    if worker_info(&src).is_some() {
        return Err(format!("{} is itself a worker", src.display()));
    }
    let dir = workers_root(&src, home).join(name);
    let info_file = dir.join(WORKER_FILE);
    let created = !info_file.is_file();
    let copying = dir.join(COPYING_MARK);
    if copying.exists() {
        if is_unity_lock_held(&dir) {
            return Err(format!(
                "the Library of worker \"{name}\" was only partly copied, but a Unity Editor has the worker open"
            ));
        }
        let _ = fs::remove_dir_all(dir.join("Library"));
    }
    let mut library_mode = "kept";
    let mut library_ms: i64 = 0;
    if !dir.join("Library").is_dir() {
        library_mode = if import_fresh || !src.join("Library").is_dir() {
            "import"
        } else {
            "copied"
        };
        if library_mode == "copied" && is_unity_lock_held(&src) {
            return Err("a Unity Editor has the source project open: close it (or `down`), or pass --import (MCP: import: true) to let the worker import from scratch".into());
        }
    }
    fs::create_dir_all(&dir).map_err(|e| format!("mkdir worker dir failed: {e}"))?;
    for link_name in ["Assets", "Packages", "ProjectSettings"] {
        create_junction(&dir.join(link_name), &src.join(link_name))?;
    }
    if created {
        let meta = JsonValue::obj(vec![
            ("source", JsonValue::Str(norm_display(&src))),
            ("name", JsonValue::Str(name.to_string())),
            ("createdAt", JsonValue::Str(utc_iso_now())),
            ("library", JsonValue::Str(library_mode.to_string())),
        ]);
        let _ = fs::write(&info_file, format!("{}\n", meta.to_pretty_string()));
    }
    if library_mode == "copied" {
        let t0 = Instant::now();
        let _ = fs::write(&copying, format!("{{\"pid\":{}}}", std::process::id()));
        copy_library_robocopy(&src, &dir)?;
        let _ = fs::remove_file(&copying);
        library_ms = t0.elapsed().as_millis() as i64;
    } else if copying.exists() {
        let _ = fs::remove_file(&copying);
    }

    let mut uopts = UpOpts::default();
    uopts.timeout_ms = timeout_ms;
    let u = unity_up(&dir, root, home, &uopts, |_| {})?;
    let out = JsonValue::obj(vec![
        ("ok", JsonValue::Bool(true)),
        ("source", JsonValue::Str(norm_display(&src))),
        ("name", JsonValue::Str(name.to_string())),
        ("path", JsonValue::Str(norm_display(&dir))),
        ("created", JsonValue::Bool(created)),
        ("library", JsonValue::Str(library_mode.to_string())),
        ("libraryMs", JsonValue::Int(library_ms)),
        ("started", JsonValue::Bool(u.started)),
        ("ms", JsonValue::Int(u.ms as i64)),
        ("status", u.status),
    ]);
    Ok(out)
}

pub fn worker_down(source: &Path, name: &str, home: &Path) -> Result<JsonValue, String> {
    validate_worker_name(name)?;
    let dir = workers_root(source, home).join(name);
    if !dir.is_dir() {
        return Ok(JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("name", JsonValue::Str(name.to_string())),
            ("note", JsonValue::Str(format!("worker \"{name}\" does not exist"))),
        ]));
    }
    let (ok, note) = stop_project_editor(&dir, false);
    Ok(JsonValue::obj(vec![
        ("ok", JsonValue::Bool(ok)),
        ("name", JsonValue::Str(name.to_string())),
        ("path", JsonValue::Str(norm_display(&dir))),
        ("note", JsonValue::Str(note)),
    ]))
}

pub fn worker_remove(source: &Path, name: &str, home: &Path) -> Result<JsonValue, String> {
    validate_worker_name(name)?;
    let dir = workers_root(source, home).join(name);
    if !dir.is_dir() {
        return Ok(JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("name", JsonValue::Str(name.to_string())),
            ("note", JsonValue::Str(format!("worker \"{name}\" does not exist"))),
        ]));
    }
    let _ = stop_project_editor(&dir, false);
    // IMPORTANT: remove ONLY the junction reparse points first via remove_dir so source Assets/Packages/ProjectSettings are NEVER touched!
    for link_name in ["Assets", "Packages", "ProjectSettings"] {
        let lp = dir.join(link_name);
        if lp.exists() {
            let _ = fs::remove_dir(&lp);
        }
    }
    if let Err(e) = fs::remove_dir_all(&dir) {
        return Ok(JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("error", JsonValue::Str(format!("could not remove worker dir: {e}"))),
        ]));
    }
    Ok(JsonValue::obj(vec![
        ("ok", JsonValue::Bool(true)),
        ("name", JsonValue::Str(name.to_string())),
        ("removed", JsonValue::Bool(true)),
        ("note", JsonValue::Str(format!("removed worker \"{name}\""))),
    ]))
}

pub fn worker_summary(r: &JsonValue) -> Vec<String> {
    if r.get_bool("ok") == Some(false) {
        return vec![r.get_str("error").or_else(|| r.get_str("note")).unwrap_or("worker failed").to_string()];
    }
    if let Some(workers) = r.get("workers").and_then(|v| v.as_array()) {
        if workers.is_empty() {
            return vec![format!(
                "no workers for {} (worker up --name w1 to start one)",
                r.get_str("source").unwrap_or("project")
            )];
        }
        let mut lines = vec![format!(
            "{} worker(s) for {}:",
            workers.len(),
            r.get_str("source").unwrap_or("project")
        )];
        for w in workers {
            let st = if w.get_bool("running") == Some(true) {
                format!("running (PID {})", w.get_i64("pid").unwrap_or(0))
            } else {
                "stopped".to_string()
            };
            lines.push(format!(
                "  {} · {st} · {}",
                w.get_str("name").unwrap_or("?"),
                w.get_str("path").unwrap_or("")
            ));
        }
        return lines;
    }
    if let Some(note) = r.get_str("note") {
        return vec![note.to_string()];
    }
    let name = r.get_str("name").unwrap_or("w1");
    let path = r.get_str("path").unwrap_or("");
    let ms = r.get_i64("ms").unwrap_or(0);
    vec![format!(
        "worker \"{name}\" ready · {path} · {} s",
        (ms + 500) / 1000
    )]
}

pub fn cmd_worker(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(proj) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let source = source_of(&proj);
    let action = parsed.pos.get(1).map(|s| s.as_str()).unwrap_or("list");
    let name = parsed.get_str("name").unwrap_or("w1");
    let timeout_ms = parsed
        .get_str("timeout")
        .and_then(|s| s.parse::<u64>().ok())
        .unwrap_or(600)
        * 1000;

    let res = match action {
        "list" => Ok(JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("source", JsonValue::Str(norm_display(&source))),
            ("workers", JsonValue::Array(worker_list(&source, home))),
        ])),
        "up" => worker_up(&source, name, parsed.has_bool("import"), timeout_ms, root, home),
        "down" => worker_down(&source, name, home),
        "rm" => worker_remove(&source, name, home),
        _ => Err(format!(
            "unknown action \"{action}\": worker up | down | list | rm"
        )),
    };
    match res {
        Ok(r) => {
            let ok = r.get_bool("ok") != Some(false);
            if parsed.has_bool("raw") {
                print_json_pretty(&r);
            } else {
                let lines = worker_summary(&r);
                if let Some((head, rest)) = lines.split_first() {
                    println!("{} {head}", if ok { "✔" } else { "✘" });
                    for l in rest {
                        println!("{l}");
                    }
                }
            }
            NativeOutcome::Handled(if ok { 0 } else { 1 })
        }
        Err(e) => {
            eprintln!("✘ {e}");
            NativeOutcome::Handled(1)
        }
    }
}

// ---------- 3. Worktree Lab & Process Registry (lab status|ps|config|kill|create|up|down|sync|sessions|new|done) ----------

pub fn read_lab_config(home: &Path) -> JsonValue {
    let file = home.join("lab-config.json");
    let mut cfg = JsonValue::obj(vec![
        ("maxEditors", JsonValue::Int(2)),
        ("leaseMaxSec", JsonValue::Int(120)),
        ("waitSec", JsonValue::Int(600)),
        ("openSpare", JsonValue::Str("auto".into())),
    ]);
    if let Ok(raw) = fs::read_to_string(&file) {
        if let Ok(v) = parse_json(&raw) {
            if let Some(entries) = v.as_object() {
                for (k, val) in entries {
                    cfg.set(k.clone(), val.clone());
                }
            }
        }
    }
    cfg
}

pub fn write_lab_config(home: &Path, patch: &[(String, JsonValue)]) -> JsonValue {
    let mut cfg = read_lab_config(home);
    for (k, v) in patch {
        cfg.set(k.clone(), v.clone());
    }
    let file = home.join("lab-config.json");
    if let Some(p) = file.parent() {
        let _ = fs::create_dir_all(p);
    }
    let _ = fs::write(&file, format!("{}\n", cfg.to_pretty_string()));
    cfg
}

pub fn list_managed_processes(home: &Path) -> Vec<JsonValue> {
    let file = home.join("processes.json");
    let Ok(raw) = fs::read_to_string(&file) else {
        return Vec::new();
    };
    let Ok(v) = parse_json(&raw) else {
        return Vec::new();
    };
    let mut live = Vec::new();
    if let Some(entries) = v.as_object() {
        for (pid_str, info) in entries {
            let pid = pid_str
                .parse::<u32>()
                .ok()
                .or_else(|| info.get_i64("pid").and_then(|x| u32::try_from(x).ok()))
                .unwrap_or(0);
            if pid > 0 && pid_alive(pid) {
                let mut item = info.clone();
                item.set("pid", JsonValue::Int(pid as i64));
                live.push(item);
            }
        }
    }
    live
}

pub fn lab_ps_lines(home: &Path) -> Vec<String> {
    let procs = list_managed_processes(home);
    let mut lines = Vec::new();
    if procs.is_empty() {
        lines.push("no headless Unity started by UnityLab is running".into());
    } else {
        for x in &procs {
            let sess = x
                .get_str("session")
                .filter(|s| !s.is_empty())
                .map(|s| format!(" · session {s}"))
                .unwrap_or_default();
            let mb = x
                .get_i64("mb")
                .map(|m| m.to_string())
                .unwrap_or_else(|| "?".to_string());
            lines.push(format!(
                "PID {} · {} · {}{sess} · {mb} MB · since {}",
                x.get_i64("pid").unwrap_or(0),
                x.get_str("role").unwrap_or("editor"),
                x.get_str("project").unwrap_or("?"),
                x.get_str("started").unwrap_or("?")
            ));
        }
    }
    let cfg = read_lab_config(home);
    lines.push(format!(
        "limit: {} headless Editors (lab config --max N)",
        cfg.get_i64("maxEditors").unwrap_or(2)
    ));
    lines
}

fn read_labs(home: &Path) -> JsonValue {
    let file = home.join("labs.json");
    fs::read_to_string(&file)
        .ok()
        .and_then(|raw| parse_json(&raw).ok())
        .filter(|v| v.as_object().is_some())
        .unwrap_or_else(|| JsonValue::Object(Vec::new()))
}

fn save_lab(home: &Path, entry: JsonValue) {
    let mut labs = read_labs(home);
    if let Some(main) = entry.get_str("main") {
        labs.set(main.to_ascii_lowercase(), entry);
    }
    let file = home.join("labs.json");
    if let Some(p) = file.parent() {
        let _ = fs::create_dir_all(p);
    }
    let _ = fs::write(&file, format!("{}\n", labs.to_pretty_string()));
}

fn lab_of(home: &Path, main: &Path) -> Option<JsonValue> {
    let labs = read_labs(home);
    let key = norm_display(&real_path(main)).to_ascii_lowercase();
    labs.as_object()?.iter().find_map(|(k, v)| {
        if k.replace('\\', "/").to_ascii_lowercase() == key {
            Some(v.clone())
        } else {
            None
        }
    })
}

fn lab_sessions(entry: &JsonValue) -> Vec<JsonValue> {
    let Some(lab) = entry.get_str("lab") else {
        return Vec::new();
    };
    let sdir = Path::new(lab)
        .join("Library")
        .join("UnityLab")
        .join("lab")
        .join("sessions");
    let Ok(entries) = fs::read_dir(&sdir) else {
        return Vec::new();
    };
    let mut out = Vec::new();
    for e in entries.flatten() {
        if !e.file_type().map(|t| t.is_dir()).unwrap_or(false) {
            continue;
        }
        let info_p = e.path().join("session.json");
        if let Ok(raw) = fs::read_to_string(&info_p) {
            if let Ok(mut v) = parse_json(&raw) {
                let exists = v
                    .get_str("root")
                    .map(|r| Path::new(r).exists())
                    .unwrap_or(false);
                v.set("exists", JsonValue::Bool(exists));
                out.push(v);
            }
        }
    }
    out
}

pub fn lab_report(home: &Path) -> Vec<String> {
    let labs = read_labs(home);
    let Some(entries) = labs.as_object() else {
        return vec!["no shared labs configured (create one with `lab create --game <project>`)".into()];
    };
    if entries.is_empty() {
        return vec!["no shared labs configured (create one with `lab create --game <project>`)".into()];
    }
    let mut lines = Vec::new();
    for (_, e) in entries {
        let main = e.get_str("main").unwrap_or("?");
        let lab = e.get_str("lab").unwrap_or("?");
        let base = e.get_str("base").unwrap_or("?");
        let short_base = &base[..base.len().min(9)];
        let st = probe_status(Path::new(lab), 1500);
        let state = match st {
            Some(ref s) => format!(
                "running (PID {}, bridge {})",
                s.get_i64("processId").unwrap_or(0),
                s.get_str("codeVersion").unwrap_or("?")
            ),
            None => "stopped".to_string(),
        };
        let sess = lab_sessions(e);
        lines.push(format!(
            "{main}\n  lab: {lab} · base {short_base} · {state} · {} session(s)",
            sess.len()
        ));
    }
    lines
}

fn run_git(cwd: &Path, args: &[&str]) -> Result<String, String> {
    let out = Command::new("git")
        .arg("-C")
        .arg(cwd)
        .args(args)
        .creation_flags(CREATE_NO_WINDOW)
        .output()
        .map_err(|e| format!("git spawn failed: {e}"))?;
    if !out.status.success() {
        return Err(format!(
            "git {} failed: {}",
            args.join(" "),
            String::from_utf8_lossy(&out.stderr).trim()
        ));
    }
    Ok(String::from_utf8_lossy(&out.stdout).into_owned())
}

pub fn cmd_lab(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let action = parsed.pos.get(1).map(|s| s.as_str()).unwrap_or("status");
    match action {
        "status" => {
            for l in lab_report(home) {
                println!("{l}");
            }
            NativeOutcome::Handled(0)
        }
        "ps" => {
            for l in lab_ps_lines(home) {
                println!("{l}");
            }
            NativeOutcome::Handled(0)
        }
        "config" => {
            let mut patch = Vec::new();
            if let Some(m) = parsed.get_str("max").and_then(|s| s.parse::<i64>().ok()) {
                patch.push(("maxEditors".into(), JsonValue::Int(m)));
            }
            if let Some(os) = parsed.get_str("open-spare") {
                let low = os.to_ascii_lowercase();
                let val = if low == "auto" {
                    JsonValue::Str("auto".into())
                } else {
                    JsonValue::Bool(low == "true" || low == "1")
                };
                patch.push(("openSpare".into(), val));
            } else if parsed.has_bool("open-spare") {
                patch.push(("openSpare".into(), JsonValue::Bool(true)));
            }
            let c = if patch.is_empty() {
                read_lab_config(home)
            } else {
                write_lab_config(home, &patch)
            };
            print_json_pretty(&c);
            NativeOutcome::Handled(0)
        }
        "kill" => {
            let Some(which) = parsed.pos.get(2).map(|s| s.as_str()) else {
                eprintln!("✘ lab kill <pid> | lab kill all");
                return NativeOutcome::Handled(1);
            };
            let procs: Vec<JsonValue> = list_managed_processes(home)
                .into_iter()
                .filter(|x| which == "all" || x.get_i64("pid").map(|p| p.to_string()) == Some(which.to_string()))
                .collect();
            if procs.is_empty() {
                eprintln!("✘ no headless Unity started by UnityLab with PID {which} (lab ps)");
                return NativeOutcome::Handled(1);
            }
            let mut exit_code = 0;
            for x in procs {
                let pid = x.get_i64("pid").unwrap_or(0);
                let role = x.get_str("role").unwrap_or("editor");
                let proj = x.get_str("project").unwrap_or("");
                let (mut ok, mut note) = stop_project_editor(Path::new(proj), false);
                if !ok && pid > 0 {
                    let _ = Command::new("taskkill")
                        .args(["/PID", &pid.to_string(), "/T", "/F"])
                        .creation_flags(CREATE_NO_WINDOW)
                        .output();
                    ok = true;
                    note = "killed (did not answer quit)".into();
                }
                if !ok {
                    exit_code = 1;
                }
                println!("{} PID {pid} {role} {proj}: {note}", if ok { "✔" } else { "✘" });
            }
            NativeOutcome::Handled(exit_code)
        }
        "create" => {
            let Some(main) = resolve_project_fast(parsed, cwd) else {
                eprintln!("✘ Need --game <main project>");
                return NativeOutcome::Handled(1);
            };
            let main = real_path(&main);
            if let Some(ex) = lab_of(home, &main) {
                eprintln!("✘ {} already has a lab: {}", norm_display(&main), ex.get_str("lab").unwrap_or("?"));
                return NativeOutcome::Handled(1);
            }
            let Some((top, common)) = git_info(&main) else {
                eprintln!("✘ {} is not in a git repository: worktree sessions need git", norm_display(&main));
                return NativeOutcome::Handled(1);
            };
            let top_s = norm_display(&top);
            let main_s = norm_display(&main);
            let sub = if main_s.len() > top_s.len() {
                main_s[top_s.len() + 1..].to_string()
            } else {
                String::new()
            };
            let lab_top = parsed
                .get_str("path")
                .map(|s| lexical_resolve(cwd, s))
                .unwrap_or_else(|| PathBuf::from(format!("{top_s}-lab")));
            if lab_top.exists() {
                eprintln!("✘ {} already exists: pass --path <new folder>", lab_top.display());
                return NativeOutcome::Handled(1);
            }
            let copy_lib = !parsed.has_bool("import") && main.join("Library").is_dir();
            if copy_lib && is_unity_lock_held(&main) {
                eprintln!("✘ the Editor of {} is open: close it so its Library can be copied, or pass --import", norm_display(&main));
                return NativeOutcome::Handled(1);
            }
            let base = match run_git(&main, &["rev-parse", "HEAD"]) {
                Ok(s) => s.trim().to_string(),
                Err(e) => {
                    eprintln!("✘ {e}");
                    return NativeOutcome::Handled(1);
                }
            };
            let t0 = Instant::now();
            if let Err(e) = run_git(&top, &["worktree", "add", "--detach", &lab_top.to_string_lossy(), &base]) {
                eprintln!("✘ {e}");
                return NativeOutcome::Handled(1);
            }
            let lab_dir = if sub.is_empty() {
                lab_top.clone()
            } else {
                lab_top.join(&sub)
            };
            if copy_lib {
                if let Err(e) = copy_library_robocopy(&main, &lab_dir) {
                    eprintln!("✘ {e}");
                    return NativeOutcome::Handled(1);
                }
            }
            let channel = if parsed.has_bool("dev") { "dev" } else { "current" };
            if let Ok(src) = source_for(root, channel) {
                let _ = place_copy(&lab_dir, &src);
            }
            save_lab(
                home,
                JsonValue::obj(vec![
                    ("main", JsonValue::Str(norm_display(&main))),
                    ("lab", JsonValue::Str(norm_display(&lab_dir))),
                    ("top", JsonValue::Str(top_s)),
                    ("labTop", JsonValue::Str(norm_display(&lab_top))),
                    ("common", JsonValue::Str(norm_display(&common))),
                    ("sub", JsonValue::Str(sub)),
                    ("base", JsonValue::Str(base)),
                    ("created", JsonValue::Str(utc_iso_now())),
                ]),
            );
            if !parsed.has_bool("no-up") {
                let uopts = UpOpts::default();
                let _ = unity_up(&lab_dir, root, home, &uopts, |m| println!("  {m}"));
            }
            println!(
                "✔ lab for {}: {} ({} s). Every git worktree of this repo now uses it.",
                norm_display(&main),
                norm_display(&lab_dir),
                t0.elapsed().as_secs()
            );
            NativeOutcome::Handled(0)
        }
        "up" | "down" | "sync" | "new" | "done" | "sessions" => {
            let Some(main) = resolve_project_fast(parsed, cwd) else {
                eprintln!("✘ Need --game <main project>");
                return NativeOutcome::Handled(1);
            };
            let Some(e) = lab_of(home, &main) else {
                eprintln!(
                    "✘ {} has no lab yet: unitylab lab create --game \"{}\"",
                    norm_display(&main),
                    norm_display(&main)
                );
                return NativeOutcome::Handled(1);
            };
            let lab_dir = PathBuf::from(e.get_str("lab").unwrap_or(""));
            match action {
                "up" => {
                    let mut uopts = UpOpts::default();
                    uopts.timeout_ms = parsed
                        .get_str("timeout")
                        .and_then(|s| s.parse::<u64>().ok())
                        .unwrap_or(1200)
                        * 1000;
                    match unity_up(&lab_dir, root, home, &uopts, |m| println!("  {m}")) {
                        Ok(u) => {
                            let cv = u.status.get_str("codeVersion").unwrap_or("?");
                            println!(
                                "✔ lab {} · {} · bridge {cv} · {} s",
                                if u.started { "started" } else { "already running" },
                                norm_display(&lab_dir),
                                u.ms / 1000
                            );
                            NativeOutcome::Handled(0)
                        }
                        Err(err) => {
                            eprintln!("✘ {err}");
                            NativeOutcome::Handled(1)
                        }
                    }
                }
                "down" => {
                    let (ok, note) = stop_project_editor(&lab_dir, false);
                    println!("{} {note}", if ok { "✔" } else { "✘" });
                    NativeOutcome::Handled(if ok { 0 } else { 1 })
                }
                "sync" => {
                    let target_ref = parsed.get_str("commit").unwrap_or("HEAD");
                    let target = match run_git(&main, &["rev-parse", target_ref]) {
                        Ok(s) => s.trim().to_string(),
                        Err(err) => {
                            eprintln!("✘ {err}");
                            return NativeOutcome::Handled(1);
                        }
                    };
                    if e.get_str("base") == Some(target.as_str()) {
                        println!("· lab already at {}", &target[..target.len().min(9)]);
                        return NativeOutcome::Handled(0);
                    }
                    let lab_top = PathBuf::from(e.get_str("labTop").unwrap_or(""));
                    if let Err(err) = run_git(&lab_top, &["checkout", "--detach", &target]) {
                        eprintln!("✘ {err}");
                        return NativeOutcome::Handled(1);
                    }
                    let mut updated = e.clone();
                    updated.set("base", JsonValue::Str(target.clone()));
                    save_lab(home, updated);
                    let mut copts = CompileOpts::default();
                    copts.hot = false;
                    copts.wait = true;
                    copts.timeout_ms = 1_800_000;
                    let cr = compile_project(&lab_dir, root, &copts);
                    match cr {
                        Ok(r) => {
                            let ok = r.get_bool("ok") != Some(false);
                            for l in compile_summary(&lab_dir, &r) {
                                println!("  {l}");
                            }
                            println!("✔ lab at {}", &target[..target.len().min(9)]);
                            NativeOutcome::Handled(if ok { 0 } else { 1 })
                        }
                        Err(err) => {
                            eprintln!("✘ {err}");
                            NativeOutcome::Handled(1)
                        }
                    }
                }
                "new" => {
                    let Some(name) = parsed.pos.get(2).map(|s| s.as_str()) else {
                        eprintln!("✘ lab new <name>: name of the session worktree");
                        return NativeOutcome::Handled(1);
                    };
                    let top = PathBuf::from(e.get_str("top").unwrap_or(""));
                    let base = e.get_str("base").unwrap_or("HEAD");
                    let dir = parsed
                        .get_str("path")
                        .map(|s| lexical_resolve(cwd, s))
                        .unwrap_or_else(|| PathBuf::from(format!("{}-{name}", norm_display(&top))));
                    if dir.exists() {
                        eprintln!("✘ {} already exists", dir.display());
                        return NativeOutcome::Handled(1);
                    }
                    let mut gargs: Vec<String> = vec!["worktree".into(), "add".into()];
                    if let Some(br) = parsed.get_str("branch") {
                        gargs.push("-b".into());
                        gargs.push(br.to_string());
                    } else {
                        gargs.push("--detach".into());
                    }
                    gargs.push(dir.to_string_lossy().into_owned());
                    gargs.push(base.to_string());
                    let grefs: Vec<&str> = gargs.iter().map(|s| s.as_str()).collect();
                    if let Err(err) = run_git(&top, &grefs) {
                        eprintln!("✘ {err}");
                        return NativeOutcome::Handled(1);
                    }
                    println!(
                        "✔ {} at {}",
                        norm_display(&dir),
                        &base[..base.len().min(9)]
                    );
                    NativeOutcome::Handled(0)
                }
                "done" => {
                    let Some(dir_arg) = parsed.pos.get(2) else {
                        eprintln!("✘ lab done <worktree folder>");
                        return NativeOutcome::Handled(1);
                    };
                    let top = PathBuf::from(e.get_str("top").unwrap_or(""));
                    let target = lexical_resolve(cwd, dir_arg);
                    let mut gargs = vec!["worktree", "remove"];
                    if parsed.has_bool("force") {
                        gargs.push("--force");
                    }
                    let target_s = target.to_string_lossy().into_owned();
                    gargs.push(&target_s);
                    if let Err(err) = run_git(&top, &gargs) {
                        eprintln!("✘ {err}");
                        return NativeOutcome::Handled(1);
                    }
                    println!("✔ removed worktree {}", norm_display(&target));
                    NativeOutcome::Handled(0)
                }
                "sessions" => {
                    for x in lab_sessions(&e) {
                        let exists = x.get_bool("exists") == Some(true);
                        let id = x.get_str("id").unwrap_or("?");
                        let rt = x.get_str("root").unwrap_or("?");
                        if parsed.has_bool("prune") && !exists {
                            let sdir = lab_dir
                                .join("Library")
                                .join("UnityLab")
                                .join("lab")
                                .join("sessions")
                                .join(id);
                            let _ = fs::remove_dir_all(&sdir);
                            println!("  removed {id} ({rt} is gone)");
                            continue;
                        }
                        println!(
                            "{id} · {rt}{} · used {}",
                            if exists { "" } else { " (gone)" },
                            x.get_str("lastUsed").unwrap_or("-")
                        );
                    }
                    NativeOutcome::Handled(0)
                }
                _ => NativeOutcome::Handled(1),
            }
        }
        _ => {
            eprintln!("✘ unknown action \"{action}\": lab create | up | down | status | ps | kill | sync | sessions | config");
            NativeOutcome::Handled(1)
        }
    }
}

// ---------- 4. New Unity Project Creation (new <folder>, MCP unity_new) ----------

fn find_unity_editor(preferred: Option<&str>) -> Result<(PathBuf, String), String> {
    let (min_maj, min_min) = (2021, 3);
    if let Some(pref) = preferred {
        let p = PathBuf::from(pref);
        if p.is_file() && pref.to_ascii_lowercase().ends_with(".exe") {
            let ver = p
                .parent()
                .and_then(|e| e.parent())
                .and_then(|v| v.file_name())
                .and_then(|n| n.to_str())
                .unwrap_or("unknown")
                .to_string();
            return Ok((p, ver));
        }
    }
    if preferred.is_none() {
        if let Ok(ue) = env::var("UNITY_EXE") {
            let p = PathBuf::from(ue.trim());
            if p.is_file() {
                let ver = p
                    .parent()
                    .and_then(|e| e.parent())
                    .and_then(|v| v.file_name())
                    .and_then(|n| n.to_str())
                    .unwrap_or("unknown")
                    .to_string();
                return Ok((p, ver));
            }
        }
    }
    let mut found: BTreeMap<String, PathBuf> = BTreeMap::new();
    let mut roots = vec![
        PathBuf::from(r"C:\Program Files\Unity\Hub\Editor"),
        PathBuf::from(r"C:\Program Files (x86)\Unity\Hub\Editor"),
    ];
    if let Ok(appdata) = env::var("APPDATA") {
        let hub = PathBuf::from(&appdata).join("UnityHub");
        if let Ok(raw) = fs::read_to_string(hub.join("secondaryInstallPath.json")) {
            if let Ok(JsonValue::Str(s)) = parse_json(&raw) {
                if !s.is_empty() {
                    roots.insert(0, PathBuf::from(s));
                }
            }
        }
        if let Ok(raw) = fs::read_to_string(hub.join("editors-v2.json")) {
            if let Ok(v) = parse_json(&raw) {
                if let Some(arr) = v.get("data").and_then(|d| d.as_array()) {
                    for item in arr {
                        let Some(ver) = item.get_str("version") else {
                            continue;
                        };
                        if !unity_version_ok(ver, min_maj, min_min) {
                            continue;
                        }
                        let loc = item
                            .get("location")
                            .and_then(|l| {
                                l.as_str()
                                    .or_else(|| l.as_array().and_then(|a| a.first()).and_then(|x| x.as_str()))
                            })
                            .unwrap_or("");
                        if !loc.is_empty() && Path::new(loc).is_file() {
                            found.entry(ver.to_string()).or_insert_with(|| PathBuf::from(loc));
                        }
                    }
                }
            }
        }
    }
    for r in roots {
        if let Ok(entries) = fs::read_dir(&r) {
            for e in entries.flatten() {
                if !e.file_type().map(|t| t.is_dir()).unwrap_or(false) {
                    continue;
                }
                let ver = e.file_name().to_string_lossy().into_owned();
                if !unity_version_ok(&ver, min_maj, min_min) {
                    continue;
                }
                let exe = e.path().join("Editor").join("Unity.exe");
                if exe.is_file() {
                    found.entry(ver).or_insert(exe);
                }
            }
        }
    }
    if let Some(pref) = preferred {
        if let Some(exe) = found.get(pref) {
            return Ok((exe.clone(), pref.to_string()));
        }
        let avail: Vec<&String> = found.keys().collect();
        return Err(format!(
            "Unity {pref} not found (installed: {})",
            if avail.is_empty() {
                "none".to_string()
            } else {
                avail.iter().map(|s| s.as_str()).collect::<Vec<_>>().join(", ")
            }
        ));
    }
    let Some((ver, exe)) = found.into_iter().next_back() else {
        return Err(format!(
            "No Unity Editor (>= {min_maj}.{min_min}) found. Install Unity via Unity Hub, pass --unity <version|Unity.exe>, or set UNITY_EXE."
        ));
    };
    Ok((exe, ver))
}

#[derive(Clone, Debug)]
pub struct NewProjectOpts {
    pub name: Option<String>,
    pub unity: Option<String>,
    pub dev: bool,
    pub pin: Option<String>,
    pub up: bool,
    pub full_packages: bool,
    pub timeout_ms: u64,
}

impl Default for NewProjectOpts {
    fn default() -> Self {
        Self {
            name: None,
            unity: None,
            dev: false,
            pin: None,
            up: true,
            full_packages: false,
            timeout_ms: 600_000,
        }
    }
}

pub fn new_project(
    folder: &Path,
    opts: &NewProjectOpts,
    root: &Path,
    home: &Path,
) -> Result<JsonValue, String> {
    let t0 = Instant::now();
    if folder.exists() {
        let non_empty = fs::read_dir(folder)
            .map(|mut it| it.next().is_some())
            .unwrap_or(false);
        if non_empty {
            return Err(format!("{} already exists and is not empty", folder.display()));
        }
    }
    let (_exe, unity_ver) = find_unity_editor(opts.unity.as_deref())?;
    let channel = if opts.dev {
        "dev".to_string()
    } else if let Some(ref p) = opts.pin {
        format!("pin:{p}")
    } else {
        "current".to_string()
    };
    let bridge_src = source_for(root, &channel)?;
    if !has_bridge_marker(&bridge_src) {
        return Err(format!("bridge source invalid: {}", bridge_src.display()));
    }

    // Reuse cached template if available (fast ~2s), else scaffold clean minimal Unity project
    let tmpl_key = format!(
        "{}{}",
        unity_ver,
        if opts.full_packages { "-full" } else { "-s2" }
    );
    let tmpl_dir = home.join("templates").join(&tmpl_key);
    let mut from_template = false;
    if tmpl_dir.join("ProjectSettings").join("ProjectVersion.txt").is_file() {
        copy_dir_filtered(&tmpl_dir, folder, false)?;
        from_template = true;
    } else {
        fs::create_dir_all(folder.join("Assets").join("Scenes"))
            .map_err(|e| format!("mkdir Assets failed: {e}"))?;
        fs::create_dir_all(folder.join("Packages"))
            .map_err(|e| format!("mkdir Packages failed: {e}"))?;
        fs::create_dir_all(folder.join("ProjectSettings"))
            .map_err(|e| format!("mkdir ProjectSettings failed: {e}"))?;

        let mut deps = Vec::new();
        let maj = unity_ver
            .split('.')
            .next()
            .and_then(|s| s.parse::<i32>().ok())
            .unwrap_or(6000);
        for pkg in TRIMMED_TEMPLATE_PACKAGES {
            let ver = match pkg {
                "com.unity.ugui" => if maj >= 2023 { "2.0.0" } else { "1.0.0" },
                "com.unity.test-framework" => if maj >= 6000 { "1.6.0" } else { "1.3.9" },
                _ => "1.0.0",
            };
            deps.push((pkg.to_string(), JsonValue::Str(ver.to_string())));
        }
        let manifest = JsonValue::obj(vec![("dependencies", JsonValue::Object(deps))]);
        fs::write(
            folder.join("Packages").join("manifest.json"),
            format!("{}\n", manifest.to_pretty_string()),
        )
        .map_err(|e| format!("write manifest.json failed: {e}"))?;
        fs::write(
            folder.join("ProjectSettings").join("ProjectVersion.txt"),
            format!("m_EditorVersion: {unity_ver}\n"),
        )
        .map_err(|e| format!("write ProjectVersion.txt failed: {e}"))?;
    }

    if let Some(ref pname) = opts.name {
        let ps_path = folder.join("ProjectSettings").join("ProjectSettings.asset");
        if let Ok(raw) = fs::read_to_string(&ps_path) {
            let mut updated = String::new();
            for line in raw.lines() {
                if line.trim_start().starts_with("productName:") {
                    updated.push_str(&format!("  productName: {pname}\n"));
                } else {
                    updated.push_str(line);
                    updated.push('\n');
                }
            }
            let _ = fs::write(&ps_path, updated);
        }
    }

    place_copy(folder, &bridge_src)?;
    let _ = git_hide(folder, false);
    update_installs_json(
        root,
        folder,
        Some(JsonValue::obj(vec![
            ("channel", JsonValue::Str(channel.clone())),
            ("installedAt", JsonValue::Str(utc_iso_now())),
        ])),
    );
    let _ = write_agent_docs(folder, root, false);

    let mut started = false;
    let mut status_v: Option<JsonValue> = None;
    if opts.up {
        let mut uopts = UpOpts::default();
        uopts.timeout_ms = opts.timeout_ms;
        let u = unity_up(folder, root, home, &uopts, |_| {})?;
        started = u.started;
        status_v = Some(u.status);
    }

    let mut out = JsonValue::obj(vec![
        ("ok", JsonValue::Bool(true)),
        ("project", JsonValue::Str(norm_display(folder))),
        ("unity", JsonValue::Str(unity_ver)),
        ("channel", JsonValue::Str(channel)),
        ("fromTemplate", JsonValue::Bool(from_template)),
        ("started", JsonValue::Bool(started)),
        ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
    ]);
    if let Some(st) = status_v {
        out.set("status", st);
    }
    Ok(out)
}

pub fn new_summary(r: &JsonValue) -> Vec<String> {
    if r.get_bool("ok") == Some(false) {
        return vec![format!("✘ {}", r.get_str("error").unwrap_or("new project failed"))];
    }
    let proj = r.get_str("project").unwrap_or("?");
    let ver = r.get_str("unity").unwrap_or("?");
    let ms = r.get_i64("ms").unwrap_or(0);
    let mode = if r.get_bool("started") == Some(true) {
        "headless Editor running"
    } else {
        "created (Editor not started)"
    };
    vec![format!(
        "✔ new Unity {ver} project at {proj} · {mode} · {:.1} s",
        (ms as f64) / 1000.0
    )]
}

pub fn cmd_new(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    if parsed.has_key("prepare-spare") {
        return NativeOutcome::Fallback;
    }
    let Some(folder_raw) = parsed.pos.get(1).map(|s| s.as_str()).or_else(|| parsed.get_str("game")) else {
        eprintln!("✘ Need <folder> (e.g. unitylab new C:\\Projects\\MyGame)");
        return NativeOutcome::Handled(1);
    };
    let folder = lexical_resolve(cwd, folder_raw);
    let mut opts = NewProjectOpts::default();
    opts.name = parsed.get_str("name").map(|s| s.to_string());
    opts.unity = parsed.get_str("unity").map(|s| s.to_string());
    opts.dev = parsed.has_bool("dev");
    opts.pin = parsed.get_str("pin").map(|s| s.to_string());
    opts.up = !parsed.has_bool("no-up");
    opts.full_packages = parsed.has_bool("full-packages");
    opts.timeout_ms = parsed
        .get_str("timeout")
        .and_then(|s| s.parse::<u64>().ok())
        .unwrap_or(600)
        * 1000;

    match new_project(&folder, &opts, root, home) {
        Ok(r) => {
            if parsed.has_bool("raw") {
                print_json_pretty(&r);
            } else {
                for l in new_summary(&r) {
                    println!("{l}");
                }
            }
            NativeOutcome::Handled(0)
        }
        Err(e) => {
            eprintln!("✘ {e}");
            NativeOutcome::Handled(1)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn shared_queue_status_and_release_stale_lease() {
        let dir = env::temp_dir().join(format!("unitylab-qtest-{}", crate::bridge::random_hex(4)));
        let sdir = data_dir(&dir).join("shared");
        let qdir = sdir.join("queue");
        let _ = fs::create_dir_all(&qdir);
        // Write a lease owned by an obviously dead PID (99999999)
        let lease = JsonValue::obj(vec![
            ("session", JsonValue::Str("dead-agent".into())),
            ("pid", JsonValue::Int(99999999)),
            ("cmd", JsonValue::Str("scenario".into())),
            ("since", JsonValue::Int(now_ms() - 5000)),
        ]);
        let _ = fs::write(sdir.join("lease.json"), lease.to_compact_string());
        let qitem = JsonValue::obj(vec![
            ("session", JsonValue::Str("dead-waiter".into())),
            ("pid", JsonValue::Int(99999998)),
            ("cmd", JsonValue::Str("compile".into())),
            ("since", JsonValue::Int(now_ms() - 2000)),
        ]);
        let _ = fs::write(qdir.join("0001-99999998.json"), qitem.to_compact_string());

        let st = shared_queue_status(&dir);
        assert!(st.get_str("text").unwrap().contains("STALE"));
        assert_eq!(st.get_i64("staleTickets"), Some(1));

        let rel = shared_release(&dir, false);
        assert!(rel.get("releasedLease").unwrap().get_str("session") == Some("dead-agent"));
        assert_eq!(rel.get("prunedTickets").unwrap().as_array().unwrap().len(), 1);
        assert!(shared_queue_status(&dir).get("activeHolder").unwrap().is_null());

        let _ = fs::remove_dir_all(&dir);
    }
}
