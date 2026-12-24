// Native Rust port of tools/usage.mjs — Library/UnityLab/usage.jsonl logging & reporting.

use std::collections::HashMap;
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};

use crate::bridge::data_dir;
use crate::json::{parse_json, JsonValue};
use crate::native_cmds::utc_iso_now;

const LOG_MAX_BYTES: u64 = 10 * 1024 * 1024;
const LOG_MAX_BACKUPS: usize = 3;

pub fn usage_file(project: &Path) -> PathBuf {
    data_dir(project).join("usage.jsonl")
}

fn rotate_log_sync(file: &Path) {
    let Ok(meta) = fs::metadata(file) else { return };
    if meta.len() < LOG_MAX_BYTES {
        return;
    }
    for i in (1..=LOG_MAX_BACKUPS).rev() {
        let dst = PathBuf::from(format!("{}.{i}", file.display()));
        let src = if i == 1 {
            file.to_path_buf()
        } else {
            PathBuf::from(format!("{}.{}", file.display(), i - 1))
        };
        if !src.exists() {
            continue;
        }
        let _ = fs::remove_file(&dst);
        let _ = fs::rename(&src, &dst);
    }
}

pub fn sanitize_usage_error(raw: &str) -> String {
    let text = raw.trim();
    if text.is_empty() {
        return String::new();
    }
    let clean = |line: &str| -> String {
        let mut s = line.trim();
        for pfx in ["✘", "✖"] {
            if let Some(r) = s.strip_prefix(pfx) {
                s = r.trim_start();
            }
        }
        if s.len() >= 6 && s[..6].eq_ignore_ascii_case("error:") {
            s = s[6..].trim_start();
        }
        if let Some(pos) = s.to_ascii_lowercase().find("ran:") {
            s = s[..pos].trim_end_matches(|c: char| c.is_whitespace() || c == ';');
        }
        let collapsed: Vec<&str> = s.split_whitespace().collect();
        collapsed.join(" ")
    };

    if text.starts_with('{') {
        if let Ok(obj) = parse_json(text) {
            let from_json = obj
                .get_str("error")
                .or_else(|| obj.get_str("message"))
                .or_else(|| {
                    obj.get("errors")
                        .and_then(|e| e.as_array())
                        .and_then(|a| a.first())
                        .and_then(|x| x.as_str())
                })
                .or_else(|| obj.get_str("stallReason"));
            if let Some(fj) = from_json {
                let first_line = fj.lines().find(|l| !l.trim().is_empty()).unwrap_or(fj);
                let picked = clean(first_line);
                if picked.chars().count() > 200 {
                    let p: String = picked.chars().take(197).collect();
                    return format!("{p}...");
                }
                return picked;
            }
        }
    }

    let first = text
        .lines()
        .map(|l| l.trim())
        .find(|l| {
            !l.is_empty()
                && !l.to_ascii_lowercase().starts_with("note:")
                && !l.to_ascii_lowercase().starts_with("log:")
                && !l.to_ascii_lowercase().starts_with("hint:")
        })
        .unwrap_or(text);
    let picked = clean(first);
    if picked.chars().count() > 200 {
        let p: String = picked.chars().take(197).collect();
        format!("{p}...")
    } else {
        picked
    }
}

pub fn log_usage(project: &Path, via: &str, cmd: &str, ms: u64, ok: bool, error: &str) {
    if cmd.is_empty()
        || !project
            .join("ProjectSettings")
            .join("ProjectVersion.txt")
            .is_file()
    {
        return;
    }
    let file = usage_file(project);
    if let Some(parent) = file.parent() {
        let _ = fs::create_dir_all(parent);
    }
    rotate_log_sync(&file);
    let mut row = JsonValue::obj(vec![
        ("at", JsonValue::Str(utc_iso_now())),
        ("via", JsonValue::Str(if via == "mcp" { "mcp" } else { "cli" }.into())),
        ("cmd", JsonValue::Str(cmd.to_string())),
        ("ms", JsonValue::Int(ms as i64)),
        ("ok", JsonValue::Bool(ok)),
    ]);
    if !ok {
        let err = sanitize_usage_error(error);
        if !err.is_empty() {
            row.set("error", JsonValue::Str(err));
        }
    }
    let line = format!("{}\n", row.to_compact_string());
    if let Ok(mut f) = OpenOptions::new().create(true).append(true).open(&file) {
        let _ = f.write_all(line.as_bytes());
    }
}

fn fmt_wait(ms: i64) -> String {
    if ms >= 1000 {
        format!("{:.2} s ({ms} ms)", (ms as f64) / 1000.0)
    } else {
        format!("{ms} ms")
    }
}

pub fn usage_report_all(project: &Path, reset: bool) -> (JsonValue, Vec<String>) {
    let file = usage_file(project);
    if reset {
        let _ = fs::remove_file(&file);
        for i in 1..=LOG_MAX_BACKUPS {
            let _ = fs::remove_file(format!("{}.{i}", file.display()));
        }
        let j = JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("reset", JsonValue::Bool(true)),
            ("file", JsonValue::Str(file.to_string_lossy().into_owned())),
        ]);
        return (j, vec!["✔ usage log cleared".to_string()]);
    }

    let Ok(raw) = fs::read_to_string(&file) else {
        let j = JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("file", JsonValue::Str(file.to_string_lossy().into_owned())),
            ("total", JsonValue::Int(0)),
            ("errors", JsonValue::Int(0)),
            ("errorRate", JsonValue::Int(0)),
            ("totalWaitMs", JsonValue::Int(0)),
            ("commands", JsonValue::Array(Vec::new())),
        ]);
        return (
            j,
            vec!["no usage entries yet (they are recorded automatically on CLI and MCP calls)".to_string()],
        );
    };

    struct CmdAcc {
        calls: i64,
        cli: i64,
        mcp: i64,
        errors: i64,
        wait_ms: i64,
        max_ms: i64,
    }
    let mut by_cmd: HashMap<String, CmdAcc> = HashMap::new();
    let mut total = 0i64;
    let mut cli_n = 0i64;
    let mut mcp_n = 0i64;
    let mut errors = 0i64;
    let mut total_wait = 0i64;
    let mut from: Option<String> = None;
    let mut longest: Option<(i64, String, String, Option<String>, bool)> = None;

    for line in raw.lines() {
        if line.trim().is_empty() {
            continue;
        }
        let Ok(r) = parse_json(line) else { continue };
        let Some(cmd) = r.get_str("cmd").map(|s| s.to_string()) else { continue };
        let ms = r.get_i64("ms").unwrap_or(0).max(0);
        let ok = r.get_bool("ok") != Some(false);
        let ch = if r.get_str("via") == Some("mcp") { "mcp" } else { "cli" };
        let at = r.get_str("at").map(|s| s.to_string());
        total += 1;
        if ch == "mcp" {
            mcp_n += 1;
        } else {
            cli_n += 1;
        }
        total_wait += ms;
        if from.is_none() {
            from = at.clone();
        }
        if longest.as_ref().map(|l| ms > l.0).unwrap_or(true) {
            longest = Some((ms, cmd.clone(), ch.to_string(), at, ok));
        }
        let acc = by_cmd.entry(cmd).or_insert(CmdAcc {
            calls: 0,
            cli: 0,
            mcp: 0,
            errors: 0,
            wait_ms: 0,
            max_ms: 0,
        });
        acc.calls += 1;
        if ch == "mcp" { acc.mcp += 1; } else { acc.cli += 1; }
        acc.wait_ms += ms;
        if ms > acc.max_ms { acc.max_ms = ms; }
        if !ok {
            errors += 1;
            acc.errors += 1;
        }
    }

    if total == 0 {
        let j = JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("file", JsonValue::Str(file.to_string_lossy().into_owned())),
            ("total", JsonValue::Int(0)),
            ("errors", JsonValue::Int(0)),
        ]);
        return (
            j,
            vec!["no usage entries yet (they are recorded automatically on CLI and MCP calls)".to_string()],
        );
    }

    let mut rows: Vec<(String, CmdAcc)> = by_cmd.into_iter().collect();
    rows.sort_by(|a, b| b.1.calls.cmp(&a.1.calls).then_with(|| b.1.wait_ms.cmp(&a.1.wait_ms)));

    let err_rate = ((1000.0 * (errors as f64) / (total as f64)).round()) / 10.0;
    let longest_txt = match &longest {
        Some((ms, cmd, via, at, ok)) => format!(
            "{} ({cmd} via {via}{}{})",
            fmt_wait(*ms),
            if *ok { "" } else { ", failed" },
            at.as_deref().map(|a| format!(" at {a}")).unwrap_or_default()
        ),
        None => "-".to_string(),
    };
    let mut lines = vec![
        format!(
            "usage since {}: {total} calls (cli {cli_n}, mcp {mcp_n}) · {errors} error{} ({err_rate}%) · total wait {} · longest {longest_txt}",
            from.as_deref().unwrap_or("?"),
            if errors == 1 { "" } else { "s" },
            fmt_wait(total_wait)
        ),
        "by command:".to_string(),
    ];
    let pad = rows.iter().map(|(c, _)| c.len()).max().unwrap_or(8).max(8);
    let mut cmds_json = Vec::with_capacity(rows.len());
    for (cmd, c) in &rows {
        let cr = ((1000.0 * (c.errors as f64) / (c.calls.max(1) as f64)).round()) / 10.0;
        let avg = (c.wait_ms as f64 / c.calls.max(1) as f64).round() as i64;
        lines.push(format!(
            "  {:>5} × {:<width$}  {} err ({cr}%) · wait {} · avg {avg} ms · max {} ms",
            c.calls,
            cmd,
            c.errors,
            fmt_wait(c.wait_ms),
            c.max_ms,
            width = pad
        ));
        cmds_json.push(JsonValue::obj(vec![
            ("cmd", JsonValue::Str(cmd.clone())),
            ("calls", JsonValue::Int(c.calls)),
            ("cli", JsonValue::Int(c.cli)),
            ("mcp", JsonValue::Int(c.mcp)),
            ("errors", JsonValue::Int(c.errors)),
            ("waitMs", JsonValue::Int(c.wait_ms)),
            ("maxMs", JsonValue::Int(c.max_ms)),
            ("avgMs", JsonValue::Int(avg)),
        ]));
    }
    let j = JsonValue::obj(vec![
        ("ok", JsonValue::Bool(true)),
        ("file", JsonValue::Str(file.to_string_lossy().into_owned())),
        ("total", JsonValue::Int(total)),
        (
            "via",
            JsonValue::obj(vec![
                ("cli", JsonValue::Int(cli_n)),
                ("mcp", JsonValue::Int(mcp_n)),
            ]),
        ),
        ("errors", JsonValue::Int(errors)),
        ("errorRate", JsonValue::Float(err_rate)),
        ("totalWaitMs", JsonValue::Int(total_wait)),
        ("commands", JsonValue::Array(cmds_json)),
    ]);
    (j, lines)
}
