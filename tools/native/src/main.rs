mod bridge;
mod bridge_wait;
mod compile_full;
#[allow(dead_code)]
mod crypto;
mod dialogs;
mod errcodes;
mod formatters;
mod help_errors;
mod hotpatch;
mod json;
mod mcp;
mod native_cmds;
mod overview;
mod png_image;
mod project_ops;
mod refs;
mod scenario;
mod sessions;
mod test_runner;
mod unity_lifecycle;
mod updater;
mod usage;
mod watch_trace;
mod wave3_cmds;
mod zlib;

include!(concat!(env!("OUT_DIR"), "/build_cfg.rs"));

use std::collections::{BTreeMap, HashSet};
use std::env;
use std::fs;
use std::io::{self, Read, Write};
use std::os::windows::fs::MetadataExt;
use std::path::{Component, Path, PathBuf};
use std::process::{Command, ExitCode, Stdio};
use std::ptr;

const HKEY_CURRENT_USER: isize = 0x8000_0001u32 as i32 as isize;
const KEY_QUERY_VALUE: u32 = 0x0001;
const KEY_SET_VALUE: u32 = 0x0002;
const REG_OPTION_VOLATILE: u32 = 0x0000_0001;
const REG_SZ: u32 = 1;
const BCRYPT_USE_SYSTEM_PREFERRED_RNG: u32 = 0x0000_0002;

const GENERIC_READ: u32 = 0x8000_0000;
const GENERIC_WRITE: u32 = 0x4000_0000;
const OPEN_EXISTING: u32 = 3;
const FILE_FLAG_OVERLAPPED: u32 = 0x4000_0000;
const INVALID_HANDLE_VALUE: isize = -1;
const ERROR_PIPE_BUSY: u32 = 231;
const ERROR_IO_PENDING: u32 = 997;
const WAIT_OBJECT_0: u32 = 0;
const WAIT_TIMEOUT: u32 = 258;
const INFINITE: u32 = 0xFFFF_FFFF;

const PROCESS_QUERY_LIMITED_INFORMATION: u32 = 0x1000;
const TOKEN_QUERY: u32 = 0x0008;
const TOKEN_USER: u32 = 1;
const STD_INPUT_HANDLE: i32 = -10;
const TH32CS_SNAPPROCESS: u32 = 0x0000_0002;

#[repr(C)]
pub(crate) struct Overlapped {
    pub(crate) internal: usize,
    pub(crate) internal_high: usize,
    pub(crate) offset: u32,
    pub(crate) offset_high: u32,
    pub(crate) h_event: isize,
}

#[repr(C)]
struct ProcessEntry32W {
    dw_size: u32,
    cnt_usage: u32,
    th32_process_id: u32,
    th32_default_heap_id: usize,
    th32_module_id: u32,
    cnt_threads: u32,
    th32_parent_process_id: u32,
    pc_pri_class_base: i32,
    dw_flags: u32,
    sz_exe_file: [u16; 260],
}

#[repr(C)]
struct SidAndAttributes {
    sid: *mut u8,
    attributes: u32,
}

#[link(name = "kernel32")]
extern "system" {
    fn GetCurrentProcess() -> isize;
    fn GetCurrentProcessId() -> u32;
    fn GetTickCount64() -> u64;
    fn GetLastError() -> u32;
    fn CloseHandle(h_obj: isize) -> i32;
    fn CreateFileW(
        file_name: *const u16,
        desired_access: u32,
        share_mode: u32,
        security_attrs: *const u8,
        creation_disposition: u32,
        flags_and_attrs: u32,
        template_file: isize,
    ) -> isize;
    fn WaitNamedPipeW(pipe_name: *const u16, timeout_ms: u32) -> i32;
    fn GetNamedPipeServerProcessId(pipe: isize, server_pid: *mut u32) -> i32;
    fn OpenProcess(desired_access: u32, inherit_handle: i32, pid: u32) -> isize;
    fn ReadFile(
        h_file: isize,
        buf: *mut u8,
        bytes_to_read: u32,
        bytes_read: *mut u32,
        overlapped: *mut Overlapped,
    ) -> i32;
    fn WriteFile(
        h_file: isize,
        buf: *const u8,
        bytes_to_write: u32,
        bytes_written: *mut u32,
        overlapped: *mut Overlapped,
    ) -> i32;
    fn CreateEventW(attrs: *const u8, manual_reset: i32, initial_state: i32, name: *const u16) -> isize;
    fn ResetEvent(h_event: isize) -> i32;
    fn WaitForSingleObject(h_handle: isize, ms: u32) -> u32;
    fn GetOverlappedResult(h_file: isize, overlapped: *mut Overlapped, bytes: *mut u32, wait: i32) -> i32;
    fn CancelIoEx(h_file: isize, overlapped: *mut Overlapped) -> i32;
    fn GetStdHandle(n_std_handle: i32) -> isize;
    fn GetConsoleMode(h_console: isize, mode: *mut u32) -> i32;
    fn CreateToolhelp32Snapshot(flags: u32, pid: u32) -> isize;
    fn Process32FirstW(snapshot: isize, pe: *mut ProcessEntry32W) -> i32;
    fn Process32NextW(snapshot: isize, pe: *mut ProcessEntry32W) -> i32;
}

#[link(name = "advapi32")]
extern "system" {
    fn OpenProcessToken(proc_handle: isize, desired_access: u32, token_handle: *mut isize) -> i32;
    fn GetTokenInformation(
        token_handle: isize,
        info_class: u32,
        info: *mut u8,
        info_len: u32,
        ret_len: *mut u32,
    ) -> i32;
    fn EqualSid(sid1: *mut u8, sid2: *mut u8) -> i32;
    fn RegCreateKeyExW(
        hkey: isize,
        sub_key: *const u16,
        reserved: u32,
        class: *const u16,
        options: u32,
        sam_desired: u32,
        security_attrs: *const u8,
        result: *mut isize,
        disposition: *mut u32,
    ) -> i32;
    fn RegQueryValueExW(
        hkey: isize,
        value_name: *const u16,
        reserved: *const u32,
        reg_type: *mut u32,
        data: *mut u8,
        data_len: *mut u32,
    ) -> i32;
    fn RegSetValueExW(
        hkey: isize,
        value_name: *const u16,
        reserved: u32,
        reg_type: u32,
        data: *const u8,
        data_len: u32,
    ) -> i32;
    fn RegCloseKey(hkey: isize) -> i32;
}

#[link(name = "bcrypt")]
extern "system" {
    fn BCryptGenRandom(h_alg: isize, buf: *mut u8, len: u32, flags: u32) -> i32;
}

// ---------- Pure Rust SHA-1 (FIPS 180-4) ----------

pub(crate) fn sha1(data: &[u8]) -> [u8; 20] {
    let mut h0: u32 = 0x6745_2301;
    let mut h1: u32 = 0xEFCD_AB89;
    let mut h2: u32 = 0x98BA_DCFE;
    let mut h3: u32 = 0x1032_5476;
    let mut h4: u32 = 0xC3D2_E1F0;

    let bit_len = (data.len() as u64).wrapping_mul(8);
    let mut msg = Vec::with_capacity(data.len() + 72);
    msg.extend_from_slice(data);
    msg.push(0x80);
    while (msg.len() % 64) != 56 {
        msg.push(0);
    }
    msg.extend_from_slice(&bit_len.to_be_bytes());

    for chunk in msg.chunks_exact(64) {
        let mut w = [0u32; 80];
        for i in 0..16 {
            w[i] = u32::from_be_bytes([
                chunk[i * 4],
                chunk[i * 4 + 1],
                chunk[i * 4 + 2],
                chunk[i * 4 + 3],
            ]);
        }
        for i in 16..80 {
            w[i] = (w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16]).rotate_left(1);
        }
        let (mut a, mut b, mut c, mut d, mut e) = (h0, h1, h2, h3, h4);
        for (i, &wi) in w.iter().enumerate() {
            let (f, k) = match i {
                0..=19 => ((b & c) | ((!b) & d), 0x5A82_7999u32),
                20..=39 => (b ^ c ^ d, 0x6ED9_EBA1u32),
                40..=59 => ((b & c) | (b & d) | (c & d), 0x8F1B_BCDCu32),
                _ => (b ^ c ^ d, 0xCA62_C1D6u32),
            };
            let temp = a
                .rotate_left(5)
                .wrapping_add(f)
                .wrapping_add(e)
                .wrapping_add(k)
                .wrapping_add(wi);
            e = d;
            d = c;
            c = b.rotate_left(30);
            b = a;
            a = temp;
        }
        h0 = h0.wrapping_add(a);
        h1 = h1.wrapping_add(b);
        h2 = h2.wrapping_add(c);
        h3 = h3.wrapping_add(d);
        h4 = h4.wrapping_add(e);
    }

    let mut out = [0u8; 20];
    for (i, word) in [h0, h1, h2, h3, h4].iter().enumerate() {
        out[i * 4..i * 4 + 4].copy_from_slice(&word.to_be_bytes());
    }
    out
}

pub(crate) fn hex_lower(bytes: &[u8]) -> String {
    const HEX: &[u8; 16] = b"0123456789abcdef";
    let mut s = String::with_capacity(bytes.len() * 2);
    for &b in bytes {
        s.push(HEX[(b >> 4) as usize] as char);
        s.push(HEX[(b & 0x0F) as usize] as char);
    }
    s
}

// ---------- BootSession volatile ID ----------

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(core::iter::once(0)).collect()
}

fn is_valid_boot_id(s: &str) -> bool {
    (16..=64).contains(&s.len())
        && s.bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_')
}

fn get_or_create_boot_id() -> Option<String> {
    let sub = to_wide(r"Software\UnityLab\BootSession");
    let val = to_wide("Id");
    let mut hkey: isize = 0;
    let mut disp: u32 = 0;
    let rc = unsafe {
        RegCreateKeyExW(
            HKEY_CURRENT_USER,
            sub.as_ptr(),
            0,
            ptr::null(),
            REG_OPTION_VOLATILE,
            KEY_QUERY_VALUE | KEY_SET_VALUE,
            ptr::null(),
            &mut hkey,
            &mut disp,
        )
    };
    if rc != 0 || hkey == 0 {
        return None;
    }

    let read_val = |hk: isize| -> Option<String> {
        let mut buf = [0u16; 256];
        let mut reg_type = 0u32;
        let mut byte_len = (buf.len() * 2) as u32;
        let qrc = unsafe {
            RegQueryValueExW(
                hk,
                val.as_ptr(),
                ptr::null(),
                &mut reg_type,
                buf.as_mut_ptr() as *mut u8,
                &mut byte_len,
            )
        };
        if qrc != 0 || (reg_type != 1 && reg_type != 2) || byte_len < 2 {
            return None;
        }
        let u16_len = (byte_len as usize) / 2;
        let end = buf[..u16_len].iter().position(|&c| c == 0).unwrap_or(u16_len);
        let s = String::from_utf16_lossy(&buf[..end]).trim().to_ascii_lowercase();
        if is_valid_boot_id(&s) { Some(s) } else { None }
    };

    if let Some(existing) = read_val(hkey) {
        unsafe { RegCloseKey(hkey) };
        return Some(existing);
    }

    let mut rnd = [0u8; 16];
    let brc = unsafe { BCryptGenRandom(0, rnd.as_mut_ptr(), rnd.len() as u32, BCRYPT_USE_SYSTEM_PREFERRED_RNG) };
    if brc != 0 || rnd.iter().all(|&b| b == 0) {
        let mut seed = Vec::new();
        seed.extend_from_slice(&unsafe { GetTickCount64() }.to_le_bytes());
        seed.extend_from_slice(&unsafe { GetCurrentProcessId() }.to_le_bytes());
        seed.extend_from_slice(&(&rnd as *const _ as usize).to_le_bytes());
        let d = sha1(&seed);
        rnd.copy_from_slice(&d[..16]);
    }
    let id = hex_lower(&rnd);
    let w = to_wide(&id);
    unsafe {
        RegSetValueExW(
            hkey,
            val.as_ptr(),
            0,
            REG_SZ,
            w.as_ptr() as *const u8,
            (w.len() * 2) as u32,
        );
    }
    let final_id = read_val(hkey).unwrap_or(id);
    unsafe { RegCloseKey(hkey) };
    Some(final_id)
}

// ---------- Path, ServerKey & Pipe Name ----------

fn strip_verbatim_prefix(s: &str) -> String {
    if let Some(rest) = s.strip_prefix(r"\\?\UNC\") {
        format!(r"\\{rest}")
    } else if let Some(rest) = s.strip_prefix(r"\\?\") {
        rest.to_string()
    } else {
        s.to_string()
    }
}

pub(crate) fn lexical_resolve(base: &Path, input: &str) -> PathBuf {
    let clean = strip_verbatim_prefix(input);
    let p = Path::new(&clean);
    let joined = if p.is_absolute() {
        p.to_path_buf()
    } else {
        base.join(p)
    };
    let mut out = PathBuf::new();
    for comp in joined.components() {
        match comp {
            Component::Prefix(pr) => out.push(pr.as_os_str()),
            Component::RootDir => out.push(comp.as_os_str()),
            Component::CurDir => {}
            Component::ParentDir => {
                out.pop();
            }
            Component::Normal(n) => out.push(n),
        }
    }
    out
}

fn real_key(p: &Path, cwd: &Path) -> String {
    let abs = lexical_resolve(cwd, &p.to_string_lossy());
    let resolved = fs::canonicalize(&abs).unwrap_or(abs);
    let s = strip_verbatim_prefix(&resolved.to_string_lossy());
    s.trim_end_matches(&['/', '\\'][..]).to_lowercase()
}

pub(crate) fn unitylab_home(cwd: &Path) -> PathBuf {
    if let Ok(v) = env::var("UNITYLAB_HOME") {
        let trimmed = v.trim();
        if !trimmed.is_empty() {
            return lexical_resolve(cwd, trimmed);
        }
    }
    if let Ok(local) = env::var("LOCALAPPDATA") {
        if !local.trim().is_empty() {
            return PathBuf::from(local).join("UnityLab");
        }
    }
    if let Ok(profile) = env::var("USERPROFILE") {
        return PathBuf::from(profile).join("AppData").join("Local").join("UnityLab");
    }
    PathBuf::from("UnityLab")
}

fn server_key(root: &Path, project: Option<&Path>, cwd: &Path) -> String {
    let r = real_key(root, cwd);
    let p = match project {
        Some(pr) => real_key(pr, cwd),
        None => "__global__".to_string(),
    };
    let home_resolved = strip_verbatim_prefix(&unitylab_home(cwd).to_string_lossy());
    let home_trimmed = if home_resolved.len() > 3 {
        home_resolved.trim_end_matches(&['/', '\\'][..]).to_lowercase()
    } else {
        home_resolved.to_lowercase()
    };
    let payload = format!("{r}|{p}|{home_trimmed}");
    hex_lower(&sha1(payload.as_bytes()))[..12].to_string()
}

fn pipe_name_for(root: &Path, project: Option<&Path>, cwd: &Path) -> String {
    let id = server_key(root, project, cwd);
    format!(r"\\.\pipe\unitylab-cli-{id}")
}

fn read_server_token(home: &Path, id: &str) -> Option<String> {
    let tok_path = home.join("cli-servers").join(format!("{id}.tok"));
    let raw = fs::read_to_string(tok_path).ok()?;
    let trimmed = raw.trim().to_string();
    if trimmed.is_empty() { None } else { Some(trimmed) }
}

// ---------- codeStamp (matches tools/code-stamp.mjs) ----------

fn is_script_ext(name: &str) -> bool {
    let lower = name.to_ascii_lowercase();
    lower.ends_with(".mjs") || lower.ends_with(".cjs") || lower.ends_with(".js") || lower.ends_with(".jsc")
}

fn is_skipped_root_tool(name: &str) -> bool {
    let lower = name.to_ascii_lowercase();
    if !lower.ends_with(".mjs") {
        return false;
    }
    lower.starts_with("pack")
        || lower.starts_with("release")
        || lower == "selftest.mjs"
}

fn file_mtime_ms(meta: &fs::Metadata) -> u64 {
    let ft = meta.last_write_time();
    ft.saturating_sub(116_444_736_000_000_000) / 10_000
}

fn hash_dir(acc: &mut Vec<u8>, dir: &Path, prefix: &str, skip_dev_tools: bool) {
    let Ok(rd) = fs::read_dir(dir) else { return };
    let mut names: Vec<String> = rd
        .filter_map(|e| e.ok())
        .filter_map(|e| e.file_name().into_string().ok())
        .collect();
    names.sort();
    for n in names {
        if !is_script_ext(&n) {
            continue;
        }
        if skip_dev_tools && is_skipped_root_tool(&n) {
            continue;
        }
        let p = dir.join(&n);
        match fs::metadata(&p) {
            Ok(st) => {
                if !st.is_file() {
                    continue;
                }
                let line = format!("{prefix}{n}:{}:{}\n", st.len(), file_mtime_ms(&st));
                acc.extend_from_slice(line.as_bytes());
            }
            Err(_) => {
                let line = format!("{prefix}{n}:?\n");
                acc.extend_from_slice(line.as_bytes());
            }
        }
    }
}

fn code_stamp(tools_dir: &Path) -> Option<String> {
    let mut acc = Vec::with_capacity(4096);
    hash_dir(&mut acc, tools_dir, "", true);
    let client_dir = tools_dir.join("client");
    if client_dir.is_dir() {
        hash_dir(&mut acc, &client_dir, "client/", false);
    }
    let cli_dir = tools_dir.join("cli");
    if cli_dir.is_dir() {
        hash_dir(&mut acc, &cli_dir, "cli/", false);
    }
    let hp_dll = tools_dir.join("hotpatch").join("bin").join("HotPatch.dll");
    if let Ok(st) = fs::metadata(&hp_dll) {
        if st.is_file() {
            let line = format!("hotpatch/bin/HotPatch.dll:{}:{}\n", st.len(), file_mtime_ms(&st));
            acc.extend_from_slice(line.as_bytes());
        }
    }
    Some(hex_lower(&sha1(&acc))[..16].to_string())
}

// ---------- CLI Arg Parsing & Routing (matches cli-common.mjs & unitylab.mjs) ----------

fn bool_flags() -> HashSet<&'static str> {
    [
        "help", "raw", "dev", "force", "wait", "fresh", "continue", "reset", "reuse", "changes", "prune", "open", "init", "keep",
        "render", "update", "stack", "clear", "all", "uses", "pause", "resume", "play", "import", "release", "worker", "legacy-bridge",
        "keep-playing", "no-keep", "stop-on-fail", "no-auto-shot", "no-overlay", "keep-up", "no-hot", "force-hot", "restart-play",
        "no-restart-play", "no-reenable", "no-keep-running", "on-save", "no-args", "no-diff", "no-sync", "no-up", "no-spare",
        "no-open-spare", "keep-open-spare", "code-only", "onto-head", "rebuild-template", "no-serve", "no-wait", "full-packages",
        "quiet", "auto-open", "stale", "daemon", "status", "stop", "strict", "no-analyze", "protected", "pack-test", "full",
        "no-agent-docs", "no-pack", "refresh-only", "annotate", "only-interactive", "physics", "live", "burst-fallback",
        "contact-sheet", "overrides", "is2D", "crash", "includeBuiltin", "shots", "brokenOnly", "triggers", "enable",
        "check", "download", "apply", "force-git", "no-refresh", "allow-play", "dry-run", "init-key", "rebuild", "no-license",
        "with-license", "if-headless", "non-interactive", "no-prompt", "slim", "no-tools",
    ]
    .into_iter()
    .collect()
}

pub(crate) struct ParsedArgs {
    pub(crate) pos: Vec<String>,
    pub(crate) flags: BTreeMap<String, String>,
    pub(crate) bools: HashSet<String>,
}

impl ParsedArgs {
    pub(crate) fn has_bool(&self, k: &str) -> bool {
        self.bools.contains(k)
    }
    pub(crate) fn get_str(&self, k: &str) -> Option<&str> {
        self.flags.get(k).map(|s| s.as_str())
    }
    pub(crate) fn has_key(&self, k: &str) -> bool {
        self.flags.contains_key(k) || self.bools.contains(k)
    }
}

fn parse_args(argv: &[String]) -> ParsedArgs {
    let bset = bool_flags();
    let mut cmd_name = String::new();
    let mut i = 0;
    while i < argv.len() {
        let t = &argv[i];
        if t == "-h" {
            i += 1;
            continue;
        }
        if let Some(rest) = t.strip_prefix("--") {
            if rest.contains('=') {
                i += 1;
                continue;
            }
            let next = argv.get(i + 1).map(|s| s.as_str());
            if bset.contains(rest) {
                if matches!(next, Some("true") | Some("false")) {
                    i += 1;
                }
            } else if let Some(nv) = next {
                if !nv.starts_with("--") && nv != "-h" {
                    i += 1;
                }
            }
            i += 1;
            continue;
        }
        cmd_name = t.clone();
        break;
    }

    let is_bool_flag = |k: &str| bset.contains(k) && !(cmd_name == "settings" && k == "render");
    let mut pos = Vec::new();
    let mut flags = BTreeMap::new();
    let mut bools = HashSet::new();
    let mut idx = 0;
    while idx < argv.len() {
        let a = &argv[idx];
        if a == "-h" {
            bools.insert("help".to_string());
        } else if let Some(rest) = a.strip_prefix("--") {
            if let Some(eq) = rest.find('=') {
                let k = &rest[..eq];
                let v = &rest[eq + 1..];
                if is_bool_flag(k) && (v == "true" || v == "false") {
                    if v == "true" {
                        bools.insert(k.to_string());
                    }
                } else {
                    flags.insert(k.to_string(), v.to_string());
                }
            } else {
                let k = rest;
                let next = argv.get(idx + 1).map(|s| s.as_str());
                if is_bool_flag(k) {
                    if matches!(next, Some("true") | Some("false")) {
                        if next == Some("true") {
                            bools.insert(k.to_string());
                        }
                        idx += 1;
                    } else {
                        bools.insert(k.to_string());
                    }
                } else if next.is_none() || next.unwrap().starts_with("--") || next == Some("-h") {
                    bools.insert(k.to_string());
                } else {
                    flags.insert(k.to_string(), next.unwrap().to_string());
                    idx += 1;
                }
            }
        } else {
            pos.push(a.clone());
        }
        idx += 1;
    }
    ParsedArgs { pos, flags, bools }
}

fn is_serve_cmd(cmd: &str) -> bool {
    matches!(
        cmd,
        "eval" | "compile" | "play" | "stop" | "shot" | "status" | "call" | "logs" | "tree" | "get" | "set" | "edit"
            | "check" | "reload" | "input" | "time" | "ui" | "hit" | "probe" | "settings" | "spy" | "editor" | "code"
            | "spatial" | "verify" | "recorder" | "profile" | "trace" | "scenario" | "refs" | "overview" | "dialog"
            | "usage" | "hotstats" | "warm" | "wait" | "queue" | "who" | "release" | "list" | "help"
    )
}

fn is_direct_only_cmd(cmd: &str) -> bool {
    matches!(
        cmd,
        "new" | "install" | "sync" | "uninstall" | "agents" | "up" | "down" | "worker" | "lab" | "import" | "errors"
            | "selftest" | "difftest" | "bench" | "playcheck" | "survey" | "hrcompare" | "replay" | "stress"
            | "publish" | "rollback" | "meta" | "pack" | "serve" | "test" | "watch" | "update" | "register" | "gh-release"
    )
}

fn is_idempotent_cmd(cmd: &str) -> bool {
    matches!(
        cmd,
        "status" | "logs" | "tree" | "get" | "check" | "ui" | "hit" | "probe" | "spy" | "code" | "spatial" | "recorder"
            | "refs" | "overview" | "usage" | "hotstats" | "queue" | "who" | "list" | "help"
    )
}

fn is_frame_watch(args: &ParsedArgs) -> bool {
    !args.has_key("pid")
        && !args.has_key("on-save")
        && (args.pos.len() > 1
            || args.has_key("exprs")
            || args.has_key("expr")
            || args.has_key("until")
            || args.has_key("frames")
            || args.has_key("seconds"))
}

fn can_use_serve(args: &ParsedArgs) -> bool {
    if args.has_bool("no-serve") || env::var("UNITYLAB_NO_SERVE").ok().as_deref() == Some("1") {
        return false;
    }
    let Some(cmd) = args.pos.first().map(|s| s.as_str()) else {
        return true;
    };
    if args.has_bool("help") && cmd != "serve" {
        return true;
    }
    if cmd == "status" && args.has_key("scan") {
        return false;
    }
    if is_serve_cmd(cmd) {
        return true;
    }
    if cmd == "test" && !args.has_bool("init") {
        return true;
    }
    if cmd == "watch" && is_frame_watch(args) {
        return true;
    }
    if is_direct_only_cmd(cmd) {
        return false;
    }
    true
}

fn needs_stdin(cmd: Option<&str>, args: &ParsedArgs) -> bool {
    let pos = if args.pos.len() > 1 { &args.pos[1..] } else { &[] };
    match cmd {
        Some("eval") => args.get_str("file") == Some("-") || (!args.has_key("file") && pos.len() == 1 && pos[0] == "-"),
        Some("edit") => args.get_str("file") == Some("-") || args.get_str("ops") == Some("-"),
        Some("scenario") => {
            args.get_str("file") == Some("-")
                || args.get_str("steps") == Some("-")
                || (!args.has_key("file") && !args.has_key("steps") && pos.len() == 1 && pos[0] == "-")
        }
        _ => false,
    }
}

pub(crate) fn is_unity_proj(d: &Path) -> bool {
    d.join("ProjectSettings").join("ProjectVersion.txt").is_file() && d.join("Assets").is_dir()
}

pub(crate) fn find_up_unity(dir: &Path) -> Option<PathBuf> {
    let mut cur = dir.to_path_buf();
    loop {
        if is_unity_proj(&cur) {
            return Some(cur);
        }
        if !cur.pop() {
            return None;
        }
    }
}

fn target_project_for_serve(args: &ParsedArgs, cwd: &Path) -> Option<PathBuf> {
    if let Some(g) = args.get_str("game") {
        let p = lexical_resolve(cwd, g);
        return if is_unity_proj(&p) { Some(p) } else { None };
    }
    if let Ok(up) = env::var("UNITY_PROJECT") {
        if !up.trim().is_empty() {
            let p = lexical_resolve(cwd, up.trim());
            if is_unity_proj(&p) {
                return Some(p);
            }
        }
    }
    find_up_unity(cwd)
}

// ---------- JSON Helpers ----------

fn json_push_escaped(out: &mut String, s: &str) {
    out.push('"');
    for ch in s.chars() {
        match ch {
            '"' => out.push_str(r#"\""#),
            '\\' => out.push_str(r"\\"),
            '\x08' => out.push_str(r"\b"),
            '\x0C' => out.push_str(r"\f"),
            '\n' => out.push_str(r"\n"),
            '\r' => out.push_str(r"\r"),
            '\t' => out.push_str(r"\t"),
            c if (c as u32) < 0x20 => {
                out.push_str(&format!(r"\u{:04x}", c as u32));
            }
            c => out.push(c),
        }
    }
    out.push('"');
}

fn forwarded_env() -> BTreeMap<String, String> {
    let mut out = BTreeMap::new();
    for (k, v) in env::vars() {
        let ku = k.to_ascii_uppercase();
        if ku.starts_with("UNITYLAB_") || ku.starts_with("UNITY_") {
            out.insert(k, v);
        }
    }
    out
}

fn build_request_json(
    argv: &[String],
    cwd: &Path,
    env_map: &BTreeMap<String, String>,
    stdin_str: &str,
    is_tty: bool,
    pid: u32,
    ppid: u32,
    stamp: Option<&str>,
    token: Option<&str>,
) -> String {
    let mut s = String::with_capacity(512);
    s.push('{');
    s.push_str(r#""argv":["#);
    for (i, a) in argv.iter().enumerate() {
        if i > 0 {
            s.push(',');
        }
        json_push_escaped(&mut s, a);
    }
    s.push_str(r#"],"cwd":"#);
    json_push_escaped(&mut s, &cwd.to_string_lossy());
    s.push_str(r#","env":{"#);
    for (i, (k, v)) in env_map.iter().enumerate() {
        if i > 0 {
            s.push(',');
        }
        json_push_escaped(&mut s, k);
        s.push(':');
        json_push_escaped(&mut s, v);
    }
    s.push_str(r#"},"stdin":"#);
    json_push_escaped(&mut s, stdin_str);
    s.push_str(&format!(
        r#","isTTY":{},"pid":{},"ppid":{}"#,
        if is_tty { "true" } else { "false" },
        pid,
        ppid
    ));
    s.push_str(r#","stamp":"#);
    match stamp {
        Some(st) => json_push_escaped(&mut s, st),
        None => s.push_str("null"),
    }
    s.push_str(r#","handshake":1"#);
    if let Some(tok) = token {
        s.push_str(r#","token":"#);
        json_push_escaped(&mut s, tok);
    }
    s.push_str("}\n");
    s
}

enum PipeMsg {
    Ack,
    Stale,
    Direct,
    Out(u8, String),
    Done(i32),
    Other,
}

fn json_extract_int(line: &str, key: &str) -> Option<i64> {
    let pat = format!(r#""{key}":"#);
    let idx = line.find(&pat)?;
    let rest = line[idx + pat.len()..].trim_start();
    let end = rest
        .find(|c: char| !c.is_ascii_digit() && c != '-')
        .unwrap_or(rest.len());
    if end == 0 {
        return None;
    }
    rest[..end].parse::<i64>().ok()
}

fn json_extract_string(line: &str, key: &str) -> Option<String> {
    let pat = format!(r#""{key}":"#);
    let idx = line.find(&pat)?;
    let rest = line[idx + pat.len()..].trim_start();
    if !rest.starts_with('"') {
        return None;
    }
    let bytes = rest.as_bytes();
    let mut i = 1usize;
    let mut out = String::new();
    while i < bytes.len() {
        let b = bytes[i];
        if b == b'"' {
            return Some(out);
        }
        if b == b'\\' {
            i += 1;
            if i >= bytes.len() {
                return None;
            }
            match bytes[i] {
                b'"' => out.push('"'),
                b'\\' => out.push('\\'),
                b'/' => out.push('/'),
                b'b' => out.push('\x08'),
                b'f' => out.push('\x0C'),
                b'n' => out.push('\n'),
                b'r' => out.push('\r'),
                b't' => out.push('\t'),
                b'u' => {
                    if i + 4 >= bytes.len() {
                        return None;
                    }
                    let hex = std::str::from_utf8(&bytes[i + 1..i + 5]).ok()?;
                    let code = u16::from_str_radix(hex, 16).ok()?;
                    i += 4;
                    if (0xD800..=0xDBFF).contains(&code)
                        && i + 6 < bytes.len()
                        && bytes[i + 1] == b'\\'
                        && bytes[i + 2] == b'u'
                    {
                        let lo_hex = std::str::from_utf8(&bytes[i + 3..i + 7]).ok()?;
                        let lo = u16::from_str_radix(lo_hex, 16).ok()?;
                        if (0xDC00..=0xDFFF).contains(&lo) {
                            let cp = 0x10000 + (((code as u32 - 0xD800) << 10) | (lo as u32 - 0xDC00));
                            if let Some(ch) = char::from_u32(cp) {
                                out.push(ch);
                                i += 6;
                                i += 1;
                                continue;
                            }
                        }
                    }
                    if let Some(ch) = char::from_u32(code as u32) {
                        out.push(ch);
                    }
                }
                other => out.push(other as char),
            }
            i += 1;
        } else {
            let s = &rest[i..];
            let ch = s.chars().next()?;
            out.push(ch);
            i += ch.len_utf8();
        }
    }
    None
}

fn parse_pipe_msg(line: &str) -> PipeMsg {
    if json_extract_int(line, "stale") == Some(1) {
        return PipeMsg::Stale;
    }
    if json_extract_int(line, "direct") == Some(1) {
        return PipeMsg::Direct;
    }
    if json_extract_int(line, "ack") == Some(1) {
        return PipeMsg::Ack;
    }
    if json_extract_int(line, "done") == Some(1) {
        let code = json_extract_int(line, "code").unwrap_or(0) as i32;
        return PipeMsg::Done(code);
    }
    if let Some(ch) = json_extract_int(line, "o") {
        if let Some(d) = json_extract_string(line, "d") {
            return PipeMsg::Out(ch as u8, d);
        }
    }
    PipeMsg::Other
}

// ---------- Win32 Process, Stdin & Pipe Security ----------

pub(crate) fn current_ppid() -> u32 {
    let pid = unsafe { GetCurrentProcessId() };
    let snap = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
    if snap == INVALID_HANDLE_VALUE || snap == 0 {
        return 0;
    }
    let mut pe = unsafe { core::mem::zeroed::<ProcessEntry32W>() };
    pe.dw_size = core::mem::size_of::<ProcessEntry32W>() as u32;
    let mut ppid = 0u32;
    if unsafe { Process32FirstW(snap, &mut pe) } != 0 {
        loop {
            if pe.th32_process_id == pid {
                ppid = pe.th32_parent_process_id;
                break;
            }
            if unsafe { Process32NextW(snap, &mut pe) } == 0 {
                break;
            }
        }
    }
    unsafe { CloseHandle(snap) };
    ppid
}

pub(crate) fn stdin_is_tty() -> bool {
    let h = unsafe { GetStdHandle(STD_INPUT_HANDLE) };
    if h == 0 || h == INVALID_HANDLE_VALUE {
        return false;
    }
    let mut mode = 0u32;
    unsafe { GetConsoleMode(h, &mut mode) != 0 }
}

struct HandleGuard(isize);
impl Drop for HandleGuard {
    fn drop(&mut self) {
        if self.0 != 0 && self.0 != INVALID_HANDLE_VALUE {
            unsafe { CloseHandle(self.0); }
        }
    }
}

fn verify_pipe_server_same_user(h_pipe: isize) -> bool {
    let mut server_pid = 0u32;
    if unsafe { GetNamedPipeServerProcessId(h_pipe, &mut server_pid) } == 0 || server_pid == 0 {
        return false;
    }
    let h_srv_proc = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, server_pid) };
    if h_srv_proc == 0 {
        return false;
    }
    let _g_proc = HandleGuard(h_srv_proc);

    let mut srv_tok = 0isize;
    if unsafe { OpenProcessToken(h_srv_proc, TOKEN_QUERY, &mut srv_tok) } == 0 || srv_tok == 0 {
        return false;
    }
    let _g_srv_tok = HandleGuard(srv_tok);

    let mut my_tok = 0isize;
    if unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut my_tok) } == 0 || my_tok == 0 {
        return false;
    }
    let _g_my_tok = HandleGuard(my_tok);

    let mut srv_buf = [0u8; 256];
    let mut my_buf = [0u8; 256];
    let mut srv_len = 0u32;
    let mut my_len = 0u32;
    if unsafe {
        GetTokenInformation(
            srv_tok,
            TOKEN_USER,
            srv_buf.as_mut_ptr(),
            srv_buf.len() as u32,
            &mut srv_len,
        )
    } == 0
    {
        return false;
    }
    if unsafe {
        GetTokenInformation(
            my_tok,
            TOKEN_USER,
            my_buf.as_mut_ptr(),
            my_buf.len() as u32,
            &mut my_len,
        )
    } == 0
    {
        return false;
    }
    let srv_user = unsafe { &*(srv_buf.as_ptr() as *const SidAndAttributes) };
    let my_user = unsafe { &*(my_buf.as_ptr() as *const SidAndAttributes) };
    if srv_user.sid.is_null() || my_user.sid.is_null() {
        return false;
    }
    unsafe { EqualSid(srv_user.sid, my_user.sid) != 0 }
}

fn write_pipe_all(h_pipe: isize, ev: isize, mut data: &[u8]) -> bool {
    while !data.is_empty() {
        unsafe { ResetEvent(ev) };
        let mut ov = Overlapped {
            internal: 0,
            internal_high: 0,
            offset: 0,
            offset_high: 0,
            h_event: ev,
        };
        let mut written = 0u32;
        let ok = unsafe {
            WriteFile(
                h_pipe,
                data.as_ptr(),
                data.len().min(u32::MAX as usize) as u32,
                &mut written,
                &mut ov,
            )
        };
        if ok == 0 {
            let err = unsafe { GetLastError() };
            if err != ERROR_IO_PENDING {
                return false;
            }
            if unsafe { WaitForSingleObject(ev, 5000) } != WAIT_OBJECT_0 {
                unsafe { CancelIoEx(h_pipe, &mut ov) };
                let mut dummy = 0u32;
                unsafe { GetOverlappedResult(h_pipe, &mut ov, &mut dummy, 1) };
                return false;
            }
            if unsafe { GetOverlappedResult(h_pipe, &mut ov, &mut written, 0) } == 0 {
                return false;
            }
        }
        if written == 0 {
            return false;
        }
        data = &data[written as usize..];
    }
    true
}

fn read_pipe_chunk(h_pipe: isize, ev: isize, buf: &mut [u8], timeout_ms: u32) -> Result<usize, bool> {
    unsafe { ResetEvent(ev) };
    let mut ov = Overlapped {
        internal: 0,
        internal_high: 0,
        offset: 0,
        offset_high: 0,
        h_event: ev,
    };
    let mut read_n = 0u32;
    let ok = unsafe { ReadFile(h_pipe, buf.as_mut_ptr(), buf.len() as u32, &mut read_n, &mut ov) };
    if ok != 0 {
        return Ok(read_n as usize);
    }
    let err = unsafe { GetLastError() };
    if err != ERROR_IO_PENDING {
        return Err(false);
    }
    let wait_rc = unsafe { WaitForSingleObject(ev, timeout_ms) };
    if wait_rc == WAIT_TIMEOUT {
        unsafe { CancelIoEx(h_pipe, &mut ov) };
        let mut dummy = 0u32;
        unsafe { GetOverlappedResult(h_pipe, &mut ov, &mut dummy, 1) };
        return Err(true);
    }
    if wait_rc != WAIT_OBJECT_0 {
        unsafe { CancelIoEx(h_pipe, &mut ov) };
        let mut dummy = 0u32;
        unsafe { GetOverlappedResult(h_pipe, &mut ov, &mut dummy, 1) };
        return Err(false);
    }
    if unsafe { GetOverlappedResult(h_pipe, &mut ov, &mut read_n, 0) } == 0 {
        return Err(false);
    }
    Ok(read_n as usize)
}

enum ForwardOutcome {
    Handled(i32),
    Fallback,
}

fn try_forward(
    pipe_name: &str,
    req_json: &str,
    cmd: Option<&str>,
    args: &ParsedArgs,
    ack_timeout_ms: u32,
) -> ForwardOutcome {
    let pipe_w = to_wide(pipe_name);
    let mut h_pipe = unsafe {
        CreateFileW(
            pipe_w.as_ptr(),
            GENERIC_READ | GENERIC_WRITE,
            0,
            ptr::null(),
            OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED,
            0,
        )
    };
    if h_pipe == INVALID_HANDLE_VALUE {
        let err = unsafe { GetLastError() };
        if err == ERROR_PIPE_BUSY && unsafe { WaitNamedPipeW(pipe_w.as_ptr(), 250) } != 0 {
            h_pipe = unsafe {
                CreateFileW(
                    pipe_w.as_ptr(),
                    GENERIC_READ | GENERIC_WRITE,
                    0,
                    ptr::null(),
                    OPEN_EXISTING,
                    FILE_FLAG_OVERLAPPED,
                    0,
                )
            };
        }
    }
    if h_pipe == INVALID_HANDLE_VALUE {
        return ForwardOutcome::Fallback;
    }
    let _g_pipe = HandleGuard(h_pipe);

    // Security check BEFORE sending request JSON / env / token: server process must belong to the current user SID!
    if !verify_pipe_server_same_user(h_pipe) {
        return ForwardOutcome::Fallback;
    }

    let h_ev_w = unsafe { CreateEventW(ptr::null(), 1, 0, ptr::null()) };
    let h_ev_r = unsafe { CreateEventW(ptr::null(), 1, 0, ptr::null()) };
    if h_ev_w == 0 || h_ev_r == 0 {
        if h_ev_w != 0 {
            unsafe { CloseHandle(h_ev_w) };
        }
        if h_ev_r != 0 {
            unsafe { CloseHandle(h_ev_r) };
        }
        return ForwardOutcome::Fallback;
    }
    let _g_ew = HandleGuard(h_ev_w);
    let _g_er = HandleGuard(h_ev_r);

    if !write_pipe_all(h_pipe, h_ev_w, req_json.as_bytes()) {
        return ForwardOutcome::Fallback;
    }

    let mut acked = false;
    let mut wrote_output = false;
    let mut raw_buf = Vec::<u8>::with_capacity(8192);
    let mut chunk = [0u8; 8192];

    loop {
        let timeout = if acked { INFINITE } else { ack_timeout_ms };
        match read_pipe_chunk(h_pipe, h_ev_r, &mut chunk, timeout) {
            Ok(0) => break,
            Ok(n) => {
                raw_buf.extend_from_slice(&chunk[..n]);
                while let Some(nl) = raw_buf.iter().position(|&b| b == b'\n') {
                    let line_bytes: Vec<u8> = raw_buf.drain(..=nl).collect();
                    let line = String::from_utf8_lossy(&line_bytes[..line_bytes.len() - 1]);
                    let trimmed = line.trim();
                    if trimmed.is_empty() {
                        continue;
                    }
                    match parse_pipe_msg(trimmed) {
                        PipeMsg::Direct | PipeMsg::Stale => return ForwardOutcome::Fallback,
                        PipeMsg::Ack => {
                            if !acked {
                                acked = true;
                                if !write_pipe_all(h_pipe, h_ev_w, b"go\n") {
                                    return ForwardOutcome::Fallback;
                                }
                            }
                        }
                        PipeMsg::Out(1, d) => {
                            wrote_output = true;
                            let _ = io::stdout().write_all(d.as_bytes());
                            let _ = io::stdout().flush();
                        }
                        PipeMsg::Out(2, d) => {
                            wrote_output = true;
                            let _ = io::stderr().write_all(d.as_bytes());
                            let _ = io::stderr().flush();
                        }
                        PipeMsg::Out(_, _) | PipeMsg::Other => {}
                        PipeMsg::Done(code) => return ForwardOutcome::Handled(code),
                    }
                }
            }
            Err(_timed_out) => break,
        }
    }

    let can_fallback_idempotent = cmd.map(is_idempotent_cmd).unwrap_or(true)
        || args.has_bool("help")
        || cmd.map(|c| !is_serve_cmd(c) && !is_direct_only_cmd(c)).unwrap_or(true);
    if !acked || (!wrote_output && can_fallback_idempotent) {
        ForwardOutcome::Fallback
    } else {
        let _ = io::stderr().write_all("✘ CLI server disconnected mid-command\n".as_bytes());
        ForwardOutcome::Handled(1)
    }
}

// ---------- Tools Directory Discovery & Node Fallback ----------

fn resolve_tools_dir_and_root(exe_path: &Path) -> Option<(PathBuf, PathBuf)> {
    if let Ok(override_dir) = env::var("UNITYLAB_TOOLS_DIR") {
        let p = PathBuf::from(override_dir);
        if p.join("unitylab.mjs").is_file() {
            let root = p.parent()?.to_path_buf();
            return Some((p, root));
        }
    }
    let exe_dir = exe_path.parent()?;
    if exe_dir.join("unitylab.mjs").is_file() {
        let root = exe_dir.parent()?.to_path_buf();
        return Some((exe_dir.to_path_buf(), root));
    }
    let mut cur = exe_dir.to_path_buf();
    for _ in 0..6 {
        let cand = cur.join("tools");
        if cand.join("unitylab.mjs").is_file() {
            return Some((cand, cur));
        }
        if !cur.pop() {
            break;
        }
    }
    // Zero-Node standalone layout: tools/unitylab.exe exists without any unitylab.mjs / node.exe
    let is_tools_folder = exe_dir
        .file_name()
        .and_then(|n| n.to_str())
        .map(|s| s.eq_ignore_ascii_case("tools"))
        .unwrap_or(false);
    if is_tools_folder {
        let root = exe_dir.parent().unwrap_or(exe_dir).to_path_buf();
        return Some((exe_dir.to_path_buf(), root));
    }
    Some((exe_dir.to_path_buf(), exe_dir.to_path_buf()))
}

pub(crate) fn is_zero_node_shim(path: &Path) -> bool {
    let Ok(meta) = fs::metadata(path) else {
        return true;
    };
    if !meta.is_file() {
        return true;
    }
    // Zero-Node compatibility shims used in packaged installs are tiny (~400 B) and exec unitylab.exe.
    // Never invoke them from unitylab.exe or it will spawn an infinite recursive fork loop!
    if meta.len() < 4096 {
        if let Ok(txt) = fs::read_to_string(path) {
            if txt.contains("unitylab.exe") {
                return true;
            }
        }
    }
    false
}

pub(crate) fn has_real_node_cli(tools_dir: &Path) -> bool {
    !is_zero_node_shim(&tools_dir.join("unitylab.mjs"))
}

pub(crate) fn has_real_node_mcp(tools_dir: &Path) -> bool {
    !is_zero_node_shim(&tools_dir.join("mcp.mjs"))
}

pub(crate) fn find_node_exe(tools_dir: &Path, home: &Path) -> PathBuf {
    let beside = tools_dir.join("..").join("node").join("node.exe");
    if beside.is_file() {
        return beside;
    }
    let home_node = home.join("node").join("node.exe");
    if home_node.is_file() {
        return home_node;
    }
    PathBuf::from("node")
}

fn fallback_to_node(
    tools_dir: &Path,
    home: &Path,
    raw_argv: &[String],
    pre_read_stdin: Option<&[u8]>,
) -> i32 {
    if env::var("UNITYLAB_NO_NODE_FALLBACK").ok().as_deref() == Some("1") {
        let cmd_s = raw_argv.first().map(|s| s.as_str()).unwrap_or("(empty)");
        let _ = writeln!(
            io::stderr(),
            "✘ [NO_NODE_FALLBACK] command \"{cmd_s}\" attempted Node fallback while UNITYLAB_NO_NODE_FALLBACK=1"
        );
        return 2;
    }
    let cli_mjs = tools_dir.join("unitylab.mjs");
    if !has_real_node_cli(tools_dir)
        || env::var("UNITYLAB_FROM_SHIM").ok().as_deref() == Some("1")
        || env::var("UNITYLAB_FALLBACK_DEPTH")
            .ok()
            .and_then(|v| v.parse::<u32>().ok())
            .unwrap_or(0)
            > 0
    {
        let cmd_s = raw_argv.first().map(|s| s.as_str()).unwrap_or("(empty)");
        if let Err(many) = bridge::discover_single_running_project(home) {
            let list = many
                .iter()
                .map(|p| native_cmds::norm_display(p))
                .collect::<Vec<_>>()
                .join(", ");
            let _ = writeln!(
                io::stderr(),
                "✘ Multiple Unity Editors are open. Pass --game <project> (or run from inside the project): {list}"
            );
            return 1;
        }
        let _ = writeln!(
            io::stderr(),
            "✘ command \"{cmd_s}\" could not run in standalone mode (verify you are inside a Unity project or pass --game <project>, and that Unity Editor is open or reachable)"
        );
        return 1;
    }
    let node_bin = find_node_exe(tools_dir, home);
    let mut cmd = Command::new(&node_bin);
    cmd.arg(&cli_mjs);
    cmd.args(raw_argv);
    cmd.env("UNITYLAB_FALLBACK_DEPTH", "1");
    if pre_read_stdin.is_some() {
        cmd.stdin(Stdio::piped());
    } else {
        cmd.stdin(Stdio::inherit());
    }
    cmd.stdout(Stdio::inherit());
    cmd.stderr(Stdio::inherit());

    let mut child = match cmd.spawn() {
        Ok(c) => c,
        Err(e) => {
            let _ = writeln!(io::stderr(), "✘ failed to launch node ({}): {e}", node_bin.display());
            return 1;
        }
    };

    if let Some(bytes) = pre_read_stdin {
        if let Some(mut child_stdin) = child.stdin.take() {
            let _ = child_stdin.write_all(bytes);
            drop(child_stdin);
        }
    }
    match child.wait() {
        Ok(st) => st.code().unwrap_or(1),
        Err(e) => {
            let _ = writeln!(io::stderr(), "✘ node process wait failed: {e}");
            1
        }
    }
}

fn run() -> i32 {
    let raw_argv: Vec<String> = env::args().skip(1).collect();
    let cwd = env::current_dir().unwrap_or_else(|_| PathBuf::from("."));
    let exe_path = env::current_exe().unwrap_or_else(|_| PathBuf::from("unitylab.exe"));

    if raw_argv.first().map(|s| s.as_str()) == Some("--boot-id") {
        match get_or_create_boot_id() {
            Some(id) => {
                println!("{id}");
                return 0;
            }
            None => {
                eprintln!("✘ failed to access BootSession registry key");
                return 1;
            }
        }
    }

    let Some((tools_dir, root)) = resolve_tools_dir_and_root(&exe_path) else {
        eprintln!("✘ cannot locate tools/unitylab.mjs relative to {}", exe_path.display());
        return 1;
    };

    if raw_argv.first().map(|s| s.as_str()) == Some("--print-stamp") {
        match code_stamp(&tools_dir) {
            Some(s) => {
                println!("{s}");
                return 0;
            }
            None => return 1,
        }
    }

    // Expand --argv-file in memory for routing & forwarding, WITHOUT deleting yet so fallback preserves it
    let mut argv_file_to_delete: Option<PathBuf> = None;
    let expanded_argv: Vec<String> = if raw_argv.first().map(|s| s.as_str()) == Some("--argv-file") && raw_argv.len() >= 2 {
        let fpath = PathBuf::from(&raw_argv[1]);
        match fs::read_to_string(&fpath) {
            Ok(text) => {
                argv_file_to_delete = Some(fpath);
                let mut parts: Vec<String> = text.split('\0').map(|s| s.to_string()).collect();
                if parts.last().map(|s| s.is_empty()).unwrap_or(false) {
                    parts.pop();
                }
                parts.extend_from_slice(&raw_argv[2..]);
                parts
            }
            Err(_) => raw_argv.clone(),
        }
    } else {
        raw_argv.clone()
    };

    let parsed = parse_args(&expanded_argv);
    if raw_argv.first().map(|s| s.as_str()) == Some("--print-pipe") {
        let proj = target_project_for_serve(&parsed, &cwd);
        println!("{}", pipe_name_for(&root, proj.as_deref(), &cwd));
        return 0;
    }

    let home = unitylab_home(&cwd);

    // Native Rust MCP stdio server: `unitylab.exe mcp` (instant ~5 ms startup & ~3 MB RAM).
    // `--http` or `UNITYLAB_NO_NATIVE_MCP=1` cleanly execs `node tools/mcp.mjs`.
    if raw_argv.first().map(|s| s.as_str()) == Some("mcp") {
        let want_http = raw_argv.iter().any(|a| a == "--http");
        let no_native = env::var("UNITYLAB_NO_NATIVE_MCP").ok().as_deref() == Some("1");
        if want_http || no_native {
            if !has_real_node_mcp(&tools_dir)
                || env::var("UNITYLAB_FROM_SHIM").ok().as_deref() == Some("1")
            {
                eprintln!(
                    "✘ {} is not available in standalone zero-Node mode (use stdio MCP via `unitylab.exe mcp`)",
                    if want_http { "MCP --http" } else { "UNITYLAB_NO_NATIVE_MCP=1" }
                );
                return 1;
            }
            let node_bin = find_node_exe(&tools_dir, &home);
            let mcp_mjs = tools_dir.join("mcp.mjs");
            let mut cmd = Command::new(&node_bin);
            cmd.arg(&mcp_mjs)
                .args(&raw_argv[1..])
                .env("UNITYLAB_FALLBACK_DEPTH", "1")
                .stdin(Stdio::inherit())
                .stdout(Stdio::inherit())
                .stderr(Stdio::inherit());
            return match cmd.status() {
                Ok(st) => st.code().unwrap_or(1),
                Err(e) => {
                    eprintln!("✘ failed to launch node MCP ({}): {e}", node_bin.display());
                    1
                }
            };
        }
        return mcp::run_stdio_mcp(&tools_dir, &root, &home, &cwd);
    }

    // Native Rust fast-path (Strangler pattern): execute migrated offline & direct Bridge TCP/HTTP commands
    // without waking cliserve or spawning node.exe. Falls back transparently on any edge case.
    if let native_cmds::NativeOutcome::Handled(code) =
        native_cmds::try_run_native(&parsed, &cwd, &root, &home)
    {
        if let Some(af) = argv_file_to_delete {
            let _ = fs::remove_file(af);
        }
        return code;
    }

    let mut pre_read_stdin: Option<Vec<u8>> = None;

    if has_real_node_cli(&tools_dir) && can_use_serve(&parsed) {
        let proj = target_project_for_serve(&parsed, &cwd);
        let id = server_key(&root, proj.as_deref(), &cwd);
        let pipe = format!(r"\\.\pipe\unitylab-cli-{id}");
        let cmd = parsed.pos.first().map(|s| s.as_str());
        let is_tty = stdin_is_tty();
        if needs_stdin(cmd, &parsed) && !is_tty {
            let mut buf = Vec::new();
            if io::stdin().read_to_end(&mut buf).is_ok() {
                pre_read_stdin = Some(buf);
            }
        }
        let stdin_str = pre_read_stdin
            .as_deref()
            .map(|b| String::from_utf8_lossy(b).into_owned())
            .unwrap_or_default();
        let stamp = code_stamp(&tools_dir);
        let token = read_server_token(&home, &id);
        let req_json = build_request_json(
            &expanded_argv,
            &cwd,
            &forwarded_env(),
            &stdin_str,
            is_tty,
            unsafe { GetCurrentProcessId() },
            current_ppid(),
            stamp.as_deref(),
            token.as_deref(),
        );
        let ack_ms = env::var("UNITYLAB_SERVE_ACK_MS")
            .ok()
            .and_then(|s| s.parse::<u32>().ok())
            .unwrap_or(5000)
            .max(200);

        if let ForwardOutcome::Handled(code) = try_forward(&pipe, &req_json, cmd, &parsed, ack_ms) {
            if let Some(af) = argv_file_to_delete {
                let _ = fs::remove_file(af);
            }
            return code;
        }
    }

    fallback_to_node(&tools_dir, &home, &raw_argv, pre_read_stdin.as_deref())
}

fn main() -> ExitCode {
    let code = run();
    bridge::close_all_pools();
    ExitCode::from((code & 0xFF) as u8)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sha1_fips_vector() {
        assert_eq!(
            hex_lower(&sha1(b"abc")),
            "a9993e364706816aba3e25717850c26c9cd0d89d"
        );
        assert_eq!(
            hex_lower(&sha1(b"")),
            "da39a3ee5e6b4b0d3255bfef95601890afd80709"
        );
    }

    #[test]
    fn parse_args_matches_cli_common_settings_render_exception() {
        let argv1: Vec<String> = vec![
            "settings".into(),
            "--render".into(),
            r#"{"aa":4}"#.into(),
            "--raw".into(),
        ];
        let p1 = parse_args(&argv1);
        assert_eq!(p1.pos, vec!["settings"]);
        assert_eq!(p1.get_str("render"), Some(r#"{"aa":4}"#));
        assert!(p1.has_bool("raw"));

        let argv2: Vec<String> = vec!["shot".into(), "--render".into(), "--game".into(), r"C:\Proj".into()];
        let p2 = parse_args(&argv2);
        assert_eq!(p2.pos, vec!["shot"]);
        assert!(p2.has_bool("render"));
        assert_eq!(p2.get_str("game"), Some(r"C:\Proj"));

        let argv3: Vec<String> = vec!["--scan".into(), r"C:\Proj".into(), "status".into()];
        let p3 = parse_args(&argv3);
        assert_eq!(p3.pos, vec!["status"]);
        assert_eq!(p3.get_str("scan"), Some(r"C:\Proj"));
        assert!(!can_use_serve(&p3));
        assert!(can_use_serve(&p2));
    }

    #[test]
    fn json_escape_and_pipe_msg_parse_roundtrip() {
        let long_argv = vec!["eval".to_string(), "line1\nline2\t\"q\"\\".to_string()];
        let mut env_m = BTreeMap::new();
        env_m.insert("UNITYLAB_SESSION".to_string(), "s1".to_string());
        let j = build_request_json(
            &long_argv,
            Path::new(r"<UnityLab>"),
            &env_m,
            "stdin\r\nbody",
            false,
            100,
            50,
            Some("0123456789abcdef"),
            Some("tok123"),
        );
        assert!(j.contains(r#""handshake":1"#));
        assert!(j.contains(r#""token":"tok123""#));
        assert!(j.contains(r#""stamp":"0123456789abcdef""#));

        match parse_pipe_msg(r#"{"o":1,"d":"hello\n\"world\"\u0021"}"#) {
            PipeMsg::Out(1, d) => assert_eq!(d, "hello\n\"world\"!"),
            _ => panic!("expected Out(1)"),
        }
        assert!(matches!(parse_pipe_msg(r#"{"ack":1}"#), PipeMsg::Ack));
        assert!(matches!(parse_pipe_msg(r#"{"direct":1}"#), PipeMsg::Direct));
        assert!(matches!(parse_pipe_msg(r#"{"stale":1}"#), PipeMsg::Stale));
        assert!(matches!(parse_pipe_msg(r#"{"done":1,"code":2}"#), PipeMsg::Done(2)));
    }

    #[test]
    fn boot_id_and_real_key_and_stamp() {
        let id = get_or_create_boot_id().expect("boot id");
        assert!(is_valid_boot_id(&id));

        let cwd = env::current_dir().unwrap();
        let k1 = real_key(Path::new(r"\\?\<UnityLab>\"), &cwd);
        let k2 = real_key(Path::new(r"<UnityLab>"), &cwd);
        assert_eq!(k1, k2);
        assert!(!k1.starts_with(r"\\?\"));
    }

    #[test]
    fn zero_node_shim_detection_distinguishes_shim_and_real_script() {
        let tmp = env::temp_dir().join(format!("unitylab-shim-test-{}", unsafe { GetCurrentProcessId() }));
        let _ = fs::create_dir_all(&tmp);
        let shim = tmp.join("mcp.mjs");
        let real = tmp.join("real.mjs");
        let missing = tmp.join("missing.mjs");
        let _ = fs::write(
            &shim,
            "#!/usr/bin/env node\nimport { spawnSync } from 'node:child_process';\nconst exe = join(__dirname, 'unitylab.exe');\nspawnSync(exe, ['mcp'], { stdio: 'inherit' });\n",
        );
        let _ = fs::write(&real, format!("// real mcp server\n{}", "x".repeat(5000)));
        assert!(is_zero_node_shim(&shim));
        assert!(is_zero_node_shim(&missing));
        assert!(!is_zero_node_shim(&real));
        let _ = fs::remove_dir_all(&tmp);
    }
}
