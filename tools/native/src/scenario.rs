// Native Rust multi-step Unity verification scenario engine (port of tools/client/scenario.mjs).
// Covers all 41 scenario actions, $var/${var} substitution, write/replace with SHA-256 ifSha,
// auto-compile & hot-patch batching, held & normal wait conditions, assert schema validation,
// snapshot/diff, shot with annotate/ref/golden, autoShot, failShot, FlightRecorder, kept-Play
// lease, OnDestroy post-stop log capture, keeprunning, scenario_summary, and CLI cmd_scenario.

use std::collections::{HashMap, HashSet};
use std::env;
use std::fs;
use std::io::{self, Read};
use std::path::{Path, PathBuf};
use std::thread;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use crate::bridge::{
    data_dir, has_active_shared_coordination, probe_status, read_bridge_connection,
};
use crate::bridge_wait::{
    call_with_retry, clear_kept_play, has_cap, idle, ui_snapshot, wait_playing,
    wait_status_or_bridge,
};
use crate::compile_full::{compile_project, compile_summary, edit_with_auto_compile, CompileOpts};
use crate::crypto::sha256;
use crate::errcodes::{describe_error, error_next_lines};
use crate::formatters::{
    check_summary, demangle, diff_ui, empty_logs_note, input_summary, plural, profile_summary,
    readable_stack, reload_summary, short, time_summary, ui_summary,
};
use crate::hotpatch;
use crate::json::{parse_json, JsonValue};
use crate::native_cmds::{norm_display, print_json_pretty, resolve_project_fast, NativeOutcome};
use crate::png_image::{annotate_png, compare_png, compare_ref_png, diff_summary, take_shot_full};
use crate::test_runner::{run_tests, test_summary, TestOpts};
use crate::watch_trace::{
    trace_method, trace_summary, watch_summary, watch_values, TraceOpts, WatchOpts,
};
use crate::{hex_lower, lexical_resolve, stdin_is_tty, ParsedArgs};

const SCENARIO_ACTIONS: [&str; 41] = [
    "compile",
    "reload",
    "play",
    "stop",
    "wait",
    "write",
    "replace",
    "watch",
    "trace",
    "click",
    "buttons",
    "eval",
    "assert",
    "snapshot",
    "diff",
    "shot",
    "logs",
    "gamesize",
    "tree",
    "get",
    "set",
    "edit",
    "check",
    "tap",
    "drag",
    "swipe",
    "pinch",
    "scroll",
    "pointer",
    "type",
    "inputaction",
    "gamepad",
    "hit",
    "time",
    "menu",
    "test",
    "cmd",
    "ui",
    "profile",
    "key",
    "safearea",
];

#[derive(Clone, Debug)]
pub struct ScenarioOpts {
    pub from: Option<i64>,
    pub keep_playing: bool,
    pub keep_on_fail: bool,
    pub stop_on_fail: bool,
    pub keep_minutes: Option<f64>,
    pub stop_on_error: bool,
    pub logs: String,
    pub auto_shot: bool,
    pub resume_cmd: Option<String>,
    pub strict: bool,
    pub analyze: Option<String>,
    pub no_analyze: bool,
    pub restart_play: Option<bool>,
    pub reenable: bool,
    pub keep_running: bool,
    pub auto_apply: bool,
}

impl Default for ScenarioOpts {
    fn default() -> Self {
        Self {
            from: None,
            keep_playing: false,
            keep_on_fail: true,
            stop_on_fail: false,
            keep_minutes: None,
            stop_on_error: true,
            logs: "error".into(),
            auto_shot: true,
            resume_cmd: None,
            strict: false,
            analyze: None,
            no_analyze: false,
            restart_play: None,
            reenable: true,
            keep_running: true,
            auto_apply: false,
        }
    }
}

fn parse_step(step: &JsonValue) -> Result<(String, JsonValue, JsonValue), String> {
    if let Some(s) = step.as_str() {
        return Ok((s.to_string(), JsonValue::Null, JsonValue::Object(Vec::new())));
    }
    let Some(entries) = step.as_object() else {
        return Err(format!(
            "a step must be a string or an object: {}",
            step.to_compact_string()
        ));
    };
    let mut found_action: Option<String> = None;
    let mut arg = JsonValue::Null;
    let mut opt_entries = Vec::new();
    for (k, v) in entries {
        if found_action.is_none() && SCENARIO_ACTIONS.contains(&k.as_str()) {
            found_action = Some(k.clone());
            arg = v.clone();
        } else {
            opt_entries.push((k.clone(), v.clone()));
        }
    }
    let Some(action) = found_action else {
        return Err(format!(
            "step has no action ({}): {}",
            SCENARIO_ACTIONS.join(", "),
            step.to_compact_string()
        ));
    };
    Ok((action, arg, JsonValue::Object(opt_entries)))
}

fn action_at(steps: &[JsonValue], idx: usize) -> Option<String> {
    steps.get(idx).and_then(|s| parse_step(s).ok()).map(|(a, _, _)| a)
}

fn is_true_str(s: &str) -> bool {
    s.trim().eq_ignore_ascii_case("true")
}

fn file_sha256(text: &str) -> String {
    hex_lower(&sha256(text.as_bytes()))
}

fn sha_mismatch(before: Option<&str>, if_sha: Option<&str>, rel: &str) -> Option<String> {
    let want = if_sha?.trim().to_ascii_lowercase();
    if want.is_empty() {
        return None;
    }
    let Some(cur) = before else {
        return Some(format!(
            "{rel} does not exist yet (expected sha prefix \"{want}\")"
        ));
    };
    let actual = file_sha256(cur);
    if !actual.starts_with(&want) {
        return Some(format!(
            "{rel} changed since read: expected sha prefix \"{want}\", actual \"{}\"",
            &actual[..8.min(actual.len())]
        ));
    }
    None
}

fn count_lines(s: &str) -> usize {
    if s.is_empty() {
        0
    } else {
        s.split('\n').count()
    }
}

fn changed_lines_summary(before: &str, after: &str) -> String {
    let bl = count_lines(before);
    let al = count_lines(after);
    if bl == al {
        format!("{al} lines")
    } else {
        format!("{bl} -> {al} lines")
    }
}

fn count_occurrences(haystack: &str, needle: &str) -> usize {
    if needle.is_empty() {
        return 0;
    }
    let mut count = 0usize;
    let mut pos = 0usize;
    while let Some(idx) = haystack[pos..].find(needle) {
        count += 1;
        pos += idx + needle.len();
    }
    count
}

fn line_similarity(a: &str, b: &str) -> f64 {
    if a == b {
        return 1.0;
    }
    let ac: Vec<char> = a.chars().collect();
    let bc: Vec<char> = b.chars().collect();
    let n = ac.len();
    let m = bc.len();
    if n == 0 || m == 0 {
        return 0.0;
    }
    let mut prev: Vec<usize> = (0..=m).collect();
    let mut cur = vec![0usize; m + 1];
    for i in 1..=n {
        cur[0] = i;
        for j in 1..=m {
            let cost = if ac[i - 1] == bc[j - 1] { 0 } else { 1 };
            cur[j] = (prev[j] + 1).min(cur[j - 1] + 1).min(prev[j - 1] + cost);
        }
        std::mem::swap(&mut prev, &mut cur);
    }
    1.0 - (prev[m] as f64) / (n.max(m) as f64)
}

fn replace_miss_hint(content: &str, old_str: &str) -> Option<String> {
    let norm = |s: &str| -> String {
        s.split_whitespace().collect::<Vec<_>>().join(" ")
    };
    let first_line = old_str
        .lines()
        .map(|l| norm(l))
        .find(|l| !l.is_empty())?;
    let needle: String = first_line.chars().take(400).collect();
    let mut best: Option<(usize, f64, String)> = None;
    for (i, raw) in content.lines().enumerate() {
        let l = norm(raw);
        if l.is_empty() || l.chars().count() > 400 {
            continue;
        }
        let r = line_similarity(&l, &needle);
        if best.as_ref().map(|b| r > b.1).unwrap_or(true) {
            best = Some((i, r, raw.trim().to_string()));
        }
    }
    let (i, r, text) = best?;
    if r < 0.5 {
        return None;
    }
    let preview = if text.chars().count() > 160 {
        format!("{}…", text.chars().take(160).collect::<String>())
    } else {
        text
    };
    Some(format!(
        "closest line {} ({}% similar to the first line of \"old\"): {preview}",
        i + 1,
        (r * 100.0).round() as i64
    ))
}

fn resolve_scenario_project_file(project: &Path, raw_file: &str) -> Result<(PathBuf, String), String> {
    let worker_meta = data_dir(project).join("worker.json");
    if let Ok(raw) = fs::read_to_string(&worker_meta) {
        if let Ok(v) = parse_json(&raw) {
            if let Some(src) = v.get_str("source") {
                return Err(format!(
                    "{} is a worker of {src}: write / replace is refused in a read-only worker (edit files in {src})",
                    project.display()
                ));
            }
        }
    }
    let trimmed = raw_file.trim();
    if trimmed.is_empty() {
        return Err("file path is required".into());
    }
    let root_norm = lexical_resolve(project, ".");
    let abs = lexical_resolve(&root_norm, trimmed);
    let root_s = norm_display(&root_norm).replace('\\', "/");
    let abs_s = norm_display(&abs).replace('\\', "/");
    let root_low = root_s.to_ascii_lowercase();
    let abs_low = abs_s.to_ascii_lowercase();
    let prefix = format!("{root_low}/");
    if !abs_low.starts_with(&prefix) || abs_low.len() <= prefix.len() {
        return Err(format!(
            "refused to write outside the project folder ({root_s}): {raw_file}"
        ));
    }
    let rel = abs_s[root_s.len() + 1..].to_string();
    let first_seg = rel.split('/').next().unwrap_or("");
    if first_seg.eq_ignore_ascii_case(".git") {
        return Err("refused to modify .git inside scenario".into());
    }
    // Check canonicalized existing ancestor to stop symlink escapes outside project root
    let mut cur = abs.clone();
    while cur.as_os_str().len() > root_norm.as_os_str().len() && !cur.exists() {
        if let Some(p) = cur.parent() {
            cur = p.to_path_buf();
        } else {
            break;
        }
    }
    if cur.exists() {
        if let (Ok(real_root), Ok(real_cur)) = (fs::canonicalize(&root_norm), fs::canonicalize(&cur)) {
            let rr = norm_display(&real_root).replace('\\', "/").to_ascii_lowercase();
            let rc = norm_display(&real_cur).replace('\\', "/").to_ascii_lowercase();
            if rc != rr && !rc.starts_with(&format!("{rr}/")) {
                return Err(format!(
                    "refused to write through a link outside the project folder ({root_s}): {raw_file}"
                ));
            }
        }
    }
    Ok((abs, rel))
}

fn interp_str(s: &str, vars: &HashMap<String, String>) -> String {
    if vars.is_empty() || !s.contains('$') {
        return s.to_string();
    }
    let bytes = s.as_bytes();
    let mut out = String::with_capacity(s.len());
    let mut i = 0usize;
    while i < bytes.len() {
        if bytes[i] == b'$' {
            if i + 1 < bytes.len() && bytes[i + 1] == b'{' {
                if let Some(end_rel) = s[i + 2..].find('}') {
                    let key = &s[i + 2..i + 2 + end_rel];
                    if !key.is_empty()
                        && (key.as_bytes()[0].is_ascii_alphabetic() || key.as_bytes()[0] == b'_')
                        && key.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_')
                    {
                        if let Some(val) = vars.get(key) {
                            out.push_str(val);
                            i = i + 2 + end_rel + 1;
                            continue;
                        }
                    }
                }
            } else if i + 1 < bytes.len()
                && (bytes[i + 1].is_ascii_alphabetic() || bytes[i + 1] == b'_')
            {
                let mut j = i + 2;
                while j < bytes.len() && (bytes[j].is_ascii_alphanumeric() || bytes[j] == b'_') {
                    j += 1;
                }
                let key = &s[i + 1..j];
                if let Some(val) = vars.get(key) {
                    out.push_str(val);
                    i = j;
                    continue;
                }
            }
        }
        let ch = s[i..].chars().next().unwrap();
        out.push(ch);
        i += ch.len_utf8();
    }
    out
}

fn interp_val(v: &JsonValue, vars: &HashMap<String, String>) -> JsonValue {
    if vars.is_empty() {
        return v.clone();
    }
    match v {
        JsonValue::Str(s) => JsonValue::Str(interp_str(s, vars)),
        JsonValue::Array(arr) => JsonValue::Array(arr.iter().map(|x| interp_val(x, vars)).collect()),
        JsonValue::Object(entries) => JsonValue::Object(
            entries
                .iter()
                .map(|(k, val)| (k.clone(), interp_val(val, vars)))
                .collect(),
        ),
        _ => v.clone(),
    }
}

fn json_val_to_str(v: &JsonValue) -> String {
    match v {
        JsonValue::Str(s) => s.clone(),
        JsonValue::Null => String::new(),
        _ => v.to_compact_string(),
    }
}

fn cmp_assert(actual: &str, spec: &JsonValue) -> Option<String> {
    let raw = actual.trim();
    let num = raw.parse::<f64>().ok().filter(|x| x.is_finite());
    let mut checked = 0usize;
    if let Some(eq) = spec.get("eq") {
        checked += 1;
        let want = json_val_to_str(eq);
        if raw != want.trim() {
            return Some(format!("expected \"{want}\", got \"{}\"", short(raw, 200)));
        }
    }
    if let Some(ne) = spec.get("ne") {
        checked += 1;
        let want = json_val_to_str(ne);
        if raw == want.trim() {
            return Some(format!("expected not \"{want}\", got \"{}\"", short(raw, 200)));
        }
    }
    if let Some(ct) = spec.get("contains") {
        checked += 1;
        let want = json_val_to_str(ct);
        if !raw.contains(&want) {
            return Some(format!(
                "expected to contain \"{want}\", got \"{}\"",
                short(raw, 200)
            ));
        }
    }
    if let Some(gt) = spec.get("gt").and_then(|v| v.as_f64()) {
        checked += 1;
        if !(num.map(|n| n > gt).unwrap_or(false)) {
            return Some(format!("expected > {gt}, got \"{}\"", short(raw, 200)));
        }
    }
    if let Some(gte) = spec.get("gte").and_then(|v| v.as_f64()) {
        checked += 1;
        if !(num.map(|n| n >= gte).unwrap_or(false)) {
            return Some(format!("expected >= {gte}, got \"{}\"", short(raw, 200)));
        }
    }
    if let Some(lt) = spec.get("lt").and_then(|v| v.as_f64()) {
        checked += 1;
        if !(num.map(|n| n < lt).unwrap_or(false)) {
            return Some(format!("expected < {lt}, got \"{}\"", short(raw, 200)));
        }
    }
    if let Some(lte) = spec.get("lte").and_then(|v| v.as_f64()) {
        checked += 1;
        if !(num.map(|n| n <= lte).unwrap_or(false)) {
            return Some(format!("expected <= {lte}, got \"{}\"", short(raw, 200)));
        }
    }
    if checked == 0 {
        let hint = if spec.get("expect").is_some() {
            "; got \"expect\", use \"eq\""
        } else {
            ""
        };
        return Some(format!(
            "assert schema error: missing comparison operator (valid: eq, ne, contains, gt, gte, lt, lte{hint})"
        ));
    }
    None
}

fn format_keep_duration(ms: u64) -> String {
    if ms >= 60_000 {
        let m = (ms as f64) / 60_000.0;
        if (m - m.round()).abs() < 1e-6 {
            format!("{} min", m.round() as i64)
        } else {
            format!("{:.2} min", m)
        }
    } else if ms >= 1_000 {
        let s = (ms as f64) / 1_000.0;
        if (s - s.round()).abs() < 1e-6 {
            format!("{} s", s.round() as i64)
        } else {
            format!("{:.1} s", s)
        }
    } else {
        format!("{ms} ms")
    }
}

fn resolve_keep_play_minutes(explicit: Option<f64>) -> f64 {
    if let Some(m) = explicit {
        return if m.is_finite() && m >= 0.0 { m } else { 5.0 };
    }
    if let Ok(ev) = env::var("UNITYLAB_KEEP_PLAY_MINUTES") {
        if let Ok(v) = ev.trim().parse::<f64>() {
            if v.is_finite() && v >= 0.0 {
                return v;
            }
        }
    }
    5.0
}

fn has_kept_play(project: &Path, st: Option<&JsonValue>) -> bool {
    let p = data_dir(project).join("scenario-kept-play.json");
    let Ok(raw) = fs::read_to_string(&p) else {
        return false;
    };
    let Ok(v) = parse_json(&raw) else {
        return false;
    };
    if let Some(s) = st {
        let pid = s.get_i64("processId").unwrap_or(0);
        let kept_pid = v.get_i64("processId").unwrap_or(0);
        if pid > 0 && kept_pid > 0 && pid != kept_pid {
            return false;
        }
    }
    true
}

fn mark_kept_play(project: &Path, st: &JsonValue, ttl_ms: u64, failed_step: i64) {
    let now_ms = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0);
    let obj = JsonValue::obj(vec![
        ("processId", JsonValue::Int(st.get_i64("processId").unwrap_or(0))),
        ("domain", JsonValue::Int(st.get_i64("domain").unwrap_or(0))),
        ("at", JsonValue::Int(now_ms)),
        ("expiresAt", JsonValue::Int(now_ms + (ttl_ms as i64))),
        ("failedStep", JsonValue::Int(failed_step)),
    ]);
    let p = data_dir(project).join("scenario-kept-play.json");
    if let Some(parent) = p.parent() {
        let _ = fs::create_dir_all(parent);
    }
    let _ = fs::write(&p, obj.to_compact_string());
}

fn set_kept_play_lease(project: &Path, ttl_ms: u64) -> bool {
    let body = JsonValue::obj(vec![("ttlMs", JsonValue::Int(ttl_ms as i64))]);
    call_with_retry(project, "playlease", "POST", Some(&body), 5_000, false)
        .map(|r| r.get_bool("ok") != Some(false))
        .unwrap_or(false)
}

fn run_bridge_cmd(project: &Path, cmd_name: &str, extra: &[(String, JsonValue)], timeout_ms: u64) -> Result<JsonValue, String> {
    let mut entries = vec![("cmd".to_string(), JsonValue::Str(cmd_name.to_string()))];
    for (k, v) in extra {
        entries.push((k.clone(), v.clone()));
    }
    let body = JsonValue::Object(entries);
    call_with_retry(project, "cmd", "POST", Some(&body), timeout_ms, false).map_err(|e| format!("{e:?}"))
}

fn probe_go_state(project: &Path, go_path: &str) -> (bool, bool, bool) {
    let body = JsonValue::obj(vec![
        ("path", JsonValue::Str(go_path.to_string())),
        ("component", JsonValue::Str("GameObject".into())),
        ("props", JsonValue::Array(vec![JsonValue::Str("m_IsActive".into())])),
    ]);
    let Ok(r) = call_with_retry(project, "get", "POST", Some(&body), 15_000, true) else {
        return (false, false, false);
    };
    if r.get_bool("ok") == Some(false) {
        return (false, false, false);
    }
    let active_self = r.get_bool("activeSelf").unwrap_or_else(|| {
        r.get_str("text")
            .map(|t| t.contains("m_IsActive = true"))
            .unwrap_or(false)
    });
    let active_in_h = r.get_bool("activeInHierarchy").unwrap_or(active_self);
    (true, active_self, active_in_h)
}

fn ui_sig(u: &JsonValue) -> String {
    let Some(items) = u.get("items").and_then(|v| v.as_array()) else {
        return String::new();
    };
    let mut out = String::new();
    for it in items {
        out.push_str(it.get_str("id").unwrap_or(""));
        out.push('|');
        out.push_str(it.get_str("text").unwrap_or(""));
        out.push('|');
        if let Some(rect) = it.get("rect") {
            out.push_str(&rect.to_compact_string());
        }
        out.push('|');
        out.push(if it.get_bool("off") == Some(true) { '1' } else { '0' });
        out.push(if it.get_bool("hidden") == Some(true) { '1' } else { '0' });
        out.push(if it.get_bool("interactable") == Some(true) { '1' } else { '0' });
        out.push(';');
    }
    out
}

fn hit_summary_lines(r: &JsonValue) -> Vec<String> {
    if r.get_bool("ok") == Some(false) {
        return vec![format!("✘ {}", r.get_str("error").unwrap_or("hit test failed"))];
    }
    if let Some(t) = r.get_str("text").filter(|s| !s.is_empty()) {
        return t.lines().map(|l| l.to_string()).collect();
    }
    let mut lines = Vec::new();
    let mode = r.get_str("mode").unwrap_or("");
    if mode == "whyNoCollision" {
        lines.push(format!(
            "whyNoCollision [{}]: {} <-> {} · canCollide={} · canTrigger={}",
            r.get_str("dimension").unwrap_or("?"),
            r.get("a").and_then(|v| v.get_str("path")).unwrap_or("?"),
            r.get("b").and_then(|v| v.get_str("path")).unwrap_or("?"),
            r.get_bool("canCollide").unwrap_or(false),
            r.get_bool("canTrigger").unwrap_or(false)
        ));
        if let Some(reasons) = r.get("reasons").and_then(|v| v.as_array()) {
            for x in reasons {
                if let Some(s) = x.as_str() {
                    lines.push(format!("  - {s}"));
                }
            }
        }
        return lines;
    }
    let ui_hits = r.get("uiHits").and_then(|v| v.as_array()).unwrap_or(&[]);
    let phys_hits = r.get("physicsHits").and_then(|v| v.as_array()).unwrap_or(&[]);
    lines.push(format!(
        "hit: {} UI, {} physics",
        ui_hits.len(),
        phys_hits.len()
    ));
    for h in ui_hits.iter().take(10) {
        lines.push(format!(
            "  UI #{} {}",
            h.get_i64("rank").unwrap_or(0),
            h.get_str("path").unwrap_or("")
        ));
    }
    for p in phys_hits.iter().take(10) {
        lines.push(format!(
            "  [{}] {}",
            p.get_str("kind").unwrap_or(""),
            p.get_str("path").unwrap_or("")
        ));
    }
    lines
}

fn edit_summary_lines(r: &JsonValue) -> Vec<String> {
    if r.get_bool("ok") == Some(false) {
        let mut out = vec![format!("✘ {}", r.get_str("error").unwrap_or("edit failed"))];
        if let Some(t) = r.get_str("text").filter(|s| !s.is_empty()) {
            for l in t.lines() {
                out.push(format!("  {l}"));
            }
        }
        return out;
    }
    if let Some(t) = r.get_str("text").filter(|s| !s.is_empty()) {
        return t.lines().map(|l| l.to_string()).collect();
    }
    vec![format!(
        "edit ok ({} ms)",
        r.get_i64("ms").unwrap_or(0)
    )]
}

fn set_summary_lines(r: &JsonValue) -> Vec<String> {
    if r.get_bool("ok") == Some(false) {
        let mut out = vec![format!("✘ {}", r.get_str("error").unwrap_or("set failed"))];
        if let Some(t) = r.get_str("text").filter(|s| !s.is_empty()) {
            for l in t.lines() {
                out.push(format!("  {l}"));
            }
        }
        return out;
    }
    if let Some(t) = r.get_str("text").filter(|s| !s.is_empty()) {
        return t.lines().map(|l| l.to_string()).collect();
    }
    vec!["set ok".to_string()]
}

fn merge_arg_opt(arg: &JsonValue, opt: &JsonValue) -> JsonValue {
    let mut entries: Vec<(String, JsonValue)> = Vec::new();
    if let Some(oe) = opt.as_object() {
        for (k, v) in oe {
            entries.push((k.clone(), v.clone()));
        }
    }
    let mut out = JsonValue::Object(entries);
    if let Some(ae) = arg.as_object() {
        for (k, v) in ae {
            out.set(k, v.clone());
        }
    }
    out
}

fn mark_stale_compile(cr: &mut JsonValue, restart_play: Option<bool>) {
    if cr.get_bool("ok") != Some(false)
        && cr.get_bool("compileDeferred") == Some(true)
        && cr.get_bool("compiled") != Some(true)
    {
        cr.set("ok", JsonValue::Bool(false));
        let rp_note = if restart_play == Some(false) {
            " (restartPlay: false)"
        } else {
            ""
        };
        cr.set(
            "errors",
            JsonValue::Array(vec![JsonValue::Str(format!(
                "Unity deferred this compile until Play stops, so the next steps would run the OLD code{rp_note}: pass --restart-play (MCP restartPlay: true) to stop Play, compile and re-enter Play, or put the code edit before the play step"
            ))]),
        );
    }
}

struct SnapshotData {
    tree_lines: Option<Vec<String>>,
    ui_items: Option<Vec<JsonValue>>,
}

pub fn run_scenario(
    project: &Path,
    cwd: &Path,
    root: &Path,
    steps: &[JsonValue],
    opts: &ScenarioOpts,
) -> Result<JsonValue, String> {
    if steps.is_empty() {
        return Err("steps must be an array of steps".into());
    }
    let t0 = Instant::now();
    let resolved_keep_min = resolve_keep_play_minutes(opts.keep_minutes);
    let should_keep_on_fail = opts.keep_on_fail && !opts.stop_on_fail && resolved_keep_min > 0.0;

    let has_from = opts.from.is_some();
    let start_idx: usize = if let Some(n) = opts.from {
        if n < 1 || (n as usize) > steps.len() {
            return Err(format!(
                "from must be a 1-based step number between 1 and {} (got {n})",
                steps.len()
            ));
        }
        (n - 1) as usize
    } else {
        0
    };

    let mut out_ok = true;
    let out_error: Option<String> = None;
    let mut out_failed_step: Option<i64> = None;
    let mut out_steps: Vec<JsonValue> = Vec::new();
    let mut out_shots: Vec<String> = Vec::new();
    let mut out_warnings: Vec<JsonValue> = Vec::new();
    let mut out_notes: Vec<String> = Vec::new();
    let mut out_auto_shot: Option<String> = None;
    let mut out_fail_shot: Option<JsonValue> = None;
    let mut out_flight_recorder: Option<JsonValue> = None;
    let mut out_play_kept = false;
    let mut out_keep_timeout_ms: u64 = 0;
    let mut out_resume_cmd: Option<String> = None;

    let has_explicit_shot = (0..steps.len()).any(|idx| action_at(steps, idx).as_deref() == Some("shot"));
    let mut had_skipped_play = false;
    for i in 0..start_idx {
        match action_at(steps, i).as_deref() {
            Some("play") => had_skipped_play = true,
            Some("stop") => had_skipped_play = false,
            _ => {}
        }
    }

    let s_init = probe_status(project, 5_000);
    let s_init_playing = s_init
        .as_ref()
        .and_then(|s| s.get_bool("isPlaying"))
        .unwrap_or(false);

    if has_from {
        if !s_init_playing {
            return Ok(JsonValue::obj(vec![
                ("ok", JsonValue::Bool(false)),
                ("totalSteps", JsonValue::Int(steps.len() as i64)),
                ("from", JsonValue::Int((start_idx + 1) as i64)),
                (
                    "error",
                    JsonValue::Str(format!(
                        "cannot resume from step {}: Unity is not in Play mode (run the scenario without --from to start from step 1)",
                        start_idx + 1
                    )),
                ),
                ("steps", JsonValue::Array(Vec::new())),
                ("shots", JsonValue::Array(Vec::new())),
                ("logs", JsonValue::Array(Vec::new())),
                ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
                ("project", JsonValue::Str(norm_display(project))),
            ]));
        }
    } else {
        let mut has_play_before_stop = false;
        for i in 0..steps.len() {
            match action_at(steps, i).as_deref() {
                Some("stop") => break,
                Some("play") => {
                    has_play_before_stop = true;
                    break;
                }
                _ => {}
            }
        }
        if s_init_playing
            && (has_play_before_stop || (!opts.keep_playing && has_kept_play(project, s_init.as_ref())))
        {
            let _ = run_bridge_cmd(project, "stop", &[], 30_000);
        }
    }

    let first_action = action_at(steps, start_idx);
    let mut pending_edit_compile =
        matches!(first_action.as_deref(), Some("write" | "replace"));
    let mut written_assets: Vec<String> = Vec::new();
    let mut last_edit_step_num: i64 = 0;
    let mut pre_compile_aborted = false;

    if let Some(ref fa) = first_action {
        if fa != "compile" && !pending_edit_compile {
            let tc = Instant::now();
            let mut copts = CompileOpts::default();
            copts.wait = true;
            copts.if_changed = true;
            copts.strict = opts.strict;
            copts.analyze = opts.analyze.clone();
            copts.no_analyze = opts.no_analyze;
            copts.reenable = opts.reenable;
            copts.auto_apply = opts.auto_apply;
            if has_from {
                copts.require_hot = true;
            } else {
                copts.restart_play = opts.restart_play != Some(false);
            }
            match compile_project(project, root, &copts) {
                Err(e) => {
                    out_steps.push(JsonValue::obj(vec![
                        ("i", JsonValue::Int(0)),
                        ("auto", JsonValue::Bool(true)),
                        ("action", JsonValue::Str("compile".into())),
                        ("ok", JsonValue::Bool(false)),
                        ("error", JsonValue::Str(e)),
                        ("ms", JsonValue::Int(tc.elapsed().as_millis() as i64)),
                    ]));
                    out_ok = false;
                    out_failed_step.get_or_insert(0);
                    if opts.stop_on_error {
                        pre_compile_aborted = true;
                    }
                }
                Ok(mut cr) => {
                    if let Some(ws) = cr.get("warnings").and_then(|v| v.as_array()) {
                        out_warnings.extend(ws.iter().cloned());
                    }
                    mark_stale_compile(&mut cr, opts.restart_play);
                    if cr.get_bool("unchanged") != Some(true) {
                        let c_ok = cr.get_bool("ok") != Some(false);
                        let lines = compile_summary(project, &cr);
                        let head = lines.first().cloned().unwrap_or_default();
                        let text = lines.iter().take(25).cloned().collect::<Vec<_>>().join("\n");
                        let err_msg = if !c_ok {
                            Some(
                                cr.get("errors")
                                    .and_then(|e| e.as_array())
                                    .and_then(|a| a.first())
                                    .and_then(|x| x.as_str())
                                    .unwrap_or(&head)
                                    .to_string(),
                            )
                        } else {
                            None
                        };
                        let mut st = JsonValue::obj(vec![
                            ("i", JsonValue::Int(0)),
                            ("auto", JsonValue::Bool(true)),
                            ("action", JsonValue::Str("compile".into())),
                            ("ok", JsonValue::Bool(c_ok)),
                            ("text", JsonValue::Str(text)),
                            ("ms", JsonValue::Int(tc.elapsed().as_millis() as i64)),
                        ]);
                        if let Some(em) = err_msg {
                            st.set("error", JsonValue::Str(em));
                        }
                        if cr.get_bool("needsFullCompile") == Some(true) {
                            st.set("needsFullCompile", JsonValue::Bool(true));
                        }
                        out_steps.push(st);
                        if !c_ok {
                            out_ok = false;
                            out_failed_step.get_or_insert(0);
                            if opts.stop_on_error {
                                pre_compile_aborted = true;
                            }
                        }
                    }
                }
            }
        }
    }

    let step_needs_logs_mark = steps.iter().any(|st| {
        if let Ok((act, arg, opt)) = parse_step(st) {
            if act == "logs" {
                return true;
            }
            let o = merge_arg_opt(&arg, &opt);
            if act == "wait" && o.get("log").is_some() {
                return true;
            }
            if act == "assert"
                && (o.get("log").is_some() || o.get_bool("noConsoleErrors") == Some(true))
            {
                return true;
            }
        }
        false
    });

    let logs_mode = opts.logs.trim();
    let can_defer_error_logs_mark = !step_needs_logs_mark
        && logs_mode == "error"
        && s_init
            .as_ref()
            .and_then(|s| s.get_i64("logErrors"))
            .map(|n| n == 0)
            .unwrap_or(false)
        && s_init
            .as_ref()
            .and_then(|s| s.get_i64("logEventSeq"))
            .is_some();
    let needs_logs_mark = step_needs_logs_mark
        || (!logs_mode.is_empty() && logs_mode != "none" && !can_defer_error_logs_mark);
    let mark = if needs_logs_mark {
        let lb = JsonValue::obj(vec![("limit", JsonValue::Int(1))]);
        call_with_retry(project, "logs", "POST", Some(&lb), 10_000, true).ok()
    } else {
        None
    };
    let since = mark.as_ref().and_then(|m| m.get_i64("next")).unwrap_or(0);

    let may_run_play = s_init_playing
        || had_skipped_play
        || (0..steps.len()).any(|idx| action_at(steps, idx).as_deref() == Some("play"));
    let keep_run = opts.keep_running
        && env::var("UNITYLAB_KEEP_RUNNING").ok().as_deref() != Some("0")
        && may_run_play
        && call_with_retry(
            project,
            "keeprunning",
            "POST",
            Some(&JsonValue::obj(vec![("on", JsonValue::Bool(true))])),
            5_000,
            false,
        )
        .map(|r| r.get_bool("ok") != Some(false))
        .unwrap_or(false);

    let mut played = false;
    let mut vars: HashMap<String, String> = HashMap::new();
    let mut snapshots: HashMap<String, SnapshotData> = HashMap::new();

    let flush_edit_compile = |pending: &mut bool,
                              written_assets: &mut Vec<String>,
                              last_edit_step: i64,
                              played_now: bool,
                              out_steps: &mut Vec<JsonValue>,
                              out_warnings: &mut Vec<JsonValue>,
                              out_ok: &mut bool,
                              out_failed_step: &mut Option<i64>|
     -> bool {
        if !*pending {
            return true;
        }
        *pending = false;
        let tc = Instant::now();
        let _assets_batch: Vec<String> = written_assets.drain(..).collect();
        let mut copts = CompileOpts::default();
        copts.wait = true;
        copts.if_changed = true;
        copts.strict = opts.strict;
        copts.analyze = opts.analyze.clone();
        copts.no_analyze = opts.no_analyze;
        copts.reenable = opts.reenable;
        copts.auto_apply = opts.auto_apply;
        if has_from && !played_now {
            copts.require_hot = true;
        }
        if opts.restart_play == Some(true) {
            copts.restart_play = true;
        }
        match compile_project(project, root, &copts) {
            Err(e) => {
                out_steps.push(JsonValue::obj(vec![
                    ("i", JsonValue::Int(last_edit_step)),
                    ("auto", JsonValue::Bool(true)),
                    ("action", JsonValue::Str("compile (auto)".into())),
                    ("ok", JsonValue::Bool(false)),
                    ("error", JsonValue::Str(e)),
                    ("ms", JsonValue::Int(tc.elapsed().as_millis() as i64)),
                ]));
                *out_ok = false;
                out_failed_step.get_or_insert(if last_edit_step > 0 { last_edit_step } else { 1 });
                false
            }
            Ok(mut cr) => {
                if let Some(ws) = cr.get("warnings").and_then(|v| v.as_array()) {
                    out_warnings.extend(ws.iter().cloned());
                }
                mark_stale_compile(&mut cr, opts.restart_play);
                if cr.get_bool("unchanged") != Some(true) {
                    let c_ok = cr.get_bool("ok") != Some(false);
                    let lines = compile_summary(project, &cr);
                    let head = lines.first().cloned().unwrap_or_default();
                    let text = lines.iter().take(25).cloned().collect::<Vec<_>>().join("\n");
                    let err_msg = if !c_ok {
                        Some(
                            cr.get("errors")
                                .and_then(|e| e.as_array())
                                .and_then(|a| a.first())
                                .and_then(|x| x.as_str())
                                .unwrap_or(&head)
                                .to_string(),
                        )
                    } else {
                        None
                    };
                    let mut st = JsonValue::obj(vec![
                        ("i", JsonValue::Int(last_edit_step)),
                        ("auto", JsonValue::Bool(true)),
                        ("action", JsonValue::Str("compile (auto)".into())),
                        ("ok", JsonValue::Bool(c_ok)),
                        ("text", JsonValue::Str(text)),
                        ("ms", JsonValue::Int(tc.elapsed().as_millis() as i64)),
                    ]);
                    if let Some(em) = err_msg {
                        st.set("error", JsonValue::Str(em));
                    }
                    if cr.get_bool("needsFullCompile") == Some(true) {
                        st.set("needsFullCompile", JsonValue::Bool(true));
                    }
                    out_steps.push(st);
                    if !c_ok {
                        *out_ok = false;
                        out_failed_step
                            .get_or_insert(if last_edit_step > 0 { last_edit_step } else { 1 });
                        return false;
                    }
                }
                true
            }
        }
    };

    for idx in start_idx..steps.len() {
        if pre_compile_aborted || (!out_ok && opts.stop_on_error) {
            break;
        }
        let peek_act = action_at(steps, idx);
        if pending_edit_compile
            && !matches!(peek_act.as_deref(), Some("write" | "replace" | "compile"))
        {
            let ok_c = flush_edit_compile(
                &mut pending_edit_compile,
                &mut written_assets,
                last_edit_step_num,
                played,
                &mut out_steps,
                &mut out_warnings,
                &mut out_ok,
                &mut out_failed_step,
            );
            if !ok_c && opts.stop_on_error {
                break;
            }
        }

        let step_t0 = Instant::now();
        let step_num = (idx + 1) as i64;
        let parsed_step = parse_step(&steps[idx]);
        let mut st = match parsed_step {
            Err(e) => {
                let fallback_act = steps[idx]
                    .as_str()
                    .map(|s| s.to_string())
                    .or_else(|| {
                        steps[idx]
                            .as_object()
                            .and_then(|o| o.first())
                            .map(|(k, _)| k.clone())
                    })
                    .unwrap_or_else(|| "?".to_string());
                JsonValue::obj(vec![
                    ("i", JsonValue::Int(step_num)),
                    ("step", JsonValue::Int(step_num)),
                    ("action", JsonValue::Str(fallback_act)),
                    ("ok", JsonValue::Bool(false)),
                    ("error", JsonValue::Str(e)),
                ])
            }
            Ok((action, arg_in, opt_in)) => {
                let arg = interp_val(&arg_in, &vars);
                let opt = interp_val(&opt_in, &vars);
                let obj = merge_arg_opt(&arg, &opt);
                let save_as = obj
                    .get_str("saveAs")
                    .or_else(|| opt.get_str("saveAs"))
                    .map(|s| s.to_string());

                let mut res = execute_step(
                    &action,
                    &arg,
                    &opt,
                    &obj,
                    step_num,
                    steps,
                    project,
                    cwd,
                    root,
                    opts,
                    has_from,
                    since,
                    &mut played,
                    &mut pending_edit_compile,
                    &mut written_assets,
                    &mut last_edit_step_num,
                    &mut snapshots,
                    &mut out_shots,
                    &mut out_warnings,
                );
                let ok_step = res.get_bool("ok") != Some(false);
                if ok_step {
                    if let Some(sv_name) = save_as {
                        let sv = res
                            .get("_saveValue")
                            .or_else(|| res.get("result"))
                            .or_else(|| res.get("text"))
                            .map(json_val_to_str)
                            .unwrap_or_default();
                        vars.insert(sv_name, sv.trim().to_string());
                    }
                }
                res.remove("_saveValue");
                res.set("i", JsonValue::Int(step_num));
                res.set("step", JsonValue::Int(step_num));
                res.set("action", JsonValue::Str(action));
                res
            }
        };
        st.set("ms", JsonValue::Int(step_t0.elapsed().as_millis() as i64));
        let st_ok = st.get_bool("ok") != Some(false);
        out_steps.push(st);
        if !st_ok {
            out_ok = false;
            out_failed_step.get_or_insert(step_num);
            if opts.stop_on_error {
                break;
            }
        }
    }

    if (out_ok || !opts.stop_on_error) && pending_edit_compile {
        let _ = flush_edit_compile(
            &mut pending_edit_compile,
            &mut written_assets,
            last_edit_step_num,
            played,
            &mut out_steps,
            &mut out_warnings,
            &mut out_ok,
            &mut out_failed_step,
        );
    }

    let mut next_auto_idx = (steps.len() + 1) as i64;
    let need_after_status =
        s_init_playing || played || had_skipped_play || has_kept_play(project, s_init.as_ref());
    let s_after = if need_after_status {
        probe_status(project, 5_000)
    } else {
        s_init.clone()
    };
    let s_after_playing = s_after
        .as_ref()
        .and_then(|s| s.get_bool("isPlaying"))
        .unwrap_or(false);

    // Auto-shot on Play success when no explicit shot occurred
    if out_ok
        && opts.auto_shot
        && !has_explicit_shot
        && out_shots.is_empty()
        && (played || had_skipped_play)
        && s_after_playing
    {
        let ts = Instant::now();
        if let Ok(rs) = run_bridge_cmd(project, "playshot", &[], 30_000) {
            if rs.get_bool("ok") != Some(false) {
                if let Some(sh) = rs.get_str("shot").filter(|s| !s.is_empty()) {
                    out_shots.push(sh.to_string());
                    out_auto_shot = Some(sh.to_string());
                    let w = rs.get_i64("w").unwrap_or(0);
                    let h = rs.get_i64("h").unwrap_or(0);
                    let mode = rs.get_str("mode").unwrap_or("screen");
                    out_steps.push(JsonValue::obj(vec![
                        ("i", JsonValue::Int(next_auto_idx)),
                        ("auto", JsonValue::Bool(true)),
                        ("action", JsonValue::Str("shot (auto)".into())),
                        ("ok", JsonValue::Bool(true)),
                        ("text", JsonValue::Str(format!("{sh} ({w}x{h}, {mode})"))),
                        ("shot", JsonValue::Str(sh.to_string())),
                        ("ms", JsonValue::Int(ts.elapsed().as_millis() as i64)),
                    ]));
                    next_auto_idx += 1;
                }
            }
        }
    }

    let mut pending_lease_ttl_ms: u64 = 0;
    if !out_ok {
        if s_after_playing && opts.auto_shot {
            let first_fail_has_shot = out_steps
                .iter()
                .find(|s| s.get_bool("ok") == Some(false))
                .and_then(|s| s.get_str("shot"))
                .is_some();
            if !first_fail_has_shot {
                let tf = Instant::now();
                if let Ok(rf) = run_bridge_cmd(project, "playshot", &[], 30_000) {
                    if rf.get_bool("ok") != Some(false) {
                        if let Some(sh) = rf.get_str("shot").filter(|s| !s.is_empty()) {
                            out_shots.push(sh.to_string());
                            out_fail_shot = Some(JsonValue::obj(vec![
                                ("shot", JsonValue::Str(sh.to_string())),
                                ("w", rf.get("w").cloned().unwrap_or(JsonValue::Null)),
                                ("h", rf.get("h").cloned().unwrap_or(JsonValue::Null)),
                                ("ms", JsonValue::Int(tf.elapsed().as_millis() as i64)),
                            ]));
                        }
                    }
                }
            }
            let fr_body = JsonValue::obj(vec![
                ("frames", JsonValue::Int(30)),
                ("crash", JsonValue::Bool(true)),
            ]);
            if let Ok(fr) = call_with_retry(project, "recorder", "POST", Some(&fr_body), 5_000, false) {
                if fr.get_bool("ok") == Some(true) {
                    if let Some(txt) = fr.get_str("text").filter(|s| !s.is_empty()) {
                        out_flight_recorder = Some(JsonValue::obj(vec![
                            ("text", JsonValue::Str(txt.to_string())),
                            (
                                "hasCrashSnapshot",
                                JsonValue::Bool(fr.get_bool("hasCrashSnapshot") == Some(true)),
                            ),
                            (
                                "crashReason",
                                fr.get("crashReason").cloned().unwrap_or(JsonValue::Null),
                            ),
                        ]));
                    }
                }
            }
        }
        if s_after_playing {
            if !should_keep_on_fail {
                let ts = Instant::now();
                let r = run_bridge_cmd(project, "stop", &[], 30_000);
                let mut st_stop = JsonValue::obj(vec![
                    ("i", JsonValue::Int(next_auto_idx)),
                    ("auto", JsonValue::Bool(true)),
                    ("action", JsonValue::Str("stop (auto)".into())),
                    ("ms", JsonValue::Int(ts.elapsed().as_millis() as i64)),
                ]);
                match r {
                    Ok(v) => {
                        st_stop.set("ok", JsonValue::Bool(v.get_bool("ok") != Some(false)));
                        if let Some(t) = v.get_str("text") {
                            st_stop.set("text", JsonValue::Str(t.to_string()));
                        }
                        if let Some(e) = v.get_str("error") {
                            st_stop.set("error", JsonValue::Str(e.to_string()));
                        }
                    }
                    Err(e) => {
                        st_stop.set("ok", JsonValue::Bool(false));
                        st_stop.set("error", JsonValue::Str(e));
                    }
                }
                out_steps.push(st_stop);
                clear_kept_play(project);
                let _ = set_kept_play_lease(project, 0);
            } else {
                pending_lease_ttl_ms = ((resolved_keep_min * 60_000.0).round() as u64).max(200);
                let step_n = out_failed_step.unwrap_or(1);
                if let Some(ref sa) = s_after {
                    mark_kept_play(project, sa, pending_lease_ttl_ms, step_n);
                }
                out_play_kept = true;
                out_keep_timeout_ms = pending_lease_ttl_ms;
                out_resume_cmd = Some(match &opts.resume_cmd {
                    Some(rc) => format!("{rc} --from {step_n}"),
                    None => format!("unitylab scenario <steps.json> --from {step_n}"),
                });
            }
        }
    } else if !opts.keep_playing
        && (played || had_skipped_play || has_kept_play(project, s_after.as_ref()))
    {
        if s_after_playing {
            let ts = Instant::now();
            let r = run_bridge_cmd(project, "stop", &[], 30_000);
            let mut st_stop = JsonValue::obj(vec![
                ("i", JsonValue::Int(next_auto_idx)),
                ("auto", JsonValue::Bool(true)),
                ("action", JsonValue::Str("stop (auto)".into())),
                ("ms", JsonValue::Int(ts.elapsed().as_millis() as i64)),
            ]);
            match r {
                Ok(v) => {
                    st_stop.set("ok", JsonValue::Bool(v.get_bool("ok") != Some(false)));
                    if let Some(t) = v.get_str("text") {
                        st_stop.set("text", JsonValue::Str(t.to_string()));
                    }
                    if let Some(e) = v.get_str("error") {
                        st_stop.set("error", JsonValue::Str(e.to_string()));
                    }
                }
                Err(e) => {
                    st_stop.set("ok", JsonValue::Bool(false));
                    st_stop.set("error", JsonValue::Str(e));
                }
            }
            out_steps.push(st_stop);
        }
        clear_kept_play(project);
    } else if opts.keep_playing && has_kept_play(project, s_after.as_ref()) {
        clear_kept_play(project);
        let _ = set_kept_play_lease(project, 0);
    }

    // Re-capture final logs AFTER autoShot and stop (auto) to catch OnDestroy errors!
    let logs_types = if !logs_mode.is_empty() && logs_mode != "none" {
        logs_mode.to_string()
    } else {
        "none".to_string()
    };
    let mut out_logs: Vec<JsonValue> = Vec::new();
    let mut out_logs_total: i64 = 0;
    let mut out_logs_read = JsonValue::Str("skipped".into());
    let mut out_logs_error: Option<String> = None;

    if logs_types != "none" {
        let mut skipped_final = false;
        if can_defer_error_logs_mark {
            if let (Some(si), Some(se)) = (s_init.as_ref(), probe_status(project, 3_000)) {
                if se.get_str("codeVersion").is_some()
                    && se.get_i64("processId") == si.get_i64("processId")
                    && se.get_i64("domain") == si.get_i64("domain")
                    && se.get_i64("logErrors") == Some(0)
                    && se.get_i64("logEventSeq") == si.get_i64("logEventSeq")
                {
                    out_logs_total = se.get_i64("logCount").unwrap_or(0);
                    out_logs_read = JsonValue::Bool(true);
                    skipped_final = true;
                }
            }
        }
        if !skipped_final {
            let lb = JsonValue::obj(vec![
                ("since", JsonValue::Int(since)),
                ("types", JsonValue::Str(logs_types.clone())),
                ("limit", JsonValue::Int(30)),
                ("stack", JsonValue::Bool(!out_ok)),
            ]);
            match call_with_retry(project, "logs", "POST", Some(&lb), 30_000, true) {
                Ok(r) => {
                    if r.get_bool("ok") != Some(false) {
                        if let Some(entries) = r.get("entries").and_then(|v| v.as_array()) {
                            out_logs = entries.to_vec();
                            out_logs_total = r.get_i64("total").unwrap_or(0);
                            out_logs_read = JsonValue::Bool(true);
                        } else {
                            out_logs_read = JsonValue::Bool(false);
                            out_logs_error = Some(
                                r.get_str("error")
                                    .unwrap_or("bridge returned an invalid logs response")
                                    .to_string(),
                            );
                        }
                    } else {
                        out_logs_read = JsonValue::Bool(false);
                        out_logs_error = Some(
                            r.get_str("error")
                                .unwrap_or("bridge returned an invalid logs response")
                                .to_string(),
                        );
                    }
                }
                Err(e) => {
                    out_logs_read = JsonValue::Bool(false);
                    out_logs_error = Some(format!("{e:?}"));
                }
            }
        }
    }

    let keep_lease_armed = if pending_lease_ttl_ms > 0 {
        Some(set_kept_play_lease(project, pending_lease_ttl_ms))
    } else {
        None
    };

    let mut kept_running: Option<i64> = None;
    if keep_run {
        if let Ok(kr) = call_with_retry(
            project,
            "keeprunning",
            "POST",
            Some(&JsonValue::obj(vec![("on", JsonValue::Bool(false))])),
            5_000,
            false,
        ) {
            let restored = kr.get_i64("restored").unwrap_or(0);
            if restored > 0 {
                kept_running = Some(restored);
                out_notes.push(format!(
                    "the game set Time.timeScale = 0 {} when the Unity Editor lost focus (OnApplicationFocus(false)); UnityLab set it back so the steps kept running (keepRunning: false / --no-keep-running to let the game pause)",
                    plural(restored, "time")
                ));
            }
        }
    }

    let mut out = JsonValue::obj(vec![
        ("ok", JsonValue::Bool(out_ok)),
        ("totalSteps", JsonValue::Int(steps.len() as i64)),
        ("steps", JsonValue::Array(out_steps)),
        (
            "shots",
            JsonValue::Array(out_shots.into_iter().map(JsonValue::Str).collect()),
        ),
        ("logs", JsonValue::Array(out_logs)),
        ("logsTypes", JsonValue::Str(logs_types)),
        ("logsTotal", JsonValue::Int(out_logs_total)),
        ("logsRead", out_logs_read),
        ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
        ("project", JsonValue::Str(norm_display(project))),
    ]);
    if has_from {
        out.set("from", JsonValue::Int((start_idx + 1) as i64));
    }
    if let Some(fs) = out_failed_step {
        out.set("failedStep", JsonValue::Int(fs));
    }
    if let Some(err) = out_error {
        out.set("error", JsonValue::Str(err));
    }
    if !out_warnings.is_empty() {
        out.set("warnings", JsonValue::Array(out_warnings));
    }
    if !out_notes.is_empty() {
        out.set(
            "notes",
            JsonValue::Array(out_notes.into_iter().map(JsonValue::Str).collect()),
        );
    }
    if let Some(as_f) = out_auto_shot {
        out.set("autoShot", JsonValue::Str(as_f));
    }
    if let Some(fs_v) = out_fail_shot {
        out.set("failShot", fs_v);
    }
    if let Some(fr_v) = out_flight_recorder {
        out.set("flightRecorder", fr_v);
    }
    if out_play_kept {
        out.set("playKept", JsonValue::Bool(true));
        out.set("keepMinutes", JsonValue::Float(resolved_keep_min));
        out.set("keepTimeoutMs", JsonValue::Int(out_keep_timeout_ms as i64));
        if let Some(rc) = out_resume_cmd {
            out.set("resumeCmd", JsonValue::Str(rc));
        }
    }
    if let Some(kla) = keep_lease_armed {
        out.set("keepLeaseArmed", JsonValue::Bool(kla));
    }
    if let Some(le) = out_logs_error {
        out.set("logsError", JsonValue::Str(le));
    }
    if let Some(kr) = kept_running {
        out.set("keptRunning", JsonValue::Int(kr));
    }
    Ok(out)
}

#[allow(clippy::too_many_arguments)]
fn execute_step(
    action: &str,
    arg: &JsonValue,
    opt: &JsonValue,
    obj: &JsonValue,
    step_num: i64,
    steps: &[JsonValue],
    project: &Path,
    cwd: &Path,
    root: &Path,
    opts: &ScenarioOpts,
    has_from: bool,
    since: i64,
    played: &mut bool,
    pending_edit_compile: &mut bool,
    written_assets: &mut Vec<String>,
    last_edit_step_num: &mut i64,
    snapshots: &mut HashMap<String, SnapshotData>,
    out_shots: &mut Vec<String>,
    out_warnings: &mut Vec<JsonValue>,
) -> JsonValue {
    let fail = |msg: String| {
        JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("error", JsonValue::Str(msg)),
        ])
    };
    let ok_txt = |txt: String| {
        JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("text", JsonValue::Str(txt)),
        ])
    };

    match action {
        "write" => {
            let file = arg
                .as_str()
                .or_else(|| obj.get_str("file"))
                .or_else(|| opt.get_str("file"))
                .unwrap_or("");
            let Some(text) = obj.get_str("text").or_else(|| opt.get_str("text")) else {
                return fail("write requires string \"text\"".into());
            };
            let (abs, rel) = match resolve_scenario_project_file(project, file) {
                Ok(v) => v,
                Err(e) => return fail(e),
            };
            if let Some(parent) = abs.parent() {
                let _ = fs::create_dir_all(parent);
            }
            let before = fs::read_to_string(&abs).ok();
            let if_sha = obj.get_str("ifSha").or_else(|| opt.get_str("ifSha"));
            if let Some(stale) = sha_mismatch(before.as_deref(), if_sha, &rel) {
                return fail(stale);
            }
            let sha = file_sha256(text);
            let sha8 = &sha[..8];
            if before.as_deref() == Some(text) {
                return ok_txt(format!(
                    "{rel} unchanged (same text; not written, sha {sha8})"
                ));
            }
            if let Err(e) = fs::write(&abs, text) {
                return fail(format!("cannot write {rel}: {e}"));
            }
            let what = match before.as_deref() {
                None => format!("new file, {} lines", count_lines(text)),
                Some(b) => format!("overwrote: {}", changed_lines_summary(b, text)),
            };
            let low = rel.to_ascii_lowercase();
            if low.ends_with(".cs")
                || low.ends_with(".asmdef")
                || low.ends_with(".asmref")
                || low.ends_with(".rsp")
            {
                *pending_edit_compile = true;
                *last_edit_step_num = step_num;
            } else if low.starts_with("assets/") && !low.ends_with(".meta") {
                *pending_edit_compile = true;
                *last_edit_step_num = step_num;
                written_assets.push(rel.clone());
            }
            ok_txt(format!(
                "wrote {rel} ({} bytes; {what}; sha {sha8})",
                text.len()
            ))
        }
        "replace" => {
            let file = arg
                .as_str()
                .or_else(|| obj.get_str("file"))
                .or_else(|| opt.get_str("file"))
                .unwrap_or("");
            let Some(old_str) = obj
                .get_str("old")
                .or_else(|| opt.get_str("old"))
                .filter(|s| !s.is_empty())
            else {
                return fail("replace requires non-empty string \"old\"".into());
            };
            let Some(new_str) = obj.get_str("new").or_else(|| opt.get_str("new")) else {
                return fail("replace requires string \"new\"".into());
            };
            let all = obj.get_bool("all").or_else(|| opt.get_bool("all")).unwrap_or(false);
            let (abs, rel) = match resolve_scenario_project_file(project, file) {
                Ok(v) => v,
                Err(e) => return fail(e),
            };
            let Ok(content) = fs::read_to_string(&abs) else {
                return fail(format!("file not found: {rel}"));
            };
            let if_sha = obj.get_str("ifSha").or_else(|| opt.get_str("ifSha"));
            if let Some(stale) = sha_mismatch(Some(&content), if_sha, &rel) {
                return fail(stale);
            }
            let mut old_eff = old_str.to_string();
            let mut new_eff = new_str.to_string();
            let mut count = count_occurrences(&content, &old_eff);
            if count == 0 && !old_str.contains('\r') && old_str.contains('\n') && content.contains("\r\n") {
                let old_crlf = old_str.replace('\n', "\r\n");
                let c2 = count_occurrences(&content, &old_crlf);
                if c2 > 0 {
                    old_eff = old_crlf;
                    new_eff = new_str.replace("\r\n", "\n").replace('\n', "\r\n");
                    count = c2;
                }
            }
            if count == 0 {
                let hint = replace_miss_hint(&content, old_str)
                    .map(|h| format!("; {h}"))
                    .unwrap_or_default();
                return fail(format!(
                    "\"old\" snippet not found in {rel} (file was not modified){hint}"
                ));
            }
            if !all && count > 1 {
                return fail(format!(
                    "\"old\" matched {count} places in {rel}, expected 1 unique match (pass all: true to replace all; file was not modified)"
                ));
            }
            let first_idx = content.find(&old_eff).unwrap_or(0);
            let at_line = content[..first_idx].split('\n').count();
            let updated = if all {
                content.replace(&old_eff, &new_eff)
            } else {
                format!(
                    "{}{}{}",
                    &content[..first_idx],
                    new_eff,
                    &content[first_idx + old_eff.len()..]
                )
            };
            let line_delta = format!(
                "{} -> {} line(s)",
                count_lines(&old_eff),
                count_lines(&new_eff)
            );
            let sha = file_sha256(&updated);
            let sha8 = &sha[..8];
            if updated == content {
                return ok_txt(format!(
                    "{rel} unchanged (\"new\" equals \"old\" at line {at_line}; not written, sha {sha8})"
                ));
            }
            if let Err(e) = fs::write(&abs, &updated) {
                return fail(format!("cannot write {rel}: {e}"));
            }
            let low = rel.to_ascii_lowercase();
            if low.ends_with(".cs")
                || low.ends_with(".asmdef")
                || low.ends_with(".asmref")
                || low.ends_with(".rsp")
            {
                *pending_edit_compile = true;
                *last_edit_step_num = step_num;
            } else if low.starts_with("assets/") && !low.ends_with(".meta") {
                *pending_edit_compile = true;
                *last_edit_step_num = step_num;
                written_assets.push(rel.clone());
            }
            let occ = if all {
                format!("{count} occurrence(s)")
            } else {
                "1 match".to_string()
            };
            let first_note = if all && count > 1 { " (first)" } else { "" };
            ok_txt(format!(
                "replaced {occ} in {rel} at line {at_line}{first_note} ({line_delta}; sha {sha8})"
            ))
        }
        "compile" => {
            *pending_edit_compile = false;
            written_assets.clear();
            let mut copts = CompileOpts::default();
            copts.hot = obj.get_bool("hot") != Some(false);
            copts.wait = true;
            copts.strict = obj.get_bool("strict").unwrap_or(opts.strict);
            copts.analyze = obj
                .get_str("analyze")
                .map(|s| s.to_string())
                .or_else(|| opts.analyze.clone());
            copts.no_analyze = obj.get_bool("noAnalyze").unwrap_or(opts.no_analyze);
            copts.reenable = obj.get_bool("reenable").unwrap_or(opts.reenable);
            if has_from && !*played {
                copts.require_hot = true;
            }
            copts.restart_play = obj
                .get_bool("restartPlay")
                .unwrap_or(opts.restart_play == Some(true));
            let mut cr = match compile_project(project, root, &copts) {
                Ok(v) => v,
                Err(e) => return fail(e),
            };
            if let Some(ws) = cr.get("warnings").and_then(|v| v.as_array()) {
                out_warnings.extend(ws.iter().cloned());
            }
            mark_stale_compile(&mut cr, opts.restart_play);
            let c_ok = cr.get_bool("ok") != Some(false);
            let lines = compile_summary(project, &cr);
            let head = lines.first().cloned().unwrap_or_default();
            let text = lines.iter().take(25).cloned().collect::<Vec<_>>().join("\n");
            let mut res = JsonValue::obj(vec![
                ("ok", JsonValue::Bool(c_ok)),
                ("text", JsonValue::Str(text)),
            ]);
            if !c_ok {
                let err = cr
                    .get("errors")
                    .and_then(|e| e.as_array())
                    .and_then(|a| a.first())
                    .and_then(|x| x.as_str())
                    .unwrap_or(&head)
                    .to_string();
                res.set("error", JsonValue::Str(err));
            }
            if cr.get_bool("needsFullCompile") == Some(true) {
                res.set("needsFullCompile", JsonValue::Bool(true));
            }
            res
        }
        "play" => {
            if probe_status(project, 3_000)
                .and_then(|s| s.get_bool("isPlaying"))
                == Some(true)
            {
                let _ = run_bridge_cmd(project, "stop", &[], 30_000);
            }
            let mut pf_fixed: Option<f64> = obj.get_f64("fixed").filter(|&x| x > 0.0);
            let mut pf_seed: Option<i64> = obj.get_i64("seed");
            let mut pf_hold: bool = obj.get_bool("hold") != Some(false);
            if pf_fixed.is_none() {
                if let Some(next_step) = steps.get(step_num as usize) {
                    if let Ok((na, narg, _)) = parse_step(next_step) {
                        if na == "time" {
                            if let Some(fx) = narg.get_f64("fixed").filter(|&x| x > 0.0) {
                                pf_fixed = Some(fx);
                                pf_seed = narg.get_i64("seed");
                                pf_hold = narg.get_bool("hold") != Some(false);
                            }
                        }
                    }
                }
            }
            let mut extra: Vec<(String, JsonValue)> = Vec::new();
            if let Some(sc) = arg.as_str().or_else(|| obj.get_str("scene")) {
                extra.push(("scene".into(), JsonValue::Str(sc.to_string())));
            }
            if obj.get_bool("fresh") == Some(true) {
                extra.push(("fresh".into(), JsonValue::Bool(true)));
            }
            if let Some(fx) = pf_fixed {
                extra.push(("fixed".into(), JsonValue::Float(fx)));
                if let Some(sd) = pf_seed {
                    extra.push(("seed".into(), JsonValue::Int(sd)));
                }
                extra.push(("hold".into(), JsonValue::Bool(pf_hold)));
            }
            let frames = obj.get_i64("frames").unwrap_or(2);
            let r = match run_bridge_cmd(project, "play", &extra, 60_000) {
                Ok(v) => v,
                Err(e) => return fail(e),
            };
            if r.get_bool("ok") == Some(false) {
                return fail(r.get_str("error").unwrap_or("play failed").to_string());
            }
            if frames > 0 && r.get_bool("isPlaying") != Some(true) {
                let held = r.get_bool("holdArmed") == Some(true) || (pf_fixed.is_some() && pf_hold);
                let _ = wait_playing(project, frames, held, 30_000);
            }
            *played = true;
            clear_kept_play(project);
            ok_txt(r.get_str("text").unwrap_or("entered Play mode").to_string())
        }
        "stop" => {
            let r = match run_bridge_cmd(project, "stop", &[], 30_000) {
                Ok(v) => v,
                Err(e) => return fail(e),
            };
            if r.get_bool("ok") == Some(false) {
                return fail(r.get_str("error").unwrap_or("stop failed").to_string());
            }
            clear_kept_play(project);
            ok_txt(r.get_str("text").unwrap_or("stopped Play mode").to_string())
        }
        "wait" => {
            let mut w = obj.clone();
            if let Some(ms_num) = arg.as_f64() {
                w.set("ms", JsonValue::Float(ms_num));
            }
            let tw = Instant::now();
            let sh = probe_status(project, 3_000);
            if let Some(ref s) = sh {
                let held = s.get_bool("held") == Some(true);
                let playing = s.get_bool("isPlaying") == Some(true);
                let cdt = s.get_f64("captureDeltaTime").unwrap_or(0.0);
                if held && playing && cdt > 0.0 {
                    let fps = 1.0 / cdt;
                    let frames = (w.get_f64("frames").unwrap_or(0.0).round() as i64)
                        + ((w.get_f64("seconds").unwrap_or(0.0) * fps).round() as i64)
                        + (((w.get_f64("ms").unwrap_or(0.0) / 1000.0) * fps).round() as i64);
                    let sec = |n: i64| -> f64 { (((n as f64) / fps) * 1000.0).round() / 1000.0 };
                    let mut ran: i64 = 0;
                    if frames > 0 {
                        let t_sec = w.get_f64("timeoutSec").unwrap_or(((frames as f64) / fps * 3.0).max(60.0));
                        let tb = JsonValue::obj(vec![("advance", JsonValue::Int(frames))]);
                        match call_with_retry(project, "time", "POST", Some(&tb), (t_sec * 1000.0) as u64, false) {
                            Ok(a) if a.get_bool("ok") != Some(false) => {
                                ran = frames;
                            }
                            Ok(a) => return fail(a.get_str("error").unwrap_or("time advance failed").to_string()),
                            Err(e) => return fail(format!("{e:?}")),
                        }
                    }
                    if let Some(until) = w.get_str("until").filter(|x| !x.is_empty()) {
                        let chunk = ((fps / 10.0).round() as i64).max(1);
                        let max_frames = (w.get_f64("timeoutSec").unwrap_or(10.0) * fps).round() as i64;
                        let mut waited = 0i64;
                        let mut last;
                        loop {
                            match hotpatch::eval_csharp(project, root, until) {
                                Ok(r) if r.get_bool("ok") != Some(false) => {
                                    let res_s = r.get_str("result").unwrap_or("").to_string();
                                    if is_true_str(&res_s) {
                                        return ok_txt(format!(
                                            "true after {} s of game time ({} frames, checked every {chunk}): {until}",
                                            sec(ran + waited),
                                            ran + waited
                                        ));
                                    }
                                    last = res_s;
                                }
                                Ok(r) => {
                                    last = r.get_str("error").unwrap_or("eval failed").to_string();
                                }
                                Err(e) => return fail(format!("until failed: {e}")),
                            }
                            if waited >= max_frames {
                                return fail(format!(
                                    "{} s of game time passed, {until} still not true (last: {})",
                                    sec(waited),
                                    short(&last, 200)
                                ));
                            }
                            let tb = JsonValue::obj(vec![("advance", JsonValue::Int(chunk))]);
                            if let Ok(a) = call_with_retry(project, "time", "POST", Some(&tb), 30_000, false) {
                                if a.get_bool("ok") == Some(false) {
                                    return fail(a.get_str("error").unwrap_or("advance failed").to_string());
                                }
                            }
                            waited += chunk;
                        }
                    }
                    let has_decl = w.get_str("exists").is_some()
                        || w.get_str("gone").is_some()
                        || w.get_str("scene").is_some()
                        || w.get_str("log").is_some()
                        || w.get_str("text").is_some()
                        || w.get_bool("settled") == Some(true);
                    if has_decl {
                        let chunk = ((fps / 10.0).round() as i64).max(1);
                        let max_frames = (w.get_f64("timeoutSec").unwrap_or(10.0) * fps).round() as i64;
                        let mut waited = 0i64;
                        let mut prev_sig: Option<String> = None;
                        let mut last_scene = String::new();
                        loop {
                            if let Some(target) = w.get_str("exists").or_else(|| w.get_str("gone")) {
                                let (exists, _, _) = probe_go_state(project, target);
                                if if w.get_str("exists").is_some() { exists } else { !exists } {
                                    return ok_txt(format!(
                                        "{target} {} after {} s of game time (held)",
                                        if w.get_str("exists").is_some() { "appeared" } else { "disappeared" },
                                        sec(ran + waited)
                                    ));
                                }
                            } else if let Some(sc) = w.get_str("scene") {
                                last_scene = probe_status(project, 3_000)
                                    .and_then(|st| st.get_str("activeScene").map(|x| x.to_string()))
                                    .unwrap_or_default();
                                if !last_scene.is_empty()
                                    && last_scene.to_ascii_lowercase().contains(&sc.to_ascii_lowercase())
                                {
                                    return ok_txt(format!(
                                        "scene \"{last_scene}\" loaded after {} s of game time (held)",
                                        sec(ran + waited)
                                    ));
                                }
                            } else if let Some(lg) = w.get_str("log") {
                                let lb = JsonValue::obj(vec![
                                    ("since", JsonValue::Int(since)),
                                    ("types", JsonValue::Str("error,warning,log".into())),
                                    ("filter", JsonValue::Str(lg.to_string())),
                                    ("limit", JsonValue::Int(5)),
                                ]);
                                if let Ok(lr) = call_with_retry(project, "logs", "POST", Some(&lb), 10_000, true) {
                                    if let Some(first) = lr.get("entries").and_then(|e| e.as_array()).and_then(|a| a.first()) {
                                        return ok_txt(format!(
                                            "log matched \"{lg}\" after {} s of game time (held): {}",
                                            sec(ran + waited),
                                            short(first.get_str("message").unwrap_or(""), 160)
                                        ));
                                    }
                                }
                            } else if let Some(tx) = w.get_str("text") {
                                let want = tx.to_ascii_lowercase();
                                let ub = JsonValue::obj(vec![("max", JsonValue::Int(200))]);
                                if let Ok(u) = ui_snapshot(project, ub, false) {
                                    if let Some(hit) = u.get("items").and_then(|v| v.as_array()).and_then(|arr| {
                                        arr.iter().find(|it| {
                                            it.get_bool("off") != Some(true)
                                                && it.get_bool("hidden") != Some(true)
                                                && it.get_str("text").unwrap_or("").to_ascii_lowercase().contains(&want)
                                        })
                                    }) {
                                        return ok_txt(format!(
                                            "UI text \"{tx}\" appeared on {} after {} s of game time (held)",
                                            hit.get_str("path").unwrap_or(""),
                                            sec(ran + waited)
                                        ));
                                    }
                                }
                            } else if w.get_bool("settled") == Some(true) {
                                let ub = JsonValue::obj(vec![("max", JsonValue::Int(200))]);
                                if let Ok(u) = ui_snapshot(project, ub, false) {
                                    let cur = ui_sig(&u);
                                    if prev_sig.as_deref() == Some(cur.as_str()) {
                                        return ok_txt(format!(
                                            "UI settled after {} s of game time (held)",
                                            sec(ran + waited)
                                        ));
                                    }
                                    prev_sig = Some(cur);
                                }
                            }
                            if waited >= max_frames {
                                let what = if let Some(p) = w.get_str("exists") {
                                    format!("\"{p}\" never appeared")
                                } else if let Some(p) = w.get_str("gone") {
                                    format!("\"{p}\" is still present")
                                } else if let Some(sc) = w.get_str("scene") {
                                    format!("scene \"{sc}\" not loaded (active \"{}\")", if last_scene.is_empty() { "?" } else { &last_scene })
                                } else if let Some(lg) = w.get_str("log") {
                                    format!("no log matching \"{lg}\"")
                                } else if let Some(tx) = w.get_str("text") {
                                    format!("no visible UI text \"{tx}\"")
                                } else {
                                    "UI did not settle".to_string()
                                };
                                return fail(format!(
                                    "{} s of game time passed (held): {what}",
                                    sec(waited)
                                ));
                            }
                            let tb = JsonValue::obj(vec![("advance", JsonValue::Int(chunk))]);
                            let _ = call_with_retry(project, "time", "POST", Some(&tb), 30_000, false);
                            waited += chunk;
                        }
                    }
                    if frames == 0 {
                        return ok_txt("nothing to wait for (held: give frames, seconds, until, exists, gone, scene, log, text, or settled)".into());
                    }
                    return ok_txt(format!(
                        "game time +{} s = exactly {frames} frame(s) at fixed {} fps (held) · {} ms real time",
                        sec(frames),
                        (fps * 1000.0).round() / 1000.0,
                        tw.elapsed().as_millis()
                    ));
                }
            }

            if let Some(ms) = w.get_f64("ms").filter(|&x| x > 0.0) {
                thread::sleep(Duration::from_millis(ms.round() as u64));
            }
            let mut seconds_note = String::new();
            if let Some(secs) = w.get_f64("seconds").filter(|&x| x > 0.0) {
                let s0 = if w.get("ms").is_none()
                    && sh.as_ref().and_then(|s| s.get_bool("isPlaying")) == Some(true)
                    && sh.as_ref().and_then(|s| s.get_f64("gameTime")).is_some()
                {
                    sh.clone()
                } else {
                    probe_status(project, 5_000)
                };
                let (Some(gt0), true) = (
                    s0.as_ref().and_then(|s| s.get_f64("gameTime")),
                    s0.as_ref().and_then(|s| s.get_bool("isPlaying")) == Some(true),
                ) else {
                    return fail("wait seconds needs Play mode (and a bridge with status.gameTime)".into());
                };
                let target = gt0 + secs;
                let wb = JsonValue::obj(vec![
                    ("minGameTime", JsonValue::Float(target)),
                    ("allowNotPlaying", JsonValue::Bool(true)),
                ]);
                let lim_ms = (w.get_f64("timeoutSec").unwrap_or((secs * 3.0).max(30.0)) * 1000.0) as u64;
                let w_res = wait_status_or_bridge(
                    project,
                    &wb,
                    |s| s.get_bool("isPlaying") != Some(true) || s.get_f64("gameTime").unwrap_or(-1.0) >= target,
                    lim_ms,
                    30,
                );
                let (ok_w, st_opt) = (w_res.ok, w_res.status);
                if !ok_w {
                    let cur_gt = st_opt.as_ref().and_then(|s| s.get_f64("gameTime"));
                    let why = if st_opt.as_ref().and_then(|s| s.get_bool("isPaused")) == Some(true) {
                        "the Editor is paused (time { pause: false } / unpause)"
                    } else if st_opt.as_ref().and_then(|s| s.get_f64("timeScale")) == Some(0.0) {
                        "Time.timeScale is 0"
                    } else {
                        "paused, or timeScale 0?"
                    };
                    return fail(format!(
                        "game time did not reach +{secs} s ({gt0} -> {}): {why}",
                        cur_gt.map(|x| x.to_string()).unwrap_or_else(|| "?".into())
                    ));
                }
                if st_opt.as_ref().and_then(|s| s.get_bool("isPlaying")) != Some(true) {
                    return fail(format!(
                        "Play mode stopped before game time reached +{secs} s"
                    ));
                }
                seconds_note = format!(
                    "game time +{secs} s in {} ms real time",
                    tw.elapsed().as_millis()
                );
                let has_followup = w.get("frames").is_some()
                    || w.get_str("until").is_some()
                    || w.get_str("exists").is_some()
                    || w.get_str("gone").is_some()
                    || w.get_str("scene").is_some()
                    || w.get_str("log").is_some()
                    || w.get_str("text").is_some()
                    || w.get_bool("settled") == Some(true);
                if !has_followup {
                    return ok_txt(seconds_note);
                }
            }
            if let Some(frames) = w.get_i64("frames").filter(|&x| x > 0) {
                let s0 = if w.get("ms").is_none()
                    && sh.as_ref().and_then(|s| s.get_bool("isPlaying")) == Some(true)
                    && sh.as_ref().and_then(|s| s.get_i64("frame")).is_some()
                {
                    sh.clone()
                } else {
                    probe_status(project, 5_000)
                };
                let (Some(f0), true) = (
                    s0.as_ref().and_then(|s| s.get_i64("frame")),
                    s0.as_ref().and_then(|s| s.get_bool("isPlaying")) == Some(true),
                ) else {
                    return fail("wait frames needs Play mode (and a bridge with status.frame)".into());
                };
                let target_f = f0 + frames;
                let wb = JsonValue::obj(vec![("minFrame", JsonValue::Int(target_f))]);
                let lim_ms = (w.get_f64("timeoutSec").unwrap_or(30.0) * 1000.0) as u64;
                let w_res = wait_status_or_bridge(
                    project,
                    &wb,
                    |s| s.get_i64("frame").unwrap_or(-1) >= target_f,
                    lim_ms,
                    50,
                );
                let (ok_w, st_opt) = (w_res.ok, w_res.status);
                if !ok_w {
                    return fail(format!(
                        "frames did not advance by {frames} ({f0} -> {})",
                        st_opt
                            .as_ref()
                            .and_then(|s| s.get_i64("frame"))
                            .map(|x| x.to_string())
                            .unwrap_or_else(|| "?".into())
                    ));
                }
            }
            if let Some(until) = w.get_str("until").filter(|x| !x.is_empty()) {
                let limit_ms = (w.get_f64("timeoutSec").unwrap_or(10.0) * 1000.0) as u64;
                let mut last = String::new();
                while (tw.elapsed().as_millis() as u64) < limit_ms {
                    let Some(s) = probe_status(project, 3_000) else {
                        thread::sleep(Duration::from_millis(150));
                        continue;
                    };
                    if !idle(&s) {
                        thread::sleep(Duration::from_millis(150));
                        continue;
                    }
                    match hotpatch::eval_csharp(project, root, until) {
                        Ok(r) if r.get_bool("ok") != Some(false) => {
                            let res_s = r.get_str("result").unwrap_or("").to_string();
                            if is_true_str(&res_s) {
                                return ok_txt(format!(
                                    "true after {} ms: {until}",
                                    tw.elapsed().as_millis()
                                ));
                            }
                            last = res_s;
                        }
                        Ok(r) => {
                            last = r.get_str("error").unwrap_or("eval failed").to_string();
                        }
                        Err(e) => return fail(format!("until failed: {e}")),
                    }
                    thread::sleep(Duration::from_millis(150));
                }
                return fail(format!(
                    "{} s passed, {until} still not true (last: {})",
                    (limit_ms as f64) / 1000.0,
                    short(&last, 200)
                ));
            }
            if let Some(target) = w.get_str("exists").or_else(|| w.get_str("gone")) {
                let want_exists = w.get_str("exists").is_some();
                let limit_ms = (w.get_f64("timeoutSec").unwrap_or(10.0) * 1000.0) as u64;
                while (tw.elapsed().as_millis() as u64) < limit_ms {
                    let (exists, _, _) = probe_go_state(project, target);
                    if exists == want_exists {
                        return ok_txt(format!(
                            "{target} {} after {} ms",
                            if want_exists { "appeared" } else { "disappeared" },
                            tw.elapsed().as_millis()
                        ));
                    }
                    thread::sleep(Duration::from_millis(100));
                }
                return fail(format!(
                    "{} s passed: \"{target}\" {}",
                    (limit_ms as f64) / 1000.0,
                    if want_exists { "never appeared" } else { "is still present" }
                ));
            }
            if let Some(sc) = w.get_str("scene") {
                let want = sc.to_ascii_lowercase();
                let limit_ms = (w.get_f64("timeoutSec").unwrap_or(15.0) * 1000.0) as u64;
                if has_cap(project, "wait3", sh.as_ref()) {
                    let wb = JsonValue::obj(vec![("wantScene", JsonValue::Str(sc.to_string()))]);
                    let w_res = wait_status_or_bridge(
                        project,
                        &wb,
                        |s| {
                            s.get_str("activeScene")
                                .map(|a| a.to_ascii_lowercase().contains(&want))
                                .unwrap_or(false)
                        },
                        limit_ms,
                        100,
                    );
                    let (ok_w, st_opt) = (w_res.ok, w_res.status);
                    if ok_w {
                        return ok_txt(format!(
                            "scene \"{}\" loaded after {} ms",
                            st_opt.as_ref().and_then(|s| s.get_str("activeScene")).unwrap_or(sc),
                            tw.elapsed().as_millis()
                        ));
                    }
                    return fail(format!(
                        "{} s passed: expected scene matching \"{sc}\", active is \"{}\"",
                        (limit_ms as f64) / 1000.0,
                        st_opt.as_ref().and_then(|s| s.get_str("activeScene")).unwrap_or("?")
                    ));
                }
                let mut last_scene = String::new();
                while (tw.elapsed().as_millis() as u64) < limit_ms {
                    last_scene = probe_status(project, 3_000)
                        .and_then(|s| s.get_str("activeScene").map(|x| x.to_string()))
                        .unwrap_or_default();
                    if !last_scene.is_empty() && last_scene.to_ascii_lowercase().contains(&want) {
                        return ok_txt(format!(
                            "scene \"{last_scene}\" loaded after {} ms",
                            tw.elapsed().as_millis()
                        ));
                    }
                    thread::sleep(Duration::from_millis(120));
                }
                return fail(format!(
                    "{} s passed: expected scene matching \"{sc}\", active is \"{}\"",
                    (limit_ms as f64) / 1000.0,
                    if last_scene.is_empty() { "?" } else { &last_scene }
                ));
            }
            if let Some(lg) = w.get_str("log") {
                let limit_ms = (w.get_f64("timeoutSec").unwrap_or(15.0) * 1000.0) as u64;
                while (tw.elapsed().as_millis() as u64) < limit_ms {
                    let lb = JsonValue::obj(vec![
                        ("since", JsonValue::Int(since)),
                        ("types", JsonValue::Str("error,warning,log".into())),
                        ("filter", JsonValue::Str(lg.to_string())),
                        ("limit", JsonValue::Int(5)),
                    ]);
                    if let Ok(r) = call_with_retry(project, "logs", "POST", Some(&lb), 10_000, true) {
                        if let Some(first) = r.get("entries").and_then(|e| e.as_array()).and_then(|a| a.first()) {
                            return ok_txt(format!(
                                "log matched \"{lg}\" after {} ms: {}",
                                tw.elapsed().as_millis(),
                                short(first.get_str("message").unwrap_or(""), 160)
                            ));
                        }
                    }
                    thread::sleep(Duration::from_millis(150));
                }
                return fail(format!(
                    "{} s passed: no Console log matching \"{lg}\"",
                    (limit_ms as f64) / 1000.0
                ));
            }
            if let Some(tx) = w.get_str("text") {
                let want = tx.to_ascii_lowercase();
                let limit_ms = (w.get_f64("timeoutSec").unwrap_or(15.0) * 1000.0) as u64;
                while (tw.elapsed().as_millis() as u64) < limit_ms {
                    let ub = JsonValue::obj(vec![("max", JsonValue::Int(200))]);
                    if let Ok(u) = ui_snapshot(project, ub, false) {
                        if let Some(hit) = u.get("items").and_then(|v| v.as_array()).and_then(|arr| {
                            arr.iter().find(|it| {
                                it.get_bool("off") != Some(true)
                                    && it.get_bool("hidden") != Some(true)
                                    && it.get_str("text").unwrap_or("").to_ascii_lowercase().contains(&want)
                            })
                        }) {
                            return ok_txt(format!(
                                "UI text \"{tx}\" appeared on {} after {} ms",
                                hit.get_str("path").unwrap_or(""),
                                tw.elapsed().as_millis()
                            ));
                        }
                    }
                    thread::sleep(Duration::from_millis(150));
                }
                return fail(format!(
                    "{} s passed: no visible UI text matching \"{tx}\"",
                    (limit_ms as f64) / 1000.0
                ));
            }
            if w.get_bool("settled") == Some(true) {
                let limit_ms = (w.get_f64("timeoutSec").unwrap_or(10.0) * 1000.0) as u64;
                let mut prev: Option<String> = None;
                while (tw.elapsed().as_millis() as u64) < limit_ms {
                    let ub = JsonValue::obj(vec![("max", JsonValue::Int(200))]);
                    if let Ok(u) = ui_snapshot(project, ub, false) {
                        let cur = ui_sig(&u);
                        if prev.as_deref() == Some(cur.as_str()) {
                            return ok_txt(format!("UI settled after {} ms", tw.elapsed().as_millis()));
                        }
                        prev = Some(cur);
                    }
                    thread::sleep(Duration::from_millis(150));
                }
                return fail(format!(
                    "{} s passed: UI did not settle",
                    (limit_ms as f64) / 1000.0
                ));
            }
            if !seconds_note.is_empty() {
                ok_txt(format!(
                    "{seconds_note}; waited {} ms",
                    tw.elapsed().as_millis()
                ))
            } else {
                ok_txt(format!("waited {} ms", tw.elapsed().as_millis()))
            }
        }
        "click" => {
            let mut extra = Vec::new();
            if let Some(p) = arg.as_str().or_else(|| obj.get_str("path")) {
                extra.push(("path".into(), JsonValue::Str(p.to_string())));
            }
            match run_bridge_cmd(project, "click", &extra, 30_000) {
                Ok(r) if r.get_bool("ok") != Some(false) => {
                    ok_txt(r.get_str("text").unwrap_or("clicked").to_string())
                }
                Ok(r) => fail(r.get_str("error").unwrap_or("click failed").to_string()),
                Err(e) => fail(e),
            }
        }
        "ui" => {
            let diff = obj.get_bool("diff") != Some(false);
            match ui_snapshot(project, obj.clone(), diff) {
                Ok(r) if r.get_bool("ok") != Some(false) => {
                    let max = obj.get_i64("max").unwrap_or(80) as usize;
                    let changes = obj.get_bool("changes") == Some(true);
                    ok_txt(ui_summary(&r, changes, max).join("\n"))
                }
                Ok(r) => fail(r.get_str("error").unwrap_or("ui failed").to_string()),
                Err(e) => fail(format!("{e:?}")),
            }
        }
        "profile" => {
            let frames = arg.as_i64().or_else(|| obj.get_i64("frames")).unwrap_or(300);
            let mut body = JsonValue::obj(vec![("frames", JsonValue::Int(frames))]);
            if let Some(m) = obj.get("markers").filter(|v| v.as_array().is_some()) {
                body.set("markers", m.clone());
            }
            match call_with_retry(project, "profile", "POST", Some(&body), 180_000, false) {
                Ok(r) if r.get_bool("ok") != Some(false) => ok_txt(profile_summary(&r).join("\n")),
                Ok(r) => fail(r.get_str("error").unwrap_or("profile failed").to_string()),
                Err(e) => fail(format!("{e:?}")),
            }
        }
        "watch" => {
            let mut wopts = WatchOpts::default();
            if let Some(arr) = arg.as_array().or_else(|| obj.get("exprs").and_then(|v| v.as_array())) {
                wopts.exprs = arr.iter().filter_map(|x| x.as_str().map(|s| s.to_string())).collect();
            } else if let Some(s) = arg.as_str() {
                wopts.exprs = vec![s.to_string()];
            }
            wopts.frames = obj.get_i64("frames");
            wopts.seconds = obj.get_f64("seconds");
            wopts.every = obj.get_i64("every").unwrap_or(1);
            wopts.until = obj.get_str("until").map(|s| s.to_string());
            wopts.pause = obj.get_bool("pause") == Some(true);
            match watch_values(project, root, &wopts) {
                Ok(r) if r.get_bool("ok") != Some(false) => ok_txt(watch_summary(&r).join("\n")),
                Ok(r) => fail(r.get_str("error").unwrap_or("watch failed").to_string()),
                Err(e) => fail(e),
            }
        }
        "trace" => {
            let mut topts = TraceOpts::default();
            topts.method = arg
                .as_str()
                .or_else(|| obj.get_str("method"))
                .unwrap_or("")
                .to_string();
            topts.frames = obj.get_i64("frames");
            topts.seconds = obj.get_f64("seconds");
            topts.calls = obj.get_i64("calls");
            topts.args = obj.get_bool("args") != Some(false);
            topts.expr = obj.get_str("expr").map(|s| s.to_string());
            topts.max = obj.get_i64("max").or_else(|| obj.get_i64("maxCalls")).unwrap_or(50);
            match trace_method(project, root, &topts) {
                Ok(r) if r.get_bool("ok") != Some(false) => ok_txt(trace_summary(&r).join("\n")),
                Ok(r) => fail(r.get_str("error").unwrap_or("trace failed").to_string()),
                Err(e) => fail(e),
            }
        }
        "buttons" => {
            let mut extra = Vec::new();
            if let Some(f) = arg.as_str().or_else(|| obj.get_str("filter")) {
                extra.push(("filter".into(), JsonValue::Str(f.to_string())));
            }
            match run_bridge_cmd(project, "buttons", &extra, 30_000) {
                Ok(r) if r.get_bool("ok") != Some(false) => {
                    let mut lines = Vec::new();
                    if let Some(t) = r.get_str("text") {
                        lines.push(t.to_string());
                    }
                    if let Some(btns) = r.get("buttons").and_then(|v| v.as_array()) {
                        for b in btns {
                            let p = b.get_str("path").unwrap_or("");
                            let t = b.get_str("text").filter(|s| !s.is_empty());
                            if let Some(txt) = t {
                                lines.push(format!("{p}  \"{txt}\""));
                            } else {
                                lines.push(p.to_string());
                            }
                        }
                    }
                    ok_txt(lines.join("\n"))
                }
                Ok(r) => fail(r.get_str("error").unwrap_or("buttons failed").to_string()),
                Err(e) => fail(e),
            }
        }
        "eval" => {
            let code = arg
                .as_str()
                .or_else(|| obj.get_str("code"))
                .unwrap_or("");
            let r = match hotpatch::eval_csharp(project, root, code) {
                Ok(v) => v,
                Err(e) => return fail(e),
            };
            let mut log_lines: Vec<String> = Vec::new();
            if let Some(rn) = r.get_str("repairNote") {
                log_lines.push(rn.to_string());
            }
            if let Some(logs) = r.get("logs").and_then(|v| v.as_array()) {
                for l in logs {
                    if let Some(s) = l.as_str() {
                        log_lines.push(format!("log: {s}"));
                    }
                }
            }
            if r.get_bool("ok") == Some(false) {
                let mut err_parts = vec![demangle(r.get_str("error").unwrap_or("compile failed"))];
                if let Some(errs) = r.get("errors").and_then(|v| v.as_array()) {
                    for e in errs {
                        if let Some(s) = e.as_str() {
                            err_parts.push(s.to_string());
                        }
                    }
                }
                if let Some(st) = r.get_str("stack").filter(|s| !s.is_empty()) {
                    err_parts.push(readable_stack(project, st));
                }
                return JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(false)),
                    ("error", JsonValue::Str(err_parts.join("\n"))),
                    ("text", JsonValue::Str(log_lines.join("\n"))),
                ]);
            }
            let res_str = r
                .get("result")
                .map(json_val_to_str)
                .unwrap_or_default();
            let mut text_lines = log_lines;
            text_lines.push(short(&res_str, 600));
            let text = text_lines.join("\n");
            let want = opt.get("expect").or_else(|| obj.get("expect"));
            if let Some(w) = want {
                let ws = json_val_to_str(w);
                if res_str.trim() != ws.trim() {
                    return JsonValue::obj(vec![
                        ("ok", JsonValue::Bool(false)),
                        ("text", JsonValue::Str(text)),
                        (
                            "error",
                            JsonValue::Str(format!(
                                "expected \"{ws}\", got \"{}\"",
                                short(&res_str, 200)
                            )),
                        ),
                    ]);
                }
            }
            JsonValue::obj(vec![
                ("ok", JsonValue::Bool(true)),
                ("text", JsonValue::Str(text)),
                ("_saveValue", JsonValue::Str(res_str)),
            ])
        }
        "assert" => {
            let mut a = obj.clone();
            if let Some(s) = arg.as_str() {
                a.set("exists", JsonValue::Str(s.to_string()));
            }
            let mut checked = 0usize;
            let mut texts: Vec<String> = Vec::new();
            let mut save_val: Option<String> = None;

            if let Some(pth) = a
                .get_str("exists")
                .or_else(|| a.get_str("gone"))
                .or_else(|| a.get_str("active"))
            {
                checked += 1;
                let (exists, _, active_h) = probe_go_state(project, pth);
                let is_active = a.get_str("active").is_some();
                let is_gone = a.get_str("gone").is_some();
                let actual = if is_active { active_h } else { exists };
                let want = !is_gone;
                if actual != want {
                    let label = if is_active {
                        format!("active \"{pth}\"")
                    } else if !is_gone {
                        format!("exists \"{pth}\"")
                    } else {
                        format!("gone \"{pth}\"")
                    };
                    return fail(format!("assert {label}: expected \"{want}\", got \"{actual}\""));
                }
                texts.push(format!(
                    "assert {}: {pth}",
                    if is_active { "active" } else if !is_gone { "exists" } else { "gone" }
                ));
            }
            if let Some(sc) = a.get_str("scene") {
                if !(a.get_str("path").is_some() && a.get_str("prop").is_some()) {
                    checked += 1;
                    let cur = probe_status(project, 5_000)
                        .and_then(|s| s.get_str("activeScene").map(|x| x.to_string()))
                        .unwrap_or_default();
                    if !cur.to_ascii_lowercase().contains(&sc.to_ascii_lowercase()) {
                        return fail(format!(
                            "assert scene: expected \"{sc}\", got \"{}\"",
                            if cur.is_empty() { "(none)" } else { &cur }
                        ));
                    }
                    texts.push(format!("assert scene: {cur}"));
                }
            }
            if a.get_bool("noConsoleErrors") == Some(true) {
                checked += 1;
                let lb = JsonValue::obj(vec![
                    ("since", JsonValue::Int(since)),
                    ("types", JsonValue::Str("error".into())),
                    ("limit", JsonValue::Int(10)),
                ]);
                let r = match call_with_retry(project, "logs", "POST", Some(&lb), 15_000, true) {
                    Ok(v) => v,
                    Err(e) => return fail(format!("{e:?}")),
                };
                if r.get_bool("ok") == Some(false) {
                    return fail(r.get_str("error").unwrap_or("logs failed").to_string());
                }
                let entries = r.get("entries").and_then(|v| v.as_array()).unwrap_or(&[]);
                if !entries.is_empty() {
                    return fail(format!(
                        "expected \"0\" console errors, got \"{}\": {}",
                        entries.len(),
                        short(entries[0].get_str("message").unwrap_or(""), 200)
                    ));
                }
                texts.push("assert noConsoleErrors: 0 errors".into());
            }
            if let Some(lg) = a.get_str("log") {
                checked += 1;
                let lb = JsonValue::obj(vec![
                    ("since", JsonValue::Int(since)),
                    ("types", JsonValue::Str("error,warning,log".into())),
                    ("filter", JsonValue::Str(lg.to_string())),
                    ("limit", JsonValue::Int(5)),
                ]);
                let r = match call_with_retry(project, "logs", "POST", Some(&lb), 15_000, true) {
                    Ok(v) => v,
                    Err(e) => return fail(format!("{e:?}")),
                };
                if r.get_bool("ok") == Some(false) {
                    return fail(r.get_str("error").unwrap_or("logs failed").to_string());
                }
                let entries = r.get("entries").and_then(|v| v.as_array()).unwrap_or(&[]);
                if entries.is_empty() {
                    return fail(format!("expected log matching \"{lg}\", got \"none\""));
                }
                texts.push(format!("assert log \"{lg}\": matched ({})", entries.len()));
            }
            if let Some(ui_q) = a.get_str("ui") {
                checked += 1;
                let ub = JsonValue::obj(vec![("max", JsonValue::Int(200))]);
                let u = match ui_snapshot(project, ub, false) {
                    Ok(v) => v,
                    Err(e) => return fail(format!("{e:?}")),
                };
                if u.get_bool("ok") == Some(false) {
                    return fail(u.get_str("error").unwrap_or("ui failed").to_string());
                }
                let q = ui_q.to_ascii_lowercase();
                let hit = u.get("items").and_then(|v| v.as_array()).and_then(|arr| {
                    arr.iter().find(|it| {
                        it.get_bool("off") != Some(true)
                            && it.get_bool("hidden") != Some(true)
                            && (it.get_str("text").unwrap_or("").to_ascii_lowercase().contains(&q)
                                || it.get_str("path").unwrap_or("").to_ascii_lowercase().contains(&q))
                    })
                });
                let Some(hit) = hit else {
                    return fail(format!("expected visible UI \"{ui_q}\", got \"not found\""));
                };
                if a.get_bool("clickable") == Some(true)
                    && (hit.get_bool("interactable") != Some(true)
                        || hit.get_str("covered").filter(|s| !s.is_empty()).is_some())
                {
                    let reason = match hit.get_str("covered").filter(|s| !s.is_empty()) {
                        Some(cov) => format!("covered by {cov}"),
                        None => "not interactable".to_string(),
                    };
                    return fail(format!("expected clickable UI \"{ui_q}\", got \"{reason}\""));
                }
                texts.push(format!(
                    "assert ui \"{ui_q}\": #{} {}",
                    hit.get_str("id").unwrap_or(""),
                    hit.get_str("path").unwrap_or("")
                ));
            }
            if let (Some(pth), Some(prop)) = (a.get_str("path"), a.get_str("prop")) {
                checked += 1;
                let mut gb = JsonValue::obj(vec![
                    ("path", JsonValue::Str(pth.to_string())),
                    ("props", JsonValue::Array(vec![JsonValue::Str(prop.to_string())])),
                ]);
                for k in ["component", "scene", "prefab"] {
                    if let Some(v) = a.get(k) {
                        gb.set(k, v.clone());
                    }
                }
                let g = match call_with_retry(project, "get", "POST", Some(&gb), 60_000, true) {
                    Ok(v) => v,
                    Err(e) => return fail(format!("{e:?}")),
                };
                if g.get_bool("ok") == Some(false) {
                    return fail(g.get_str("error").unwrap_or("get failed").to_string());
                }
                let line = g
                    .get_str("text")
                    .unwrap_or("")
                    .lines()
                    .find(|l| l.contains(" = "));
                let Some(line) = line else {
                    return fail(format!("assert {pth}.{prop}: property not found"));
                };
                let rhs = line.split_once(" = ").map(|(_, r)| r).unwrap_or("").trim();
                // Strip trailing "  (...)" annotation
                let val_raw = if let Some(idx) = rhs.rfind("  (") {
                    if rhs.ends_with(')') {
                        rhs[..idx].trim()
                    } else {
                        rhs
                    }
                } else {
                    rhs
                };
                let parsed = match parse_json(val_raw) {
                    Ok(JsonValue::Str(s)) => s,
                    Ok(v) => v.to_compact_string(),
                    Err(_) => val_raw.to_string(),
                };
                if let Some(diff) = cmp_assert(&parsed, &a) {
                    return fail(format!("assert {pth}.{prop}: {diff}"));
                }
                texts.push(format!("assert {pth}.{prop} = {parsed}"));
                save_val = Some(parsed);
            }
            if let Some(cnt_val) = a.get("count") {
                checked += 1;
                let find = cnt_val
                    .as_str()
                    .or_else(|| a.get_str("find"))
                    .unwrap_or("");
                let mut tb = JsonValue::obj(vec![
                    ("find", JsonValue::Str(find.to_string())),
                    ("maxNodes", JsonValue::Int(500)),
                ]);
                if let Some(r) = a.get("root") {
                    tb.set("root", r.clone());
                }
                let tr = match call_with_retry(project, "tree", "POST", Some(&tb), 60_000, true) {
                    Ok(v) => v,
                    Err(e) => return fail(format!("{e:?}")),
                };
                if tr.get_bool("ok") == Some(false) {
                    return fail(tr.get_str("error").unwrap_or("tree failed").to_string());
                }
                let n = tr.get_i64("nodes").unwrap_or(0);
                let n_str = n.to_string();
                if let Some(diff) = cmp_assert(&n_str, &a) {
                    return fail(format!("assert count({find}): {diff}"));
                }
                texts.push(format!("assert count({find}) = {n}"));
                save_val = Some(n_str);
            }
            if checked == 0 {
                return fail("assert schema error: 0 assertions checked; valid assert keys are exists, gone, active, path+prop (with eq/ne/contains/gt/gte/lt/lte), ui, count (with eq/ne/contains/gt/gte/lt/lte), scene, noConsoleErrors, log".into());
            }
            let mut out = ok_txt(texts.join("; "));
            if let Some(sv) = save_val {
                out.set("_saveValue", JsonValue::Str(sv));
            }
            out
        }
        "snapshot" => {
            let name = arg
                .as_str()
                .or_else(|| obj.get_str("name"))
                .unwrap_or("default")
                .to_string();
            let mut tree_lines = None;
            if obj.get_bool("tree") != Some(false) {
                let mut tb = JsonValue::obj(vec![
                    ("depth", JsonValue::Int(obj.get_i64("depth").unwrap_or(10))),
                    ("maxNodes", JsonValue::Int(400)),
                ]);
                if let Some(r) = obj.get("root") {
                    tb.set("root", r.clone());
                }
                if let Ok(tr) = call_with_retry(project, "tree", "POST", Some(&tb), 60_000, true) {
                    if tr.get_bool("ok") != Some(false) {
                        tree_lines = Some(
                            tr.get_str("text")
                                .unwrap_or("")
                                .lines()
                                .filter(|l| !l.is_empty())
                                .map(|l| l.to_string())
                                .collect::<Vec<_>>(),
                        );
                    }
                }
            }
            let mut ui_items = None;
            if obj.get_bool("ui") != Some(false) {
                let mut ub = JsonValue::obj(vec![("max", JsonValue::Int(200))]);
                if let Some(r) = obj.get("root") {
                    ub.set("root", r.clone());
                }
                if let Ok(u) = ui_snapshot(project, ub, false) {
                    if u.get_bool("ok") != Some(false) {
                        ui_items = u.get("items").and_then(|v| v.as_array()).map(|a| a.to_vec());
                    }
                }
            }
            let tc = tree_lines.as_ref().map(|v| v.len()).unwrap_or(0);
            let uc = ui_items.as_ref().map(|v| v.len()).unwrap_or(0);
            snapshots.insert(name.clone(), SnapshotData { tree_lines, ui_items });
            ok_txt(format!(
                "snapshot \"{name}\" saved ({tc} tree lines, {uc} UI items)"
            ))
        }
        "diff" => {
            let name = arg
                .as_str()
                .or_else(|| obj.get_str("from"))
                .or_else(|| obj.get_str("name"))
                .unwrap_or("default");
            let Some(prev) = snapshots.get(name) else {
                return fail(format!(
                    "no snapshot named \"{name}\" (call {{\"snapshot\": \"{name}\"}} first)"
                ));
            };
            let mut lines = vec![format!("diff vs snapshot \"{name}\":")];
            let mut changes = 0usize;
            if let Some(ref prev_ui) = prev.ui_items {
                let mut ub = JsonValue::obj(vec![("max", JsonValue::Int(200))]);
                if let Some(r) = obj.get("root") {
                    ub.set("root", r.clone());
                }
                if let Ok(cur_u) = ui_snapshot(project, ub, false) {
                    if cur_u.get_bool("ok") != Some(false) {
                        let cur_items = cur_u
                            .get("items")
                            .and_then(|v| v.as_array())
                            .unwrap_or(&[]);
                        let ui_d = diff_ui(prev_ui, cur_items);
                        if let Some(added) = ui_d.get("added").and_then(|v| v.as_array()) {
                            for x in added.iter().take(15) {
                                let tx = x.get_str("text").filter(|s| !s.is_empty());
                                lines.push(format!(
                                    "  + UI [{}] {}{}",
                                    x.get_str("role").unwrap_or(""),
                                    x.get_str("path").unwrap_or(""),
                                    tx.map(|t| format!(" \"{t}\"")).unwrap_or_default()
                                ));
                                changes += 1;
                            }
                        }
                        if let Some(removed) = ui_d.get("removed").and_then(|v| v.as_array()) {
                            for x in removed.iter().take(15) {
                                lines.push(format!(
                                    "  - UI [{}] {}",
                                    x.get_str("role").unwrap_or(""),
                                    x.get_str("path").unwrap_or("")
                                ));
                                changes += 1;
                            }
                        }
                        if let Some(changed) = ui_d.get("changed").and_then(|v| v.as_array()) {
                            for x in changed.iter().take(15) {
                                let what: Vec<&str> = x
                                    .get("what")
                                    .and_then(|v| v.as_array())
                                    .map(|a| a.iter().filter_map(|w| w.as_str()).collect())
                                    .unwrap_or_default();
                                lines.push(format!(
                                    "  ~ UI {}: {}",
                                    x.get_str("path").unwrap_or(""),
                                    what.join(", ")
                                ));
                                changes += 1;
                            }
                        }
                    }
                }
            }
            if let Some(ref prev_tree) = prev.tree_lines {
                let mut tb = JsonValue::obj(vec![
                    ("depth", JsonValue::Int(obj.get_i64("depth").unwrap_or(10))),
                    ("maxNodes", JsonValue::Int(400)),
                ]);
                if let Some(r) = obj.get("root") {
                    tb.set("root", r.clone());
                }
                if let Ok(cur_t) = call_with_retry(project, "tree", "POST", Some(&tb), 60_000, true) {
                    if cur_t.get_bool("ok") != Some(false) {
                        let cur_lines: Vec<String> = cur_t
                            .get_str("text")
                            .unwrap_or("")
                            .lines()
                            .filter(|l| !l.is_empty())
                            .map(|l| l.to_string())
                            .collect();
                        let old_set: HashSet<&str> = prev_tree.iter().map(|s| s.as_str()).collect();
                        let cur_set: HashSet<&str> = cur_lines.iter().map(|s| s.as_str()).collect();
                        for l in cur_lines.iter().filter(|l| !old_set.contains(l.as_str())).take(15) {
                            lines.push(format!("  + tree: {}", l.trim()));
                            changes += 1;
                        }
                        for l in prev_tree.iter().filter(|l| !cur_set.contains(l.as_str())).take(15) {
                            lines.push(format!("  - tree: {}", l.trim()));
                            changes += 1;
                        }
                    }
                }
            }
            if changes == 0 {
                lines.push("  (no hierarchy or UI changes)".into());
            }
            ok_txt(lines.join("\n"))
        }
        "shot" => {
            let mut a = obj.clone();
            if let Some(s) = arg.as_str() {
                a.set("out", JsonValue::Str(s.to_string()));
            }
            let needs_png = a.get("ref").is_some() || a.get_str("golden").is_some();
            let is_special = a.get_str("mode").map(|m| m != "game").unwrap_or(false)
                || a.get("prefab").is_some()
                || a.get("path").is_some()
                || a.get("camera").is_some()
                || a.get("strip").is_some()
                || a.get_bool("contactSheet") == Some(true)
                || a.get("maxDim").is_some()
                || a.get("format").is_some()
                || a.get("quality").is_some()
                || a.get("debug").is_some()
                || a.get("pos").is_some()
                || a.get("lookAt").is_some()
                || a.get("dist").is_some()
                || a.get("bg").is_some()
                || a.get("angles").is_some()
                || a.get("scene").is_some()
                || a.get("root").is_some();

            if is_special {
                // take_shot_full handles ref, golden, annotate, angles, strip, contactSheet all-in-one!
                let r = match take_shot_full(project, cwd, &a) {
                    Ok(v) => v,
                    Err(e) => return fail(e),
                };
                let ok = r.get_bool("ok") != Some(false);
                let primary = r
                    .get_str("annotated")
                    .or_else(|| r.get_str("shot"))
                    .unwrap_or("")
                    .to_string();
                if !primary.is_empty() {
                    out_shots.push(primary.clone());
                }
                if let Some(files) = r.get("files").and_then(|v| v.as_array()) {
                    for f in files.iter().skip(1) {
                        if let Some(fp) = f.get_str("file") {
                            out_shots.push(fp.to_string());
                        }
                    }
                }
                if let Some(cmp) = r.get("compare") {
                    if cmp.get_bool("same") != Some(true) {
                        if let Some(df) = cmp.get_str("diff") {
                            out_shots.push(df.to_string());
                        }
                        if let Some(ov) = cmp.get_str("overlay") {
                            out_shots.push(ov.to_string());
                        }
                    }
                }
                let mut res = JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(ok)),
                    (
                        "text",
                        JsonValue::Str(r.get_str("text").unwrap_or("").to_string()),
                    ),
                ]);
                if !primary.is_empty() {
                    res.set("shot", JsonValue::Str(primary));
                }
                if !ok {
                    res.set(
                        "error",
                        JsonValue::Str(r.get_str("error").unwrap_or("shot failed").to_string()),
                    );
                }
                return res;
            }

            // Fast playshot path
            let mut extra: Vec<(String, JsonValue)> = Vec::new();
            let out_file: PathBuf = if let Some(o) = a.get_str("out").filter(|s| !s.is_empty()) {
                lexical_resolve(cwd, o)
            } else {
                let ts = SystemTime::now()
                    .duration_since(UNIX_EPOCH)
                    .map(|d| d.as_millis())
                    .unwrap_or(0);
                data_dir(project).join("shots").join(format!("{ts}-1.png"))
            };
            extra.push(("out".into(), JsonValue::Str(norm_display(&out_file))));
            for k in ["w", "h", "render"] {
                if let Some(v) = a.get(k) {
                    extra.push((k.into(), v.clone()));
                }
            }
            let mut r = match run_bridge_cmd(project, "playshot", &extra, 60_000) {
                Ok(v) => v,
                Err(e) => return fail(e),
            };
            if r.get_bool("ok") == Some(false) {
                return fail(r.get_str("error").unwrap_or("shot failed").to_string());
            }
            let clean_shot = r
                .get_str("rawShot")
                .or_else(|| r.get_str("shot"))
                .unwrap_or("")
                .to_string();
            let mut primary_shot = clean_shot.clone();
            if a.get_bool("annotate") == Some(true)
                && clean_shot.to_ascii_lowercase().ends_with(".png")
                && Path::new(&clean_shot).is_file()
            {
                let ub = JsonValue::obj(vec![("max", JsonValue::Int(200))]);
                if let Ok(ui) = ui_snapshot(project, ub, false) {
                    if let Some(items) = ui.get("items").and_then(|v| v.as_array()) {
                        let ann_out = PathBuf::from(format!(
                            "{}.annotated.png",
                            &clean_shot[..clean_shot.len() - 4]
                        ));
                        if let Ok(ann) = annotate_png(
                            Path::new(&clean_shot),
                            items,
                            &ann_out,
                            a.get_bool("onlyInteractive") == Some(true),
                            ui.get_str("screen"),
                            30,
                        ) {
                            primary_shot = norm_display(&ann_out);
                            r.set("annotated", JsonValue::Str(primary_shot.clone()));
                            if let Some(leg) = ann.get("legend") {
                                r.set("annotationLegend", leg.clone());
                            }
                        }
                    }
                }
            }
            if !primary_shot.is_empty() {
                out_shots.push(primary_shot.clone());
            }
            let mut text = format!(
                "{primary_shot} ({}x{}, {})",
                r.get_i64("w").unwrap_or(0),
                r.get_i64("h").unwrap_or(0),
                r.get_str("mode").unwrap_or("screen")
            );
            if let Some(leg) = r.get("annotationLegend").and_then(|v| v.as_array()) {
                for it in leg {
                    let tx = it.get_str("text").filter(|s| !s.is_empty());
                    let cov = it.get_str("covered").filter(|s| !s.is_empty());
                    text.push_str(&format!(
                        "\n  #{} [{}]{} {}{}",
                        it.get_str("id").unwrap_or(""),
                        it.get_str("role").unwrap_or(""),
                        tx.map(|t| format!(" \"{t}\"")).unwrap_or_default(),
                        it.get_str("path").unwrap_or(""),
                        cov.map(|c| format!(" (COVERED by {c})")).unwrap_or_default()
                    ));
                }
            }
            if needs_png && !clean_shot.to_ascii_lowercase().ends_with(".png") {
                return JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(false)),
                    ("error", JsonValue::Str("ref/golden comparison requires a .png output file".into())),
                    ("text", JsonValue::Str(text)),
                    ("shot", JsonValue::Str(primary_shot)),
                ]);
            }
            if let Some(ref_val) = a.get("ref") {
                let ref_raw = ref_val.as_str().unwrap_or("").trim();
                let ref_path = if ref_raw.is_empty() {
                    PathBuf::new()
                } else {
                    let p_cwd = lexical_resolve(cwd, ref_raw);
                    if p_cwd.exists() { p_cwd } else { lexical_resolve(project, ref_raw) }
                };
                let diff_out = PathBuf::from(format!("{}.diff.png", &clean_shot[..clean_shot.len() - 4]));
                let over_out = if a.get_bool("overlay") == Some(false) {
                    None
                } else {
                    Some(PathBuf::from(format!("{}.overlay.png", &clean_shot[..clean_shot.len() - 4])))
                };
                let region: Option<[i32; 4]> = a.get("region").and_then(|v| v.as_array()).and_then(|arr| {
                    if arr.len() == 4 {
                        Some([
                            arr[0].as_f64()?.round() as i32,
                            arr[1].as_f64()?.round() as i32,
                            arr[2].as_f64()?.round() as i32,
                            arr[3].as_f64()?.round() as i32,
                        ])
                    } else {
                        None
                    }
                });
                let d = compare_ref_png(
                    Path::new(&clean_shot),
                    &ref_path,
                    region,
                    a.get_str("fit").unwrap_or("stretch"),
                    a.get_i64("tolerance").unwrap_or(8) as i32,
                    a.get_f64("threshold").unwrap_or(0.002),
                    Some(&diff_out),
                    over_out.as_deref(),
                );
                if d.get_bool("same") != Some(true) {
                    if let Some(df) = d.get_str("diff") {
                        out_shots.push(df.to_string());
                    }
                    if let Some(ov) = d.get_str("overlay") {
                        out_shots.push(ov.to_string());
                    }
                }
                let sum = diff_summary(&d);
                let ok = d.get_bool("ok") == Some(true);
                let mut res = JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(ok)),
                    (
                        "text",
                        JsonValue::Str(format!("{text}\ncompared with {}: {sum}", norm_display(&ref_path))),
                    ),
                    ("shot", JsonValue::Str(primary_shot)),
                ]);
                if !ok {
                    let em = d
                        .get_str("error")
                        .map(|s| s.to_string())
                        .unwrap_or_else(|| format!("differs from the reference image: {sum}"));
                    res.set("error", JsonValue::Str(em));
                }
                return res;
            }
            if let Some(g_raw) = a.get_str("golden").filter(|s| !s.is_empty()) {
                let golden = lexical_resolve(cwd, g_raw);
                if a.get_bool("update") == Some(true) || !golden.is_file() {
                    if let Some(p) = golden.parent() {
                        let _ = fs::create_dir_all(p);
                    }
                    let _ = fs::copy(&clean_shot, &golden);
                    return JsonValue::obj(vec![
                        ("ok", JsonValue::Bool(true)),
                        (
                            "text",
                            JsonValue::Str(format!(
                                "{text}\nsaved as the reference image: {}",
                                norm_display(&golden)
                            )),
                        ),
                        ("shot", JsonValue::Str(primary_shot)),
                    ]);
                }
                let diff_out = PathBuf::from(format!("{}.diff.png", &clean_shot[..clean_shot.len() - 4]));
                let d = compare_png(
                    Path::new(&clean_shot),
                    &golden,
                    a.get_i64("tolerance").unwrap_or(8) as i32,
                    a.get_f64("threshold").unwrap_or(0.002),
                    Some(&diff_out),
                );
                if let Some(df) = d.get_str("diff") {
                    out_shots.push(df.to_string());
                }
                let sum = diff_summary(&d);
                let ok = d.get_bool("ok") == Some(true);
                let mut res = JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(ok)),
                    (
                        "text",
                        JsonValue::Str(format!("{text}\ncompared with {}: {sum}", norm_display(&golden))),
                    ),
                    ("shot", JsonValue::Str(primary_shot)),
                ]);
                if !ok {
                    res.set(
                        "error",
                        JsonValue::Str(format!("differs from the reference image: {sum}")),
                    );
                }
                return res;
            }
            JsonValue::obj(vec![
                ("ok", JsonValue::Bool(true)),
                ("text", JsonValue::Str(text)),
                ("shot", JsonValue::Str(primary_shot)),
            ])
        }
        "logs" => {
            let types = arg
                .as_str()
                .or_else(|| obj.get_str("types"))
                .unwrap_or("error,warning,log");
            let mut lb = JsonValue::obj(vec![
                ("since", JsonValue::Int(since)),
                ("types", JsonValue::Str(types.to_string())),
                ("limit", JsonValue::Int(obj.get_i64("limit").unwrap_or(30))),
                ("stack", JsonValue::Bool(obj.get_bool("stack") == Some(true))),
            ]);
            if let Some(f) = obj.get("filter") {
                lb.set("filter", f.clone());
            }
            match call_with_retry(project, "logs", "POST", Some(&lb), 30_000, true) {
                Ok(r) if r.get_bool("ok") != Some(false) => {
                    let entries = r.get("entries").and_then(|v| v.as_array()).unwrap_or(&[]);
                    if entries.is_empty() {
                        ok_txt(format!("({})", empty_logs_note(&r, &lb)))
                    } else {
                        let txt = entries
                            .iter()
                            .map(|e| {
                                format!(
                                    "{}: {}",
                                    e.get_str("type").unwrap_or("Log"),
                                    short(e.get_str("message").unwrap_or(""), 300)
                                )
                            })
                            .collect::<Vec<_>>()
                            .join("\n");
                        ok_txt(txt)
                    }
                }
                Ok(r) => fail(r.get_str("error").unwrap_or("logs failed").to_string()),
                Err(e) => fail(format!("{e:?}")),
            }
        }
        "gamesize" => {
            let (w, h) = if let Some(arr) = arg.as_array() {
                (
                    arr.first().and_then(|v| v.as_i64()).unwrap_or(0),
                    arr.get(1).and_then(|v| v.as_i64()).unwrap_or(0),
                )
            } else if let Some(s) = arg.as_str() {
                let mut parts = s.split(|c| c == 'x' || c == 'X');
                (
                    parts.next().and_then(|x| x.trim().parse().ok()).unwrap_or(0),
                    parts.next().and_then(|x| x.trim().parse().ok()).unwrap_or(0),
                )
            } else {
                (obj.get_i64("w").unwrap_or(0), obj.get_i64("h").unwrap_or(0))
            };
            let extra = vec![
                ("w".into(), JsonValue::Int(w)),
                ("h".into(), JsonValue::Int(h)),
            ];
            match run_bridge_cmd(project, "gamesize", &extra, 15_000) {
                Ok(r) if r.get_bool("ok") != Some(false) => {
                    ok_txt(r.get_str("text").unwrap_or("gamesize updated").to_string())
                }
                Ok(r) => fail(r.get_str("error").unwrap_or("gamesize failed").to_string()),
                Err(e) => fail(e),
            }
        }
        "tap" | "drag" | "swipe" | "scroll" | "pointer" | "pinch" | "type" | "inputaction"
        | "gamepad" | "key" | "safearea" => {
            let mut body = obj.clone();
            match action {
                "inputaction" => {
                    if let Some(s) = arg.as_str() {
                        body.set("name", JsonValue::Str(s.to_string()));
                    }
                }
                "gamepad" => {
                    if let Some(s) = arg.as_str() {
                        body.set("button", JsonValue::Str(s.to_string()));
                    }
                }
                "type" => {
                    if let Some(s) = arg.as_str() {
                        body.set("text", JsonValue::Str(s.to_string()));
                    }
                }
                "key" => {
                    if let Some(s) = arg.as_str() {
                        body.set("key", JsonValue::Str(s.to_string()));
                    }
                }
                "safearea" => {
                    body.set("rect", arg.clone());
                }
                _ => {
                    if arg.as_str().is_some() || arg.as_array().is_some() {
                        body.set("at", arg.clone());
                    }
                }
            }
            if action != "pointer" {
                body.set("action", JsonValue::Str(action.to_string()));
            }
            let body = match crate::bridge_wait::with_ui_ids(project, body) {
                Ok(b) => b,
                Err(e) => return fail(e),
            };
            match call_with_retry(project, "input", "POST", Some(&body), 60_000, false) {
                Ok(r) if r.get_bool("ok") != Some(false) => ok_txt(input_summary(&r).join("\n")),
                Ok(r) => fail(r.get_str("error").unwrap_or("input failed").to_string()),
                Err(e) => fail(format!("{e:?}")),
            }
        }
        "hit" => {
            let mut body = obj.clone();
            if arg.as_str().is_some() || arg.as_array().is_some() {
                body.set("at", arg.clone());
            }
            let body = match crate::bridge_wait::with_ui_ids(project, body) {
                Ok(b) => b,
                Err(e) => return fail(e),
            };
            match call_with_retry(project, "hit", "POST", Some(&body), 30_000, true) {
                Ok(r) if r.get_bool("ok") != Some(false) => ok_txt(hit_summary_lines(&r).join("\n")),
                Ok(r) => fail(r.get_str("error").unwrap_or("hit failed").to_string()),
                Err(e) => fail(format!("{e:?}")),
            }
        }
        "time" => {
            let mut body = obj.clone();
            if body.get_f64("fixed").map(|x| x > 0.0).unwrap_or(false) && body.get("hold").is_none() {
                body.set("hold", JsonValue::Bool(true));
            }
            match call_with_retry(project, "time", "POST", Some(&body), 60_000, false) {
                Ok(r) if r.get_bool("ok") != Some(false) => ok_txt(time_summary(&r).join("\n")),
                Ok(r) => fail(r.get_str("error").unwrap_or("time failed").to_string()),
                Err(e) => fail(format!("{e:?}")),
            }
        }
        "edit" => {
            let mut body = obj.clone();
            if arg.as_array().is_some() {
                body.set("ops", arg.clone());
            }
            match edit_with_auto_compile(project, root, &body) {
                Ok(r) if r.get_bool("ok") != Some(false) => ok_txt(edit_summary_lines(&r).join("\n")),
                Ok(r) => fail(r.get_str("error").unwrap_or("edit failed").to_string()),
                Err(e) => fail(e),
            }
        }
        "check" => {
            let mut body = obj.clone();
            if let Some(s) = arg.as_str() {
                let low = s.to_ascii_lowercase();
                if s == "all" {
                    body.set("all", JsonValue::Bool(true));
                } else if low.ends_with(".prefab") {
                    body.set("prefab", JsonValue::Str(s.to_string()));
                } else if low.ends_with(".unity") {
                    body.set("scene", JsonValue::Str(s.to_string()));
                } else {
                    body.set("asset", JsonValue::Str(s.to_string()));
                }
            }
            match call_with_retry(project, "check", "POST", Some(&body), 610_000, true) {
                Ok(r) if r.get_bool("ok") != Some(false) => {
                    let broken = r.get_i64("brokenCount").unwrap_or(0);
                    let unassigned = r.get_i64("unassignedCount").unwrap_or(0);
                    let fail_broken = body.get_bool("failOnBroken") != Some(false) && broken > 0;
                    let fail_unassigned = body.get_bool("strict") == Some(true) && unassigned > 0;
                    let pass = !fail_broken && !fail_unassigned;
                    let mut out = JsonValue::obj(vec![
                        ("ok", JsonValue::Bool(pass)),
                        ("text", JsonValue::Str(check_summary(&r).join("\n"))),
                    ]);
                    if !pass {
                        out.set(
                            "error",
                            JsonValue::Str(format!(
                                "{broken} broken, {unassigned} unassigned wiring issue(s)"
                            )),
                        );
                    }
                    out
                }
                Ok(r) => fail(r.get_str("error").unwrap_or("check failed").to_string()),
                Err(e) => fail(format!("{e:?}")),
            }
        }
        "tree" | "get" | "set" => {
            let mut body = obj.clone();
            if let Some(s) = arg.as_str() {
                if action == "tree" {
                    body.set("root", JsonValue::Str(s.to_string()));
                } else {
                    body.set("path", JsonValue::Str(s.to_string()));
                }
            }
            match call_with_retry(project, action, "POST", Some(&body), 610_000, true) {
                Ok(r) if r.get_bool("ok") != Some(false) => {
                    let txt = if let Some(t) = r.get_str("text") {
                        t.to_string()
                    } else if action == "set" {
                        set_summary_lines(&r).join("\n")
                    } else {
                        r.to_compact_string()
                    };
                    ok_txt(short(&txt, 3000))
                }
                Ok(r) => fail(r.get_str("error").unwrap_or("bridge call failed").to_string()),
                Err(e) => fail(format!("{e:?}")),
            }
        }
        "menu" => {
            let item = arg.as_str().or_else(|| obj.get_str("item")).unwrap_or("");
            let extra = vec![("item".into(), JsonValue::Str(item.to_string()))];
            match run_bridge_cmd(project, "menu", &extra, 30_000) {
                Ok(r) if r.get_bool("ok") != Some(false) => ok_txt(format!("menu {item}")),
                Ok(_) => fail("could not run this menu item".into()),
                Err(e) => fail(e),
            }
        }
        "test" => {
            let mut topts = TestOpts::default();
            topts.mode = obj.get_str("mode").unwrap_or("edit").to_string();
            topts.filter = obj.get_str("filter").map(|s| s.to_string());
            topts.category = obj.get_str("category").map(|s| s.to_string());
            topts.assembly = obj.get_str("assembly").map(|s| s.to_string());
            topts.auto_compile = false;
            match run_tests(project, root, &topts) {
                Ok(r) => {
                    let failed = r.get_i64("failed").unwrap_or(0);
                    let msg = r.get_str("message").filter(|s| !s.is_empty());
                    let pass = r.get_bool("ok") != Some(false) && failed == 0 && msg.is_none();
                    let mut out = JsonValue::obj(vec![
                        ("ok", JsonValue::Bool(pass)),
                        ("text", JsonValue::Str(test_summary(project, &r).join("\n"))),
                    ]);
                    if !pass {
                        let em = r
                            .get_str("error")
                            .or(msg)
                            .map(|s| s.to_string())
                            .unwrap_or_else(|| format!("{failed} test(s) failed"));
                        out.set("error", JsonValue::Str(em));
                    }
                    out
                }
                Err(e) => fail(e),
            }
        }
        "reload" => {
            let spine = arg.as_str() == Some("spine") || obj.get_bool("spine") == Some(true);
            let paths = obj
                .get("paths")
                .cloned()
                .unwrap_or_else(|| JsonValue::Array(Vec::new()));
            let body = JsonValue::obj(vec![
                ("spine", JsonValue::Bool(spine)),
                ("paths", paths),
            ]);
            match call_with_retry(project, "assetsync", "POST", Some(&body), 60_000, false) {
                Ok(r) if r.get_bool("ok") != Some(false) => ok_txt(reload_summary(&r).join("\n")),
                Ok(r) => fail(r.get_str("error").unwrap_or("reload failed").to_string()),
                Err(e) => fail(format!("{e:?}")),
            }
        }
        "cmd" => {
            let name = arg
                .as_str()
                .or_else(|| obj.get_str("name"))
                .unwrap_or("");
            let mut extra = Vec::new();
            if let Some(entries) = obj.as_object() {
                for (k, v) in entries {
                    if k != "name" {
                        extra.push((k.clone(), v.clone()));
                    }
                }
            }
            match run_bridge_cmd(project, name, &extra, 60_000) {
                Ok(r) => {
                    if let Some(sh) = r.get_str("shot").filter(|s| !s.is_empty()) {
                        out_shots.push(sh.to_string());
                    }
                    if r.get_bool("ok") == Some(false) {
                        fail(r.get_str("error").unwrap_or("cmd failed").to_string())
                    } else {
                        let txt = r
                            .get_str("text")
                            .map(|s| s.to_string())
                            .unwrap_or_else(|| r.to_compact_string());
                        ok_txt(short(&txt, 2000))
                    }
                }
                Err(e) => fail(e),
            }
        }
        _ => fail(format!("unknown action: {action}")),
    }
}

pub fn scenario_summary(r: &JsonValue) -> Vec<String> {
    let steps = r
        .get("steps")
        .and_then(|v| v.as_array())
        .unwrap_or(&[]);
    let passed = steps
        .iter()
        .filter(|s| s.get_bool("ok") != Some(false))
        .count();
    let ms = r.get_i64("ms").unwrap_or(0);
    let proj_path = r.get_str("project").map(Path::new);

    if r.get_bool("ok") == Some(false) {
        let bad = steps.iter().find(|s| s.get_bool("ok") == Some(false));
        let Some(bad) = bad else {
            let mut lines = vec![format!(
                "✘ scenario failed: {} · {ms} ms",
                r.get_str("error").unwrap_or("unknown error")
            )];
            if let Some(note) = r.get_str("foreignCompileNote") {
                lines.push(format!("  note: {note}"));
            }
            return lines;
        };
        let total_user = r
            .get_i64("totalSteps")
            .unwrap_or_else(|| steps.len() as i64);
        let bad_i = bad.get_i64("i").unwrap_or(0);
        let bad_act = bad.get_str("action").unwrap_or("?");
        let step_label = if bad.get_bool("auto") == Some(true) {
            if bad_i > 0 {
                format!("{bad_act} after step {bad_i}/{total_user}")
            } else {
                format!("pre-step {bad_act}")
            }
        } else {
            format!("step {bad_i}/{total_user} ({bad_act})")
        };
        let err_lines: Vec<&str> = bad
            .get_str("error")
            .map(|e| e.lines().collect())
            .unwrap_or_default();
        let text_lines: Vec<&str> = bad
            .get_str("text")
            .map(|t| t.lines().collect())
            .unwrap_or_default();
        let why = err_lines
            .first()
            .or_else(|| text_lines.first())
            .copied()
            .unwrap_or("failed")
            .trim();
        let mut lines = vec![format!("✘ scenario failed at {step_label}: {why} · {ms} ms")];
        if let Some(ei) = describe_error(why, Some("scenario"), false) {
            lines.extend(error_next_lines(&ei));
        }
        if let Some(note) = r.get_str("foreignCompileNote") {
            lines.push(format!("  note: {note}"));
        }
        if let Some(notes) = r.get("notes").and_then(|v| v.as_array()) {
            for n in notes {
                if let Some(s) = n.as_str() {
                    lines.push(format!("  note: {s}"));
                }
            }
        }
        for l in err_lines.iter().skip(1) {
            if !l.trim().is_empty() {
                lines.push(format!("  {l}"));
            }
        }
        if !text_lines.is_empty() {
            let skip_n = if err_lines.is_empty() { 1 } else { 0 };
            for l in text_lines.iter().skip(skip_n) {
                if !l.trim().is_empty() && l.trim() != why {
                    lines.push(format!("  {l}"));
                }
            }
        }
        if r.get_bool("logsRead") == Some(false) {
            lines.push(format!(
                "  ⚠ Console ({}) could not be read: {} — Console errors could not be verified",
                r.get_str("logsTypes").unwrap_or("error"),
                r.get_str("logsError").unwrap_or("unknown error")
            ));
        } else if let Some(logs) = r.get("logs").and_then(|v| v.as_array()).filter(|a| !a.is_empty()) {
            lines.push(format!(
                "  Console ({} since start):",
                plural(logs.len() as i64, "line")
            ));
            for e in logs {
                let kind = e.get_str("type").unwrap_or("Log");
                let msg = demangle(&short(e.get_str("message").unwrap_or(""), 500));
                let loc = match (e.get_str("file").filter(|s| !s.is_empty()), e.get_i64("line")) {
                    (Some(f), Some(l)) if l > 0 => format!("  ({f}:{l})"),
                    (Some(f), _) => format!("  ({f})"),
                    _ => String::new(),
                };
                lines.push(format!("    {kind}: {msg}{loc}"));
                if let Some(st) = e.get_str("stack").filter(|s| !s.is_empty()) {
                    let kl = kind.to_ascii_lowercase();
                    if kl == "exception" || kl == "error" || kl == "assert" {
                        let formatted = proj_path
                            .map(|p| readable_stack(p, st))
                            .unwrap_or_else(|| demangle(st));
                        for sl in formatted.lines().filter(|x| !x.trim().is_empty()).take(6) {
                            lines.push(format!("      {sl}"));
                        }
                    }
                }
            }
        }
        if let Some(fs_v) = r.get("failShot") {
            if let Some(sh) = fs_v.get_str("shot") {
                let sz = match (fs_v.get_i64("w"), fs_v.get_i64("h")) {
                    (Some(w), Some(h)) if w > 0 && h > 0 => format!(" ({w}x{h})"),
                    _ => String::new(),
                };
                lines.push(format!("  Failure shot: {sh}{sz}"));
            }
        }
        if let Some(fr_v) = r.get("flightRecorder") {
            if let Some(txt) = fr_v.get_str("text") {
                lines.push(format!(
                    "  FlightRecorder{}:",
                    if fr_v.get_bool("hasCrashSnapshot") == Some(true) {
                        " (crash snapshot)"
                    } else {
                        ""
                    }
                ));
                for fl in txt.lines().filter(|l| !l.trim().is_empty()).take(14) {
                    lines.push(format!("    {fl}"));
                }
            }
        }
        if r.get_bool("playKept") == Some(true) {
            if let Some(rc) = r.get_str("resumeCmd") {
                let ttl_note = match r.get_i64("keepTimeoutMs").filter(|&x| x > 0) {
                    Some(tms) => format!(
                        " (auto-exits after {} without UnityLab commands; --no-keep to stop on failure)",
                        format_keep_duration(tms as u64)
                    ),
                    None => " (--no-keep to stop on failure)".to_string(),
                };
                let fstep = r.get_i64("failedStep").unwrap_or(bad_i);
                lines.push(format!(
                    "  Play mode kept open{ttl_note} — fix and resume without re-entering Play: {rc}  (MCP: unity_scenario {{ ..., from: {fstep} }})"
                ));
            }
        }
        lines.push(format!("Steps ({passed}/{} passed):", steps.len()));
        if let Some(fr) = r.get_i64("from").filter(|&x| x > 1) {
            lines.push(format!("  ↷ steps 1..{} skipped (--from {fr})", fr - 1));
        }
        for s in steps {
            let si = s.get_i64("i").unwrap_or(0);
            let sa = s.get_str("action").unwrap_or("?");
            let sms = s.get_i64("ms").unwrap_or(0);
            if s.get_bool("ok") != Some(false) {
                let one = s
                    .get_str("text")
                    .and_then(|t| t.lines().next())
                    .map(|l| l.trim())
                    .filter(|l| !l.is_empty())
                    .map(|l| format!(" · {}", short(l, 90)))
                    .unwrap_or_default();
                lines.push(format!("  ✔ {si}. {sa} · {sms} ms{one}"));
            } else {
                let one_err = s
                    .get_str("error")
                    .or_else(|| s.get_str("text"))
                    .and_then(|t| t.lines().next())
                    .unwrap_or("failed")
                    .trim();
                lines.push(format!("  ✘ {si}. {sa} · {sms} ms · {one_err}"));
            }
        }
        return lines;
    }

    let from_note = match r.get_i64("from").filter(|&x| x > 1) {
        Some(fr) => format!(" (resumed from step {fr})"),
        None => String::new(),
    };
    let mut lines = vec![format!(
        "✔ scenario: {passed}/{} steps passed{from_note} · {ms} ms",
        steps.len()
    )];
    if let Some(notes) = r.get("notes").and_then(|v| v.as_array()) {
        for n in notes {
            if let Some(s) = n.as_str() {
                lines.push(format!("  note: {s}"));
            }
        }
    }
    for s in steps {
        let si = s.get_i64("i").unwrap_or(0);
        let sa = s.get_str("action").unwrap_or("?");
        let sms = s.get_i64("ms").unwrap_or(0);
        lines.push(format!("✔ {si}. {sa} · {sms} ms"));
        if let Some(txt) = s.get_str("text").filter(|t| !t.is_empty()) {
            for l in txt.lines() {
                lines.push(format!("    {l}"));
            }
        }
    }
    if r.get_bool("logsRead") == Some(false) {
        lines.push(format!(
            "⚠ Console ({}) could not be read: {} — Console errors could not be verified",
            r.get_str("logsTypes").unwrap_or("error"),
            r.get_str("logsError").unwrap_or("unknown error")
        ));
    } else if let Some(logs) = r.get("logs").and_then(|v| v.as_array()).filter(|a| !a.is_empty()) {
        lines.push(format!(
            "Console ({} since start):",
            plural(logs.len() as i64, "line")
        ));
        for e in logs {
            let kind = e.get_str("type").unwrap_or("Log");
            let msg = demangle(&short(e.get_str("message").unwrap_or(""), 300));
            let loc = match (e.get_str("file").filter(|s| !s.is_empty()), e.get_i64("line")) {
                (Some(f), Some(l)) if l > 0 => format!("  ({f}:{l})"),
                (Some(f), _) => format!("  ({f})"),
                _ => String::new(),
            };
            lines.push(format!("  {kind}: {msg}{loc}"));
        }
    } else if r.get_bool("logsRead") == Some(true) {
        let lt = r.get_str("logsTypes").unwrap_or("error");
        let what = if lt == "error" {
            "Console errors".to_string()
        } else {
            format!("Console entries ({lt})")
        };
        let tot = r.get_i64("logsTotal").unwrap_or(0);
        let extra = if tot > 0 {
            format!(" ({tot} earlier/other entries exist in Console, none matched)")
        } else {
            String::new()
        };
        lines.push(format!("Console: no {what} since start{extra}"));
    }
    lines
}

pub fn cmd_scenario(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if parsed.has_key("as") || has_active_shared_coordination(&project, home) {
        return NativeOutcome::Fallback;
    }
    if read_bridge_connection(&project).is_none() {
        let auto_up = env::var("UNITYLAB_AUTOUP")
            .or_else(|_| env::var("UNITY_BRIDGE_AUTOUP"))
            .ok()
            .as_deref()
            != Some("0");
        if auto_up {
            if crate::unity_lifecycle::auto_up_if_needed(&project, root, home, |_| {}).is_err() {
                return NativeOutcome::Fallback;
            }
        } else {
            return NativeOutcome::Fallback;
        }
    }

    let pos: Vec<&str> = parsed.pos.iter().skip(1).map(|s| s.as_str()).collect();
    let mut raw: Option<String> = None;
    let mut file_used: Option<String> = None;

    if parsed.get_str("file") == Some("-")
        || parsed.get_str("steps") == Some("-")
        || (!parsed.has_key("file")
            && !parsed.has_key("steps")
            && pos.len() == 1
            && pos[0] == "-")
    {
        if stdin_is_tty() {
            eprintln!("✘ scenario: stdin is a TTY; pipe JSON or pass a file");
            return NativeOutcome::Handled(1);
        }
        let mut buf = String::new();
        if io::stdin().read_to_string(&mut buf).is_err() {
            return NativeOutcome::Handled(1);
        }
        raw = Some(buf);
    } else if let Some(f) = parsed.get_str("file") {
        file_used = Some(f.to_string());
        match fs::read_to_string(lexical_resolve(cwd, f)) {
            Ok(s) => raw = Some(s),
            Err(e) => {
                eprintln!("✘ scenario file not found: {f} ({e})");
                return NativeOutcome::Handled(1);
            }
        }
    } else if let Some(st) = parsed.get_str("steps") {
        raw = Some(st.to_string());
    } else if let Some(&cand) = pos.first() {
        let resolved = lexical_resolve(cwd, cand);
        if resolved.is_file() {
            file_used = Some(cand.to_string());
            match fs::read_to_string(&resolved) {
                Ok(s) => raw = Some(s),
                Err(e) => {
                    eprintln!("✘ cannot read scenario file {cand}: {e}");
                    return NativeOutcome::Handled(1);
                }
            }
        } else if cand.trim_start().starts_with('[') || cand.trim_start().starts_with('{') {
            raw = Some(cand.to_string());
        } else {
            eprintln!("✘ scenario file not found: {cand}");
            return NativeOutcome::Handled(1);
        }
    }

    let Some(raw_str) = raw.filter(|s| !s.trim().is_empty()) else {
        eprintln!(
            "✘ need <steps.json>, --file <steps.json>, --steps '<json>' (PowerShell/bash single quotes), or scenario - (stdin)"
        );
        return NativeOutcome::Handled(1);
    };
    let clean_raw = raw_str.strip_prefix('\u{feff}').unwrap_or(&raw_str);
    let spec = match parse_json(clean_raw) {
        Ok(v) => v,
        Err(e) => {
            eprintln!("✘ invalid scenario JSON ({e})");
            return NativeOutcome::Handled(1);
        }
    };
    let steps = if let Some(arr) = spec.as_array() {
        arr.to_vec()
    } else if let Some(arr) = spec.get("steps").and_then(|v| v.as_array()) {
        arr.to_vec()
    } else {
        eprintln!("✘ scenario JSON must be an array of steps or {{ \"steps\": [...] }}");
        return NativeOutcome::Handled(1);
    };

    let game_opt = parsed
        .get_str("game")
        .map(|g| format!(" --game \"{g}\""))
        .unwrap_or_default();
    let resume_cmd = match file_used {
        Some(fu) => format!("unitylab scenario \"{fu}\"{game_opt}"),
        None => format!("unitylab scenario <steps.json>{game_opt}"),
    };

    let mut sopts = ScenarioOpts::default();
    sopts.from = parsed
        .get_str("from")
        .and_then(|s| s.parse::<i64>().ok())
        .or_else(|| spec.get_i64("from"));
    sopts.keep_playing =
        parsed.has_bool("keep-playing") || spec.get_bool("keepPlaying") == Some(true);
    sopts.keep_on_fail = !parsed.has_bool("no-keep")
        && parsed.get_str("keep") != Some("false")
        && spec.get_bool("keepOnFail") != Some(false);
    sopts.keep_minutes = parsed
        .get_str("keep-minutes")
        .and_then(|s| s.parse::<f64>().ok())
        .or_else(|| spec.get_f64("keepMinutes"));
    sopts.stop_on_fail =
        parsed.has_bool("stop-on-fail") || spec.get_bool("stopOnFail") == Some(true);
    sopts.stop_on_error = !parsed.has_bool("continue");
    sopts.logs = parsed
        .get_str("logs")
        .or_else(|| spec.get_str("logs"))
        .unwrap_or("error")
        .to_string();
    sopts.auto_shot = !parsed.has_bool("no-auto-shot") && spec.get_bool("autoShot") != Some(false);
    sopts.strict = parsed.has_bool("strict") || spec.get_bool("strict") == Some(true);
    sopts.analyze = parsed
        .get_str("analyze")
        .or_else(|| spec.get_str("analyze"))
        .map(|s| s.to_string());
    sopts.no_analyze = parsed.has_bool("no-analyze") || spec.get_bool("noAnalyze") == Some(true);
    sopts.restart_play = if parsed.has_bool("no-restart-play") {
        Some(false)
    } else if parsed.has_bool("restart-play") {
        Some(true)
    } else {
        spec.get_bool("restartPlay")
    };
    sopts.reenable = !parsed.has_bool("no-reenable") && spec.get_bool("reenable") != Some(false);
    sopts.keep_running =
        !parsed.has_bool("no-keep-running") && spec.get_bool("keepRunning") != Some(false);
    sopts.resume_cmd = Some(resume_cmd);

    match run_scenario(&project, cwd, root, &steps, &sopts) {
        Ok(r) => {
            if parsed.has_bool("raw") {
                print_json_pretty(&r);
            } else {
                for l in scenario_summary(&r) {
                    println!("{l}");
                }
            }
            NativeOutcome::Handled(if r.get_bool("ok") == Some(true) { 0 } else { 1 })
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
    fn var_interpolation_and_cmp_assert_work() {
        let mut vars = HashMap::new();
        vars.insert("hp".into(), "42".into());
        vars.insert("name".into(), "Hero".into());
        assert_eq!(interp_str("Player/$name=${hp}/$missing", &vars), "Player/Hero=42/$missing");

        let spec_ok = JsonValue::obj(vec![("gte", JsonValue::Int(40)), ("lt", JsonValue::Int(50))]);
        assert!(cmp_assert("42", &spec_ok).is_none());

        let spec_bad = JsonValue::obj(vec![("expect", JsonValue::Str("42".into()))]);
        let err = cmp_assert("42", &spec_bad).unwrap();
        assert!(err.contains("schema error") && err.contains("expect"));
    }
}
