// Native Rust client & lifecycle manager for the HotPatch Roslyn daemon (HotPatch.dll serve).
// Matches tools/client/project-lifecycle.mjs & tools/client/bridge-discovery.mjs.

use std::collections::HashMap;
use std::env;
use std::fs;
use std::os::windows::fs::MetadataExt;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};
use std::thread;
use std::time::{Duration, Instant};

use crate::bridge::{
    data_dir, http_json_custom, mppm_clone, pid_alive, probe_status, random_hex,
    read_bridge_connection,
};
use crate::bridge_wait::{call_with_retry, has_cap};
use crate::json::{parse_json, JsonValue};
use crate::refs;
use crate::{hex_lower, sha1};

#[derive(Debug, Clone)]
pub struct HotEndpoint {
    pub port: u16,
    pub token: Option<String>,
}

fn is_repo_install(root: &Path) -> bool {
    root.join("tools")
        .join("hotpatch")
        .join("HotPatch.csproj")
        .is_file()
        && root
            .join("unity-package")
            .join("Editor")
            .join("UnityLabVersion.cs")
            .is_file()
}

pub fn hot_bin_dir(root: &Path) -> PathBuf {
    if let Ok(ov) = env::var("UNITYLAB_TEST_HOTPATCH_BIN") {
        let t = ov.trim();
        if !t.is_empty() {
            return PathBuf::from(t);
        }
    }
    root.join("tools").join("hotpatch").join("bin")
}

pub fn hot_dll_path(root: &Path) -> PathBuf {
    hot_bin_dir(root).join("HotPatch.dll")
}

/// Collect Unity Hub editor root folders + exact editor locations from Unity Hub configs
/// (`secondaryInstallPath.json`, `editors-v2.json`, and default Program Files paths).
fn unity_hub_roots_and_editors() -> (Vec<PathBuf>, Vec<(String, PathBuf)>) {
    let mut roots: Vec<PathBuf> = Vec::new();
    let mut editors: Vec<(String, PathBuf)> = Vec::new();
    let mut seen_roots = std::collections::HashSet::<String>::new();
    let mut push_root = |p: PathBuf| {
        let key = p.to_string_lossy().replace('\\', "/").trim_end_matches('/').to_ascii_lowercase();
        if !key.is_empty() && seen_roots.insert(key) {
            roots.push(p);
        }
    };

    if let Ok(appdata) = env::var("APPDATA") {
        let hub_dir = PathBuf::from(&appdata).join("UnityHub");
        // secondaryInstallPath.json stores a JSON string (e.g. "D:\\Unity\\Hub\\Editor")
        if let Ok(raw) = fs::read_to_string(hub_dir.join("secondaryInstallPath.json")) {
            let trimmed = raw.trim();
            if let Ok(JsonValue::Str(s)) = parse_json(trimmed) {
                let s = s.trim();
                if !s.is_empty() {
                    push_root(PathBuf::from(s));
                }
            } else {
                let unquoted = trimmed.trim_matches('"').trim();
                if !unquoted.is_empty() && !unquoted.starts_with('{') && !unquoted.starts_with('[') {
                    push_root(PathBuf::from(unquoted));
                }
            }
        }
        let hub_json = hub_dir.join("editors-v2.json");
        if let Ok(raw) = fs::read_to_string(&hub_json) {
            if let Ok(v) = parse_json(&raw) {
                if let Some(arr) = v.get("data").and_then(|d| d.as_array()) {
                    for item in arr {
                        let ver = item.get_str("version").unwrap_or("").to_string();
                        let loc = item
                            .get("location")
                            .and_then(|l| {
                                l.as_str()
                                    .or_else(|| l.as_array().and_then(|a| a.first()).and_then(|x| x.as_str()))
                            })
                            .unwrap_or("");
                        if !loc.is_empty() {
                            let exe = PathBuf::from(loc);
                            if exe.is_file() {
                                editors.push((ver, exe.clone()));
                            }
                            if let Some(p) = exe.parent().and_then(|e| e.parent()).and_then(|v| v.parent()) {
                                push_root(p.to_path_buf());
                            }
                        }
                    }
                }
            }
        }
    }
    push_root(PathBuf::from(r"C:\Program Files\Unity\Hub\Editor"));
    push_root(PathBuf::from(r"C:\Program Files (x86)\Unity\Hub\Editor"));
    (roots, editors)
}

/// Find installed Unity Editor executable (matching bridge-discovery.mjs:unityExe).
pub fn find_unity_exe(project: &Path) -> Option<PathBuf> {
    if let Ok(v) = env::var("UNITY_EXE") {
        let p = PathBuf::from(v.trim());
        if p.is_file() {
            return Some(p);
        }
    }
    let want_ver = fs::read_to_string(
        project
            .join("ProjectSettings")
            .join("ProjectVersion.txt"),
    )
    .ok()
    .and_then(|txt| {
        txt.lines().find_map(|l| {
            l.trim_start()
                .strip_prefix("m_EditorVersion:")
                .map(|r| r.trim().split_whitespace().next().unwrap_or("").to_string())
        })
    })
    .filter(|s| !s.is_empty());

    let (roots, editors) = unity_hub_roots_and_editors();

    if let Some(ref wv) = want_ver {
        for r in &roots {
            let cand = r.join(wv).join("Editor").join("Unity.exe");
            if cand.is_file() {
                return Some(cand);
            }
        }
        for (ver, exe) in &editors {
            if ver == wv && exe.is_file() {
                return Some(exe.clone());
            }
        }
    }
    // Fallback: newest Unity 6+ Editor in Hub roots / editors-v2.json
    let mut cands: Vec<(String, PathBuf)> = editors;
    for r in &roots {
        let Ok(rd) = fs::read_dir(r) else { continue };
        for e in rd.flatten() {
            let name = e.file_name().to_string_lossy().into_owned();
            let exe = e.path().join("Editor").join("Unity.exe");
            if exe.is_file() {
                cands.push((name, exe));
            }
        }
    }
    cands.sort_by(|a, b| {
        let a6 = u8::from(a.0.starts_with("6000."));
        let b6 = u8::from(b.0.starts_with("6000."));
        b6.cmp(&a6).then_with(|| b.0.cmp(&a.0))
    });
    cands.into_iter().next().map(|(_, p)| p)
}

fn roslyn_from_exe(exe: &Path) -> Option<PathBuf> {
    let data = exe.parent()?.join("Data");
    for rel in ["DotNetSdkRoslyn", "Tools/Roslyn"] {
        let cand = data.join(rel);
        if cand.join("Microsoft.CodeAnalysis.dll").is_file()
            && cand.join("Microsoft.CodeAnalysis.CSharp.dll").is_file()
        {
            return Some(cand);
        }
    }
    None
}

pub fn roslyn_dir_for(project: &Path) -> Option<PathBuf> {
    if let Ok(ov) = env::var("UNITYLAB_ROSLYN_DIR") {
        let p = PathBuf::from(ov.trim());
        if p.join("Microsoft.CodeAnalysis.dll").is_file()
            && p.join("Microsoft.CodeAnalysis.CSharp.dll").is_file()
        {
            return Some(p);
        }
    }
    if let Some(exe) = find_unity_exe(project) {
        if let Some(dir) = roslyn_from_exe(&exe) {
            return Some(dir);
        }
    }
    let (roots, editors) = unity_hub_roots_and_editors();
    let mut cands: Vec<(String, PathBuf)> = Vec::new();
    for (ver, exe) in editors {
        if let Some(d) = roslyn_from_exe(&exe) {
            cands.push((ver, d));
        }
    }
    for r in &roots {
        let Ok(rd) = fs::read_dir(r) else { continue };
        for e in rd.flatten() {
            let ver = e.file_name().to_string_lossy().into_owned();
            let exe = e.path().join("Editor").join("Unity.exe");
            if let Some(d) = roslyn_from_exe(&exe) {
                cands.push((ver, d));
            }
        }
    }
    cands.sort_by(|a, b| {
        let a6 = u8::from(a.0.starts_with("6000."));
        let b6 = u8::from(b.0.starts_with("6000."));
        b6.cmp(&a6).then_with(|| b.0.cmp(&a.0))
    });
    cands.into_iter().next().map(|(_, d)| d)
}

pub fn dotnet_for(project: &Path) -> Option<PathBuf> {
    if let Ok(ov) = env::var("UNITYLAB_DOTNET") {
        let p = PathBuf::from(ov.trim());
        if p.is_file() {
            return Some(p);
        }
    }
    if let Some(exe) = find_unity_exe(project) {
        if let Some(ed) = exe.parent() {
            let cand = ed.join("Data").join("NetCoreRuntime").join("dotnet.exe");
            if cand.is_file() {
                return Some(cand);
            }
        }
    }
    // Check any installed Unity 6 NetCoreRuntime before falling back to system PATH
    let (roots, editors) = unity_hub_roots_and_editors();
    for (_, exe) in editors {
        if let Some(ed) = exe.parent() {
            let cand = ed.join("Data").join("NetCoreRuntime").join("dotnet.exe");
            if cand.is_file() {
                return Some(cand);
            }
        }
    }
    for r in &roots {
        let Ok(rd) = fs::read_dir(r) else { continue };
        for e in rd.flatten() {
            let cand = e
                .path()
                .join("Editor")
                .join("Data")
                .join("NetCoreRuntime")
                .join("dotnet.exe");
            if cand.is_file() {
                return Some(cand);
            }
        }
    }
    // Fallback: dotnet on PATH
    for dir in env::var_os("PATH")
        .map(|p| env::split_paths(&p).collect::<Vec<_>>())
        .unwrap_or_default()
    {
        let cand = dir.join("dotnet.exe");
        if cand.is_file() {
            return Some(cand);
        }
    }
    None
}

fn copy_dir_recursive(src: &Path, dst: &Path) -> std::io::Result<()> {
    fs::create_dir_all(dst)?;
    for e in fs::read_dir(src)?.flatten() {
        let sp = e.path();
        let dp = dst.join(e.file_name());
        if e.file_type().map(|t| t.is_dir()).unwrap_or(false) {
            copy_dir_recursive(&sp, &dp)?;
        } else {
            fs::copy(&sp, &dp)?;
        }
    }
    Ok(())
}

fn hot_run_copy(root: &Path) -> Result<PathBuf, String> {
    let bin_dir = hot_bin_dir(root);
    let dll = bin_dir.join("HotPatch.dll");
    let meta = fs::metadata(&dll).map_err(|_| format!("HotPatch.dll not found at {}", dll.display()))?;
    let mtime_ms = meta
        .last_write_time()
        .saturating_sub(116_444_736_000_000_000)
        / 10_000;

    let run_root = if env::var("UNITYLAB_TEST_HOTPATCH_BIN")
        .ok()
        .filter(|s| !s.trim().is_empty())
        .is_some()
    {
        bin_dir
            .parent()
            .unwrap_or(&bin_dir)
            .join("hotpatch-run")
    } else if is_repo_install(root) {
        root.join("tools").join("hotpatch").join("run")
    } else {
        let key = hex_lower(&sha1(
            bin_dir.to_string_lossy().to_ascii_lowercase().as_bytes(),
        ));
        env::temp_dir()
            .join("unitylab-hotpatch-run")
            .join(&key[..10])
    };
    let dir = run_root.join(mtime_ms.to_string());
    let target_dll = dir.join("HotPatch.dll");
    if !target_dll.is_file() {
        fs::create_dir_all(&run_root).map_err(|e| e.to_string())?;
        let tmp = run_root.join(format!("{mtime_ms}.tmp-{}-{}", std::process::id(), random_hex(3)));
        copy_dir_recursive(&bin_dir, &tmp).map_err(|e| e.to_string())?;
        if fs::rename(&tmp, &dir).is_err() && !target_dll.is_file() {
            let _ = copy_dir_recursive(&bin_dir, &dir);
            let _ = fs::remove_dir_all(&tmp);
        }
        if !target_dll.is_file() {
            return Err(format!("could not prepare the HotPatch run folder {}", dir.display()));
        }
    }
    Ok(target_dll)
}

pub fn hot_post(
    ep: &HotEndpoint,
    op: &str,
    body: &JsonValue,
    timeout_ms: u64,
) -> Result<JsonValue, String> {
    let body_str = body.to_compact_string();
    let mut hdrs: Vec<(&str, &str)> = vec![("Content-Type", "application/json")];
    if let Some(ref tok) = ep.token {
        hdrs.push(("X-HotPatch-Token", tok.as_str()));
    }
    let res = http_json_custom(ep.port, op, "POST", &hdrs, Some(&body_str), timeout_ms)
        .map_err(|e| format!("HotPatch /{op} failed: {e:?}"))?;
    if !(200..300).contains(&res.status) {
        let msg = res
            .data
            .get_str("error")
            .map(|s| s.to_string())
            .unwrap_or_else(|| format!("HotPatch HTTP {}", res.status));
        return Err(msg);
    }
    Ok(res.data)
}

fn check_alive(st: &JsonValue, project: &Path, dll_ticks: i128) -> Option<HotEndpoint> {
    let port = st.get_i64("port").and_then(|p| u16::try_from(p).ok()).filter(|&p| p > 0)?;
    let pid = st.get_i64("pid").and_then(|p| u32::try_from(p).ok()).unwrap_or(0);
    let token = st
        .get_str("token")
        .filter(|s| !s.is_empty())
        .map(|s| s.to_string());
    let ep = HotEndpoint { port, token };
    let mut ping: Option<JsonValue> = None;
    for _ in 0..4 {
        if let Ok(r) = hot_post(&ep, "ping", &JsonValue::Object(Vec::new()), 3000) {
            if r.get_bool("ok") == Some(true) {
                ping = Some(r);
                break;
            }
        }
        if pid > 0 && !pid_alive(pid) {
            break;
        }
    }
    let ping = ping?;
    if let Some(pp) = ping.get_str("project") {
        let a = fs::canonicalize(pp)
            .unwrap_or_else(|_| PathBuf::from(pp))
            .to_string_lossy()
            .replace('\\', "/")
            .trim_end_matches('/')
            .to_ascii_lowercase();
        let b = fs::canonicalize(project)
            .unwrap_or_else(|_| project.to_path_buf())
            .to_string_lossy()
            .replace('\\', "/")
            .trim_end_matches('/')
            .to_ascii_lowercase();
        if a != b {
            return None;
        }
    }
    // Check DLL timestamp match (within 2 ms = 20,000 .NET ticks)
    let ver_ok = ping
        .get("version")
        .and_then(|v| match v {
            JsonValue::Int(i) => Some(*i as i128),
            JsonValue::Str(s) => s.trim().parse::<i128>().ok(),
            _ => None,
        })
        .map(|v| (v - dll_ticks).abs() <= 20_000)
        .unwrap_or(false);
    if !ver_ok {
        let _ = hot_post(&ep, "quit", &JsonValue::Object(Vec::new()), 2000);
        return None;
    }
    Some(ep)
}

struct CachedHotEp {
    ep: HotEndpoint,
    pid: u32,
    state_mtime: u64,
    state_len: u64,
    dll_ticks: i128,
}

static HOT_EP_CACHE: OnceLock<Mutex<HashMap<String, CachedHotEp>>> = OnceLock::new();
static PENDING_SNAPSHOTS: OnceLock<Mutex<HashMap<String, thread::JoinHandle<()>>>> = OnceLock::new();

fn hot_proj_key(project: &Path) -> String {
    project
        .to_string_lossy()
        .replace('\\', "/")
        .trim_end_matches('/')
        .to_ascii_lowercase()
}

pub fn invalidate_hot_daemon(project: &Path) {
    let key = hot_proj_key(project);
    let old = HOT_EP_CACHE
        .get()
        .and_then(|m| m.lock().ok())
        .and_then(|mut g| g.remove(&key));
    if let Some(c) = old {
        crate::bridge::drop_http_pool(c.ep.port);
    }
}

/// Ensures the HotPatch Roslyn daemon is running for `project` (returning its port & token).
/// Caches verified endpoints by hotpatch.json (mtime, len) + dll_ticks + live PID to skip redundant /ping round-trips.
/// Does NOT run `dotnet build` in repo mode (if HotPatch.dll is missing in repo mode, returns Err so Node can build it).
pub fn hot_daemon(project: &Path, root: &Path, start: bool) -> Result<Option<HotEndpoint>, String> {
    let dll = hot_dll_path(root);
    if !dll.is_file() {
        return Ok(None);
    }
    let dll_meta = fs::metadata(&dll).map_err(|e| e.to_string())?;
    let mtime_ms = dll_meta
        .last_write_time()
        .saturating_sub(116_444_736_000_000_000)
        / 10_000;
    let dll_ticks: i128 = (mtime_ms as i128) * 10_000 + 621_355_968_000_000_000;

    let d_dir = data_dir(project);
    let state_file = d_dir.join("hotpatch.json");
    let proj_key = hot_proj_key(project);
    if let Ok(sf_meta) = fs::metadata(&state_file) {
        let sf_mtime = sf_meta.last_write_time();
        let sf_len = sf_meta.len();
        let cache = HOT_EP_CACHE.get_or_init(|| Mutex::new(HashMap::new()));
        if let Ok(g) = cache.lock() {
            if let Some(hit) = g.get(&proj_key) {
                if hit.state_mtime == sf_mtime
                    && hit.state_len == sf_len
                    && hit.dll_ticks == dll_ticks
                    && (hit.pid == 0 || pid_alive(hit.pid))
                {
                    return Ok(Some(hit.ep.clone()));
                }
            }
        }
        if let Ok(raw) = fs::read_to_string(&state_file) {
            if let Ok(st) = parse_json(&raw) {
                if let Some(ep) = check_alive(&st, project, dll_ticks) {
                    let pid = st.get_i64("pid").and_then(|p| u32::try_from(p).ok()).unwrap_or(0);
                    if let Ok(mut g) = cache.lock() {
                        g.insert(
                            proj_key,
                            CachedHotEp {
                                ep: ep.clone(),
                                pid,
                                state_mtime: sf_mtime,
                                state_len: sf_len,
                                dll_ticks,
                            },
                        );
                    }
                    return Ok(Some(ep));
                }
            }
        }
    }
    if !start {
        return Ok(None);
    }

    let dotnet = dotnet_for(project).ok_or_else(|| {
        "HotPatch requires a .NET runtime (shipped inside Unity 6 Editor/Data/NetCoreRuntime, or .NET 6+ SDK)".to_string()
    })?;
    let run_dll = hot_run_copy(root)?;
    let _ = fs::create_dir_all(&d_dir);

    let mut args: Vec<String> = vec![
        run_dll.to_string_lossy().into_owned(),
        "serve".to_string(),
        "--project".to_string(),
        project.to_string_lossy().into_owned(),
        "--data".to_string(),
        d_dir.to_string_lossy().into_owned(),
    ];
    if let Some(conn) = read_bridge_connection(project) {
        if conn.process_id > 0 && pid_alive(conn.process_id) {
            args.push("--unity-pid".to_string());
            args.push(conn.process_id.to_string());
        }
    }
    if let Some(rdir) = roslyn_dir_for(project) {
        args.push("--roslyn-dir".to_string());
        args.push(rdir.to_string_lossy().into_owned());
    }

    let stderr_log = d_dir.join("hotpatch-startup.log");
    let extra_env: Vec<(&str, &str)> = if env::var_os("DOTNET_TC_CallCountingDelayMs").is_none() {
        vec![("DOTNET_TC_CallCountingDelayMs", "0")]
    } else {
        Vec::new()
    };
    let child = crate::unity_lifecycle::spawn_detached_process(
        &dotnet,
        &args,
        &env::temp_dir(),
        &extra_env,
        Some(&stderr_log),
    )
    .map_err(|e| format!("HotPatch could not start {}: {e}", dotnet.display()))?;

    let t0 = Instant::now();
    let deadline = t0 + Duration::from_secs(60);
    while Instant::now() < deadline {
        thread::sleep(Duration::from_millis(60));
        if let Ok(sf_meta) = fs::metadata(&state_file) {
            if let Ok(raw) = fs::read_to_string(&state_file) {
                if let Ok(st) = parse_json(&raw) {
                    if let Some(ep) = check_alive(&st, project, dll_ticks) {
                        let pid = st.get_i64("pid").and_then(|p| u32::try_from(p).ok()).unwrap_or(0);
                        let cache = HOT_EP_CACHE.get_or_init(|| Mutex::new(HashMap::new()));
                        if let Ok(mut g) = cache.lock() {
                            g.insert(
                                proj_key,
                                CachedHotEp {
                                    ep: ep.clone(),
                                    pid,
                                    state_mtime: sf_meta.last_write_time(),
                                    state_len: sf_meta.len(),
                                    dll_ticks,
                                },
                            );
                        }
                        return Ok(Some(ep));
                    }
                }
            }
        }
        if let Some(exit_code) = child.try_exit_code() {
            let detail = fs::read_to_string(&stderr_log)
                .ok()
                .map(|s| {
                    s.lines()
                        .map(|l| l.trim())
                        .filter(|l| !l.is_empty())
                        .take(6)
                        .collect::<Vec<_>>()
                        .join(" | ")
                })
                .filter(|s| !s.is_empty());
            return Err(match detail {
                Some(d) => format!("HotPatch exited during startup (code {exit_code}): {d}"),
                None => format!("HotPatch exited during startup (code {exit_code})"),
            });
        }
    }
    Err("HotPatch failed to start within 60 s".to_string())
}

pub fn hot_ctx(project: &Path) -> Result<JsonValue, String> {
    let body = if has_cap(project, "ctxDelta", None) {
        JsonValue::obj(vec![("compact", JsonValue::Bool(true))])
    } else {
        JsonValue::Object(Vec::new())
    };
    call_with_retry(project, "hotctx", "POST", Some(&body), 60_000, true)
        .map_err(|e| format!("hotctx failed: {}", e.user_message()))
}

pub fn hot_warm(project: &Path, root: &Path) -> Result<(u16, bool), String> {
    let Some(ep) = hot_daemon(project, root, true)? else {
        return Err("HotPatch daemon binary not found".to_string());
    };
    let Some(s) = probe_status(project, 5000) else {
        return Ok((ep.port, false));
    };
    if s.get_bool("isCompiling") == Some(true) || s.get_bool("isUpdating") == Some(true) {
        return Ok((ep.port, false));
    }
    let Some(domain) = s.get_i64("domain") else {
        return Ok((ep.port, false));
    };
    let pid = s.get_i64("processId").unwrap_or(0);
    let key = pid * 1_000_000 + domain;
    let payload = JsonValue::obj(vec![
        ("domain", JsonValue::Int(key)),
        (
            "clientProject",
            JsonValue::Str(project.to_string_lossy().into_owned()),
        ),
    ]);
    let mut r = hot_post(&ep, "warm", &payload, 5000)?;
    if r.get_str("status") == Some("needctx") {
        let ctx = hot_ctx(project)?;
        if ctx.get_bool("ok") == Some(false) {
            return Ok((ep.port, false));
        }
        let mut p2 = payload;
        p2.set("ctx", ctx);
        r = hot_post(&ep, "warm", &p2, 15_000)?;
    }
    Ok((ep.port, r.get_bool("ok") == Some(true)))
}

/// Disable HotPatch daemon auto-apply for a project (called on MCP shutdown or `unity_down`).
pub fn hot_stop_auto_apply(project: &Path, root: &Path) {
    let main_proj = mppm_clone(project)
        .map(|(m, _)| m)
        .unwrap_or_else(|| project.to_path_buf());
    if let Ok(Some(ep)) = hot_daemon(&main_proj, root, false) {
        let body = JsonValue::obj(vec![("on", JsonValue::Bool(false))]);
        let _ = hot_post(&ep, "autoapply", &body, 2000);
    }
}

/// Fast (~1-2 ms) lock-free capture of recently compiled .cs files into HotPatch's PDB SHA256 cache
/// before compile returns, so subsequent edits never lose the compiled baseline.
pub fn hot_remember(project: &Path, root: &Path, since_ms: i64) {
    let main_proj = mppm_clone(project)
        .map(|(m, _)| m)
        .unwrap_or_else(|| project.to_path_buf());
    let Ok(Some(ep)) = hot_daemon(&main_proj, root, false) else {
        return;
    };
    let body = JsonValue::obj(vec![("sinceMs", JsonValue::Int(since_ms.max(0)))]);
    let _ = hot_post(&ep, "remember", &body, 5000);
}

/// Run `hot_snapshot` off the critical path so `eval` / `scenario` / `test` / `mcp` do not block
/// 0.4–1.7 s after every full compile. `await_pending_snapshot` ensures the next `/patch` waits if still in flight.
pub fn schedule_hot_snapshot(
    project: &Path,
    root: &Path,
    status: &JsonValue,
    config_only: bool,
    deferred: bool,
) {
    let main_proj = mppm_clone(project)
        .map(|(m, _)| m)
        .unwrap_or_else(|| project.to_path_buf());
    let key = hot_proj_key(&main_proj);
    let proj_bg = main_proj.clone();
    let root_bg = root.to_path_buf();
    let st_bg = status.clone();
    let prev = PENDING_SNAPSHOTS
        .get_or_init(|| Mutex::new(HashMap::new()))
        .lock()
        .ok()
        .and_then(|mut g| g.remove(&key));
    if let Ok(handle) = thread::Builder::new()
        .name("unitylab-hot-snapshot".into())
        .spawn(move || {
            if let Some(p) = prev {
                let _ = p.join();
            }
            hot_snapshot(&proj_bg, &root_bg, &st_bg, config_only, deferred);
        })
    {
        if let Ok(mut g) = PENDING_SNAPSHOTS
            .get_or_init(|| Mutex::new(HashMap::new()))
            .lock()
        {
            g.insert(key, handle);
        }
    }
}

/// Wait for any in-flight background baseline snapshot for `project` to complete before computing a hot patch.
pub fn await_pending_snapshot(project: &Path) {
    let main_proj = mppm_clone(project)
        .map(|(m, _)| m)
        .unwrap_or_else(|| project.to_path_buf());
    let key = hot_proj_key(&main_proj);
    let handle = PENDING_SNAPSHOTS
        .get()
        .and_then(|m| m.lock().ok())
        .and_then(|mut g| g.remove(&key));
    if let Some(h) = handle {
        let _ = h.join();
    }
}

/// Notify HotPatch daemon to snapshot compiled baselines after a full Unity compile + domain reload.
pub fn hot_snapshot(project: &Path, root: &Path, status: &JsonValue, config_only: bool, deferred: bool) {
    let main_proj = mppm_clone(project)
        .map(|(m, _)| m)
        .unwrap_or_else(|| project.to_path_buf());
    let Ok(Some(ep)) = hot_daemon(&main_proj, root, false) else {
        return;
    };
    let Some(dom) = status.get_i64("domain") else {
        return;
    };
    let pid = status.get_i64("processId").unwrap_or(0);
    let key = pid * 1_000_000 + dom;
    let mut payload = JsonValue::obj(vec![
        ("domain", JsonValue::Int(key)),
        ("clientProject", JsonValue::Str(main_proj.to_string_lossy().into_owned())),
    ]);
    if config_only {
        payload.set("configOnly", JsonValue::Bool(true));
    }
    if deferred {
        payload.set("deferred", JsonValue::Bool(true));
    }
    if let Ok(r) = hot_post(&ep, "snapshot", &payload, 5000) {
        if r.get_str("status") == Some("needctx") {
            if let Ok(ctx) = hot_ctx(&main_proj) {
                if ctx.get_bool("ok") != Some(false) {
                    payload.set("ctx", ctx);
                    let _ = hot_post(&ep, "snapshot", &payload, 15_000);
                }
            }
        }
    }
}

/// Port of tools/client/inspect.mjs:codeIntel (sym, xref, map/unitymap, impact, audit + YAML refs fusion)
pub fn code_intel(project: &Path, root: &Path, args: &JsonValue) -> Result<JsonValue, String> {
    let act_raw = args.get_str("action").unwrap_or("sym").trim().to_ascii_lowercase();
    let ep_name = match act_raw.as_str() {
        "sym" => "sym",
        "xref" => "xref",
        "map" | "unitymap" => "unitymap",
        "impact" => "impact",
        "audit" => "audit",
        _ => {
            return Ok(JsonValue::obj(vec![
                ("ok", JsonValue::Bool(false)),
                (
                    "error",
                    JsonValue::Str(format!(
                        "unknown code action \"{act_raw}\" (expected sym, xref, map, impact, or audit)"
                    )),
                ),
            ]));
        }
    };
    let t0 = Instant::now();
    let main_proj = mppm_clone(project)
        .map(|(m, _)| m)
        .unwrap_or_else(|| project.to_path_buf());
    let Some(ep) = hot_daemon(&main_proj, root, true)? else {
        return Err("HotPatch daemon not available".to_string());
    };
    let mut key: i64 = 0;
    if let Some(s) = probe_status(&main_proj, 3000) {
        if let (Some(pid), Some(dom)) = (s.get_i64("processId"), s.get_i64("domain")) {
            key = pid * 1_000_000 + dom;
        }
    }
    let mut payload = JsonValue::obj(vec![
        ("domain", JsonValue::Int(key)),
        (
            "clientProject",
            JsonValue::Str(main_proj.to_string_lossy().into_owned()),
        ),
    ]);
    for k in ["symbol", "file", "assembly", "kind", "analyze"] {
        if let Some(s) = args.get_str(k).filter(|x| !x.is_empty()) {
            payload.set(k, JsonValue::Str(s.to_string()));
        }
    }
    for k in ["line", "column", "max"] {
        if let Some(n) = args.get_i64(k) {
            payload.set(k, JsonValue::Int(n));
        }
    }

    let mut r = match hot_post(&ep, ep_name, &payload, 60_000) {
        Ok(v) => v,
        Err(e) => {
            invalidate_hot_daemon(&main_proj);
            return Err(e);
        }
    };
    if r.get_str("status") == Some("needctx") {
        let ctx = hot_ctx(&main_proj)?;
        if ctx.get_bool("ok") == Some(false) {
            return Ok(JsonValue::obj(vec![
                ("ok", JsonValue::Bool(false)),
                (
                    "error",
                    JsonValue::Str(format!(
                        "hotctx failed: {}",
                        ctx.get_str("error").unwrap_or("unknown")
                    )),
                ),
            ]));
        }
        if let Some(s2) = probe_status(&main_proj, 3000) {
            if let (Some(pid), Some(dom)) = (s2.get_i64("processId"), s2.get_i64("domain")) {
                payload.set("domain", JsonValue::Int(pid * 1_000_000 + dom));
            }
        }
        payload.set("ctx", ctx);
        r = hot_post(&ep, ep_name, &payload, 60_000)?;
    }

    if r.get_bool("ok") == Some(false) {
        r.set("ms", JsonValue::Int(t0.elapsed().as_millis() as i64));
        return Ok(r);
    }

    // Fuse Unity YAML asset references onto /xref and /impact when symbol lives in a .cs script
    let script_file = if ep_name == "xref" {
        r.get("symbol")
            .and_then(|s| s.get("location"))
            .and_then(|l| l.get_str("file"))
            .map(|s| s.to_string())
    } else if ep_name == "impact" {
        r.get("xref")
            .and_then(|x| x.get("symbol"))
            .and_then(|s| s.get("location"))
            .and_then(|l| l.get_str("file"))
            .map(|s| s.to_string())
    } else {
        None
    };
    if let Some(sf) = script_file {
        if sf.to_ascii_lowercase().ends_with(".cs") {
            if let Ok(yr) = refs::query_refs(&main_proj, &sf, false, 30, None) {
                if !yr.items.is_empty() {
                    let y_arr: Vec<JsonValue> = yr
                        .items
                        .into_iter()
                        .map(|it| {
                            JsonValue::obj(vec![
                                ("asset", JsonValue::Str(it.path.unwrap_or_default())),
                                ("count", JsonValue::Int(it.count as i64)),
                            ])
                        })
                        .collect();
                    r.set("yamlUsers", JsonValue::Array(y_arr));
                }
            }
        }
    }
    r.set("action", JsonValue::Str(act_raw));
    r.set("totalMs", JsonValue::Int(t0.elapsed().as_millis() as i64));
    Ok(r)
}

/// Matches compile-flow.mjs:FAST_EVAL_RE — expressions Unity Bridge evaluates directly with 0 ms Roslyn compile.
fn is_fast_eval_expr(raw: &str) -> bool {
    let mut s = raw.trim();
    if let Some(rest) = s.strip_prefix("return") {
        if rest.starts_with(char::is_whitespace) {
            s = rest.trim_start();
        }
    }
    s = s.trim_end_matches(';').trim_end();
    for pfx in [
        "UnityEngine.SceneManagement.",
        "UnityEngine.",
        "UnityEditor.",
    ] {
        if let Some(rest) = s.strip_prefix(pfx) {
            s = rest;
            break;
        }
    }
    matches!(
        s,
        "Time.frameCount"
            | "Time.time"
            | "Time.unscaledTime"
            | "Time.deltaTime"
            | "Time.timeScale"
            | "Time.realtimeSinceStartup"
            | "Application.isPlaying"
            | "Application.unityVersion"
            | "Application.platform"
            | "Application.targetFrameRate"
            | "Screen.width"
            | "Screen.height"
            | "Screen.dpi"
            | "Screen.safeArea"
            | "EditorApplication.isPlaying"
            | "EditorApplication.isPaused"
            | "EditorApplication.isCompiling"
            | "SceneManager.GetActiveScene().name"
            | "SceneManager.GetActiveScene().path"
            | "SceneManager.GetActiveScene().buildIndex"
            | "SceneManager.sceneCount"
    )
}

/// Evaluate a C# snippet directly via evalfast (0 ms) or HotPatch `/eval` + Bridge `evalrun`!
/// Matches tools/client/compile-flow.mjs:evaluate / evalCompile / evalRun.
pub fn eval_csharp(project: &Path, root: &Path, code: &str) -> Result<JsonValue, String> {
    let t0 = Instant::now();
    if let Some(bg) = crate::compile_full::settle_bg_compile(project) {
        if bg.get_bool("ok") == Some(false) {
            let errs: Vec<String> = bg
                .get("errors")
                .and_then(|v| v.as_array())
                .map(|a| a.iter().filter_map(|x| x.as_str().map(|s| s.to_string())).collect())
                .unwrap_or_default();
            return Ok(JsonValue::obj(vec![
                ("ok", JsonValue::Bool(false)),
                (
                    "error",
                    JsonValue::Str(format!(
                        "the background full compile failed, so the Editor still runs the old code: {}",
                        if errs.is_empty() { "Unity did not finish".to_string() } else { errs.join(" | ") }
                    )),
                ),
                ("errors", JsonValue::Array(errs.into_iter().map(JsonValue::Str).collect())),
                ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
            ]));
        }
    }
    let clone = mppm_clone(project);
    let main_proj = clone
        .as_ref()
        .map(|(m, _)| m.clone())
        .unwrap_or_else(|| project.to_path_buf());
    let trimmed = code.trim();
    let use_bin1 = clone.is_none() && has_cap(project, "bin1", None);

    if use_bin1 && is_fast_eval_expr(trimmed) {
        let body = JsonValue::obj(vec![("code", JsonValue::Str(trimmed.to_string()))]);
        if let Ok(mut fast) = call_with_retry(project, "evalfast", "POST", Some(&body), 30_000, true) {
            if fast.get_bool("ok") == Some(false) || fast.get_bool("fast") == Some(true) {
                fast.set("compileMs", JsonValue::Int(0));
                fast.set("ms", JsonValue::Int(t0.elapsed().as_millis() as i64));
                return Ok(fast);
            }
        }
    }

    let Some(ep) = hot_daemon(&main_proj, root, true)? else {
        return Err("HotPatch daemon not available".to_string());
    };
    let s = match probe_status(project, 3000) {
        Some(st) if crate::bridge_wait::idle(&st) => st,
        _ => {
            let wb = JsonValue::obj(vec![("wantIdle", JsonValue::Bool(true))]);
            let w = crate::bridge_wait::wait_status_or_bridge(
                project,
                &wb,
                |st| st.get_str("codeVersion").is_some() && crate::bridge_wait::idle(st),
                60_000,
                80,
            );
            match w.status {
                Some(st) if w.ok => st,
                _ => {
                    return Err(w
                        .error
                        .unwrap_or_else(|| "Unity Editor not answering or still compiling".to_string()));
                }
            }
        }
    };
    let pid = s.get_i64("processId").unwrap_or(0);
    let dom = s.get_i64("domain").unwrap_or(0);
    let key = pid * 1_000_000 + dom;

    let mut payload = JsonValue::obj(vec![
        ("domain", JsonValue::Int(key)),
        ("code", JsonValue::Str(code.to_string())),
        (
            "clientProject",
            JsonValue::Str(main_proj.to_string_lossy().into_owned()),
        ),
    ]);
    if use_bin1 {
        payload.set("run", JsonValue::Bool(true));
    }

    let mut compiled = match hot_post(&ep, "eval", &payload, 30_000) {
        Ok(v) => v,
        Err(e) => {
            invalidate_hot_daemon(&main_proj);
            return Err(e);
        }
    };
    if compiled.get_str("status") == Some("needctx") {
        let ctx = hot_ctx(&main_proj)?;
        if ctx.get_bool("ok") == Some(false) {
            return Ok(JsonValue::obj(vec![
                ("ok", JsonValue::Bool(false)),
                (
                    "error",
                    JsonValue::Str(format!(
                        "hotctx failed: {}",
                        ctx.get_str("error").unwrap_or("unknown")
                    )),
                ),
                ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
            ]));
        }
        payload.set("ctx", ctx);
        compiled = hot_post(&ep, "eval", &payload, 30_000)?;
    }

    let status_str = compiled.get_str("status").unwrap_or("");
    if status_str == "ran" {
        let mut out = compiled
            .get("bridge")
            .cloned()
            .unwrap_or_else(|| JsonValue::obj(vec![("ok", JsonValue::Bool(true))]));
        if let Some(cm) = compiled.get_i64("compileMs").or_else(|| compiled.get_i64("ms")) {
            out.set("compileMs", JsonValue::Int(cm));
        }
        out.set("ms", JsonValue::Int(t0.elapsed().as_millis() as i64));
        return Ok(out);
    }
    if status_str == "errors" {
        let mut out = JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
        ]);
        if let Some(errs) = compiled.get("errors").cloned() {
            out.set("errors", errs);
        }
        return Ok(out);
    }
    if status_str != "ok" || compiled.get_str("dll").is_none() {
        return Ok(JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            (
                "error",
                JsonValue::Str(
                    compiled
                        .get_str("error")
                        .or_else(|| compiled.get_str("reason"))
                        .unwrap_or(status_str)
                        .to_string(),
                ),
            ),
            ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
        ]));
    }

    let code_preview: String = code.chars().take(2000).collect();
    let mut exec_body = JsonValue::obj(vec![
        (
            "dll",
            JsonValue::Str(compiled.get_str("dll").unwrap_or("").to_string()),
        ),
        (
            "type",
            JsonValue::Str(compiled.get_str("type").unwrap_or("").to_string()),
        ),
        ("code", JsonValue::Str(code_preview)),
    ]);
    if let Some(pdb) = compiled.get_str("pdb").filter(|s| !s.is_empty()) {
        exec_body.set("pdb", JsonValue::Str(pdb.to_string()));
    }
    let mut res = call_with_retry(project, "evalrun", "POST", Some(&exec_body), 120_000, false)
        .map_err(|e| format!("bridge /evalrun failed: {}", e.user_message()))?;
    if let Some(cm) = compiled.get_i64("ms") {
        res.set("compileMs", JsonValue::Int(cm));
    }
    res.set("ms", JsonValue::Int(t0.elapsed().as_millis() as i64));
    Ok(res)
}

/// Fast HotPatch check/patch when Unity is idle and only clean method-body or no-op changes exist.
/// Returns `Ok(Some(result))` for clean nochange or clean hot-patch; `Ok(None)` when full compile/analyzers/fallback should run in Node.
#[allow(dead_code)]
pub fn hot_compile_fast(project: &Path, root: &Path, force_hot: bool, burst_fallback: bool) -> Result<Option<JsonValue>, String> {
    let t0 = Instant::now();
    // Skip fast path if a background compile is in progress or MPPM clones exist
    let d = data_dir(project);
    if d.join("bg-compile.json").is_file() || d.join("clones").is_dir() {
        return Ok(None);
    }
    let Some(s) = probe_status(project, 2500) else {
        return Ok(None);
    };
    if s.get_bool("isCompiling") == Some(true)
        || s.get_bool("isUpdating") == Some(true)
        || s.get_bool("hasCompileErrors") == Some(true)
    {
        return Ok(None);
    }
    let Some(ep) = hot_daemon(project, root, true)? else {
        return Ok(None);
    };
    let pid = s.get_i64("processId").unwrap_or(0);
    let dom = s.get_i64("domain").unwrap_or(0);
    let key = pid * 1_000_000 + dom;
    let mut payload = JsonValue::obj(vec![
        ("domain", JsonValue::Int(key)),
        (
            "clientProject",
            JsonValue::Str(project.to_string_lossy().into_owned()),
        ),
        ("force", JsonValue::Bool(force_hot)),
        ("burstFallback", JsonValue::Bool(burst_fallback)),
        ("analyze", JsonValue::Str("none".into())),
    ]);
    let mut r = hot_post(&ep, "patch", &payload, 30_000)?;
    if r.get_str("status") == Some("needctx") {
        let ctx = hot_ctx(project)?;
        if ctx.get_bool("ok") == Some(false) {
            return Ok(None);
        }
        payload.set("ctx", ctx);
        r = hot_post(&ep, "patch", &payload, 30_000)?;
    }
    let st = r.get_str("status").unwrap_or("");
    if st == "nochange" {
        return Ok(Some(JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("hot", JsonValue::Bool(true)),
            ("unchanged", JsonValue::Bool(true)),
            ("patched", JsonValue::Int(0)),
            ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
        ])));
    }
    // Only handle pure clean patch with no deferred changes, no new types/fields, no lifecycle restart needed;
    // anything complex (partial, fallback, errors, warnings, analyzer hits) goes to Node's full compile-flow.
    if st == "patch"
        && r.get("dll").and_then(|v| v.as_str()).is_some()
        && r.get("deferred").and_then(|v| v.as_array()).map(|a| a.is_empty()).unwrap_or(true)
        && r.get("newTypes").and_then(|v| v.as_array()).map(|a| a.is_empty()).unwrap_or(true)
        && r.get("warnings").and_then(|v| v.as_array()).map(|a| a.is_empty()).unwrap_or(true)
    {
        let mut apply_body = JsonValue::obj(vec![
            ("dll", r.get("dll").cloned().unwrap_or(JsonValue::Null)),
        ]);
        if let Some(pdb) = r.get("pdb") {
            apply_body.set("pdb", pdb.clone());
        }
        if let Some(methods) = r.get("methods") {
            apply_body.set("methods", methods.clone());
        }
        if let Some(restore) = r.get("restore") {
            apply_body.set("restore", restore.clone());
        }
        if let Ok(ap) = call_with_retry(project, "hotapply", "POST", Some(&apply_body), 30_000, false) {
            if ap.get_bool("ok") == Some(true)
                && ap.get("failed").and_then(|v| v.as_array()).map(|a| a.is_empty()).unwrap_or(true)
            {
                let mut out = JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(true)),
                    ("hot", JsonValue::Bool(true)),
                    ("unchanged", JsonValue::Bool(false)),
                    ("patched", JsonValue::Int(ap.get_i64("patched").unwrap_or(0))),
                    ("restored", JsonValue::Int(ap.get_i64("restored").unwrap_or(0))),
                    ("ms", JsonValue::Int(t0.elapsed().as_millis() as i64)),
                ]);
                if let Some(ms) = r.get("methods").cloned() {
                    out.set("methods", ms);
                }
                if let Some(res) = r.get("results").cloned() {
                    out.set("results", res);
                }
                return Ok(Some(out));
            }
        }
    }
    Ok(None)
}
