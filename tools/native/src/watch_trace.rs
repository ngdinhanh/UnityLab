// Native Rust port of `watchValues`, `traceMethod` (tools/client/watch-trace.mjs) and `playcheck` (tools/playcheck.mjs).

use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicUsize, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::thread;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use crate::bridge::{data_dir, has_active_shared_coordination, mppm_clone, pid_alive, probe_status};
use crate::bridge_wait::{call_with_retry, has_cap, idle, wait_playing, wait_status_or_bridge};
use crate::compile_full::{clear_last_applied, compile_project, compile_summary, CompileOpts};
use crate::formatters::plural;
use crate::hotpatch;
use crate::json::{parse_json, JsonValue};
use crate::native_cmds::{
    norm_display, print_json_pretty, resolve_project_fast, utc_iso_now, NativeOutcome,
};
use crate::ParsedArgs;

// ---------- watch: per-frame PlayerLoop expression sampler ----------

fn build_watch_snippet(exprs: &[String], until: Option<&str>) -> String {
    let total = exprs.len() + if until.is_some() { 1 } else { 0 };
    let mut parts = vec![
        format!("var __r = new object[{total}];"),
        format!("var __err = new bool[{total}];"),
    ];
    for (i, ex) in exprs.iter().enumerate() {
        parts.push(format!(
            "try {{\n#line 1 \"expr[{i}]\"\n__r[{i}] = (object)({ex});\n#line default\n}} catch (global::System.Exception __e) {{ __r[{i}] = __e; __err[{i}] = true; }}"
        ));
    }
    if let Some(u) = until {
        let k = exprs.len();
        parts.push(format!(
            "try {{\n#line 1 \"until\"\n__r[{k}] = (bool)({u});\n#line default\n}} catch (global::System.Exception __e) {{ __r[{k}] = __e; __err[{k}] = true; }}"
        ));
    }
    parts.push("return new object[] { __r, __err };".to_string());
    parts.join("\n")
}

#[derive(Clone, Debug, Default)]
pub struct WatchOpts {
    pub exprs: Vec<String>,
    pub frames: Option<i64>,
    pub seconds: Option<f64>,
    pub every: i64,
    pub until: Option<String>,
    pub pause: bool,
    pub timeout_ms: Option<u64>,
}

pub fn watch_values(project: &Path, root: &Path, opts: &WatchOpts) -> Result<JsonValue, String> {
    let t0 = Instant::now();
    let list: Vec<String> = opts
        .exprs
        .iter()
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .collect();
    let until_code = opts
        .until
        .as_deref()
        .map(|s| s.trim())
        .filter(|s| !s.is_empty());
    if list.is_empty() && until_code.is_none() {
        return Ok(JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            (
                "error",
                JsonValue::Str("watch requires at least one expression in exprs (or an until condition)".into()),
            ),
            ("ms", JsonValue::Int(0)),
        ]));
    }

    let main_proj = mppm_clone(project)
        .map(|(m, _)| m)
        .unwrap_or_else(|| project.to_path_buf());
    let ep = hotpatch::hot_daemon(&main_proj, root, true)?
        .ok_or_else(|| "HotPatch daemon not available".to_string())?;
    let s0 = probe_status(project, 3000).ok_or_else(|| "Unity Editor not answering".to_string())?;
    let key = s0.get_i64("processId").unwrap_or(0) * 1_000_000 + s0.get_i64("domain").unwrap_or(0);
    let snippet = build_watch_snippet(&list, until_code);
    let mut payload = JsonValue::obj(vec![
        ("domain", JsonValue::Int(key)),
        ("code", JsonValue::Str(snippet)),
        ("clientProject", JsonValue::Str(norm_display(&main_proj))),
    ]);
    let mut comp = hotpatch::hot_post(&ep, "eval", &payload, 30_000)?;
    if comp.get_str("status") == Some("needctx") {
        let ctx = hotpatch::hot_ctx(&main_proj)?;
        payload.set("ctx", ctx);
        comp = hotpatch::hot_post(&ep, "eval", &payload, 30_000)?;
    }
    if comp.get_str("status") != Some("ok") || comp.get_str("dll").is_none() {
        let mut out = JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            (
                "error",
                JsonValue::Str(
                    comp.get_str("error")
                        .or_else(|| comp.get_str("reason"))
                        .unwrap_or("watch compile error")
                        .to_string(),
                ),
            ),
            ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
        ]);
        if let Some(errs) = comp.get("errors").cloned() {
            out.set("errors", errs);
        }
        return Ok(out);
    }

    let mut start_b = JsonValue::obj(vec![
        ("dll", comp.get("dll").cloned().unwrap_or(JsonValue::Null)),
        ("type", comp.get("type").cloned().unwrap_or(JsonValue::Null)),
        (
            "exprs",
            JsonValue::Array(list.iter().cloned().map(JsonValue::Str).collect()),
        ),
        ("every", JsonValue::Int(opts.every.max(1))),
        ("hasUntil", JsonValue::Bool(until_code.is_some())),
        ("until", JsonValue::Str(until_code.unwrap_or("").to_string())),
        ("pause", JsonValue::Bool(opts.pause)),
    ]);
    if let Some(pdb) = comp.get("pdb").cloned() {
        start_b.set("pdb", pdb);
    }
    if let Some(f) = opts.frames {
        start_b.set("frames", JsonValue::Int(f));
    }
    if let Some(sec) = opts.seconds {
        start_b.set("seconds", JsonValue::Float(sec));
    }
    let start = call_with_retry(project, "watch", "POST", Some(&start_b), 30_000, false)
        .map_err(|e| format!("bridge /watch start failed: {e:?}"))?;
    if start.get_bool("ok") == Some(false) {
        return Ok(start);
    }

    let max_wait = opts.timeout_ms.unwrap_or_else(|| {
        let est_sec = opts
            .seconds
            .unwrap_or_else(|| opts.frames.map(|f| (f as f64) / 10.0).unwrap_or(15.0));
        ((est_sec + 15.0) * 1000.0).max(30_000.0) as u64
    });
    let t_poll = Instant::now();
    let use_wait3 = has_cap(project, "wait3", None);
    let read_b = JsonValue::obj(vec![("read", JsonValue::Bool(true))]);
    let mut delay = 15u64;
    loop {
        if use_wait3 {
            let rem = max_wait.saturating_sub(t_poll.elapsed().as_millis() as u64).max(50);
            let wb = JsonValue::obj(vec![("wantWatchDone", JsonValue::Bool(true))]);
            let _ = wait_status_or_bridge(project, &wb, |_| true, rem.min(2000), 30);
        } else {
            thread::sleep(Duration::from_millis(delay));
            delay = (delay * 14 / 10).min(50);
        }
        let mut r = call_with_retry(project, "watch", "POST", Some(&read_b), 30_000, true)
            .map_err(|e| format!("bridge /watch read failed: {e:?}"))?;
        if r.get_bool("ok") == Some(false) || r.get_bool("done") == Some(true) {
            r.set("ms", JsonValue::Int(t0.elapsed().as_millis() as i64));
            return Ok(r);
        }
        if (t_poll.elapsed().as_millis() as u64) > max_wait {
            let cancel_b = JsonValue::obj(vec![("cancel", JsonValue::Bool(true))]);
            let _ = call_with_retry(project, "watch", "POST", Some(&cancel_b), 5000, false);
            return Ok(JsonValue::obj(vec![
                ("ok", JsonValue::Bool(false)),
                (
                    "error",
                    JsonValue::Str(format!("watch timed out after {} s", max_wait / 1000)),
                ),
                ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
            ]));
        }
    }
}

pub fn watch_summary(r: &JsonValue) -> Vec<String> {
    if r.get_bool("ok") == Some(false) {
        let mut out = vec![format!("✘ {}", r.get_str("error").unwrap_or("watch failed"))];
        for e in r.get("errors").and_then(|v| v.as_array()).unwrap_or(&[]) {
            if let Some(s) = e.as_str() {
                out.push(format!("  {s}"));
            }
        }
        return out;
    }
    let frames = r.get_i64("frames").unwrap_or(0);
    let samples = r.get_i64("samples").unwrap_or(0);
    let ms = r.get_i64("ms").unwrap_or(0);
    let hit = if r.get_bool("untilHit") == Some(true) {
        " · until HIT"
    } else {
        ""
    };
    let paused = if r.get_bool("paused") == Some(true) {
        " · PAUSED"
    } else {
        ""
    };
    let mut lines = vec![format!(
        "watch: {frames} frames, {samples} samples{hit}{paused} · {ms} ms"
    )];
    for ch in r.get("changes").and_then(|v| v.as_array()).unwrap_or(&[]).iter().take(40) {
        lines.push(format!("  {}", ch.to_compact_string()));
    }
    lines
}

// ---------- trace: ephemeral hot-patch method logpoint ----------

static TRACE_SEQ: AtomicU32 = AtomicU32::new(1);

#[derive(Clone, Debug)]
pub struct TraceOpts {
    pub method: String,
    pub frames: Option<i64>,
    pub seconds: Option<f64>,
    pub calls: Option<i64>,
    pub args: bool,
    pub expr: Option<String>,
    pub max: i64,
    pub timeout_ms: Option<u64>,
}

impl Default for TraceOpts {
    fn default() -> Self {
        Self {
            method: String::new(),
            frames: None,
            seconds: None,
            calls: None,
            args: true,
            expr: None,
            max: 50,
            timeout_ms: None,
        }
    }
}

pub fn trace_method(project: &Path, root: &Path, opts: &TraceOpts) -> Result<JsonValue, String> {
    let t0 = Instant::now();
    let method_spec = opts.method.trim();
    if method_spec.is_empty() {
        return Ok(JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            (
                "error",
                JsonValue::Str("trace requires a method name (e.g. \"Namespace.Type.Method\" or \"Type.Method\")".into()),
            ),
            ("ms", JsonValue::Int(0)),
        ]));
    }
    let s0 = probe_status(project, 3000).ok_or_else(|| "Unity Editor not answering".to_string())?;
    if s0.get_bool("hasCompileErrors") == Some(true) {
        return Ok(JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("error", JsonValue::Str("Unity has compile errors: fix them before tracing a method".into())),
            ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
        ]));
    }
    let playing = s0.get_bool("isPlaying") == Some(true);
    if (opts.frames.unwrap_or(0) > 0 || opts.seconds.unwrap_or(0.0) > 0.0) && !playing {
        return Ok(JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("error", JsonValue::Str("trace with frames or seconds requires Play mode (in EditMode, pass calls: N)".into())),
            ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
        ]));
    }

    let main_proj = mppm_clone(project)
        .map(|(m, _)| m)
        .unwrap_or_else(|| project.to_path_buf());
    let ep = hotpatch::hot_daemon(&main_proj, root, true)?
        .ok_or_else(|| "HotPatch daemon not available".to_string())?;
    let key = s0.get_i64("processId").unwrap_or(0) * 1_000_000 + s0.get_i64("domain").unwrap_or(0);
    let now_bits = (SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as u32)
        .unwrap_or(1)
        & 0x7ffff)
        .wrapping_mul(1000);
    let seq = TRACE_SEQ.fetch_add(1, Ordering::Relaxed) % 1000;
    let trace_id = ((now_bits.wrapping_add(seq)) | 1) & 0x7fff_ffff;
    let expr_code = opts.expr.as_deref().unwrap_or("").trim().to_string();

    let mut req = JsonValue::obj(vec![
        ("domain", JsonValue::Int(key)),
        ("clientProject", JsonValue::Str(norm_display(&main_proj))),
        ("method", JsonValue::Str(method_spec.to_string())),
        ("traceId", JsonValue::Int(trace_id as i64)),
        ("captureArgs", JsonValue::Bool(opts.args)),
        ("expr", JsonValue::Str(expr_code.clone())),
    ]);
    if let Some(f) = opts.frames {
        req.set("frames", JsonValue::Int(f));
    }
    if let Some(sec) = opts.seconds {
        req.set("seconds", JsonValue::Float(sec));
    }
    if let Some(c) = opts.calls {
        req.set("calls", JsonValue::Int(c));
    }
    let mut tr = hotpatch::hot_post(&ep, "trace", &req, 60_000)?;
    if tr.get_str("status") == Some("needctx") {
        let ctx = hotpatch::hot_ctx(&main_proj)?;
        req.set("ctx", ctx);
        tr = hotpatch::hot_post(&ep, "trace", &req, 60_000)?;
    }
    if tr.get_str("status") != Some("patch") {
        return Ok(JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            (
                "error",
                JsonValue::Str(
                    tr.get_str("reason")
                        .or_else(|| tr.get_str("status"))
                        .unwrap_or("trace failed")
                        .to_string(),
                ),
            ),
            ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
        ]));
    }

    // Apply ephemeral trace patch
    let mut pb = JsonValue::obj(vec![
        ("patches", tr.get("patches").cloned().unwrap_or(JsonValue::Array(Vec::new()))),
        ("ephemeral", JsonValue::Bool(true)),
    ]);
    for k in ["seq", "daemon", "newTypes"] {
        if let Some(v) = tr.get(k) {
            pb.set(k, v.clone());
        }
    }
    let apply_res = call_with_retry(project, "hotpatch", "POST", Some(&pb), 60_000, false)
        .map_err(|e| format!("bridge /hotpatch trace apply failed: {e:?}"))?;

    let untrace = || {
        let stop_b = JsonValue::obj(vec![
            ("action", JsonValue::Str("stop".into())),
            ("id", JsonValue::Int(trace_id as i64)),
        ]);
        let _ = call_with_retry(project, "trace", "POST", Some(&stop_b), 5000, false);
        let un_req = JsonValue::obj(vec![
            ("domain", JsonValue::Int(key)),
            ("clientProject", JsonValue::Str(norm_display(&main_proj))),
            ("traceId", JsonValue::Int(trace_id as i64)),
        ]);
        if let Ok(un) = hotpatch::hot_post(&ep, "untrace", &un_req, 15_000) {
            if un.get_str("status") == Some("patch") {
                let mut ub = JsonValue::obj(vec![
                    ("patches", un.get("patches").cloned().unwrap_or(JsonValue::Array(Vec::new()))),
                ]);
                for k in ["seq", "daemon", "newTypes"] {
                    if let Some(v) = un.get(k) {
                        ub.set(k, v.clone());
                    }
                }
                let _ = call_with_retry(project, "hotpatch", "POST", Some(&ub), 30_000, false);
            } else {
                clear_last_applied(project);
            }
        }
    };

    if apply_res.get_bool("ok") == Some(false) {
        untrace();
        return Ok(JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            (
                "error",
                JsonValue::Str(format!(
                    "applying trace patch failed: {}",
                    apply_res.get_str("error").unwrap_or("unknown")
                )),
            ),
            ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
        ]));
    }

    let resolved_method = tr.get_str("resolvedMethod").unwrap_or(method_spec).to_string();
    let mut start_b = JsonValue::obj(vec![
        ("action", JsonValue::Str("start".into())),
        ("id", JsonValue::Int(trace_id as i64)),
        ("method", JsonValue::Str(resolved_method)),
        ("max", JsonValue::Int(opts.max.max(1))),
        ("hasArgs", JsonValue::Bool(opts.args)),
        ("hasExpr", JsonValue::Bool(!expr_code.is_empty())),
        ("expr", JsonValue::Str(expr_code)),
    ]);
    if let Some(f) = opts.frames {
        start_b.set("frames", JsonValue::Int(f));
    }
    if let Some(sec) = opts.seconds {
        start_b.set("seconds", JsonValue::Float(sec));
    }
    if let Some(c) = opts.calls {
        start_b.set("calls", JsonValue::Int(c));
    }
    let start_res = call_with_retry(project, "trace", "POST", Some(&start_b), 30_000, false);
    if start_res.as_ref().ok().and_then(|r| r.get_bool("ok")) == Some(false) || start_res.is_err() {
        untrace();
        return Ok(start_res.unwrap_or_else(|e| {
            JsonValue::obj(vec![
                ("ok", JsonValue::Bool(false)),
                ("error", JsonValue::Str(format!("{e:?}"))),
            ])
        }));
    }

    let max_wait = opts.timeout_ms.unwrap_or(30_000);
    let t_poll = Instant::now();
    let read_b = JsonValue::obj(vec![("action", JsonValue::Str("read".into()))]);
    let read_res: Option<JsonValue>;
    loop {
        thread::sleep(Duration::from_millis(25));
        if let Ok(r) = call_with_retry(project, "trace", "POST", Some(&read_b), 30_000, true) {
            if r.get_bool("ok") == Some(false) || r.get_bool("done") == Some(true) {
                read_res = Some(r);
                break;
            }
        }
        if (t_poll.elapsed().as_millis() as u64) > max_wait {
            let forced_b = JsonValue::obj(vec![
                ("action", JsonValue::Str("read".into())),
                ("forceDone", JsonValue::Bool(true)),
            ]);
            read_res = call_with_retry(project, "trace", "POST", Some(&forced_b), 10_000, false).ok();
            break;
        }
    }

    untrace();
    let mut out = read_res.unwrap_or_else(|| {
        JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("error", JsonValue::Str("trace timed out".into())),
        ])
    });
    out.set("restored", JsonValue::Bool(true));
    out.set("ms", JsonValue::Int(t0.elapsed().as_millis() as i64));
    Ok(out)
}

pub fn trace_summary(r: &JsonValue) -> Vec<String> {
    if r.get_bool("ok") == Some(false) {
        return vec![format!("✘ {}", r.get_str("error").unwrap_or("trace failed"))];
    }
    let method = r.get_str("method").unwrap_or("?");
    let calls = r.get_i64("totalCalls").or_else(|| r.get_i64("calls")).unwrap_or(0);
    let ms = r.get_i64("ms").unwrap_or(0);
    let timing = match (
        r.get("timing").and_then(|t| t.get("p50Ms")),
        r.get("timing").and_then(|t| t.get("p95Ms")),
    ) {
        (Some(p50), Some(p95)) => format!(
            " · p50 {} ms, p95 {} ms",
            p50.to_compact_string(),
            p95.to_compact_string()
        ),
        _ => String::new(),
    };
    let mut lines = vec![format!(
        "trace {method}: {}{timing} · {ms} ms",
        plural(calls, "call")
    )];
    for ev in r.get("events").and_then(|v| v.as_array()).unwrap_or(&[]).iter().take(40) {
        lines.push(format!("  {}", ev.to_compact_string()));
    }
    lines
}

// ---------- playcheck (port of tools/playcheck.mjs) ----------

const OBJECTS_CODE: &str = r#"string.Join("\n", Resources.FindObjectsOfTypeAll<GameObject>().Where(g => g.scene.IsValid() && g.hideFlags == HideFlags.None).Select(g => g.scene.name + "/" + (g.transform.parent == null ? "" : g.transform.parent.name + "/") + g.name))"#;

const STATICS_CODE: &str = r#"
var asmNames = new HashSet<string>(UnityEditor.Compilation.CompilationPipeline.GetAssemblies(UnityEditor.Compilation.AssembliesType.PlayerWithoutTestAssemblies)
  .Where(a => !a.name.StartsWith("UnityLab") && !(a.sourceFiles.Length > 0 && a.sourceFiles.All(f => f.StartsWith("Packages/")))).Select(a => a.name));
var types = new HashSet<Type>();
foreach (var asm in AppDomain.CurrentDomain.GetAssemblies().Where(x => asmNames.Contains(x.GetName().Name)))
{
  Type[] ts; try { ts = asm.GetTypes(); } catch (System.Reflection.ReflectionTypeLoadException e) { ts = e.Types.Where(t => t != null).ToArray(); }
  foreach (var t in ts) { if (!t.ContainsGenericParameters) types.Add(t); }
}
var sb = new System.Text.StringBuilder();
foreach (var t in types)
  foreach (var f in t.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
  {
    if (f.IsLiteral) continue;
    string v;
    try
    {
      var o = f.GetValue(null);
      if (o == null) v = "null";
      else if (o is UnityEngine.Object uo) v = uo == null ? "destroyed" : "object";
      else if (o is string || o.GetType().IsPrimitive || o.GetType().IsEnum) v = o.ToString().Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n");
      else if (o is System.Collections.ICollection c) v = "count " + c.Count;
      else if (o is Delegate d) v = "delegate x" + d.GetInvocationList().Length;
      else v = "set";
    }
    catch (Exception e) { v = "error " + e.GetType().Name; }
    sb.Append(t.FullName).Append('.').Append(f.Name).Append('=').Append(v).Append('\n');
  }
return sb.ToString();"#;

struct PlaySample {
    play_ms: i64,
    objects: BTreeMap<String, usize>,
    statics: BTreeMap<String, String>,
    errors: BTreeMap<String, usize>,
}

fn sample_play(project: &Path, root: &Path, fresh: bool, scene: Option<&str>, seconds: f64) -> Result<PlaySample, String> {
    let log_mark = call_with_retry(
        project,
        "logs",
        "POST",
        Some(&JsonValue::obj(vec![("limit", JsonValue::Int(1))])),
        10_000,
        true,
    )
    .ok()
    .and_then(|r| r.get_i64("next"))
    .unwrap_or(0);
    let t0 = Instant::now();
    let mut pb = JsonValue::obj(vec![
        ("cmd", JsonValue::Str("play".into())),
        ("fresh", JsonValue::Bool(fresh)),
    ]);
    if let Some(sc) = scene {
        pb.set("scene", JsonValue::Str(sc.to_string()));
    }
    let pr = call_with_retry(project, "cmd", "POST", Some(&pb), 120_000, false)
        .map_err(|e| format!("play failed: {e:?}"))?;
    if pr.get_bool("ok") == Some(false) {
        return Err(pr.get_str("error").unwrap_or("play failed").to_string());
    }
    let w = wait_playing(project, 2, pr.get_bool("holdArmed") == Some(true), 120_000);
    if !w.ok {
        return Err(w.error.unwrap_or_else(|| "could not enter Play".into()));
    }
    let play_ms = t0.elapsed().as_millis() as i64;
    for _ in 0..2400 {
        let Some(s) = probe_status(project, 5000) else { break };
        if s.get_bool("isPlaying") != Some(true) {
            break;
        }
        if let Some(gt) = s.get_f64("gameTime") {
            if gt >= seconds {
                break;
            }
        } else if let Ok(ev) = hotpatch::eval_csharp(project, root, "Time.time") {
            let gt = ev.get_str("result").and_then(|x| x.parse::<f64>().ok()).unwrap_or(seconds);
            if gt >= seconds {
                break;
            }
        }
        thread::sleep(Duration::from_millis(200));
    }
    let objs_r = hotpatch::eval_csharp(project, root, OBJECTS_CODE)?;
    let stat_r = hotpatch::eval_csharp(project, root, STATICS_CODE)?;
    let logs_r = call_with_retry(
        project,
        "logs",
        "POST",
        Some(&JsonValue::obj(vec![
            ("since", JsonValue::Int(log_mark)),
            ("types", JsonValue::Str("error".into())),
            ("limit", JsonValue::Int(200)),
        ])),
        30_000,
        true,
    )
    .ok();
    let _ = call_with_retry(
        project,
        "cmd",
        "POST",
        Some(&JsonValue::obj(vec![("cmd", JsonValue::Str("stop".into()))])),
        30_000,
        false,
    );
    let wb = JsonValue::obj(vec![("wantNotPlaying", JsonValue::Bool(true))]);
    let _ = wait_status_or_bridge(
        project,
        &wb,
        |s| s.get_bool("isPlaying") != Some(true) && idle(s),
        30_000,
        50,
    );

    let mut objects = BTreeMap::new();
    for line in objs_r.get_str("result").unwrap_or("").lines().filter(|l| !l.is_empty()) {
        *objects.entry(line.to_string()).or_insert(0) += 1;
    }
    let mut statics = BTreeMap::new();
    for line in stat_r.get_str("result").unwrap_or("").lines().filter(|l| !l.is_empty()) {
        if let Some((k, v)) = line.split_once('=') {
            statics.insert(k.to_string(), v.to_string());
        }
    }
    let mut errors = BTreeMap::new();
    if let Some(entries) = logs_r.as_ref().and_then(|r| r.get("entries")).and_then(|v| v.as_array()) {
        for e in entries {
            let msg = e.get_str("message").unwrap_or("").lines().next().unwrap_or("");
            *errors.entry(msg.to_string()).or_insert(0) += 1;
        }
    }
    Ok(PlaySample {
        play_ms,
        objects,
        statics,
        errors,
    })
}

pub fn playcheck(project: &Path, root: &Path, scene: Option<&str>, seconds: f64) -> Result<(JsonValue, Vec<String>), String> {
    if probe_status(project, 3000).and_then(|s| s.get_bool("isPlaying")) == Some(true) {
        let _ = call_with_retry(
            project,
            "cmd",
            "POST",
            Some(&JsonValue::obj(vec![("cmd", JsonValue::Str("stop".into()))])),
            30_000,
            false,
        );
    }
    let a = sample_play(project, root, true, scene, seconds)?;
    let a2 = sample_play(project, root, true, scene, seconds)?;
    let b = sample_play(project, root, false, scene, seconds)?;

    let noisy_statics: BTreeSet<&String> = a
        .statics
        .iter()
        .filter(|(k, v)| a2.statics.get(*k) != Some(*v))
        .map(|(k, _)| k)
        .collect();
    let mut statics_diff = Vec::new();
    for (k, v) in &a.statics {
        if !noisy_statics.contains(k) && b.statics.get(k) != Some(v) {
            statics_diff.push(format!(
                "{k}: reload {v}, fast {}",
                b.statics.get(k).map(|s| s.as_str()).unwrap_or("undefined")
            ));
        }
    }
    let mut objs_diff = Vec::new();
    let all_obj_keys: BTreeSet<&String> = a.objects.keys().chain(b.objects.keys()).collect();
    for k in all_obj_keys {
        let x = *a.objects.get(k).unwrap_or(&0);
        let x2 = *a2.objects.get(k).unwrap_or(&0);
        if x != x2 {
            continue;
        }
        let y = *b.objects.get(k).unwrap_or(&0);
        if x != y {
            objs_diff.push(format!("object {k}: reload {x}, fast {y}"));
        }
    }
    let mut errs_diff = Vec::new();
    let all_err_keys: BTreeSet<&String> = a.errors.keys().chain(b.errors.keys()).collect();
    for k in all_err_keys {
        let x = *a.errors.get(k).unwrap_or(&0);
        let y = *b.errors.get(k).unwrap_or(&0);
        if x != y {
            errs_diff.push(format!("error {k}: reload {x}, fast {y}"));
        }
    }
    let ok = objs_diff.is_empty() && errs_diff.is_empty() && statics_diff.is_empty();
    let obj_count: usize = b.objects.values().sum();
    let mut lines = vec![format!(
        "{} at {seconds} s of game time · enter Play {} ms fast vs {} ms with reload · {obj_count} objects · {} static fields compared ({} change between runs anyway)",
        if ok { "fast Play matches Play with domain reload" } else { "fast Play DIFFERS from Play with domain reload" },
        b.play_ms,
        a.play_ms,
        a.statics.len(),
        noisy_statics.len()
    )];
    for d in objs_diff.iter().chain(&errs_diff).chain(&statics_diff).take(40) {
        lines.push(format!("  {d}"));
    }
    let j = JsonValue::obj(vec![
        ("ok", JsonValue::Bool(ok)),
        ("seconds", JsonValue::Float(seconds)),
        ("freshMs", JsonValue::Int(a.play_ms)),
        ("fastMs", JsonValue::Int(b.play_ms)),
        ("objectCount", JsonValue::Int(obj_count as i64)),
        ("staticCount", JsonValue::Int(a.statics.len() as i64)),
        ("ignoredStatics", JsonValue::Int(noisy_statics.len() as i64)),
        ("objects", JsonValue::Array(objs_diff.into_iter().map(JsonValue::Str).collect())),
        ("errors", JsonValue::Array(errs_diff.into_iter().map(JsonValue::Str).collect())),
        ("statics", JsonValue::Array(statics_diff.into_iter().map(JsonValue::Str).collect())),
    ]);
    Ok((j, lines))
}

// ---------- Native File-Watcher Daemon (`unitylab watch --game <proj> [--pid <unity>] [--debounce <ms>]`) ----------

use crate::Overlapped;

#[repr(C)]
struct ProcessBasicInfo {
    reserved1: usize,
    peb_base_address: usize,
    reserved2_0: usize,
    reserved2_1: usize,
    unique_process_id: usize,
    reserved3: usize,
}

#[link(name = "kernel32")]
extern "system" {
    fn CreateFileW(
        file_name: *const u16,
        desired_access: u32,
        share_mode: u32,
        security_attrs: *const u8,
        creation_disposition: u32,
        flags_and_attrs: u32,
        template_file: isize,
    ) -> isize;
    fn ReadDirectoryChangesW(
        h_directory: isize,
        lp_buffer: *mut core::ffi::c_void,
        n_buffer_length: u32,
        b_watch_subtree: i32,
        dw_notify_filter: u32,
        lp_bytes_returned: *mut u32,
        lp_overlapped: *mut Overlapped,
        lp_completion_routine: *const core::ffi::c_void,
    ) -> i32;
    fn CreateEventW(
        lp_event_attributes: *const u8,
        b_manual_reset: i32,
        b_initial_state: i32,
        lp_name: *const u16,
    ) -> isize;
    fn ResetEvent(h_event: isize) -> i32;
    fn WaitForSingleObject(h_handle: isize, dw_milliseconds: u32) -> u32;
    fn GetOverlappedResult(
        h_file: isize,
        lp_overlapped: *mut Overlapped,
        lp_number_of_bytes_transferred: *mut u32,
        b_wait: i32,
    ) -> i32;
    fn CancelIoEx(h_file: isize, lp_overlapped: *mut Overlapped) -> i32;
    fn CloseHandle(h_object: isize) -> i32;
    fn GetLastError() -> u32;
    fn OpenProcess(desired_access: u32, inherit_handle: i32, pid: u32) -> isize;
    fn ReadProcessMemory(
        h_process: isize,
        base_address: usize,
        buffer: *mut u8,
        size: usize,
        number_of_bytes_read: *mut usize,
    ) -> i32;
    fn GetCurrentProcessId() -> u32;
}

#[link(name = "ntdll")]
extern "system" {
    fn NtQueryInformationProcess(
        process_handle: isize,
        process_information_class: u32,
        process_information: *mut ProcessBasicInfo,
        process_information_length: u32,
        return_length: *mut u32,
    ) -> i32;
}

fn read_process_cmdline_native(pid: u32) -> Option<String> {
    if core::mem::size_of::<usize>() != 8 || pid == 0 {
        return None;
    }
    const PROCESS_QUERY_LIMITED_AND_VM_READ: u32 = 0x1010;
    let h = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_AND_VM_READ, 0, pid) };
    if h == 0 {
        return None;
    }
    let res = (|| -> Option<String> {
        let mut pbi = ProcessBasicInfo {
            reserved1: 0,
            peb_base_address: 0,
            reserved2_0: 0,
            reserved2_1: 0,
            unique_process_id: 0,
            reserved3: 0,
        };
        let mut ret_len = 0u32;
        let status = unsafe {
            NtQueryInformationProcess(
                h,
                0,
                &mut pbi,
                core::mem::size_of::<ProcessBasicInfo>() as u32,
                &mut ret_len,
            )
        };
        if status != 0 || pbi.peb_base_address == 0 {
            return None;
        }
        let mut ptr_buf = [0u8; 8];
        let mut read = 0usize;
        if unsafe {
            ReadProcessMemory(h, pbi.peb_base_address + 0x20, ptr_buf.as_mut_ptr(), 8, &mut read)
        } == 0
        {
            return None;
        }
        let proc_params = usize::from_le_bytes(ptr_buf);
        if proc_params == 0 {
            return None;
        }
        let mut us_buf = [0u8; 16];
        if unsafe {
            ReadProcessMemory(h, proc_params + 0x70, us_buf.as_mut_ptr(), 16, &mut read)
        } == 0
        {
            return None;
        }
        let byte_len = u16::from_le_bytes([us_buf[0], us_buf[1]]) as usize;
        let str_ptr = usize::from_le_bytes([
            us_buf[8], us_buf[9], us_buf[10], us_buf[11], us_buf[12], us_buf[13], us_buf[14],
            us_buf[15],
        ]);
        if byte_len == 0 || str_ptr == 0 {
            return Some(String::new());
        }
        if byte_len > 65_534 {
            return None;
        }
        let mut str_bytes = vec![0u8; byte_len];
        if unsafe {
            ReadProcessMemory(h, str_ptr, str_bytes.as_mut_ptr(), byte_len, &mut read)
        } == 0
        {
            return None;
        }
        let u16s: Vec<u16> = str_bytes
            .chunks_exact(2)
            .map(|c| u16::from_le_bytes([c[0], c[1]]))
            .collect();
        Some(String::from_utf16_lossy(&u16s).trim().to_string())
    })();
    unsafe {
        CloseHandle(h);
    }
    res
}

pub(crate) fn is_verified_project_watch_cmdline(cmd_line: &str, project_path: &Path) -> bool {
    if cmd_line.trim().is_empty() {
        return false;
    }
    let norm_cmd = cmd_line.replace('\\', "/").to_ascii_lowercase();
    if !norm_cmd.contains("unitylab.mjs") && !norm_cmd.contains("unitylab.exe") {
        return false;
    }
    let bytes = norm_cmd.as_bytes();
    let mut has_watch = false;
    let mut from = 0usize;
    while let Some(rel) = norm_cmd[from..].find("watch") {
        let w = from + rel;
        let left_ok = w == 0
            || matches!(bytes[w - 1], b' ' | b'\t' | b'"' | b'\'');
        let wr = w + 5;
        let right_ok = wr == bytes.len()
            || matches!(bytes[wr], b' ' | b'\t' | b'"' | b'\'');
        if left_ok && right_ok {
            has_watch = true;
            break;
        }
        from = w + 1;
    }
    if !has_watch {
        return false;
    }
    let norm_proj = norm_display(project_path)
        .replace('\\', "/")
        .trim_end_matches('/')
        .to_ascii_lowercase();
    if norm_proj.is_empty() {
        return false;
    }
    let mut idx = 0usize;
    while let Some(rel) = norm_cmd[idx..].find(&norm_proj) {
        let hit = idx + rel;
        let after = hit + norm_proj.len();
        let boundary_ok = after == bytes.len()
            || matches!(bytes[after], b'"' | b'\'' | b' ' | b'\t')
            || (bytes[after] == b'/'
                && (after + 1 == bytes.len()
                    || matches!(bytes[after + 1], b'"' | b'\'' | b' ' | b'\t')));
        if boundary_ok {
            return true;
        }
        idx = hit + 1;
    }
    false
}

fn is_live_project_watch_process(pid: u32, project: &Path) -> bool {
    if pid == 0 || !pid_alive(pid) {
        return false;
    }
    match read_process_cmdline_native(pid) {
        Some(cmd) => is_verified_project_watch_cmdline(&cmd, project),
        None => false,
    }
}

fn is_watched_script_ext(name: &str) -> bool {
    let low = name.to_ascii_lowercase();
    low.ends_with(".cs")
        || low.ends_with(".asmdef")
        || low.ends_with(".asmref")
        || low.ends_with(".rsp")
}

fn now_epoch_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0)
}

fn read_lock_pid(lock_path: &Path) -> Option<u32> {
    let raw = fs::read_to_string(lock_path).ok()?;
    let j = parse_json(&raw).ok()?;
    j.get_i64("pid").and_then(|p| u32::try_from(p).ok())
}

fn signal_watch_dirty(notify: &Arc<(Mutex<(bool, u64)>, Condvar)>) {
    if let Ok(mut g) = notify.0.lock() {
        g.0 = true;
        g.1 = now_epoch_ms();
        notify.1.notify_one();
    }
}

fn spawn_dir_watcher(
    dir: PathBuf,
    stop: Arc<AtomicBool>,
    notify: Arc<(Mutex<(bool, u64)>, Condvar)>,
    active_watchers: Arc<AtomicUsize>,
) -> Option<thread::JoinHandle<()>> {
    const FILE_LIST_DIRECTORY: u32 = 0x0001;
    const FILE_SHARE_ALL: u32 = 0x0000_0007;
    const OPEN_EXISTING: u32 = 3;
    const FILE_FLAG_BACKUP_AND_OVERLAPPED: u32 = 0x4200_0000;
    const INVALID_HANDLE_VALUE: isize = -1;
    const NOTIFY_FILTER: u32 = 0x0000_001B; // FILE_NAME | DIR_NAME | SIZE | LAST_WRITE
    const WAIT_OBJECT_0: u32 = 0;
    const WAIT_TIMEOUT: u32 = 258;
    const ERROR_IO_PENDING: u32 = 997;

    let wide: Vec<u16> = dir
        .to_string_lossy()
        .encode_utf16()
        .chain(core::iter::once(0))
        .collect();
    let h_dir = unsafe {
        CreateFileW(
            wide.as_ptr(),
            FILE_LIST_DIRECTORY,
            FILE_SHARE_ALL,
            core::ptr::null(),
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_AND_OVERLAPPED,
            0,
        )
    };
    if h_dir == INVALID_HANDLE_VALUE || h_dir == 0 {
        return None;
    }
    let h_event = unsafe { CreateEventW(core::ptr::null(), 1, 0, core::ptr::null()) };
    if h_event == 0 {
        unsafe {
            CloseHandle(h_dir);
        }
        return None;
    }

    active_watchers.fetch_add(1, Ordering::SeqCst);
    Some(thread::spawn(move || {
        let mut buf = vec![0u32; 16_384]; // 64 KiB, 4-byte aligned
        let mut ov = Overlapped {
            internal: 0,
            internal_high: 0,
            offset: 0,
            offset_high: 0,
            h_event,
        };
        while !stop.load(Ordering::Relaxed) {
            if !dir.exists() {
                break;
            }
            ov.internal = 0;
            ov.internal_high = 0;
            ov.offset = 0;
            ov.offset_high = 0;
            unsafe {
                ResetEvent(h_event);
            }
            let ok = unsafe {
                ReadDirectoryChangesW(
                    h_dir,
                    buf.as_mut_ptr() as *mut core::ffi::c_void,
                    (buf.len() * 4) as u32,
                    1,
                    NOTIFY_FILTER,
                    core::ptr::null_mut(),
                    &mut ov,
                    core::ptr::null(),
                )
            };
            if ok == 0 {
                let err = unsafe { GetLastError() };
                if err != ERROR_IO_PENDING {
                    break;
                }
            }
            let mut got_event = false;
            loop {
                if stop.load(Ordering::Relaxed) {
                    unsafe {
                        CancelIoEx(h_dir, &mut ov);
                        let mut dummy = 0u32;
                        GetOverlappedResult(h_dir, &mut ov, &mut dummy, 1);
                    }
                    break;
                }
                let w = unsafe { WaitForSingleObject(h_event, 250) };
                if w == WAIT_OBJECT_0 {
                    got_event = true;
                    break;
                }
                if w != WAIT_TIMEOUT {
                    unsafe {
                        CancelIoEx(h_dir, &mut ov);
                        let mut dummy = 0u32;
                        GetOverlappedResult(h_dir, &mut ov, &mut dummy, 1);
                    }
                    break;
                }
                if !dir.exists() {
                    unsafe {
                        CancelIoEx(h_dir, &mut ov);
                        let mut dummy = 0u32;
                        GetOverlappedResult(h_dir, &mut ov, &mut dummy, 1);
                    }
                    break;
                }
            }
            if !got_event || stop.load(Ordering::Relaxed) {
                if !dir.exists() || stop.load(Ordering::Relaxed) {
                    break;
                }
                continue;
            }
            let mut bytes = 0u32;
            if unsafe { GetOverlappedResult(h_dir, &mut ov, &mut bytes, 0) } == 0 {
                break;
            }
            if bytes == 0 {
                // Buffer overflow -> conservatively trigger recompile check
                signal_watch_dirty(&notify);
                continue;
            }
            let raw_bytes = unsafe {
                core::slice::from_raw_parts(buf.as_ptr() as *const u8, bytes as usize)
            };
            let mut off = 0usize;
            while off + 12 <= raw_bytes.len() {
                let next_off = u32::from_le_bytes([
                    raw_bytes[off],
                    raw_bytes[off + 1],
                    raw_bytes[off + 2],
                    raw_bytes[off + 3],
                ]) as usize;
                let name_len = u32::from_le_bytes([
                    raw_bytes[off + 8],
                    raw_bytes[off + 9],
                    raw_bytes[off + 10],
                    raw_bytes[off + 11],
                ]) as usize;
                if off + 12 + name_len <= raw_bytes.len() {
                    let name_u16: Vec<u16> = raw_bytes[off + 12..off + 12 + name_len]
                        .chunks_exact(2)
                        .map(|c| u16::from_le_bytes([c[0], c[1]]))
                        .collect();
                    let name = String::from_utf16_lossy(&name_u16);
                    if is_watched_script_ext(&name) {
                        signal_watch_dirty(&notify);
                    }
                }
                if next_off == 0 || off + next_off > raw_bytes.len() {
                    break;
                }
                off += next_off;
            }
        }
        unsafe {
            CloseHandle(h_event);
            CloseHandle(h_dir);
        }
        active_watchers.fetch_sub(1, Ordering::SeqCst);
        notify.1.notify_one();
    }))
}

fn run_file_watcher(parsed: &ParsedArgs, project: &Path, root: &Path) -> NativeOutcome {
    let my_pid = unsafe { GetCurrentProcessId() };
    let lock_path = data_dir(project).join("watch.json");
    if let Some(other_pid) = read_lock_pid(&lock_path) {
        if other_pid != my_pid && is_live_project_watch_process(other_pid, project) {
            println!("✔ already watching {} (PID {other_pid})", norm_display(project));
            return NativeOutcome::Handled(0);
        }
    }
    if let Some(parent) = lock_path.parent() {
        let _ = fs::create_dir_all(parent);
    }
    let unity_pid = parsed
        .get_str("pid")
        .and_then(|s| s.trim().parse::<u32>().ok())
        .unwrap_or(0);
    let debounce_ms: u64 = parsed
        .get_str("debounce")
        .and_then(|s| s.trim().parse::<f64>().ok())
        .filter(|v| v.is_finite() && *v >= 0.0)
        .map(|v| v as u64)
        .unwrap_or(30);

    let lock_json = JsonValue::obj(vec![
        ("pid", JsonValue::Int(my_pid as i64)),
        ("unity", JsonValue::Int(unity_pid as i64)),
        ("since", JsonValue::Str(utc_iso_now())),
    ]);
    if fs::write(&lock_path, lock_json.to_compact_string()).is_err() {
        return NativeOutcome::Fallback;
    }

    let stop = Arc::new(AtomicBool::new(false));
    let notify = Arc::new((Mutex::new((false, 0u64)), Condvar::new()));
    let active_watchers = Arc::new(AtomicUsize::new(0));
    let mut handles = Vec::new();
    for sub in ["Assets", "Packages"] {
        let d = project.join(sub);
        if d.is_dir() {
            if let Some(h) = spawn_dir_watcher(
                d,
                Arc::clone(&stop),
                Arc::clone(&notify),
                Arc::clone(&active_watchers),
            ) {
                handles.push(h);
            }
        }
    }
    if handles.is_empty() {
        if read_lock_pid(&lock_path) == Some(my_pid) {
            let _ = fs::remove_file(&lock_path);
        }
        return NativeOutcome::Handled(0);
    }

    println!("✔ watching {} (PID {my_pid})", norm_display(project));
    let _ = io::stdout().flush();

    // Pre-warm HotPatch daemon in background so the initial clean snapshot is captured
    // BEFORE the first .cs save (otherwise the very first edit while Playing gets swallowed into the baseline).
    {
        let proj_bg = project.to_path_buf();
        let root_bg = root.to_path_buf();
        let _ = thread::Builder::new()
            .name("unitylab-watch-prewarm".into())
            .spawn(move || {
                let _ = crate::hotpatch::hot_warm(&proj_bg, &root_bg);
            });
    }

    let mut last_health = Instant::now();
    let health_interval = Duration::from_millis(500);
    loop {
        if last_health.elapsed() >= health_interval {
            last_health = Instant::now();
            if unity_pid > 0 && !pid_alive(unity_pid) {
                break;
            }
            if read_lock_pid(&lock_path) != Some(my_pid) {
                break;
            }
            if active_watchers.load(Ordering::SeqCst) == 0 {
                break;
            }
        }
        // Event-driven Condvar wait: zero 25 ms polling overhead, wakes immediately when ReadDirectoryChangesW fires.
        let should_compile = {
            let mut guard = match notify.0.lock() {
                Ok(g) => g,
                Err(e) => e.into_inner(),
            };
            if guard.0 {
                let elapsed = now_epoch_ms().saturating_sub(guard.1);
                if elapsed >= debounce_ms {
                    guard.0 = false;
                    true
                } else {
                    let wait_for = Duration::from_millis(debounce_ms - elapsed)
                        .min(health_interval.saturating_sub(last_health.elapsed()).max(Duration::from_millis(1)));
                    let _ = notify.1.wait_timeout(guard, wait_for);
                    false
                }
            } else {
                let wait_for = health_interval
                    .saturating_sub(last_health.elapsed())
                    .max(Duration::from_millis(10));
                let _ = notify.1.wait_timeout(guard, wait_for);
                false
            }
        };
        if should_compile {
            let mut opts = CompileOpts::default();
            opts.note_source = Some("Unity".to_string());
            // Enable HotPatch daemon direct ULB1 auto-apply for instant Ctrl+S hot-patching;
            // compile_project receives `applied` with zero duplicate work and still handles errors/fallbacks.
            opts.auto_apply = true;
            let ts = utc_iso_now();
            match compile_project(project, root, &opts) {
                Ok(r) => {
                    let ok = r.get_bool("ok") != Some(false);
                    let head = compile_summary(project, &r).into_iter().next().unwrap_or_default();
                    println!("{ts} {} {head}", if ok { "✔" } else { "✘" });
                }
                Err(e) => {
                    println!("{ts} ✘ {e}");
                }
            }
            let _ = io::stdout().flush();
        }
    }

    hotpatch::hot_stop_auto_apply(project, root);
    stop.store(true, Ordering::SeqCst);
    for h in handles {
        let _ = h.join();
    }
    if read_lock_pid(&lock_path) == Some(my_pid) {
        let _ = fs::remove_file(&lock_path);
    }
    NativeOutcome::Handled(0)
}

// ---------- CLI Handlers ----------

pub fn cmd_watch(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let mut exprs: Vec<String> = parsed.pos.iter().skip(1).cloned().collect();
    if let Some(ex) = parsed.get_str("expr") {
        exprs.push(ex.to_string());
    }
    if let Some(exs) = parsed.get_str("exprs") {
        let t = exs.trim();
        if t.starts_with('[') {
            if let Ok(JsonValue::Array(arr)) = parse_json(t) {
                for item in arr {
                    if let Some(s) = item.as_str() {
                        exprs.push(s.to_string());
                    }
                }
            }
        } else {
            exprs.push(t.to_string());
        }
    }
    let until = parsed.get_str("until").map(|s| s.to_string());
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if exprs.is_empty() && until.is_none() {
        return run_file_watcher(parsed, &project, root);
    }
    if has_active_shared_coordination(&project, home) {
        return NativeOutcome::Fallback;
    }
    let opts = WatchOpts {
        exprs,
        frames: parsed.get_str("frames").and_then(|s| s.parse::<i64>().ok()),
        seconds: parsed.get_str("seconds").and_then(|s| s.parse::<f64>().ok()),
        every: parsed.get_str("every").and_then(|s| s.parse::<i64>().ok()).unwrap_or(1),
        until,
        pause: parsed.has_bool("pause"),
        timeout_ms: parsed.get_str("timeout").and_then(|s| s.parse::<u64>().ok()).map(|s| s * 1000),
    };
    match watch_values(&project, root, &opts) {
        Ok(r) => {
            let ok = r.get_bool("ok") != Some(false);
            if parsed.has_bool("raw") {
                print_json_pretty(&r);
            } else {
                for l in watch_summary(&r) {
                    println!("{l}");
                }
            }
            NativeOutcome::Handled(if ok { 0 } else { 1 })
        }
        Err(e) => crate::native_cmds::cli_standalone_err(root, e),
    }
}

pub fn cmd_trace(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if has_active_shared_coordination(&project, home) {
        return NativeOutcome::Fallback;
    }
    let method = parsed
        .get_str("method")
        .or_else(|| parsed.pos.get(1).map(|s| s.as_str()))
        .unwrap_or("")
        .to_string();
    let opts = TraceOpts {
        method,
        frames: parsed.get_str("frames").and_then(|s| s.parse::<i64>().ok()),
        seconds: parsed.get_str("seconds").and_then(|s| s.parse::<f64>().ok()),
        calls: parsed.get_str("calls").and_then(|s| s.parse::<i64>().ok()),
        args: !parsed.has_bool("no-args"),
        expr: parsed.get_str("expr").map(|s| s.to_string()),
        max: parsed.get_str("max").and_then(|s| s.parse::<i64>().ok()).unwrap_or(50),
        timeout_ms: parsed.get_str("timeout").and_then(|s| s.parse::<u64>().ok()).map(|s| s * 1000),
    };
    match trace_method(&project, root, &opts) {
        Ok(r) => {
            let ok = r.get_bool("ok") != Some(false);
            if parsed.has_bool("raw") {
                print_json_pretty(&r);
            } else {
                for l in trace_summary(&r) {
                    println!("{l}");
                }
            }
            NativeOutcome::Handled(if ok { 0 } else { 1 })
        }
        Err(e) => crate::native_cmds::cli_standalone_err(root, e),
    }
}

pub fn cmd_playcheck(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if has_active_shared_coordination(&project, home) {
        return NativeOutcome::Fallback;
    }
    let scene = parsed.get_str("scene").or_else(|| parsed.pos.get(1).map(|s| s.as_str()));
    let seconds = parsed.get_str("seconds").and_then(|s| s.parse::<f64>().ok()).unwrap_or(15.0);
    match playcheck(&project, root, scene, seconds) {
        Ok((j, lines)) => {
            let ok = j.get_bool("ok") == Some(true);
            if parsed.has_bool("raw") {
                print_json_pretty(&j);
            } else {
                for l in lines {
                    println!("{l}");
                }
            }
            NativeOutcome::Handled(if ok { 0 } else { 1 })
        }
        Err(e) => crate::native_cmds::cli_standalone_err(root, e),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn watch_cmdline_matcher_accepts_exe_and_mjs_and_rejects_prefix_collision() {
        let proj = Path::new(r"C:\Projects\MyGame");
        assert!(is_verified_project_watch_cmdline(
            r#""C:\Users\User\AppData\Local\UnityLab\tools\unitylab.exe" watch --game "C:\Projects\MyGame" --pid 1234"#,
            proj
        ));
        assert!(is_verified_project_watch_cmdline(
            r#""node.exe" "<UnityLab>\tools\unitylab.mjs" watch --game "C:\Projects\MyGame" --pid 1234"#,
            proj
        ));
        assert!(!is_verified_project_watch_cmdline(
            r#""C:\Users\User\AppData\Local\UnityLab\tools\unitylab.exe" watch --game "C:\Projects\MyGame-other" --pid 1234"#,
            proj
        ));
        assert!(!is_verified_project_watch_cmdline(
            r#""node.exe" "<UnityLab>\tools\mcp.mjs""#,
            proj
        ));
    }
}
