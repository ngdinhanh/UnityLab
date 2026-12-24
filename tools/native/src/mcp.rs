// Native Rust MCP Server (`unitylab.exe mcp`) — zero-dep stdio JSON-RPC 2.0 server.
// Instant ~5 ms startup & ~3 MB RAM vs ~70 MB Node. Executes 28+ migrated tools,
// schemas, resources, prompts, RQL filtering, and error classification directly in-process
// in Rust; lazily spawns a single Node `tools/mcp.mjs` worker ONLY if an unmigrated tool
// (e.g. unity_scenario, unity_test, unity_up, unity_watch, unity_trace, unity_worker,
// unity_lab, unity_new, unity_queue, or complex shot/compile/auto-up/licensed) is called.

use std::collections::HashSet;
use std::env;
use std::fs;
use std::io::{self, BufRead, BufReader, Write};
use std::path::{Path, PathBuf};
use std::process::{Child, ChildStdin, ChildStdout, Command, Stdio};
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
use crate::errcodes::{describe_error, error_next_lines};
use crate::formatters::{
    check_summary, code_intel_summary, demangle, empty_logs_note, input_summary, plural,
    profile_summary, readable_stack, reload_summary, time_summary, ui_summary,
};
use crate::hotpatch;
use crate::json::{parse_json, JsonValue};
use crate::overview;
use crate::refs;
use crate::usage;
use crate::{find_node_exe, find_up_unity, is_unity_proj, lexical_resolve};

const CATALOG_JSON: &str = include_str!("../mcp_catalog.json");

const TOOL_GROUP_NAMES: [&str; 5] = [
    "time_input",
    "trace_watch",
    "profiler_spatial",
    "editor_ops",
    "multi_session",
];

const RQL_COLLECTION_KEYS: [&str; 13] = [
    "items",
    "visible",
    "culled",
    "renderers",
    "textures",
    "meshes",
    "materials",
    "shaders",
    "lights",
    "volumes",
    "features",
    "corners",
    "entries",
];

// ---------- Zero-Dep Base64 Encoder ----------

const B64_TABLE: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

fn base64_encode(data: &[u8]) -> String {
    let mut out = String::with_capacity(((data.len() + 2) / 3) * 4);
    let mut i = 0;
    while i + 3 <= data.len() {
        let n = ((data[i] as u32) << 16) | ((data[i + 1] as u32) << 8) | (data[i + 2] as u32);
        out.push(B64_TABLE[((n >> 18) & 63) as usize] as char);
        out.push(B64_TABLE[((n >> 12) & 63) as usize] as char);
        out.push(B64_TABLE[((n >> 6) & 63) as usize] as char);
        out.push(B64_TABLE[(n & 63) as usize] as char);
        i += 3;
    }
    let rem = data.len() - i;
    if rem == 1 {
        let n = (data[i] as u32) << 16;
        out.push(B64_TABLE[((n >> 18) & 63) as usize] as char);
        out.push(B64_TABLE[((n >> 12) & 63) as usize] as char);
        out.push('=');
        out.push('=');
    } else if rem == 2 {
        let n = ((data[i] as u32) << 16) | ((data[i + 1] as u32) << 8);
        out.push(B64_TABLE[((n >> 18) & 63) as usize] as char);
        out.push(B64_TABLE[((n >> 12) & 63) as usize] as char);
        out.push(B64_TABLE[((n >> 6) & 63) as usize] as char);
        out.push('=');
    }
    out
}

// ---------- RQL Field Filter (exact port of tools/mcp.mjs:applyRqlFields) ----------

fn pick_object_fields(item: &JsonValue, wanted: &HashSet<&str>) -> JsonValue {
    let Some(entries) = item.as_object() else {
        return item.clone();
    };
    let mut out = Vec::new();
    for (k, v) in entries {
        if wanted.contains(k.as_str()) {
            out.push((k.clone(), v.clone()));
        }
    }
    JsonValue::Object(out)
}

fn apply_rql_fields(obj: &JsonValue, fields: &[String]) -> JsonValue {
    if obj.as_object().is_none() || fields.is_empty() {
        return obj.clone();
    }
    let wanted: Vec<&str> = fields
        .iter()
        .map(|s| s.trim())
        .filter(|s| !s.is_empty())
        .collect();
    if wanted.is_empty() {
        return obj.clone();
    }
    let wanted_set: HashSet<&str> = wanted.iter().copied().collect();
    let mut out = JsonValue::Object(Vec::new());
    for mk in ["ok", "mode", "screen", "count", "playing", "ms", "totalMs"] {
        if let Some(v) = obj.get(mk) {
            out.set(mk, v.clone());
        }
    }
    for &k in &wanted {
        if let Some(v) = obj.get(k) {
            out.set(k, v.clone());
        }
    }
    for col_key in RQL_COLLECTION_KEYS {
        if let Some(arr) = obj.get(col_key).and_then(|v| v.as_array()) {
            let mapped: Vec<JsonValue> = arr
                .iter()
                .map(|el| pick_object_fields(el, &wanted_set))
                .collect();
            out.set(col_key, JsonValue::Array(mapped));
        }
    }
    if !wanted_set.contains("text") {
        out.remove("text");
    }
    out
}

// ---------- Catalog & Tool Visibility ----------

struct McpCatalog {
    instructions: String,
    full_tools: Vec<JsonValue>,
    compact_tools: Vec<JsonValue>,
    compact_tools_with_shared: Vec<JsonValue>,
    tool_groups: JsonValue,
    resources: JsonValue,
    resource_templates: JsonValue,
    prompts: JsonValue,
    help_docs: JsonValue,
}

impl McpCatalog {
    fn load() -> Result<Self, String> {
        let root = parse_json(CATALOG_JSON)?;
        Ok(Self {
            instructions: root.get_str("instructions").unwrap_or("").to_string(),
            full_tools: root
                .get("fullTools")
                .and_then(|v| v.as_array())
                .map(|a| a.to_vec())
                .unwrap_or_default(),
            compact_tools: root
                .get("compactTools")
                .and_then(|v| v.as_array())
                .map(|a| a.to_vec())
                .unwrap_or_default(),
            compact_tools_with_shared: root
                .get("compactToolsWithShared")
                .and_then(|v| v.as_array())
                .map(|a| a.to_vec())
                .unwrap_or_default(),
            tool_groups: root
                .get("toolGroups")
                .cloned()
                .unwrap_or_else(|| JsonValue::Object(Vec::new())),
            resources: root
                .get("resources")
                .cloned()
                .unwrap_or_else(|| JsonValue::Array(Vec::new())),
            resource_templates: root
                .get("resourceTemplates")
                .cloned()
                .unwrap_or_else(|| JsonValue::Array(Vec::new())),
            prompts: root
                .get("prompts")
                .cloned()
                .unwrap_or_else(|| JsonValue::Array(Vec::new())),
            help_docs: root
                .get("helpDocs")
                .cloned()
                .unwrap_or_else(|| JsonValue::Object(Vec::new())),
        })
    }

    fn has_tool(&self, name: &str) -> bool {
        self.full_tools
            .iter()
            .any(|t| t.get_str("name") == Some(name))
    }

    fn find_full_tool(&self, name: &str) -> Option<&JsonValue> {
        self.full_tools
            .iter()
            .find(|t| t.get_str("name") == Some(name))
    }

    fn visible_tools(&self, enabled_groups: &HashSet<String>) -> Vec<JsonValue> {
        let prof = env::var("UNITYLAB_MCP_PROFILE")
            .unwrap_or_else(|_| "compact".to_string())
            .trim()
            .to_ascii_lowercase();
        if prof == "full" {
            return self.full_tools.clone();
        }
        let keep_shared = enabled_groups.contains("multi_session");
        let core_list = if keep_shared {
            &self.compact_tools_with_shared
        } else {
            &self.compact_tools
        };
        let mut allowed_extra: HashSet<&str> = HashSet::new();
        for g in enabled_groups {
            if let Some(arr) = self.tool_groups.get(g).and_then(|v| v.as_array()) {
                for name in arr {
                    if let Some(s) = name.as_str() {
                        allowed_extra.insert(s);
                    }
                }
            }
        }
        if allowed_extra.is_empty() {
            return core_list.clone();
        }
        // Preserve exact full_tools ordering (matching tools/mcp.mjs:visibleTools)
        let mut out = Vec::with_capacity(core_list.len() + allowed_extra.len());
        for ft in &self.full_tools {
            let Some(name) = ft.get_str("name") else {
                continue;
            };
            if let Some(ct) = core_list.iter().find(|t| t.get_str("name") == Some(name)) {
                out.push(ct.clone());
            } else if allowed_extra.contains(name) {
                out.push(ft.clone());
            }
        }
        out
    }
}

// ---------- Formatting Helpers for MCP ----------

fn schema_type_label(s: &JsonValue) -> String {
    if let Some(en) = s.get("enum").and_then(|v| v.as_array()) {
        return en
            .iter()
            .map(|v| v.to_compact_string())
            .collect::<Vec<_>>()
            .join("|");
    }
    if let Some(ao) = s.get("anyOf").and_then(|v| v.as_array()) {
        return ao
            .iter()
            .map(schema_type_label)
            .collect::<Vec<_>>()
            .join("|");
    }
    if s.get_str("type") == Some("array") {
        let inner = s
            .get("items")
            .map(schema_type_label)
            .unwrap_or_else(|| "any".to_string());
        return format!("{inner}[]");
    }
    s.get_str("type").unwrap_or("object").to_string()
}

fn format_tool_signature(tool: &JsonValue) -> String {
    let name = tool.get_str("name").unwrap_or("");
    let desc = tool.get_str("description").unwrap_or("");
    let schema = tool.get("inputSchema");
    let req_set: HashSet<&str> = schema
        .and_then(|s| s.get("required"))
        .and_then(|v| v.as_array())
        .map(|a| a.iter().filter_map(|x| x.as_str()).collect())
        .unwrap_or_default();
    let mut params = Vec::new();
    if let Some(props) = schema
        .and_then(|s| s.get("properties"))
        .and_then(|v| v.as_object())
    {
        for (k, v) in props {
            if k == "session" || k == "noWait" {
                continue;
            }
            let mark = if req_set.contains(k.as_str()) { "*" } else { "?" };
            params.push(format!("{k}{mark}: {}", schema_type_label(v)));
        }
    }
    format!("- {name}({}) — {desc}", params.join(", "))
}

fn push_captioned_image(content: &mut Vec<JsonValue>, file: &Path) -> bool {
    let ext = file
        .extension()
        .map(|e| e.to_string_lossy().to_ascii_lowercase())
        .unwrap_or_default();
    if !matches!(ext.as_str(), "png" | "jpg" | "jpeg") {
        return false;
    }
    let Ok(bytes) = fs::read(file) else {
        return false;
    };
    if bytes.is_empty() || bytes.len() >= 5 * 1024 * 1024 {
        return false;
    }
    let base = file
        .file_name()
        .map(|n| n.to_string_lossy().into_owned())
        .unwrap_or_else(|| "shot.png".to_string());
    let lower = base.to_ascii_lowercase();
    let tag = if lower.ends_with(".annotated.png") {
        "Set-of-Mark annotated"
    } else if lower.ends_with(".diff.png") {
        "pixel diff"
    } else if lower.ends_with(".overlay.png") {
        "50% ref overlay"
    } else {
        "screenshot"
    };
    let kb = (bytes.len() as f64) / 1024.0;
    content.push(JsonValue::obj(vec![
        ("type", JsonValue::Str("text".into())),
        (
            "text",
            JsonValue::Str(format!("[image: {base} · {tag} · {kb:.1} KB]")),
        ),
    ]));
    let mime = if ext == "png" {
        "image/png"
    } else {
        "image/jpeg"
    };
    content.push(JsonValue::obj(vec![
        ("type", JsonValue::Str("image".into())),
        ("data", JsonValue::Str(base64_encode(&bytes))),
        ("mimeType", JsonValue::Str(mime.into())),
    ]));
    true
}

fn strip_mcp_args(args: &JsonValue) -> JsonValue {
    let Some(entries) = args.as_object() else {
        return JsonValue::Object(Vec::new());
    };
    let filtered: Vec<(String, JsonValue)> = entries
        .iter()
        .filter(|(k, _)| !matches!(k.as_str(), "project" | "session" | "noWait"))
        .cloned()
        .collect();
    JsonValue::Object(filtered)
}

fn text_content(text: impl Into<String>) -> JsonValue {
    JsonValue::obj(vec![
        ("type", JsonValue::Str("text".into())),
        ("text", JsonValue::Str(text.into())),
    ])
}

fn mcp_result(content: Vec<JsonValue>, is_error: bool, structured: Option<JsonValue>, meta: Option<JsonValue>) -> JsonValue {
    let mut obj = JsonValue::obj(vec![("content", JsonValue::Array(content))]);
    if let Some(sc) = structured {
        obj.set("structuredContent", sc);
    }
    if let Some(m) = meta {
        obj.set("_meta", m);
    }
    obj.set("isError", JsonValue::Bool(is_error));
    obj
}

fn format_hit_summary(r: &JsonValue) -> Vec<String> {
    if r.get_bool("ok") == Some(false) {
        return vec![format!("✘ {}", r.get_str("error").unwrap_or("hit failed"))];
    }
    let mode = r.get_str("mode").unwrap_or("");
    if mode == "whyNoCollision" {
        if let Some(t) = r.get_str("text").filter(|s| !s.is_empty()) {
            return vec![t.to_string()];
        }
        let mut lines = vec![format!(
            "whyNoCollision [{}]: {} <-> {} · canCollide={} · canTrigger={}",
            r.get_str("dimension").unwrap_or("?"),
            r.get("a").and_then(|v| v.get_str("path")).unwrap_or("?"),
            r.get("b").and_then(|v| v.get_str("path")).unwrap_or("?"),
            r.get_bool("canCollide").unwrap_or(false),
            r.get_bool("canTrigger").unwrap_or(false)
        )];
        if let Some(reasons) = r.get("reasons").and_then(|v| v.as_array()) {
            for x in reasons {
                if let Some(s) = x.as_str() {
                    lines.push(format!("  - {s}"));
                }
            }
        }
        return lines;
    }
    if mode == "spatial" {
        let fmt_arr = |v: Option<&JsonValue>| -> String {
            match v.and_then(|a| a.as_array()) {
                Some(items) => {
                    let s: Vec<String> = items.iter().map(|x| x.to_compact_string()).collect();
                    format!("[{}]", s.join(", "))
                }
                None => "?".to_string(),
            }
        };
        let mut parts = vec![format!(
            "physics {} {} at {}",
            r.get_str("kind").unwrap_or(""),
            r.get_str("query").unwrap_or("query"),
            fmt_arr(r.get("origin"))
        )];
        if r.get("dir").and_then(|v| v.as_array()).is_some() {
            parts.push(format!("dir {}", fmt_arr(r.get("dir"))));
        }
        if let Some(rad) = r.get("radius") {
            parts.push(format!("radius {}", rad.to_compact_string()));
        }
        if let Some(md) = r.get("maxDist") {
            parts.push(format!("maxDist {}", md.to_compact_string()));
        }
        let phys = r
            .get("physicsHits")
            .and_then(|v| v.as_array())
            .unwrap_or(&[]);
        let mut lines = vec![format!(
            "{} ({})",
            parts.join(" · "),
            plural(phys.len() as i64, "hit")
        )];
        for p in phys.iter().take(20) {
            let mut extra = Vec::new();
            if let Some(c) = p.get_str("collider").filter(|s| !s.is_empty()) {
                extra.push(c.to_string());
            }
            if let Some(l) = p.get_str("layer").filter(|s| !s.is_empty()) {
                extra.push(format!("layer {l}"));
            }
            if p.get_bool("isTrigger") == Some(true) {
                extra.push("trigger".to_string());
            }
            if let Some(d) = p.get("distance") {
                extra.push(format!("dist {}", d.to_compact_string()));
            }
            lines.push(format!(
                "  [{}] {} ({})",
                p.get_str("kind").unwrap_or(""),
                p.get_str("path").unwrap_or(""),
                extra.join(", ")
            ));
        }
        return lines;
    }

    let pt = match r.get("point").and_then(|v| v.as_array()) {
        Some(a) if a.len() >= 2 => {
            format!("({}, {})", a[0].to_compact_string(), a[1].to_compact_string())
        }
        _ => String::new(),
    };
    let screen = r.get_str("screen").unwrap_or("?");
    let target = r
        .get_str("target")
        .filter(|s| !s.is_empty())
        .map(|s| format!(" · target {s}"))
        .unwrap_or_default();
    let mut lines = vec![format!("hit at {pt} · screen {screen}{target}")];
    if let Some(diag) = r.get_str("targetDiagnosis").filter(|s| !s.is_empty()) {
        lines.push(format!("  diagnosis: {diag}"));
    }
    let ui_hits = r.get("uiHits").and_then(|v| v.as_array()).unwrap_or(&[]);
    if !ui_hits.is_empty() {
        lines.push(format!("  UI raycast stack ({}):", ui_hits.len()));
        for h in ui_hits.iter().take(12) {
            let meta = if h.get_str("backend") == Some("uitoolkit") {
                let pm = h
                    .get_str("pickingMode")
                    .map(|s| format!(", pickingMode={s}"))
                    .unwrap_or_default();
                let ev = if h.get_bool("enabled") == Some(false) {
                    ", disabled"
                } else {
                    ""
                };
                format!("UI Toolkit{pm}{ev}")
            } else {
                let ord = h
                    .get("sortingOrder")
                    .map(|v| v.to_compact_string())
                    .unwrap_or_else(|| "0".into());
                let dep = h
                    .get("depth")
                    .map(|v| v.to_compact_string())
                    .unwrap_or_else(|| "0".into());
                let rt = if h.get_bool("raycastTarget") == Some(false) {
                    "raycastTarget=false"
                } else {
                    "raycastTarget"
                };
                format!("order {ord}, depth {dep}, {rt}")
            };
            lines.push(format!(
                "    #{} {}  [{meta}]",
                h.get("rank").map(|v| v.to_compact_string()).unwrap_or_default(),
                h.get_str("path").unwrap_or("")
            ));
        }
    } else {
        let es = if r.get_bool("hasEventSystem") == Some(false) {
            " — no EventSystem.current"
        } else {
            ""
        };
        lines.push(format!("  UI raycast stack: (empty{es})"));
    }
    let phys = r
        .get("physicsHits")
        .and_then(|v| v.as_array())
        .unwrap_or(&[]);
    if !phys.is_empty() {
        lines.push(format!("  Physics raycast hits ({}):", phys.len()));
        for p in phys.iter().take(10) {
            lines.push(format!(
                "    [{}] {} ({}, dist {})",
                p.get_str("kind").unwrap_or(""),
                p.get_str("path").unwrap_or(""),
                p.get_str("collider").unwrap_or(""),
                p.get("distance")
                    .map(|v| v.to_compact_string())
                    .unwrap_or_default()
            ));
        }
    }
    lines
}

fn build_prompt(name: &str, args: &JsonValue) -> Result<JsonValue, String> {
    let msg = |desc: &str, text: String| {
        JsonValue::obj(vec![
            ("description", JsonValue::Str(desc.into())),
            (
                "messages",
                JsonValue::Array(vec![JsonValue::obj(vec![
                    ("role", JsonValue::Str("user".into())),
                    ("content", text_content(text)),
                ])]),
            ),
        ])
    };
    match name {
        "debug-pink-shader" => {
            let sc = args.get_str("scene").filter(|s| !s.is_empty());
            let scope = sc
                .map(|s| format!("scene {s}"))
                .unwrap_or_else(|| "active scene / all".to_string());
            let chk = match sc {
                Some("all") => "all: true".to_string(),
                Some(s) => format!("scene: \"{s}\""),
                None => String::new(),
            };
            Ok(msg(
                "Diagnose pink/broken shaders",
                format!(
                    "Inspect shader and material health in Unity ({scope}): 1) enable editor_ops & trace_watch via unity_tools (or call directly): unity_settings {{ section: \"graphics\" }} and unity_settings {{ section: \"quality\" }} to verify active SRP; 2) call unity_check {{ {chk} }} to list pink/broken materials and shader compile errors; 3) for each broken material, inspect via unity_get {{ asset }} and recommend exact shader or URP upgrade fixes."
                ),
            ))
        }
        "fix-ui-occlusion" => {
            let t = args.get_str("target").unwrap_or("");
            Ok(msg(
                "Diagnose UI click/occlusion issue",
                format!(
                    "Diagnose why UI target \"{t}\" is unclickable: 1) call unity_ui; 2) call unity_hit {{ at: \"{t}\" }} to inspect the ordered EventSystem / UI Toolkit hit stack and targetDiagnosis; 3) call unity_shot {{ annotate: true, maxDim: 1024 }}; 4) report exact root cause (CanvasGroup, sortingOrder, RaycastTarget, RectMask2D, or PickingMode) and propose an atomic unity_edit fix."
                ),
            ))
        }
        "profile-gc-spike" => {
            let frames = args.get_i64("frames").filter(|&n| n > 0).unwrap_or(180);
            Ok(msg(
                "Profile frame time & GC allocations",
                format!(
                    "Profile runtime performance: 1) call unity_profile {{ frames: {frames} }} (enable profiler_spatial via unity_tools if needed); 2) inspect the hottest PlayerLoop markers and GC allocs per frame; 3) run unity_code {{ action: \"audit\", kind: \"perf\" }} (if available) to pinpoint Unity allocation anti-patterns; 4) summarize top 3 bottlenecks with exact file:line fixes."
                ),
            ))
        }
        "diagnose-collision" => {
            let a = args.get_str("pathA").unwrap_or("");
            let b = args.get_str("pathB").unwrap_or("");
            Ok(msg(
                "Diagnose missing physics collision/trigger",
                format!(
                    "Diagnose why \"{a}\" and \"{b}\" do not collide: 1) call unity_hit {{ whyNoCollision: [\"{a}\", \"{b}\"] }}; 2) call unity_shot {{ mode: \"focus\", path: \"{a}\", debug: \"colliders\" }}; 3) explain every blocker (layer matrix, Rigidbody/Rigidbody2D, isTrigger, isKinematic, boundsGap) and propose the minimal fix."
                ),
            ))
        }
        "verify-play-loop" => {
            let sc = args.get_str("scene").filter(|s| !s.is_empty());
            let in_sc = sc.map(|s| format!(" in {s}")).unwrap_or_default();
            let sc_arg = sc.map(|s| format!("scene: \"{s}\", ")).unwrap_or_default();
            Ok(msg(
                "Run deterministic Play verification",
                format!(
                    "Verify the main gameplay loop{in_sc}: call unity_scenario with play {{ {sc_arg}fixed: 60, seed: 1, hold: true }}, assert {{ noConsoleErrors: true }}, key/tap interactions, shot {{ strip: {{ frames: 4, interval: 15 }}, maxDim: 1024 }}, and check final state."
                ),
            ))
        }
        "audit-project-health" => Ok(msg(
            "Full Unity project health audit",
            "Run a comprehensive Unity project audit: 1) unity_overview; 2) unity_check { all: true } (trace_watch group); 3) unity_verify { mode: \"preflight\" } (player build script compile + checks); 4) unity_spatial { mode: \"vram\" } and unity_spatial { mode: \"render\" } (profiler_spatial group; or inspect signatures with unity_tools). Prioritize findings by severity.".to_string(),
        )),
        _ => Err(format!("Unknown prompt: {name}")),
    }
}

fn percent_decode(s: &str) -> String {
    let bytes = s.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%' && i + 2 < bytes.len() {
            if let (Some(h), Some(l)) = (
                (bytes[i + 1] as char).to_digit(16),
                (bytes[i + 2] as char).to_digit(16),
            ) {
                out.push(((h << 4) | l) as u8);
                i += 3;
                continue;
            }
        }
        out.push(bytes[i]);
        i += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}

// ---------- Lazy Persistent Node Worker (spawned ONLY on first fallback) ----------

struct LazyNodeMcp {
    child: Child,
    stdin: Option<ChildStdin>,
    stdout: BufReader<ChildStdout>,
}

impl LazyNodeMcp {
    fn spawn(
        tools_dir: &Path,
        home: &Path,
        cwd: &Path,
        init_msg: Option<&JsonValue>,
        enabled_groups: &HashSet<String>,
    ) -> Result<Self, String> {
        if env::var("UNITYLAB_NO_NODE_FALLBACK").ok().as_deref() == Some("1") {
            return Err("[NO_NODE_FALLBACK] MCP attempted Node fallback while UNITYLAB_NO_NODE_FALLBACK=1".into());
        }
        let mcp_mjs = tools_dir.join("mcp.mjs");
        if !crate::has_real_node_mcp(tools_dir)
            || env::var("UNITYLAB_FROM_SHIM").ok().as_deref() == Some("1")
            || env::var("UNITYLAB_FALLBACK_DEPTH")
                .ok()
                .and_then(|v| v.parse::<u32>().ok())
                .unwrap_or(0)
                > 0
        {
            return Err("standalone zero-Node mode: Node fallback MCP is not available".into());
        }
        let node_bin = find_node_exe(tools_dir, home);
        let mut cmd = Command::new(&node_bin);
        cmd.arg(&mcp_mjs)
            .current_dir(cwd)
            .env("UNITYLAB_PREWARM", "0")
            .env("UNITYLAB_FALLBACK_DEPTH", "1")
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::inherit());
        let mut child = cmd
            .spawn()
            .map_err(|e| format!("failed to launch fallback Node MCP ({}): {e}", node_bin.display()))?;
        let stdin = child
            .stdin
            .take()
            .ok_or_else(|| "failed to open child stdin".to_string())?;
        let stdout = BufReader::new(
            child
                .stdout
                .take()
                .ok_or_else(|| "failed to open child stdout".to_string())?,
        );
        let mut worker = Self {
            child,
            stdin: Some(stdin),
            stdout,
        };

        // Handshake initialize with the fallback Node worker
        let init_req = match init_msg {
            Some(m) => {
                let mut clone = m.clone();
                clone.set("id", JsonValue::Str("__rust_bridge_init__".into()));
                clone
            }
            None => JsonValue::obj(vec![
                ("jsonrpc", JsonValue::Str("2.0".into())),
                ("id", JsonValue::Str("__rust_bridge_init__".into())),
                ("method", JsonValue::Str("initialize".into())),
                (
                    "params",
                    JsonValue::obj(vec![
                        ("protocolVersion", JsonValue::Str("2025-06-18".into())),
                        ("capabilities", JsonValue::Object(Vec::new())),
                        (
                            "clientInfo",
                            JsonValue::obj(vec![
                                ("name", JsonValue::Str("unitylab-native-proxy".into())),
                                ("version", JsonValue::Str("1".into())),
                            ]),
                        ),
                    ]),
                ),
            ]),
        };
        let _ = worker.exchange_raw(&init_req.to_compact_string(), Some("__rust_bridge_init__"), false)?;

        // Sync enabled tool groups if any were toggled in Rust before Node started
        if !enabled_groups.is_empty() {
            let groups: Vec<JsonValue> = enabled_groups
                .iter()
                .map(|g| JsonValue::Str(g.clone()))
                .collect();
            let sync_req = JsonValue::obj(vec![
                ("jsonrpc", JsonValue::Str("2.0".into())),
                ("id", JsonValue::Str("__rust_bridge_sync_groups__".into())),
                ("method", JsonValue::Str("tools/call".into())),
                (
                    "params",
                    JsonValue::obj(vec![
                        ("name", JsonValue::Str("unity_tools".into())),
                        (
                            "arguments",
                            JsonValue::obj(vec![
                                ("action", JsonValue::Str("enable".into())),
                                ("groups", JsonValue::Array(groups)),
                            ]),
                        ),
                    ]),
                ),
            ]);
            let _ = worker.exchange_raw(
                &sync_req.to_compact_string(),
                Some("__rust_bridge_sync_groups__"),
                false,
            )?;
        }
        Ok(worker)
    }

    fn send_notification(&mut self, line: &str) {
        if let Some(ref mut s) = self.stdin {
            let _ = writeln!(s, "{line}");
            let _ = s.flush();
        }
    }

    /// Sends `raw_line` to child stdin and reads child stdout lines until a response
    /// matching `expected_id_compact` arrives, forwarding notifications along the way.
    fn exchange_raw(
        &mut self,
        raw_line: &str,
        expected_str_id: Option<&str>,
        relay_notifications: bool,
    ) -> Result<String, String> {
        let stdin = self
            .stdin
            .as_mut()
            .ok_or_else(|| "fallback Node MCP stdin closed".to_string())?;
        writeln!(stdin, "{raw_line}").map_err(|e| format!("write to Node MCP failed: {e}"))?;
        stdin
            .flush()
            .map_err(|e| format!("flush to Node MCP failed: {e}"))?;

        let mut line = String::new();
        loop {
            line.clear();
            let n = self
                .stdout
                .read_line(&mut line)
                .map_err(|e| format!("read from Node MCP failed: {e}"))?;
            if n == 0 {
                return Err("fallback Node MCP exited unexpectedly".to_string());
            }
            let trimmed = line.trim();
            if trimmed.is_empty() {
                continue;
            }
            let Ok(parsed) = parse_json(trimmed) else {
                continue;
            };
            // Server notification (no `id`) -> relay straight to parent stdout
            if parsed.get("id").is_none() {
                if relay_notifications {
                    write_stdout_line(trimmed);
                }
                continue;
            }
            if let Some(want_s) = expected_str_id {
                if parsed.get_str("id") == Some(want_s) {
                    return Ok(trimmed.to_string());
                }
                continue;
            }
            return Ok(trimmed.to_string());
        }
    }

    fn forward_request(&mut self, raw_line: &str, req_id: &JsonValue) -> Result<String, String> {
        let stdin = self
            .stdin
            .as_mut()
            .ok_or_else(|| "fallback Node MCP stdin closed".to_string())?;
        writeln!(stdin, "{raw_line}").map_err(|e| format!("write to Node MCP failed: {e}"))?;
        stdin
            .flush()
            .map_err(|e| format!("flush to Node MCP failed: {e}"))?;

        let want_compact = req_id.to_compact_string();
        let mut line = String::new();
        loop {
            line.clear();
            let n = self
                .stdout
                .read_line(&mut line)
                .map_err(|e| format!("read from Node MCP failed: {e}"))?;
            if n == 0 {
                return Err("fallback Node MCP exited unexpectedly".to_string());
            }
            let trimmed = line.trim();
            if trimmed.is_empty() {
                continue;
            }
            let Ok(parsed) = parse_json(trimmed) else {
                continue;
            };
            if parsed.get("id").is_none() {
                write_stdout_line(trimmed);
                continue;
            }
            if let Some(got_id) = parsed.get("id") {
                if got_id.to_compact_string() == want_compact {
                    return Ok(trimmed.to_string());
                }
            }
        }
    }
}

impl Drop for LazyNodeMcp {
    fn drop(&mut self) {
        // Drop stdin first so Node readline receives EOF and runs shutdownMcp() cleanly
        drop(self.stdin.take());
        let deadline = Instant::now() + Duration::from_millis(1200);
        while Instant::now() < deadline {
            if let Ok(Some(_)) = self.child.try_wait() {
                return;
            }
            thread::sleep(Duration::from_millis(25));
        }
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

// ---------- Stdio Wire Helpers ----------

fn write_stdout_line(s: &str) {
    let mut out = io::stdout().lock();
    let _ = out.write_all(s.as_bytes());
    let _ = out.write_all(b"\n");
    let _ = out.flush();
}

fn send_reply(id: &JsonValue, result: JsonValue) {
    let msg = JsonValue::obj(vec![
        ("jsonrpc", JsonValue::Str("2.0".into())),
        ("id", id.clone()),
        ("result", result),
    ]);
    write_stdout_line(&msg.to_compact_string());
}

fn send_error(id: &JsonValue, code: i64, message: &str) {
    let msg = JsonValue::obj(vec![
        ("jsonrpc", JsonValue::Str("2.0".into())),
        ("id", id.clone()),
        (
            "error",
            JsonValue::obj(vec![
                ("code", JsonValue::Int(code)),
                ("message", JsonValue::Str(message.to_string())),
            ]),
        ),
    ]);
    write_stdout_line(&msg.to_compact_string());
}

fn send_notification(method: &str, params: JsonValue) {
    let msg = JsonValue::obj(vec![
        ("jsonrpc", JsonValue::Str("2.0".into())),
        ("method", JsonValue::Str(method.to_string())),
        ("params", params),
    ]);
    write_stdout_line(&msg.to_compact_string());
}

// ---------- Native Tool Execution ----------

enum McpToolOutcome {
    Done(JsonValue),
    Fallback,
}

fn is_unity_lock_held(project: &Path) -> bool {
    let lock = project.join("Temp").join("UnityLockfile");
    if !lock.exists() {
        return false;
    }
    fs::remove_file(&lock).is_err()
}

struct McpState<'a> {
    tools_dir: &'a Path,
    root: &'a Path,
    home: &'a Path,
    cwd: &'a Path,
    version: String,
    catalog: McpCatalog,
    enabled_groups: HashSet<String>,
    last_project: Option<PathBuf>,
    warmed_projects: HashSet<String>,
    auto_apply_projects: Vec<PathBuf>,
    init_msg: Option<JsonValue>,
    node_worker: Option<LazyNodeMcp>,
}

fn mcp_err(msg: impl Into<String>) -> McpToolOutcome {
    McpToolOutcome::Done(mcp_result(
        vec![text_content(format!("Error: {}", msg.into()))],
        true,
        None,
        None,
    ))
}

impl<'a> McpState<'a> {
    fn resolve_project_detailed(&mut self, args: &JsonValue) -> Result<PathBuf, String> {
        if let Some(p) = args.get_str("project").filter(|s| !s.trim().is_empty()) {
            let resolved = lexical_resolve(self.cwd, p.trim());
            if is_unity_proj(&resolved) {
                self.last_project = Some(resolved.clone());
                return Ok(resolved);
            }
            return Err(format!(
                "\"{}\" is not a Unity project (missing Assets/ or ProjectSettings/ProjectVersion.txt)",
                crate::native_cmds::norm_display(&resolved)
            ));
        }
        if let Ok(up) = env::var("UNITY_PROJECT") {
            let t = up.trim();
            if !t.is_empty() {
                let resolved = lexical_resolve(self.cwd, t);
                if is_unity_proj(&resolved) {
                    self.last_project = Some(resolved.clone());
                    return Ok(resolved);
                }
            }
        }
        if let Some(p) = find_up_unity(self.cwd) {
            self.last_project = Some(p.clone());
            return Ok(p);
        }
        if let Some(ref lp) = self.last_project {
            if is_unity_proj(lp) {
                return Ok(lp.clone());
            }
        }
        match crate::bridge::discover_single_running_project(self.home) {
            Ok(Some(p)) => {
                self.last_project = Some(p.clone());
                Ok(p)
            }
            Err(many) => {
                let list: Vec<String> = many
                    .iter()
                    .map(|p| crate::native_cmds::norm_display(p))
                    .collect();
                Err(format!(
                    "multiple Unity Editors are open ({}); pass `project` explicitly to select one",
                    list.join(", ")
                ))
            }
            Ok(None) => Err(format!(
                "no Unity project found from current directory ({}) and no running Unity Editor was detected; pass `project: \"<path>\"` or open Unity with UnityLab installed",
                crate::native_cmds::norm_display(self.cwd)
            )),
        }
    }

    fn resolve_project(&mut self, args: &JsonValue) -> Option<PathBuf> {
        self.resolve_project_detailed(args).ok()
    }

    fn prewarm_in_bg(&mut self) {
        if env::var("UNITYLAB_PREWARM").ok().as_deref() == Some("0") {
            return;
        }
        let Some(proj) = self.resolve_project(&JsonValue::Object(Vec::new())) else {
            return;
        };
        self.maybe_warm_bg(&proj);
    }

    fn maybe_warm_bg(&mut self, project: &Path) {
        let key = crate::native_cmds::norm_display(project).to_ascii_lowercase();
        if !self.warmed_projects.insert(key) {
            return;
        }
        let p = project.to_path_buf();
        let r = self.root.to_path_buf();
        thread::spawn(move || {
            let _ = hotpatch::hot_warm(&p, &r);
        });
    }

    fn track_auto_apply(&mut self, project: &Path) {
        let key = crate::native_cmds::norm_display(project).to_ascii_lowercase();
        if !self
            .auto_apply_projects
            .iter()
            .any(|p| crate::native_cmds::norm_display(p).to_ascii_lowercase() == key)
        {
            self.auto_apply_projects.push(project.to_path_buf());
        }
    }

    fn ensure_node_worker(&mut self) -> Result<&mut LazyNodeMcp, String> {
        if self.node_worker.is_none() {
            let w = LazyNodeMcp::spawn(
                self.tools_dir,
                self.home,
                self.cwd,
                self.init_msg.as_ref(),
                &self.enabled_groups,
            )?;
            self.node_worker = Some(w);
        }
        Ok(self.node_worker.as_mut().unwrap())
    }

    fn forward_to_node(&mut self, raw_line: &str, id: &JsonValue) {
        match self.ensure_node_worker() {
            Ok(w) => match w.forward_request(raw_line, id) {
                Ok(resp) => write_stdout_line(&resp),
                Err(e) => {
                    // Drop broken worker so next call can recover cleanly
                    self.node_worker = None;
                    send_error(id, -32603, &e);
                }
            },
            Err(e) => send_error(id, -32603, &e),
        }
    }

    fn handle_unity_tools(&mut self, args: &JsonValue) -> JsonValue {
        let action = args
            .get_str("action")
            .unwrap_or("list")
            .trim()
            .to_ascii_lowercase();
        let mut requested: Vec<String> = Vec::new();
        if let Some(arr) = args.get("groups").and_then(|v| v.as_array()) {
            for item in arr {
                if let Some(s) = item.as_str().map(|x| x.trim()).filter(|x| !x.is_empty()) {
                    requested.push(s.to_string());
                }
            }
        }
        if let Some(g) = args.get_str("group").map(|x| x.trim()).filter(|x| !x.is_empty()) {
            requested.push(g.to_string());
        }
        let invalid: Vec<&str> = requested
            .iter()
            .map(|s| s.as_str())
            .filter(|g| !TOOL_GROUP_NAMES.contains(g))
            .collect();
        if !invalid.is_empty() {
            return mcp_result(
                vec![text_content(format!(
                    "Unknown tool group(s): {}. Valid groups: {}",
                    invalid.join(", "),
                    TOOL_GROUP_NAMES.join(", ")
                ))],
                true,
                None,
                None,
            );
        }
        let mut changed = false;
        match action.as_str() {
            "enable" => {
                let targets: Vec<String> = if requested.is_empty() {
                    TOOL_GROUP_NAMES.iter().map(|s| s.to_string()).collect()
                } else {
                    requested.clone()
                };
                for g in targets {
                    if self.enabled_groups.insert(g) {
                        changed = true;
                    }
                }
            }
            "disable" => {
                let targets: Vec<String> = if requested.is_empty() {
                    TOOL_GROUP_NAMES.iter().map(|s| s.to_string()).collect()
                } else {
                    requested.clone()
                };
                for g in targets {
                    if self.enabled_groups.remove(&g) {
                        changed = true;
                    }
                }
            }
            "list" => {}
            _ => {
                return mcp_result(
                    vec![text_content(format!(
                        "Invalid action \"{action}\". Expected \"list\", \"enable\", or \"disable\"."
                    ))],
                    true,
                    None,
                    None,
                );
            }
        }
        if changed {
            send_notification("notifications/tools/list_changed", JsonValue::Object(Vec::new()));
        }
        let prof = env::var("UNITYLAB_MCP_PROFILE")
            .unwrap_or_else(|_| "compact".to_string())
            .trim()
            .to_ascii_lowercase();
        let show_groups: Vec<&str> = if requested.is_empty() {
            TOOL_GROUP_NAMES.to_vec()
        } else {
            requested.iter().map(|s| s.as_str()).collect()
        };
        let mut enabled_sorted: Vec<&str> = TOOL_GROUP_NAMES
            .iter()
            .copied()
            .filter(|g| self.enabled_groups.contains(*g))
            .collect();
        let enabled_str = if enabled_sorted.is_empty() {
            "none".to_string()
        } else {
            enabled_sorted.sort_unstable();
            enabled_sorted.join(", ")
        };
        let mut lines = vec![
            format!(
                "profile={prof} · core={} · total={} · enabledGroups=[{enabled_str}]",
                self.catalog.compact_tools.len(),
                self.catalog.full_tools.len()
            ),
            "Note: all 39 tools can also be invoked directly via tools/call using these exact parameter signatures:".to_string(),
        ];
        for g in show_groups {
            let active = self.enabled_groups.contains(g) || prof == "full";
            lines.push(format!(
                "\n[{g}] ({})",
                if active { "active in tools/list" } else { "on-demand" }
            ));
            if let Some(names) = self.catalog.tool_groups.get(g).and_then(|v| v.as_array()) {
                for n in names {
                    if let Some(ns) = n.as_str() {
                        if let Some(tool) = self.catalog.find_full_tool(ns) {
                            lines.push(format_tool_signature(tool));
                        }
                    }
                }
            }
        }
        mcp_result(vec![text_content(lines.join("\n"))], false, None, None)
    }

    fn run_native_tool(&mut self, name: &str, args: &JsonValue) -> McpToolOutcome {
        if name == "unity_tools" {
            return McpToolOutcome::Done(self.handle_unity_tools(args));
        }
        // Offline project-independent tools: unity_lab, unity_new
        if name == "unity_lab" {
            let act = args.get_str("action").unwrap_or("status");
            let txt = if act == "ps" {
                crate::sessions::lab_ps_lines(self.home).join("\n")
            } else {
                crate::sessions::lab_report(self.home).join("\n")
            };
            return McpToolOutcome::Done(mcp_result(vec![text_content(txt)], false, None, None));
        }
        if name == "unity_new" {
            let Some(folder_raw) = args.get_str("folder").or_else(|| args.get_str("project")) else {
                return McpToolOutcome::Done(mcp_result(
                    vec![text_content("folder is required for unity_new")],
                    true,
                    None,
                    None,
                ));
            };
            let folder = lexical_resolve(self.cwd, folder_raw);
            let mut nopts = crate::sessions::NewProjectOpts::default();
            nopts.name = args.get_str("name").map(|s| s.to_string());
            nopts.unity = args.get_str("unity").map(|s| s.to_string());
            nopts.dev = args.get_bool("dev") == Some(true);
            nopts.pin = args.get_str("pin").map(|s| s.to_string());
            nopts.up = args.get_bool("up") != Some(false);
            nopts.full_packages = args.get_bool("fullPackages") == Some(true);
            return match crate::sessions::new_project(
                &folder,
                &nopts,
                self.root,
                self.home,
            ) {
                Ok(r) => McpToolOutcome::Done(mcp_result(
                    vec![text_content(crate::sessions::new_summary(&r).join("\n"))],
                    false,
                    None,
                    None,
                )),
                Err(e) => McpToolOutcome::Done(mcp_result(
                    vec![text_content(format!("✘ {e}"))],
                    true,
                    None,
                    None,
                )),
            };
        }

        let project = match self.resolve_project_detailed(args) {
            Ok(p) => p,
            Err(e) => return mcp_err(e),
        };
        // unity_queue must work even while a shared lease/queue is active!
        if name == "unity_queue" {
            let act = args.get_str("action").unwrap_or("status");
            let r = if act == "release" {
                crate::sessions::shared_release(&project, args.get_bool("force") == Some(true))
            } else {
                crate::sessions::shared_queue_status(&project)
            };
            let txt = r
                .get_str("text")
                .map(|s| s.to_string())
                .unwrap_or_else(|| r.to_pretty_string());
            return McpToolOutcome::Done(mcp_result(vec![text_content(txt)], false, None, None));
        }
        // Shared worktree lab or active multi-agent queue -> Node coordinator (only when Node MCP is present)
        if crate::has_real_node_mcp(self.tools_dir)
            && has_active_shared_coordination(&project, self.home)
        {
            return McpToolOutcome::Fallback;
        }

        // Auto-start headless Unity if closed and tool requires live Editor
        let needs_editor = !matches!(
            name,
            "unity_overview"
                | "unity_refs"
                | "unity_status"
                | "unity_up"
                | "unity_down"
                | "unity_dialog"
                | "unity_worker"
                | "unity_queue"
        );
        if needs_editor {
            if let Err(e) =
                crate::unity_lifecycle::auto_up_if_needed(&project, self.root, self.home, |_| {})
            {
                return mcp_err(e);
            }
            if !matches!(
                name,
                "unity_compile" | "unity_scenario" | "unity_test" | "unity_eval" | "unity_watch" | "unity_trace"
            ) {
                self.maybe_warm_bg(&project);
            }
            // Settle any pending background full compile before running commands that depend on up-to-date scripts
            let skip_settle = matches!(name, "unity_compile" | "unity_logs" | "unity_scenario" | "unity_test" | "unity_eval")
                || (name == "unity_cmd" && args.get_str("cmd") == Some("stop"));
            if !skip_settle {
                if let Some(bg) = crate::compile_full::settle_bg_compile(&project) {
                    if bg.get_bool("ok") == Some(false) {
                        let errs: Vec<&str> = bg
                            .get("errors")
                            .and_then(|v| v.as_array())
                            .map(|a| a.iter().filter_map(|x| x.as_str()).take(10).collect())
                            .unwrap_or_default();
                        return mcp_err(format!(
                            "the background full compile failed, so the Editor still runs the old code: {}. Fix the errors, then compile again",
                            if errs.is_empty() { "Unity did not finish".to_string() } else { errs.join(" | ") }
                        ));
                    }
                }
            }
        }

        match name {
            "unity_overview" => {
                let full = args.get_bool("full") == Some(true);
                let st = probe_status(&project, 1500);
                let txt = overview::project_overview(&project, full, st.as_ref());
                McpToolOutcome::Done(mcp_result(vec![text_content(txt)], false, None, None))
            }
            "unity_refs" => {
                let target = args.get_str("target").unwrap_or("");
                if target.trim().is_empty() {
                    return mcp_err("target is required for unity_refs");
                }
                let uses = args.get_str("mode") == Some("uses");
                let limit = args.get_i64("limit").unwrap_or(100).max(1) as usize;
                match refs::query_refs(&project, target, uses, limit, None) {
                    Ok(res) => {
                        let summary = res.summary_lines().join("\n");
                        McpToolOutcome::Done(mcp_result(vec![text_content(summary)], false, None, None))
                    }
                    Err(e) => McpToolOutcome::Done(mcp_result(
                        vec![text_content(format!("Error: {e}"))],
                        true,
                        None,
                        None,
                    )),
                }
            }
            "unity_dialog" => {
                let Some(conn) = read_bridge_connection(&project) else {
                    return mcp_err("Unity Editor is not running (bridge.json not found)");
                };
                if conn.process_id == 0 || !pid_alive(conn.process_id) {
                    return mcp_err("Unity Editor is not running");
                }
                let pids = [conn.process_id];
                if args.get_str("action") == Some("press") {
                    let btn = args.get_str("button").unwrap_or("");
                    let title = args.get_str("title");
                    match dialogs::press_dialog(&pids, btn, title) {
                        Ok(Ok(d)) => McpToolOutcome::Done(mcp_result(
                            vec![text_content(format!(
                                "pressed \"{btn}\"\n  {}",
                                dialogs::dialog_text(&d)
                            ))],
                            false,
                            None,
                            None,
                        )),
                        Ok(Err((err, ds))) => {
                            let mut lines = vec![format!("Error: {err}")];
                            for d in &ds {
                                lines.push(format!("  {}", dialogs::dialog_text(d)));
                            }
                            McpToolOutcome::Done(mcp_result(
                                vec![text_content(lines.join("\n"))],
                                true,
                                None,
                                None,
                            ))
                        }
                        Err(()) => mcp_err("could not interact with modal dialog (press the dialog button manually in Unity)"),
                    }
                } else {
                    match dialogs::list_dialogs(&pids, true) {
                        Ok(ds) => {
                            let mut lines = vec![if ds.is_empty() {
                                "no dialog is open".to_string()
                            } else {
                                format!("{} dialog(s) open", ds.len())
                            }];
                            for d in &ds {
                                lines.push(format!("  {}", dialogs::dialog_text(d)));
                            }
                            McpToolOutcome::Done(mcp_result(
                                vec![text_content(lines.join("\n"))],
                                false,
                                None,
                                None,
                            ))
                        }
                        Err(()) => mcp_err("could not inspect Unity dialogs"),
                    }
                }
            }
            "unity_status" => {
                let r = match call_with_retry(&project, "status", "GET", None, 10_000, true) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e.user_message()),
                };
                let ok = r.get_bool("ok") != Some(false);
                let txt = r
                    .get_str("text")
                    .map(|s| s.to_string())
                    .unwrap_or_else(|| r.to_pretty_string());
                let mut sc = JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(ok)),
                    ("isPlaying", JsonValue::Bool(r.get_bool("isPlaying") == Some(true))),
                    ("isCompiling", JsonValue::Bool(r.get_bool("isCompiling") == Some(true))),
                    (
                        "hasCompileErrors",
                        JsonValue::Bool(r.get_bool("hasCompileErrors") == Some(true)),
                    ),
                ]);
                for k in ["unityVersion", "codeVersion", "activeScene"] {
                    if let Some(s) = r.get_str(k).filter(|x| !x.is_empty()) {
                        sc.set(k, JsonValue::Str(s.to_string()));
                    }
                }
                McpToolOutcome::Done(mcp_result(vec![text_content(txt)], !ok, Some(sc), None))
            }
            "unity_probe" => {
                let body = strip_mcp_args(args);
                let r = match probe_project(&project, &body) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e.user_message()),
                };
                let ok = r.get_bool("ok") != Some(false);
                let txt = r
                    .get_str("text")
                    .map(|s| s.to_string())
                    .unwrap_or_else(|| r.to_pretty_string());
                McpToolOutcome::Done(mcp_result(vec![text_content(txt)], !ok, None, None))
            }
            "unity_tree" | "unity_get" | "unity_spy" | "unity_settings" | "unity_editor" => {
                let ep = name.strip_prefix("unity_").unwrap();
                let body = strip_mcp_args(args);
                let timeout = if matches!(ep, "tree" | "get") { 610_000 } else { 30_000 };
                let r = match call_with_retry(&project, ep, "POST", Some(&body), timeout, true) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e.user_message()),
                };
                let ok = r.get_bool("ok") != Some(false);
                let txt = if ok {
                    r.get_str("text")
                        .map(|s| s.to_string())
                        .unwrap_or_else(|| r.to_pretty_string())
                } else {
                    r.to_pretty_string()
                };
                McpToolOutcome::Done(mcp_result(vec![text_content(txt)], !ok, None, None))
            }
            "unity_set" => {
                let body = strip_mcp_args(args);
                let r = match call_with_retry(&project, "set", "POST", Some(&body), 610_000, false) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e.user_message()),
                };
                let ok = r.get_bool("ok") != Some(false);
                let mut lines = Vec::new();
                if !ok {
                    lines.push(format!("✘ {}", r.get_str("error").unwrap_or("set failed")));
                } else {
                    if let Some(changes) = r.get("changes").and_then(|v| v.as_array()) {
                        for c in changes {
                            if let Some(s) = c.as_str() {
                                lines.push(format!("  {s}"));
                            }
                        }
                    }
                    lines.push(format!("✔ {}", r.get_str("saved").unwrap_or("saved")));
                }
                if let Some(wlines) = r.get("warnings").and_then(|w| w.get("lines")).and_then(|v| v.as_array()) {
                    for w in wlines {
                        if let Some(s) = w.as_str() {
                            lines.push(format!("  {s}"));
                        }
                    }
                }
                McpToolOutcome::Done(mcp_result(vec![text_content(lines.join("\n"))], !ok, None, None))
            }
            "unity_edit" => {
                let mut body = strip_mcp_args(args);
                if (body.get("newScene").is_some() || body.get("buildSettings").is_some())
                    && body.get("ops").is_none()
                {
                    body.set("ops", JsonValue::Array(Vec::new()));
                }
                let r = match crate::compile_full::edit_with_auto_compile(&project, self.root, &body) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e),
                };
                let ok = r.get_bool("ok") != Some(false);
                let mut lines = Vec::new();
                if !ok {
                    lines.push(format!("✘ {}", r.get_str("error").unwrap_or("edit failed")));
                    if r.get_bool("rolledBack") == Some(true) {
                        lines.push("  rolled back, nothing saved".to_string());
                    }
                } else {
                    lines.push(format!(
                        "✔ {}",
                        r.get_str("saved").or_else(|| r.get_str("text")).unwrap_or("saved")
                    ));
                    if let Some(results) = r.get("results").and_then(|v| v.as_array()) {
                        for item in results {
                            if let Some(s) = item.as_str() {
                                lines.push(format!("  {s}"));
                            }
                        }
                    }
                }
                if let Some(wlines) = r.get("warnings").and_then(|w| w.get("lines")).and_then(|v| v.as_array()) {
                    for w in wlines {
                        if let Some(s) = w.as_str() {
                            lines.push(format!("  {s}"));
                        }
                    }
                }
                McpToolOutcome::Done(mcp_result(vec![text_content(lines.join("\n"))], !ok, None, None))
            }
            "unity_logs" => {
                let body = strip_mcp_args(args);
                let r = match call_with_retry(&project, "logs", "POST", Some(&body), 30_000, true) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e.user_message()),
                };
                if r.get_bool("ok") == Some(false) {
                    let sc = JsonValue::obj(vec![
                        ("ok", JsonValue::Bool(false)),
                        ("total", JsonValue::Int(0)),
                        ("next", JsonValue::Int(0)),
                        ("more", JsonValue::Bool(false)),
                        ("count", JsonValue::Int(0)),
                    ]);
                    let msg = r
                        .get_str("error")
                        .map(|s| s.to_string())
                        .unwrap_or_else(|| r.to_pretty_string());
                    return McpToolOutcome::Done(mcp_result(vec![text_content(msg)], true, Some(sc), None));
                }
                let entries = r.get("entries").and_then(|v| v.as_array()).unwrap_or(&[]);
                let mut lines: Vec<String> = Vec::new();
                for e in entries {
                    let idx = e.get_i64("i").unwrap_or(0);
                    let kind = e.get_str("type").unwrap_or("Log");
                    let msg = demangle(e.get_str("message").unwrap_or(""));
                    let loc = match (e.get_str("file").filter(|s| !s.is_empty()), e.get_i64("line")) {
                        (Some(f), Some(l)) if l > 0 => format!("  ({f}:{l})"),
                        (Some(f), _) => format!("  ({f})"),
                        _ => String::new(),
                    };
                    let mut entry_str = format!("[{idx}] {kind}: {msg}{loc}");
                    if let Some(st) = e.get_str("stack").filter(|s| !s.is_empty()) {
                        let kl = kind.to_ascii_lowercase();
                        let is_bad = kl.contains("error") || kl.contains("exception") || kl.contains("assert");
                        let formatted = if is_bad {
                            readable_stack(&project, st)
                        } else {
                            demangle(st)
                        };
                        for sl in formatted.lines() {
                            entry_str.push_str("\n    ");
                            entry_str.push_str(sl);
                        }
                    }
                    lines.push(entry_str);
                }
                if entries.is_empty() {
                    lines.push(format!("({})", empty_logs_note(&r, args)));
                }
                let total = r.get_i64("total").unwrap_or(0);
                let next = r.get_i64("next").unwrap_or(0);
                let more = r.get_bool("more") == Some(true);
                lines.push(format!(
                    "-- {} entries, Console has {total}, read more: since={next}{}",
                    entries.len(),
                    if more { " (more remain)" } else { "" }
                ));
                let sc = JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(true)),
                    ("total", JsonValue::Int(total)),
                    ("next", JsonValue::Int(next)),
                    ("more", JsonValue::Bool(more)),
                    ("count", JsonValue::Int(entries.len() as i64)),
                ]);
                McpToolOutcome::Done(mcp_result(
                    vec![text_content(lines.join("\n"))],
                    false,
                    Some(sc),
                    None,
                ))
            }
            "unity_check" => {
                let body = strip_mcp_args(args);
                let r = match call_with_retry(&project, "check", "POST", Some(&body), 120_000, true) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e.user_message()),
                };
                let ok = r.get_bool("ok") != Some(false);
                let sc = JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(ok)),
                    ("brokenCount", JsonValue::Int(r.get_i64("brokenCount").unwrap_or(0))),
                    (
                        "unassignedCount",
                        JsonValue::Int(r.get_i64("unassignedCount").unwrap_or(0)),
                    ),
                ]);
                McpToolOutcome::Done(mcp_result(
                    vec![text_content(check_summary(&r).join("\n"))],
                    !ok,
                    Some(sc),
                    None,
                ))
            }
            "unity_spatial" => {
                let body = strip_mcp_args(args);
                let r = match call_with_retry(&project, "spatial", "POST", Some(&body), 60_000, true) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e.user_message()),
                };
                let ok = r.get_bool("ok") != Some(false);
                let fields: Vec<String> = args
                    .get("fields")
                    .and_then(|v| v.as_array())
                    .map(|a| a.iter().filter_map(|x| x.as_str().map(|s| s.to_string())).collect())
                    .unwrap_or_default();
                let out_obj = if ok && !fields.is_empty() {
                    apply_rql_fields(&r, &fields)
                } else {
                    r.clone()
                };
                let txt = out_obj
                    .get_str("text")
                    .map(|s| s.to_string())
                    .unwrap_or_else(|| out_obj.to_pretty_string());
                let mut sc = JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(ok)),
                    (
                        "mode",
                        JsonValue::Str(
                            r.get_str("mode")
                                .or_else(|| args.get_str("mode"))
                                .unwrap_or("frustum")
                                .to_string(),
                        ),
                    ),
                ]);
                for k in ["visibleCount", "culledCount", "totalRenderers"] {
                    if let Some(n) = r.get_i64(k) {
                        sc.set(k, JsonValue::Int(n));
                    }
                }
                if let Some(tm) = r.get("totalsMb").and_then(|t| t.get("total")) {
                    sc.set("totalMb", tm.clone());
                }
                McpToolOutcome::Done(mcp_result(vec![text_content(txt)], !ok, Some(sc), None))
            }
            "unity_verify" => {
                let mode = args.get_str("mode").unwrap_or("sanity");
                let body = strip_mcp_args(args);
                let r = match crate::png_image::verify_suite_full(&project, &body) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e),
                };
                let ok = r.get_bool("ok") != Some(false);
                let txt = r
                    .get_str("text")
                    .map(|s| s.to_string())
                    .unwrap_or_else(|| r.to_pretty_string());
                let mut content = vec![text_content(txt)];
                for k in ["annotated", "shot", "out", "file"] {
                    if let Some(f) = r.get_str(k) {
                        if push_captioned_image(&mut content, Path::new(f)) {
                            break;
                        }
                    }
                }
                let mut sc = JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(ok)),
                    ("mode", JsonValue::Str(r.get_str("mode").unwrap_or(mode).to_string())),
                ]);
                if let Some(p) = r.get_bool("passed") {
                    sc.set("passed", JsonValue::Bool(p));
                }
                if let Some(ms) = r.get_i64("ms") {
                    sc.set("ms", JsonValue::Int(ms));
                }
                McpToolOutcome::Done(mcp_result(content, !ok, Some(sc), None))
            }
            "unity_reload" => {
                let paths = args
                    .get("paths")
                    .cloned()
                    .unwrap_or_else(|| JsonValue::Array(Vec::new()));
                let mut fields = vec![
                    ("paths", paths),
                    ("spine", JsonValue::Bool(args.get_bool("spine") == Some(true))),
                ];
                if args.get_bool("force") == Some(true) {
                    fields.push(("force", JsonValue::Bool(true)));
                }
                let body = JsonValue::obj(fields);
                let t0 = Instant::now();
                let mut r = match call_with_retry(&project, "assetsync", "POST", Some(&body), 120_000, true) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e.user_message()),
                };
                r.set("ms", JsonValue::Int(t0.elapsed().as_millis() as i64));
                let ok = r.get_bool("ok") != Some(false);
                let txt = if ok {
                    reload_summary(&r).join("\n")
                } else {
                    r.to_pretty_string()
                };
                McpToolOutcome::Done(mcp_result(vec![text_content(txt)], !ok, None, None))
            }
            "unity_ui" => {
                let body = strip_mcp_args(args);
                let r = match ui_snapshot(&project, body, true) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e.user_message()),
                };
                let ok = r.get_bool("ok") != Some(false);
                let fields: Vec<String> = args
                    .get("fields")
                    .and_then(|v| v.as_array())
                    .map(|a| a.iter().filter_map(|x| x.as_str().map(|s| s.to_string())).collect())
                    .unwrap_or_default();
                let txt = if !ok {
                    format!("Error: {}", r.get_str("error").unwrap_or("ui snapshot failed"))
                } else if !fields.is_empty() {
                    apply_rql_fields(&r, &fields).to_pretty_string()
                } else {
                    let changes = args.get_bool("changes") == Some(true);
                    let max = args.get_i64("max").filter(|&n| n > 0).unwrap_or(200) as usize;
                    ui_summary(&r, changes, max).join("\n")
                };
                let count = r
                    .get_i64("count")
                    .unwrap_or_else(|| r.get("items").and_then(|v| v.as_array()).map(|a| a.len() as i64).unwrap_or(0));
                let sc = JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(ok)),
                    ("screen", JsonValue::Str(r.get_str("screen").unwrap_or("").to_string())),
                    ("count", JsonValue::Int(count)),
                    ("playing", JsonValue::Bool(r.get_bool("playing") == Some(true))),
                ]);
                McpToolOutcome::Done(mcp_result(vec![text_content(txt)], !ok, Some(sc), None))
            }
            "unity_hit" => {
                let body = strip_mcp_args(args);
                let resolved = match with_ui_ids(&project, body) {
                    Ok(v) => v,
                    Err(e) => {
                        return McpToolOutcome::Done(mcp_result(
                            vec![text_content(format!("Error: {e}"))],
                            true,
                            None,
                            None,
                        ));
                    }
                };
                let r = match call_with_retry(&project, "hit", "POST", Some(&resolved), 60_000, true) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e.user_message()),
                };
                let ok = r.get_bool("ok") != Some(false);
                let txt = r
                    .get_str("text")
                    .map(|s| s.to_string())
                    .unwrap_or_else(|| format_hit_summary(&r).join("\n"));
                let mut sc = JsonValue::obj(vec![("ok", JsonValue::Bool(ok))]);
                for k in ["mode", "target", "targetDiagnosis"] {
                    if let Some(s) = r.get_str(k).filter(|x| !x.is_empty()) {
                        sc.set(k, JsonValue::Str(s.to_string()));
                    }
                }
                for k in ["canCollide", "canTrigger"] {
                    if let Some(b) = r.get_bool(k) {
                        sc.set(k, JsonValue::Bool(b));
                    }
                }
                McpToolOutcome::Done(mcp_result(vec![text_content(txt)], !ok, Some(sc), None))
            }
            "unity_time" => {
                let body = strip_mcp_args(args);
                let r = match call_with_retry(&project, "time", "POST", Some(&body), 30_000, false) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e.user_message()),
                };
                let ok = r.get_bool("ok") != Some(false);
                if ok {
                    let wait_frames = body
                        .get_i64("step")
                        .or_else(|| body.get_i64("advance"))
                        .unwrap_or(0);
                    if wait_frames > 0 {
                        if let Some(f0) = r.get_i64("frame") {
                            let target = f0 + wait_frames;
                            let wb = JsonValue::obj(vec![("minFrame", JsonValue::Int(target))]);
                            let _ = wait_status_or_bridge(
                                &project,
                                &wb,
                                |st| st.get_bool("isPlaying") != Some(true) || st.get_i64("frame").unwrap_or(-1) >= target,
                                15_000,
                                25,
                            );
                        }
                    }
                }
                McpToolOutcome::Done(mcp_result(
                    vec![text_content(time_summary(&r).join("\n"))],
                    !ok,
                    None,
                    None,
                ))
            }
            "unity_input" => {
                let body = strip_mcp_args(args);
                let action = body.get_str("action").unwrap_or("").to_string();
                // Time control shorthands inside unity_input
                if matches!(action.as_str(), "pause" | "resume" | "step" | "timescale" | "fixed") {
                    let mut tb = JsonValue::Object(Vec::new());
                    match action.as_str() {
                        "pause" => tb.set("pause", JsonValue::Bool(true)),
                        "resume" => tb.set("pause", JsonValue::Bool(false)),
                        "step" => tb.set("step", JsonValue::Int(body.get_i64("frames").unwrap_or(1))),
                        "timescale" => tb.set("scale", body.get("scale").cloned().unwrap_or(JsonValue::Int(1))),
                        "fixed" => {
                            tb.set("fixed", body.get("fps").cloned().unwrap_or(JsonValue::Int(60)));
                            if let Some(seed) = body.get("seed").cloned() {
                                tb.set("seed", seed);
                            }
                            if let Some(held) = body.get_bool("held") {
                                tb.set("hold", JsonValue::Bool(held));
                            }
                        }
                        _ => {}
                    }
                    let r = match call_with_retry(&project, "time", "POST", Some(&tb), 30_000, false) {
                        Ok(v) => v,
                        Err(e) => return mcp_err(e.user_message()),
                    };
                    let ok = r.get_bool("ok") != Some(false);
                    return McpToolOutcome::Done(mcp_result(
                        vec![text_content(time_summary(&r).join("\n"))],
                        !ok,
                        None,
                        None,
                    ));
                }
                let resolved = match with_ui_ids(&project, body) {
                    Ok(v) => v,
                    Err(e) => {
                        return McpToolOutcome::Done(mcp_result(
                            vec![text_content(format!("Error: {e}"))],
                            true,
                            None,
                            None,
                        ));
                    }
                };
                let r = match call_with_retry(&project, "input", "POST", Some(&resolved), 60_000, false) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e.user_message()),
                };
                let ok = r.get_bool("ok") != Some(false);
                if ok && r.get_bool("async") == Some(true) {
                    let wait_f = r.get_i64("waitFrames").unwrap_or(2).max(1);
                    if let Some(f0) = r.get_i64("frame") {
                        let target = f0 + wait_f;
                        let wb = JsonValue::obj(vec![("minFrame", JsonValue::Int(target))]);
                        let _ = wait_status_or_bridge(
                            &project,
                            &wb,
                            |st| st.get_bool("isPlaying") != Some(true) || st.get_i64("frame").unwrap_or(-1) >= target,
                            15_000,
                            25,
                        );
                    }
                }
                McpToolOutcome::Done(mcp_result(
                    vec![text_content(input_summary(&r).join("\n"))],
                    !ok,
                    None,
                    None,
                ))
            }
            "unity_profile" => {
                let frames = args.get_i64("frames").filter(|&n| n > 0).unwrap_or(300);
                let mut body = JsonValue::obj(vec![("frames", JsonValue::Int(frames))]);
                if let Some(m) = args.get("markers").cloned() {
                    body.set("markers", m);
                }
                let s = match call_with_retry(&project, "profile", "POST", Some(&body), 30_000, false) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e.user_message()),
                };
                if s.get_bool("ok") == Some(false) {
                    return McpToolOutcome::Done(mcp_result(
                        vec![text_content(profile_summary(&s).join("\n"))],
                        true,
                        Some(JsonValue::obj(vec![
                            ("ok", JsonValue::Bool(false)),
                            ("frames", JsonValue::Int(0)),
                        ])),
                        None,
                    ));
                }
                let t0 = Instant::now();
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
                            300_000,
                            100,
                        );
                    }
                }
                loop {
                    let mut r = match call_with_retry(&project, "profile", "POST", Some(&read_body), 30_000, true) {
                        Ok(v) => v,
                        Err(e) => return mcp_err(e.user_message()),
                    };
                    if r.get_bool("ok") == Some(false) || r.get_bool("done") == Some(true) {
                        r.set("ms", JsonValue::Int(t0.elapsed().as_millis() as i64));
                        let ok = r.get_bool("ok") != Some(false);
                        let mut sc = JsonValue::obj(vec![
                            ("ok", JsonValue::Bool(ok)),
                            ("frames", JsonValue::Int(r.get_i64("frames").unwrap_or(0))),
                        ]);
                        if let Some(v) = r.get("frameMs").and_then(|f| f.get("avg")).or_else(|| r.get("avgMs")) {
                            sc.set("avgMs", v.clone());
                        }
                        if let Some(v) = r.get("frameMs").and_then(|f| f.get("p95")).or_else(|| r.get("p95Ms")) {
                            sc.set("p95Ms", v.clone());
                        }
                        if let Some(v) = r.get("frameMs").and_then(|f| f.get("max")).or_else(|| r.get("maxMs")) {
                            sc.set("maxMs", v.clone());
                        }
                        return McpToolOutcome::Done(mcp_result(
                            vec![text_content(profile_summary(&r).join("\n"))],
                            !ok,
                            Some(sc),
                            None,
                        ));
                    }
                    if t0.elapsed().as_millis() > 300_000 {
                        return mcp_err("profiling timed out after 300 s (is Play paused?)");
                    }
                    thread::sleep(Duration::from_millis(50));
                }
            }
            "unity_code" => {
                let body = strip_mcp_args(args);
                let r = match hotpatch::code_intel(&project, self.root, &body) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e),
                };
                let ok = r.get_bool("ok") != Some(false);
                let txt = code_intel_summary(&r).join("\n");
                let mut sc = JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(ok)),
                    (
                        "action",
                        JsonValue::Str(
                            r.get_str("action")
                                .or_else(|| args.get_str("action"))
                                .unwrap_or("sym")
                                .to_string(),
                        ),
                    ),
                    (
                        "ms",
                        JsonValue::Int(r.get_i64("ms").or_else(|| r.get_i64("totalMs")).unwrap_or(0)),
                    ),
                ]);
                if let Some(c) = r.get_i64("count") {
                    sc.set("count", JsonValue::Int(c));
                }
                if let Some(t) = r.get_i64("total") {
                    sc.set("total", JsonValue::Int(t));
                }
                if let Some(hp) = r.get_str("hotPatchPrediction").filter(|s| !s.is_empty()) {
                    sc.set("hotPatchPrediction", JsonValue::Str(hp.to_string()));
                }
                McpToolOutcome::Done(mcp_result(vec![text_content(txt)], !ok, Some(sc), None))
            }
            "unity_eval" => {
                let code = args.get_str("code").unwrap_or("");
                if code.trim().is_empty() {
                    return mcp_err("code is required for unity_eval");
                }
                let r = match hotpatch::eval_csharp(&project, self.root, code) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e),
                };
                let ok = r.get_bool("ok") == Some(true);
                let mut lines: Vec<String> = Vec::new();
                if let Some(logs) = r.get("logs").and_then(|v| v.as_array()) {
                    for l in logs {
                        if let Some(s) = l.as_str() {
                            lines.push(format!("log: {s}"));
                        }
                    }
                }
                if ok {
                    lines.push(r.get_str("result").unwrap_or("").to_string());
                    lines.push(format!(
                        "-- {}, {} ms",
                        r.get_str("type").unwrap_or(""),
                        r.get_i64("ms").unwrap_or(0)
                    ));
                } else {
                    lines.push(format!(
                        "ERROR: {}",
                        demangle(r.get_str("error").unwrap_or("compile"))
                    ));
                    if let Some(errs) = r.get("errors").and_then(|v| v.as_array()) {
                        for e in errs {
                            if let Some(s) = e.as_str() {
                                lines.push(s.to_string());
                            }
                        }
                    }
                    if let Some(st) = r.get_str("stack").filter(|s| !s.is_empty()) {
                        lines.push(readable_stack(&project, st));
                    }
                }
                McpToolOutcome::Done(mcp_result(vec![text_content(lines.join("\n"))], !ok, None, None))
            }
            "unity_compile" => {
                let opts = crate::compile_full::CompileOpts {
                    timeout_ms: args.get_i64("timeoutSec").filter(|&n| n > 0).unwrap_or(300) as u64 * 1000,
                    hot: args.get_bool("hot") != Some(false),
                    force: args.get_bool("forceHot") == Some(true),
                    wait: args.get_bool("wait") == Some(true),
                    if_changed: false,
                    restart_play: args.get_bool("restartPlay") == Some(true),
                    require_hot: false,
                    reenable: args.get_bool("reenable") != Some(false),
                    strict: args.get_bool("strict") == Some(true),
                    analyze: args.get_str("analyze").map(|s| s.to_string()),
                    no_analyze: false,
                    burst_fallback: args.get_bool("burstFallback") == Some(true),
                    auto_apply: true,
                    note_source: None,
                };
                self.track_auto_apply(&project);
                let r = match crate::compile_full::compile_project(&project, self.root, &opts) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e),
                };
                let ok = r.get_bool("ok") != Some(false);
                let warnings = r
                    .get("warnings")
                    .cloned()
                    .unwrap_or_else(|| JsonValue::Array(Vec::new()));
                let mut sc = JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(ok)),
                    ("hot", JsonValue::Bool(r.get_bool("hot") == Some(true))),
                    ("compiled", JsonValue::Bool(r.get_bool("compiled") == Some(true))),
                    ("unchanged", JsonValue::Bool(r.get_bool("unchanged") == Some(true))),
                    ("ms", JsonValue::Int(r.get_i64("ms").unwrap_or(0))),
                    ("warnings", warnings.clone()),
                ]);
                if let Some(errs) = r.get("errors").filter(|v| v.as_array().map(|a| !a.is_empty()).unwrap_or(false)) {
                    sc.set("errors", errs.clone());
                }
                let meta = JsonValue::obj(vec![("warnings", warnings)]);
                let lines = crate::compile_full::compile_summary(&project, &r);
                McpToolOutcome::Done(mcp_result(
                    vec![text_content(lines.join("\n"))],
                    !ok,
                    Some(sc),
                    Some(meta),
                ))
            }
            "unity_up" => {
                let opts = crate::unity_lifecycle::UpOpts::default();
                match crate::unity_lifecycle::unity_up(&project, self.root, self.home, &opts, |_| {}) {
                    Ok(r) => {
                        let mode = if r.status.get_bool("batchMode") == Some(true) { ", headless" } else { "" };
                        let verb = if r.started { "Started" } else { "Already running:" };
                        let txt = format!(
                            "{verb} Unity {}, bridge {}{mode}",
                            r.status.get_str("unityVersion").unwrap_or("?"),
                            r.status.get_str("codeVersion").unwrap_or("?")
                        );
                        McpToolOutcome::Done(mcp_result(vec![text_content(txt)], false, None, None))
                    }
                    Err(e) => McpToolOutcome::Done(mcp_result(vec![text_content(format!("Error: {e}"))], true, None, None)),
                }
            }
            "unity_test" => {
                if args.get_bool("init") == Some(true) {
                    let play = args.get_bool("play") == Some(true) || args.get_str("mode") == Some("play");
                    match crate::test_runner::init_tests(&project, play, args.get_str("gameAsmdef")) {
                        Ok((j, _)) => {
                            let txt = j.get_str("text").unwrap_or("initialized").to_string();
                            let sc = JsonValue::obj(vec![
                                ("ok", JsonValue::Bool(true)),
                                ("passed", JsonValue::Int(0)),
                                ("failed", JsonValue::Int(0)),
                                ("skipped", JsonValue::Int(0)),
                                ("total", JsonValue::Int(0)),
                                ("mode", JsonValue::Str(if play { "play" } else { "edit" }.into())),
                            ]);
                            return McpToolOutcome::Done(mcp_result(vec![text_content(txt)], false, Some(sc), None));
                        }
                        Err(e) => return McpToolOutcome::Done(mcp_result(vec![text_content(format!("Error: {e}"))], true, None, None)),
                    }
                }
                let opts = crate::test_runner::TestOpts {
                    mode: args.get_str("mode").unwrap_or("edit").to_string(),
                    filter: args.get_str("filter").map(|s| s.to_string()),
                    category: args.get_str("category").map(|s| s.to_string()),
                    assembly: args.get_str("assembly").map(|s| s.to_string()),
                    fresh: args.get_bool("fresh") == Some(true),
                    auto_compile: true,
                    strict: args.get_bool("strict") == Some(true),
                    analyze: args.get_str("analyze").map(|s| s.to_string()),
                    no_analyze: false,
                    timeout_ms: args.get_i64("timeoutSec").filter(|&n| n > 0).unwrap_or(600) as u64 * 1000,
                    start_timeout_ms: 120_000,
                    auto_apply: true,
                };
                self.track_auto_apply(&project);
                let r = match crate::test_runner::run_tests(&project, self.root, &opts) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e),
                };
                let failed = r.get_i64("failed").unwrap_or(0);
                let has_msg = r.get_str("message").filter(|s| !s.is_empty()).is_some();
                let ok = r.get_bool("ok") != Some(false) && failed == 0 && !has_msg;
                let sc = JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(ok)),
                    ("passed", JsonValue::Int(r.get_i64("passed").unwrap_or(0))),
                    ("failed", JsonValue::Int(failed)),
                    ("skipped", JsonValue::Int(r.get_i64("skipped").unwrap_or(0))),
                    ("total", JsonValue::Int(r.get_i64("total").unwrap_or(0))),
                    ("mode", JsonValue::Str(r.get_str("mode").unwrap_or(&opts.mode).to_string())),
                ]);
                let meta = r
                    .get("warnings")
                    .filter(|v| v.as_array().map(|a| !a.is_empty()).unwrap_or(false))
                    .map(|w| JsonValue::obj(vec![("warnings", w.clone())]));
                McpToolOutcome::Done(mcp_result(
                    vec![text_content(crate::test_runner::test_summary(&project, &r).join("\n"))],
                    !ok,
                    Some(sc),
                    meta,
                ))
            }
            "unity_watch" => {
                let exprs: Vec<String> = args
                    .get("exprs")
                    .and_then(|v| v.as_array())
                    .map(|a| a.iter().filter_map(|x| x.as_str().map(|s| s.to_string())).collect())
                    .unwrap_or_default();
                let opts = crate::watch_trace::WatchOpts {
                    exprs,
                    frames: args.get_i64("frames"),
                    seconds: args.get_f64("seconds"),
                    every: args.get_i64("every").unwrap_or(1),
                    until: args.get_str("until").map(|s| s.to_string()),
                    pause: args.get_bool("pause") == Some(true),
                    timeout_ms: None,
                };
                let r = match crate::watch_trace::watch_values(&project, self.root, &opts) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e),
                };
                let ok = r.get_bool("ok") != Some(false);
                let sc = JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(ok)),
                    ("frames", JsonValue::Int(r.get_i64("frames").unwrap_or(0))),
                    ("samples", JsonValue::Int(r.get_i64("samples").unwrap_or(0))),
                    ("untilHit", JsonValue::Bool(r.get_bool("untilHit") == Some(true))),
                    ("paused", JsonValue::Bool(r.get_bool("paused") == Some(true))),
                ]);
                McpToolOutcome::Done(mcp_result(
                    vec![text_content(crate::watch_trace::watch_summary(&r).join("\n"))],
                    !ok,
                    Some(sc),
                    None,
                ))
            }
            "unity_trace" => {
                let opts = crate::watch_trace::TraceOpts {
                    method: args.get_str("method").unwrap_or("").to_string(),
                    frames: args.get_i64("frames"),
                    seconds: args.get_f64("seconds"),
                    calls: args.get_i64("calls"),
                    args: args.get_bool("args") != Some(false),
                    expr: args.get_str("expr").map(|s| s.to_string()),
                    max: args.get_i64("max").unwrap_or(50),
                    timeout_ms: None,
                };
                let r = match crate::watch_trace::trace_method(&project, self.root, &opts) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e),
                };
                let ok = r.get_bool("ok") != Some(false);
                let mut sc = JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(ok)),
                    ("method", JsonValue::Str(r.get_str("method").unwrap_or(&opts.method).to_string())),
                    ("calls", JsonValue::Int(r.get_i64("totalCalls").or_else(|| r.get_i64("calls")).unwrap_or(0))),
                ]);
                if let Some(p50) = r.get("timing").and_then(|t| t.get("p50Ms")).or_else(|| r.get("p50Ms")) {
                    sc.set("p50Ms", p50.clone());
                }
                if let Some(p95) = r.get("timing").and_then(|t| t.get("p95Ms")).or_else(|| r.get("p95Ms")) {
                    sc.set("p95Ms", p95.clone());
                }
                McpToolOutcome::Done(mcp_result(
                    vec![text_content(crate::watch_trace::trace_summary(&r).join("\n"))],
                    !ok,
                    Some(sc),
                    None,
                ))
            }
            "unity_playcheck" => {
                let scene = args.get_str("scene");
                let seconds = args.get_f64("seconds").unwrap_or(15.0);
                let (j, lines) = match crate::watch_trace::playcheck(&project, self.root, scene, seconds) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e),
                };
                let ok = j.get_bool("ok") == Some(true);
                McpToolOutcome::Done(mcp_result(vec![text_content(lines.join("\n"))], !ok, None, None))
            }
            "unity_shot" => {
                let opts = strip_mcp_args(args);
                let r = match crate::png_image::take_shot_full(&project, self.cwd, &opts) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e),
                };
                let ok = r.get_bool("ok") != Some(false);
                let txt = r
                    .get_str("text")
                    .or_else(|| r.get_str("error"))
                    .unwrap_or("screenshot")
                    .to_string();
                let mut content = vec![text_content(txt)];
                if let Some(files) = r.get("files").and_then(|v| v.as_array()).filter(|a| a.len() > 1 && r.get("contactSheet").is_none()) {
                    for f in files.iter().take(6) {
                        if let Some(fp) = f.get_str("file") {
                            push_captioned_image(&mut content, Path::new(fp));
                        }
                    }
                } else {
                    for k in ["annotated", "shot", "file"] {
                        if let Some(fp) = r.get_str(k) {
                            if push_captioned_image(&mut content, Path::new(fp)) {
                                break;
                            }
                        }
                    }
                }
                if let Some(df) = r.get_str("diff") {
                    push_captioned_image(&mut content, Path::new(df));
                }
                if let Some(ov) = r.get_str("overlay") {
                    push_captioned_image(&mut content, Path::new(ov));
                }
                McpToolOutcome::Done(mcp_result(content, !ok, None, None))
            }
            "unity_cmd" => {
                let cmd_name = args.get_str("cmd").unwrap_or("");
                if cmd_name.is_empty() {
                    return mcp_err("cmd is required for unity_cmd");
                }
                let mut body = JsonValue::obj(vec![("cmd", JsonValue::Str(cmd_name.to_string()))]);
                if let Some(entries) = args.get("args").and_then(|v| v.as_object()) {
                    for (k, v) in entries {
                        body.set(k.clone(), v.clone());
                    }
                }
                let r = match call_with_retry(&project, "cmd", "POST", Some(&body), 120_000, false) {
                    Ok(v) => v,
                    Err(e) => return mcp_err(e.user_message()),
                };
                let ok = r.get_bool("ok") != Some(false);
                if ok && cmd_name == "stop" {
                    let wb = JsonValue::obj(vec![("wantNotPlaying", JsonValue::Bool(true))]);
                    let _ = wait_status_or_bridge(
                        &project,
                        &wb,
                        |st| st.get_bool("isPlaying") != Some(true) && idle(st),
                        30_000,
                        50,
                    );
                    clear_kept_play(&project);
                } else if ok && cmd_name == "play" {
                    let held = r.get_bool("holdArmed") == Some(true);
                    let w = wait_playing(&project, 2, held, 120_000);
                    if !w.ok {
                        return McpToolOutcome::Done(mcp_result(
                            vec![text_content(
                                w.error.unwrap_or_else(|| "could not enter Play mode".into()),
                            )],
                            true,
                            None,
                            None,
                        ));
                    }
                    clear_kept_play(&project);
                }
                let txt = if ok {
                    r.get_str("text")
                        .map(|s| s.to_string())
                        .unwrap_or_else(|| r.to_pretty_string())
                } else {
                    r.to_pretty_string()
                };
                let mut content = vec![text_content(txt)];
                for k in ["annotated", "shot", "out", "file"] {
                    if let Some(f) = r.get_str(k) {
                        if push_captioned_image(&mut content, Path::new(f)) {
                            break;
                        }
                    }
                }
                McpToolOutcome::Done(mcp_result(content, !ok, None, None))
            }
            "unity_down" => {
                let d = data_dir(&project);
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
                        return McpToolOutcome::Done(mcp_result(
                            vec![text_content("GUI Editor is open (will not close the user's work)")],
                            true,
                            None,
                            None,
                        ));
                    }
                    if fs::symlink_metadata(&project)
                        .map(|m| m.file_type().is_symlink())
                        .unwrap_or(false)
                    {
                        return McpToolOutcome::Fallback;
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
                            return mcp_err(format!("headless Unity (PID {pid}) did not exit within 10 s"));
                        }
                    }
                    stop_hotpatch();
                    return McpToolOutcome::Done(mcp_result(
                        vec![text_content("headless Unity closed")],
                        false,
                        None,
                        None,
                    ));
                }
                if !is_unity_lock_held(&project) {
                    clear_kept_play(&project);
                    clear_play_owner(&project);
                    stop_hotpatch();
                    return McpToolOutcome::Done(mcp_result(
                        vec![text_content("Editor not running")],
                        false,
                        None,
                        None,
                    ));
                }
                mcp_err("Unity holds Temp/UnityLockfile but the bridge is not responding (it may be a GUI Editor still starting, compiling, or showing a modal dialog)")
            }
            "unity_worker" => {
                let source = crate::sessions::source_of(&project);
                let act = args.get_str("action").unwrap_or("list");
                let wname = args.get_str("name").unwrap_or("w1");
                let res = match act {
                    "up" => crate::sessions::worker_up(
                        &source,
                        wname,
                        args.get_bool("import") == Some(true),
                        600_000,
                        self.root,
                        self.home,
                    ),
                    "down" => crate::sessions::worker_down(&source, wname, self.home),
                    "rm" => crate::sessions::worker_remove(&source, wname, self.home),
                    _ => Ok(JsonValue::obj(vec![
                        ("ok", JsonValue::Bool(true)),
                        (
                            "source",
                            JsonValue::Str(crate::native_cmds::norm_display(&source)),
                        ),
                        (
                            "workers",
                            JsonValue::Array(crate::sessions::worker_list(&source, self.home)),
                        ),
                    ])),
                };
                match res {
                    Ok(r) => {
                        let ok = r.get_bool("ok") != Some(false);
                        McpToolOutcome::Done(mcp_result(
                            vec![text_content(crate::sessions::worker_summary(&r).join("\n"))],
                            !ok,
                            None,
                            None,
                        ))
                    }
                    Err(e) => McpToolOutcome::Done(mcp_result(
                        vec![text_content(format!("✘ {e}"))],
                        true,
                        None,
                        None,
                    )),
                }
            }
            "unity_scenario" => {
                let Some(steps) = args.get("steps").and_then(|v| v.as_array()) else {
                    return McpToolOutcome::Done(mcp_result(
                        vec![text_content("steps must be a non-empty array of steps")],
                        true,
                        None,
                        None,
                    ));
                };
                let mut sopts = crate::scenario::ScenarioOpts::default();
                sopts.from = args.get_i64("from");
                sopts.keep_playing = args.get_bool("keepPlaying") == Some(true);
                sopts.keep_on_fail = args.get_bool("keepOnFail") != Some(false);
                sopts.stop_on_fail = args.get_bool("stopOnFail") == Some(true);
                sopts.keep_minutes = args.get_f64("keepMinutes");
                sopts.stop_on_error = args.get_bool("stopOnError") != Some(false);
                sopts.logs = args.get_str("logs").unwrap_or("error").to_string();
                sopts.auto_shot = args.get_bool("autoShot") != Some(false);
                sopts.strict = args.get_bool("strict") == Some(true);
                sopts.analyze = args.get_str("analyze").map(|s| s.to_string());
                sopts.no_analyze = args.get_bool("noAnalyze") == Some(true);
                sopts.restart_play = args.get_bool("restartPlay");
                sopts.reenable = args.get_bool("reenable") != Some(false);
                sopts.keep_running = args.get_bool("keepRunning") != Some(false);
                sopts.auto_apply = true;
                self.track_auto_apply(&project);
                match crate::scenario::run_scenario(&project, self.cwd, self.root, steps, &sopts) {
                    Ok(r) => {
                        let ok = r.get_bool("ok") == Some(true);
                        let mut content = vec![text_content(
                            crate::scenario::scenario_summary(&r).join("\n"),
                        )];
                        if let Some(shots) = r.get("shots").and_then(|v| v.as_array()) {
                            let start = shots.len().saturating_sub(6);
                            for sh in &shots[start..] {
                                if let Some(fp) = sh.as_str() {
                                    push_captioned_image(&mut content, Path::new(fp));
                                }
                            }
                        }
                        let st_arr = r
                            .get("steps")
                            .and_then(|v| v.as_array())
                            .unwrap_or(&[]);
                        let passed = st_arr
                            .iter()
                            .filter(|s| s.get_bool("ok") != Some(false))
                            .count() as i64;
                        let mut sc = JsonValue::obj(vec![
                            ("ok", JsonValue::Bool(ok)),
                            ("passed", JsonValue::Int(passed)),
                            ("total", JsonValue::Int(st_arr.len() as i64)),
                            ("ms", JsonValue::Int(r.get_i64("ms").unwrap_or(0))),
                        ]);
                        if let Some(fs) = r.get_i64("failedStep") {
                            sc.set("failedStep", JsonValue::Int(fs));
                        }
                        let meta = r
                            .get("warnings")
                            .filter(|w| w.as_array().map(|a| !a.is_empty()).unwrap_or(false))
                            .map(|w| JsonValue::obj(vec![("warnings", w.clone())]));
                        McpToolOutcome::Done(mcp_result(content, !ok, Some(sc), meta))
                    }
                    Err(e) => McpToolOutcome::Done(mcp_result(
                        vec![text_content(format!("✘ scenario failed: {e}"))],
                        true,
                        None,
                        None,
                    )),
                }
            }
            _ => McpToolOutcome::Fallback,
        }
    }

    fn handle_resource_read(&mut self, uri: &str, params: &JsonValue) -> Result<Option<JsonValue>, String> {
        if let Some(doc) = self.catalog.help_docs.get_str(uri) {
            return Ok(Some(JsonValue::obj(vec![(
                "contents",
                JsonValue::Array(vec![JsonValue::obj(vec![
                    ("uri", JsonValue::Str(uri.to_string())),
                    ("mimeType", JsonValue::Str("text/markdown".into())),
                    ("text", JsonValue::Str(doc.to_string())),
                ])]),
            )])));
        }
        let project = match self.resolve_project_detailed(params) {
            Ok(p) => p,
            Err(e) => return Err(e),
        };
        if crate::has_real_node_mcp(self.tools_dir)
            && has_active_shared_coordination(&project, self.home)
        {
            return Ok(None);
        }
        if uri == "unity://overview" {
            let st = probe_status(&project, 1500);
            let txt = overview::project_overview(&project, false, st.as_ref());
            return Ok(Some(JsonValue::obj(vec![(
                "contents",
                JsonValue::Array(vec![JsonValue::obj(vec![
                    ("uri", JsonValue::Str(uri.to_string())),
                    ("mimeType", JsonValue::Str("text/markdown".into())),
                    ("text", JsonValue::Str(txt)),
                ])]),
            )])));
        }
        if uri == "unity://status" {
            let st = probe_status(&project, 3000).unwrap_or_else(|| {
                JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(false)),
                    ("error", JsonValue::Str("Editor not responding".into())),
                ])
            });
            return Ok(Some(JsonValue::obj(vec![(
                "contents",
                JsonValue::Array(vec![JsonValue::obj(vec![
                    ("uri", JsonValue::Str(uri.to_string())),
                    ("mimeType", JsonValue::Str("application/json".into())),
                    ("text", JsonValue::Str(st.to_pretty_string())),
                ])]),
            )])));
        }
        if uri == "unity://logs/errors" || uri.starts_with("unity://logs/") {
            let types = if uri == "unity://logs/errors" {
                "error"
            } else {
                &uri["unity://logs/".len()..]
            };
            let body = JsonValue::obj(vec![
                ("types", JsonValue::Str(types.to_string())),
                ("limit", JsonValue::Int(if uri == "unity://logs/errors" { 30 } else { 40 })),
                ("stack", JsonValue::Bool(true)),
            ]);
            let r = match call_with_retry(&project, "logs", "POST", Some(&body), 15_000, true) {
                Ok(v) => v,
                Err(e) => return Err(e.user_message()),
            };
            let txt = if r.get_bool("ok") == Some(false) {
                format!("Error: {}", r.get_str("error").unwrap_or("failed"))
            } else {
                let entries = r.get("entries").and_then(|v| v.as_array()).unwrap_or(&[]);
                if entries.is_empty() {
                    if uri == "unity://logs/errors" {
                        "(no errors in Console)".to_string()
                    } else {
                        format!("(no {types} entries in Console)")
                    }
                } else {
                    entries
                        .iter()
                        .map(|e| {
                            let head = format!(
                                "[{}] {}: {}",
                                e.get_i64("i").unwrap_or(0),
                                e.get_str("type").unwrap_or("Log"),
                                demangle(e.get_str("message").unwrap_or(""))
                            );
                            if let Some(st) = e.get_str("stack").filter(|s| !s.is_empty()) {
                                format!("{head}\n{}", readable_stack(&project, st))
                            } else {
                                head
                            }
                        })
                        .collect::<Vec<_>>()
                        .join("\n\n")
                }
            };
            return Ok(Some(JsonValue::obj(vec![(
                "contents",
                JsonValue::Array(vec![JsonValue::obj(vec![
                    ("uri", JsonValue::Str(uri.to_string())),
                    ("mimeType", JsonValue::Str("text/plain".into())),
                    ("text", JsonValue::Str(txt)),
                ])]),
            )])));
        }
        if let Some(rest) = uri.strip_prefix("unity://scene/").and_then(|r| r.strip_suffix("/tree")) {
            let scene = percent_decode(rest);
            let body = JsonValue::obj(vec![
                ("scene", JsonValue::Str(scene)),
                ("depth", JsonValue::Int(8)),
            ]);
            let r = match call_with_retry(&project, "tree", "POST", Some(&body), 30_000, true) {
                Ok(v) => v,
                Err(e) => return Err(e.user_message()),
            };
            let txt = r
                .get_str("text")
                .map(|s| s.to_string())
                .unwrap_or_else(|| r.to_pretty_string());
            return Ok(Some(JsonValue::obj(vec![(
                "contents",
                JsonValue::Array(vec![JsonValue::obj(vec![
                    ("uri", JsonValue::Str(uri.to_string())),
                    ("mimeType", JsonValue::Str("text/plain".into())),
                    ("text", JsonValue::Str(txt)),
                ])]),
            )])));
        }
        if let Some(rest) = uri.strip_prefix("unity://object/") {
            let obj_path = percent_decode(rest);
            let body = JsonValue::obj(vec![
                ("path", JsonValue::Str(obj_path)),
                ("live", JsonValue::Bool(true)),
            ]);
            let r = match call_with_retry(&project, "get", "POST", Some(&body), 30_000, true) {
                Ok(v) => v,
                Err(e) => return Err(e.user_message()),
            };
            let txt = r
                .get_str("text")
                .map(|s| s.to_string())
                .unwrap_or_else(|| r.to_pretty_string());
            return Ok(Some(JsonValue::obj(vec![(
                "contents",
                JsonValue::Array(vec![JsonValue::obj(vec![
                    ("uri", JsonValue::Str(uri.to_string())),
                    ("mimeType", JsonValue::Str("text/plain".into())),
                    ("text", JsonValue::Str(txt)),
                ])]),
            )])));
        }
        Err(format!("Unknown resource URI: {uri}"))
    }

    fn handle_message(&mut self, raw_line: &str, msg: &JsonValue) {
        let method = msg.get_str("method").unwrap_or("");
        let Some(id) = msg.get("id") else {
            // Notification (no id)
            if method == "notifications/cancelled" {
                if let Some(w) = self.node_worker.as_mut() {
                    w.send_notification(raw_line);
                }
            }
            return;
        };
        let params = msg
            .get("params")
            .cloned()
            .unwrap_or_else(|| JsonValue::Object(Vec::new()));

        match method {
            "initialize" => {
                self.init_msg = Some(msg.clone());
                self.prewarm_in_bg();
                let proto = params
                    .get_str("protocolVersion")
                    .unwrap_or("2025-06-18")
                    .to_string();
                let can_sub = crate::has_real_node_mcp(self.tools_dir);
                let res = JsonValue::obj(vec![
                    ("protocolVersion", JsonValue::Str(proto)),
                    (
                        "capabilities",
                        JsonValue::obj(vec![
                            ("tools", JsonValue::obj(vec![("listChanged", JsonValue::Bool(true))])),
                            (
                                "resources",
                                JsonValue::obj(vec![
                                    ("subscribe", JsonValue::Bool(can_sub)),
                                    ("listChanged", JsonValue::Bool(false)),
                                ]),
                            ),
                            ("prompts", JsonValue::obj(vec![("listChanged", JsonValue::Bool(false))])),
                            ("logging", JsonValue::Object(Vec::new())),
                            ("completions", JsonValue::Object(Vec::new())),
                        ]),
                    ),
                    (
                        "serverInfo",
                        JsonValue::obj(vec![
                            ("name", JsonValue::Str("unitylab".into())),
                            ("version", JsonValue::Str(self.version.clone())),
                        ]),
                    ),
                    ("instructions", JsonValue::Str(self.catalog.instructions.clone())),
                ]);
                send_reply(id, res);
            }
            "ping" | "logging/setLevel" => send_reply(id, JsonValue::Object(Vec::new())),
            "tools/list" => {
                let tools = self.catalog.visible_tools(&self.enabled_groups);
                send_reply(id, JsonValue::obj(vec![("tools", JsonValue::Array(tools))]));
            }
            "resources/list" => {
                send_reply(id, JsonValue::obj(vec![("resources", self.catalog.resources.clone())]));
            }
            "resources/templates/list" => {
                send_reply(
                    id,
                    JsonValue::obj(vec![("resourceTemplates", self.catalog.resource_templates.clone())]),
                );
            }
            "resources/subscribe" | "resources/unsubscribe" => {
                if crate::has_real_node_mcp(self.tools_dir) {
                    self.forward_to_node(raw_line, id);
                } else {
                    send_reply(id, JsonValue::Object(Vec::new()));
                }
            }
            "resources/read" => {
                let uri = params.get_str("uri").unwrap_or("");
                match self.handle_resource_read(uri, &params) {
                    Ok(Some(res)) => send_reply(id, res),
                    Ok(None) => self.forward_to_node(raw_line, id),
                    Err(e) => send_error(id, -32602, &e),
                }
            }
            "prompts/list" => {
                send_reply(id, JsonValue::obj(vec![("prompts", self.catalog.prompts.clone())]));
            }
            "prompts/get" => {
                let pname = params.get_str("name").unwrap_or("");
                let pargs = params
                    .get("arguments")
                    .cloned()
                    .unwrap_or_else(|| JsonValue::Object(Vec::new()));
                match build_prompt(pname, &pargs) {
                    Ok(res) => send_reply(id, res),
                    Err(e) => send_error(id, -32602, &e),
                }
            }
            "completion/complete" => {
                let ref_type = params
                    .get("ref")
                    .and_then(|r| r.get_str("type"))
                    .unwrap_or("");
                let arg_name = params
                    .get("argument")
                    .and_then(|a| a.get_str("name"))
                    .unwrap_or("");
                let prefix = params
                    .get("argument")
                    .and_then(|a| a.get_str("value"))
                    .unwrap_or("")
                    .to_ascii_lowercase();
                let mut vals: Vec<String> = Vec::new();
                if ref_type == "ref/prompt" && arg_name == "frames" {
                    vals = ["60", "120", "180", "300"].iter().map(|s| s.to_string()).collect();
                } else if ref_type == "ref/resource" && arg_name == "types" {
                    vals = ["error", "error,warning", "error,warning,log"]
                        .iter()
                        .map(|s| s.to_string())
                        .collect();
                } else if arg_name == "scene" {
                    if let Some(proj) = self.resolve_project(&JsonValue::Object(Vec::new())) {
                        let ov = overview::project_overview(&proj, false, None);
                        for tok in ov.split(|c: char| c.is_whitespace() || matches!(c, ',' | ')' | '(')) {
                            if tok.starts_with("Assets/") && tok.to_ascii_lowercase().ends_with(".unity") {
                                if !vals.contains(&tok.to_string()) {
                                    vals.push(tok.to_string());
                                }
                            }
                        }
                    }
                }
                let filtered: Vec<JsonValue> = vals
                    .into_iter()
                    .filter(|v| v.to_ascii_lowercase().contains(&prefix))
                    .take(20)
                    .map(JsonValue::Str)
                    .collect();
                let total = filtered.len() as i64;
                send_reply(
                    id,
                    JsonValue::obj(vec![(
                        "completion",
                        JsonValue::obj(vec![
                            ("values", JsonValue::Array(filtered)),
                            ("total", JsonValue::Int(total)),
                            ("hasMore", JsonValue::Bool(false)),
                        ]),
                    )]),
                );
            }
            "tools/call" => {
                let tool_name = params.get_str("name").unwrap_or("");
                if !self.catalog.has_tool(tool_name) {
                    send_error(id, -32602, &format!("Unknown tool {tool_name}"));
                    return;
                }
                let args = params
                    .get("arguments")
                    .cloned()
                    .unwrap_or_else(|| JsonValue::Object(Vec::new()));
                let t0 = Instant::now();
                let short_cmd = tool_name.strip_prefix("unity_").unwrap_or(tool_name);
                match self.run_native_tool(tool_name, &args) {
                    McpToolOutcome::Done(mut res) => {
                        let is_err = res.get_bool("isError") == Some(true);
                        let mut err_text = String::new();
                            if is_err {
                                err_text = res
                                    .get("content")
                                    .and_then(|v| v.as_array())
                                    .and_then(|a| a.iter().find(|c| c.get_str("type") == Some("text")))
                                    .and_then(|c| c.get_str("text"))
                                    .unwrap_or("?")
                                    .to_string();
                                crate::help_errors::log_tool_error(self.home, tool_name, &args, &err_text);
                            if let Some(info) = describe_error(&err_text, Some(short_cmd), true) {
                                let next_lines: Vec<String> = error_next_lines(&info)
                                    .into_iter()
                                    .map(|l| l.trim().to_string())
                                    .collect();
                                if !next_lines.is_empty() {
                                    if let Some(JsonValue::Array(arr)) = res.get_mut("content") {
                                        arr.push(text_content(next_lines.join("\n")));
                                    }
                                }
                                let info_json = info.to_json(&err_text);
                                if let Some(meta) = res.get_mut("_meta") {
                                    meta.set("errorInfo", info_json);
                                } else {
                                    res.set(
                                        "_meta",
                                        JsonValue::obj(vec![("errorInfo", info_json)]),
                                    );
                                }
                            }
                        }
                        send_reply(id, res);
                        if tool_name != "unity_tools" {
                            if let Some(proj) = self.last_project.clone() {
                                usage::log_usage(
                                    &proj,
                                    "mcp",
                                    short_cmd,
                                    t0.elapsed().as_millis() as u64,
                                    !is_err,
                                    &err_text,
                                );
                            }
                        }
                    }
                    McpToolOutcome::Fallback => {
                        self.forward_to_node(raw_line, id);
                    }
                }
            }
            _ => send_error(id, -32601, &format!("Unsupported method {method}")),
        }
    }
}

fn read_version(root: &Path) -> String {
    if let Ok(raw) = fs::read_to_string(root.join("unity-package").join("package.json")) {
        if let Ok(v) = parse_json(&raw) {
            if let Some(ver) = v.get_str("version").filter(|s| !s.is_empty()) {
                return ver.to_string();
            }
        }
    }
    if let Ok(raw) = fs::read_to_string(root.join("version.txt")) {
        let t = raw.trim();
        if !t.is_empty() {
            return t.to_string();
        }
    }
    env!("CARGO_PKG_VERSION").to_string()
}

pub fn run_stdio_mcp(
    tools_dir: &Path,
    root: &Path,
    home: &Path,
    cwd: &Path,
) -> i32 {
    let catalog = match McpCatalog::load() {
        Ok(c) => c,
        Err(e) => {
            eprintln!("[unitylab] failed to parse embedded MCP catalog: {e}");
            return 1;
        }
    };
    let mut state = McpState {
        tools_dir,
        root,
        home,
        cwd,
        version: read_version(root),
        catalog,
        enabled_groups: HashSet::new(),
        last_project: None,
        warmed_projects: HashSet::new(),
        auto_apply_projects: Vec::new(),
        init_msg: None,
        node_worker: None,
    };

    let stdin = io::stdin();
    let mut reader = BufReader::new(stdin.lock());
    let mut line = String::new();
    loop {
        line.clear();
        match reader.read_line(&mut line) {
            Ok(0) => break,
            Ok(_) => {
                let clean = line.trim_start_matches('\u{FEFF}').trim();
                if clean.is_empty() {
                    continue;
                }
                match parse_json(clean) {
                    Err(_) => send_error(&JsonValue::Null, -32700, "Invalid JSON"),
                    Ok(val) => {
                        if val.as_object().is_none() {
                            send_error(&JsonValue::Null, -32600, "Invalid JSON-RPC request");
                        } else {
                            state.handle_message(clean, &val);
                        }
                    }
                }
            }
            Err(_) => break,
        }
    }
    for p in &state.auto_apply_projects {
        hotpatch::hot_stop_auto_apply(p, root);
    }
    0
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn embedded_catalog_matches_compact_22_and_full_39() {
        let cat = McpCatalog::load().expect("catalog parses");
        assert_eq!(cat.compact_tools.len(), 22);
        assert_eq!(cat.full_tools.len(), 39);
        assert_eq!(cat.visible_tools(&HashSet::new()).len(), 22);
        let mut g = HashSet::new();
        g.insert("time_input".to_string());
        assert_eq!(cat.visible_tools(&g).len(), 23);
    }

    #[test]
    fn base64_and_rql_fields_work() {
        assert_eq!(base64_encode(b""), "");
        assert_eq!(base64_encode(b"f"), "Zg==");
        assert_eq!(base64_encode(b"fo"), "Zm8=");
        assert_eq!(base64_encode(b"foo"), "Zm9v");
        assert_eq!(base64_encode(b"foobar"), "Zm9vYmFy");

        let sample = JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("screen", JsonValue::Str("1920x1080".into())),
            ("text", JsonValue::Str("verbose".into())),
            (
                "items",
                JsonValue::Array(vec![JsonValue::obj(vec![
                    ("id", JsonValue::Str("1".into())),
                    ("path", JsonValue::Str("Canvas/Btn".into())),
                    ("extra", JsonValue::Int(99)),
                ])]),
            ),
        ]);
        let filtered = apply_rql_fields(&sample, &["id".into(), "path".into()]);
        assert!(filtered.get("text").is_none());
        let item0 = &filtered.get("items").unwrap().as_array().unwrap()[0];
        assert_eq!(item0.get_str("id"), Some("1"));
        assert_eq!(item0.get_str("path"), Some("Canvas/Btn"));
        assert!(item0.get("extra").is_none());
    }
}
