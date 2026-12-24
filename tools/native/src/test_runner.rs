// Native Rust port of Unity Test Framework runner (`runTests` in watch-trace.mjs + `initTests` in testinit.mjs).
// Handles `test [--init [--play] [--game-asmdef <dir>]] [--mode edit|play] [--filter ...] [--category ...] [--assembly ...]`.

use std::collections::BTreeSet;
use std::fs;
use std::path::{Path, PathBuf};
use std::thread;
use std::time::{Duration, Instant};

use crate::bridge::{data_dir, has_active_shared_coordination, probe_status};
use crate::bridge_wait::{call_with_retry, clear_kept_play, idle, wait_status_or_bridge};
use crate::compile_full::{compile_project, compile_summary, CompileOpts};
use crate::formatters::{demangle, plural, readable_stack};
use crate::json::{parse_json, JsonValue};
use crate::native_cmds::{print_json_pretty, resolve_project_fast, NativeOutcome};
use crate::ParsedArgs;

#[derive(Clone, Debug)]
pub struct TestOpts {
    pub mode: String,
    pub filter: Option<String>,
    pub category: Option<String>,
    pub assembly: Option<String>,
    pub fresh: bool,
    pub auto_compile: bool,
    pub strict: bool,
    pub analyze: Option<String>,
    pub no_analyze: bool,
    pub timeout_ms: u64,
    pub start_timeout_ms: u64,
    pub auto_apply: bool,
}

impl Default for TestOpts {
    fn default() -> Self {
        Self {
            mode: "edit".into(),
            filter: None,
            category: None,
            assembly: None,
            fresh: false,
            auto_compile: true,
            strict: false,
            analyze: None,
            no_analyze: false,
            timeout_ms: 600_000,
            start_timeout_ms: 120_000,
            auto_apply: false,
        }
    }
}

pub fn run_tests(project: &Path, root: &Path, opts: &TestOpts) -> Result<JsonValue, String> {
    let t0 = Instant::now();
    // If previous scenario kept Play open, stop Play first so Test Runner runs cleanly
    if let Some(sp) = probe_status(project, 3000) {
        if sp.get_bool("isPlaying") == Some(true)
            && data_dir(project).join("scenario-kept-play.json").is_file()
        {
            let stop_b = JsonValue::obj(vec![("cmd", JsonValue::Str("stop".into()))]);
            let _ = call_with_retry(project, "cmd", "POST", Some(&stop_b), 30_000, false);
            clear_kept_play(project);
        }
    }

    let mut compiled_step: Option<String> = None;
    let mut compile_warnings: Option<JsonValue> = None;
    if opts.auto_compile {
        let mut copts = CompileOpts::default();
        copts.wait = true;
        copts.if_changed = true;
        copts.strict = opts.strict;
        copts.analyze = opts.analyze.clone();
        copts.no_analyze = opts.no_analyze;
        copts.auto_apply = opts.auto_apply;
        let cr = compile_project(project, root, &copts)?;
        if let Some(w) = cr.get("warnings").filter(|v| v.as_array().map(|a| !a.is_empty()).unwrap_or(false)) {
            compile_warnings = Some(w.clone());
        }
        if cr.get_bool("ok") == Some(false) {
            let lines = compile_summary(project, &cr);
            let head = lines.first().cloned().unwrap_or_else(|| "compile failed".into());
            let rest: Vec<JsonValue> = lines
                .iter()
                .skip(1)
                .map(|l| JsonValue::Str(l.trim_start().to_string()))
                .collect();
            let mut out = JsonValue::obj(vec![
                ("ok", JsonValue::Bool(false)),
                ("error", JsonValue::Str(head)),
                ("errors", JsonValue::Array(rest)),
                ("mode", JsonValue::Str(opts.mode.clone())),
            ]);
            if let Some(w) = compile_warnings {
                out.set("warnings", w);
            }
            return Ok(out);
        }
        if cr.get_bool("unchanged") != Some(true) {
            let lines = compile_summary(project, &cr);
            compiled_step = Some(lines.into_iter().take(24).collect::<Vec<_>>().join("\n"));
        }
    }

    // Wait for Editor idle before triggering test run
    let wb = JsonValue::obj(vec![("wantIdle", JsonValue::Bool(true))]);
    let w_idle = wait_status_or_bridge(
        project,
        &wb,
        |st| st.get_str("codeVersion").is_some() && idle(st),
        opts.timeout_ms.min(120_000),
        80,
    );
    let Some(st) = w_idle.status else {
        return Ok(JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            (
                "error",
                JsonValue::Str(
                    w_idle
                        .error
                        .unwrap_or_else(|| "Unity Editor not idle before tests".into()),
                ),
            ),
        ]));
    };
    if st.get_bool("hasCompileErrors") == Some(true) {
        return Ok(JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            (
                "error",
                JsonValue::Str("Unity has compile errors: fix them before running tests".into()),
            ),
            (
                "errors",
                st.get("compileErrors")
                    .cloned()
                    .unwrap_or_else(|| JsonValue::Array(Vec::new())),
            ),
        ]));
    }

    let mut req = JsonValue::obj(vec![
        ("mode", JsonValue::Str(opts.mode.clone())),
        ("fresh", JsonValue::Bool(opts.fresh)),
    ]);
    if let Some(ref f) = opts.filter {
        req.set("filter", JsonValue::Str(f.clone()));
    }
    if let Some(ref c) = opts.category {
        req.set("category", JsonValue::Str(c.clone()));
    }
    if let Some(ref a) = opts.assembly {
        req.set("assembly", JsonValue::Str(a.clone()));
    }

    let r = call_with_retry(project, "test", "POST", Some(&req), 120_000, false)
        .map_err(|e| format!("bridge /test failed: {e:?}"))?;
    if r.get_bool("ok") == Some(false) {
        return Ok(r);
    }

    let Some(res_file_str) = r.get_str("file") else {
        return Ok(r);
    };
    let res_file = PathBuf::from(res_file_str);
    let prog_file = PathBuf::from(if let Some(base) = res_file_str.strip_suffix(".json") {
        format!("{base}.progress.json")
    } else {
        format!("{res_file_str}.progress.json")
    });
    let t1 = Instant::now();

    while (t0.elapsed().as_millis() as u64) < opts.timeout_ms {
        if res_file.is_file() {
            if let Ok(raw) = fs::read_to_string(&res_file) {
                if let Ok(mut parsed_res) = parse_json(&raw) {
                    // PlayMode tests may still be exiting Play after writing result JSON
                    let wb_stop = JsonValue::obj(vec![("wantNotPlaying", JsonValue::Bool(true))]);
                    let _ = wait_status_or_bridge(
                        project,
                        &wb_stop,
                        |s| s.get_bool("isPlaying") != Some(true) && idle(s),
                        12_000,
                        50,
                    );
                    if let Some(cs) = compiled_step {
                        parsed_res.set("compiled", JsonValue::Str(cs));
                    }
                    if let Some(w) = compile_warnings {
                        parsed_res.set("warnings", w);
                    }
                    if let Some(m) = r.get_str("mode") {
                        parsed_res.set("mode", JsonValue::Str(m.to_string()));
                    }
                    parsed_res.set("wallMs", JsonValue::Int(t0.elapsed().as_millis() as i64));
                    return Ok(parsed_res);
                }
            }
        }
        if (t1.elapsed().as_millis() as u64) > opts.start_timeout_ms {
            let started_any = fs::read_to_string(&prog_file)
                .ok()
                .and_then(|s| parse_json(&s).ok())
                .map(|p| p.get_str("current").is_some() || p.get_i64("finished").unwrap_or(0) > 0)
                .unwrap_or(false);
            if !started_any {
                let cancel_b = JsonValue::obj(vec![("cancel", JsonValue::Bool(true))]);
                let _ = call_with_retry(project, "test", "POST", Some(&cancel_b), 15_000, false);
                return Ok(JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(false)),
                    (
                        "error",
                        JsonValue::Str(format!(
                            "no test started within {} s (the test runner lost its scene, a dialog is open, or a [OneTimeSetUp] hangs)",
                            opts.start_timeout_ms / 1000
                        )),
                    ),
                ]));
            }
        }
        thread::sleep(Duration::from_millis(50));
    }

    let cancel_b = JsonValue::obj(vec![("cancel", JsonValue::Bool(true))]);
    let _ = call_with_retry(project, "test", "POST", Some(&cancel_b), 15_000, false);
    Ok(JsonValue::obj(vec![
        ("ok", JsonValue::Bool(false)),
        (
            "error",
            JsonValue::Str(format!(
                "not done after {} s (test hung, or Unity shows a dialog / was closed)",
                opts.timeout_ms / 1000
            )),
        ),
    ]))
}

pub fn test_summary(project: &Path, r: &JsonValue) -> Vec<String> {
    if r.get_bool("ok") == Some(false) && r.get("total").is_none() {
        let mut lines = vec![r.get_str("error").or_else(|| r.get_str("message")).unwrap_or("test run failed").to_string()];
        for e in r.get("errors").and_then(|v| v.as_array()).unwrap_or(&[]).iter().take(20) {
            if let Some(s) = e.as_str() {
                lines.push(format!("  {s}"));
            }
        }
        return lines;
    }
    let total = r.get_i64("total").unwrap_or(0);
    let passed = r.get_i64("passed").unwrap_or(0);
    let failed = r.get_i64("failed").unwrap_or(0);
    let skipped = r.get_i64("skipped").unwrap_or(0);
    let ms = r.get_i64("ms").or_else(|| r.get_i64("wallMs")).unwrap_or(0);
    let mode = r.get_str("mode").unwrap_or("edit");
    let skip_part = if skipped > 0 {
        format!(", {skipped} skipped")
    } else {
        String::new()
    };
    let mut lines = vec![format!(
        "{mode} tests: {passed}/{total} passed{skip_part}{} · {ms} ms",
        if failed > 0 {
            format!(", {failed} failed")
        } else {
            String::new()
        }
    )];
    if let Some(msg) = r.get_str("message").filter(|s| !s.is_empty()) {
        lines.push(format!("  {msg}"));
    }
    if let Some(cs) = r.get_str("compiled").filter(|s| !s.is_empty()) {
        lines.push(format!("  compile: {}", cs.lines().next().unwrap_or("")));
    }
    for f in r.get("failures").and_then(|v| v.as_array()).unwrap_or(&[]).iter().take(20) {
        let name = f.get_str("name").unwrap_or("?");
        let msg = demangle(f.get_str("message").unwrap_or(""));
        lines.push(format!("  FAIL {name}: {}", msg.lines().next().unwrap_or("")));
        if let Some(st) = f.get_str("stack").filter(|s| !s.is_empty()) {
            for sl in readable_stack(project, st).lines().take(6) {
                lines.push(format!("    {sl}"));
            }
        }
    }
    lines
}

// ---------- test --init (port of tools/testinit.mjs) ----------

fn sanitize_asm_name(raw: &str, fallback: &str) -> String {
    let cleaned: String = raw
        .chars()
        .filter(|c| c.is_ascii_alphanumeric() || *c == '_' || *c == '.')
        .collect();
    let trimmed = cleaned.trim_start_matches(|c: char| c.is_ascii_digit() || c == '.').trim_end_matches('.');
    if trimmed.is_empty() {
        fallback.to_string()
    } else {
        trimmed.to_string()
    }
}

fn find_runtime_asmdefs(assets_dir: &Path, out: &mut Vec<String>, all_names: &mut BTreeSet<String>) {
    let Ok(rd) = fs::read_dir(assets_dir) else { return };
    let entries: Vec<_> = rd.flatten().collect();
    for e in &entries {
        let name = e.file_name().to_string_lossy().into_owned();
        if name.to_ascii_lowercase().ends_with(".asmdef") && e.file_type().map(|t| t.is_file()).unwrap_or(false) {
            if let Ok(raw) = fs::read_to_string(e.path()) {
                if let Ok(j) = parse_json(&raw) {
                    let aname = j
                        .get_str("name")
                        .map(|s| s.to_string())
                        .unwrap_or_else(|| name.trim_end_matches(".asmdef").to_string());
                    all_names.insert(aname.clone());
                    let is_test = j
                        .get("references")
                        .and_then(|v| v.as_array())
                        .map(|a| a.iter().any(|x| x.as_str() == Some("UnityEngine.TestRunner")))
                        .unwrap_or(false)
                        || j.get("defineConstraints")
                            .and_then(|v| v.as_array())
                            .map(|a| a.iter().any(|x| x.as_str() == Some("UNITY_INCLUDE_TESTS")))
                            .unwrap_or(false);
                    let editor_only = j
                        .get("includePlatforms")
                        .and_then(|v| v.as_array())
                        .map(|a| a.len() == 1 && a[0].as_str() == Some("Editor"))
                        .unwrap_or(false);
                    if !is_test && !editor_only {
                        out.push(aname);
                    }
                }
            }
            return;
        }
    }
    for e in entries {
        let name = e.file_name().to_string_lossy().into_owned();
        if name.starts_with('.') || matches!(name.as_str(), "UnityLab" | "LabCode.PsdUiBridge" | "__BridgeSelfTest") {
            continue;
        }
        if e.file_type().map(|t| t.is_dir()).unwrap_or(false) {
            find_runtime_asmdefs(&e.path(), out, all_names);
        }
    }
}

pub fn init_tests(project: &Path, play: bool, game_asmdef: Option<&str>) -> Result<(JsonValue, Vec<String>), String> {
    let mut created: Vec<String> = Vec::new();
    let mut notes: Vec<String> = Vec::new();

    // 1. Ensure com.unity.test-framework in Packages/manifest.json
    let manifest_path = project.join("Packages").join("manifest.json");
    if manifest_path.is_file() {
        if let Ok(raw) = fs::read_to_string(&manifest_path) {
            let clean = raw.trim_start_matches('\u{FEFF}');
            if let Ok(mut mj) = parse_json(clean) {
                let has_tf = mj
                    .get("dependencies")
                    .and_then(|d| d.get("com.unity.test-framework"))
                    .is_some();
                if !has_tf {
                    let ver = fs::read_to_string(project.join("ProjectSettings").join("ProjectVersion.txt"))
                        .ok()
                        .and_then(|t| {
                            t.lines()
                                .find_map(|l| l.strip_prefix("m_EditorVersion:").map(|v| v.trim().to_string()))
                        })
                        .map(|v| if v.starts_with("6000.") { "1.6.0" } else { "1.3.9" })
                        .unwrap_or("1.6.0");
                    if let Some(deps) = mj.get_mut("dependencies") {
                        deps.set("com.unity.test-framework", JsonValue::Str(ver.into()));
                    } else {
                        mj.set(
                            "dependencies",
                            JsonValue::obj(vec![("com.unity.test-framework", JsonValue::Str(ver.into()))]),
                        );
                    }
                    let _ = fs::write(&manifest_path, format!("{}\n", mj.to_pretty_string()));
                    notes.push(format!("added com.unity.test-framework {ver} to Packages/manifest.json"));
                }
            }
        }
    }

    let mut runtime_asms = Vec::new();
    let mut all_names = BTreeSet::new();
    find_runtime_asmdefs(&project.join("Assets"), &mut runtime_asms, &mut all_names);

    // 2. Optional --game-asmdef <dir>
    if let Some(gd) = game_asmdef {
        let clean = gd.trim().replace('\\', "/");
        let clean = clean.trim_matches('/');
        let rel = if clean == "Assets" || clean.starts_with("Assets/") {
            clean.to_string()
        } else {
            format!("Assets/{clean}")
        };
        if rel.to_ascii_lowercase().starts_with("assets/unitylab") {
            return Err(format!("Cannot place a game .asmdef inside bridge folder {rel}"));
        }
        let abs_dir = project.join(&rel);
        fs::create_dir_all(&abs_dir).map_err(|e| e.to_string())?;
        let base_name = sanitize_asm_name(
            abs_dir.file_name().and_then(|n| n.to_str()).unwrap_or("Game"),
            "Game",
        );
        let asm_file = abs_dir.join(format!("{base_name}.asmdef"));
        if !asm_file.is_file() {
            let asm_json = JsonValue::obj(vec![
                ("name", JsonValue::Str(base_name.clone())),
                ("rootNamespace", JsonValue::Str(String::new())),
                ("references", JsonValue::Array(Vec::new())),
                ("autoReferenced", JsonValue::Bool(true)),
            ]);
            fs::write(&asm_file, format!("{}\n", asm_json.to_pretty_string()))
                .map_err(|e| e.to_string())?;
            created.push(format!("{rel}/{base_name}.asmdef"));
            runtime_asms.push(base_name);
        }
    }

    // 3. Create Assets/Tests/EditMode (and PlayMode if requested)
    let create_suite = |dir_rel: &str, asm_name: &str, editor_only: bool, created: &mut Vec<String>| -> Result<(), String> {
        let abs = project.join(dir_rel);
        fs::create_dir_all(&abs).map_err(|e| e.to_string())?;
        let asm_path = abs.join(format!("{asm_name}.asmdef"));
        if !asm_path.is_file() {
            let mut refs_arr = vec![
                JsonValue::Str("UnityEngine.TestRunner".into()),
                JsonValue::Str("UnityEditor.TestRunner".into()),
            ];
            for r in &runtime_asms {
                refs_arr.push(JsonValue::Str(r.clone()));
            }
            let inc_platforms = if editor_only {
                vec![JsonValue::Str("Editor".into())]
            } else {
                Vec::new()
            };
            let asm_j = JsonValue::obj(vec![
                ("name", JsonValue::Str(asm_name.into())),
                ("references", JsonValue::Array(refs_arr)),
                ("includePlatforms", JsonValue::Array(inc_platforms)),
                ("excludePlatforms", JsonValue::Array(Vec::new())),
                ("allowUnsafeCode", JsonValue::Bool(false)),
                ("overrideReferences", JsonValue::Bool(true)),
                (
                    "precompiledReferences",
                    JsonValue::Array(vec![JsonValue::Str("nunit.framework.dll".into())]),
                ),
                ("autoReferenced", JsonValue::Bool(false)),
                (
                    "defineConstraints",
                    JsonValue::Array(vec![JsonValue::Str("UNITY_INCLUDE_TESTS".into())]),
                ),
            ]);
            fs::write(&asm_path, format!("{}\n", asm_j.to_pretty_string()))
                .map_err(|e| e.to_string())?;
            created.push(format!("{dir_rel}/{asm_name}.asmdef"));
        }
        let sample_cs = abs.join(if editor_only {
            "SanityEditTests.cs"
        } else {
            "SanityPlayTests.cs"
        });
        if !sample_cs.is_file() {
            let code = if editor_only {
                "using NUnit.Framework;\n\npublic class SanityEditTests\n{\n    [Test]\n    public void TestRunnerWorks()\n    {\n        Assert.Pass();\n    }\n}\n"
            } else {
                "using System.Collections;\nusing NUnit.Framework;\nusing UnityEngine.TestTools;\n\npublic class SanityPlayTests\n{\n    [UnityTest]\n    public IEnumerator PlayModeRunnerWorks()\n    {\n        yield return null;\n        Assert.Pass();\n    }\n}\n"
            };
            fs::write(&sample_cs, code).map_err(|e| e.to_string())?;
            created.push(format!(
                "{dir_rel}/{}",
                sample_cs.file_name().unwrap().to_string_lossy()
            ));
        }
        Ok(())
    };

    create_suite("Assets/Tests/EditMode", "Tests.EditMode", true, &mut created)?;
    if play {
        create_suite("Assets/Tests/PlayMode", "Tests.PlayMode", false, &mut created)?;
    }

    let mut summary = vec![if created.is_empty() {
        "Unity Test Framework already initialized".to_string()
    } else {
        format!("initialized Unity Test Framework ({} created)", plural(created.len() as i64, "file"))
    }];
    for f in &created {
        summary.push(format!("  + {f}"));
    }
    for n in &notes {
        summary.push(format!("  {n}"));
    }
    let j = JsonValue::obj(vec![
        ("ok", JsonValue::Bool(true)),
        ("init", JsonValue::Bool(true)),
        ("created", JsonValue::Array(created.into_iter().map(JsonValue::Str).collect())),
        ("text", JsonValue::Str(summary.join("\n"))),
    ]);
    Ok((j, summary))
}

pub fn cmd_test(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    if has_active_shared_coordination(&project, home) {
        return NativeOutcome::Fallback;
    }
    if parsed.has_bool("init") {
        let play = parsed.has_bool("play") || parsed.get_str("mode") == Some("play");
        match init_tests(&project, play, parsed.get_str("game-asmdef")) {
            Ok((j, lines)) => {
                if parsed.has_bool("raw") {
                    print_json_pretty(&j);
                } else {
                    for (idx, l) in lines.iter().enumerate() {
                        if idx == 0 {
                            println!("✔ {l}");
                        } else {
                            println!("{l}");
                        }
                    }
                }
                return NativeOutcome::Handled(0);
            }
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
        }
    }

    let opts = TestOpts {
        mode: parsed.get_str("mode").unwrap_or("edit").to_string(),
        filter: parsed.get_str("filter").map(|s| s.to_string()),
        category: parsed.get_str("category").map(|s| s.to_string()),
        assembly: parsed.get_str("assembly").map(|s| s.to_string()),
        fresh: parsed.has_bool("fresh"),
        auto_compile: !parsed.has_bool("no-compile"),
        strict: parsed.has_bool("strict"),
        analyze: parsed.get_str("analyze").map(|s| s.to_string()),
        no_analyze: parsed.has_bool("no-analyze"),
        timeout_ms: parsed
            .get_str("timeout")
            .and_then(|s| s.parse::<u64>().ok())
            .unwrap_or(600)
            * 1000,
        start_timeout_ms: 120_000,
        auto_apply: false,
    };
    match run_tests(&project, root, &opts) {
        Ok(r) => {
            let ok = r.get_bool("ok") != Some(false) && r.get_i64("failed").unwrap_or(0) == 0;
            if parsed.has_bool("raw") {
                print_json_pretty(&r);
            } else {
                for (idx, l) in test_summary(&project, &r).iter().enumerate() {
                    if idx == 0 {
                        println!("{} {l}", if ok { "✔" } else { "✘" });
                    } else {
                        println!("{l}");
                    }
                }
            }
            NativeOutcome::Handled(if ok { 0 } else { 1 })
        }
        Err(_) => NativeOutcome::Fallback,
    }
}
