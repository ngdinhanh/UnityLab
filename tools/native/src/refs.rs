// Native Rust port of tools/refs.mjs — fast offline Unity GUID reference index.
// Compatible with Library/UnityLab/refs-cache.json (CACHE_VERSION = 3).

use std::collections::{BTreeMap, HashMap};
use std::fs::{self, File};
use std::io::Read;
use std::os::windows::fs::MetadataExt;
use std::path::{Path, PathBuf};
use std::time::Instant;

use crate::bridge::{data_dir, random_hex};
use crate::json::{parse_json, JsonValue};
use crate::overview::locale_cmp;

const CACHE_VERSION: i64 = 3;
const SNIFF_BYTES: usize = 4096;

const SCAN_EXTS: &[&str] = &[
    ".unity",
    ".prefab",
    ".asset",
    ".mat",
    ".controller",
    ".overridecontroller",
    ".anim",
    ".playable",
    ".mask",
    ".spriteatlas",
    ".spriteatlasv2",
    ".lighting",
    ".physicmaterial",
    ".physicsmaterial2d",
    ".guiskin",
    ".fontsettings",
    ".rendertexture",
    ".mixer",
    ".shadervariants",
    ".terrainlayer",
    ".brush",
    ".signal",
    ".preset",
    ".uxml",
    ".uss",
    ".tss",
    ".asmdef",
    ".asmref",
    ".flare",
    ".cubemap",
    ".giparams",
    ".shadergraph",
    ".shadersubgraph",
    ".vfx",
];

const SKIP_REF_DIRS: &[&str] = &["UnityLab", "LabCode.PsdUiBridge"];

fn builtin_component_name(guid: &str) -> Option<&'static str> {
    match guid {
        "fe87c0e1cc204ed48ad3b37840f39efc" => Some("Image"),
        "4e29b1a8efbd4b44bb3f3716e73f07ff" => Some("Button"),
        "5f7201a12d95ffc409449d95f23cf332" => Some("Text"),
        "1aa08ab6e0800fa44ae55d278d1423e3" => Some("ScrollRect"),
        "31a19414c41e5ae4aae2af33fee712f6" => Some("Mask"),
        "3312d7739989d2b4e91e6f49d60f11cf" => Some("RectMask2D"),
        "306cc8c2b49d7114eaa3623786fc2126" => Some("HorizontalLayoutGroup"),
        "59f8146938fff824cb5fd77236b75775" => Some("VerticalLayoutGroup"),
        "8a8695521f0d02e499716fee06008813" => Some("GridLayoutGroup"),
        "3245ec927659c4140ac4f8d174035188" => Some("ContentSizeFitter"),
        "67db9e8f0e2ae9c40bc1e2b64352a6b4" => Some("Slider"),
        "9085046f02f69544eb97fd06b6048fe2" => Some("Toggle"),
        "0d0b652f32a2cc243917e4028fa0f046" => Some("Selectable"),
        "76c392e42b5098c458856cdf6ecaaaa1" => Some("EventSystem"),
        "4f231c4fb786f3946a6b90b886c48677" => Some("StandaloneInputModule"),
        "f4688fdb7df04437aeb418b961361dc5" => Some("TextMeshProUGUI"),
        "9541d86e2fd84c1d9990edf0852d74ab" => Some("TextMeshPro"),
        "1344c3c82d62a2a41a3576d8abb8e3ea" => Some("TMP_InputField"),
        "7b743370ac3e4ec2a1668f5455a8ef8a" => Some("TMP_Dropdown"),
        _ => None,
    }
}

fn class_label(cls: i32) -> Option<&'static str> {
    match cls {
        1 => Some("GameObject"),
        4 => Some("Transform"),
        224 => Some("RectTransform"),
        114 => Some("MonoBehaviour"),
        1001 => Some("PrefabInstance"),
        23 => Some("MeshRenderer"),
        212 => Some("SpriteRenderer"),
        95 => Some("Animator"),
        82 => Some("AudioSource"),
        _ => None,
    }
}

fn is_hex_lower(b: u8) -> bool {
    matches!(b, b'0'..=b'9' | b'a'..=b'f')
}

fn is_hex_any(b: u8) -> bool {
    matches!(b, b'0'..=b'9' | b'a'..=b'f' | b'A'..=b'F')
}

fn read_meta_guid(abs: &Path) -> Option<String> {
    let mut f = File::open(abs).ok()?;
    let mut buf = [0u8; 256];
    let n = f.read(&mut buf).ok()?;
    let head = String::from_utf8_lossy(&buf[..n]);
    if let Some(g) = find_meta_guid(&head) {
        return Some(g);
    }
    if n < buf.len() {
        return None;
    }
    let full = fs::read_to_string(abs).ok()?;
    find_meta_guid(&full)
}

fn find_meta_guid(s: &str) -> Option<String> {
    let needle = "guid: ";
    let mut rest = s;
    while let Some(idx) = rest.find(needle) {
        let after = &rest[idx + needle.len()..];
        if after.len() >= 32 && after.as_bytes()[..32].iter().all(|&b| is_hex_lower(b)) {
            return Some(after[..32].to_string());
        }
        rest = after;
    }
    None
}

fn walk_refs(dir: &Path, out: &mut Vec<(PathBuf, bool, fs::Metadata)>, depth: usize) {
    let Ok(rd) = fs::read_dir(dir) else { return };
    for e in rd.flatten() {
        let name = e.file_name().to_string_lossy().into_owned();
        if name.starts_with('.') || name.ends_with('~') {
            continue;
        }
        if depth == 0 && SKIP_REF_DIRS.contains(&name.as_str()) {
            continue;
        }
        let p = e.path();
        let is_dir = e.file_type().map(|t| t.is_dir()).unwrap_or(false);
        if is_dir {
            walk_refs(&p, out, depth + 1);
        } else {
            let lower = name.to_ascii_lowercase();
            let is_meta = lower.ends_with(".meta");
            let wanted = is_meta
                || lower
                    .rfind('.')
                    .map(|dot| SCAN_EXTS.contains(&&lower[dot..]))
                    .unwrap_or(false);
            if wanted {
                if let Ok(st) = e.metadata() {
                    out.push((p, is_meta, st));
                }
            }
        }
    }
}

fn format_mtime_ms_ecma(ms: f64) -> String {
    let frac = ms.fract();
    if frac == 0.0 {
        return format!("{}", ms as u64);
    }
    // ECMA-262 Number::toString breaks exact 4-decimal midpoint ties (odd multiples of 1/32
    // ending in ...25, i.e. (4k+1)/32) toward EVEN (...2), whereas Rust Display breaks away (...3).
    let s32 = frac * 32.0;
    if s32.fract() == 0.0 {
        let idx = s32 as u32;
        if idx % 4 == 1 {
            let d4 = (frac * 10_000.0).floor() as u32;
            return format!("{}.{d4:04}", ms.floor() as u64);
        }
    }
    format!("{ms}")
}

fn format_mtime_stamp(meta: &fs::Metadata) -> String {
    let ft = meta.last_write_time();
    let ticks = ft.saturating_sub(116_444_736_000_000_000);
    // Match libuv/Node fs.statSync().mtimeMs bit-for-bit: sec * 1e3 + nsec / 1e6
    let sec = (ticks / 10_000_000) as f64;
    let nsec = ((ticks % 10_000_000) * 100) as f64;
    let ms = sec * 1000.0 + nsec / 1_000_000.0;
    let size = meta.len();
    format!("{}:{size}", format_mtime_ms_ecma(ms))
}

/// Fast byte scanner matching /(?:guid:\s*|guid=|GUID:)([0-9a-fA-F]{32})/g
fn scan_guids(bytes: &[u8]) -> BTreeMap<String, u64> {
    let mut map = BTreeMap::new();
    let len = bytes.len();
    let mut i = 0usize;
    while i + 37 <= len {
        let b = bytes[i];
        if b == b'g' && i + 5 <= len && &bytes[i..i + 4] == b"guid" {
            let sep = bytes[i + 4];
            if sep == b':' {
                let mut p = i + 5;
                while p < len && bytes[p].is_ascii_whitespace() {
                    p += 1;
                }
                if p + 32 <= len && bytes[p..p + 32].iter().all(|&c| is_hex_any(c)) {
                    let g = std::str::from_utf8(&bytes[p..p + 32])
                        .unwrap()
                        .to_ascii_lowercase();
                    *map.entry(g).or_insert(0) += 1;
                    i = p + 32;
                    continue;
                }
            } else if sep == b'=' {
                let p = i + 5;
                if p + 32 <= len && bytes[p..p + 32].iter().all(|&c| is_hex_any(c)) {
                    let g = std::str::from_utf8(&bytes[p..p + 32])
                        .unwrap()
                        .to_ascii_lowercase();
                    *map.entry(g).or_insert(0) += 1;
                    i = p + 32;
                    continue;
                }
            }
        } else if b == b'G' && i + 5 <= len && &bytes[i..i + 5] == b"GUID:" {
            let p = i + 5;
            if p + 32 <= len && bytes[p..p + 32].iter().all(|&c| is_hex_any(c)) {
                let g = std::str::from_utf8(&bytes[p..p + 32])
                    .unwrap()
                    .to_ascii_lowercase();
                *map.entry(g).or_insert(0) += 1;
                i = p + 32;
                continue;
            }
        }
        i += 1;
    }
    map
}

#[derive(Clone)]
struct CachedMeta {
    stamp: String,
    guid: Option<String>,
}

#[derive(Clone)]
pub struct CachedFile {
    stamp: String,
    binary: bool,
    guids: BTreeMap<String, u64>,
}

pub struct RefIndexStats {
    pub ms: u64,
    pub metas: usize,
    pub files: usize,
    pub read_meta: usize,
    pub read_files: usize,
    pub mb: f64,
}

pub struct RefIndex {
    pub guid_to_path: HashMap<String, String>,
    pub path_to_guid: HashMap<String, String>,
    pub files: HashMap<String, CachedFile>,
    pub stats: RefIndexStats,
}

fn load_cache(cache_file: &Path) -> (HashMap<String, CachedMeta>, HashMap<String, CachedFile>) {
    let mut metas = HashMap::new();
    let mut files = HashMap::new();
    let Ok(raw) = fs::read_to_string(cache_file) else { return (metas, files) };
    let Ok(v) = parse_json(&raw) else { return (metas, files) };
    if v.get_i64("version") != Some(CACHE_VERSION) {
        return (metas, files);
    }
    if let Some(m_obj) = v.get("metas").and_then(|x| x.as_object()) {
        for (k, val) in m_obj {
            let Some(stamp) = val.get_str("stamp") else { continue };
            let guid = val.get_str("guid").map(|s| s.to_string());
            metas.insert(
                k.clone(),
                CachedMeta {
                    stamp: stamp.to_string(),
                    guid,
                },
            );
        }
    }
    if let Some(f_obj) = v.get("files").and_then(|x| x.as_object()) {
        for (k, val) in f_obj {
            let Some(stamp) = val.get_str("stamp") else { continue };
            let binary = val.get_bool("binary").unwrap_or(false);
            let mut guids = BTreeMap::new();
            if let Some(g_obj) = val.get("guids").and_then(|x| x.as_object()) {
                for (gk, gv) in g_obj {
                    if let Some(cnt) = gv.as_i64() {
                        if cnt > 0 {
                            guids.insert(gk.clone(), cnt as u64);
                        }
                    }
                }
            }
            files.insert(
                k.clone(),
                CachedFile {
                    stamp: stamp.to_string(),
                    binary,
                    guids,
                },
            );
        }
    }
    (metas, files)
}

fn save_cache(
    cache_file: &Path,
    metas: &HashMap<String, CachedMeta>,
    files: &HashMap<String, CachedFile>,
) {
    if let Some(parent) = cache_file.parent() {
        let _ = fs::create_dir_all(parent);
    }
    let m_entries: Vec<(String, JsonValue)> = metas
        .iter()
        .map(|(k, v)| {
            (
                k.clone(),
                JsonValue::obj(vec![
                    ("stamp", JsonValue::Str(v.stamp.clone())),
                    (
                        "guid",
                        match &v.guid {
                            Some(g) => JsonValue::Str(g.clone()),
                            None => JsonValue::Null,
                        },
                    ),
                ]),
            )
        })
        .collect();
    let f_entries: Vec<(String, JsonValue)> = files
        .iter()
        .map(|(k, v)| {
            let g_entries: Vec<(String, JsonValue)> = v
                .guids
                .iter()
                .map(|(gk, &cnt)| (gk.clone(), JsonValue::Int(cnt as i64)))
                .collect();
            let mut obj = vec![("stamp", JsonValue::Str(v.stamp.clone()))];
            if v.binary {
                obj.push(("binary", JsonValue::Bool(true)));
            }
            obj.push(("guids", JsonValue::Object(g_entries)));
            (k.clone(), JsonValue::obj(obj))
        })
        .collect();
    let root = JsonValue::obj(vec![
        ("version", JsonValue::Int(CACHE_VERSION)),
        ("metas", JsonValue::Object(m_entries)),
        ("files", JsonValue::Object(f_entries)),
    ]);
    let json_text = root.to_compact_string();
    let tmp = PathBuf::from(format!(
        "{}.{}.{}.tmp",
        cache_file.display(),
        std::process::id(),
        random_hex(4)
    ));
    if fs::write(&tmp, json_text.as_bytes()).is_ok() {
        if fs::rename(&tmp, cache_file).is_err() {
            let _ = fs::write(cache_file, json_text.as_bytes());
            let _ = fs::remove_file(&tmp);
        }
    }
}

pub fn build_index(project: &Path, cache_override: Option<&Path>) -> RefIndex {
    let t0 = Instant::now();
    let default_cache = data_dir(project).join("refs-cache.json");
    let cache_file = cache_override.unwrap_or(&default_cache);
    let (old_metas, old_files) = load_cache(cache_file);

    let mut all = Vec::new();
    walk_refs(&project.join("Assets"), &mut all, 0);
    let pkgs = project.join("Packages");
    if pkgs.is_dir() {
        walk_refs(&pkgs, &mut all, 0);
    }

    let mut metas: HashMap<String, CachedMeta> = HashMap::with_capacity(all.len());
    let mut files: HashMap<String, CachedFile> = HashMap::new();
    let mut read_meta = 0usize;
    let mut read_files = 0usize;
    let mut bytes_read = 0usize;
    let mut sniff_buf = [0u8; SNIFF_BYTES];

    for (abs, is_meta, st) in all {
        let rel = abs
            .strip_prefix(project)
            .map(|r| r.to_string_lossy().replace('\\', "/"))
            .unwrap_or_else(|_| abs.to_string_lossy().replace('\\', "/"));
        let stamp = format_mtime_stamp(&st);

        if is_meta {
            if let Some(old) = old_metas.get(&rel) {
                if old.stamp == stamp {
                    metas.insert(rel, old.clone());
                    continue;
                }
            }
            metas.insert(
                rel,
                CachedMeta {
                    stamp,
                    guid: read_meta_guid(&abs),
                },
            );
            read_meta += 1;
            continue;
        }

        if let Some(old) = old_files.get(&rel) {
            if old.stamp == stamp {
                files.insert(rel, old.clone());
                continue;
            }
        }

        // Sniff first 4 KB for NUL byte before reading potentially large binary assets
        let sniff_len = match File::open(&abs) {
            Ok(mut f) => {
                let want = (st.len() as usize).min(SNIFF_BYTES);
                let mut got = 0usize;
                while got < want {
                    match f.read(&mut sniff_buf[got..want]) {
                        Ok(0) => break,
                        Ok(n) => got += n,
                        Err(_) => {
                            got = usize::MAX;
                            break;
                        }
                    }
                }
                if got == usize::MAX {
                    continue;
                }
                got
            }
            Err(_) => continue,
        };
        read_files += 1;
        if sniff_len > 0 && sniff_buf[..sniff_len].contains(&0) {
            bytes_read += sniff_len;
            files.insert(
                rel,
                CachedFile {
                    stamp,
                    binary: true,
                    guids: BTreeMap::new(),
                },
            );
            continue;
        }

        let guids = if (st.len() as usize) <= sniff_len {
            bytes_read += sniff_len;
            scan_guids(&sniff_buf[..sniff_len])
        } else {
            match fs::read(&abs) {
                Ok(buf) => {
                    bytes_read += buf.len();
                    scan_guids(&buf)
                }
                Err(_) => continue,
            }
        };
        files.insert(
            rel,
            CachedFile {
                stamp,
                binary: false,
                guids,
            },
        );
    }

    let changed = read_meta + read_files > 0
        || old_metas.len() != metas.len()
        || old_files.len() != files.len();
    if changed {
        save_cache(cache_file, &metas, &files);
    }

    let mut guid_to_path = HashMap::with_capacity(metas.len());
    let mut path_to_guid = HashMap::with_capacity(metas.len());
    for (m, v) in &metas {
        if let Some(ref g) = v.guid {
            if let Some(asset) = m.strip_suffix(".meta") {
                guid_to_path.insert(g.clone(), asset.to_string());
                path_to_guid.insert(asset.to_ascii_lowercase(), g.clone());
            }
        }
    }

    let mb_raw = (bytes_read as f64) / 1_048_576.0;
    let mb = (mb_raw * 10.0).round() / 10.0;
    let files_count = files.len();
    RefIndex {
        guid_to_path,
        path_to_guid,
        files,
        stats: RefIndexStats {
            ms: t0.elapsed().as_millis() as u64,
            metas: metas.len(),
            files: files_count,
            read_meta,
            read_files,
            mb,
        },
    }
}

fn resolve_target(idx: &RefIndex, target: &str) -> Result<(String, Option<String>), String> {
    let t = target.trim().replace('\\', "/");
    if t.is_empty() {
        return Err("target required: asset path \"Assets/...\", GUID, or script class name".to_string());
    }
    if t.len() == 32 && t.as_bytes().iter().all(|&b| is_hex_any(b)) {
        let low = t.to_ascii_lowercase();
        let p = idx.guid_to_path.get(&low).cloned();
        return Ok((low, p));
    }
    if t.starts_with("Assets/") || t.starts_with("Packages/") {
        let low = t.to_ascii_lowercase();
        let g = idx
            .path_to_guid
            .get(&low)
            .ok_or_else(|| format!("{t} not found (or its .meta is missing)"))?;
        return Ok((g.clone(), idx.guid_to_path.get(g).cloned()));
    }
    let suffix_cs = format!("/{}.cs", t.to_ascii_lowercase());
    let mut cs_hits: Vec<(&String, &String)> = idx
        .guid_to_path
        .iter()
        .filter(|(_, p)| p.to_ascii_lowercase().ends_with(&suffix_cs))
        .collect();
    cs_hits.sort_by(|a, b| a.1.cmp(b.1));
    if cs_hits.len() == 1 {
        return Ok((cs_hits[0].0.clone(), Some(cs_hits[0].1.clone())));
    }
    if cs_hits.len() > 1 {
        let list: Vec<&str> = cs_hits.iter().map(|(_, p)| p.as_str()).collect();
        return Err(format!("several {t}.cs files: {} (pass a path)", list.join(", ")));
    }
    let t_low = t.to_ascii_lowercase();
    let mut by_name: Vec<(&String, &String)> = idx
        .guid_to_path
        .iter()
        .filter(|(_, p)| {
            let base = p.rsplit('/').next().unwrap_or(p.as_str());
            let stem = match base.rfind('.') {
                Some(dot) if dot > 0 => &base[..dot],
                _ => base,
            };
            stem.to_ascii_lowercase() == t_low
        })
        .collect();
    by_name.sort_by(|a, b| a.1.cmp(b.1));
    if by_name.len() == 1 {
        return Ok((by_name[0].0.clone(), Some(by_name[0].1.clone())));
    }
    if by_name.len() > 1 {
        let shown: Vec<&str> = by_name.iter().take(10).map(|(_, p)| p.as_str()).collect();
        let more = if by_name.len() > 10 { " …" } else { "" };
        return Err(format!(
            "name {t} matches several assets: {}{more} (pass a path)",
            shown.join(", ")
        ));
    }
    Err(format!("asset / script {t} not found"))
}

fn parse_file_id(part: &str, key: &str) -> Option<String> {
    let needle = format!("{key}: {{fileID: ");
    let idx = part.find(&needle)?;
    let rest = &part[idx + needle.len()..];
    let bytes = rest.as_bytes();
    let mut end = 0usize;
    if end < bytes.len() && bytes[end] == b'-' {
        end += 1;
    }
    let start = end;
    while end < bytes.len() && bytes[end].is_ascii_digit() {
        end += 1;
    }
    if end == start || end >= bytes.len() || bytes[end] != b'}' {
        return None;
    }
    Some(rest[..end].to_string())
}

fn parse_m_script_guid(body: &str) -> Option<String> {
    let idx = body.find("m_Script:")?;
    let rest = &body[idx + "m_Script:".len()..];
    let brace = rest.find('{')?;
    let line_end = rest[brace..].find('\n').unwrap_or(rest.len() - brace);
    let inside = &rest[brace..brace + line_end];
    let g_idx = inside.find("guid:")?;
    let after = inside[g_idx + 5..].trim_start();
    if after.len() >= 32 && after.as_bytes()[..32].iter().all(|&b| is_hex_any(b)) {
        Some(after[..32].to_ascii_lowercase())
    } else {
        None
    }
}

fn find_field_holding_guid(body: &str, guid: &str) -> Option<String> {
    for line in body.lines().skip(1) {
        let t = line.trim_start();
        let Some((lhs, rhs)) = t.split_once(':') else { continue };
        if lhs.is_empty() || !rhs.contains('{') {
            continue;
        }
        let first = lhs.as_bytes()[0];
        if !(first.is_ascii_alphabetic() || first == b'_') {
            continue;
        }
        if !lhs.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_') {
            continue;
        }
        let rhs_low = rhs.to_ascii_lowercase();
        if let Some(gpos) = rhs_low.find("guid:") {
            let after = rhs_low[gpos + 5..].trim_start();
            if after.starts_with(guid) && lhs != "m_Script" {
                return Some(lhs.to_string());
            }
        }
    }
    None
}

fn holders(abs: &Path, guid: &str, guid_to_path: &HashMap<String, String>, max: usize) -> Vec<String> {
    let Ok(text) = fs::read_to_string(abs) else { return Vec::new() };
    let mut go_names: HashMap<String, String> = HashMap::new();
    let mut tr_to_go: HashMap<String, String> = HashMap::new();
    let mut tr_parent: HashMap<String, String> = HashMap::new();
    let mut go_to_tr: HashMap<String, String> = HashMap::new();

    struct Hit<'a> {
        id: String,
        cls: i32,
        body: &'a str,
    }
    let mut hits: Vec<Hit> = Vec::new();

    for part in text.split("\n--- !u!") {
        let first_line = part.lines().next().unwrap_or("");
        let Some((cls_str, rest)) = first_line.split_once(" &") else { continue };
        let Ok(cls) = cls_str.parse::<i32>() else { continue };
        let id_end = rest
            .as_bytes()
            .iter()
            .enumerate()
            .take_while(|&(idx, &b)| (idx == 0 && b == b'-') || b.is_ascii_digit())
            .count();
        if id_end == 0 {
            continue;
        }
        let id = rest[..id_end].to_string();

        if cls == 1 {
            for line in part.lines().skip(1) {
                if let Some(nm) = line.trim_start().strip_prefix("m_Name: ") {
                    go_names.insert(id.clone(), nm.trim().to_string());
                    break;
                }
            }
        } else if cls == 4 || cls == 224 {
            if let Some(go_id) = parse_file_id(part, "m_GameObject") {
                tr_to_go.insert(id.clone(), go_id.clone());
                go_to_tr.insert(go_id, id.clone());
            }
            if let Some(father) = parse_file_id(part, "m_Father") {
                if father != "0" {
                    tr_parent.insert(id.clone(), father);
                }
            }
        }
        if part.contains(guid) {
            hits.push(Hit { id, cls, body: part });
        }
    }

    let full_path_of_go = |go_id: &str| -> String {
        let mut segs: Vec<&str> = Vec::new();
        let mut cur: Option<&str> = Some(go_id);
        for _ in 0..24 {
            let Some(gid) = cur else { break };
            if let Some(nm) = go_names.get(gid) {
                segs.push(nm.as_str());
            }
            let p_tr = go_to_tr.get(gid).and_then(|tr| tr_parent.get(tr));
            cur = p_tr.and_then(|pt| tr_to_go.get(pt)).map(|s| s.as_str());
        }
        if !segs.is_empty() {
            segs.reverse();
            segs.join("/")
        } else {
            go_names
                .get(go_id)
                .cloned()
                .unwrap_or_else(|| "?".to_string())
        }
    };

    let mut out: Vec<String> = Vec::new();
    for d in hits {
        let who = if d.cls == 1 {
            full_path_of_go(&d.id)
        } else if d.cls == 1001 {
            let mut nm = None;
            let mut lines = d.body.lines();
            while let Some(line) = lines.next() {
                if line.trim() == "propertyPath: m_Name" {
                    if let Some(next_line) = lines.next() {
                        if let Some(v) = next_line.trim_start().strip_prefix("value: ") {
                            nm = Some(v.trim().to_string());
                        }
                    }
                    break;
                }
            }
            match nm {
                Some(n) if !n.is_empty() => format!("prefab instance {n}"),
                _ => "prefab instance".to_string(),
            }
        } else {
            let go = parse_file_id(d.body, "m_GameObject");
            let name = go
                .as_deref()
                .map(&full_path_of_go)
                .unwrap_or_else(|| "?".to_string());
            let comp_label = class_label(d.cls)
                .map(|s| s.to_string())
                .unwrap_or_else(|| format!("class {}", d.cls));
            let mut suffix = String::new();
            if d.cls == 114 {
                let sc_guid = parse_m_script_guid(d.body);
                let sc_name = sc_guid
                    .as_deref()
                    .and_then(|sg| {
                        if let Some(p) = guid_to_path.get(sg) {
                            let base = p.rsplit('/').next().unwrap_or(p.as_str());
                            Some(base.strip_suffix(".cs").unwrap_or(base).to_string())
                        } else {
                            builtin_component_name(sg).map(|s| s.to_string())
                        }
                    })
                    .unwrap_or_default();
                let field_name = find_field_holding_guid(d.body, guid).unwrap_or_default();
                if !field_name.is_empty() {
                    if !sc_name.is_empty() {
                        suffix = format!(" [{sc_name}.{field_name}]");
                    } else {
                        suffix = format!(" [{field_name}]");
                    }
                } else if !sc_name.is_empty() && sc_guid.as_deref() != Some(guid) {
                    suffix = format!(" [{sc_name}]");
                }
            }
            format!("{name} ({comp_label}){suffix}")
        };
        if !who.is_empty() && !out.contains(&who) {
            out.push(who);
        }
        if out.len() >= max {
            out.push("…".to_string());
            break;
        }
    }
    out
}

pub struct RefItem {
    pub path: Option<String>,
    pub guid: Option<String>,
    pub count: u64,
    pub objects: Option<Vec<String>>,
}

pub struct RefsResult {
    pub target: String,
    pub guid: String,
    pub mode: String,
    pub stats: RefIndexStats,
    pub total: usize,
    pub missing: Option<usize>,
    pub items: Vec<RefItem>,
}

impl RefsResult {
    pub fn to_json(&self) -> JsonValue {
        let mut entries = vec![
            ("ok", JsonValue::Bool(true)),
            ("target", JsonValue::Str(self.target.clone())),
            ("guid", JsonValue::Str(self.guid.clone())),
            ("mode", JsonValue::Str(self.mode.clone())),
            (
                "index",
                JsonValue::obj(vec![
                    ("ms", JsonValue::Int(self.stats.ms as i64)),
                    ("metas", JsonValue::Int(self.stats.metas as i64)),
                    ("files", JsonValue::Int(self.stats.files as i64)),
                    ("readMeta", JsonValue::Int(self.stats.read_meta as i64)),
                    ("readFiles", JsonValue::Int(self.stats.read_files as i64)),
                    (
                        "mb",
                        if self.stats.mb.fract() == 0.0 {
                            JsonValue::Int(self.stats.mb as i64)
                        } else {
                            JsonValue::Float(self.stats.mb)
                        },
                    ),
                ]),
            ),
            ("total", JsonValue::Int(self.total as i64)),
        ];
        if let Some(m) = self.missing {
            entries.push(("missing", JsonValue::Int(m as i64)));
        }
        let items_json: Vec<JsonValue> = self
            .items
            .iter()
            .map(|it| {
                let mut e = Vec::new();
                e.push((
                    "path",
                    match &it.path {
                        Some(p) => JsonValue::Str(p.clone()),
                        None => JsonValue::Null,
                    },
                ));
                if let Some(ref g) = it.guid {
                    e.push(("guid", JsonValue::Str(g.clone())));
                }
                e.push(("count", JsonValue::Int(it.count as i64)));
                if let Some(ref objs) = it.objects {
                    e.push((
                        "objects",
                        JsonValue::Array(objs.iter().map(|s| JsonValue::Str(s.clone())).collect()),
                    ));
                }
                JsonValue::obj(e)
            })
            .collect();
        entries.push(("items", JsonValue::Array(items_json)));
        JsonValue::obj(entries)
    }

    pub fn summary_lines(&self) -> Vec<String> {
        let s = &self.stats;
        let head = if self.mode == "uses" {
            let showing = if self.total > self.items.len() {
                format!(" (showing {})", self.items.len())
            } else {
                String::new()
            };
            let miss = match self.missing {
                Some(m) if m > 0 => format!(" ({m} GUIDs not in Assets: package / builtin / deleted)"),
                _ => String::new(),
            };
            format!("{} uses {} assets{showing}{miss}", self.target, self.total)
        } else {
            let showing = if self.total > self.items.len() {
                format!(" (showing {})", self.items.len())
            } else {
                String::new()
            };
            format!("{} files use {}{showing}", self.total, self.target)
        };
        let mut lines = vec![head];
        for it in &self.items {
            let cnt = if it.count > 1 {
                format!(" ×{}", it.count)
            } else {
                String::new()
            };
            if self.mode == "uses" {
                let label = match &it.path {
                    Some(p) => p.clone(),
                    None => format!("(missing) {}", it.guid.as_deref().unwrap_or("")),
                };
                lines.push(format!("  {label}{cnt}"));
            } else {
                let objs = match &it.objects {
                    Some(o) if !o.is_empty() => format!(" › {}", o.join(", ")),
                    _ => String::new(),
                };
                lines.push(format!("  {}{cnt}{objs}", it.path.as_deref().unwrap_or("")));
            }
        }
        let mb_str = if s.mb.fract() == 0.0 {
            format!("{}", s.mb as u64)
        } else {
            format!("{}", s.mb)
        };
        lines.push(format!(
            "-- index: {} files, {} .meta; reread {} files ({mb_str} MB) + {} .meta; {} ms",
            s.files, s.metas, s.read_files, s.read_meta, s.ms
        ));
        lines
    }
}

pub fn query_refs(
    project: &Path,
    target: &str,
    uses: bool,
    limit: usize,
    cache_override: Option<&Path>,
) -> Result<RefsResult, String> {
    let idx = build_index(project, cache_override);
    let (tgt_guid, tgt_path) = resolve_target(&idx, target)?;
    let target_display = tgt_path.clone().unwrap_or_else(|| tgt_guid.clone());
    let mode = if uses { "uses" } else { "users" }.to_string();

    if uses {
        let Some(ref p) = tgt_path else {
            return Err("null is not a text asset that holds references (scene, prefab, material, .asset...)".to_string());
        };
        let f = idx.files.get(p).ok_or_else(|| {
            format!("{p} is not a text asset that holds references (scene, prefab, material, .asset...)")
        })?;
        let mut all_items: Vec<(Option<String>, String, u64)> = f
            .guids
            .iter()
            .filter(|(g, _)| g.as_str() != tgt_guid.as_str())
            .map(|(g, &n)| (idx.guid_to_path.get(g).cloned(), g.clone(), n))
            .collect();
        all_items.sort_by(|a, b| {
            a.0.is_none()
                .cmp(&b.0.is_none())
                .then_with(|| locale_cmp(a.0.as_deref().unwrap_or(""), b.0.as_deref().unwrap_or("")))
        });
        let total = all_items.len();
        let missing = all_items.iter().filter(|x| x.0.is_none()).count();
        let items = all_items
            .into_iter()
            .take(limit)
            .map(|(p, g, count)| RefItem {
                path: p,
                guid: Some(g),
                count,
                objects: None,
            })
            .collect();
        return Ok(RefsResult {
            target: target_display,
            guid: tgt_guid,
            mode,
            stats: idx.stats,
            total,
            missing: Some(missing),
            items,
        });
    }

    let mut users: Vec<(String, u64)> = Vec::new();
    for (p, f) in &idx.files {
        if let Some(&n) = f.guids.get(&tgt_guid) {
            if n > 0 && tgt_path.as_deref() != Some(p.as_str()) {
                users.push((p.clone(), n));
            }
        }
    }
    users.sort_by(|a, b| locale_cmp(&a.0, &b.0));
    let total = users.len();
    let items = users
        .into_iter()
        .take(limit)
        .map(|(p, count)| {
            let lower = p.to_ascii_lowercase();
            let objects = if lower.ends_with(".unity") || lower.ends_with(".prefab") {
                Some(holders(&project.join(&p), &tgt_guid, &idx.guid_to_path, 8))
            } else {
                None
            };
            RefItem {
                path: Some(p),
                guid: None,
                count,
                objects,
            }
        })
        .collect();

    Ok(RefsResult {
        target: target_display,
        guid: tgt_guid,
        mode,
        stats: idx.stats,
        total,
        missing: None,
        items,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn refs_binary_sniff_and_builtin_holders() {
        let proj = std::env::temp_dir().join(format!("unitylab-rs-refs-{}", random_hex(6)));
        fs::create_dir_all(proj.join("Assets/Scenes")).unwrap();
        fs::create_dir_all(proj.join("Assets/UI")).unwrap();
        fs::create_dir_all(proj.join("ProjectSettings")).unwrap();
        fs::create_dir_all(proj.join("Library/UnityLab")).unwrap();
        fs::write(proj.join("ProjectSettings/ProjectVersion.txt"), "m_EditorVersion: 6000.3.25f1\n").unwrap();

        let sprite_guid = "11112222333344445555666677778888";
        let font_guid = "9999aaaabbbbccccddddeeeeffff0000";
        let image_guid = "fe87c0e1cc204ed48ad3b37840f39efc";
        let tmp_guid = "f4688fdb7df04437aeb418b961361dc5";

        fs::write(proj.join("Assets/UI/HeroIcon.png"), "png").unwrap();
        fs::write(proj.join("Assets/UI/HeroIcon.png.meta"), format!("fileFormatVersion: 2\nguid: {sprite_guid}\n")).unwrap();
        fs::write(proj.join("Assets/UI/MainFont.asset"), "font").unwrap();
        fs::write(proj.join("Assets/UI/MainFont.asset.meta"), format!("fileFormatVersion: 2\nguid: {font_guid}\n")).unwrap();

        // 2 MB binary file with NUL inside first 4 KB + sprite_guid past 1 MB
        let mut big = vec![b'A'; 2 * 1024 * 1024];
        big[128] = 0;
        let fake = format!("guid: {sprite_guid}");
        big[1024 * 1024..1024 * 1024 + fake.len()].copy_from_slice(fake.as_bytes());
        fs::write(proj.join("Assets/BigBinary.asset"), &big).unwrap();
        fs::write(proj.join("Assets/BigBinary.asset.meta"), "fileFormatVersion: 2\nguid: cdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcd\n").unwrap();

        let scene = format!(
            "%YAML 1.1\n\
--- !u!1 &10\nGameObject:\n  m_Name: PlayButton\n\
--- !u!224 &11\nRectTransform:\n  m_GameObject: {{fileID: 10}}\n  m_Father: {{fileID: 0}}\n\
--- !u!114 &12\nMonoBehaviour:\n  m_GameObject: {{fileID: 10}}\n  m_Script: {{fileID: 11500000, guid: {image_guid}, type: 3}}\n  m_Sprite: {{fileID: 21300000, guid: {sprite_guid}, type: 3}}\n\
--- !u!1 &20\nGameObject:\n  m_Name: TitleLabel\n\
--- !u!224 &21\nRectTransform:\n  m_GameObject: {{fileID: 20}}\n  m_Father: {{fileID: 11}}\n\
--- !u!114 &22\nMonoBehaviour:\n  m_GameObject: {{fileID: 20}}\n  m_Script: {{fileID: 11500000, guid: {tmp_guid}, type: 3}}\n  m_fontAsset: {{fileID: 11400000, guid: {font_guid}, type: 2}}\n"
        );
        fs::write(proj.join("Assets/Scenes/HUD.unity"), scene).unwrap();
        fs::write(proj.join("Assets/Scenes/HUD.unity.meta"), "fileFormatVersion: 2\nguid: eeeeeeeeffffffff0000000011111111\n").unwrap();

        let cache = proj.join("Library/UnityLab/refs-cache.json");
        let r_sprite = query_refs(&proj, "Assets/UI/HeroIcon.png", false, 100, Some(&cache)).unwrap();
        assert_eq!(r_sprite.total, 1);
        assert!(r_sprite.stats.mb < 0.1);
        assert!(r_sprite.items[0]
            .objects
            .as_ref()
            .unwrap()
            .iter()
            .any(|o| o.contains("PlayButton (MonoBehaviour) [Image.m_Sprite]")));

        let r_tmp = query_refs(&proj, tmp_guid, false, 100, Some(&cache)).unwrap();
        assert_eq!(r_tmp.total, 1);
        assert!(r_tmp.items[0]
            .objects
            .as_ref()
            .unwrap()
            .iter()
            .any(|o| o.contains("PlayButton/TitleLabel (MonoBehaviour)")));

        let r_font = query_refs(&proj, "Assets/UI/MainFont.asset", false, 100, Some(&cache)).unwrap();
        assert!(r_font.items[0]
            .objects
            .as_ref()
            .unwrap()
            .iter()
            .any(|o| o.contains("[TextMeshProUGUI.m_fontAsset]")));

        let _ = fs::remove_dir_all(&proj);
    }
}
