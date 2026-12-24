// Shared Bridge retry, long-poll waiting, UI snapshot/diff/#id lookup, and multi-view probe engine.
// Matches tools/client/bridge-rpc.mjs and tools/client/inspect.mjs.

use std::fs::{self, File};
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::thread;
use std::time::{Duration, Instant};

use crate::bridge::{
    self, data_dir, pid_alive, probe_status, random_hex, read_bridge_connection, BridgeError,
};
use crate::formatters::{check_summary, demangle, diff_ui, ui_summary};
use crate::json::{parse_json, JsonValue};

pub fn idle(s: &JsonValue) -> bool {
    s.get_bool("isCompiling") != Some(true) && s.get_bool("isUpdating") != Some(true)
}

fn bridge_instance_key(project: &Path) -> Option<String> {
    let conn = read_bridge_connection(project)?;
    Some(format!("{}:{}:{}", conn.process_id, conn.http_port, conn.bin_port))
}

pub fn record_bridge_caps(project: &Path, st: &JsonValue) {
    let Some(caps) = st.get("caps").and_then(|v| v.as_array()) else {
        return;
    };
    let Some(key) = bridge_instance_key(project) else {
        return;
    };
    let entry = JsonValue::obj(vec![
        ("key", JsonValue::Str(key)),
        ("mode", JsonValue::Str("modern".into())),
        ("caps", JsonValue::Array(caps.to_vec())),
    ]);
    let p = data_dir(project).join("bridge-caps.json");
    if let Some(parent) = p.parent() {
        let _ = fs::create_dir_all(parent);
    }
    let _ = fs::write(&p, entry.to_compact_string());
}

pub fn has_cap(project: &Path, cap: &str, status_opt: Option<&JsonValue>) -> bool {
    if let Some(s) = status_opt {
        if let Some(caps) = s.get("caps").and_then(|v| v.as_array()) {
            record_bridge_caps(project, s);
            return caps.iter().any(|c| c.as_str() == Some(cap));
        }
    }
    let cur_key = bridge_instance_key(project);
    let caps_path = data_dir(project).join("bridge-caps.json");
    if let Ok(raw) = fs::read_to_string(&caps_path) {
        if let Ok(v) = parse_json(&raw) {
            let key_match = match (&cur_key, v.get_str("key")) {
                (Some(ck), Some(sk)) => ck == sk,
                (None, _) => true,
                _ => false,
            };
            if key_match {
                if let Some(caps) = v.get("caps").and_then(|c| c.as_array()) {
                    return caps.iter().any(|c| c.as_str() == Some(cap));
                }
            }
        }
    }
    // Live-probe once when bridge-caps.json is absent or stale for this bridge instance
    if let Some(st) = probe_status(project, 1500) {
        if let Some(caps) = st.get("caps").and_then(|v| v.as_array()) {
            record_bridge_caps(project, &st);
            return caps.iter().any(|c| c.as_str() == Some(cap));
        }
    }
    false
}

/// Calls a Bridge endpoint with clean retry on transient reload disconnect (HTTP 503 / ECONNREFUSED
/// while Unity PID is alive). Returns `Err(BridgeError)` if Unity is not running or on non-retryable errors.
pub fn call_with_retry(
    project: &Path,
    cmd: &str,
    method: &str,
    body: Option<&JsonValue>,
    timeout_ms: u64,
    allow_retry: bool,
) -> Result<JsonValue, BridgeError> {
    let first = bridge::call_once(project, cmd, method, body, timeout_ms);
    let Err(err) = first else { return first };
    if !allow_retry {
        return Err(err);
    }
    let is_transient = matches!(
        err,
        BridgeError::NotConnected(_) | BridgeError::Http { reloading: true, .. }
    );
    if !is_transient {
        return Err(err);
    }
    // Only retry if the Unity Editor PID recorded in bridge.json is actually still alive (domain reload)
    let Some(conn) = read_bridge_connection(project) else {
        return Err(err);
    };
    if conn.process_id > 0 && !pid_alive(conn.process_id) {
        return Err(err);
    }
    let deadline = Instant::now() + Duration::from_millis(timeout_ms.min(20_000));
    let start = Instant::now();
    while Instant::now() < deadline {
        let sleep_ms = if start.elapsed().as_millis() < 3000 { 25 } else { 80 };
        thread::sleep(Duration::from_millis(sleep_ms));
        if let Some(s) = probe_status(project, 2500) {
            if s.get_str("codeVersion").is_some() {
                match bridge::call_once(project, cmd, method, body, timeout_ms) {
                    Ok(v) => return Ok(v),
                    Err(BridgeError::NotConnected(_))
                    | Err(BridgeError::Http { reloading: true, .. }) => continue,
                    Err(e2) => return Err(e2),
                }
            }
        }
        if let Some(c2) = read_bridge_connection(project) {
            if c2.process_id > 0 && !pid_alive(c2.process_id) {
                return Err(err);
            }
        }
    }
    Err(err)
}

#[allow(dead_code)]
pub struct WaitOutcome {
    pub ok: bool,
    pub status: Option<JsonValue>,
    pub ms: u64,
    pub error: Option<String>,
}

/// Port of tools/client/bridge-rpc.mjs:waitStatusOrBridge
pub fn wait_status_or_bridge(
    project: &Path,
    wait_body: &JsonValue,
    pred: impl Fn(&JsonValue) -> bool,
    timeout_ms: u64,
    interval_ms: u64,
) -> WaitOutcome {
    let t0 = Instant::now();
    let deadline = t0 + Duration::from_millis(timeout_ms.max(100));
    let mut use_wait2 = has_cap(project, "wait2", None);
    let mut last_st: Option<JsonValue> = None;

    while Instant::now() < deadline {
        let rem = deadline
            .saturating_duration_since(Instant::now())
            .as_millis() as u64;
        if use_wait2 {
            let slice = rem.min(1500).max(50);
            let mut body = wait_body.clone();
            body.set("timeoutMs", JsonValue::Int(slice as i64));
            match bridge::call_once(project, "wait", "POST", Some(&body), slice + 2000) {
                Ok(w) => {
                    if w.get_bool("ok") == Some(true) {
                        if w.get_bool("reloading") == Some(true) {
                            // Bridge is closing sockets for a Unity domain reload: keep wait2 enabled and reconnect quickly.
                            bridge::invalidate_bridge_cache(project);
                            thread::sleep(Duration::from_millis(25));
                            continue;
                        }
                        let st = w.get("status").or_else(|| w.get("lastStatus")).cloned();
                        if let Some(ref s) = st {
                            last_st = Some(s.clone());
                            if w.get_bool("matched") == Some(true) || w.get_bool("ready") == Some(true) || pred(s) {
                                return WaitOutcome {
                                    ok: true,
                                    status: st,
                                    ms: t0.elapsed().as_millis() as u64,
                                    error: None,
                                };
                            }
                        } else {
                            use_wait2 = false;
                        }
                    } else {
                        use_wait2 = false;
                    }
                }
                Err(BridgeError::Http { paused: true, message, .. })
                | Err(BridgeError::Http { license_error: true, message, .. }) => {
                    return WaitOutcome {
                        ok: false,
                        status: last_st,
                        ms: t0.elapsed().as_millis() as u64,
                        error: Some(message),
                    };
                }
                Err(BridgeError::Http { status: 400, .. })
                | Err(BridgeError::Http { status: 404, .. }) => {
                    use_wait2 = false;
                }
                Err(BridgeError::NotConnected(_))
                | Err(BridgeError::Http { reloading: true, .. }) => {
                    // Fast 25 ms reconnect cadence while Unity domain reloads
                    thread::sleep(Duration::from_millis(25));
                }
                Err(_) => {
                    thread::sleep(Duration::from_millis(interval_ms.clamp(15, 100)));
                }
            }
            continue;
        }

        if let Some(s) = probe_status(project, rem.min(2500).max(200)) {
            let matched = pred(&s);
            last_st = Some(s.clone());
            if matched {
                return WaitOutcome {
                    ok: true,
                    status: Some(s),
                    ms: t0.elapsed().as_millis() as u64,
                    error: None,
                };
            }
        }
        thread::sleep(Duration::from_millis(interval_ms.clamp(8, 250)));
    }

    WaitOutcome {
        ok: false,
        status: last_st,
        ms: t0.elapsed().as_millis() as u64,
        error: None,
    }
}

pub fn wait_playing(project: &Path, frames: i64, held: bool, timeout_ms: u64) -> WaitOutcome {
    let t0 = Instant::now();
    let wb = JsonValue::obj(vec![
        ("wantPlayReady", JsonValue::Bool(true)),
        ("wantHeld", JsonValue::Bool(held)),
    ]);
    let w = wait_status_or_bridge(
        project,
        &wb,
        |s| {
            s.get_bool("isPlaying") == Some(true)
                && idle(s)
                && s.get_bool("playReady") != Some(false)
                && (!held || s.get_bool("held") == Some(true))
        },
        timeout_ms,
        80,
    );
    if !w.ok {
        let has_err = w
            .status
            .as_ref()
            .and_then(|s| s.get_bool("hasCompileErrors"))
            .unwrap_or(false);
        let msg = w.error.unwrap_or_else(|| {
            format!(
                "not in Play after {} s{}",
                (timeout_ms + 500) / 1000,
                if has_err {
                    " (there are compile errors)"
                } else {
                    ""
                }
            )
        });
        return WaitOutcome {
            ok: false,
            status: w.status,
            ms: t0.elapsed().as_millis() as u64,
            error: Some(msg),
        };
    }
    if held {
        return WaitOutcome {
            ok: true,
            status: w.status,
            ms: t0.elapsed().as_millis() as u64,
            error: None,
        };
    }
    let Some(ref st) = w.status else {
        return WaitOutcome {
            ok: true,
            status: None,
            ms: t0.elapsed().as_millis() as u64,
            error: None,
        };
    };
    let Some(f0) = st.get_i64("frame") else {
        thread::sleep(Duration::from_millis(500));
        return WaitOutcome {
            ok: true,
            status: w.status,
            ms: t0.elapsed().as_millis() as u64,
            error: None,
        };
    };
    let target = f0 + frames;
    let frame_wait = if st.get_bool("isPaused") == Some(true) {
        5000
    } else {
        timeout_ms
            .saturating_sub(t0.elapsed().as_millis() as u64)
            .max(90_000)
    };
    let wb2 = JsonValue::obj(vec![("minFrame", JsonValue::Int(target))]);
    let f = wait_status_or_bridge(
        project,
        &wb2,
        |s| s.get_bool("isPlaying") == Some(true) && s.get_i64("frame").unwrap_or(-1) >= target,
        frame_wait,
        50,
    );
    if !f.ok {
        let got = f
            .status
            .as_ref()
            .and_then(|s| s.get_i64("frame"))
            .map(|n| n.to_string())
            .unwrap_or_else(|| "undefined".to_string());
        return WaitOutcome {
            ok: false,
            status: f.status,
            ms: t0.elapsed().as_millis() as u64,
            error: Some(
                f.error
                    .unwrap_or_else(|| format!("entered Play but frames are not advancing ({f0} -> {got}; paused?)")),
            ),
        };
    }
    WaitOutcome {
        ok: true,
        status: f.status,
        ms: t0.elapsed().as_millis() as u64,
        error: None,
    }
}

pub fn clear_kept_play(project: &Path) {
    let d = data_dir(project);
    let _ = fs::remove_file(d.join("scenario-kept-play.json"));
    let _ = fs::remove_file(d.join("play-keep.json"));
}

pub fn clear_play_owner(project: &Path) {
    let _ = fs::remove_file(data_dir(project).join("play-owner.json"));
}

pub fn wait_for_png_file(file: &Path, max_wait_ms: u64) -> i64 {
    let is_png = file
        .extension()
        .map(|e| e.to_string_lossy().eq_ignore_ascii_case("png"))
        .unwrap_or(false);
    const PNG_IEND: [u8; 12] = [0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];
    let mut prev_size: i64 = -1;
    let tries = ((max_wait_ms + 49) / 50).max(1);
    for _ in 0..tries {
        let now = fs::metadata(file).map(|m| m.len() as i64).unwrap_or(-1);
        if now >= 33 && is_png {
            if let Ok(mut f) = File::open(file) {
                if f.seek(SeekFrom::End(-12)).is_ok() {
                    let mut tail = [0u8; 12];
                    if f.read_exact(&mut tail).is_ok() && tail == PNG_IEND {
                        return now;
                    }
                }
            }
        }
        if now > 0 && now == prev_size {
            return now;
        }
        prev_size = now;
        thread::sleep(Duration::from_millis(50));
    }
    prev_size
}

fn ui_last_file(project: &Path) -> PathBuf {
    data_dir(project).join("ui-last.json")
}

/// Port of tools/client/inspect.mjs:uiSnapshot
pub fn ui_snapshot(
    project: &Path,
    mut body: JsonValue,
    compute_diff: bool,
) -> Result<JsonValue, BridgeError> {
    body.remove("diff");
    let mut r = call_with_retry(project, "ui", "POST", Some(&body), 120_000, true)?;
    if r.get_bool("ok") == Some(false) {
        return Ok(r);
    }
    let path = ui_last_file(project);
    let prev = if compute_diff {
        fs::read_to_string(&path)
            .ok()
            .and_then(|s| parse_json(&s).ok())
    } else {
        None
    };
    if compute_diff {
        if let Some(parent) = path.parent() {
            let _ = fs::create_dir_all(parent);
        }
        let tmp = PathBuf::from(format!(
            "{}.{}.{}.tmp",
            path.display(),
            std::process::id(),
            random_hex(3)
        ));
        let compact = r.to_compact_string();
        if fs::write(&tmp, compact.as_bytes()).is_ok() {
            if fs::rename(&tmp, &path).is_err() {
                let _ = fs::write(&path, compact.as_bytes());
                let _ = fs::remove_file(&tmp);
            }
        }
    }
    if let Some(p) = prev {
        if p.get_str("screen") == r.get_str("screen") {
            if let (Some(a), Some(b)) = (
                p.get("items").and_then(|v| v.as_array()),
                r.get("items").and_then(|v| v.as_array()),
            ) {
                let d = diff_ui(a, b);
                r.set("diff", d);
            }
        }
    }
    Ok(r)
}

/// Port of tools/client/inspect.mjs:withUiIds — resolves `#id` references from Library/UnityLab/ui-last.json.
pub fn with_ui_ids(project: &Path, mut body: JsonValue) -> Result<JsonValue, String> {
    let keys = ["at", "from", "to", "path"];
    let needs = keys.iter().any(|&k| match body.get(k) {
        Some(JsonValue::Str(s)) => s.starts_with('#'),
        Some(JsonValue::Object(_)) => body
            .get(k)
            .and_then(|o| o.get_str("path"))
            .map(|s| s.starts_with('#'))
            .unwrap_or(false),
        _ => false,
    });
    if !needs {
        return Ok(body);
    }
    let last = fs::read_to_string(ui_last_file(project))
        .ok()
        .and_then(|s| parse_json(&s).ok());
    let mut by_id = std::collections::HashMap::new();
    if let Some(items) = last
        .as_ref()
        .and_then(|v| v.get("items"))
        .and_then(|v| v.as_array())
    {
        for it in items {
            if let (Some(id), Some(p)) = (it.get_str("id"), it.get_str("path")) {
                by_id.insert(id.to_string(), p.to_string());
            }
        }
    }
    let resolve = |v: &str| -> Result<String, String> {
        if let Some(id) = v.strip_prefix('#') {
            by_id
                .get(id)
                .cloned()
                .ok_or_else(|| format!("{v} is not in the last ui snapshot: call ui again"))
        } else {
            Ok(v.to_string())
        }
    };
    for k in keys {
        if let Some(s) = body.get_str(k).map(|x| x.to_string()) {
            if s.starts_with('#') {
                body.set(k, JsonValue::Str(resolve(&s)?));
            }
        } else if let Some(mut sub) = body.get(k).filter(|v| v.as_object().is_some()).cloned() {
            if let Some(ps) = sub.get_str("path").map(|x| x.to_string()) {
                if ps.starts_with('#') {
                    sub.set("path", JsonValue::Str(resolve(&ps)?));
                    body.set(k, sub);
                }
            }
        }
    }
    Ok(body)
}

/// Port of tools/client/inspect.mjs:probeProject
pub fn probe_project(project: &Path, args: &JsonValue) -> Result<JsonValue, BridgeError> {
    let inc: Vec<String> = match args.get("include").and_then(|v| v.as_array()) {
        Some(a) if !a.is_empty() => a
            .iter()
            .filter_map(|x| x.as_str().map(|s| s.to_string()))
            .collect(),
        _ => {
            let mut d = vec!["status".to_string(), "tree".to_string()];
            if args.get("path").is_some() || args.get("asset").is_some() {
                d.push("get".to_string());
            }
            d.push("ui".to_string());
            d.push("logs".to_string());
            d
        }
    };

    let format_section = |kind: &str, r: &JsonValue| -> String {
        if r.get_bool("ok") == Some(false) {
            return format!("## {kind}\nERROR: {}", r.get_str("error").unwrap_or("failed"));
        }
        match kind {
            "status" => format!(
                "## status\nUnity {} · {} · scene {} · screen {} · compileErrors={} · hotApplied={}",
                r.get_str("unityVersion").unwrap_or(""),
                if r.get_bool("isPlaying") == Some(true) { "Play" } else { "Edit" },
                r.get_str("activeScene").filter(|s| !s.is_empty()).unwrap_or("?"),
                r.get_str("screen").filter(|s| !s.is_empty()).unwrap_or("?"),
                r.get_bool("hasCompileErrors") == Some(true),
                r.get_i64("hotApplied").unwrap_or(0)
            ),
            "tree" | "get" => format!("## {kind}\n{}", r.get_str("text").unwrap_or("")),
            "ui" => format!("## ui\n{}", ui_summary(r, false, 60).join("\n")),
            "check" => format!("## check\n{}", check_summary(r).join("\n")),
            "spy" => format!(
                "## spy\n{}",
                r.get_str("text")
                    .map(|s| s.to_string())
                    .unwrap_or_else(|| r.to_compact_string())
            ),
            "logs" => {
                let entries = r.get("entries").and_then(|v| v.as_array()).unwrap_or(&[]);
                if entries.is_empty() {
                    "## logs\n(no errors or warnings)".to_string()
                } else {
                    let lines: Vec<String> = entries
                        .iter()
                        .map(|e| {
                            format!(
                                "[{}] {}: {}",
                                e.get_i64("i").unwrap_or(0),
                                e.get_str("type").unwrap_or(""),
                                demangle(e.get_str("message").unwrap_or(""))
                            )
                        })
                        .collect();
                    format!("## logs\n{}", lines.join("\n"))
                }
            }
            _ => format!("## {kind}\n{}", r.to_compact_string()),
        }
    };

    let mut base_where: Vec<(String, JsonValue)> = Vec::new();
    for k in ["scene", "prefab", "asset"] {
        if let Some(v) = args.get(k) {
            base_where.push((k.to_string(), v.clone()));
        }
    }

    let mut ops: Vec<JsonValue> = Vec::new();
    let mut op_cmds: Vec<(&str, JsonValue)> = Vec::new();
    let mut kinds: Vec<String> = Vec::new();

    for kind in &inc {
        match kind.as_str() {
            "status" => {
                let b = JsonValue::Object(Vec::new());
                ops.push(JsonValue::obj(vec![("cmd", JsonValue::Str("status".into())), ("body", b.clone())]));
                op_cmds.push(("status", b));
                kinds.push(kind.clone());
            }
            "tree" => {
                let mut b = JsonValue::Object(base_where.clone());
                if let Some(v) = args.get("root") { b.set("root", v.clone()); }
                b.set("depth", JsonValue::Int(args.get_i64("depth").unwrap_or(6)));
                b.set("maxNodes", JsonValue::Int(args.get_i64("maxNodes").unwrap_or(200)));
                ops.push(JsonValue::obj(vec![("cmd", JsonValue::Str("tree".into())), ("body", b.clone())]));
                op_cmds.push(("tree", b));
                kinds.push(kind.clone());
            }
            "get" if args.get("path").is_some() || args.get("asset").is_some() => {
                let mut b = JsonValue::Object(base_where.clone());
                if let Some(v) = args.get("path") { b.set("path", v.clone()); }
                if let Some(v) = args.get("component") { b.set("component", v.clone()); }
                if args.get_bool("live") == Some(true) { b.set("live", JsonValue::Bool(true)); }
                b.set("maxLines", JsonValue::Int(200));
                ops.push(JsonValue::obj(vec![("cmd", JsonValue::Str("get".into())), ("body", b.clone())]));
                op_cmds.push(("get", b));
                kinds.push(kind.clone());
            }
            "ui" => {
                let mut b = JsonValue::Object(Vec::new());
                for k in ["scene", "prefab", "root"] {
                    if let Some(v) = args.get(k) { b.set(k, v.clone()); }
                }
                b.set("max", JsonValue::Int(100));
                ops.push(JsonValue::obj(vec![("cmd", JsonValue::Str("ui".into())), ("body", b.clone())]));
                op_cmds.push(("ui", b));
                kinds.push(kind.clone());
            }
            "check" => {
                let mut b = JsonValue::Object(base_where.clone());
                if let Some(v) = args.get("root") { b.set("root", v.clone()); }
                b.set("max", JsonValue::Int(80));
                ops.push(JsonValue::obj(vec![("cmd", JsonValue::Str("check".into())), ("body", b.clone())]));
                op_cmds.push(("check", b));
                kinds.push(kind.clone());
            }
            "spy" if args.get("path").is_some() => {
                let mut b = JsonValue::Object(base_where.clone());
                if let Some(v) = args.get("path") { b.set("path", v.clone()); }
                if let Some(v) = args.get("component") { b.set("component", v.clone()); }
                ops.push(JsonValue::obj(vec![("cmd", JsonValue::Str("spy".into())), ("body", b.clone())]));
                op_cmds.push(("spy", b));
                kinds.push(kind.clone());
            }
            "logs" => {
                let b = JsonValue::obj(vec![
                    ("types", JsonValue::Str("error,warning".into())),
                    ("limit", JsonValue::Int(20)),
                ]);
                ops.push(JsonValue::obj(vec![("cmd", JsonValue::Str("logs".into())), ("body", b.clone())]));
                op_cmds.push(("logs", b));
                kinds.push(kind.clone());
            }
            _ => {}
        }
    }

    if ops.len() > 1 && has_cap(project, "batch", None) {
        let batch_body = JsonValue::obj(vec![
            ("ops", JsonValue::Array(ops)),
            ("continueOnError", JsonValue::Bool(true)),
        ]);
        if let Ok(br) = call_with_retry(project, "batch", "POST", Some(&batch_body), 120_000, true) {
            if let Some(results) = br.get("results").and_then(|v| v.as_array()) {
                if results.len() == kinds.len() {
                    let sections: Vec<String> = kinds
                        .iter()
                        .zip(results.iter())
                        .map(|(k, res)| format_section(k, res))
                        .collect();
                    let mut out = JsonValue::obj(vec![
                        ("ok", JsonValue::Bool(true)),
                        ("batched", JsonValue::Bool(true)),
                        ("text", JsonValue::Str(sections.join("\n\n"))),
                    ]);
                    if let Some(ms) = br.get("ms") {
                        out.set("ms", ms.clone());
                    }
                    return Ok(out);
                }
            }
        }
    }

    let mut sections = Vec::with_capacity(kinds.len());
    for (k, (cmd_name, b)) in kinds.iter().zip(op_cmds.iter()) {
        let res = if k == "status" {
            call_with_retry(project, "status", "GET", None, 10_000, true)
        } else if k == "ui" {
            ui_snapshot(project, b.clone(), false)
        } else {
            call_with_retry(project, cmd_name, "POST", Some(b), 120_000, true)
        };
        match res {
            Ok(v) => sections.push(format_section(k, &v)),
            Err(e) => {
                // If first request failed due to closed Editor, propagate so caller can fallback/auto-up
                if sections.is_empty() && matches!(e, BridgeError::NotConnected(_)) {
                    return Err(e);
                }
                sections.push(format!("## {k}\nERROR: {e:?}"));
            }
        }
    }
    Ok(JsonValue::obj(vec![
        ("ok", JsonValue::Bool(true)),
        ("batched", JsonValue::Bool(false)),
        ("text", JsonValue::Str(sections.join("\n\n"))),
    ]))
}
