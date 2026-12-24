// Native Rust port of tools/client/formatters.mjs — pure text summaries, stack demangling,
// codeContext source snippets, and shell-quote repair for AI agents.

use std::collections::HashMap;
use std::fs;
use std::path::Path;

use crate::json::JsonValue;

pub fn plural(n: i64, word: &str) -> String {
    if n == 1 {
        format!("{n} {word}")
    } else {
        format!("{n} {word}s")
    }
}

#[allow(dead_code)]
pub fn short(s: &str, max_chars: usize) -> String {
    let cnt = s.chars().count();
    if cnt > max_chars {
        let prefix: String = s.chars().take(max_chars).collect();
        format!("{prefix} … (+{} chars)", cnt - max_chars)
    } else {
        s.to_string()
    }
}

pub fn fmt_num(v: &JsonValue) -> String {
    match v {
        JsonValue::Int(i) => i.to_string(),
        JsonValue::Float(f) => {
            if f.fract() == 0.0 && f.abs() < 1e15 {
                format!("{}", *f as i64)
            } else {
                format!("{f}")
            }
        }
        JsonValue::Str(s) => s.clone(),
        _ => v.to_compact_string(),
    }
}

/// Full port of tools/client/formatters.mjs:demangle
pub fn demangle(text: &str) -> String {
    if !text.contains("__h") {
        return text.to_string();
    }
    let mut s = text.to_string();

    // 1. <__hr\d+_\d+_([A-Za-z_][\w`]*)> -> <$1>
    s = replace_hr_pattern(&s, "<__hr", ">", |name| format!("<{name}>"));
    // 2. __HotPatch\d+_\d+_([A-Za-z_][\w`]*) -> $1
    s = replace_hr_pattern(&s, "__HotPatch", "", |name| name.to_string());
    // 3. __hrb\d+_\d+ -> base-call
    s = replace_hrb(&s);
    // 4. .__hr\d+_\d+__ctor -> ..ctor[hot-patched]
    s = replace_hr_ctor(&s);
    // 5. __hr\d+_\d+_([A-Za-z_][\w`]*) -> $1[hot-patched]
    s = replace_hr_pattern(&s, "__hr", "", |name| format!("{name}[hot-patched]"));
    // 6. (Ns.Player @this,  or (Ns.Player this) -> (
    s = strip_this_param(&s);
    s
}

fn is_ident_start(b: u8) -> bool {
    b.is_ascii_alphabetic() || b == b'_'
}

fn is_ident_cont(b: u8) -> bool {
    b.is_ascii_alphanumeric() || b == b'_' || b == b'`'
}

fn replace_hr_pattern(
    input: &str,
    prefix: &str,
    suffix: &str,
    render: impl Fn(&str) -> String,
) -> String {
    let mut out = String::with_capacity(input.len());
    let bytes = input.as_bytes();
    let mut i = 0usize;
    while i < bytes.len() {
        if input[i..].starts_with(prefix) {
            let word_boundary_ok =
                prefix.starts_with('<') || i == 0 || !is_ident_cont(bytes[i - 1]);
            if word_boundary_ok {
                let mut p = i + prefix.len();
                let d1 = p;
                while p < bytes.len() && bytes[p].is_ascii_digit() {
                    p += 1;
                }
                if p > d1 && p < bytes.len() && bytes[p] == b'_' {
                    p += 1;
                    let d2 = p;
                    while p < bytes.len() && bytes[p].is_ascii_digit() {
                        p += 1;
                    }
                    if p > d2 && p < bytes.len() && bytes[p] == b'_' {
                        p += 1;
                        let n0 = p;
                        if p < bytes.len() && is_ident_start(bytes[p]) {
                            p += 1;
                            while p < bytes.len() && is_ident_cont(bytes[p]) {
                                p += 1;
                            }
                            if suffix.is_empty() || input[p..].starts_with(suffix) {
                                out.push_str(&render(&input[n0..p]));
                                i = p + suffix.len();
                                continue;
                            }
                        }
                    }
                }
            }
        }
        let ch = input[i..].chars().next().unwrap();
        out.push(ch);
        i += ch.len_utf8();
    }
    out
}

fn replace_hrb(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    let bytes = input.as_bytes();
    let mut i = 0usize;
    while i < bytes.len() {
        if input[i..].starts_with("__hrb") && (i == 0 || !is_ident_cont(bytes[i - 1])) {
            let mut p = i + 5;
            let d1 = p;
            while p < bytes.len() && bytes[p].is_ascii_digit() {
                p += 1;
            }
            if p > d1 && p < bytes.len() && bytes[p] == b'_' {
                p += 1;
                let d2 = p;
                while p < bytes.len() && bytes[p].is_ascii_digit() {
                    p += 1;
                }
                if p > d2 && (p >= bytes.len() || !is_ident_cont(bytes[p])) {
                    out.push_str("base-call");
                    i = p;
                    continue;
                }
            }
        }
        let ch = input[i..].chars().next().unwrap();
        out.push(ch);
        i += ch.len_utf8();
    }
    out
}

fn replace_hr_ctor(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    let bytes = input.as_bytes();
    let mut i = 0usize;
    while i < bytes.len() {
        if input[i..].starts_with(".__hr") {
            let mut p = i + 5;
            let d1 = p;
            while p < bytes.len() && bytes[p].is_ascii_digit() {
                p += 1;
            }
            if p > d1 && p < bytes.len() && bytes[p] == b'_' {
                p += 1;
                let d2 = p;
                while p < bytes.len() && bytes[p].is_ascii_digit() {
                    p += 1;
                }
                if p > d2 && input[p..].starts_with("__ctor") {
                    let end = p + "__ctor".len();
                    if end >= bytes.len() || !is_ident_cont(bytes[end]) {
                        out.push_str("..ctor[hot-patched]");
                        i = end;
                        continue;
                    }
                }
            }
        }
        let ch = input[i..].chars().next().unwrap();
        out.push(ch);
        i += ch.len_utf8();
    }
    out
}

fn strip_this_param(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    let bytes = input.as_bytes();
    let mut i = 0usize;
    while i < bytes.len() {
        if bytes[i] == b'(' {
            let mut p = i + 1;
            let t0 = p;
            while p < bytes.len()
                && (bytes[p].is_ascii_alphanumeric() || matches!(bytes[p], b'_' | b'.' | b'+'))
            {
                p += 1;
            }
            if p > t0 && p < bytes.len() && bytes[p] == b' ' {
                let after = &input[p + 1..];
                let consumed = if let Some(r) = after.strip_prefix("@this") {
                    Some(5 + if r.starts_with(", ") { 2 } else { 0 })
                } else if let Some(r) = after.strip_prefix("this") {
                    Some(4 + if r.starts_with(", ") { 2 } else { 0 })
                } else {
                    None
                };
                if let Some(c) = consumed {
                    out.push('(');
                    i = p + 1 + c;
                    continue;
                }
            }
        }
        let ch = input[i..].chars().next().unwrap();
        out.push(ch);
        i += ch.len_utf8();
    }
    out
}

fn extract_cs_loc(text: &str) -> Option<(String, usize, usize)> {
    // 1. file.cs(line,col)
    if let Some(pos) = text.find(".cs(") {
        let rest = &text[pos + 4..];
        if let Some(close) = rest.find(')') {
            let inner = &rest[..close];
            if let Some((ls, cs)) = inner.split_once(',') {
                if let (Ok(line), Ok(col)) = (ls.trim().parse::<usize>(), cs.trim().parse::<usize>()) {
                    let prefix = &text[..pos + 3];
                    let start = prefix
                        .rfind(|c: char| c.is_whitespace() || c == '"' || c == '\'')
                        .map(|x| x + 1)
                        .unwrap_or(0);
                    return Some((prefix[start..].to_string(), line, col));
                }
            }
        }
    }
    // 2. "(at file.cs:line)" or "in file.cs:line"
    for marker in ["(at ", "in "] {
        if let Some(mpos) = text.find(marker) {
            let after = &text[mpos + marker.len()..];
            if let Some(cs_pos) = after.find(".cs:") {
                let file_part = &after[..cs_pos + 3];
                let num_rest = &after[cs_pos + 4..];
                let digits_len = num_rest
                    .bytes()
                    .take_while(|b| b.is_ascii_digit())
                    .count();
                if digits_len > 0 {
                    if let Ok(line) = num_rest[..digits_len].parse::<usize>() {
                        return Some((file_part.to_string(), line, 0));
                    }
                }
            }
        }
    }
    None
}

/// Port of tools/client/formatters.mjs:codeContext
pub fn code_context(project: &Path, text: &str, radius: usize) -> Vec<String> {
    let Some((raw_file, at, col)) = extract_cs_loc(text) else {
        return Vec::new();
    };
    if at == 0 {
        return Vec::new();
    }
    let file_path = if Path::new(&raw_file).is_absolute() {
        Path::new(&raw_file).to_path_buf()
    } else {
        project.join(&raw_file)
    };
    let proj_real = fs::canonicalize(project)
        .unwrap_or_else(|_| project.to_path_buf())
        .to_string_lossy()
        .to_ascii_lowercase();
    let file_real = match fs::canonicalize(&file_path) {
        Ok(p) => p.to_string_lossy().to_ascii_lowercase(),
        Err(_) => return Vec::new(),
    };
    if file_real != proj_real && !file_real.starts_with(&format!("{proj_real}\\")) {
        return Vec::new();
    }
    let Ok(content) = fs::read_to_string(&file_path) else {
        return Vec::new();
    };
    let lines: Vec<&str> = content.lines().collect();
    if at > lines.len() {
        return Vec::new();
    }
    let lo = at.saturating_sub(radius).max(1);
    let hi = (at + radius).min(lines.len());
    let mut out = Vec::new();

    // Look upward for enclosing method/class declaration
    let search_lo = at.saturating_sub(60).max(1);
    for k in (search_lo..lo).rev() {
        let ln = lines[k - 1];
        let trimmed = ln.trim_start();
        let has_mod = [
            "public ",
            "private ",
            "protected ",
            "internal ",
            "static ",
            "virtual ",
            "override ",
            "async ",
            "sealed ",
            "abstract ",
            "partial ",
        ]
        .iter()
        .any(|m| trimmed.starts_with(m));
        if has_mod
            && (ln.contains('(') || ln.contains("class ") || ln.contains("struct "))
            && !ln.trim_end().ends_with(';')
        {
            let exp: String = ln.replace('\t', "    ").chars().take(160).collect();
            out.push(format!("      {k:>4} : {exp}"));
            break;
        }
    }

    for n in lo..=hi {
        let raw_line = lines[n - 1];
        let exp: String = raw_line.replace('\t', "    ").chars().take(160).collect();
        let mark = if n == at { '>' } else { '|' };
        out.push(format!("      {n:>4} {mark} {exp}"));
        if n == at && col > 0 && col <= raw_line.len() + 1 {
            let prefix = raw_line[..col - 1].replace('\t', "    ");
            if prefix.len() < 156 {
                out.push(format!("             {}^", " ".repeat(prefix.len())));
            }
        }
    }
    out
}

pub fn readable_stack(project: &Path, stack: &str) -> String {
    if stack.is_empty() {
        return String::new();
    }
    let dm = demangle(stack);
    let mut lines: Vec<String> = dm.lines().map(|l| l.to_string()).collect();
    let first = lines
        .iter()
        .position(|l| !code_context(project, l, 0).is_empty());
    if let Some(idx) = first {
        let ctx = code_context(project, &lines[idx], 1);
        for (off, c) in ctx.into_iter().enumerate() {
            lines.insert(idx + 1 + off, c);
        }
    }
    lines.join("\n")
}

/// Port of tools/client/formatters.mjs:emptyLogsNote
pub fn empty_logs_note(r: &JsonValue, body: &JsonValue) -> String {
    let total = r.get_i64("total").unwrap_or(0);
    if total > 0 {
        let mut parts = Vec::new();
        if let Some(sv) = body.get("since") {
            if let Some(n) = sv.as_i64() {
                if n >= 0 {
                    parts.push(format!("since={n}"));
                }
            } else if let Some(s) = sv.as_str() {
                if s.parse::<f64>().map(|x| x >= 0.0).unwrap_or(false) {
                    parts.push(format!("since={s}"));
                }
            }
        }
        if let Some(types) = body.get_str("types") {
            if !types.is_empty() && types != "error,warning,log" {
                parts.push(format!("types={types}"));
            }
        }
        if let Some(flt) = body.get_str("filter").filter(|s| !s.is_empty()) {
            parts.push(format!("filter=\"{flt}\""));
        }
        let detail = if parts.is_empty() {
            String::new()
        } else {
            format!(" ({})", parts.join(", "))
        };
        format!("{total} entries exist in Console, but none matched{detail}")
    } else {
        "0 entries (Console is empty)".to_string()
    }
}

pub fn ui_line(x: &JsonValue) -> String {
    let id = x.get_str("id").unwrap_or("");
    let role = x.get_str("role").unwrap_or("");
    let text = x
        .get_str("text")
        .filter(|s| !s.is_empty())
        .map(|s| format!(" \"{s}\""))
        .unwrap_or_default();
    let rect = x
        .get("rect")
        .and_then(|v| v.as_array())
        .map(|a| {
            let g = |i: usize| a.get(i).map(fmt_num).unwrap_or_else(|| "0".to_string());
            format!("@{},{} {}x{}", g(0), g(1), g(2), g(3))
        })
        .unwrap_or_default();
    let path = x.get_str("path").unwrap_or("");
    let backend = if x.get_str("backend") == Some("uitoolkit") {
        " [UI Toolkit]"
    } else {
        ""
    };
    let off = if x.get_bool("off") == Some(true) {
        " (hidden)"
    } else {
        ""
    };
    let offscreen = if x.get_bool("offscreen") == Some(true) {
        " (OFFSCREEN)"
    } else {
        ""
    };
    let not_click = if x.get_bool("interactable") == Some(false) && role != "text" {
        " (not clickable)"
    } else {
        ""
    };
    let covered = x
        .get_str("covered")
        .filter(|s| !s.is_empty())
        .map(|c| format!(" (COVERED by {c})"))
        .unwrap_or_default();
    format!("#{id} {role}{text} {rect} {path}{backend}{off}{offscreen}{not_click}{covered}")
}

pub fn ui_summary(r: &JsonValue, changes_only: bool, max: usize) -> Vec<String> {
    if r.get_bool("ok") == Some(false) {
        return vec![format!("✘ {}", r.get_str("error").unwrap_or("ui failed"))];
    }
    let items = r.get("items").and_then(|v| v.as_array()).unwrap_or(&[]);
    let screen = r.get_str("screen").unwrap_or("?");
    let playing_note = if r.get_bool("playing") == Some(true) {
        ""
    } else {
        " (not in Play: layout of the saved scene)"
    };
    let trunc_note = if r.get_bool("truncated") == Some(true) {
        " (truncated: pass root / max)"
    } else {
        ""
    };
    let mut lines = vec![format!(
        "screen {screen} · {} UI element(s){playing_note}{trunc_note} · tap one with input tap {{at: \"#id\"}}",
        items.len()
    )];
    if let Some(d) = r.get("diff") {
        let added = d.get("added").and_then(|v| v.as_array()).unwrap_or(&[]);
        let removed = d.get("removed").and_then(|v| v.as_array()).unwrap_or(&[]);
        let changed = d.get("changed").and_then(|v| v.as_array()).unwrap_or(&[]);
        let n = added.len() + removed.len() + changed.len();
        if n > 0 {
            lines.push(format!(
                "changed since the previous ui call: {} added, {} removed, {} changed",
                added.len(),
                removed.len(),
                changed.len()
            ));
        } else {
            lines.push("no change since the previous ui call".to_string());
        }
        for x in added.iter().take(30) {
            lines.push(format!("  + {}", ui_line(x)));
        }
        for x in removed.iter().take(30) {
            let id = x.get_str("id").unwrap_or("");
            let role = x.get_str("role").unwrap_or("");
            let txt = x
                .get_str("text")
                .filter(|s| !s.is_empty())
                .map(|s| format!(" \"{s}\""))
                .unwrap_or_default();
            let path = x.get_str("path").unwrap_or("");
            lines.push(format!("  - #{id} {role}{txt} {path}"));
        }
        for x in changed.iter().take(30) {
            let id = x.get_str("id").unwrap_or("");
            let path = x.get_str("path").unwrap_or("");
            let what: Vec<&str> = x
                .get("what")
                .and_then(|v| v.as_array())
                .map(|a| a.iter().filter_map(|s| s.as_str()).collect())
                .unwrap_or_default();
            lines.push(format!("  ~ #{id} {path}: {}", what.join(", ")));
        }
        if changes_only {
            return lines;
        }
    }
    for x in items.iter().take(max) {
        lines.push(ui_line(x));
    }
    if items.len() > max {
        lines.push(format!("  … +{} more", items.len() - max));
    }
    lines
}

pub fn input_summary(r: &JsonValue) -> Vec<String> {
    if r.get_bool("ok") == Some(false) {
        return vec![format!("✘ {}", r.get_str("error").unwrap_or("input failed"))];
    }
    let action = r.get_str("action").unwrap_or("");
    if matches!(action, "type" | "inputaction" | "gamepad") {
        let txt = r
            .get_str("text")
            .map(|s| s.to_string())
            .unwrap_or_else(|| format!("{action}: ok"));
        return vec![txt];
    }
    if r.get_str("kind") == Some("fake") {
        let txt = r.get_str("text").unwrap_or("");
        let redir = r
            .get("redirected")
            .and_then(|v| v.as_array())
            .filter(|a| !a.is_empty())
            .map(|a| {
                let s: Vec<&str> = a.iter().filter_map(|x| x.as_str()).collect();
                format!(" · faking {}", s.join(", "))
            })
            .unwrap_or_default();
        let sa = r
            .get_str("safeArea")
            .filter(|s| !s.is_empty())
            .map(|s| format!(" · safe area {s}"))
            .unwrap_or_default();
        return vec![format!("{action}: {txt}{redir}{sa}")];
    }
    let xy = |v: Option<&JsonValue>| -> String {
        match v.and_then(|a| a.as_array()) {
            Some(p) if p.len() >= 2 => {
                let x = p[0].as_f64().unwrap_or(0.0).round() as i64;
                let y = p[1].as_f64().unwrap_or(0.0).round() as i64;
                format!("({x}, {y})")
            }
            _ => String::new(),
        }
    };
    let from = r.get("from");
    let to = r.get("to");
    let moved = match (
        from.and_then(|v| v.as_array()),
        to.and_then(|v| v.as_array()),
    ) {
        (Some(f), Some(t)) if f.len() >= 2 && t.len() >= 2 => {
            f[0].as_f64() != t[0].as_f64() || f[1].as_f64() != t[1].as_f64()
        }
        _ => false,
    };
    let frames = r.get_i64("frames").unwrap_or(0);
    let screen = r.get_str("screen").unwrap_or("");
    let hit_from = r.get_str("hitFrom").unwrap_or("");
    let hit_to = r
        .get_str("hitTo")
        .filter(|s| !s.is_empty())
        .map(|s| format!(" · end point: {s}"))
        .unwrap_or_default();
    vec![
        format!(
            "{action} {}{} · {} · screen {screen}",
            xy(from),
            if moved {
                format!(" -> {}", xy(to))
            } else {
                String::new()
            },
            plural(frames, "frame")
        ),
        format!("  under start point: {hit_from}{hit_to}"),
    ]
}

pub fn time_summary(r: &JsonValue) -> Vec<String> {
    if r.get_bool("ok") == Some(false) {
        return vec![format!("✘ {}", r.get_str("error").unwrap_or("time failed"))];
    }
    let frame = r
        .get_i64("frameAfter")
        .or_else(|| r.get_i64("frame"))
        .unwrap_or(0);
    let paused = if r.get_bool("paused").unwrap_or(false) {
        "paused"
    } else {
        "running"
    };
    let ts = r.get("timeScale").map(fmt_num).unwrap_or_else(|| "1".to_string());
    let gt = r
        .get_f64("gameTime")
        .map(|t| {
            let v = (t * 100.0).round() / 100.0;
            if v.fract() == 0.0 {
                format!(" · game time {} s", v as i64)
            } else {
                format!(" · game time {v} s")
            }
        })
        .unwrap_or_default();
    let fixed_note = match r.get_i64("fixedFps") {
        Some(fps) if fps > 0 => {
            if r.get_bool("held").unwrap_or(false) {
                format!(" · fixed {fps} fps · held: the game stands still between commands and advances exactly the frames asked (scenario wait {{seconds | frames}}, input steps; time {{advance: n}}); hold: false lets it run")
            } else {
                format!(" · fixed {fps} fps (every frame is 1/{fps} s; NOT held: the game keeps running between commands, faster than real time when headless; time {{fixed, hold: true}} to step exactly)")
            }
        }
        _ => String::new(),
    };
    vec![format!("frame {frame} · {paused} · timeScale {ts}{gt}{fixed_note}")]
}

pub fn profile_summary(r: &JsonValue) -> Vec<String> {
    if r.get_bool("ok") == Some(false) {
        return vec![format!("✘ {}", r.get_str("error").unwrap_or("profile failed"))];
    }
    let frames = r.get_i64("frames").unwrap_or(0);
    let head = if let Some(f) = r.get("frameMs") {
        let src = r.get_str("frameSource").filter(|s| !s.is_empty());
        let label = if src.is_some() { "frame" } else { "main thread" };
        let src_note = src.map(|s| format!(" ({s})")).unwrap_or_default();
        format!(
            "{frames} frames · {label} {} ms avg, p50 {}, p95 {}, max {}{src_note}",
            f.get("avg").map(fmt_num).unwrap_or_default(),
            f.get("p50").map(fmt_num).unwrap_or_default(),
            f.get("p95").map(fmt_num).unwrap_or_default(),
            f.get("max").map(fmt_num).unwrap_or_default(),
        )
    } else {
        format!("{frames} frames · (no frame timing)")
    };
    let mut lines = vec![head];
    if let Some(gc) = r.get("gcBytes") {
        let kb = (gc.get_f64("total").unwrap_or(0.0) / 1024.0).round() as i64;
        let per = gc.get("perFrame").map(fmt_num).unwrap_or_else(|| "0".into());
        let fwa = gc.get_i64("framesWithAlloc").unwrap_or(0);
        lines.push(format!(
            "  GC alloc {kb} KB total, {per} B/frame avg, {fwa}/{frames} frames allocate"
        ));
    }
    if let Some(mem) = r.get("memory") {
        lines.push(format!(
            "  memory: allocated {} MB, reserved {} MB, mono {}/{} MB",
            mem.get("totalAllocatedMB").map(fmt_num).unwrap_or_default(),
            mem.get("totalReservedMB").map(fmt_num).unwrap_or_default(),
            mem.get("monoUsedMB").map(fmt_num).unwrap_or_default(),
            mem.get("monoHeapMB").map(fmt_num).unwrap_or_default(),
        ));
    }
    if let Some(ren) = r.get("render").and_then(|v| v.as_object()) {
        let items: Vec<String> = ren.iter().map(|(k, v)| format!("{k} {}", fmt_num(v))).collect();
        lines.push(format!("  render: {} (avg per frame)", items.join(", ")));
    }
    if let Some(top) = r.get("top").and_then(|v| v.as_array()).filter(|a| !a.is_empty()) {
        let parts: Vec<String> = top
            .iter()
            .map(|t| {
                format!(
                    "{} {} ms ({})",
                    t.get_str("name").unwrap_or(""),
                    t.get("msPerFrame").map(fmt_num).unwrap_or_default(),
                    t.get_str("share").unwrap_or("")
                )
            })
            .collect();
        lines.push(format!("  top: {}", parts.join(" · ")));
    }
    if let Some(worst) = r.get("worst").and_then(|v| v.as_array()).filter(|a| !a.is_empty()) {
        let parts: Vec<String> = worst.iter().map(fmt_num).collect();
        lines.push(format!("  worst: {}", parts.join(" · ")));
    }
    lines
}

pub fn asset_lines(a: Option<&JsonValue>, indent: &str) -> Vec<String> {
    let Some(a) = a else { return Vec::new() };
    if a.get_bool("ok") == Some(false) {
        let err = a.get_str("error").unwrap_or("assetsync failed");
        return vec![format!("{indent}assets: {err} (this bridge may be too old: sync)")];
    }
    let mut out = Vec::new();
    if let Some(imp) = a.get("imported").and_then(|v| v.as_array()).filter(|x| !x.is_empty()) {
        let shown: Vec<&str> = imp.iter().take(6).filter_map(|v| v.as_str()).collect();
        let more = if imp.len() > 6 { " …" } else { "" };
        out.push(format!(
            "{indent}assets: imported {}: {}{more}",
            plural(imp.len() as i64, "changed file"),
            shown.join(", ")
        ));
    }
    if let Some(rel) = a.get("reloadedScenes").and_then(|v| v.as_array()).filter(|x| !x.is_empty()) {
        let shown: Vec<&str> = rel.iter().take(6).filter_map(|v| v.as_str()).collect();
        let more = if rel.len() > 6 { " …" } else { "" };
        out.push(format!(
            "{indent}scenes: reloaded {}: {}{more}",
            plural(rel.len() as i64, "open scene"),
            shown.join(", ")
        ));
    }
    if let Some(prefabs) = a.get("prefabs").and_then(|v| v.as_array()) {
        for p in prefabs {
            let inst = p.get_i64("instances").unwrap_or(0);
            if inst <= 0 {
                continue;
            }
            let path = p.get_str("path").unwrap_or("");
            let added = p.get_i64("addedNodes").unwrap_or(0);
            let wired = p.get_i64("wiredFields").unwrap_or(0);
            let wired_str = if wired > 0 {
                format!(", wired {} to them", plural(wired, "empty field"))
            } else {
                String::new()
            };
            out.push(format!(
                "{indent}prefab {path}: {}, added {}{wired_str}; values changed on existing nodes are not copied to live objects",
                plural(inst, "live instance"),
                plural(added, "new node")
            ));
        }
    }
    if let Some(notes) = a.get("notes").and_then(|v| v.as_array()) {
        for n in notes {
            if let Some(s) = n.as_str() {
                out.push(format!("{indent}{s}"));
            }
        }
    }
    if let Some(stale) = a.get("stale").and_then(|v| v.as_array()) {
        for s in stale {
            let what = s.get_str("what").unwrap_or("");
            let why = s.get_str("why").unwrap_or("");
            let live = s.get_i64("live").unwrap_or(0);
            out.push(format!(
                "{indent}⚠ not hot-loaded: {what} ({why}; {}): re-enter Play to see it (scenario does this by itself; compile --restart-play)",
                plural(live, "live object")
            ));
        }
    }
    out
}

pub fn reload_summary(r: &JsonValue) -> Vec<String> {
    if r.get_bool("ok") == Some(false) {
        return vec![format!("✘ reload: {}", r.get_str("error").unwrap_or("failed"))];
    }
    let ms = r.get_i64("ms").unwrap_or(0);
    let has_imp = r
        .get("imported")
        .and_then(|v| v.as_array())
        .map(|a| !a.is_empty())
        .unwrap_or(false);
    let no_chg = if has_imp { "" } else { " · no changed asset files" };
    let scene_tag = r
        .get("reloadedScenes")
        .and_then(|v| v.as_array())
        .filter(|a| !a.is_empty())
        .map(|a| format!(" · {} reloaded", plural(a.len() as i64, "scene")))
        .unwrap_or_default();
    let spine = r.get("spine").filter(|v| !v.is_null()).map(|sp| {
        let n = sp.get_i64("skeletons").unwrap_or(0);
        format!(" · Spine: {} rebuilt", plural(n, "skeleton"))
    }).unwrap_or_default();
    let mut lines = vec![format!("✔ reload · {ms} ms{no_chg}{scene_tag}{spine}")];
    lines.extend(asset_lines(Some(r), "  "));
    lines
}

pub fn check_summary(r: &JsonValue) -> Vec<String> {
    if r.get_bool("ok") == Some(false) {
        return vec![format!(
            "✘ {}",
            r.get_str("error")
                .or_else(|| r.get_str("message"))
                .unwrap_or("check failed")
        )];
    }
    if let Some(t) = r.get_str("text").filter(|s| !s.trim().is_empty()) {
        return t.lines().map(|l| l.to_string()).collect();
    }
    vec![format!("0 wiring issues ({} ms)", r.get_i64("ms").unwrap_or(0))]
}

pub fn code_intel_summary(r: &JsonValue) -> Vec<String> {
    if r.get_bool("ok") == Some(false) {
        return vec![format!(
            "✘ {}",
            r.get_str("error").unwrap_or("code query failed")
        )];
    }
    let act = r.get_str("action").unwrap_or("");
    let ms = r
        .get_i64("ms")
        .or_else(|| r.get_i64("totalMs"))
        .unwrap_or(0);
    let mut lines = Vec::new();
    match act {
        "sym" => {
            lines.push(format!(
                "sym \"{}\" -> {} match(es) ({ms} ms)",
                r.get_str("query").unwrap_or(""),
                r.get_i64("count").unwrap_or(0)
            ));
            for s in r.get("symbols").and_then(|v| v.as_array()).unwrap_or(&[]) {
                let loc = s
                    .get("locations")
                    .and_then(|v| v.as_array())
                    .and_then(|a| a.first())
                    .map(|l| {
                        format!(
                            "{}:{}{}",
                            l.get_str("file").unwrap_or(""),
                            l.get_i64("line").unwrap_or(0),
                            if l.get_bool("generated") == Some(true) {
                                " [gen]"
                            } else {
                                ""
                            }
                        )
                    })
                    .unwrap_or_else(|| "?".to_string());
                let burst = if s.get_bool("isBurst") == Some(true) {
                    " [Burst]"
                } else {
                    ""
                };
                lines.push(format!(
                    "  [{}] {}  ({} @ {loc}){burst}",
                    s.get_str("kind").unwrap_or(""),
                    s.get_str("signature").unwrap_or(""),
                    s.get_str("assembly").unwrap_or("")
                ));
                if let Some(doc) = s.get_str("doc").filter(|x| !x.is_empty()) {
                    lines.push(format!("    doc: {doc}"));
                }
                let mut inh = Vec::new();
                if let Some(bt) = s.get_str("baseType").filter(|x| !x.is_empty()) {
                    inh.push(bt);
                }
                for iface in s.get("interfaces").and_then(|v| v.as_array()).unwrap_or(&[]) {
                    if let Some(ix) = iface.as_str() {
                        inh.push(ix);
                    }
                }
                if !inh.is_empty() {
                    lines.push(format!("    inherits: {}", inh.join(", ")));
                }
                if let Some(der) = s.get("derived").and_then(|v| v.as_array()).filter(|a| !a.is_empty()) {
                    let names: Vec<&str> = der.iter().take(8).filter_map(|d| d.get_str("name")).collect();
                    lines.push(format!("    derived ({}): {}", der.len(), names.join(", ")));
                }
                if let Some(ov) = s.get("overrides").and_then(|v| v.as_array()).filter(|a| !a.is_empty()) {
                    let names: Vec<&str> = ov.iter().take(8).filter_map(|d| d.get_str("name")).collect();
                    lines.push(format!("    overrides ({}): {}", ov.len(), names.join(", ")));
                }
            }
        }
        "xref" => {
            let sym_name = r
                .get("symbol")
                .and_then(|s| s.get_str("fullName"))
                .unwrap_or("");
            let yaml_users = r.get("yamlUsers").and_then(|v| v.as_array()).unwrap_or(&[]);
            let yaml_note = if !yaml_users.is_empty() {
                format!(", {} YAML asset(s)", yaml_users.len())
            } else {
                String::new()
            };
            lines.push(format!(
                "xref {sym_name} ({} C# ref(s){yaml_note}, {ms} ms)",
                r.get_i64("total").unwrap_or(0)
            ));
            for rf in r.get("references").and_then(|v| v.as_array()).unwrap_or(&[]).iter().take(40) {
                lines.push(format!(
                    "  [{}] {}:{} ({})  {}",
                    rf.get_str("kind").unwrap_or(""),
                    rf.get_str("file").unwrap_or(""),
                    rf.get_i64("line").unwrap_or(0),
                    rf.get_str("enclosing").unwrap_or(""),
                    rf.get_str("snippet").unwrap_or("")
                ));
            }
            for sc in r.get("stringCalls").and_then(|v| v.as_array()).unwrap_or(&[]) {
                lines.push(format!(
                    "  [string:{}] {}:{} ({})  {}",
                    sc.get_str("call").unwrap_or(""),
                    sc.get_str("file").unwrap_or(""),
                    sc.get_i64("line").unwrap_or(0),
                    sc.get_str("enclosing").unwrap_or(""),
                    sc.get_str("snippet").unwrap_or("")
                ));
            }
            if !yaml_users.is_empty() {
                let assets: Vec<&str> = yaml_users
                    .iter()
                    .take(10)
                    .filter_map(|u| u.get_str("asset"))
                    .collect();
                lines.push(format!(
                    "  Unity YAML users ({}): {}",
                    yaml_users.len(),
                    assets.join(", ")
                ));
            }
        }
        "map" | "unitymap" => {
            let mb = r.get("monoBehaviours").and_then(|v| v.as_array()).unwrap_or(&[]);
            let so = r.get("scriptableObjects").and_then(|v| v.as_array()).unwrap_or(&[]);
            let ed = r.get("editors").and_then(|v| v.as_array()).unwrap_or(&[]);
            let ih = r.get("initHooks").and_then(|v| v.as_array()).unwrap_or(&[]);
            let bt = r.get("burstTypes").and_then(|v| v.as_array()).unwrap_or(&[]);
            let mut head = format!("unitymap: {} MonoBehaviour, {} ScriptableObject", mb.len(), so.len());
            if !ed.is_empty() {
                head.push_str(&format!(", {} Editor", ed.len()));
            }
            if !bt.is_empty() {
                head.push_str(&format!(", {} Burst/Job", bt.len()));
            }
            if !ih.is_empty() {
                head.push_str(&format!(", {} InitHook", ih.len()));
            }
            head.push_str(&format!(" ({ms} ms)"));
            lines.push(head);
            for t in mb.iter().take(30) {
                let msgs = t
                    .get("messages")
                    .and_then(|v| v.as_array())
                    .filter(|a| !a.is_empty())
                    .map(|a| {
                        let s: Vec<&str> = a.iter().filter_map(|x| x.as_str()).collect();
                        format!(" [{}]", s.join(", "))
                    })
                    .unwrap_or_default();
                let ord = t
                    .get_i64("executionOrder")
                    .map(|o| format!(" order={o}"))
                    .unwrap_or_default();
                lines.push(format!(
                    "  MB {}{ord}{msgs}  ({}:{})",
                    t.get_str("fullName").unwrap_or(""),
                    t.get_str("file").unwrap_or(""),
                    t.get_i64("line").unwrap_or(0)
                ));
            }
            for t in so.iter().take(15) {
                lines.push(format!(
                    "  SO {}  ({}:{})",
                    t.get_str("fullName").unwrap_or(""),
                    t.get_str("file").unwrap_or(""),
                    t.get_i64("line").unwrap_or(0)
                ));
            }
            for b in bt.iter().take(15) {
                let meths: Vec<&str> = b
                    .get("methods")
                    .and_then(|v| v.as_array())
                    .map(|a| a.iter().filter_map(|x| x.as_str()).collect())
                    .unwrap_or_default();
                lines.push(format!(
                    "  Burst {} ({})  ({}:{})",
                    b.get_str("name").unwrap_or(""),
                    meths.join(", "),
                    b.get_str("file").unwrap_or(""),
                    b.get_i64("line").unwrap_or(0)
                ));
            }
            for h in ih.iter().take(10) {
                lines.push(format!(
                    "  Init [{}] {}.{}  ({}:{})",
                    h.get_str("attr").unwrap_or(""),
                    h.get_str("type").unwrap_or(""),
                    h.get_str("method").unwrap_or(""),
                    h.get_str("file").unwrap_or(""),
                    h.get_i64("line").unwrap_or(0)
                ));
            }
        }
        "impact" => {
            if let Some(sym) = r.get_str("symbol").filter(|s| !s.is_empty()) {
                lines.push(format!(
                    "impact {sym} [{}] -> {} ({ms} ms)",
                    r.get_str("kind").unwrap_or(""),
                    r.get_str("hotPatchPrediction").unwrap_or("")
                ));
                lines.push(format!(
                    "  reason: {}",
                    r.get_str("hotPatchReason").unwrap_or("")
                ));
                for rk in r.get("risks").and_then(|v| v.as_array()).unwrap_or(&[]) {
                    if let Some(s) = rk.as_str() {
                        lines.push(format!("  risk: {s}"));
                    }
                }
                if let Some(xt) = r.get("xref").and_then(|x| x.get_i64("total")) {
                    let yu = r.get("yamlUsers").and_then(|v| v.as_array()).map(|a| a.len()).unwrap_or(0);
                    let yn = if yu > 0 { format!(" · YAML users: {yu}") } else { String::new() };
                    lines.push(format!("  C# references: {xt}{yn}"));
                }
            } else {
                let cf = r.get("changedFiles").and_then(|v| v.as_array()).unwrap_or(&[]);
                lines.push(format!("impact: {} modified file(s) ({ms} ms)", cf.len()));
                for f in cf {
                    lines.push(format!(
                        "  {} ({}): {}",
                        f.get_str("file").unwrap_or(""),
                        f.get_str("assembly").unwrap_or(""),
                        f.get_str("hotPatchPrediction").unwrap_or("")
                    ));
                }
            }
        }
        "audit" => {
            let to = if r.get_bool("timedOut") == Some(true) {
                " [timed out]"
            } else {
                ""
            };
            lines.push(format!(
                "audit ({}): {} finding(s){to} ({ms} ms)",
                r.get_str("mode").unwrap_or("perf"),
                r.get_i64("count").unwrap_or(0)
            ));
            for f in r.get("findings").and_then(|v| v.as_array()).unwrap_or(&[]).iter().take(50) {
                lines.push(format!(
                    "  [{}/{}] {}:{}  {}",
                    f.get_str("id").unwrap_or(""),
                    f.get_str("group").unwrap_or(""),
                    f.get_str("file").unwrap_or(""),
                    f.get_i64("line").unwrap_or(0),
                    f.get_str("message").unwrap_or("")
                ));
            }
        }
        _ => lines.push(r.to_pretty_string()),
    }
    lines
}

pub fn diff_ui(a: &[JsonValue], b: &[JsonValue]) -> JsonValue {
    let mut a_map: HashMap<&str, &JsonValue> = HashMap::with_capacity(a.len());
    for x in a {
        if let Some(id) = x.get_str("id") {
            a_map.insert(id, x);
        }
    }
    let mut b_map: HashMap<&str, &JsonValue> = HashMap::with_capacity(b.len());
    for x in b {
        if let Some(id) = x.get_str("id") {
            b_map.insert(id, x);
        }
    }
    let added: Vec<JsonValue> = b
        .iter()
        .filter(|x| x.get_str("id").map(|id| !a_map.contains_key(id)).unwrap_or(true))
        .cloned()
        .collect();
    let removed: Vec<JsonValue> = a
        .iter()
        .filter(|x| x.get_str("id").map(|id| !b_map.contains_key(id)).unwrap_or(true))
        .cloned()
        .collect();
    let mut changed = Vec::new();
    for x in b {
        let Some(id) = x.get_str("id") else { continue };
        let Some(&o) = a_map.get(id) else { continue };
        let mut what = Vec::new();
        let ot = o.get_str("text").unwrap_or("");
        let xt = x.get_str("text").unwrap_or("");
        if ot != xt {
            what.push(format!("text \"{ot}\" -> \"{xt}\""));
        }
        let or_str = o
            .get("rect")
            .map(|v| v.to_compact_string())
            .unwrap_or_default();
        let xr_str = x
            .get("rect")
            .map(|v| v.to_compact_string())
            .unwrap_or_default();
        if or_str != xr_str {
            let join_rect = |v: Option<&JsonValue>| -> String {
                v.and_then(|r| r.as_array())
                    .map(|arr| arr.iter().map(fmt_num).collect::<Vec<_>>().join(","))
                    .unwrap_or_default()
            };
            what.push(format!("rect {} -> {}", join_rect(o.get("rect")), join_rect(x.get("rect"))));
        }
        let oi = o.get_bool("interactable").unwrap_or(false);
        let xi = x.get_bool("interactable").unwrap_or(false);
        if oi != xi {
            what.push(
                if xi {
                    "now clickable"
                } else {
                    "no longer clickable"
                }
                .to_string(),
            );
        }
        let oc = o.get_str("covered").unwrap_or("");
        let xc = x.get_str("covered").unwrap_or("");
        if oc != xc {
            what.push(if !xc.is_empty() {
                format!("now covered by {xc}")
            } else {
                "no longer covered".to_string()
            });
        }
        let oo = o.get_bool("off").unwrap_or(false);
        let xo = x.get_bool("off").unwrap_or(false);
        if oo != xo {
            what.push(if xo { "hidden" } else { "shown" }.to_string());
        }
        if !what.is_empty() {
            changed.push(JsonValue::obj(vec![
                ("id", JsonValue::Str(id.to_string())),
                ("path", JsonValue::Str(x.get_str("path").unwrap_or("").to_string())),
                (
                    "what",
                    JsonValue::Array(what.into_iter().map(JsonValue::Str).collect()),
                ),
            ]));
        }
    }
    JsonValue::obj(vec![
        ("added", JsonValue::Array(added)),
        ("removed", JsonValue::Array(removed)),
        ("changed", JsonValue::Array(changed)),
    ])
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn demangle_handles_hotpatch_frames() {
        let raw = "at __HotPatch3_0_Player.__hr3_0_Update (Ns.Player @this, int x) in <__hr3_0_Run>b__0";
        let d = demangle(raw);
        assert_eq!(d, "at Player.Update[hot-patched] (int x) in <Run>b__0");
    }
}
