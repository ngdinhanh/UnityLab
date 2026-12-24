// Full Native Rust compile & hot-reload orchestration (port of tools/client/compile-flow.mjs).
// Handles:
// - HotPatch `/patch` + Bridge `/hotpatch` (exact real Bridge protocol!) + `/hotmessages`
// - Direct push (`status == "applied"`), cached unchanged (`status == "same"` / `"nochange"`), `last-applied.json`
// - Strict Unity analyzer bug check (`[bug]` warnings -> strictFailed)
// - Full Unity compile (`POST /compile`), background compile (`bg-compile.json`), waited compile,
//   `restartPlay`, `compileSummary` with `code_context` snippets, and `edit_with_auto_compile`.

use std::env;
use std::fs;
use std::io::{Read, Seek, SeekFrom};
use std::path::Path;
use std::thread;
use std::time::{Duration, Instant, UNIX_EPOCH};

use crate::bridge::{call_once, data_dir, mppm_clone, probe_status, random_hex};
use crate::bridge_wait::{
    call_with_retry, clear_kept_play, idle, wait_playing, wait_status_or_bridge,
};
use crate::formatters::{code_context, plural};
use crate::hotpatch;
use crate::json::{parse_json, JsonValue};
use crate::native_cmds::norm_display;

#[derive(Clone, Debug)]
pub struct CompileOpts {
    pub timeout_ms: u64,
    pub hot: bool,
    pub force: bool,
    pub wait: bool,
    pub if_changed: bool,
    pub restart_play: bool,
    pub require_hot: bool,
    pub reenable: bool,
    pub strict: bool,
    pub analyze: Option<String>,
    pub no_analyze: bool,
    pub burst_fallback: bool,
    pub auto_apply: bool,
    pub note_source: Option<String>,
}

impl Default for CompileOpts {
    fn default() -> Self {
        Self {
            timeout_ms: 300_000,
            hot: true,
            force: false,
            wait: false,
            if_changed: false,
            restart_play: false,
            require_hot: false,
            reenable: true,
            strict: false,
            analyze: None,
            no_analyze: false,
            burst_fallback: false,
            auto_apply: false,
            note_source: None,
        }
    }
}

fn resolve_analyze_mode(opts: &CompileOpts) -> String {
    if opts.no_analyze {
        return "none".to_string();
    }
    if let Some(ref a) = opts.analyze {
        let low = a.trim().to_ascii_lowercase();
        if matches!(low.as_str(), "bug" | "perf" | "none") {
            return low;
        }
    }
    if let Ok(ev) = env::var("UNITYLAB_ANALYZE") {
        let low = ev.trim().to_ascii_lowercase();
        if matches!(low.as_str(), "bug" | "perf" | "none") {
            return low;
        }
    }
    "bug".to_string()
}

fn normalize_warnings(raw: Option<&JsonValue>) -> Vec<String> {
    let mut out = Vec::new();
    let Some(arr) = raw.and_then(|v| v.as_array()) else {
        return out;
    };
    for item in arr {
        if let Some(s) = item.as_str() {
            out.push(s.to_string());
        } else if item.as_object().is_some() {
            let id = item.get_str("id").unwrap_or("");
            let sev = item.get_str("group").or_else(|| item.get_str("severity")).unwrap_or("bug");
            let file = item.get_str("file").unwrap_or("");
            let line = item.get_i64("line").unwrap_or(0);
            let msg = item.get_str("message").unwrap_or("");
            out.push(format!("[{sev}/{id}] {file}:{line} {msg}"));
        }
    }
    out
}

fn check_strict_bugs(warnings: &[String], strict: bool) -> Vec<String> {
    if !strict {
        return Vec::new();
    }
    warnings
        .iter()
        .filter(|w| w.contains("[bug") || w.to_ascii_lowercase().contains("[bug/"))
        .cloned()
        .collect()
}

fn last_applied_file(project: &Path) -> std::path::PathBuf {
    data_dir(project).join("last-applied.json")
}

fn read_last_applied(project: &Path, key: i64) -> Option<JsonValue> {
    let raw = fs::read_to_string(last_applied_file(project)).ok()?;
    let v = parse_json(&raw).ok()?;
    if v.get_i64("key") == Some(key) {
        Some(v)
    } else {
        None
    }
}

fn write_last_applied(project: &Path, entry: &JsonValue) {
    let f = last_applied_file(project);
    if let Some(p) = f.parent() {
        let _ = fs::create_dir_all(p);
    }
    let tmp = f.with_extension(format!("tmp-{}", random_hex(4)));
    if fs::write(&tmp, entry.to_compact_string()).is_ok() {
        if fs::rename(&tmp, &f).is_err() {
            let _ = fs::copy(&tmp, &f);
            let _ = fs::remove_file(&tmp);
        }
    }
}

pub fn clear_last_applied(project: &Path) {
    let _ = fs::remove_file(last_applied_file(project));
}

fn has_stale_lifecycle(r: &JsonValue) -> bool {
    if let Some(arr) = r.get("bridgeLifecycle").and_then(|v| v.as_array()) {
        for item in arr {
            if item
                .get_str("action")
                .map(|a| a.eq_ignore_ascii_case("stale") || a.starts_with("stale"))
                .unwrap_or(false)
            {
                return true;
            }
        }
    }
    if let Some(arr) = r.get("lifecycle").and_then(|v| v.as_array()) {
        for item in arr {
            if item
                .get_str("action")
                .map(|a| a.eq_ignore_ascii_case("stale") || a.starts_with("stale"))
                .unwrap_or(false)
            {
                return true;
            }
        }
    }
    false
}

fn compile_title_for_note(r: &JsonValue) -> String {
    if r.get_bool("ok") == Some(false) {
        let n = r
            .get("errors")
            .and_then(|v| v.as_array())
            .map(|a| a.len() as i64)
            .unwrap_or(0);
        let chk = if r.get_bool("checked") == Some(true) {
            " (quick check, Unity has not compiled)"
        } else {
            ""
        };
        return format!("Compile error{chk}: {}", plural(n, "error"));
    }
    if r.get_bool("hot") == Some(true) {
        let patched = r.get_i64("patched").unwrap_or(0);
        let restored = r.get_i64("restored").unwrap_or(0);
        let fields = r
            .get("methods")
            .and_then(|v| v.as_array())
            .map(|a| {
                a.iter()
                    .filter(|m| m.as_str().map(|s| s.starts_with("+ field ")).unwrap_or(false))
                    .count() as i64
            })
            .unwrap_or(0);
        let mut parts: Vec<String> = Vec::new();
        if patched > 0 {
            parts.push(plural(patched, "method"));
        }
        if fields > 0 {
            parts.push(plural(fields, "new field"));
        }
        if !parts.is_empty() {
            let back = if restored > 0 {
                format!(", restored {} to original", plural(restored, "method"))
            } else {
                String::new()
            };
            return format!("Hot-patched {}{back}", parts.join(", "));
        }
        return if restored > 0 {
            format!(
                "Restored {} to original (code edited back)",
                plural(restored, "method")
            )
        } else {
            "Compile: no code changes".to_string()
        };
    }
    if r.get_bool("compileDeferred") == Some(true) && r.get_bool("compiled") != Some(true) {
        return "Compile deferred until Play stops".to_string();
    }
    if r.get_bool("compiled") == Some(true) {
        if r.get_bool("reloaded") == Some(true) {
            "Full compile, new code loaded".to_string()
        } else {
            "Full compile".to_string()
        }
    } else {
        "Compile: no code changes".to_string()
    }
}

/// Records compile outcome in `Library/UnityLab/compile-log.jsonl` and posts `POST /note`
/// to Unity Bridge so UnityLabWindow's Activity Log and Toast reflect hot-patches, errors, and deferrals.
fn note_compile(project: &Path, r: &JsonValue, opts: &CompileOpts) {
    let ok = r.get_bool("ok") != Some(false);
    let hot = r.get_bool("hot") == Some(true);
    let compiled = r.get_bool("compiled") == Some(true);
    let deferred = r.get_bool("compileDeferred") == Some(true);
    let patched = r.get_i64("patched").unwrap_or(0);
    let restored = r.get_i64("restored").unwrap_or(0);
    let methods_len = r
        .get("methods")
        .and_then(|v| v.as_array())
        .map(|a| a.len() as i64)
        .unwrap_or(0);
    let changed = if hot {
        patched > 0 || restored > 0 || methods_len > 0
    } else {
        compiled || deferred
    };

    // Append structured entry to compile-log.jsonl
    let log_kind = if !ok {
        "error"
    } else if hot {
        if changed { "hot" } else { "nochange" }
    } else if compiled {
        "full"
    } else if deferred {
        "deferred"
    } else {
        "nochange"
    };
    let log_path = data_dir(project).join("compile-log.jsonl");
    if let Some(p) = log_path.parent() {
        let _ = fs::create_dir_all(p);
    }
    let mut log_obj = JsonValue::obj(vec![
        ("at", JsonValue::Str(crate::native_cmds::utc_iso_now())),
        ("kind", JsonValue::Str(log_kind.into())),
        ("ms", JsonValue::Int(r.get_i64("ms").unwrap_or(0))),
    ]);
    if let Some(cm) = r.get_i64("compileMs") {
        log_obj.set("compileMs", JsonValue::Int(cm));
    }
    if let Some(hn) = r.get_str("hotNote").filter(|s| !s.is_empty()) {
        log_obj.set("reason", JsonValue::Str(hn.to_string()));
    }
    if methods_len > 0 {
        log_obj.set("methods", JsonValue::Int(methods_len));
    }
    let err_count = r
        .get("errors")
        .and_then(|v| v.as_array())
        .map(|a| a.len() as i64)
        .unwrap_or(0);
    if err_count > 0 {
        log_obj.set("errors", JsonValue::Int(err_count));
    }
    if r.get_bool("isPlaying") == Some(true) {
        log_obj.set("playing", JsonValue::Bool(true));
    }
    if r.get_bool("background") == Some(true) {
        log_obj.set("background", JsonValue::Bool(true));
    }
    if let Ok(mut f) = fs::OpenOptions::new().create(true).append(true).open(&log_path) {
        use std::io::Write;
        let _ = writeln!(f, "{}", log_obj.to_compact_string());
    }

    // Avoid spamming Activity Log on no-op auto-compiles (`if_changed`) or `HotOnSave` unchanged ticks
    if ok && !changed && !deferred && (opts.if_changed || opts.note_source.is_some()) {
        return;
    }

    let summary_lines = compile_summary(project, r);
    let mut detail_lines: Vec<String> = summary_lines
        .into_iter()
        .skip(1)
        .map(|l| l.trim().to_string())
        .filter(|l| !l.is_empty())
        .collect();
    if let Some(cm) = r.get_i64("compileMs") {
        detail_lines.insert(0, format!("Unity compile {cm} ms"));
    }
    let fields_count = r
        .get("methods")
        .and_then(|v| v.as_array())
        .map(|a| {
            a.iter()
                .filter(|m| m.as_str().map(|s| s.starts_with("+ field ")).unwrap_or(false))
                .count() as i64
        })
        .unwrap_or(0);
    let result_kind = if !ok {
        "error"
    } else if hot {
        "hot"
    } else if compiled {
        "full"
    } else if deferred {
        "deferred"
    } else {
        "nochange"
    };
    let level = if !ok {
        "error"
    } else if deferred || has_stale_lifecycle(r) {
        "warn"
    } else {
        "ok"
    };
    let note_body = JsonValue::obj(vec![
        ("kind", JsonValue::Str("compile".into())),
        ("result", JsonValue::Str(result_kind.into())),
        (
            "source",
            JsonValue::Str(opts.note_source.as_deref().unwrap_or("AI").to_string()),
        ),
        ("patched", JsonValue::Int(patched)),
        ("fields", JsonValue::Int(fields_count)),
        ("restored", JsonValue::Int(restored)),
        ("errors", JsonValue::Int(err_count)),
        ("checked", JsonValue::Bool(r.get_bool("checked") == Some(true))),
        ("reloaded", JsonValue::Bool(r.get_bool("reloaded") == Some(true))),
        ("level", JsonValue::Str(level.into())),
        ("title", JsonValue::Str(compile_title_for_note(r))),
        ("detail", JsonValue::Str(detail_lines.join("\n"))),
        ("ms", JsonValue::Int(r.get_i64("ms").unwrap_or(0))),
        ("toast", JsonValue::Bool(!ok || changed || deferred)),
    ]);
    let _ = call_once(project, "note", "POST", Some(&note_body), 2000);
}

fn bg_file(project: &Path) -> std::path::PathBuf {
    data_dir(project).join("bg-compile.json")
}

/// Settle any pending background compile before issuing a dependent command.
pub fn settle_bg_compile(project: &Path) -> Option<JsonValue> {
    let bf = bg_file(project);
    if !bf.is_file() {
        return None;
    }
    let meta = fs::read_to_string(&bf)
        .ok()
        .and_then(|s| parse_json(&s).ok())?;
    let base_dom = meta.get_i64("domain").unwrap_or(-1);
    let base_fin = meta.get_i64("compileFinished").unwrap_or(-1);
    let wb = JsonValue::obj(vec![
        ("wantIdle", JsonValue::Bool(true)),
        ("baseDomain", JsonValue::Int(base_dom)),
    ]);
    let w = wait_status_or_bridge(
        project,
        &wb,
        |st| {
            idle(st)
                && (st.get_i64("domain").unwrap_or(-1) != base_dom
                    || st.get_i64("compileFinished").unwrap_or(-1) > base_fin)
        },
        180_000,
        100,
    );
    let _ = fs::remove_file(&bf);
    let st = w.status?;
    let has_err = st.get_bool("hasCompileErrors") == Some(true);
    let errs = st
        .get("compileErrors")
        .cloned()
        .unwrap_or_else(|| JsonValue::Array(Vec::new()));
    Some(JsonValue::obj(vec![
        ("ok", JsonValue::Bool(!has_err)),
        ("hot", JsonValue::Bool(false)),
        ("compiled", JsonValue::Bool(true)),
        ("reloaded", JsonValue::Bool(st.get_i64("domain").unwrap_or(-1) != base_dom)),
        ("errors", errs),
        ("ms", JsonValue::Int(w.ms as i64)),
    ]))
}

enum HotOutcome {
    Done(JsonValue),
    Fallback {
        note: String,
        needs_reload: bool,
        warnings: Vec<String>,
    },
}

fn hot_compile_inner(
    project: &Path,
    root: &Path,
    s0: &JsonValue,
    t0: Instant,
    opts: &CompileOpts,
    analyze: &str,
) -> HotOutcome {
    if s0.get_bool("isCompiling") == Some(true) || s0.get_bool("isUpdating") == Some(true) {
        return HotOutcome::Fallback {
            note: "Unity is compiling".into(),
            needs_reload: false,
            warnings: Vec::new(),
        };
    }
    let main_proj = mppm_clone(project)
        .map(|(m, _)| m)
        .unwrap_or_else(|| project.to_path_buf());
    // Ensure any background baseline snapshot from an immediately preceding full compile finishes before patching
    hotpatch::await_pending_snapshot(&main_proj);
    let ep = match hotpatch::hot_daemon(&main_proj, root, true) {
        Ok(Some(e)) => e,
        Ok(None) => {
            return HotOutcome::Fallback {
                note: "HotPatch daemon is not available".into(),
                needs_reload: false,
                warnings: Vec::new(),
            };
        }
        Err(e) => {
            return HotOutcome::Fallback {
                note: e,
                needs_reload: false,
                warnings: Vec::new(),
            };
        }
    };
    let pid = s0.get_i64("processId").unwrap_or(0);
    let dom = s0.get_i64("domain").unwrap_or(0);
    let key = pid * 1_000_000 + dom;
    let last = read_last_applied(project, key);
    let reen = opts.reenable && env::var("UNITYLAB_REENABLE").ok().as_deref() != Some("0");
    let has_errs = s0.get_bool("hasCompileErrors") == Some(true);
    // Direct ULB1 binary push from HotPatch daemon -> Unity Bridge (zero Base64, zero relay hop)
    // Skip direct push when --strict is set so analyzer [bug] warnings can still block patching.
    let can_direct_push = !has_errs
        && !opts.strict
        && mppm_clone(project).is_none()
        && (crate::bridge_wait::has_cap(project, "bin2", Some(s0))
            || crate::bridge_wait::has_cap(project, "bin1", Some(s0)));

    let endpoint = if has_errs { "check" } else { "patch" };
    let mut payload = JsonValue::obj(vec![
        ("domain", JsonValue::Int(key)),
        ("clientProject", JsonValue::Str(norm_display(&main_proj))),
        ("analyze", JsonValue::Str(analyze.to_string())),
    ]);
    if !has_errs {
        payload.set("force", JsonValue::Bool(opts.force));
        payload.set("messages", JsonValue::Bool(s0.get_bool("messageDriver") == Some(true)));
        payload.set("messageProxies", JsonValue::Bool(s0.get_bool("messageProxies") == Some(true)));
        if let Some(ref la) = last {
            if let Some(seq) = la.get("seq") {
                payload.set("appliedSeq", seq.clone());
            }
            if let Some(dmn) = la.get("daemon") {
                payload.set("appliedDaemon", dmn.clone());
            }
        }
        if !reen {
            payload.set("noReenable", JsonValue::Bool(true));
        }
        if opts.burst_fallback {
            payload.set("burstFallback", JsonValue::Bool(true));
        }
        if opts.auto_apply {
            payload.set("autoApply", JsonValue::Bool(true));
        }
        if can_direct_push {
            payload.set("push", JsonValue::Bool(true));
        }
    }

    let mut r = match hotpatch::hot_post(&ep, endpoint, &payload, 30_000) {
        Ok(v) => v,
        Err(e) => {
            hotpatch::invalidate_hot_daemon(&main_proj);
            return HotOutcome::Fallback {
                note: format!("hot reload failed: {e}"),
                needs_reload: false,
                warnings: Vec::new(),
            };
        }
    };
    if r.get_str("status") == Some("needctx") {
        let ctx = match hotpatch::hot_ctx(&main_proj) {
            Ok(c) if c.get_bool("ok") != Some(false) => c,
            Ok(c) => {
                return HotOutcome::Fallback {
                    note: format!("hotctx failed: {}", c.get_str("error").unwrap_or("unknown")),
                    needs_reload: false,
                    warnings: Vec::new(),
                };
            }
            Err(e) => {
                return HotOutcome::Fallback {
                    note: format!("hotctx failed: {e}"),
                    needs_reload: false,
                    warnings: Vec::new(),
                };
            }
        };
        payload.set("ctx", ctx);
        r = match hotpatch::hot_post(&ep, endpoint, &payload, 30_000) {
            Ok(v) => v,
            Err(e) => {
                return HotOutcome::Fallback {
                    note: format!("hot reload failed: {e}"),
                    needs_reload: false,
                    warnings: Vec::new(),
                };
            }
        };
    }

    let status_str = r.get_str("status").unwrap_or("");
    let warnings = normalize_warnings(r.get("analyzerWarnings"));
    let warn_json = JsonValue::Array(warnings.iter().cloned().map(JsonValue::Str).collect());

    if status_str == "same" {
        if let Some(ref la) = last {
            let strict_errs = check_strict_bugs(&warnings, opts.strict);
            if !strict_errs.is_empty() {
                return HotOutcome::Done(JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(false)),
                    ("hot", JsonValue::Bool(true)),
                    ("strictFailed", JsonValue::Bool(true)),
                    ("errors", JsonValue::Array(strict_errs.into_iter().map(JsonValue::Str).collect())),
                    ("warnings", warn_json),
                    ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
                ]));
            }
            let mut out = la
                .get("result")
                .cloned()
                .unwrap_or_else(|| JsonValue::obj(vec![("ok", JsonValue::Bool(true))]));
            out.set("same", JsonValue::Bool(true));
            out.set("unchanged", JsonValue::Bool(true));
            out.set("warnings", warn_json);
            out.set("ms", JsonValue::Int(t0.elapsed().as_millis() as i64));
            return HotOutcome::Done(out);
        }
    }

    if has_errs && status_str != "errors" {
        return HotOutcome::Fallback {
            note: "Unity has compile errors: full compile to clear them".into(),
            needs_reload: false,
            warnings,
        };
    }

    match status_str {
        "nochange" => {
            clear_last_applied(project);
            HotOutcome::Done(JsonValue::obj(vec![
                ("ok", JsonValue::Bool(true)),
                ("hot", JsonValue::Bool(true)),
                ("compiled", JsonValue::Bool(false)),
                ("reloaded", JsonValue::Bool(false)),
                ("unchanged", JsonValue::Bool(true)),
                ("patched", JsonValue::Int(0)),
                ("restored", JsonValue::Int(0)),
                ("errors", JsonValue::Array(Vec::new())),
                ("warnings", warn_json),
                ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
            ]))
        }
        "errors" => {
            let errs = r
                .get("errors")
                .cloned()
                .unwrap_or_else(|| JsonValue::Array(Vec::new()));
            HotOutcome::Done(JsonValue::obj(vec![
                ("ok", JsonValue::Bool(false)),
                ("hot", JsonValue::Bool(true)),
                ("compiled", JsonValue::Bool(false)),
                ("reloaded", JsonValue::Bool(false)),
                ("checked", JsonValue::Bool(has_errs)),
                ("errors", errs),
                ("warnings", warn_json),
                ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
            ]))
        }
        "applied" => {
            let strict_errs = check_strict_bugs(&warnings, opts.strict);
            if !strict_errs.is_empty() {
                return HotOutcome::Done(JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(false)),
                    ("hot", JsonValue::Bool(true)),
                    ("strictFailed", JsonValue::Bool(true)),
                    ("errors", JsonValue::Array(strict_errs.into_iter().map(JsonValue::Str).collect())),
                    ("warnings", warn_json),
                    ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
                ]));
            }
            let patched = r.get_i64("patched").unwrap_or(0);
            let restored = r.get_i64("restored").unwrap_or(0);
            let mut out = JsonValue::obj(vec![
                ("ok", JsonValue::Bool(true)),
                ("hot", JsonValue::Bool(true)),
                ("compiled", JsonValue::Bool(false)),
                ("reloaded", JsonValue::Bool(false)),
                ("unchanged", JsonValue::Bool(patched == 0 && restored == 0)),
                ("patched", JsonValue::Int(patched)),
                ("restored", JsonValue::Int(restored)),
                ("errors", JsonValue::Array(Vec::new())),
                ("warnings", warn_json),
                ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
            ]);
            for k in [
                "methods",
                "results",
                "files",
                "lambdas",
                "notes",
                "lifecycle",
                "bridgeLifecycle",
                "coroutines",
                "newTypes",
                "clones",
            ] {
                if let Some(v) = r.get(k) {
                    out.set(k, v.clone());
                }
            }
            if let (Some(seq), Some(daemon)) = (r.get("seq"), r.get("daemon")) {
                write_last_applied(
                    project,
                    &JsonValue::obj(vec![
                        ("key", JsonValue::Int(key)),
                        ("seq", seq.clone()),
                        ("daemon", daemon.clone()),
                        ("result", out.clone()),
                        ("shown", JsonValue::Bool(true)),
                    ]),
                );
            }
            HotOutcome::Done(out)
        }
        "patch" => {
            let strict_errs = check_strict_bugs(&warnings, opts.strict);
            if !strict_errs.is_empty() {
                return HotOutcome::Done(JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(false)),
                    ("hot", JsonValue::Bool(true)),
                    ("strictFailed", JsonValue::Bool(true)),
                    ("errors", JsonValue::Array(strict_errs.into_iter().map(JsonValue::Str).collect())),
                    ("warnings", warn_json),
                    ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
                ]));
            }
            // Real Unity Bridge endpoint is POST /hotpatch with { patches, seq, daemon, newTypes };
            // also gracefully handle legacy mock shape { dll, methods } via POST /hotapply.
            // Release JIT inline retry: up to 3 rounds asking daemon to force-repatch verified callers.
            let mut a = JsonValue::Null;
            for inline_round in 0..=3 {
                let apply_res = if r.get("patches").is_some() {
                    let mut pb = JsonValue::obj(vec![(
                        "patches",
                        r.get("patches").cloned().unwrap_or(JsonValue::Array(Vec::new())),
                    )]);
                    for k in ["seq", "daemon", "newTypes"] {
                        if let Some(v) = r.get(k) {
                            pb.set(k, v.clone());
                        }
                    }
                    if r.get_bool("ephemeral") == Some(true) {
                        pb.set("ephemeral", JsonValue::Bool(true));
                    }
                    if r.get_bool("burstBypass") == Some(true) {
                        pb.set("burstBypass", JsonValue::Bool(true));
                    }
                    if !reen {
                        pb.set("reenable", JsonValue::Bool(false));
                    }
                    call_with_retry(project, "hotpatch", "POST", Some(&pb), 120_000, false)
                } else {
                    let mut ab = JsonValue::obj(vec![(
                        "dll",
                        r.get("dll").cloned().unwrap_or(JsonValue::Null),
                    )]);
                    for k in ["pdb", "methods", "restore"] {
                        if let Some(v) = r.get(k) {
                            ab.set(k, v.clone());
                        }
                    }
                    call_with_retry(project, "hotapply", "POST", Some(&ab), 120_000, false)
                };
                a = match apply_res {
                    Ok(v) => v,
                    Err(e) => {
                        return HotOutcome::Fallback {
                            note: format!("applying the patch failed: {}", e.user_message()),
                            needs_reload: false,
                            warnings,
                        };
                    }
                };
                let retry_targets: Option<Vec<JsonValue>> = if inline_round < 3
                    && a.get_bool("inlinedCanRetry") == Some(true)
                {
                    a.get("methods").and_then(|v| v.as_array()).and_then(|meths| {
                        let failed_items: Vec<&JsonValue> = meths
                            .iter()
                            .filter(|m| m.as_object().is_some() && m.get_bool("ok") == Some(false))
                            .collect();
                        if failed_items.is_empty() {
                            return None;
                        }
                        let mut targets = Vec::with_capacity(failed_items.len());
                        for m in failed_items {
                            if m.get_bool("inlined") != Some(true) {
                                return None;
                            }
                            let asm = m.get_str("assembly")?;
                            let tok = m.get_i64("token")?;
                            let mut obj = JsonValue::obj(vec![
                                ("assembly", JsonValue::Str(asm.to_string())),
                                ("token", JsonValue::Int(tok)),
                            ]);
                            if let Some(nm) = m.get_str("name") {
                                obj.set("name", JsonValue::Str(nm.to_string()));
                            }
                            targets.push(obj);
                        }
                        Some(targets)
                    })
                } else {
                    None
                };
                let Some(targets) = retry_targets else {
                    break;
                };
                let mut retry_payload = payload.clone();
                retry_payload.set("push", JsonValue::Bool(false));
                retry_payload.set("inlined", JsonValue::Array(targets));
                r = match hotpatch::hot_post(&ep, "patch", &retry_payload, 30_000) {
                    Ok(v) => v,
                    Err(e) => {
                        return HotOutcome::Fallback {
                            note: format!("inline caller retry failed: {e}"),
                            needs_reload: false,
                            warnings,
                        };
                    }
                };
                let r_st = r.get_str("status").unwrap_or("");
                if r_st == "errors" {
                    let errs = r
                        .get("errors")
                        .cloned()
                        .unwrap_or_else(|| JsonValue::Array(Vec::new()));
                    return HotOutcome::Done(JsonValue::obj(vec![
                        ("ok", JsonValue::Bool(false)),
                        ("hot", JsonValue::Bool(true)),
                        ("compiled", JsonValue::Bool(false)),
                        ("reloaded", JsonValue::Bool(false)),
                        ("checked", JsonValue::Bool(r.get_bool("checked") == Some(true))),
                        ("errors", errs),
                        ("warnings", warn_json),
                        ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
                    ]));
                }
                if r_st != "patch" {
                    let reason = r.get_str("reason").unwrap_or(r_st);
                    let cn = r.get_str("checkNote").unwrap_or("");
                    let extra = if cn.is_empty() {
                        String::new()
                    } else if cn.starts_with("quick check failed") || cn.starts_with("skipped") {
                        format!(" · {cn}")
                    } else {
                        format!(" · quick check found no errors ({cn})")
                    };
                    return HotOutcome::Fallback {
                        note: format!("{reason}{extra}"),
                        needs_reload: r.get_bool("needsReload") == Some(true),
                        warnings: normalize_warnings(r.get("analyzerWarnings")),
                    };
                }
            }
            if a.get_bool("ok") == Some(false) {
                if let Some(meths) = a.get("methods").and_then(|v| v.as_array()) {
                    let failed: Vec<String> = meths
                        .iter()
                        .filter(|m| m.as_object().is_some() && m.get_bool("ok") == Some(false))
                        .map(|m| {
                            format!(
                                "{}: {}",
                                m.get_str("name").unwrap_or(""),
                                m.get_str("error").unwrap_or("failed")
                            )
                        })
                        .collect();
                    if !failed.is_empty() {
                        let all_inlined = meths
                            .iter()
                            .filter(|m| m.get_bool("ok") == Some(false))
                            .all(|m| m.get_bool("inlined") == Some(true));
                        return HotOutcome::Fallback {
                            note: if all_inlined {
                                failed.join(" | ")
                            } else {
                                format!("applying the patch failed: {}", failed.join(" | "))
                            },
                            needs_reload: false,
                            warnings,
                        };
                    }
                }
                return HotOutcome::Fallback {
                    note: format!(
                        "applying the patch failed: {}",
                        a.get_str("error").unwrap_or("unknown")
                    ),
                    needs_reload: false,
                    warnings,
                };
            }
            if let Some(meths) = a.get("methods").and_then(|v| v.as_array()) {
                let failed: Vec<String> = meths
                    .iter()
                    .filter(|m| m.as_object().is_some() && m.get_bool("ok") == Some(false))
                    .map(|m| {
                        format!(
                            "{}: {}",
                            m.get_str("name").unwrap_or(""),
                            m.get_str("error").unwrap_or("failed")
                        )
                    })
                    .collect();
                if !failed.is_empty() {
                    return HotOutcome::Fallback {
                        note: format!("applying the patch failed: {}", failed.join(" | ")),
                        needs_reload: false,
                        warnings,
                    };
                }
            }
            // Sync new Unity messages if messageDriver is active (including empty [] to clear removed messages!)
            if s0.get_bool("messageDriver") == Some(true) {
                if let Some(msgs) = r.get("messages").and_then(|v| v.as_array()) {
                    let mb = JsonValue::obj(vec![("messages", JsonValue::Array(msgs.to_vec()))]);
                    let _ = call_with_retry(project, "hotmessages", "POST", Some(&mb), 30_000, false);
                }
            }
            if let Some(def) = r.get("deferred").and_then(|v| v.as_array()).filter(|a| !a.is_empty()) {
                clear_last_applied(project);
                let whats: Vec<&str> = def.iter().filter_map(|d| d.get_str("what")).collect();
                let cn = r.get_str("checkNote").unwrap_or("");
                let extra = if cn.is_empty() {
                    String::new()
                } else if cn.starts_with("quick check failed") || cn.starts_with("skipped") {
                    format!(" · {cn}")
                } else {
                    format!(" · quick check found no errors ({cn})")
                };
                return HotOutcome::Fallback {
                    note: format!(
                        "partial hot patch; a full compile is needed for {}{extra}",
                        whats.join(", ")
                    ),
                    needs_reload: false,
                    warnings,
                };
            }
            let patched = a
                .get_i64("patched")
                .or_else(|| a.get("methods").and_then(|v| v.as_array()).map(|arr| arr.len() as i64))
                .unwrap_or(0);
            let restored = a.get_i64("restored").unwrap_or(0);
            let mut out = JsonValue::obj(vec![
                ("ok", JsonValue::Bool(true)),
                ("hot", JsonValue::Bool(true)),
                ("compiled", JsonValue::Bool(false)),
                ("reloaded", JsonValue::Bool(false)),
                ("unchanged", JsonValue::Bool(patched == 0 && restored == 0)),
                ("patched", JsonValue::Int(patched)),
                ("restored", JsonValue::Int(restored)),
                ("errors", JsonValue::Array(Vec::new())),
                ("warnings", warn_json),
                ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
            ]);
            let mut notes_merged: Vec<JsonValue> = r
                .get("notes")
                .and_then(|v| v.as_array())
                .map(|a| a.to_vec())
                .unwrap_or_default();
            if let Some(aw) = a.get("warnings").and_then(|v| v.as_array()) {
                for w in aw {
                    if !w.as_str().map(|s| s.trim().is_empty()).unwrap_or(true) {
                        notes_merged.push(w.clone());
                    }
                }
            }
            for k in ["methods", "results", "files", "lambdas", "lifecycle", "coroutines", "newTypes"] {
                if let Some(v) = r.get(k) {
                    out.set(k, v.clone());
                }
            }
            if !notes_merged.is_empty() {
                out.set("notes", JsonValue::Array(notes_merged));
            }
            if let Some(lc) = a.get("lifecycle").filter(|v| v.as_array().map(|arr| !arr.is_empty()).unwrap_or(false)) {
                out.set("bridgeLifecycle", lc.clone());
            }
            if let Some(cl) = a.get("clones").filter(|v| v.as_array().map(|arr| !arr.is_empty()).unwrap_or(false)) {
                out.set("clones", cl.clone());
            }
            if let (Some(seq), Some(daemon)) = (r.get("seq"), r.get("daemon")) {
                write_last_applied(
                    project,
                    &JsonValue::obj(vec![
                        ("key", JsonValue::Int(key)),
                        ("seq", seq.clone()),
                        ("daemon", daemon.clone()),
                        ("result", out.clone()),
                        ("shown", JsonValue::Bool(true)),
                    ]),
                );
            }
            HotOutcome::Done(out)
        }
        _ => {
            let reason = r.get_str("reason").unwrap_or(status_str);
            let cn = r.get_str("checkNote").unwrap_or("");
            let extra = if cn.is_empty() {
                String::new()
            } else if cn.starts_with("quick check failed") || cn.starts_with("skipped") {
                format!(" · {cn}")
            } else {
                format!(" · quick check found no errors ({cn})")
            };
            HotOutcome::Fallback {
                note: format!("{reason}{extra}"),
                needs_reload: r.get_bool("needsReload") == Some(true),
                warnings,
            }
        }
    }
}

/// Complete native compile (HotPatch first -> background or waited full Unity compile + restartPlay).
pub fn compile_project(project: &Path, root: &Path, opts: &CompileOpts) -> Result<JsonValue, String> {
    let t0 = Instant::now();
    let use_hot = opts.hot && env::var("UNITYLAB_HOT").ok().as_deref() != Some("0");
    let analyze = resolve_analyze_mode(opts);

    // Settle any previous background compile first
    if bg_file(project).is_file() {
        if opts.restart_play && probe_status(project, 2000).and_then(|s| s.get_bool("isPlaying")) == Some(true) {
            let _ = fs::remove_file(bg_file(project));
        } else if let Some(bg) = settle_bg_compile(project) {
            if bg.get_bool("ok") == Some(false) {
                return Ok(bg);
            }
        }
    }

    // Fast-path: check /status once; only long-poll /wait if Editor is currently compiling/updating
    let s0 = if let Some(s) = probe_status(project, 2500) {
        if s.get_str("codeVersion").is_some() && idle(&s) {
            s
        } else {
            let wb0 = JsonValue::obj(vec![("wantIdle", JsonValue::Bool(true))]);
            let w0 = wait_status_or_bridge(
                project,
                &wb0,
                |st| st.get_str("codeVersion").is_some() && idle(st),
                opts.timeout_ms.min(120_000),
                80,
            );
            match w0.status {
                Some(s2) if w0.ok => s2,
                _ => {
                    return Err(w0
                        .error
                        .unwrap_or_else(|| "Unity Editor did not become idle before compile".into()));
                }
            }
        }
    } else {
        let wb0 = JsonValue::obj(vec![("wantIdle", JsonValue::Bool(true))]);
        let w0 = wait_status_or_bridge(
            project,
            &wb0,
            |st| st.get_str("codeVersion").is_some() && idle(st),
            opts.timeout_ms.min(120_000),
            80,
        );
        match w0.status {
            Some(s2) if w0.ok => s2,
            _ => {
                return Err(w0
                    .error
                    .unwrap_or_else(|| "Unity Editor did not become idle before compile".into()));
            }
        }
    };

    // Sync dirty non-script assets if reported by bridge
    if s0.get_i64("assetsDirty").unwrap_or(0) > 0 {
        let ab = JsonValue::obj(vec![("paths", JsonValue::Array(Vec::new()))]);
        let _ = call_with_retry(project, "assetsync", "POST", Some(&ab), 120_000, true);
    }

    let mut hot_note: Option<String> = None;
    let mut needs_reload = false;
    let mut fallback_warnings: Vec<String> = Vec::new();

    if use_hot {
        match hot_compile_inner(project, root, &s0, t0, opts, &analyze) {
            HotOutcome::Done(mut res) => {
                let is_playing_now = s0.get_bool("isPlaying") == Some(true);
                if is_playing_now {
                    res.set("isPlaying", JsonValue::Bool(true));
                }
                if opts.restart_play
                    && is_playing_now
                    && res.get_bool("ok") == Some(true)
                    && has_stale_lifecycle(&res)
                {
                    let stop_b = JsonValue::obj(vec![("cmd", JsonValue::Str("stop".into()))]);
                    let _ = call_with_retry(project, "cmd", "POST", Some(&stop_b), 30_000, false);
                    let wb_stop = JsonValue::obj(vec![("wantNotPlaying", JsonValue::Bool(true))]);
                    let _ = wait_status_or_bridge(
                        project,
                        &wb_stop,
                        |st| st.get_bool("isPlaying") != Some(true) && idle(st),
                        30_000,
                        50,
                    );
                    let play_b = JsonValue::obj(vec![
                        ("cmd", JsonValue::Str("play".into())),
                        ("current", JsonValue::Bool(true)),
                    ]);
                    let pr = call_with_retry(project, "cmd", "POST", Some(&play_b), 120_000, false);
                    let replayed = pr
                        .as_ref()
                        .ok()
                        .map(|r| r.get_bool("ok") != Some(false))
                        .unwrap_or(false);
                    if replayed {
                        let held = pr
                            .as_ref()
                            .ok()
                            .and_then(|r| r.get_bool("holdArmed"))
                            .unwrap_or(false);
                        let _ = wait_playing(project, 2, held, 120_000);
                        clear_kept_play(project);
                    }
                    res.set("playRestarted", JsonValue::Bool(replayed));
                    res.set("ms", JsonValue::Int(t0.elapsed().as_millis() as i64));
                }
                note_compile(project, &res, opts);
                return Ok(res);
            }
            HotOutcome::Fallback {
                note,
                needs_reload: nr,
                warnings,
            } => {
                hot_note = Some(note);
                needs_reload = nr;
                fallback_warnings = warnings;
            }
        }
    }

    let strict_errs = check_strict_bugs(&fallback_warnings, opts.strict);
    if !strict_errs.is_empty() {
        let out = JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("hot", JsonValue::Bool(false)),
            ("strictFailed", JsonValue::Bool(true)),
            ("compiled", JsonValue::Bool(false)),
            ("reloaded", JsonValue::Bool(false)),
            ("errors", JsonValue::Array(strict_errs.into_iter().map(JsonValue::Str).collect())),
            (
                "warnings",
                JsonValue::Array(fallback_warnings.into_iter().map(JsonValue::Str).collect()),
            ),
            ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
        ]);
        note_compile(project, &out, opts);
        return Ok(out);
    }

    let is_playing = s0.get_bool("isPlaying") == Some(true);
    if opts.require_hot && is_playing {
        let reason = hot_note
            .clone()
            .unwrap_or_else(|| "code changes require a full Unity compile".into());
        let out = JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("hot", JsonValue::Bool(false)),
            ("compiled", JsonValue::Bool(false)),
            ("reloaded", JsonValue::Bool(false)),
            ("needsFullCompile", JsonValue::Bool(true)),
            ("hotNote", JsonValue::Str(reason.clone())),
            (
                "errors",
                JsonValue::Array(vec![JsonValue::Str(format!(
                    "cannot hot-patch into the open Play session ({reason}): re-run the scenario from step 1 without --from so Unity can exit Play and do a full compile"
                ))]),
            ),
            ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
        ]);
        note_compile(project, &out, opts);
        return Ok(out);
    }
    if needs_reload && is_playing && !opts.restart_play {
        let out = JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("hot", JsonValue::Bool(false)),
            ("compiled", JsonValue::Bool(false)),
            ("reloaded", JsonValue::Bool(false)),
            ("needsFullCompile", JsonValue::Bool(true)),
            ("needsReload", JsonValue::Bool(true)),
            (
                "errors",
                JsonValue::Array(vec![JsonValue::Str(
                    "reverting this needs a domain reload: stop Play, then compile again (or pass --restart-play)".into(),
                )]),
            ),
            ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
        ]);
        note_compile(project, &out, opts);
        return Ok(out);
    }

    // Background compile fast-return when quick Roslyn check found 0 errors and !wait
    if !opts.wait
        && !needs_reload
        && use_hot
        && !is_playing
        && s0.get_bool("hasCompileErrors") != Some(true)
        && s0.get("compileRequested").is_some()
        && hot_note
            .as_deref()
            .map(|n| n.contains("quick check found no errors"))
            .unwrap_or(false)
    {
        let meta = JsonValue::obj(vec![
            ("domain", JsonValue::Int(s0.get_i64("domain").unwrap_or(0))),
            (
                "compileFinished",
                JsonValue::Int(s0.get_i64("compileFinished").unwrap_or(0)),
            ),
            ("reason", JsonValue::Str(hot_note.clone().unwrap_or_default())),
        ]);
        let bf = bg_file(project);
        if let Some(p) = bf.parent() {
            let _ = fs::create_dir_all(p);
        }
        let _ = fs::write(&bf, meta.to_compact_string());
        let _ = call_once(project, "compile", "POST", Some(&JsonValue::Object(Vec::new())), 500);
        let bg_out = JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("hot", JsonValue::Bool(false)),
            ("background", JsonValue::Bool(true)),
            ("compiled", JsonValue::Bool(true)),
            ("reloaded", JsonValue::Bool(false)),
            ("errors", JsonValue::Array(Vec::new())),
            (
                "warnings",
                JsonValue::Array(fallback_warnings.into_iter().map(JsonValue::Str).collect()),
            ),
            ("hotNote", JsonValue::Str(hot_note.unwrap_or_default())),
            ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
        ]);
        note_compile(project, &bg_out, opts);
        return Ok(bg_out);
    }

    // Restart Play around full compile when requested
    if is_playing && opts.restart_play {
        let stop_b = JsonValue::obj(vec![("cmd", JsonValue::Str("stop".into()))]);
        let _ = call_with_retry(project, "cmd", "POST", Some(&stop_b), 30_000, false);
        let wb_stop = JsonValue::obj(vec![("wantNotPlaying", JsonValue::Bool(true))]);
        let _ = wait_status_or_bridge(
            project,
            &wb_stop,
            |st| st.get_bool("isPlaying") != Some(true) && idle(st),
            30_000,
            50,
        );
        let mut inner_opts = opts.clone();
        inner_opts.hot = false;
        inner_opts.wait = true;
        inner_opts.restart_play = false;
        inner_opts.analyze = Some("none".into());
        let mut inner = compile_project(project, root, &inner_opts)?;
        if inner.get_bool("ok") == Some(true) {
            let play_b = JsonValue::obj(vec![
                ("cmd", JsonValue::Str("play".into())),
                ("current", JsonValue::Bool(true)),
            ]);
            let pr = call_with_retry(project, "cmd", "POST", Some(&play_b), 120_000, false);
            let replayed = pr
                .as_ref()
                .ok()
                .map(|r| r.get_bool("ok") != Some(false))
                .unwrap_or(false);
            if replayed {
                let held = pr
                    .as_ref()
                    .ok()
                    .and_then(|r| r.get_bool("holdArmed"))
                    .unwrap_or(false);
                let _ = wait_playing(project, 2, held, 120_000);
                clear_kept_play(project);
            }
            inner.set("playRestarted", JsonValue::Bool(replayed));
        }
        inner.set("ms", JsonValue::Int(t0.elapsed().as_millis() as i64));
        if let Some(hn) = hot_note {
            inner.set("hotNote", JsonValue::Str(hn));
        }
        return Ok(inner);
    }

    // Full Unity compile via POST /compile
    let t0_epoch_ms = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0);
    let base_pid = s0.get_i64("processId").unwrap_or(0);
    let base_dom = s0.get_i64("domain").unwrap_or(0);
    let base_fin = s0.get_i64("compileFinished").unwrap_or(0);
    let base_started = s0.get_i64("compileStarted").unwrap_or(0);
    let req_body = if needs_reload {
        JsonValue::obj(vec![("recompile", JsonValue::Bool(true))])
    } else {
        JsonValue::Object(Vec::new())
    };
    let cr = call_once(project, "compile", "POST", Some(&req_body), 30_000);
    if let Ok(ref r) = cr {
        if r.get_bool("ok") == Some(false) {
            return Err(r.get_str("error").unwrap_or("compile failed").to_string());
        }
        if r.get_bool("compileDeferred") == Some(true) {
            hotpatch::hot_remember(project, root, t0_epoch_ms);
            hotpatch::schedule_hot_snapshot(project, root, &s0, true, true);
            let mut def_out = JsonValue::obj(vec![
                ("ok", JsonValue::Bool(true)),
                ("hot", JsonValue::Bool(false)),
                ("compiled", JsonValue::Bool(false)),
                ("compileDeferred", JsonValue::Bool(true)),
                ("isPlaying", JsonValue::Bool(true)),
                ("errors", JsonValue::Array(Vec::new())),
                ("warnings", JsonValue::Array(fallback_warnings.into_iter().map(JsonValue::Str).collect())),
                ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
            ]);
            if let Some(hn) = hot_note {
                def_out.set("hotNote", JsonValue::Str(hn));
            }
            note_compile(project, &def_out, opts);
            return Ok(def_out);
        }
    }

    // Wait for compile & domain reload using event-driven POST /wait (wait2) when supported,
    // waking on the exact Editor pump frame and cutting no-op full-compile checks from ~1500 ms to ~10 ms.
    let t_wait = Instant::now();
    let deadline = t0 + Duration::from_millis(opts.timeout_ms);
    let mut saw_work = cr
        .as_ref()
        .ok()
        .map(|r| {
            r.get_bool("isCompiling") == Some(true)
                || r.get_bool("packagesResolved") == Some(true)
                || r.get_i64("compileStarted").unwrap_or(0) > base_started
                || r.get_i64("domain").unwrap_or(base_dom) != base_dom
        })
        .unwrap_or(true); // network disconnect during reload counts as work!
    let expect_compile = saw_work || hot_note.is_some() || needs_reload;
    let mut use_wait2 = crate::bridge_wait::has_cap(project, "wait2", Some(&s0));
    let mut last_st = cr.ok().unwrap_or_else(|| s0.clone());

    while Instant::now() < deadline {
        if use_wait2 {
            let rem = deadline
                .saturating_duration_since(Instant::now())
                .as_millis() as u64;
            let slice = rem.min(1500).max(50);
            let wb = JsonValue::obj(vec![
                ("sincePid", JsonValue::Int(base_pid)),
                ("sinceDomain", JsonValue::Int(base_dom)),
                ("sinceStarted", JsonValue::Int(base_started)),
                ("sinceFinished", JsonValue::Int(base_fin)),
                ("expectCompile", JsonValue::Bool(expect_compile)),
                ("minPumps", JsonValue::Int(2)),
                ("minIdleMs", JsonValue::Int(0)),
                ("timeoutMs", JsonValue::Int(slice as i64)),
            ]);
            match call_once(project, "wait", "POST", Some(&wb), slice + 2000) {
                Ok(w) => {
                    if w.get_bool("ok") == Some(true) {
                        if w.get_bool("reloading") == Some(true) {
                            saw_work = true;
                            crate::bridge::invalidate_bridge_cache(project);
                            thread::sleep(Duration::from_millis(25));
                            continue;
                        }
                        if w.get_bool("ready") == Some(true) {
                            if let Some(st) = w.get("status").cloned() {
                                let cur_dom = st.get_i64("domain").unwrap_or(base_dom);
                                let cur_fin = st.get_i64("compileFinished").unwrap_or(base_fin);
                                let cur_started = st.get_i64("compileStarted").unwrap_or(base_started);
                                let compiling = !idle(&st);
                                if compiling || cur_dom != base_dom || cur_started > base_started || cur_fin > base_fin {
                                    saw_work = true;
                                }
                                let done = !compiling
                                    && (cur_dom != base_dom
                                        || !needs_reload
                                        || st.get_bool("isPlaying") == Some(true)
                                        || st.get_bool("compileDeferred") == Some(true)
                                        || st.get_bool("hasCompileErrors") == Some(true));
                                last_st = st;
                                if done {
                                    break;
                                }
                                continue;
                            }
                        }
                        if w.get_bool("timeout") == Some(true) {
                            if let Some(st) = w.get("lastStatus").cloned() {
                                if st.as_object().is_some() {
                                    last_st = st;
                                }
                            }
                            continue;
                        }
                    }
                    // Mock or legacy bridge returned non-wait2 reply -> fall back cleanly to status polling
                    use_wait2 = false;
                }
                Err(crate::bridge::BridgeError::Http { status: 400 | 404, .. }) => {
                    use_wait2 = false;
                }
                Err(crate::bridge::BridgeError::NotConnected(_))
                | Err(crate::bridge::BridgeError::Http { reloading: true, .. }) => {
                    saw_work = true;
                    thread::sleep(Duration::from_millis(25));
                }
                Err(_) => {
                    thread::sleep(Duration::from_millis(40));
                }
            }
            continue;
        }

        thread::sleep(Duration::from_millis(if saw_work { 25 } else { 80 }));
        if let Some(st) = probe_status(project, 2000) {
            let cur_dom = st.get_i64("domain").unwrap_or(base_dom);
            let cur_fin = st.get_i64("compileFinished").unwrap_or(base_fin);
            let cur_started = st.get_i64("compileStarted").unwrap_or(base_started);
            let compiling = st.get_bool("isCompiling") == Some(true) || st.get_bool("isUpdating") == Some(true);
            if compiling || cur_dom != base_dom || cur_started > base_started || cur_fin > base_fin {
                saw_work = true;
            }
            last_st = st;
            if !compiling && (cur_dom != base_dom || cur_fin > base_fin || (!saw_work && t_wait.elapsed().as_millis() > 1500)) {
                break;
            }
        } else {
            saw_work = true;
        }
    }

    clear_last_applied(project);
    let has_err = last_st.get_bool("hasCompileErrors") == Some(true);
    let errs = last_st
        .get("compileErrors")
        .cloned()
        .unwrap_or_else(|| JsonValue::Array(Vec::new()));
    let reloaded = last_st.get_i64("domain").unwrap_or(base_dom) != base_dom;
    let compiled = saw_work || reloaded || last_st.get_i64("compileFinished").unwrap_or(base_fin) > base_fin;
    if !has_err {
        // Fast (~1-2 ms) PDB-verified source capture before returning, then snapshot baselines off the critical path
        // (prevents blocking eval/scenario/test for 0.4-1.7 s after every full compile; HotPatch.AutoWarm also warms on domain reload).
        if compiled || reloaded {
            hotpatch::hot_remember(project, root, t0_epoch_ms);
        }
        hotpatch::schedule_hot_snapshot(project, root, &last_st, !compiled && !reloaded, false);
    }
    let mut out = JsonValue::obj(vec![
        ("ok", JsonValue::Bool(!has_err)),
        ("hot", JsonValue::Bool(false)),
        ("compiled", JsonValue::Bool(compiled)),
        ("reloaded", JsonValue::Bool(reloaded)),
        ("unchanged", JsonValue::Bool(!compiled && !has_err)),
        ("errors", errs),
        (
            "warnings",
            JsonValue::Array(fallback_warnings.into_iter().map(JsonValue::Str).collect()),
        ),
        ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
    ]);
    if let Some(hn) = hot_note {
        out.set("hotNote", JsonValue::Str(hn));
    }
    if let Some(cm) = last_st.get_i64("lastCompileMs") {
        out.set("compileMs", JsonValue::Int(cm));
    }
    if reloaded {
        let batch_mode = last_st.get_bool("batchMode") != Some(false);
        if let Some(rp) = last_reload_profile(project, batch_mode, t0_epoch_ms) {
            out.set("reload", rp);
        }
    }
    note_compile(project, &out, opts);
    Ok(out)
}

fn last_reload_profile(project: &Path, batch_mode: bool, since_ms: i64) -> Option<JsonValue> {
    let mut log_ms: i64 = 0;
    let mut log_top: Vec<String> = Vec::new();
    let log_path = if batch_mode {
        data_dir(project).join("unity-batch.log")
    } else {
        Path::new(&env::var("LOCALAPPDATA").unwrap_or_default())
            .join("Unity")
            .join("Editor")
            .join("Editor.log")
    };
    if let Ok(meta) = fs::metadata(&log_path) {
        let mtime_ms = meta
            .modified()
            .ok()
            .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
            .map(|d| d.as_millis() as i64)
            .unwrap_or(0);
        if mtime_ms >= since_ms - 1000 {
            if let Ok(mut f) = fs::File::open(&log_path) {
                let sz = meta.len();
                let len = sz.min(256 * 1024);
                if f.seek(SeekFrom::Start(sz - len)).is_ok() {
                    let mut buf = vec![0u8; len as usize];
                    if let Ok(n) = f.read(&mut buf) {
                        buf.truncate(n);
                        let text = String::from_utf8_lossy(&buf);
                        if let Some(at) = text.rfind("Domain Reload Profiling:") {
                            let mut lines = text[at..].lines();
                            if let Some(first) = lines.next() {
                                if let Some(rest) = first.split("Domain Reload Profiling:").nth(1) {
                                    let num: String = rest
                                        .trim()
                                        .chars()
                                        .take_while(|c| c.is_ascii_digit())
                                        .collect();
                                    if let Ok(v) = num.parse::<i64>() {
                                        log_ms = v;
                                    }
                                }
                            }
                            let mut parts: Vec<(String, i64, usize)> = Vec::new();
                            for l in lines.take(60) {
                                let depth = l.bytes().take_while(|&b| b == b'\t').count();
                                if depth == 0 {
                                    if !parts.is_empty() {
                                        break;
                                    }
                                    continue;
                                }
                                let trimmed = &l[depth..];
                                let Some(op) = trimmed.find(" (") else {
                                    if !parts.is_empty() {
                                        break;
                                    }
                                    continue;
                                };
                                let name = trimmed[..op].trim();
                                let rest = &trimmed[op + 2..];
                                let Some(ms_end) = rest.find("ms)") else {
                                    continue;
                                };
                                if let Ok(v) = rest[..ms_end].trim().parse::<i64>() {
                                    parts.push((name.to_string(), v, depth));
                                }
                            }
                            let mut leaves: Vec<(String, i64)> = Vec::new();
                            for i in 0..parts.len() {
                                let has_child = parts.get(i + 1).map(|p| p.2 > parts[i].2).unwrap_or(false);
                                if !has_child && parts[i].1 >= 50 {
                                    leaves.push((parts[i].0.clone(), parts[i].1));
                                }
                            }
                            leaves.sort_by(|a, b| b.1.cmp(&a.1));
                            log_top = leaves
                                .into_iter()
                                .take(4)
                                .map(|(n, v)| format!("{n} {v}"))
                                .collect();
                        }
                    }
                }
            }
        }
    }

    let mut bridge_prof: Option<JsonValue> = None;
    let pf = data_dir(project).join("last-reload-profile.json");
    if let Ok(meta) = fs::metadata(&pf) {
        let mtime_ms = meta
            .modified()
            .ok()
            .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
            .map(|d| d.as_millis() as i64)
            .unwrap_or(0);
        if mtime_ms >= since_ms - 2000 {
            if let Ok(raw) = fs::read_to_string(&pf) {
                if let Ok(v) = parse_json(&raw) {
                    let at_utc = v.get_i64("atUtcMs").unwrap_or(0);
                    if since_ms == 0 || at_utc == 0 || at_utc >= since_ms - 2000 {
                        bridge_prof = Some(v);
                    }
                }
            }
        }
    }

    if log_ms <= 0 && bridge_prof.is_none() {
        return None;
    }
    let ms = if log_ms > 0 {
        log_ms
    } else {
        bridge_prof
            .as_ref()
            .and_then(|b| b.get_i64("afterReloadMs").or_else(|| b.get_i64("firstDelayMs")))
            .unwrap_or(0)
    };
    let mut obj = JsonValue::obj(vec![
        ("ms", JsonValue::Int(ms)),
        (
            "top",
            JsonValue::Array(log_top.into_iter().map(JsonValue::Str).collect()),
        ),
    ]);
    if let Some(ref bp) = bridge_prof {
        if let Some(arr) = bp.get("slowInitCallbacks").and_then(|v| v.as_array()) {
            let filtered: Vec<JsonValue> = arr
                .iter()
                .filter(|x| x.get_i64("ms").unwrap_or(0) >= 15)
                .take(5)
                .cloned()
                .collect();
            if !filtered.is_empty() {
                obj.set("slowInit", JsonValue::Array(filtered));
            }
        }
        if let Some(arr) = bp.get("slowPostprocessors").and_then(|v| v.as_array()) {
            let filtered: Vec<JsonValue> = arr
                .iter()
                .filter(|x| x.get_i64("ms").unwrap_or(0) >= 15)
                .take(5)
                .cloned()
                .collect();
            if !filtered.is_empty() {
                obj.set("slowPost", JsonValue::Array(filtered));
            }
        }
        if let Some(arr) = bp.get("initOnLoadAssemblies").and_then(|v| v.as_array()) {
            let top_asms: Vec<JsonValue> = arr.iter().take(5).cloned().collect();
            if !top_asms.is_empty() {
                obj.set("initAssemblies", JsonValue::Array(top_asms));
            }
        }
    }
    Some(obj)
}

/// Format compile result lines matching tools/client/formatters.mjs:compileSummary.
pub fn compile_summary(project: &Path, r: &JsonValue) -> Vec<String> {
    let ok = r.get_bool("ok") != Some(false);
    let ms = r.get_i64("ms").unwrap_or(0);
    let mut lines = Vec::new();
    if !ok {
        let errs = r.get("errors").and_then(|v| v.as_array()).unwrap_or(&[]);
        let head = if r.get_bool("strictFailed") == Some(true) {
            format!(
                "strict analyzer check failed: {} · {ms} ms",
                plural(errs.len() as i64, "issue")
            )
        } else {
            let chk = if r.get_bool("checked") == Some(true) {
                " (quick check)"
            } else {
                ""
            };
            format!(
                "compile failed{chk}: {} · {ms} ms",
                plural(errs.len() as i64, "error")
            )
        };
        lines.push(head);
        for (idx, e) in errs.iter().take(20).enumerate() {
            if let Some(es) = e.as_str() {
                lines.push(format!("  {es}"));
                if idx < 3 {
                    for cl in code_context(project, es, 2) {
                        lines.push(format!("  {cl}"));
                    }
                }
            }
        }
        return lines;
    }

    if r.get_bool("hot") == Some(true) {
        let patched = r.get_i64("patched").unwrap_or(0);
        let restored = r.get_i64("restored").unwrap_or(0);
        if patched > 0 {
            let rn = if restored > 0 {
                format!(", restored {} to original", plural(restored, "method"))
            } else {
                String::new()
            };
            lines.push(format!(
                "hot-patched {}{rn}: new code runs now, no recompile · {ms} ms",
                plural(patched, "method")
            ));
            if let Some(methods) = r.get("methods").and_then(|v| v.as_array()).filter(|a| !a.is_empty()) {
                let list: Vec<&str> = methods.iter().filter_map(|x| x.as_str()).collect();
                lines.push(format!("  methods: {}", list.join(", ")));
            }
        } else if restored > 0 {
            lines.push(format!(
                "restored {} to original (code edited back): the compiled code runs again · {ms} ms",
                plural(restored, "method")
            ));
        } else {
            lines.push(format!("no code changes · {ms} ms"));
        }
    } else if r.get_bool("background") == Some(true) {
        lines.push(format!(
            "full compile started in background (quick check found no errors) · {ms} ms"
        ));
    } else if r.get_bool("compileDeferred") == Some(true) {
        lines.push(format!(
            "compile deferred until Play stops (new code is NOT running yet; pass restartPlay: true / --restart-play to restart Play and apply) · {ms} ms"
        ));
    } else if r.get_bool("compiled") == Some(true) {
        let rel = if r.get_bool("reloaded") == Some(true) {
            ", domain reloaded"
        } else {
            ""
        };
        lines.push(format!("full compile succeeded{rel} · {ms} ms"));
    } else {
        lines.push(format!("no code changes · {ms} ms"));
    }

    if r.get_bool("playRestarted") == Some(true) {
        lines.push("  Play restarted so the updated code runs from Awake/Start".to_string());
    }
    if let Some(rel) = r.get("reload") {
        let rms = rel.get_i64("ms").unwrap_or(0);
        let top: Vec<&str> = rel
            .get("top")
            .and_then(|v| v.as_array())
            .map(|a| a.iter().filter_map(|x| x.as_str()).collect())
            .unwrap_or_default();
        if rms > 0 {
            if top.is_empty() {
                lines.push(format!("  domain reload {rms} ms"));
            } else {
                lines.push(format!("  domain reload {rms} ms ({})", top.join(", ")));
            }
        }
        if let Some(arr) = rel.get("slowInit").and_then(|v| v.as_array()).filter(|a| !a.is_empty()) {
            let items: Vec<String> = arr
                .iter()
                .filter_map(|x| {
                    Some(format!(
                        "{} {} ms",
                        x.get_str("name")?,
                        x.get_i64("ms").unwrap_or(0)
                    ))
                })
                .collect();
            if !items.is_empty() {
                lines.push(format!("  slow init callbacks: {}", items.join(", ")));
            }
        }
        if let Some(arr) = rel.get("slowPost").and_then(|v| v.as_array()).filter(|a| !a.is_empty()) {
            let items: Vec<String> = arr
                .iter()
                .filter_map(|x| {
                    let calls = x.get_i64("calls").unwrap_or(1);
                    let suffix = if calls > 1 {
                        format!(" ({calls}x)")
                    } else {
                        String::new()
                    };
                    Some(format!(
                        "{} {} ms{suffix}",
                        x.get_str("name")?,
                        x.get_i64("ms").unwrap_or(0)
                    ))
                })
                .collect();
            if !items.is_empty() {
                lines.push(format!("  slow postprocessors: {}", items.join(", ")));
            }
        }
        let has_init_top = top.iter().any(|t| t.to_ascii_lowercase().contains("initializeonload"));
        if rms >= 1500 || has_init_top {
            if let Some(arr) = rel
                .get("initAssemblies")
                .and_then(|v| v.as_array())
                .filter(|a| !a.is_empty())
            {
                let items: Vec<String> = arr
                    .iter()
                    .filter_map(|x| {
                        Some(format!(
                            "{} ({})",
                            x.get_str("assembly")?,
                            x.get_i64("count").unwrap_or(0)
                        ))
                    })
                    .collect();
                if !items.is_empty() {
                    lines.push(format!("  [InitializeOnLoad] hooks: {}", items.join(", ")));
                }
            }
        }
    }
    if let Some(hn) = r.get_str("hotNote").filter(|s| !s.is_empty()) {
        lines.push(format!("  hot-reload note: {hn}"));
    }
    if let Some(notes) = r.get("notes").and_then(|v| v.as_array()) {
        for n in notes.iter().take(10) {
            if let Some(s) = n.as_str().filter(|x| !x.trim().is_empty()) {
                lines.push(format!("  note: {s}"));
            }
        }
    }
    if let Some(lc) = r.get("bridgeLifecycle").and_then(|v| v.as_array()) {
        for item in lc.iter().take(8) {
            let act = item.get_str("action").unwrap_or("");
            if act.starts_with("stale") {
                let what = item
                    .get_str("method")
                    .or_else(|| item.get_str("name"))
                    .unwrap_or("Awake/Start");
                let msg = item
                    .get_str("note")
                    .or_else(|| item.get_str("message"))
                    .unwrap_or("already ran before hot reload; pass restartPlay: true (--restart-play) to re-run it");
                let line = format!("  lifecycle ({what}): {msg}");
                if !lines.iter().any(|l| l.contains(what) && l.contains("already ran")) {
                    lines.push(line);
                }
            }
        }
    }
    if let Some(warns) = r.get("warnings").and_then(|v| v.as_array()) {
        for w in warns.iter().take(10) {
            if let Some(s) = w.as_str() {
                lines.push(format!("  warning: {s}"));
            }
        }
    }
    lines
}

/// Port of tools/client/compile-flow.mjs:editWithAutoCompile
pub fn edit_with_auto_compile(
    project: &Path,
    root: &Path,
    body: &JsonValue,
) -> Result<JsonValue, String> {
    let _ = settle_bg_compile(project);
    let r = call_with_retry(project, "edit", "POST", Some(body), 610_000, false)
        .map_err(|e| format!("bridge /edit failed: {}", e.user_message()))?;
    if r.get_bool("ok") != Some(false) {
        return Ok(r);
    }
    let msg = r.get_str("error").unwrap_or("");
    let needs_compile = msg.contains("is a new script running from a hot patch, not compiled by Unity yet")
        || msg.contains("the script must be compiled")
        || msg.contains("the class must be compiled");
    if !needs_compile {
        return Ok(r);
    }
    let mut copts = CompileOpts::default();
    copts.hot = false;
    copts.wait = true;
    copts.analyze = Some("none".into());
    let cr = compile_project(project, root, &copts)?;
    if cr.get_bool("ok") == Some(false) {
        return Ok(cr);
    }
    call_with_retry(project, "edit", "POST", Some(body), 610_000, false)
        .map_err(|e| format!("bridge /edit retry failed: {}", e.user_message()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn strict_bug_filter_detects_bug_tags() {
        let warns = vec![
            "[perf/UNT0001] Player.cs:5 empty Update".to_string(),
            "[bug/UNT0008] Player.cs:9 null propagation on UnityEngine.Object".to_string(),
        ];
        assert!(check_strict_bugs(&warns, false).is_empty());
        let errs = check_strict_bugs(&warns, true);
        assert_eq!(errs.len(), 1);
        assert!(errs[0].contains("UNT0008"));
    }

    #[test]
    fn stale_lifecycle_detection_and_summary_notes() {
        let res = JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("hot", JsonValue::Bool(true)),
            ("patched", JsonValue::Int(1)),
            ("ms", JsonValue::Int(140)),
            ("playRestarted", JsonValue::Bool(true)),
            (
                "notes",
                JsonValue::Array(vec![JsonValue::Str("Player.Start already ran".into())]),
            ),
            (
                "bridgeLifecycle",
                JsonValue::Array(vec![JsonValue::obj(vec![
                    ("action", JsonValue::Str("stale_start".into())),
                    ("method", JsonValue::Str("Player.Start".into())),
                ])]),
            ),
        ]);
        assert!(has_stale_lifecycle(&res));
        let lines = compile_summary(Path::new("."), &res).join("\n");
        assert!(lines.contains("hot-patched 1 method"));
        assert!(lines.contains("Play restarted"));
        assert!(lines.contains("Player.Start already ran"));

        let deferred = JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("hot", JsonValue::Bool(false)),
            ("compiled", JsonValue::Bool(false)),
            ("compileDeferred", JsonValue::Bool(true)),
            ("hotNote", JsonValue::Str("added new serialized field".into())),
            ("ms", JsonValue::Int(95)),
        ]);
        assert!(!has_stale_lifecycle(&deferred));
        let dlines = compile_summary(Path::new("."), &deferred).join("\n");
        assert!(dlines.contains("NOT running yet"));
        assert!(dlines.contains("--restart-play"));
        assert!(dlines.contains("added new serialized field"));
    }

    #[test]
    fn reload_profile_merges_log_and_bridge_json_and_formats_summary() {
        let dir = env::temp_dir().join(format!("ul_reload_prof_{}", random_hex(6)));
        let lab = dir.join("Library").join("UnityLab");
        let _ = fs::create_dir_all(&lab);
        let now_ms = std::time::SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_millis() as i64;
        fs::write(
            lab.join("unity-batch.log"),
            "Domain Reload Profiling: 5720ms\n\tProcessInitializeOnLoadAttributes (2310ms)\n\tLoadAssemblies (890ms)\n",
        )
        .unwrap();
        fs::write(
            lab.join("last-reload-profile.json"),
            format!(
                "{{\"ok\":true,\"atUtcMs\":{now_ms},\"afterReloadMs\":5700,\"slowInitCallbacks\":[{{\"name\":\"Odin.Init\",\"ms\":610,\"calls\":1}}],\"slowPostprocessors\":[{{\"name\":\"SpinePost.OnPostprocessAllAssets\",\"ms\":340,\"calls\":2}}],\"initOnLoadAssemblies\":[{{\"assembly\":\"Assembly-CSharp-Editor\",\"count\":31}}]}}"
            ),
        )
        .unwrap();
        let rp = last_reload_profile(&dir, true, now_ms - 1000).expect("reload profile");
        assert_eq!(rp.get_i64("ms"), Some(5720));
        let res = JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("hot", JsonValue::Bool(false)),
            ("compiled", JsonValue::Bool(true)),
            ("reloaded", JsonValue::Bool(true)),
            ("ms", JsonValue::Int(6100)),
            ("reload", rp),
        ]);
        let summary = compile_summary(&dir, &res).join("\n");
        assert!(summary.contains("domain reload 5720 ms"));
        assert!(summary.contains("ProcessInitializeOnLoadAttributes 2310"));
        assert!(summary.contains("slow init callbacks: Odin.Init 610 ms"));
        assert!(summary.contains("slow postprocessors: SpinePost.OnPostprocessAllAssets 340 ms (2x)"));
        assert!(summary.contains("[InitializeOnLoad] hooks: Assembly-CSharp-Editor (31)"));
        let _ = fs::remove_dir_all(&dir);
    }
}
