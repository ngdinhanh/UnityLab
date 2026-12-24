// Wave 3A & 3B native Rust commands:
//   ui, input, probe, profile, reload, dialog, code, warm, wait, eval (fast-path), edit (fast-path), shot (basic).

use std::fs;
use std::io::{self, Read};
use std::path::Path;
use std::thread;
use std::time::{Duration, Instant};

use crate::bridge::{
    data_dir, has_active_shared_coordination, pid_alive, probe_status, read_bridge_connection,
};
use crate::bridge_wait::{
    call_with_retry, clear_kept_play, clear_play_owner, has_cap, idle, probe_project, ui_snapshot,
    wait_playing, wait_status_or_bridge, with_ui_ids,
};
use crate::dialogs;
use crate::formatters::{
    code_intel_summary, demangle, input_summary, plural, profile_summary, readable_stack,
    reload_summary, ui_summary,
};
use crate::hotpatch;
use crate::json::{parse_json, JsonValue};
use crate::native_cmds::{
    body_from_args, cli_standalone_err, ensure_live_project, print_json_pretty,
    resolve_project_fast, NativeOutcome,
};
use crate::{lexical_resolve, stdin_is_tty, ParsedArgs};

pub fn cmd_ui(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if let Err(out) = ensure_live_project(&project, root, home, parsed) {
        return out;
    }
    let body = match body_from_args(parsed) {
        Ok(b) => b,
        Err(e) => return cli_standalone_err(root, e),
    };
    let mut body = body;
    body.remove("changes");
    let r = match ui_snapshot(&project, body, true) {
        Ok(v) => v,
        Err(e) => return cli_standalone_err(root, e.user_message()),
    };
    let ok = r.get_bool("ok") != Some(false);
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
        return NativeOutcome::Handled(if ok { 0 } else { 1 });
    }
    let max = parsed
        .get_str("max")
        .and_then(|s| s.parse::<usize>().ok())
        .filter(|&n| n > 0)
        .unwrap_or(200);
    for l in ui_summary(&r, parsed.has_bool("changes"), max) {
        println!("{l}");
    }
    NativeOutcome::Handled(if ok { 0 } else { 1 })
}

pub fn cmd_input(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if let Err(out) = ensure_live_project(&project, root, home, parsed) {
        return out;
    }
    let body = match body_from_args(parsed) {
        Ok(b) => b,
        Err(e) => return cli_standalone_err(root, e),
    };
    let mut body = body;
    let action = parsed
        .pos
        .get(1)
        .map(|s| s.as_str())
        .or_else(|| body.get_str("action"))
        .unwrap_or("tap")
        .to_string();
    body.set("action", JsonValue::Str(action.clone()));

    let mut r = if matches!(action.as_str(), "key" | "axis" | "safearea" | "unfake") {
        let fbody = match action.as_str() {
            "key" => {
                let mut o = JsonValue::Object(Vec::new());
                if let Some(v) = body.get("key") { o.set("key", v.clone()); }
                if let Some(v) = body.get("mode") { o.set("mode", v.clone()); }
                if let Some(v) = body.get("frames") { o.set("frames", v.clone()); }
                o
            }
            "axis" => {
                let mut o = JsonValue::Object(Vec::new());
                if let Some(v) = body.get("axis").or_else(|| body.get("name")) {
                    o.set("axis", v.clone());
                }
                o.set("value", body.get("value").cloned().unwrap_or(JsonValue::Null));
                o
            }
            "safearea" => JsonValue::obj(vec![(
                "safeArea",
                body.get("rect").cloned().unwrap_or(JsonValue::Null),
            )]),
            _ => JsonValue::obj(vec![("clear", JsonValue::Bool(true))]),
        };
        let mut resp = match call_with_retry(&project, "fakeinput", "POST", Some(&fbody), 30_000, true) {
            Ok(v) => v,
            Err(e) => return cli_standalone_err(root, e.user_message()),
        };
        resp.set("kind", JsonValue::Str("fake".into()));
        resp.set("action", JsonValue::Str(action.clone()));
        let mode_is_press = body
            .get_str("mode")
            .map(|m| m == "press")
            .unwrap_or(true);
        if resp.get_bool("ok") != Some(false) && action == "key" && mode_is_press {
            if let Some(f0) = resp.get_i64("frame") {
                let hold_f = body.get_i64("frames").unwrap_or(2).max(1);
                let until = f0 + 1 + hold_f + 1;
                let wb = JsonValue::obj(vec![
                    ("minFrame", JsonValue::Int(until)),
                    ("allowNotPlaying", JsonValue::Bool(true)),
                ]);
                let w = wait_status_or_bridge(
                    &project,
                    &wb,
                    |s| s.get_bool("isPlaying") != Some(true) || s.get_i64("frame").unwrap_or(-1) >= until,
                    60_000,
                    30,
                );
                resp.set("ok", JsonValue::Bool(w.ok));
                if !w.ok {
                    resp.set("error", JsonValue::Str("the key press did not finish (paused?)".into()));
                }
            }
        }
        resp
    } else {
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
        let mut resp = match call_with_retry(&project, "input", "POST", Some(&resolved), 60_000, false) {
            Ok(v) => v,
            Err(e) => return cli_standalone_err(root, e.user_message()),
        };
        if resp.get_bool("ok") != Some(false) {
            if let (Some(sf), Some(fr)) = (resp.get_i64("startFrame"), resp.get_i64("frames")) {
                let t0 = Instant::now();
                let target = sf + fr + 2;
                let wb = JsonValue::obj(vec![
                    ("minFrame", JsonValue::Int(target)),
                    ("allowNotPlaying", JsonValue::Bool(true)),
                ]);
                let w = wait_status_or_bridge(
                    &project,
                    &wb,
                    |s| {
                        s.get_bool("isPlaying") != Some(true)
                            || s.get_i64("frame").map(|f| f >= target).unwrap_or(true)
                    },
                    60_000,
                    30,
                );
                if !w.ok {
                    resp.set("ok", JsonValue::Bool(false));
                    resp.set(
                        "error",
                        JsonValue::Str(format!(
                            "input did not finish its {} within 60 s (paused? use time {{step}})",
                            plural(fr, "frame")
                        )),
                    );
                } else {
                    resp.set("waitMs", JsonValue::Int(t0.elapsed().as_millis() as i64));
                }
            }
        }
        resp
    };

    let ok = r.get_bool("ok") != Some(false);
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
        return NativeOutcome::Handled(if ok { 0 } else { 1 });
    }
    let lines = input_summary(&r);
    if let Some((head, rest)) = lines.split_first() {
        println!("{}{head}", if ok { "✔ " } else { "" });
        for l in rest {
            println!("{l}");
        }
    }
    let _ = &mut r;
    NativeOutcome::Handled(if ok { 0 } else { 1 })
}

pub fn cmd_probe(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if let Err(out) = ensure_live_project(&project, root, home, parsed) {
        return out;
    }
    let mut args = JsonValue::Object(Vec::new());
    for k in ["scene", "prefab", "asset", "path", "component", "root"] {
        if let Some(v) = parsed.get_str(k) {
            args.set(k, JsonValue::Str(v.to_string()));
        }
    }
    if parsed.has_bool("live") {
        args.set("live", JsonValue::Bool(true));
    }
    if let Some(inc_s) = parsed.get_str("include") {
        let items: Vec<JsonValue> = inc_s
            .split(',')
            .map(|s| s.trim())
            .filter(|s| !s.is_empty())
            .map(|s| JsonValue::Str(s.to_string()))
            .collect();
        if !items.is_empty() {
            args.set("include", JsonValue::Array(items));
        }
    }
    if let Some(d) = parsed.get_str("depth").and_then(|s| s.parse::<i64>().ok()) {
        args.set("depth", JsonValue::Int(d));
    }
    if let Some(m) = parsed.get_str("maxNodes").and_then(|s| s.parse::<i64>().ok()) {
        args.set("maxNodes", JsonValue::Int(m));
    }
    let r = match probe_project(&project, &args) {
        Ok(v) => v,
        Err(e) => return cli_standalone_err(root, e.user_message()),
    };
    let ok = r.get_bool("ok") != Some(false);
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
    } else if let Some(txt) = r.get_str("text") {
        println!("{txt}");
    }
    NativeOutcome::Handled(if ok { 0 } else { 1 })
}

pub fn cmd_profile(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if let Err(out) = ensure_live_project(&project, root, home, parsed) {
        return out;
    }
    let frames = parsed
        .get_str("frames")
        .and_then(|s| s.parse::<i64>().ok())
        .filter(|&n| n > 0)
        .unwrap_or(300);
    let mut body = JsonValue::obj(vec![("frames", JsonValue::Int(frames))]);
    if let Some(ms) = parsed.get_str("markers") {
        let trimmed = ms.trim();
        if trimmed.starts_with('[') {
            if let Ok(v) = parse_json(trimmed) {
                body.set("markers", v);
            } else {
                return NativeOutcome::Fallback;
            }
        } else {
            let arr: Vec<JsonValue> = trimmed
                .split(',')
                .map(|s| s.trim())
                .filter(|s| !s.is_empty())
                .map(|s| JsonValue::Str(s.to_string()))
                .collect();
            if !arr.is_empty() {
                body.set("markers", JsonValue::Array(arr));
            }
        }
    }
    let s = match call_with_retry(&project, "profile", "POST", Some(&body), 30_000, false) {
        Ok(v) => v,
        Err(e) => return cli_standalone_err(root, e.user_message()),
    };
    if s.get_bool("ok") == Some(false) {
        if parsed.has_bool("raw") {
            print_json_pretty(&s);
        } else {
            for l in profile_summary(&s) {
                println!("{l}");
            }
        }
        return NativeOutcome::Handled(1);
    }

    let t0 = Instant::now();
    let timeout_ms = 300_000u64;
    let read_body = JsonValue::obj(vec![("read", JsonValue::Bool(true))]);
    if let Some(started) = s.get_i64("started") {
        if has_cap(&project, "wait2", None) {
            let target = started + frames.max(1);
            let wb = JsonValue::obj(vec![
                ("minFrame", JsonValue::Int(target)),
                ("allowNotPlaying", JsonValue::Bool(true)),
            ]);
            let _ = wait_status_or_bridge(
                &project,
                &wb,
                |st| st.get_bool("isPlaying") != Some(true) || st.get_i64("frame").unwrap_or(-1) >= target,
                timeout_ms,
                100,
            );
            if let Ok(mut r0) = call_with_retry(&project, "profile", "POST", Some(&read_body), 30_000, true) {
                if r0.get_bool("ok") == Some(false) || r0.get_bool("done") == Some(true) {
                    r0.set("ms", JsonValue::Int(t0.elapsed().as_millis() as i64));
                    let ok = r0.get_bool("ok") != Some(false);
                    if parsed.has_bool("raw") {
                        print_json_pretty(&r0);
                    } else {
                        for l in profile_summary(&r0) {
                            println!("{l}");
                        }
                    }
                    return NativeOutcome::Handled(if ok { 0 } else { 1 });
                }
            }
        }
    }

    loop {
        thread::sleep(Duration::from_millis(50));
        let mut r = match call_with_retry(&project, "profile", "POST", Some(&read_body), 30_000, true) {
            Ok(v) => v,
            Err(e) => return cli_standalone_err(root, e.user_message()),
        };
        if r.get_bool("ok") == Some(false) || r.get_bool("done") == Some(true) {
            r.set("ms", JsonValue::Int(t0.elapsed().as_millis() as i64));
            let ok = r.get_bool("ok") != Some(false);
            if parsed.has_bool("raw") {
                print_json_pretty(&r);
            } else {
                for l in profile_summary(&r) {
                    println!("{l}");
                }
            }
            return NativeOutcome::Handled(if ok { 0 } else { 1 });
        }
        if t0.elapsed().as_millis() as u64 > timeout_ms {
            let err_obj = JsonValue::obj(vec![
                ("ok", JsonValue::Bool(false)),
                (
                    "error",
                    JsonValue::Str(format!(
                        "only {}/{} frames ran in {} s (paused?)",
                        r.get_i64("frames").unwrap_or(0),
                        r.get_i64("want").unwrap_or(frames),
                        timeout_ms / 1000
                    )),
                ),
            ]);
            if parsed.has_bool("raw") {
                print_json_pretty(&err_obj);
            } else {
                for l in profile_summary(&err_obj) {
                    println!("{l}");
                }
            }
            return NativeOutcome::Handled(1);
        }
    }
}

pub fn cmd_reload(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if let Err(out) = ensure_live_project(&project, root, home, parsed) {
        return out;
    }
    let what = parsed.pos.get(1).map(|s| s.as_str());
    if let Some(w) = what {
        if w != "spine" && w != "assets" {
            eprintln!("✘ usage: reload [assets|spine] [--paths Assets/a.shader,Assets/b.prefab] [--force]");
            return NativeOutcome::Handled(1);
        }
    }
    let paths: Vec<JsonValue> = parsed
        .get_str("paths")
        .map(|s| {
            s.split(',')
                .map(|x| x.trim())
                .filter(|x| !x.is_empty())
                .map(|x| JsonValue::Str(x.to_string()))
                .collect()
        })
        .unwrap_or_default();
    let mut fields = vec![
        ("paths", JsonValue::Array(paths)),
        ("spine", JsonValue::Bool(what == Some("spine"))),
    ];
    if parsed.has_bool("force") {
        fields.push(("force", JsonValue::Bool(true)));
    }
    let body = JsonValue::obj(fields);
    let t0 = Instant::now();
    let mut r = match call_with_retry(&project, "assetsync", "POST", Some(&body), 120_000, true) {
        Ok(v) => v,
        Err(e) => return cli_standalone_err(root, e.user_message()),
    };
    r.set("ms", JsonValue::Int(t0.elapsed().as_millis() as i64));
    let ok = r.get_bool("ok") != Some(false);
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
    } else {
        for l in reload_summary(&r) {
            println!("{l}");
        }
    }
    NativeOutcome::Handled(if ok { 0 } else { 1 })
}

pub fn cmd_dialog(parsed: &ParsedArgs, cwd: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let Some(conn) = read_bridge_connection(&project) else {
        return NativeOutcome::Fallback;
    };
    if conn.process_id == 0 || !pid_alive(conn.process_id) {
        return NativeOutcome::Fallback;
    }
    let pids = [conn.process_id];
    if let Some(btn) = parsed.get_str("press") {
        let title = parsed.get_str("title");
        match dialogs::press_dialog(&pids, btn, title) {
            Ok(Ok(d)) => {
                println!("✔ pressed \"{btn}\" · {}", dialogs::dialog_text(&d));
                NativeOutcome::Handled(0)
            }
            Ok(Err((err, ds))) => {
                println!("✘ {err}");
                for d in &ds {
                    println!("  {}", dialogs::dialog_text(d));
                }
                NativeOutcome::Handled(1)
            }
            Err(()) => NativeOutcome::Fallback, // TaskDialog needs UIA in Node
        }
    } else {
        match dialogs::list_dialogs(&pids, true) {
            Ok(ds) => {
                if ds.is_empty() {
                    println!("no dialog is open");
                } else {
                    println!("{} dialog(s) open:", ds.len());
                    for d in &ds {
                        println!("  {}", dialogs::dialog_text(d));
                    }
                }
                NativeOutcome::Handled(0)
            }
            Err(()) => NativeOutcome::Fallback,
        }
    }
}

pub fn cmd_code(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if let Err(out) = ensure_live_project(&project, root, home, parsed) {
        return out;
    }
    let body = match body_from_args(parsed) {
        Ok(b) => b,
        Err(e) => return cli_standalone_err(root, e),
    };
    let mut body = body;
    if let Some(p1) = parsed.pos.get(1) {
        if body.get("action").is_none() {
            body.set("action", JsonValue::Str(p1.clone()));
        }
    }
    if let Some(p2) = parsed.pos.get(2) {
        if body.get("symbol").is_none() && body.get("file").is_none() {
            if p2.ends_with(".cs") {
                body.set("file", JsonValue::Str(p2.clone()));
            } else {
                body.set("symbol", JsonValue::Str(p2.clone()));
            }
        }
    }
    let r = match hotpatch::code_intel(&project, root, &body) {
        Ok(v) => v,
        Err(e) => return cli_standalone_err(root, e),
    };
    let ok = r.get_bool("ok") != Some(false);
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
    } else {
        for l in code_intel_summary(&r) {
            println!("{l}");
        }
    }
    NativeOutcome::Handled(if ok { 0 } else { 1 })
}

pub fn cmd_warm(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if parsed.has_key("as") || has_active_shared_coordination(&project, home) {
        return NativeOutcome::Fallback;
    }
    let quiet = parsed.has_bool("quiet");
    match hotpatch::hot_warm(&project, root) {
        Ok((port, warmed)) => {
            if !quiet {
                println!(
                    "✔ HotPatch running (port {port}){}",
                    if warmed {
                        ", warmed up"
                    } else {
                        "; Editor did not answer, not warmed up"
                    }
                );
            }
            NativeOutcome::Handled(0)
        }
        Err(e) => cli_standalone_err(root, e),
    }
}

pub fn cmd_wait(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if parsed.has_key("as") || has_active_shared_coordination(&project, home) {
        return NativeOutcome::Fallback;
    }
    let timeout_sec = parsed
        .get_str("timeout")
        .and_then(|s| s.parse::<u64>().ok())
        .unwrap_or(300);
    let timeout_ms = timeout_sec * 1000;
    let t0 = Instant::now();
    let deadline = t0 + Duration::from_millis(timeout_ms);

    let mut st = probe_status(&project, 3000);
    while st.is_none() && Instant::now() < deadline {
        thread::sleep(Duration::from_millis(2000));
        st = probe_status(&project, 3000);
    }
    let rem = deadline
        .saturating_duration_since(Instant::now())
        .as_millis() as u64;
    let wb = JsonValue::obj(vec![("wantIdle", JsonValue::Bool(true))]);
    let w = wait_status_or_bridge(&project, &wb, |s| s.get_str("codeVersion").is_some() && idle(s), rem.max(1000), 100);
    if let Some(ref s) = w.status {
        if w.ok {
            println!(
                "✔ Editor ready · bridge {} · Unity {}",
                s.get_str("codeVersion").unwrap_or("?"),
                s.get_str("unityVersion").unwrap_or("?")
            );
            return NativeOutcome::Handled(0);
        }
    }
    cli_standalone_err(root, format!("Editor did not become ready within {timeout_sec} s"))
}

pub fn cmd_eval(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if let Err(out) = ensure_live_project(&project, root, home, parsed) {
        return out;
    }
    // Let stdin `-` fall back to Node if TTY (for consistent error message) or read cleanly if piped
    let pos = if parsed.pos.len() > 1 {
        &parsed.pos[1..]
    } else {
        &[]
    };
    let wants_stdin = parsed.get_str("file") == Some("-")
        || (!parsed.has_key("file") && pos.len() == 1 && pos[0] == "-");
    let code = if wants_stdin {
        if stdin_is_tty() {
            return NativeOutcome::Fallback;
        }
        let mut s = String::new();
        if io::stdin().read_to_string(&mut s).is_err() {
            return NativeOutcome::Fallback;
        }
        s.strip_prefix('\u{FEFF}').unwrap_or(&s).to_string()
    } else if let Some(fp) = parsed.get_str("file") {
        let abs = lexical_resolve(cwd, fp);
        let Ok(raw) = fs::read_to_string(&abs) else {
            return NativeOutcome::Fallback;
        };
        raw.strip_prefix('\u{FEFF}').unwrap_or(&raw).to_string()
    } else {
        pos.join(" ")
    };
    if code.trim().is_empty() {
        return NativeOutcome::Fallback;
    }
    // If code contains `\` that might trigger PowerShell quote-mangling repair, only run native when it succeeds cleanly
    let r = match hotpatch::eval_csharp(&project, root, &code) {
        Ok(v) => v,
        Err(e) => return cli_standalone_err(root, e),
    };
    let ok = r.get_bool("ok") == Some(true);
    if !ok && code.contains('\\') && crate::has_real_node_cli(&root.join("tools")) {
        // Let Node attempt repairShellQuotes on compile failure
        if let Some(errs) = r.get("errors").and_then(|v| v.as_array()) {
            if errs
                .iter()
                .filter_map(|e| e.as_str())
                .any(|s| s.contains("CS1056") || s.contains("CS1010") || s.contains("CS1009"))
            {
                return NativeOutcome::Fallback;
            }
        }
    }
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
        return NativeOutcome::Handled(if ok { 0 } else { 1 });
    }
    if let Some(logs) = r.get("logs").and_then(|v| v.as_array()) {
        for l in logs {
            if let Some(s) = l.as_str() {
                println!("  log: {s}");
            }
        }
    }
    if ok {
        println!("{}", r.get_str("result").unwrap_or(""));
    } else {
        let err_msg = r
            .get_str("error")
            .map(demangle)
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| "compile error".to_string());
        println!("✘ {err_msg}");
        if let Some(errs) = r.get("errors").and_then(|v| v.as_array()) {
            for e in errs {
                if let Some(s) = e.as_str() {
                    println!("  {s}");
                }
            }
        }
        if let Some(st) = r.get_str("stack").filter(|s| !s.is_empty()) {
            for l in readable_stack(&project, st).lines() {
                println!("    {l}");
            }
        }
    }
    println!(
        "-- {} · {} ms",
        r.get_str("type").unwrap_or(""),
        r.get_i64("ms").unwrap_or(0)
    );
    NativeOutcome::Handled(if ok { 0 } else { 1 })
}

pub fn cmd_edit(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if let Err(out) = ensure_live_project(&project, root, home, parsed) {
        return out;
    }
    // Let stdin `-` fall back if TTY
    let from_stdin = parsed.get_str("file") == Some("-") || parsed.get_str("ops") == Some("-");
    if from_stdin && stdin_is_tty() {
        return NativeOutcome::Fallback;
    }
    let Ok(mut body) = body_from_args(parsed) else {
        return NativeOutcome::Fallback;
    };
    if let Some(v) = body.remove("new-scene") {
        body.set("newScene", v);
    }
    if let Some(v) = body.remove("build-settings") {
        body.set("buildSettings", v);
    }
    body.remove("file");

    let merge_spec = |body: &mut JsonValue, spec: JsonValue| {
        if spec.as_array().is_some() {
            body.set("ops", spec);
        } else if let Some(entries) = spec.as_object() {
            for (k, v) in entries {
                body.set(k.clone(), v.clone());
            }
        }
    };

    if from_stdin {
        body.remove("ops");
        let mut raw = String::new();
        if io::stdin().read_to_string(&mut raw).is_err() {
            return NativeOutcome::Fallback;
        }
        let Ok(spec) = parse_json(&raw) else {
            return NativeOutcome::Fallback;
        };
        merge_spec(&mut body, spec);
    } else {
        if let Some(ops_val) = body.get("ops").cloned() {
            if ops_val.as_object().is_some() {
                body.remove("ops");
                merge_spec(&mut body, ops_val);
            }
        }
        if let Some(fp) = parsed.get_str("file") {
            let abs = lexical_resolve(cwd, fp);
            let Ok(raw) = fs::read_to_string(&abs) else {
                return NativeOutcome::Fallback;
            };
            let Ok(spec) = parse_json(&raw) else {
                return NativeOutcome::Fallback;
            };
            merge_spec(&mut body, spec);
        }
    }

    if (body.get("newScene").is_some() || body.get("buildSettings").is_some())
        && body.get("ops").is_none()
    {
        body.set("ops", JsonValue::Array(Vec::new()));
    }
    if body.get("ops").and_then(|v| v.as_array()).is_none() {
        return NativeOutcome::Fallback;
    }

    let r = match crate::compile_full::edit_with_auto_compile(&project, root, &body) {
        Ok(v) => v,
        Err(e) => return cli_standalone_err(root, e),
    };
    let ok = r.get_bool("ok") != Some(false);
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
        return NativeOutcome::Handled(if ok { 0 } else { 1 });
    }
    if !ok {
        println!("✘ {}", r.get_str("error").unwrap_or("edit failed"));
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
    // Exact editSummary layout: saved line first with ✔, then indented ops/warnings
    let saved = r
        .get_str("saved")
        .or_else(|| r.get_str("text"))
        .unwrap_or("saved");
    println!("✔ {saved}");
    if let Some(results) = r.get("results").and_then(|v| v.as_array()) {
        for item in results {
            if let Some(s) = item.as_str() {
                println!("  {s}");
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
    NativeOutcome::Handled(0)
}

pub fn cmd_shot(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if let Err(out) = ensure_live_project(&project, root, home, parsed) {
        return out;
    }
    let parse_vec = |raw: &str| -> Option<JsonValue> {
        let s = raw.trim();
        if s.starts_with('[') {
            parse_json(s).ok()
        } else {
            let nums: Option<Vec<JsonValue>> = s
                .split(',')
                .map(|x| x.trim().parse::<f64>().ok().map(JsonValue::Float))
                .collect();
            nums.map(JsonValue::Array)
        }
    };

    let mut opts = JsonValue::Object(Vec::new());
    if let Some(ro) = parsed.get_str("out").or_else(|| parsed.pos.get(1).map(|s| s.as_str())) {
        opts.set("out", JsonValue::Str(ro.to_string()));
    }
    for k in [
        "mode", "scene", "prefab", "path", "root", "camera", "debug", "format", "object", "ref",
        "golden", "fit",
    ] {
        if let Some(v) = parsed.get_str(k) {
            opts.set(k, JsonValue::Str(v.to_string()));
        }
    }
    for (fk, bk) in [
        ("render", "render"),
        ("annotate", "annotate"),
        ("only-interactive", "onlyInteractive"),
        ("contact-sheet", "contactSheet"),
        ("contactSheet", "contactSheet"),
        ("update", "update"),
    ] {
        if parsed.has_bool(fk) {
            opts.set(bk, JsonValue::Bool(true));
        }
    }
    if parsed.has_bool("no-overlay") || parsed.get_str("overlay") == Some("false") {
        opts.set("overlay", JsonValue::Bool(false));
    }
    for (fk, bk) in [
        ("w", "w"),
        ("h", "h"),
        ("quality", "quality"),
        ("max-dim", "maxDim"),
        ("maxDim", "maxDim"),
        ("tolerance", "tolerance"),
    ] {
        if let Some(n) = parsed.get_str(fk).and_then(|x| x.parse::<i64>().ok()) {
            opts.set(bk, JsonValue::Int(n));
        }
    }
    for (fk, bk) in [("dist", "dist"), ("threshold", "threshold")] {
        if let Some(f) = parsed.get_str(fk).and_then(|x| x.parse::<f64>().ok()) {
            opts.set(bk, JsonValue::Float(f));
        }
    }
    if let Some(v) = parsed.get_str("pos").and_then(parse_vec) {
        opts.set("pos", v);
    }
    if let Some(v) = parsed.get_str("look-at").and_then(parse_vec) {
        opts.set("lookAt", v);
    }
    if let Some(v) = parsed.get_str("region").and_then(parse_vec) {
        opts.set("region", v);
    }
    if let Some(ang) = parsed.get_str("angles") {
        let arr: Vec<JsonValue> = ang
            .split(',')
            .map(|s| s.trim())
            .filter(|s| !s.is_empty())
            .map(|s| JsonValue::Str(s.to_string()))
            .collect();
        if !arr.is_empty() {
            opts.set("angles", JsonValue::Array(arr));
        }
    }
    if let Some(bg) = parsed.get_str("bg") {
        let trimmed = bg.trim();
        if let Some(hex) = trimmed.strip_prefix('#') {
            if hex.len() == 6 || hex.len() == 8 {
                let p = |i| u8::from_str_radix(&hex[i..i + 2], 16).ok().map(|v| (v as f64) / 255.0);
                if let (Some(cr), Some(cg), Some(cb)) = (p(0), p(2), p(4)) {
                    let ca = if hex.len() == 8 { p(6).unwrap_or(1.0) } else { 1.0 };
                    opts.set(
                        "bg",
                        JsonValue::Array(vec![
                            JsonValue::Float(cr),
                            JsonValue::Float(cg),
                            JsonValue::Float(cb),
                            JsonValue::Float(ca),
                        ]),
                    );
                }
            }
        } else if let Some(v) = parse_vec(trimmed) {
            opts.set("bg", v);
        }
    }
    if parsed.has_bool("strip") {
        opts.set(
            "strip",
            JsonValue::obj(vec![
                ("frames", JsonValue::Int(4)),
                ("interval", JsonValue::Int(10)),
            ]),
        );
    } else if let Some(sv) = parsed.get_str("strip") {
        let st = sv.trim();
        if st.starts_with('{') {
            if let Ok(v) = parse_json(st) {
                opts.set("strip", v);
            }
        } else {
            let nums: Vec<i64> = st
                .split(',')
                .filter_map(|x| x.trim().parse::<i64>().ok())
                .collect();
            let mut s_obj = JsonValue::obj(vec![
                ("frames", JsonValue::Int(*nums.first().unwrap_or(&4))),
                ("interval", JsonValue::Int(*nums.get(1).unwrap_or(&10))),
            ]);
            if let Some(&cols) = nums.get(2) {
                s_obj.set("cols", JsonValue::Int(cols));
            }
            opts.set("strip", s_obj);
        }
    }

    let r = match crate::png_image::take_shot_full(&project, cwd, &opts) {
        Ok(v) => v,
        Err(e) => return cli_standalone_err(root, e),
    };
    let ok = r.get_bool("ok") != Some(false);
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
    } else if !ok {
        println!("✘ {}", r.get_str("error").unwrap_or("screenshot failed"));
    } else {
        let txt = r
            .get_str("text")
            .or_else(|| r.get_str("shot"))
            .unwrap_or("ok");
        for (idx, line) in txt.lines().enumerate() {
            if idx == 0 {
                println!("✔ {line}");
            } else {
                println!("  {line}");
            }
        }
    }
    NativeOutcome::Handled(if ok { 0 } else { 1 })
}

pub fn cmd_compile(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if let Err(out) = ensure_live_project(&project, root, home, parsed) {
        return out;
    }
    let opts = crate::compile_full::CompileOpts {
        timeout_ms: parsed
            .get_str("timeout")
            .and_then(|s| s.parse::<u64>().ok())
            .unwrap_or(300)
            * 1000,
        hot: !parsed.has_bool("no-hot"),
        force: parsed.has_bool("force-hot"),
        wait: parsed.has_bool("wait"),
        if_changed: false,
        restart_play: parsed.has_bool("restart-play"),
        require_hot: false,
        reenable: !parsed.has_bool("no-reenable"),
        strict: parsed.has_bool("strict"),
        analyze: parsed.get_str("analyze").map(|s| s.to_string()),
        no_analyze: parsed.has_bool("no-analyze"),
        burst_fallback: parsed.has_bool("burst-fallback"),
        auto_apply: false,
        note_source: None,
    };
    let r = match crate::compile_full::compile_project(&project, root, &opts) {
        Ok(v) => v,
        Err(e) => return cli_standalone_err(root, e),
    };
    let ok = r.get_bool("ok") != Some(false);
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
        return NativeOutcome::Handled(if ok { 0 } else { 1 });
    }
    for (idx, l) in crate::compile_full::compile_summary(&project, &r).iter().enumerate() {
        if idx == 0 {
            println!("{} {l}", if ok { "✔" } else { "✘" });
        } else {
            println!("{l}");
        }
    }
    NativeOutcome::Handled(if ok { 0 } else { 1 })
}

pub fn cmd_play(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if let Err(out) = ensure_live_project(&project, root, home, parsed) {
        return out;
    }
    if let Some(s) = probe_status(&project, 3000) {
        if s.get_bool("isPlaying") == Some(true) {
            let stop_b = JsonValue::obj(vec![("cmd", JsonValue::Str("stop".into()))]);
            let _ = call_with_retry(&project, "cmd", "POST", Some(&stop_b), 30_000, false);
            let wb = JsonValue::obj(vec![("wantNotPlaying", JsonValue::Bool(true))]);
            let _ = wait_status_or_bridge(
                &project,
                &wb,
                |st| st.get_bool("isPlaying") != Some(true) && idle(st),
                30_000,
                50,
            );
        }
    }
    let mut copts = crate::compile_full::CompileOpts::default();
    copts.wait = true;
    copts.if_changed = true;
    copts.strict = parsed.has_bool("strict");
    copts.analyze = parsed.get_str("analyze").map(|s| s.to_string());
    copts.no_analyze = parsed.has_bool("no-analyze");
    let cr = match crate::compile_full::compile_project(&project, root, &copts) {
        Ok(v) => v,
        Err(e) => return cli_standalone_err(root, e),
    };
    if cr.get_bool("ok") == Some(false) {
        if parsed.has_bool("raw") {
            print_json_pretty(&cr);
        } else {
            for (idx, l) in crate::compile_full::compile_summary(&project, &cr).iter().enumerate() {
                if idx == 0 {
                    println!("✘ {l}");
                } else {
                    println!("{l}");
                }
            }
        }
        return NativeOutcome::Handled(1);
    }
    let scene = parsed
        .get_str("scene")
        .or_else(|| parsed.pos.get(1).map(|s| s.as_str()));
    let frames = parsed
        .get_str("frames")
        .and_then(|s| s.parse::<i64>().ok())
        .unwrap_or(2);
    let mut b = JsonValue::obj(vec![("cmd", JsonValue::Str("play".into()))]);
    if let Some(sc) = scene {
        b.set("scene", JsonValue::Str(sc.to_string()));
    }
    if parsed.has_bool("fresh") {
        b.set("fresh", JsonValue::Bool(true));
    }
    let t0 = Instant::now();
    let mut r = match call_with_retry(&project, "cmd", "POST", Some(&b), 120_000, false) {
        Ok(v) => v,
        Err(e) => return cli_standalone_err(root, e.user_message()),
    };
    if r.get_bool("ok") == Some(false) {
        if parsed.has_bool("raw") {
            print_json_pretty(&r);
        } else {
            println!("✘ {}", r.get_str("error").or_else(|| r.get_str("text")).unwrap_or("play failed"));
        }
        return NativeOutcome::Handled(1);
    }
    let held = r.get_bool("holdArmed") == Some(true);
    let w = wait_playing(&project, frames, held, 120_000);
    if !w.ok {
        let err = w.error.unwrap_or_else(|| "could not enter Play mode".into());
        r.set("ok", JsonValue::Bool(false));
        r.set("error", JsonValue::Str(err.clone()));
        if parsed.has_bool("raw") {
            print_json_pretty(&r);
        } else {
            println!("✘ {err}");
        }
        return NativeOutcome::Handled(1);
    }
    clear_kept_play(&project);
    let base_txt = r.get_str("text").unwrap_or("entered Play mode").to_string();
    let full_txt = format!("{base_txt} · fully in Play after {} ms", t0.elapsed().as_millis());
    r.set("text", JsonValue::Str(full_txt.clone()));
    if parsed.has_bool("raw") {
        print_json_pretty(&r);
    } else {
        println!("✔ {full_txt}");
    }
    NativeOutcome::Handled(0)
}

fn is_unity_lock_held(project: &Path) -> bool {
    let lock = project.join("Temp").join("UnityLockfile");
    if !lock.exists() {
        return false;
    }
    fs::remove_file(&lock).is_err()
}

pub fn cmd_down(parsed: &ParsedArgs, cwd: &Path, home: &Path) -> NativeOutcome {
    if parsed.has_bool("keep-open-spare") {
        return NativeOutcome::Fallback;
    }
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if has_active_shared_coordination(&project, home) {
        return NativeOutcome::Fallback;
    }
    let if_headless = parsed.has_bool("if-headless");
    let d = data_dir(&project);
    // Stop HotPatch daemon cleanly if running
    let stop_hotpatch = || {
        if let Ok(raw) = fs::read_to_string(d.join("hotpatch.json")) {
            if let Ok(hp) = parse_json(&raw) {
                if let Some(port) = hp.get_i64("port").and_then(|p| u16::try_from(p).ok()) {
                    let pid = hp.get_i64("pid").and_then(|p| u32::try_from(p).ok()).unwrap_or(0);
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

    if let Some(s) = probe_status(&project, 3000) {
        if s.get_bool("batchMode") != Some(true) {
            if if_headless {
                let res = JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(true)),
                    ("skipped", JsonValue::Bool(true)),
                    ("guiOpen", JsonValue::Bool(true)),
                    (
                        "note",
                        JsonValue::Str("GUI Editor is open (left untouched; --if-headless)".into()),
                    ),
                ]);
                if parsed.has_bool("raw") {
                    print_json_pretty(&res);
                } else {
                    println!("✔ GUI Editor is open (left untouched; --if-headless)");
                }
                return NativeOutcome::Handled(0);
            }
            let res = JsonValue::obj(vec![
                ("ok", JsonValue::Bool(false)),
                ("guiOpen", JsonValue::Bool(true)),
                (
                    "note",
                    JsonValue::Str("GUI Editor is open (will not close the user's work)".into()),
                ),
            ]);
            if parsed.has_bool("raw") {
                print_json_pretty(&res);
            } else {
                println!("✘ GUI Editor is open (will not close the user's work)");
            }
            return NativeOutcome::Handled(1);
        }
        // Headless Editor: if project is a spare junction, let Node finalize it
        if fs::symlink_metadata(&project)
            .map(|m| m.file_type().is_symlink())
            .unwrap_or(false)
        {
            return NativeOutcome::Fallback;
        }
        clear_kept_play(&project);
        clear_play_owner(&project);
        let _ = fs::remove_file(d.join("bg-compile.json"));
        let pid = s.get_i64("processId").and_then(|p| u32::try_from(p).ok()).unwrap_or(0);
        let _ = crate::bridge::call_once(&project, "quit", "POST", None, 4000);
        if pid > 0 {
            for _ in 0..100 {
                if !pid_alive(pid) {
                    break;
                }
                thread::sleep(Duration::from_millis(100));
            }
            if pid_alive(pid) {
                return NativeOutcome::Fallback; // let Node force-kill & clean workers
            }
        }
        for _ in 0..50 {
            if !is_unity_lock_held(&project) {
                break;
            }
            thread::sleep(Duration::from_millis(100));
        }
        stop_hotpatch();
        let note = "headless Unity closed".to_string();
        if parsed.has_bool("raw") {
            print_json_pretty(&JsonValue::obj(vec![
                ("ok", JsonValue::Bool(true)),
                ("note", JsonValue::Str(note)),
            ]));
        } else {
            println!("✔ {note}");
        }
        return NativeOutcome::Handled(0);
    }

    // Bridge not answering: if Temp/UnityLockfile is NOT held, Unity isn't running
    if !is_unity_lock_held(&project) {
        clear_kept_play(&project);
        clear_play_owner(&project);
        stop_hotpatch();
        let note = "Editor not running".to_string();
        if parsed.has_bool("raw") {
            print_json_pretty(&JsonValue::obj(vec![
                ("ok", JsonValue::Bool(true)),
                ("note", JsonValue::Str(note)),
            ]));
        } else {
            println!("✔ {note}");
        }
        return NativeOutcome::Handled(0);
    }
    NativeOutcome::Fallback
}

pub fn cmd_usage(parsed: &ParsedArgs, cwd: &Path, home: &Path) -> NativeOutcome {
    // `--since` duration/date filtering stays on Node for now
    if parsed.has_key("since") {
        return NativeOutcome::Fallback;
    }
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if has_active_shared_coordination(&project, home) {
        return NativeOutcome::Fallback;
    }
    let (j, lines) = crate::usage::usage_report_all(&project, parsed.has_bool("reset"));
    if parsed.has_bool("raw") {
        print_json_pretty(&j);
    } else {
        for l in lines {
            println!("{l}");
        }
    }
    NativeOutcome::Handled(0)
}
