// Native Rust port of tools/overview.mjs — zero-dependency offline Unity project summary (<= ~3 KB).

use std::collections::{BTreeMap, HashMap, HashSet};
use std::fs;
use std::path::{Path, PathBuf};

use crate::json::JsonValue;

const SKIP_DIRS: &[&str] = &[
    "UnityLab",
    "LabCode.PsdUiBridge",
    "Plugins",
    "TextMesh Pro",
    "Samples",
    "ThirdParty",
    "Third Party",
    "Editor Default Resources",
    "StreamingAssets",
];

const FILES_LISTED: usize = 40;

const UNITY_BASES: &[&str] = &[
    "MonoBehaviour",
    "ScriptableObject",
    "NetworkBehaviour",
    "StateMachineBehaviour",
    "UIBehaviour",
];

const UNITY_LIFECYCLE: &[&str] = &[
    "Awake",
    "Start",
    "Update",
    "OnEnable",
    "OnDisable",
    "OnDestroy",
    "FixedUpdate",
    "LateUpdate",
    "OnValidate",
];

pub fn locale_cmp(a: &str, b: &str) -> std::cmp::Ordering {
    for (ca, cb) in a.chars().zip(b.chars()) {
        let la = ca.to_ascii_lowercase();
        let lb = cb.to_ascii_lowercase();
        if la != lb {
            return la.cmp(&lb);
        }
    }
    if a.len() != b.len() {
        return a.len().cmp(&b.len());
    }
    // JS localeCompare puts lowercase before uppercase when equal case-insensitively
    for (ca, cb) in a.chars().zip(b.chars()) {
        if ca != cb {
            let a_low = ca.is_ascii_lowercase();
            let b_low = cb.is_ascii_lowercase();
            if a_low != b_low {
                return if a_low {
                    std::cmp::Ordering::Less
                } else {
                    std::cmp::Ordering::Greater
                };
            }
            return ca.cmp(&cb);
        }
    }
    std::cmp::Ordering::Equal
}

fn read_text(p: &Path) -> Option<String> {
    fs::read_to_string(p).ok()
}

fn rel_slash(root: &Path, p: &Path) -> String {
    match p.strip_prefix(root) {
        Ok(r) => r.to_string_lossy().replace('\\', "/"),
        Err(_) => p.to_string_lossy().replace('\\', "/"),
    }
}

fn walk_assets(dir: &Path, out: &mut Vec<PathBuf>, depth: usize) {
    let Ok(rd) = fs::read_dir(dir) else { return };
    let mut entries: Vec<_> = rd.flatten().collect();
    entries.sort_by_key(|e| e.file_name());
    for e in entries {
        let name = e.file_name().to_string_lossy().into_owned();
        if name.starts_with('.') || name.ends_with('~') {
            continue;
        }
        let p = e.path();
        let is_dir = e.file_type().map(|t| t.is_dir()).unwrap_or(false);
        if is_dir {
            if depth == 0 && SKIP_DIRS.contains(&name.as_str()) {
                continue;
            }
            walk_assets(&p, out, depth + 1);
        } else if !name.to_ascii_lowercase().ends_with(".meta") {
            out.push(p);
        }
    }
}

fn files_block(root: &Path, all: &[PathBuf], full: bool) -> Vec<String> {
    if all.is_empty() {
        return vec!["files: none under Assets".to_string()];
    }
    let note = "without .meta, Assets/UnityLab and plugin folders";
    if all.len() <= FILES_LISTED || (full && all.len() <= 400) {
        let mut by_dir: HashMap<String, Vec<String>> = HashMap::new();
        for f in all {
            let parent = f.parent().unwrap_or(root);
            let d = rel_slash(root, parent);
            let name = f.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
            by_dir.entry(d).or_default().push(name);
        }
        let mut dirs: Vec<(String, Vec<String>)> = by_dir.into_iter().collect();
        dirs.sort_by(|a, b| locale_cmp(&a.0, &b.0));
        let mut lines = Vec::with_capacity(dirs.len() + 1);
        lines.push(format!("files ({}; {note}):", all.len()));
        for (d, mut names) in dirs {
            names.sort();
            lines.push(format!("  {d}: {}", names.join(", ")));
        }
        return lines;
    }

    let mut by_top: HashMap<String, HashMap<String, usize>> = HashMap::new();
    for f in all {
        let r = rel_slash(root, f);
        let segs: Vec<&str> = r.split('/').collect();
        let top = if segs.len() > 2 {
            format!("{}/{}", segs[0], segs[1])
        } else {
            "Assets".to_string()
        };
        let ext = f
            .extension()
            .map(|e| format!(".{}", e.to_string_lossy().to_ascii_lowercase()))
            .unwrap_or_else(|| "(no ext)".to_string());
        *by_top.entry(top).or_default().entry(ext).or_insert(0) += 1;
    }
    let mut rows: Vec<(String, usize, Vec<(String, usize)>)> = by_top
        .into_iter()
        .map(|(d, exts)| {
            let total: usize = exts.values().sum();
            let mut ext_vec: Vec<(String, usize)> = exts.into_iter().collect();
            ext_vec.sort_by(|a, b| b.1.cmp(&a.1).then_with(|| a.0.cmp(&b.0)));
            (d, total, ext_vec)
        })
        .collect();
    rows.sort_by(|a, b| b.1.cmp(&a.1).then_with(|| locale_cmp(&a.0, &b.0)));

    let shown_len = if full { rows.len() } else { rows.len().min(10) };
    let mut lines = vec![format!("files ({}; {note}; by folder):", all.len())];
    for (d, n, exts) in &rows[..shown_len] {
        let top3: Vec<String> = exts.iter().take(3).map(|(e, c)| format!("{e} {c}")).collect();
        let suffix = if exts.len() > 3 { ", …" } else { "" };
        lines.push(format!("  {d}: {n} ({}{suffix})", top3.join(", ")));
    }
    if shown_len < rows.len() {
        lines.push(format!(
            "  … +{} more folders (overview --full)",
            rows.len() - shown_len
        ));
    }
    lines
}

fn extract_signed_int_after(s: &str, prefix: &str) -> Option<String> {
    let idx = s.find(prefix)?;
    let rest = &s[idx + prefix.len()..];
    let bytes = rest.as_bytes();
    let mut end = 0;
    if end < bytes.len() && bytes[end] == b'-' {
        end += 1;
    }
    let digit_start = end;
    while end < bytes.len() && bytes[end].is_ascii_digit() {
        end += 1;
    }
    if end == digit_start {
        return None;
    }
    Some(rest[..end].to_string())
}

fn scene_roots(text: &str) -> Vec<String> {
    let mut go_name: HashMap<String, String> = HashMap::new();
    let mut root_go_ids: Vec<String> = Vec::new();
    let mut prefab_roots: Vec<String> = Vec::new();

    // Split text into Unity YAML document blocks starting with "--- !u!"
    let mut blocks: Vec<&str> = Vec::new();
    let mut start = 0usize;
    let bytes = text.as_bytes();
    let mut i = 0usize;
    while i < bytes.len() {
        if bytes[i] == b'\n' && text[i + 1..].starts_with("--- !u!") {
            blocks.push(&text[start..i]);
            start = i + 1;
        }
        i += 1;
    }
    blocks.push(&text[start..]);

    for b in blocks {
        if b.starts_with("--- !u!1 ") {
            let Some(id) = extract_signed_int_after(b, "--- !u!1 &") else { continue };
            for line in b.lines().skip(1) {
                let t = line.trim_start();
                if let Some(rest) = t.strip_prefix("m_Name: ") {
                    go_name.insert(id, rest.trim().to_string());
                    break;
                }
            }
        } else if b.starts_with("--- !u!4 ") || b.starts_with("--- !u!224 ") {
            let first_line = b.lines().next().unwrap_or("");
            if first_line.trim_end().ends_with(" stripped") || first_line.contains(" stripped") {
                // Check /^--- !u!(?:4|224) &-?\d+ stripped/
                let after_amp = first_line.split('&').nth(1).unwrap_or("");
                let rest = after_amp.trim_start_matches(|c: char| c == '-' || c.is_ascii_digit());
                if rest.starts_with(" stripped") {
                    continue;
                }
            }
            let mut has_zero_father = false;
            let mut go_id: Option<String> = None;
            for line in b.lines().skip(1) {
                let t = line.trim_start();
                if t.starts_with("m_Father: {fileID: 0}") {
                    has_zero_father = true;
                } else if t.starts_with("m_GameObject: {fileID: ") && go_id.is_none() {
                    if let Some(g) = extract_signed_int_after(t, "m_GameObject: {fileID: ") {
                        if t.contains(&format!("m_GameObject: {{fileID: {g}}}")) {
                            go_id = Some(g);
                        }
                    }
                }
            }
            if has_zero_father {
                if let Some(g) = go_id {
                    root_go_ids.push(g);
                }
            }
        } else if b.starts_with("--- !u!1001 ") {
            if !b.contains("m_TransformParent: {fileID: 0}") {
                continue;
            }
            let mut name: Option<String> = None;
            let mut lines = b.lines();
            while let Some(line) = lines.next() {
                if line.trim() == "propertyPath: m_Name" {
                    if let Some(next_line) = lines.next() {
                        if let Some(v) = next_line.trim_start().strip_prefix("value: ") {
                            name = Some(v.trim().to_string());
                        }
                    }
                    break;
                }
            }
            prefab_roots.push(format!("{} (prefab)", name.as_deref().unwrap_or("prefab instance")));
        }
    }

    let mut roots = Vec::with_capacity(root_go_ids.len() + prefab_roots.len());
    for id in root_go_ids {
        if let Some(nm) = go_name.get(&id) {
            roots.push(nm.clone());
        }
    }
    roots.extend(prefab_roots);
    roots
}

fn find_yaml_field(text: &str, key: &str) -> Option<String> {
    let prefix = format!("{key}: ");
    for line in text.lines() {
        let t = line.trim_start();
        if let Some(rest) = t.strip_prefix(&prefix) {
            return Some(rest.trim().to_string());
        }
    }
    None
}

fn is_hidden_package(d: &str) -> bool {
    if d.starts_with("com.unity.modules.") {
        return true;
    }
    if d.starts_with("com.unity.ide") || d.starts_with("com.unity.collab") {
        return true;
    }
    matches!(
        d,
        "com.unity.test-framework"
            | "com.unity.timeline"
            | "com.unity.visualscripting"
            | "com.unity.ugui"
    )
}

fn parse_tag_manager(tm_raw: &str) -> (Vec<String>, Vec<String>) {
    let tm = tm_raw.replace("\r\n", "\n");
    let lines: Vec<&str> = tm.split('\n').collect();
    let mut custom_tags = Vec::new();
    let mut custom_layers = Vec::new();

    let mut i = 0usize;
    while i < lines.len() {
        let trimmed = lines[i].trim_start_matches(&[' ', '\t'][..]);
        if trimmed == "tags:" {
            i += 1;
            while i < lines.len() {
                let l = lines[i];
                let t = l.trim_start_matches(&[' ', '\t'][..]);
                if t.as_bytes().first().map(|b| b.is_ascii_alphabetic()).unwrap_or(false) {
                    break;
                }
                if let Some(after_dash) = t.strip_prefix('-') {
                    if after_dash.starts_with(' ') || after_dash.starts_with('\t') {
                        let val = after_dash.trim();
                        if !val.is_empty() {
                            custom_tags.push(val.to_string());
                        }
                    }
                }
                i += 1;
            }
            continue;
        }
        if trimmed == "layers:" {
            i += 1;
            let mut li = 0usize;
            while i < lines.len() {
                let l = lines[i];
                let t = l.trim_start_matches(&[' ', '\t'][..]);
                if t.as_bytes().first().map(|b| b.is_ascii_alphabetic()).unwrap_or(false) {
                    break;
                }
                if let Some(after_dash) = t.strip_prefix('-') {
                    let nm = after_dash.trim();
                    if li >= 6 && !nm.is_empty() {
                        custom_layers.push(format!("{li}:{nm}"));
                    }
                    li += 1;
                }
                i += 1;
            }
            continue;
        }
        i += 1;
    }
    (custom_tags, custom_layers)
}

struct BuildScene {
    on: bool,
    path: String,
}

fn parse_build_scenes(ebs: &str) -> Vec<BuildScene> {
    let mut out = Vec::new();
    let lines: Vec<&str> = ebs.lines().collect();
    let mut i = 0usize;
    while i < lines.len() {
        let t = lines[i].trim_start();
        if let Some(rest) = t.strip_prefix("- enabled: ") {
            let on = rest.trim().starts_with('1');
            let mut j = i + 1;
            while j < lines.len() && lines[j].trim().is_empty() {
                j += 1;
            }
            if j < lines.len() {
                if let Some(p) = lines[j].trim_start().strip_prefix("path: ") {
                    out.push(BuildScene {
                        on,
                        path: p.trim().to_string(),
                    });
                    i = j + 1;
                    continue;
                }
            }
        }
        i += 1;
    }
    out
}

#[derive(Clone)]
struct AsmdefInfo {
    name: String,
    dir: PathBuf,
    test: bool,
    editor: bool,
}

fn is_word_byte(b: u8) -> bool {
    b.is_ascii_alphanumeric() || b == b'_'
}

fn count_test_attrs(src: &str) -> usize {
    let bytes = src.as_bytes();
    let mut count = 0usize;
    let mut i = 0usize;
    while i < bytes.len() {
        if bytes[i] == b'[' {
            let rest = &src[i + 1..];
            if let Some(after) = rest.strip_prefix("Test") {
                if after.as_bytes().first().map(|&b| !is_word_byte(b)).unwrap_or(true) {
                    count += 1;
                }
            } else if let Some(after) = rest.strip_prefix("UnityTest") {
                if after.as_bytes().first().map(|&b| !is_word_byte(b)).unwrap_or(true) {
                    count += 1;
                }
            }
        }
        i += 1;
    }
    count
}

/// Match first `\bclass\s+(\w+)(?:<[^>]+>)?\s*:\s*([\w.]+)`
fn find_first_class_decl(src: &str) -> Option<(String, String)> {
    let bytes = src.as_bytes();
    let mut i = 0usize;
    while i + 6 < bytes.len() {
        if &bytes[i..i + 5] == b"class" {
            let prev_ok = i == 0 || !is_word_byte(bytes[i - 1]);
            let next_ws = bytes[i + 5].is_ascii_whitespace();
            if prev_ok && next_ws {
                let mut p = i + 5;
                while p < bytes.len() && bytes[p].is_ascii_whitespace() {
                    p += 1;
                }
                let name_start = p;
                while p < bytes.len() && is_word_byte(bytes[p]) {
                    p += 1;
                }
                if p == name_start {
                    i += 5;
                    continue;
                }
                let name = &src[name_start..p];
                if p < bytes.len() && bytes[p] == b'<' {
                    p += 1;
                    while p < bytes.len() && bytes[p] != b'>' {
                        p += 1;
                    }
                    if p < bytes.len() && bytes[p] == b'>' {
                        p += 1;
                    } else {
                        i += 5;
                        continue;
                    }
                }
                while p < bytes.len() && bytes[p].is_ascii_whitespace() {
                    p += 1;
                }
                if p >= bytes.len() || bytes[p] != b':' {
                    i += 5;
                    continue;
                }
                p += 1;
                while p < bytes.len() && bytes[p].is_ascii_whitespace() {
                    p += 1;
                }
                let base_start = p;
                while p < bytes.len() && (is_word_byte(bytes[p]) || bytes[p] == b'.') {
                    p += 1;
                }
                if p == base_start {
                    i += 5;
                    continue;
                }
                let base_full = &src[base_start..p];
                let base_short = base_full.rsplit('.').next().unwrap_or(base_full);
                return Some((name.to_string(), base_short.to_string()));
            }
        }
        i += 1;
    }
    None
}

/// Match `\n\s*public\s+(?:static\s+|virtual\s+|override\s+|async\s+)*[\w<>\[\],.]+\s+(\w+)\s*\(`
fn extract_public_methods(src: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut seen = HashSet::new();
    for line in src.lines().skip(1) {
        let mut s = line.trim_start();
        if !s.starts_with("public") {
            continue;
        }
        let after_pub = &s["public".len()..];
        if !after_pub.starts_with(|c: char| c.is_ascii_whitespace()) {
            continue;
        }
        s = after_pub.trim_start();

        loop {
            let mut matched = false;
            for kw in &["static", "virtual", "override", "async"] {
                if let Some(rest) = s.strip_prefix(kw) {
                    if rest.starts_with(|c: char| c.is_ascii_whitespace()) {
                        s = rest.trim_start();
                        matched = true;
                        break;
                    }
                }
            }
            if !matched {
                break;
            }
        }

        // Return type: [\w<>\[\],.]+
        let bytes = s.as_bytes();
        let mut p = 0usize;
        while p < bytes.len()
            && (is_word_byte(bytes[p])
                || matches!(bytes[p], b'<' | b'>' | b'[' | b']' | b',' | b'.'))
        {
            p += 1;
        }
        if p == 0 || p >= bytes.len() || !bytes[p].is_ascii_whitespace() {
            continue;
        }
        while p < bytes.len() && bytes[p].is_ascii_whitespace() {
            p += 1;
        }
        let m_start = p;
        while p < bytes.len() && is_word_byte(bytes[p]) {
            p += 1;
        }
        if p == m_start {
            continue;
        }
        let method = &s[m_start..p];
        while p < bytes.len() && bytes[p].is_ascii_whitespace() {
            p += 1;
        }
        if p >= bytes.len() || bytes[p] != b'(' {
            continue;
        }
        if UNITY_LIFECYCLE.contains(&method) {
            continue;
        }
        if seen.insert(method.to_string()) {
            out.push(method.to_string());
            if out.len() >= 4 {
                break;
            }
        }
    }
    out
}

fn scan_scene_script_guids(text: &str, out: &mut HashSet<String>) {
    let needle = "m_Script: {fileID: 11500000, guid: ";
    let mut slice = text;
    while let Some(idx) = slice.find(needle) {
        let rest = &slice[idx + needle.len()..];
        if rest.len() >= 32
            && rest.as_bytes()[..32]
                .iter()
                .all(|b| matches!(b, b'0'..=b'9' | b'a'..=b'f'))
        {
            out.insert(rest[..32].to_string());
            slice = &rest[32..];
        } else {
            slice = rest;
        }
    }
}

fn read_script_meta_guid(cs_path: &Path) -> Option<String> {
    let mut meta_os = cs_path.as_os_str().to_os_string();
    meta_os.push(".meta");
    let text = read_text(Path::new(&meta_os))?;
    for line in text.lines() {
        if let Some(rest) = line.strip_prefix("guid: ") {
            let trimmed = rest.trim();
            if trimmed.len() >= 32
                && trimmed.as_bytes()[..32]
                    .iter()
                    .all(|b| matches!(b, b'0'..=b'9' | b'a'..=b'f'))
            {
                return Some(trimmed[..32].to_string());
            }
        }
    }
    None
}

fn is_editor_or_test_path(p: &Path) -> bool {
    let s = p.to_string_lossy().replace('\\', "/");
    s.contains("/Editor/") || s.contains("/Test/") || s.contains("/Tests/")
}

fn is_editor_path(p: &Path) -> bool {
    let s = p.to_string_lossy().replace('\\', "/");
    s.contains("/Editor/")
}

fn more_note(total: usize, limit: usize, full: bool) -> String {
    if !full && total > limit {
        format!(" … +{} more (overview --full)", total - limit)
    } else {
        String::new()
    }
}

pub fn project_overview(project: &Path, full: bool, editor_status: Option<&JsonValue>) -> String {
    let root = project.to_path_buf();
    let mut lines: Vec<String> = Vec::new();

    let pv_text = read_text(&root.join("ProjectSettings").join("ProjectVersion.txt")).unwrap_or_default();
    let ver = find_yaml_field(&pv_text, "m_EditorVersion")
        .and_then(|v| v.split_whitespace().next().map(|s| s.to_string()))
        .unwrap_or_else(|| "?".to_string());

    let ps = read_text(&root.join("ProjectSettings").join("ProjectSettings.asset")).unwrap_or_default();
    let fallback_name = root
        .file_name()
        .map(|n| n.to_string_lossy().into_owned())
        .unwrap_or_default();
    let product = find_yaml_field(&ps, "productName")
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| fallback_name.clone());
    let input_handler = find_yaml_field(&ps, "activeInputHandler")
        .and_then(|v| v.chars().next())
        .filter(|c| c.is_ascii_digit());
    let color_space = if find_yaml_field(&ps, "m_ActiveColorSpace").as_deref() == Some("1") {
        "Linear"
    } else {
        "Gamma"
    };

    let gs = read_text(&root.join("ProjectSettings").join("GraphicsSettings.asset")).unwrap_or_default();
    let es = read_text(&root.join("ProjectSettings").join("EditorSettings.asset")).unwrap_or_default();
    let default_2d = find_yaml_field(&es, "m_DefaultBehaviorMode")
        .map(|v| v == "1" || v.starts_with("1 ") || v.starts_with("1\t"))
        .unwrap_or(false);

    let deps: Vec<(String, String)> = read_text(&root.join("Packages").join("manifest.json"))
        .and_then(|raw| crate::json::parse_json(&raw).ok())
        .and_then(|v| v.get("dependencies").cloned())
        .and_then(|d| {
            d.as_object().map(|entries| {
                entries
                    .iter()
                    .filter_map(|(k, v)| v.as_str().map(|s| (k.clone(), s.to_string())))
                    .collect()
            })
        })
        .unwrap_or_default();

    let has_dep = |k: &str| deps.iter().any(|(dk, _)| dk == k);
    let get_dep = |k: &str| deps.iter().find(|(dk, _)| dk == k).map(|(_, v)| v.as_str());

    let has_custom_rp = gs.contains("m_CustomRenderPipeline: {fileID: ")
        && gs
            .split("m_CustomRenderPipeline: {fileID: ")
            .skip(1)
            .any(|r| r.as_bytes().first().map(|b| (b'1'..=b'9').contains(b)).unwrap_or(false));
    let rp = if has_custom_rp {
        if has_dep("com.unity.render-pipelines.high-definition") {
            "HDRP"
        } else if has_dep("com.unity.render-pipelines.universal") {
            "URP"
        } else {
            "Custom SRP"
        }
    } else {
        "Built-in"
    };

    let root_rel = root
        .parent()
        .map(|p| rel_slash(p, &root))
        .unwrap_or_else(|| fallback_name.clone());
    lines.push(format!(
        "# {product} · Unity {ver} · {root_rel} · {rp}/{color_space}{}",
        if default_2d { "/2D" } else { "" }
    ));

    let pk: Vec<&str> = deps
        .iter()
        .map(|(k, _)| k.as_str())
        .filter(|d| !is_hidden_package(d))
        .collect();
    let input_sys = if let Some(iv) = get_dep("com.unity.inputsystem") {
        let mode = match input_handler {
            Some('2') => " + old Input (both)",
            Some('1') => " only",
            _ => "",
        };
        format!("Input System {iv}{mode}")
    } else {
        "old Input Manager (UnityEngine.Input)".to_string()
    };
    let pk_shown: Vec<&str> = if full {
        pk.clone()
    } else {
        pk.iter().copied().take(10).collect()
    };
    lines.push(format!(
        "input: {input_sys} · packages ({}): {}{}",
        pk.len(),
        pk_shown.join(", "),
        more_note(pk.len(), 10, full)
    ));

    if let Some(tm) = read_text(&root.join("ProjectSettings").join("TagManager.asset")) {
        let (custom_tags, custom_layers) = parse_tag_manager(&tm);
        if !custom_tags.is_empty() || !custom_layers.is_empty() {
            let mut parts = Vec::new();
            if !custom_tags.is_empty() {
                let shown: Vec<&str> = if full {
                    custom_tags.iter().map(|s| s.as_str()).collect()
                } else {
                    custom_tags.iter().take(8).map(|s| s.as_str()).collect()
                };
                parts.push(format!(
                    "tags: {}{}",
                    shown.join(", "),
                    more_note(custom_tags.len(), 8, full)
                ));
            }
            if !custom_layers.is_empty() {
                let shown: Vec<&str> = if full {
                    custom_layers.iter().map(|s| s.as_str()).collect()
                } else {
                    custom_layers.iter().take(8).map(|s| s.as_str()).collect()
                };
                parts.push(format!(
                    "layers: {}{}",
                    shown.join(", "),
                    more_note(custom_layers.len(), 8, full)
                ));
            }
            lines.push(parts.join(" · "));
        }
    }

    let ebs = read_text(&root.join("ProjectSettings").join("EditorBuildSettings.asset")).unwrap_or_default();
    let scenes = parse_build_scenes(&ebs);
    let mut scene_texts: HashMap<String, Option<String>> = HashMap::new();
    if !scenes.is_empty() {
        lines.push("scenes in Build Settings (first = Play start):".to_string());
        let sc_lim = if full { scenes.len() } else { scenes.len().min(6) };
        for s in &scenes[..sc_lim] {
            let text = scene_texts
                .entry(s.path.clone())
                .or_insert_with(|| read_text(&root.join(&s.path)));
            let roots = text.as_deref().map(scene_roots).unwrap_or_default();
            let shown: Vec<&str> = if full {
                roots.iter().map(|x| x.as_str()).collect()
            } else {
                roots.iter().take(12).map(|x| x.as_str()).collect()
            };
            lines.push(format!(
                "  {}{}: {}{}",
                if s.on { "" } else { "(off) " },
                s.path,
                shown.join(", "),
                more_note(roots.len(), 12, full)
            ));
        }
        if !full && scenes.len() > 6 {
            lines.push(format!("  … +{} more scenes", scenes.len() - 6));
        }
    } else {
        lines.push("scenes in Build Settings: none (play needs a scene path)".to_string());
    }

    let mut all_files = Vec::new();
    walk_assets(&root.join("Assets"), &mut all_files, 0);

    let mut asmdefs: Vec<AsmdefInfo> = Vec::new();
    let mut scripts: Vec<PathBuf> = Vec::new();
    for f in &all_files {
        let lower = f
            .file_name()
            .map(|n| n.to_string_lossy().to_ascii_lowercase())
            .unwrap_or_default();
        if lower.ends_with(".asmdef") {
            let parsed = read_text(f)
                .and_then(|raw| crate::json::parse_json(&raw).ok())
                .unwrap_or_else(|| JsonValue::Object(Vec::new()));
            let refs_joined = parsed
                .get("references")
                .and_then(|v| v.as_array())
                .map(|a| {
                    a.iter()
                        .filter_map(|x| x.as_str())
                        .collect::<Vec<_>>()
                        .join(" ")
                })
                .unwrap_or_default();
            let defines_joined = parsed
                .get("defineConstraints")
                .and_then(|v| v.as_array())
                .map(|a| {
                    a.iter()
                        .filter_map(|x| x.as_str())
                        .collect::<Vec<_>>()
                        .join(" ")
                })
                .unwrap_or_default();
            let opt_test = parsed
                .get("optionalUnityReferences")
                .and_then(|v| v.as_array())
                .map(|a| a.iter().any(|x| x.as_str() == Some("TestAssemblies")))
                .unwrap_or(false);
            let combined = format!("{refs_joined} {defines_joined}");
            let is_test = combined.contains("TestRunner")
                || combined.contains("UNITY_INCLUDE_TESTS")
                || opt_test;
            let is_editor = parsed
                .get("includePlatforms")
                .and_then(|v| v.as_array())
                .map(|a| a.len() == 1 && a[0].as_str() == Some("Editor"))
                .unwrap_or(false);
            let fallback_asm = f
                .file_stem()
                .map(|s| s.to_string_lossy().into_owned())
                .unwrap_or_default();
            let name = parsed
                .get_str("name")
                .filter(|s| !s.is_empty())
                .map(|s| s.to_string())
                .unwrap_or(fallback_asm);
            asmdefs.push(AsmdefInfo {
                name,
                dir: f.parent().unwrap_or(&root).to_path_buf(),
                test: is_test,
                editor: is_editor,
            });
        } else if lower.ends_with(".cs") {
            scripts.push(f.clone());
        }
    }
    asmdefs.sort_by(|a, b| b.dir.as_os_str().len().cmp(&a.dir.as_os_str().len()));
    let asm_by_name: HashMap<String, AsmdefInfo> = asmdefs
        .iter()
        .map(|a| (a.name.clone(), a.clone()))
        .collect();

    let asm_of = |f: &Path| -> String {
        for a in &asmdefs {
            if f.starts_with(&a.dir) && f != a.dir {
                return a.name.clone();
            }
        }
        if is_editor_path(f) {
            "Assembly-CSharp-Editor".to_string()
        } else {
            "Assembly-CSharp".to_string()
        }
    };

    let mut counts: BTreeMap<String, usize> = BTreeMap::new();
    for f in &scripts {
        *counts.entry(asm_of(f)).or_insert(0) += 1;
    }
    let mut count_rows: Vec<(String, usize)> = counts.iter().map(|(k, &v)| (k.clone(), v)).collect();
    count_rows.sort_by(|a, b| b.1.cmp(&a.1).then_with(|| a.0.cmp(&b.0)));

    let asm_line: Vec<String> = count_rows
        .iter()
        .map(|(n, c)| {
            let a = asm_by_name.get(n);
            let tag = if a.map(|x| x.test).unwrap_or(false) {
                " (tests)"
            } else if a.map(|x| x.editor).unwrap_or(false) || n.ends_with("Editor") {
                " (editor)"
            } else {
                ""
            };
            format!("{n} {c}{tag}")
        })
        .collect();
    let asm_shown: Vec<&str> = if full {
        asm_line.iter().map(|s| s.as_str()).collect()
    } else {
        asm_line.iter().take(8).map(|s| s.as_str()).collect()
    };
    lines.push(format!(
        "assemblies (scripts): {}{}{}",
        asm_shown.join(" · "),
        more_note(asm_line.len(), 8, full),
        if scripts.is_empty() { "none" } else { "" }
    ));

    lines.extend(files_block(&root, &all_files, full));

    struct Decl {
        name: String,
        base: String,
        file: PathBuf,
        asm: String,
        skip: bool,
        pub_methods: Vec<String>,
    }

    let mut decls: Vec<Decl> = Vec::new();
    let mut test_count = 0usize;
    for f in &scripts {
        let t = read_text(f).unwrap_or_default();
        test_count += count_test_attrs(&t);
        let asm = asm_of(f);
        let a = asm_by_name.get(&asm);
        let skip = a.map(|x| x.test || x.editor).unwrap_or(false)
            || asm.ends_with("Editor")
            || is_editor_or_test_path(f);
        let Some((name, base)) = find_first_class_decl(&t) else { continue };
        let pub_methods = if skip { Vec::new() } else { extract_public_methods(&t) };
        decls.push(Decl {
            name,
            base,
            file: f.clone(),
            asm,
            skip,
            pub_methods,
        });
    }

    let by_name: HashMap<&str, usize> = decls
        .iter()
        .enumerate()
        .map(|(idx, d)| (d.name.as_str(), idx))
        .collect();

    let is_unity_class = |start_idx: usize| -> bool {
        let mut seen = HashSet::new();
        let mut cur = Some(start_idx);
        while let Some(idx) = cur {
            let d = &decls[idx];
            if !seen.insert(d.name.as_str()) {
                return false;
            }
            if UNITY_BASES.contains(&d.base.as_str()) {
                return true;
            }
            cur = by_name.get(d.base.as_str()).copied();
        }
        false
    };

    let mut used_guids = HashSet::new();
    for s in &scenes {
        if let Some(cached) = scene_texts.get(&s.path) {
            if let Some(t) = cached {
                scan_scene_script_guids(t, &mut used_guids);
            }
        } else if let Some(t) = read_text(&root.join(&s.path)) {
            scan_scene_script_guids(&t, &mut used_guids);
        }
    }

    let biggest = count_rows
        .iter()
        .find(|(n, _)| {
            let a = asm_by_name.get(n);
            !(a.map(|x| x.test || x.editor).unwrap_or(false)) && !n.ends_with("Editor")
        })
        .map(|(n, _)| n.as_str());

    struct ClassRow<'a> {
        decl: &'a Decl,
        in_scene: bool,
        main: bool,
        file_str: String,
    }
    let mut classes: Vec<ClassRow> = Vec::new();
    for (idx, d) in decls.iter().enumerate() {
        if d.skip || !is_unity_class(idx) {
            continue;
        }
        let in_scene = read_script_meta_guid(&d.file)
            .map(|g| used_guids.contains(&g))
            .unwrap_or(false);
        let main = biggest == Some(d.asm.as_str());
        classes.push(ClassRow {
            decl: d,
            in_scene,
            main,
            file_str: d.file.to_string_lossy().into_owned(),
        });
    }
    classes.sort_by(|a, b| {
        b.in_scene
            .cmp(&a.in_scene)
            .then_with(|| b.main.cmp(&a.main))
            .then_with(|| locale_cmp(&a.file_str, &b.file_str))
    });

    if !classes.is_empty() {
        let n_scene = classes.iter().filter(|c| c.in_scene).count();
        lines.push(format!(
            "main classes ({}; {n_scene} used in the build scenes, listed first):",
            classes.len()
        ));
        let cls_lim = if full { classes.len() } else { classes.len().min(16) };
        for c in &classes[..cls_lim] {
            let pub_str = if c.decl.pub_methods.is_empty() {
                String::new()
            } else {
                format!(" · {}", c.decl.pub_methods.join(", "))
            };
            lines.push(format!(
                "  {} : {} · {}{pub_str}",
                c.decl.name,
                c.decl.base,
                rel_slash(&root, &c.decl.file)
            ));
        }
        if !full && classes.len() > 16 {
            lines.push(format!(
                "  … +{} more (overview --full)",
                classes.len() - 16
            ));
        }
    }

    let test_asm: Vec<&str> = asmdefs.iter().filter(|a| a.test).map(|a| a.name.as_str()).collect();
    lines.push(format!(
        "tests: {test_count} in {}",
        if test_asm.is_empty() {
            "no test assembly (test --init creates one)".to_string()
        } else {
            test_asm.join(", ")
        }
    ));

    if let Some(s) = editor_status {
        let has_err = s.get_bool("hasCompileErrors").unwrap_or(false);
        let err_preview = if has_err {
            if let Some(arr) = s.get("compileErrors").and_then(|v| v.as_array()) {
                let first2: Vec<&str> = arr.iter().take(2).filter_map(|x| x.as_str()).collect();
                if first2.is_empty() {
                    String::new()
                } else {
                    let joined = first2.join(" | ");
                    let trunc: String = joined.chars().take(180).collect();
                    format!(" — {trunc}")
                }
            } else {
                String::new()
            }
        } else {
            String::new()
        };
        let batch = s.get_bool("batchMode").unwrap_or(false);
        let playing = s.get_bool("isPlaying").unwrap_or(false);
        let active_scene = s.get_str("activeScene").filter(|x| !x.is_empty());
        lines.push(format!(
            "Editor: open ({}), {}, {}{}",
            if batch { "headless" } else { "GUI" },
            if playing { "in Play" } else { "edit mode" },
            if has_err {
                format!("HAS COMPILE ERRORS (compile shows them){err_preview}")
            } else {
                "compiles".to_string()
            },
            active_scene.map(|sc| format!(", scene {sc}")).unwrap_or_default()
        ));
    } else {
        lines.push("Editor: not open (the first Unity command starts it headless)".to_string());
    }

    lines.push(
        "next: edit .cs + one scenario (play / wait / eval expect / shot) in the same message; scene changes: tree -> get -> set / edit (help edit)"
            .to_string(),
    );
    lines.join("\n")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn overview_matches_fixture() {
        let tmp = std::env::temp_dir().join(format!(
            "unitylab-rs-ov-{}",
            crate::bridge::random_hex(6)
        ));
        let w = |rel: &str, text: &str| {
            let p = tmp.join(rel);
            fs::create_dir_all(p.parent().unwrap()).unwrap();
            fs::write(p, text).unwrap();
        };
        w("ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 6000.3.25f1\n");
        w("ProjectSettings/ProjectSettings.asset", "PlayerSettings:\n  productName: Dodge Demo\n  activeInputHandler: 1\n");
        w("ProjectSettings/TagManager.asset", "TagManager:\r\n  serializedVersion: 3\r\n  tags:\r\n  - FirstTag\r\n  - BossTag\r\n  layers:\r\n  - Default\r\n  - TransparentFX\r\n  - Ignore Raycast\r\n  - \r\n  - Water\r\n  - UI\r\n  - LayerSix\r\n  - \r\n  - Player\r\n  m_SortingLayers:\r\n  - name: Default\r\n");
        w("Packages/manifest.json", r#"{"dependencies":{"com.unity.inputsystem":"1.11.2","com.unity.modules.ui":"1.0.0","com.cysharp.unitask":"2.5.0"}}"#);
        w("ProjectSettings/EditorBuildSettings.asset", "EditorBuildSettings:\n  m_Scenes:\n  - enabled: 1\n    path: Assets/Scenes/Main.unity\n    guid: 0\n");
        w("Assets/Scripts/Player.cs", "using UnityEngine;\npublic class Player : MonoBehaviour {\n  public void Jump(float h) {}\n  void Update() {}\n}\n");
        w("Assets/Scripts/Player.cs.meta", "fileFormatVersion: 2\nguid: aaaaaaaabbbbbbbbccccccccdddddddd\n");
        w("Assets/Scripts/Boss.cs", "public class Boss : Enemy {\n  public void Rage() {}\n}\n");
        w("Assets/Scripts/Enemy.cs", "using UnityEngine;\npublic class Enemy : MonoBehaviour {\n  public void Hit(int d) {}\n}\n");
        w("Assets/Scripts/Helpers.cs", "public static class Helpers { public static int Twice(int x) => 2 * x; }\n");
        w("Assets/Editor/Tool.cs", "using UnityEditor;\npublic class Tool : EditorWindow { public void Open() {} }\n");
        w("Assets/Tests/Tests.asmdef", r#"{"name":"Game.Tests","references":["UnityEngine.TestRunner"],"defineConstraints":["UNITY_INCLUDE_TESTS"]}"#);
        w("Assets/Tests/PlayerTests.cs", "using NUnit.Framework;\npublic class PlayerTests { [Test] public void A() {} [Test] public void B() {} }\n");
        w("Assets/UnityLab/Editor/BridgeServer.cs", "public class BridgeServer : UnityEngine.MonoBehaviour {}\n");
        w("Assets/Scenes/Main.unity", "%YAML 1.1\n--- !u!1 &100\nGameObject:\n  m_Name: Main Camera\n--- !u!4 &101\nTransform:\n  m_GameObject: {fileID: 100}\n  m_Father: {fileID: 0}\n--- !u!1 &200\nGameObject:\n  m_Name: Player\n--- !u!4 &201\nTransform:\n  m_GameObject: {fileID: 200}\n  m_Father: {fileID: 0}\n--- !u!114 &202\nMonoBehaviour:\n  m_GameObject: {fileID: 200}\n  m_Script: {fileID: 11500000, guid: aaaaaaaabbbbbbbbccccccccdddddddd, type: 3}\n--- !u!1 &300\nGameObject:\n  m_Name: Child\n--- !u!4 &301\nTransform:\n  m_GameObject: {fileID: 300}\n  m_Father: {fileID: 201}\n");

        let out = project_overview(&tmp, false, None);
        let _ = fs::remove_dir_all(&tmp);

        assert!(out.contains("# Dodge Demo · Unity 6000.3.25f1"));
        assert!(out.contains("input: Input System 1.11.2 only"));
        assert!(out.contains("com.cysharp.unitask"));
        assert!(!out.contains("com.unity.modules.ui"));
        assert!(out.contains("Assets/Scenes/Main.unity: Main Camera, Player"));
        assert!(!out.contains("Child"));
        assert!(out.contains("tags: FirstTag, BossTag"));
        assert!(out.contains("layers: 6:LayerSix, 8:Player"));
        assert!(out.contains("tests: 2 in Game.Tests"));
        assert!(out.contains("files (8; "));
        assert!(out.contains("  Assets/Scripts: Boss.cs, Enemy.cs, Helpers.cs, Player.cs"));
        let cls: Vec<&str> = out.lines().filter(|l| l.starts_with("  ") && l.contains(" : ")).collect();
        assert!(cls[0].starts_with("  Player : MonoBehaviour") && cls[0].contains("Jump"));
        assert!(cls.iter().any(|l| l.contains("Boss : Enemy")));
    }
}
