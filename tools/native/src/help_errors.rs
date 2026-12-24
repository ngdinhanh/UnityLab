// Native Rust port of tools/cli/help-text.mjs (via embedded help_catalog.json) & tools/errlog.mjs.
// Handles `help`, `help <cmd>`, `<cmd> --help`, empty argv, unknown command suggestions, and `errors`.

use std::collections::{BTreeMap, BTreeSet};
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::Path;

use crate::json::{parse_json, JsonValue};
use crate::native_cmds::{utc_iso_now, NativeOutcome};
use crate::ParsedArgs;

const HELP_CATALOG_JSON: &str = include_str!("../help_catalog.json");

struct HelpCatalog {
    help_repo: String,
    help_packaged: String,
    valid_commands: Vec<String>,
    internal_commands: Vec<String>,
    command_help: JsonValue,
}

impl HelpCatalog {
    fn load() -> Option<Self> {
        let root = parse_json(HELP_CATALOG_JSON).ok()?;
        let str_list = |k: &str| -> Vec<String> {
            root.get(k)
                .and_then(|v| v.as_array())
                .map(|a| a.iter().filter_map(|x| x.as_str().map(|s| s.to_string())).collect())
                .unwrap_or_default()
        };
        Some(Self {
            help_repo: root.get_str("helpRepo").unwrap_or("").to_string(),
            help_packaged: root.get_str("helpPackaged").unwrap_or("").to_string(),
            valid_commands: str_list("validCommands"),
            internal_commands: str_list("internalCommands"),
            command_help: root
                .get("commandHelp")
                .cloned()
                .unwrap_or_else(|| JsonValue::Object(Vec::new())),
        })
    }
}

fn edit_distance(a: &str, b: &str) -> usize {
    let ab: Vec<char> = a.chars().collect();
    let bb: Vec<char> = b.chars().collect();
    let m = ab.len();
    let n = bb.len();
    let mut prev: Vec<usize> = (0..=n).collect();
    let mut cur = vec![0usize; n + 1];
    for i in 1..=m {
        cur[0] = i;
        for j in 1..=n {
            let cost = if ab[i - 1] == bb[j - 1] { 0 } else { 1 };
            cur[j] = (prev[j] + 1).min(cur[j - 1] + 1).min(prev[j - 1] + cost);
        }
        std::mem::swap(&mut prev, &mut cur);
    }
    prev[n]
}

fn unknown_command_message(cmd: &str, known: &[String]) -> String {
    let target = cmd.to_ascii_lowercase();
    let mut best: Option<(&str, usize)> = None;
    for k in known {
        let d = edit_distance(&target, &k.to_ascii_lowercase());
        if best.map(|(_, bd)| d < bd).unwrap_or(true) {
            best = Some((k.as_str(), d));
        }
    }
    let hint = match best {
        Some((cand, d)) if d <= 2 || (target.len() >= 4 && d <= 3) => {
            format!(" Did you mean `{cand}`?")
        }
        _ => String::new(),
    };
    format!("✘ Unknown command \"{cmd}\".{hint} Run `unitylab help` to list commands.")
}

pub fn handle_help_or_unknown(
    parsed: &ParsedArgs,
    is_packaged: bool,
) -> Option<NativeOutcome> {
    let cat = HelpCatalog::load()?;
    let main_help = if is_packaged {
        &cat.help_packaged
    } else {
        &cat.help_repo
    };
    let Some(cmd) = parsed.pos.first().map(|s| s.as_str()) else {
        println!("{main_help}");
        return Some(NativeOutcome::Handled(0));
    };

    if is_packaged && cat.internal_commands.iter().any(|c| c == cmd) {
        eprintln!("✘ '{cmd}' is not available in this build");
        return Some(NativeOutcome::Handled(1));
    }

    if cmd == "help" {
        let Some(topic) = parsed.pos.get(1).map(|s| s.as_str()) else {
            println!("{main_help}");
            return Some(NativeOutcome::Handled(0));
        };
        if is_packaged && cat.internal_commands.iter().any(|c| c == topic) {
            eprintln!("✘ '{topic}' is not available in this build");
            return Some(NativeOutcome::Handled(1));
        }
        if let Some(txt) = cat.command_help.get_str(topic) {
            println!("{txt}");
            return Some(NativeOutcome::Handled(0));
        }
        let mut names = cat.valid_commands.clone();
        names.push("help".to_string());
        eprintln!("{}", unknown_command_message(topic, &names));
        return Some(NativeOutcome::Handled(1));
    }

    if parsed.has_bool("help") {
        if let Some(txt) = cat.command_help.get_str(cmd) {
            println!("{txt}");
            return Some(NativeOutcome::Handled(0));
        }
        if !cat.valid_commands.iter().any(|c| c == cmd) {
            let mut names = cat.valid_commands.clone();
            names.push("help".to_string());
            eprintln!("{}", unknown_command_message(cmd, &names));
            return Some(NativeOutcome::Handled(1));
        }
        println!("{main_help}");
        return Some(NativeOutcome::Handled(0));
    }

    if !cat.valid_commands.iter().any(|c| c == cmd) {
        let mut names = cat.valid_commands.clone();
        names.push("help".to_string());
        eprintln!("{}", unknown_command_message(cmd, &names));
        return Some(NativeOutcome::Handled(1));
    }
    None
}

// ---------- tool-errors.jsonl (port of tools/errlog.mjs) ----------

pub fn log_tool_error(home: &Path, tool: &str, args: &JsonValue, message: &str) {
    let file = home.join("tool-errors.jsonl");
    let _ = fs::create_dir_all(home);
    if fs::metadata(&file).map(|m| m.len()).unwrap_or(0) > 2 * 1024 * 1024 {
        let _ = fs::remove_file(&file);
    }
    let keys: Vec<JsonValue> = args
        .as_object()
        .map(|entries| {
            entries
                .iter()
                .filter(|(k, _)| k != "project")
                .map(|(k, _)| JsonValue::Str(k.clone()))
                .collect()
        })
        .unwrap_or_default();
    let msg: String = message.chars().take(400).collect();
    let row = JsonValue::obj(vec![
        ("at", JsonValue::Str(utc_iso_now())),
        ("tool", JsonValue::Str(tool.to_string())),
        ("keys", JsonValue::Array(keys)),
        ("error", JsonValue::Str(msg)),
    ]);
    if let Ok(mut f) = OpenOptions::new().create(true).append(true).open(&file) {
        let _ = writeln!(f, "{}", row.to_compact_string());
    }
}

fn shape_error(raw: &str) -> String {
    let line = raw.lines().next().unwrap_or("");
    let chars: Vec<char> = line.chars().collect();
    let mut out = String::with_capacity(line.len());
    let mut i = 0;
    while i < chars.len() {
        let c = chars[i];
        if c == '"' || c == '\'' {
            let q = c;
            if let Some(rel) = chars[i + 1..].iter().position(|&ch| ch == q) {
                out.push(q);
                out.push('…');
                out.push(q);
                i += rel + 2;
                continue;
            }
        }
        // Windows drive path C:\... or C:/...
        if c.is_ascii_alphabetic()
            && i + 2 < chars.len()
            && chars[i + 1] == ':'
            && (chars[i + 2] == '\\' || chars[i + 2] == '/')
        {
            out.push_str("<path>");
            i += 3;
            while i < chars.len()
                && !chars[i].is_whitespace()
                && !matches!(chars[i], ',' | ';' | ')')
            {
                i += 1;
            }
            continue;
        }
        // Assets/...
        if i + 7 <= chars.len()
            && (i == 0 || !chars[i - 1].is_ascii_alphanumeric())
            && chars[i..i + 7].iter().collect::<String>() == "Assets/"
        {
            out.push_str("<asset>");
            i += 7;
            while i < chars.len()
                && !chars[i].is_whitespace()
                && !matches!(chars[i], ',' | ';' | ')')
            {
                i += 1;
            }
            continue;
        }
        // Standalone number
        if c.is_ascii_digit() && (i == 0 || !chars[i - 1].is_ascii_alphanumeric()) {
            let mut j = i;
            while j < chars.len() && chars[j].is_ascii_digit() {
                j += 1;
            }
            if j + 1 < chars.len() && chars[j] == '.' && chars[j + 1].is_ascii_digit() {
                j += 1;
                while j < chars.len() && chars[j].is_ascii_digit() {
                    j += 1;
                }
            }
            if j == chars.len() || !chars[j].is_ascii_alphanumeric() {
                out.push('N');
                i = j;
                continue;
            }
        }
        out.push(c);
        i += 1;
    }
    out.chars().take(160).collect()
}

pub fn cmd_errors(parsed: &ParsedArgs, home: &Path) -> NativeOutcome {
    let file = home.join("tool-errors.jsonl");
    if parsed.has_bool("reset") {
        let _ = fs::remove_file(&file);
        println!("reset");
        return NativeOutcome::Handled(0);
    }
    let Ok(raw) = fs::read_to_string(&file) else {
        println!("no tool errors logged yet");
        return NativeOutcome::Handled(0);
    };
    let top = parsed
        .get_str("top")
        .and_then(|s| s.parse::<usize>().ok())
        .filter(|&n| n > 0)
        .unwrap_or(20);
    let mut rows: Vec<JsonValue> = Vec::new();
    for line in raw.lines() {
        if line.trim().is_empty() {
            continue;
        }
        if let Ok(v) = parse_json(line) {
            rows.push(v);
        }
    }
    if rows.is_empty() {
        println!("no tool errors logged yet");
        return NativeOutcome::Handled(0);
    }
    struct Grp {
        n: usize,
        last_at: String,
        keys: BTreeSet<String>,
    }
    let mut groups: BTreeMap<String, Grp> = BTreeMap::new();
    for r in &rows {
        let tool = r.get_str("tool").unwrap_or("");
        let err = r.get_str("error").unwrap_or("");
        let k = format!("{tool} · {}", shape_error(err));
        let g = groups.entry(k).or_insert_with(|| Grp {
            n: 0,
            last_at: String::new(),
            keys: BTreeSet::new(),
        });
        g.n += 1;
        g.last_at = r.get_str("at").unwrap_or("?").to_string();
        if let Some(arr) = r.get("keys").and_then(|v| v.as_array()) {
            for x in arr {
                if let Some(s) = x.as_str() {
                    g.keys.insert(s.to_string());
                }
            }
        }
    }
    let first_at = rows[0].get_str("at").unwrap_or("?");
    println!("{} failed tool call(s) since {first_at}; most common:", rows.len());
    let mut sorted: Vec<(String, Grp)> = groups.into_iter().collect();
    sorted.sort_by(|a, b| b.1.n.cmp(&a.1.n));
    for (k, g) in sorted.into_iter().take(top) {
        let ks: Vec<&str> = g.keys.iter().map(|s| s.as_str()).collect();
        let ks_str = if ks.is_empty() { "-".to_string() } else { ks.join(", ") };
        println!("  {:>4} × {k}  (args: {ks_str}; last {})", g.n, g.last_at);
    }
    NativeOutcome::Handled(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn help_catalog_and_suggestions_work() {
        let cat = HelpCatalog::load().expect("help catalog loads");
        assert!(cat.valid_commands.iter().any(|c| c == "scenario"));
        assert!(cat.command_help.get_str("scenario").is_some());
        let msg = unknown_command_message("overvew", &cat.valid_commands);
        assert!(msg.contains("Did you mean `overview`?"), "{msg}");
    }
}
