// Native Rust port of tools/client/project-lifecycle.mjs (`unityUp`, `acquireLaunchLock`, `autoUp`).
// Launches detached headless Unity Editor (`-batchmode`) with atomic launch lock, idle auto-down,
// Editor.log failure diagnostics, process registry, and HotPatch prewarm.

use std::env;
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::mem;
use std::os::windows::ffi::OsStrExt;
use std::path::{Path, PathBuf};
use std::ptr;
use std::thread;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use crate::bridge::{data_dir, mppm_clone, pid_alive, probe_status, random_hex, read_bridge_connection};
use crate::hotpatch;
use crate::json::{parse_json, JsonValue};
use crate::native_cmds::{
    is_repo_install, norm_display, print_json_pretty, resolve_project_fast, utc_iso_now,
    NativeOutcome,
};
use crate::{hex_lower, sha1, ParsedArgs};

const CREATE_NEW_PROCESS_GROUP: u32 = 0x0000_0200;
const CREATE_UNICODE_ENVIRONMENT: u32 = 0x0000_0400;
const CREATE_BREAKAWAY_FROM_JOB: u32 = 0x0100_0000;
const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const EXTENDED_STARTUPINFO_PRESENT: u32 = 0x0008_0000;
const STARTF_USESTDHANDLES: u32 = 0x0000_0100;
const PROC_THREAD_ATTRIBUTE_HANDLE_LIST: usize = 0x0002_0002;
const STILL_ACTIVE: u32 = 259;
const GENERIC_READ: u32 = 0x8000_0000;
const GENERIC_WRITE: u32 = 0x4000_0000;
const FILE_SHARE_READ: u32 = 1;
const FILE_SHARE_WRITE: u32 = 2;
const FILE_SHARE_DELETE: u32 = 4;
const CREATE_ALWAYS: u32 = 2;
const OPEN_EXISTING: u32 = 3;
const FILE_ATTRIBUTE_NORMAL: u32 = 0x80;
const INVALID_HANDLE_VALUE: isize = -1;

#[repr(C)]
struct SecurityAttributes {
    n_length: u32,
    lp_security_descriptor: *mut u8,
    b_inherit_handle: i32,
}

#[repr(C)]
struct StartupInfoW {
    cb: u32,
    lp_reserved: *mut u16,
    lp_desktop: *mut u16,
    lp_title: *mut u16,
    dw_x: u32,
    dw_y: u32,
    dw_x_size: u32,
    dw_y_size: u32,
    dw_x_count_chars: u32,
    dw_y_count_chars: u32,
    dw_fill_attribute: u32,
    dw_flags: u32,
    w_show_window: u16,
    cb_reserved2: u16,
    lp_reserved2: *mut u8,
    h_std_input: isize,
    h_std_output: isize,
    h_std_error: isize,
}

#[repr(C)]
struct StartupInfoExW {
    startup_info: StartupInfoW,
    lp_attribute_list: *mut u8,
}

#[repr(C)]
struct ProcessInformation {
    h_process: isize,
    h_thread: isize,
    dw_process_id: u32,
    dw_thread_id: u32,
}

#[link(name = "kernel32")]
extern "system" {
    fn CreateFileW(
        lp_file_name: *const u16,
        dw_desired_access: u32,
        dw_share_mode: u32,
        lp_security_attributes: *const u8,
        dw_creation_disposition: u32,
        dw_flags_and_attributes: u32,
        h_template_file: isize,
    ) -> isize;
    fn CreateProcessW(
        lp_application_name: *const u16,
        lp_command_line: *mut u16,
        lp_process_attributes: *const u8,
        lp_thread_attributes: *const u8,
        b_inherit_handles: i32,
        dw_creation_flags: u32,
        lp_environment: *const u16,
        lp_current_directory: *const u16,
        lp_startup_info: *const u8,
        lp_process_information: *mut ProcessInformation,
    ) -> i32;
    fn InitializeProcThreadAttributeList(
        lp_attribute_list: *mut u8,
        dw_attribute_count: u32,
        dw_flags: u32,
        lp_size: *mut usize,
    ) -> i32;
    fn UpdateProcThreadAttribute(
        lp_attribute_list: *mut u8,
        dw_flags: u32,
        attribute: usize,
        lp_value: *const u8,
        cb_size: usize,
        lp_previous_value: *mut u8,
        lp_return_size: *mut usize,
    ) -> i32;
    fn DeleteProcThreadAttributeList(lp_attribute_list: *mut u8);
    fn GetExitCodeProcess(h_process: isize, lp_exit_code: *mut u32) -> i32;
    fn GetLastError() -> u32;
    fn CloseHandle(h_object: isize) -> i32;
}

pub struct DetachedChild {
    pub pid: u32,
    h_process: isize,
}

impl DetachedChild {
    pub fn try_exit_code(&self) -> Option<u32> {
        if self.h_process == 0 || self.h_process == INVALID_HANDLE_VALUE {
            return None;
        }
        let mut code: u32 = 0;
        let ok = unsafe { GetExitCodeProcess(self.h_process, &mut code) };
        if ok != 0 && code != STILL_ACTIVE {
            Some(code)
        } else {
            None
        }
    }
}

impl Drop for DetachedChild {
    fn drop(&mut self) {
        if self.h_process != 0 && self.h_process != INVALID_HANDLE_VALUE {
            unsafe {
                CloseHandle(self.h_process);
            }
            self.h_process = 0;
        }
    }
}

fn to_wide_z(s: &str) -> Vec<u16> {
    std::ffi::OsStr::new(s).encode_wide().chain(Some(0)).collect()
}

fn win_quote_arg(arg: &str) -> String {
    if !arg.is_empty() && !arg.bytes().any(|b| b == b' ' || b == b'\t' || b == b'"' || b == b'\n' || b == b'\r') {
        return arg.to_string();
    }
    let mut out = String::with_capacity(arg.len() + 2);
    out.push('"');
    let mut bs = 0usize;
    for ch in arg.chars() {
        if ch == '\\' {
            bs += 1;
        } else if ch == '"' {
            for _ in 0..(bs * 2 + 1) {
                out.push('\\');
            }
            out.push('"');
            bs = 0;
        } else {
            for _ in 0..bs {
                out.push('\\');
            }
            out.push(ch);
            bs = 0;
        }
    }
    for _ in 0..(bs * 2) {
        out.push('\\');
    }
    out.push('"');
    out
}

fn build_env_block(extra: &[(&str, &str)]) -> Vec<u16> {
    let mut pairs: Vec<(String, String)> = env::vars().collect();
    for &(k, v) in extra {
        if let Some(pos) = pairs.iter().position(|(ek, _)| ek.eq_ignore_ascii_case(k)) {
            pairs[pos] = (k.to_string(), v.to_string());
        } else {
            pairs.push((k.to_string(), v.to_string()));
        }
    }
    pairs.sort_by(|a, b| a.0.to_ascii_lowercase().cmp(&b.0.to_ascii_lowercase()));
    let mut out: Vec<u16> = Vec::with_capacity(2048);
    for (k, v) in pairs {
        out.extend(std::ffi::OsStr::new(&k).encode_wide());
        out.push(b'=' as u16);
        out.extend(std::ffi::OsStr::new(&v).encode_wide());
        out.push(0);
    }
    out.push(0);
    if out.len() == 1 {
        out.push(0);
    }
    out
}

/// Spawns a detached Windows background process WITHOUT leaking the caller's stdout/stderr pipes!
/// - When `stderr_log` is `None`: calls `CreateProcessW(..., bInheritHandles = FALSE)` so zero handles are inherited.
/// - When `stderr_log` is `Some`: uses `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` containing ONLY `NUL` and `stderr_log`
///   so the Windows kernel strictly blocks inheritance of any parent pipe handles.
pub fn spawn_detached_process(
    exe: &Path,
    args: &[String],
    cwd: &Path,
    extra_env: &[(&str, &str)],
    stderr_log: Option<&Path>,
) -> Result<DetachedChild, String> {
    let mut cmd_parts = Vec::with_capacity(args.len() + 1);
    cmd_parts.push(win_quote_arg(&exe.to_string_lossy()));
    for a in args {
        cmd_parts.push(win_quote_arg(a));
    }
    let cmd_str = cmd_parts.join(" ");
    let env_block = build_env_block(extra_env);
    let cwd_w = to_wide_z(&cwd.to_string_lossy());
    let base_flags = CREATE_NEW_PROCESS_GROUP | CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT;

    let mut pi: ProcessInformation = unsafe { mem::zeroed() };

    if let Some(log_path) = stderr_log {
        if let Some(parent) = log_path.parent() {
            let _ = fs::create_dir_all(parent);
        }
        let sa = SecurityAttributes {
            n_length: mem::size_of::<SecurityAttributes>() as u32,
            lp_security_descriptor: ptr::null_mut(),
            b_inherit_handle: 1,
        };
        let nul_w = to_wide_z(r"\\.\NUL");
        let log_w = to_wide_z(&log_path.to_string_lossy());
        let sa_ptr = (&sa as *const SecurityAttributes) as *const u8;
        let h_nul = unsafe {
            CreateFileW(
                nul_w.as_ptr(),
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                sa_ptr,
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL,
                0,
            )
        };
        let h_err = unsafe {
            CreateFileW(
                log_w.as_ptr(),
                GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                sa_ptr,
                CREATE_ALWAYS,
                FILE_ATTRIBUTE_NORMAL,
                0,
            )
        };
        if h_nul != INVALID_HANDLE_VALUE && h_err != INVALID_HANDLE_VALUE {
            let mut attr_size: usize = 0;
            unsafe {
                InitializeProcThreadAttributeList(ptr::null_mut(), 1, 0, &mut attr_size);
            }
            if attr_size > 0 {
                let words = (attr_size + mem::size_of::<usize>() - 1) / mem::size_of::<usize>();
                let mut attr_buf: Vec<usize> = vec![0usize; words];
                let attr_ptr = attr_buf.as_mut_ptr() as *mut u8;
                let init_ok = unsafe {
                    InitializeProcThreadAttributeList(attr_ptr, 1, 0, &mut attr_size) != 0
                };
                if init_ok {
                    let handles: [isize; 2] = [h_nul, h_err];
                    let upd_ok = unsafe {
                        UpdateProcThreadAttribute(
                            attr_ptr,
                            0,
                            PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
                            handles.as_ptr() as *const u8,
                            mem::size_of_val(&handles),
                            ptr::null_mut(),
                            ptr::null_mut(),
                        ) != 0
                    };
                    if upd_ok {
                        let mut si: StartupInfoExW = unsafe { mem::zeroed() };
                        si.startup_info.cb = mem::size_of::<StartupInfoExW>() as u32;
                        si.startup_info.dw_flags = STARTF_USESTDHANDLES;
                        si.startup_info.h_std_input = h_nul;
                        si.startup_info.h_std_output = h_nul;
                        si.startup_info.h_std_error = h_err;
                        si.lp_attribute_list = attr_ptr;

                        let mut cmd_w = to_wide_z(&cmd_str);
                        let mut ok = unsafe {
                            CreateProcessW(
                                ptr::null(),
                                cmd_w.as_mut_ptr(),
                                ptr::null(),
                                ptr::null(),
                                1,
                                base_flags | EXTENDED_STARTUPINFO_PRESENT | CREATE_BREAKAWAY_FROM_JOB,
                                env_block.as_ptr(),
                                cwd_w.as_ptr(),
                                (&si as *const StartupInfoExW) as *const u8,
                                &mut pi,
                            ) != 0
                        };
                        if !ok {
                            let mut cmd_w2 = to_wide_z(&cmd_str);
                            ok = unsafe {
                                CreateProcessW(
                                    ptr::null(),
                                    cmd_w2.as_mut_ptr(),
                                    ptr::null(),
                                    ptr::null(),
                                    1,
                                    base_flags | EXTENDED_STARTUPINFO_PRESENT,
                                    env_block.as_ptr(),
                                    cwd_w.as_ptr(),
                                    (&si as *const StartupInfoExW) as *const u8,
                                    &mut pi,
                                ) != 0
                            };
                        }
                        let err_code = if ok { 0 } else { unsafe { GetLastError() } };
                        unsafe {
                            DeleteProcThreadAttributeList(attr_ptr);
                            CloseHandle(h_nul);
                            CloseHandle(h_err);
                        }
                        if ok {
                            if pi.h_thread != 0 && pi.h_thread != INVALID_HANDLE_VALUE {
                                unsafe { CloseHandle(pi.h_thread) };
                            }
                            return Ok(DetachedChild {
                                pid: pi.dw_process_id,
                                h_process: pi.h_process,
                            });
                        }
                        return Err(format!(
                            "CreateProcessW failed for {} (Win32 error {err_code})",
                            exe.display()
                        ));
                    }
                    unsafe { DeleteProcThreadAttributeList(attr_ptr) };
                }
            }
        }
        unsafe {
            if h_nul != INVALID_HANDLE_VALUE {
                CloseHandle(h_nul);
            }
            if h_err != INVALID_HANDLE_VALUE {
                CloseHandle(h_err);
            }
        }
    }

    // Strict zero-inheritance spawn (bInheritHandles = FALSE): impossible to leak parent pipes!
    let mut si: StartupInfoW = unsafe { mem::zeroed() };
    si.cb = mem::size_of::<StartupInfoW>() as u32;
    let mut cmd_w = to_wide_z(&cmd_str);
    let mut ok = unsafe {
        CreateProcessW(
            ptr::null(),
            cmd_w.as_mut_ptr(),
            ptr::null(),
            ptr::null(),
            0,
            base_flags | CREATE_BREAKAWAY_FROM_JOB,
            env_block.as_ptr(),
            cwd_w.as_ptr(),
            (&si as *const StartupInfoW) as *const u8,
            &mut pi,
        ) != 0
    };
    if !ok {
        let mut cmd_w2 = to_wide_z(&cmd_str);
        ok = unsafe {
            CreateProcessW(
                ptr::null(),
                cmd_w2.as_mut_ptr(),
                ptr::null(),
                ptr::null(),
                0,
                base_flags,
                env_block.as_ptr(),
                cwd_w.as_ptr(),
                (&si as *const StartupInfoW) as *const u8,
                &mut pi,
            ) != 0
        };
    }
    if !ok {
        let err_code = unsafe { GetLastError() };
        return Err(format!(
            "CreateProcessW failed for {} (Win32 error {err_code})",
            exe.display()
        ));
    }
    if pi.h_thread != 0 && pi.h_thread != INVALID_HANDLE_VALUE {
        unsafe { CloseHandle(pi.h_thread) };
    }
    Ok(DetachedChild {
        pid: pi.dw_process_id,
        h_process: pi.h_process,
    })
}

pub fn is_unity_lock_held(project: &Path) -> bool {
    let lock = project.join("Temp").join("UnityLockfile");
    if !lock.exists() {
        return false;
    }
    fs::remove_file(&lock).is_err()
}

pub fn bridge_installed(project: &Path) -> bool {
    let d = project.join("Assets").join("UnityLab");
    d.join("Editor").join("UnityLabVersion.cs").is_file()
        || d.join("Editor").join("UnityLab.Editor.dll").is_file()
}

fn launch_lock_file(home: &Path, project: &Path) -> PathBuf {
    let key = fs::canonicalize(project)
        .unwrap_or_else(|_| project.to_path_buf())
        .to_string_lossy()
        .to_ascii_lowercase();
    let h = &hex_lower(&sha1(key.as_bytes()))[..16];
    home.join("locks").join(format!("launch-{h}.lock"))
}

struct LaunchLock {
    file: PathBuf,
    token: String,
}

impl Drop for LaunchLock {
    fn drop(&mut self) {
        if self.token.is_empty() {
            return;
        }
        if let Ok(raw) = fs::read_to_string(&self.file) {
            if let Ok(v) = parse_json(&raw) {
                if v.get_str("token") == Some(self.token.as_str()) {
                    let _ = fs::remove_file(&self.file);
                }
            }
        }
    }
}

fn try_launch_lock(file: &Path) -> Option<LaunchLock> {
    if let Some(p) = file.parent() {
        let _ = fs::create_dir_all(p);
    }
    let token = random_hex(6);
    let now_ms = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0);
    match OpenOptions::new().write(true).create_new(true).open(file) {
        Ok(mut f) => {
            let body = JsonValue::obj(vec![
                ("pid", JsonValue::Int(std::process::id() as i64)),
                ("at", JsonValue::Int(now_ms)),
                ("token", JsonValue::Str(token.clone())),
            ]);
            let _ = f.write_all(body.to_compact_string().as_bytes());
            Some(LaunchLock {
                file: file.to_path_buf(),
                token,
            })
        }
        Err(_) => {
            // Evict stale lock if owner PID died or lock is too old
            let raw = fs::read_to_string(file).ok();
            let parsed = raw.as_deref().and_then(|s| parse_json(s).ok());
            let age_ms = fs::metadata(file)
                .ok()
                .and_then(|m| m.modified().ok())
                .and_then(|t| SystemTime::now().duration_since(t).ok())
                .map(|d| d.as_millis() as u64)
                .unwrap_or(0);
            let owner_dead = parsed
                .as_ref()
                .and_then(|v| v.get_i64("pid"))
                .and_then(|p| u32::try_from(p).ok())
                .map(|pid| !pid_alive(pid))
                .unwrap_or(false);
            if owner_dead || (parsed.is_none() && age_ms > 10_000) || age_ms > 7_200_000 {
                let _ = fs::remove_file(file);
            }
            None
        }
    }
}

fn ready_status(project: &Path, timeout_ms: u64) -> Option<JsonValue> {
    let s = probe_status(project, timeout_ms)?;
    if s.get_str("codeVersion").is_some()
        && s.get_bool("isCompiling") != Some(true)
        && s.get_bool("isUpdating") != Some(true)
    {
        Some(s)
    } else {
        None
    }
}

pub fn register_managed_process(home: &Path, pid: u32, project: &Path, role: &str) {
    if pid == 0 {
        return;
    }
    let f = home.join("state").join("processes.json");
    if let Some(p) = f.parent() {
        let _ = fs::create_dir_all(p);
    }
    let mut entries: Vec<JsonValue> = fs::read_to_string(&f)
        .ok()
        .and_then(|s| parse_json(&s).ok())
        .and_then(|v| v.as_array().map(|a| a.to_vec()))
        .unwrap_or_default();
    entries.retain(|e| {
        let p = e.get_i64("pid").and_then(|x| u32::try_from(x).ok()).unwrap_or(0);
        p != 0 && p != pid && pid_alive(p)
    });
    entries.push(JsonValue::obj(vec![
        ("pid", JsonValue::Int(pid as i64)),
        ("project", JsonValue::Str(norm_display(project))),
        ("role", JsonValue::Str(role.to_string())),
        ("started", JsonValue::Str(utc_iso_now())),
    ]));
    let tmp = f.with_extension(format!("tmp-{}", random_hex(4)));
    if fs::write(&tmp, JsonValue::Array(entries).to_pretty_string()).is_ok() {
        if fs::rename(&tmp, &f).is_err() {
            let _ = fs::copy(&tmp, &f);
            let _ = fs::remove_file(&tmp);
        }
    }
}

fn resolve_idle_down_min(explicit: Option<u64>) -> u64 {
    if let Some(v) = explicit {
        return v;
    }
    if let Ok(s) = env::var("UNITYLAB_IDLE_DOWN_MIN") {
        if let Ok(n) = s.trim().parse::<u64>() {
            return n;
        }
    }
    15
}

pub struct UpOpts {
    pub timeout_ms: u64,
    pub release: bool,
    pub idle_min: Option<u64>,
    pub prewarm_daemon: bool,
}

impl Default for UpOpts {
    fn default() -> Self {
        Self {
            timeout_ms: 600_000,
            release: false,
            idle_min: None,
            prewarm_daemon: true,
        }
    }
}

pub struct UpResult {
    pub started: bool,
    pub status: JsonValue,
    pub ms: u64,
}

pub fn unity_up(
    project: &Path,
    root: &Path,
    home: &Path,
    opts: &UpOpts,
    mut log: impl FnMut(&str),
) -> Result<UpResult, String> {
    let t0 = Instant::now();
    let d_dir = data_dir(project);
    let br_file = d_dir.join("bridge.json");

    let prev_alive = read_bridge_connection(project)
        .map(|c| c.process_id > 0 && pid_alive(c.process_id))
        .unwrap_or(false);
    let mut maybe_open = is_unity_lock_held(project) || prev_alive || mppm_clone(project).is_some();
    if maybe_open {
        if let Some(s0) = ready_status(project, 1500) {
            return Ok(UpResult {
                started: false,
                status: s0,
                ms: t0.elapsed().as_millis() as u64,
            });
        }
    }

    if !bridge_installed(project) {
        return Err(if is_repo_install(root) {
            "the bridge is not installed in this game: unitylab install --game <project>".into()
        } else {
            "the bridge is not installed in this project: import UnityLab.unitypackage in Unity (Assets > Import Package > Custom Package...) first".into()
        });
    }

    // Acquire atomic launch lock
    let lock_path = launch_lock_file(home, project);
    let mut waited_lock = false;
    let _lock = loop {
        if let Some(l) = try_launch_lock(&lock_path) {
            break l;
        }
        if !waited_lock {
            log("another UnityLab command is starting Unity for this project: waiting for its bridge");
            waited_lock = true;
        }
        if let Some(s) = ready_status(project, 800) {
            return Ok(UpResult {
                started: false,
                status: s,
                ms: t0.elapsed().as_millis() as u64,
            });
        }
        if t0.elapsed().as_millis() as u64 > opts.timeout_ms {
            return Err(
                "timed out waiting for Unity to open (another UnityLab command is starting it for this project)"
                    .into(),
            );
        }
        thread::sleep(Duration::from_millis(300));
    };
    if waited_lock {
        maybe_open = true;
    }

    let log_file = d_dir.join("unity-batch.log");
    let mut launched = false;
    let mut launched_pid: u32 = 0;

    let spawn_headless = |log: &mut dyn FnMut(&str)| -> Result<u32, String> {
        let exe = hotpatch::find_unity_exe(project).ok_or_else(|| {
            "Unity.exe not found for this project's Editor version (set UNITY_EXE or install via Unity Hub)"
                .to_string()
        })?;
        let _ = fs::create_dir_all(&d_dir);
        let _ = fs::remove_file(&br_file);
        let eff_idle = resolve_idle_down_min(opts.idle_min);
        let mut args: Vec<String> = vec!["-batchmode".into()];
        if !opts.release {
            args.push("-debugCodeOptimization".into());
        }
        args.push("-projectPath".into());
        args.push(norm_display(project));
        args.push("-logFile".into());
        args.push(norm_display(&log_file));

        let idle_str = eff_idle.to_string();
        let extra_env = [
            ("UNITYLAB", "1"),
            ("PSD_UI_BRIDGE", "1"),
            ("UNITYLAB_IDLE_DOWN_MIN", idle_str.as_str()),
        ];
        let child = spawn_detached_process(&exe, &args, &env::temp_dir(), &extra_env, None)
            .map_err(|e| format!("failed to launch Unity ({}): {e}", exe.display()))?;
        let pid = child.pid;
        drop(child);
        register_managed_process(home, pid, project, "headless");
        let idle_note = if eff_idle > 0 {
            format!(" · auto-down after {eff_idle}m idle")
        } else {
            String::new()
        };
        log(&format!(
            "starting headless Unity (PID {pid}){idle_note}, log: {}",
            norm_display(&log_file)
        ));
        Ok(pid)
    };

    if !maybe_open && !is_unity_lock_held(project) {
        launched_pid = spawn_headless(&mut log)?;
        launched = true;
    } else if !is_unity_lock_held(project) && !prev_alive {
        launched_pid = spawn_headless(&mut log)?;
        launched = true;
    } else {
        log("Unity already has this project open, waiting for the bridge to answer");
    }

    if opts.prewarm_daemon {
        let p_clone = project.to_path_buf();
        let r_clone = root.to_path_buf();
        thread::spawn(move || {
            let _ = hotpatch::hot_daemon(&p_clone, &r_clone, true);
        });
    }

    while (t0.elapsed().as_millis() as u64) < opts.timeout_ms {
        thread::sleep(Duration::from_millis(100));
        if br_file.is_file() {
            if let Some(s) = ready_status(project, 800) {
                return Ok(UpResult {
                    started: launched,
                    status: s,
                    ms: t0.elapsed().as_millis() as u64,
                });
            }
        }
        if launched && launched_pid > 0 && !pid_alive(launched_pid) && !is_unity_lock_held(project) {
            let tail = read_log_tail(&log_file);
            return Err(format!(
                "Unity exited before the bridge was ready (compile error on startup, license, project open on another machine...){}",
                if tail.is_empty() {
                    String::new()
                } else {
                    format!("\n{tail}")
                }
            ));
        }
    }
    Err("timed out waiting for Unity to open (the first import of a large project can take long: raise --timeout)".into())
}

fn read_log_tail(log_file: &Path) -> String {
    let Ok(raw) = fs::read_to_string(log_file) else {
        return String::new();
    };
    let lines: Vec<&str> = raw.lines().map(|l| l.trim()).filter(|l| !l.is_empty()).collect();
    let errs: Vec<&str> = lines
        .iter()
        .copied()
        .filter(|l| {
            let ll = l.to_ascii_lowercase();
            ll.contains("error")
                || ll.contains("exception")
                || ll.contains("abort")
                || ll.contains("license")
                || ll.contains("exiting")
                || ll.contains("another unity")
        })
        .collect();
    let chosen = if !errs.is_empty() {
        &errs[errs.len().saturating_sub(8)..]
    } else {
        &lines[lines.len().saturating_sub(8)..]
    };
    chosen.join("\n")
}

/// Auto-starts headless Unity if `UNITYLAB_AUTOUP != 0` and Editor is closed.
/// Returns `Ok(Some(ms))` if a new headless Unity was started, `Ok(None)` if already running or disabled.
pub fn auto_up_if_needed(
    project: &Path,
    root: &Path,
    home: &Path,
    mut log: impl FnMut(&str),
) -> Result<Option<u64>, String> {
    let auto_env = env::var("UNITYLAB_AUTOUP")
        .or_else(|_| env::var("UNITY_BRIDGE_AUTOUP"))
        .unwrap_or_default();
    if auto_env.trim() == "0" {
        return Ok(None);
    }
    if !bridge_installed(project) {
        return Ok(None);
    }
    if probe_status(project, 1500).is_some() || is_unity_lock_held(project) {
        return Ok(None);
    }
    let r = unity_up(project, root, home, &UpOpts::default(), |m| log(m))?;
    Ok(if r.started { Some(r.ms) } else { None })
}

pub fn cmd_up(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let Some(project) = resolve_project_fast(parsed, cwd) else {
        return NativeOutcome::Fallback;
    };
    let timeout_ms = parsed
        .get_str("timeout")
        .and_then(|s| s.parse::<u64>().ok())
        .filter(|&n| n > 0)
        .unwrap_or(600)
        * 1000;
    let idle_min = parsed.get_str("idle").and_then(|s| s.parse::<u64>().ok());
    let opts = UpOpts {
        timeout_ms,
        release: parsed.has_bool("release"),
        idle_min,
        prewarm_daemon: true,
    };
    let raw = parsed.has_bool("raw");
    match unity_up(&project, root, home, &opts, |m| {
        if !raw {
            println!("  {m}");
        }
    }) {
        Ok(r) => {
            if raw {
                let obj = JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(true)),
                    ("started", JsonValue::Bool(r.started)),
                    ("ms", JsonValue::Int(r.ms as i64)),
                    ("status", r.status),
                ]);
                print_json_pretty(&obj);
            } else {
                let mode = if r.status.get_bool("batchMode") == Some(true) {
                    ", headless"
                } else {
                    ""
                };
                let verb = if r.started { "Started" } else { "Already running:" };
                println!(
                    "✔ {verb} Unity {}, bridge {}{mode} ({} ms)",
                    r.status.get_str("unityVersion").unwrap_or("?"),
                    r.status.get_str("codeVersion").unwrap_or("?"),
                    r.ms
                );
            }
            NativeOutcome::Handled(0)
        }
        Err(e) => {
            if raw {
                print_json_pretty(&JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(false)),
                    ("error", JsonValue::Str(e)),
                ]));
            } else {
                eprintln!("✘ {e}");
            }
            NativeOutcome::Handled(1)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn win_quote_arg_handles_spaces_quotes_and_trailing_backslashes() {
        assert_eq!(win_quote_arg("plain"), "plain");
        assert_eq!(win_quote_arg(""), r#""""#);
        assert_eq!(win_quote_arg(r"C:\Program Files\Unity\"), r#""C:\Program Files\Unity\\""#);
        assert_eq!(win_quote_arg(r#"a "b" c"#), r#""a \"b\" c""#);
    }

    #[test]
    fn spawn_detached_captures_stderr_without_inheriting_parent_pipes() {
        let log = env::temp_dir().join(format!("unitylab-detached-test-{}.log", std::process::id()));
        let _ = fs::remove_file(&log);
        let cmd_exe = PathBuf::from(env::var("ComSpec").unwrap_or_else(|_| r"C:\Windows\System32\cmd.exe".into()));
        let args = vec!["/C".to_string(), "echo detached-err 1>&2".to_string()];
        let child = spawn_detached_process(&cmd_exe, &args, &env::temp_dir(), &[("UL_TEST_DETACH", "1")], Some(&log))
            .expect("spawn_detached_process with stderr_log");
        assert!(child.pid > 0);
        let deadline = Instant::now() + Duration::from_secs(5);
        while child.try_exit_code().is_none() && Instant::now() < deadline {
            thread::sleep(Duration::from_millis(20));
        }
        assert_eq!(child.try_exit_code(), Some(0));
        let txt = fs::read_to_string(&log).unwrap_or_default();
        let _ = fs::remove_file(&log);
        assert!(txt.contains("detached-err"), "expected stderr log content, got: {txt:?}");
    }
}
