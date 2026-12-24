// Zero-dependency Unity Bridge discovery + ULB1 binary TCP + HTTP/1.1 loopback client.
// Matches tools/client/bridge-discovery.mjs, tools/client/transport.mjs, and tools/client/bridge-rpc.mjs.

use std::collections::HashMap;
use std::fs;
use std::io::{Read, Write};
use std::net::{Ipv4Addr, SocketAddr, TcpStream};
use std::os::windows::fs::MetadataExt;
use std::os::windows::io::FromRawSocket;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};
use std::time::Duration;

use crate::json::{parse_json, JsonValue};

const STILL_ACTIVE: u32 = 259;
const PROCESS_QUERY_LIMITED_INFORMATION: u32 = 0x1000;
const BCRYPT_USE_SYSTEM_PREFERRED_RNG: u32 = 0x0000_0002;

#[link(name = "kernel32")]
extern "system" {
    fn OpenProcess(desired_access: u32, inherit_handle: i32, pid: u32) -> isize;
    fn GetExitCodeProcess(h_process: isize, exit_code: *mut u32) -> i32;
    fn CloseHandle(h_obj: isize) -> i32;
}

#[link(name = "bcrypt")]
extern "system" {
    fn BCryptGenRandom(h_alg: isize, buf: *mut u8, len: u32, flags: u32) -> i32;
}

#[repr(C)]
struct SockAddrIn {
    sin_family: u16,
    sin_port: u16,
    sin_addr: u32,
    sin_zero: [u8; 8],
}

#[repr(C)]
struct TcpInitialRtoParams {
    rtt: u16,
    max_syn_retransmissions: u8,
}

#[repr(C)]
struct WsaData {
    _buf: [u8; 408],
}

#[link(name = "ws2_32")]
extern "system" {
    fn WSAStartup(version_requested: u16, wsa_data: *mut WsaData) -> i32;
    fn socket(af: i32, sock_type: i32, protocol: i32) -> usize;
    fn connect(s: usize, name: *const SockAddrIn, namelen: i32) -> i32;
    fn closesocket(s: usize) -> i32;
    fn WSAGetLastError() -> i32;
    fn WSAIoctl(
        s: usize,
        dw_io_control_code: u32,
        lpv_in_buffer: *const u8,
        cb_in_buffer: u32,
        lpv_out_buffer: *mut u8,
        cb_out_buffer: u32,
        lpcb_bytes_returned: *mut u32,
        lp_overlapped: *mut u8,
        lp_completion_routine: usize,
    ) -> i32;
}

const AF_INET: i32 = 2;
const SOCK_STREAM: i32 = 1;
const IPPROTO_TCP: i32 = 6;
const INVALID_SOCKET: usize = usize::MAX;
// _WSAIOW(IOC_VENDOR, 17) = 0x80000000 | 0x18000000 | 17
const SIO_TCP_INITIAL_RTO: u32 = 0x9800_0011;

/// Connect to 127.0.0.1:<port> with SIO_TCP_INITIAL_RTO so a closed loopback port fails in ~10 ms
/// instead of Windows' default ~2000 ms SYN retransmission backoff.
fn connect_loopback_fast(port: u16) -> Result<TcpStream, BridgeError> {
    static WSA_INIT: std::sync::Once = std::sync::Once::new();
    WSA_INIT.call_once(|| unsafe {
        let mut wd = WsaData { _buf: [0u8; 408] };
        let _ = WSAStartup(0x0202, &mut wd);
    });

    unsafe {
        let sock = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
        if sock == INVALID_SOCKET {
            let addr = SocketAddr::from((Ipv4Addr::LOCALHOST, port));
            return TcpStream::connect_timeout(&addr, Duration::from_millis(150))
                .map_err(|e| BridgeError::NotConnected(e.to_string()));
        }
        // TCP_INITIAL_RTO_NO_SYN_RETRANSMISSIONS = 0xFE (mstcpip.h): fail closed 127.0.0.1 ports immediately (~1 ms)
        // instead of Windows' default 500 ms / 2000 ms SYN retransmission backoff.
        let rto = TcpInitialRtoParams {
            rtt: 10,
            max_syn_retransmissions: 0xFE,
        };
        let mut bytes_ret: u32 = 0;
        let _ = WSAIoctl(
            sock,
            SIO_TCP_INITIAL_RTO,
            (&rto as *const TcpInitialRtoParams) as *const u8,
            std::mem::size_of::<TcpInitialRtoParams>() as u32,
            std::ptr::null_mut(),
            0,
            &mut bytes_ret,
            std::ptr::null_mut(),
            0,
        );
        let sa = SockAddrIn {
            sin_family: AF_INET as u16,
            sin_port: port.to_be(),
            sin_addr: u32::from_ne_bytes([127, 0, 0, 1]),
            sin_zero: [0u8; 8],
        };
        let rc = connect(sock, &sa, std::mem::size_of::<SockAddrIn>() as i32);
        if rc != 0 {
            let err = WSAGetLastError();
            closesocket(sock);
            return Err(BridgeError::NotConnected(format!("WSAE {err}")));
        }
        Ok(TcpStream::from_raw_socket(sock as u64))
    }
}

pub fn pid_alive(pid: u32) -> bool {
    if pid == 0 {
        return false;
    }
    let h = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if h == 0 {
        return false;
    }
    let mut code: u32 = 0;
    let ok = unsafe { GetExitCodeProcess(h, &mut code) };
    unsafe { CloseHandle(h) };
    ok != 0 && code == STILL_ACTIVE
}

pub fn random_hex(n_bytes: usize) -> String {
    let mut buf = vec![0u8; n_bytes];
    let rc = unsafe { BCryptGenRandom(0, buf.as_mut_ptr(), buf.len() as u32, BCRYPT_USE_SYSTEM_PREFERRED_RNG) };
    if rc != 0 || buf.iter().all(|&b| b == 0) {
        let nanos = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        let pid = std::process::id() as u128;
        let mut x = nanos ^ (pid << 40) ^ 0x9E37_79B9_7F4A_7C15;
        for b in &mut buf {
            x ^= x >> 12;
            x ^= x << 25;
            x ^= x >> 27;
            *b = (x.wrapping_mul(0x2545_F491_4F6C_DD1D) >> 56) as u8;
        }
    }
    const HEX: &[u8; 16] = b"0123456789abcdef";
    let mut s = String::with_capacity(n_bytes * 2);
    for b in buf {
        s.push(HEX[(b >> 4) as usize] as char);
        s.push(HEX[(b & 0x0F) as usize] as char);
    }
    s
}

/// Library/UnityLab (modern) or legacy Library/PsdUiBridge (matches session-context.mjs:dataDir).
pub fn data_dir(project: &Path) -> PathBuf {
    let now = project.join("Library").join("UnityLab");
    let old = project.join("Library").join("PsdUiBridge");
    if now.join("bridge.json").is_file() || project.join("Assets").join("UnityLab").exists() {
        return now;
    }
    if old.join("bridge.json").is_file() {
        return old;
    }
    now
}

/// Detect MPPM clone path `<main>/Library/VP/<id>` -> `(main, id)`.
pub fn mppm_clone(project: &Path) -> Option<(PathBuf, String)> {
    let s = project.to_string_lossy();
    let trimmed = s.trim_end_matches(&['/', '\\'][..]);
    let norm = trimmed.replace('\\', "/");
    let lower = norm.to_ascii_lowercase();
    let idx = lower.rfind("/library/vp/")?;
    let main = &trimmed[..idx];
    let id = &norm[idx + "/library/vp/".len()..];
    if id.is_empty() || id.contains('/') {
        return None;
    }
    Some((PathBuf::from(main), id.to_string()))
}

#[derive(Debug, Clone)]
#[allow(dead_code)]
pub struct BridgeConnection {
    pub dir: PathBuf,
    pub http_port: u16,
    pub bin_port: u16,
    pub process_id: u32,
    pub token: String,
}

struct CachedBridgeConn {
    conn: BridgeConnection,
    info_mtime: u64,
    info_len: u64,
    tok_mtime: u64,
    tok_len: u64,
}

static CONN_CACHE: OnceLock<Mutex<HashMap<String, CachedBridgeConn>>> = OnceLock::new();
static ULB_POOL: OnceLock<Mutex<HashMap<u16, Vec<TcpStream>>>> = OnceLock::new();
static HTTP_POOL: OnceLock<Mutex<HashMap<u16, Vec<TcpStream>>>> = OnceLock::new();

fn project_cache_key(project: &Path) -> String {
    project
        .to_string_lossy()
        .replace('\\', "/")
        .trim_end_matches('/')
        .to_ascii_lowercase()
}

fn shutdown_streams(streams: Vec<TcpStream>) {
    for s in streams {
        let _ = s.shutdown(std::net::Shutdown::Both);
    }
}

pub fn drop_bin_pool(port: u16) {
    if port == 0 {
        return;
    }
    if let Some(m) = ULB_POOL.get() {
        if let Ok(mut g) = m.lock() {
            if let Some(v) = g.remove(&port) {
                shutdown_streams(v);
            }
        }
    }
}

pub fn drop_http_pool(port: u16) {
    if port == 0 {
        return;
    }
    if let Some(m) = HTTP_POOL.get() {
        if let Ok(mut g) = m.lock() {
            if let Some(v) = g.remove(&port) {
                shutdown_streams(v);
            }
        }
    }
}

/// Gracefully send TCP FIN on all pooled loopback connections before process exit
/// so peer servers (Unity Bridge / HotPatch) never observe an abrupt Windows RST.
pub fn close_all_pools() {
    if let Some(m) = ULB_POOL.get() {
        if let Ok(mut g) = m.lock() {
            for (_, v) in g.drain() {
                shutdown_streams(v);
            }
        }
    }
    if let Some(m) = HTTP_POOL.get() {
        if let Ok(mut g) = m.lock() {
            for (_, v) in g.drain() {
                shutdown_streams(v);
            }
        }
    }
}

pub fn invalidate_bridge_cache(project: &Path) {
    let key = project_cache_key(project);
    let old = CONN_CACHE
        .get()
        .and_then(|m| m.lock().ok())
        .and_then(|mut g| g.remove(&key));
    if let Some(c) = old {
        drop_bin_pool(c.conn.bin_port);
        drop_http_pool(c.conn.http_port);
    }
}

fn pop_pooled_stream(pool: &OnceLock<Mutex<HashMap<u16, Vec<TcpStream>>>>, port: u16) -> Option<TcpStream> {
    let m = pool.get_or_init(|| Mutex::new(HashMap::new()));
    m.lock().ok()?.get_mut(&port)?.pop()
}

fn push_pooled_stream(pool: &OnceLock<Mutex<HashMap<u16, Vec<TcpStream>>>>, port: u16, stream: TcpStream) {
    let m = pool.get_or_init(|| Mutex::new(HashMap::new()));
    if let Ok(mut g) = m.lock() {
        let vec = g.entry(port).or_default();
        if vec.len() < 4 {
            vec.push(stream);
        }
    }
}

pub fn read_bridge_connection(project: &Path) -> Option<BridgeConnection> {
    let (dir, token_file) = if let Some((main, id)) = mppm_clone(project) {
        let base = main.join("Library").join("UnityLab");
        (base.join("clones").join(id), base.join("token.txt"))
    } else {
        let d = data_dir(project);
        let t = d.join("token.txt");
        (d, t)
    };
    let info_path = dir.join("bridge.json");
    let info_meta = fs::metadata(&info_path).ok()?;
    let tok_meta = fs::metadata(&token_file).ok()?;
    let info_mtime = info_meta.last_write_time();
    let info_len = info_meta.len();
    let tok_mtime = tok_meta.last_write_time();
    let tok_len = tok_meta.len();

    let key = project_cache_key(project);
    let cache = CONN_CACHE.get_or_init(|| Mutex::new(HashMap::new()));
    if let Ok(g) = cache.lock() {
        if let Some(hit) = g.get(&key) {
            if hit.info_mtime == info_mtime
                && hit.info_len == info_len
                && hit.tok_mtime == tok_mtime
                && hit.tok_len == tok_len
            {
                return Some(hit.conn.clone());
            }
        }
    }

    let info_raw = fs::read_to_string(&info_path).ok()?;
    let info = parse_json(&info_raw).ok()?;
    let http_port = info.get_i64("port").and_then(|p| u16::try_from(p).ok()).filter(|&p| p > 0)?;
    let bin_port = info.get_i64("binPort").and_then(|p| u16::try_from(p).ok()).unwrap_or(0);
    let process_id = info.get_i64("processId").and_then(|p| u32::try_from(p).ok()).unwrap_or(0);
    let token = fs::read_to_string(token_file).ok()?.trim().to_string();
    if token.is_empty() {
        return None;
    }
    let conn = BridgeConnection {
        dir,
        http_port,
        bin_port,
        process_id,
        token,
    };
    if let Ok(mut g) = cache.lock() {
        if let Some(prev) = g.insert(
            key,
            CachedBridgeConn {
                conn: conn.clone(),
                info_mtime,
                info_len,
                tok_mtime,
                tok_len,
            },
        ) {
            if prev.conn.bin_port != conn.bin_port {
                drop_bin_pool(prev.conn.bin_port);
            }
            if prev.conn.http_port != conn.http_port {
                drop_http_pool(prev.conn.http_port);
            }
        }
    }
    Some(conn)
}

/// Returns true if a worktree lab session or multi-agent shared queue might be active for this project,
/// meaning Node's session/turn coordinator should handle the request instead of direct fast-path.
pub fn has_active_shared_coordination(project: &Path, home: &Path) -> bool {
    // 1. Explicit worktree lab session file inside project or home labs.json
    if project.join("UnityLabSession.json").is_file() {
        return true;
    }
    let d = data_dir(project);
    let shared_dir = d.join("shared");
    if shared_dir.join("turn.json").is_file() || shared_dir.join("queue").is_dir() {
        // Check if turn.json or queue has any live entries
        if shared_dir.join("turn.json").is_file() {
            return true;
        }
        if let Ok(rd) = fs::read_dir(shared_dir.join("queue")) {
            if rd.flatten().next().is_some() {
                return true;
            }
        }
    }
    // Check if project is registered in %LOCALAPPDATA%\UnityLab\labs.json (worktree mode)
    let labs_file = home.join("labs.json");
    if let Ok(raw) = fs::read_to_string(&labs_file) {
        if let Ok(v) = parse_json(&raw) {
            if let Some(entries) = v.as_object() {
                if !entries.is_empty() {
                    let norm_p = project.to_string_lossy().replace('\\', "/").trim_end_matches('/').to_ascii_lowercase();
                    let raw_lower = raw.replace("\\\\", "/").replace('\\', "/").to_ascii_lowercase();
                    if raw_lower.contains(&norm_p) {
                        return true;
                    }
                }
            }
        }
    }
    false
}

#[derive(Debug)]
pub struct BridgeResponse {
    pub status: u16,
    pub data: JsonValue,
}

#[derive(Debug)]
#[allow(dead_code)]
pub enum BridgeError {
    NotConnected(String),
    Timeout(String),
    Http {
        status: u16,
        message: String,
        paused: bool,
        license_error: bool,
        reloading: bool,
    },
    Protocol(String),
}

impl BridgeError {
    pub fn user_message(&self) -> String {
        match self {
            BridgeError::Http { message, .. } => message.clone(),
            BridgeError::NotConnected(detail) => {
                if detail.is_empty() {
                    "Unity Editor is not running or bridge is not answering".to_string()
                } else {
                    format!("Unity Editor bridge not connected ({detail})")
                }
            }
            BridgeError::Timeout(detail) => {
                if detail.is_empty() {
                    "timed out waiting for Unity Editor".to_string()
                } else {
                    format!("timed out waiting for Unity Editor ({detail})")
                }
            }
            BridgeError::Protocol(detail) => format!("bridge protocol error: {detail}"),
        }
    }
}

/// Scans registered UnityLab projects and managed headless processes to find live running Unity Editors.
/// Returns `Ok(Some(proj))` if exactly one running Unity Editor is found, `Ok(None)` if none,
/// or `Err(projs)` if multiple Unity Editors are open simultaneously.
pub fn discover_single_running_project(home: &Path) -> Result<Option<PathBuf>, Vec<PathBuf>> {
    let mut candidates: Vec<PathBuf> = Vec::new();
    let mut seen = std::collections::HashSet::<String>::new();
    let mut push_cand = |p: PathBuf| {
        if !p.join("Assets").is_dir() || !p.join("ProjectSettings").join("ProjectVersion.txt").is_file() {
            return;
        }
        let key = p
            .to_string_lossy()
            .replace('\\', "/")
            .trim_end_matches('/')
            .to_ascii_lowercase();
        if seen.insert(key) {
            candidates.push(p);
        }
    };

    let state_dir = home.join("state");
    if let Ok(raw) = fs::read_to_string(state_dir.join("installs.json")) {
        if let Ok(v) = parse_json(&raw) {
            if let Some(entries) = v.as_object() {
                for (k, _) in entries {
                    push_cand(PathBuf::from(k));
                }
            }
        }
    }
    if let Ok(raw) = fs::read_to_string(state_dir.join("processes.json")) {
        if let Ok(v) = parse_json(&raw) {
            if let Some(arr) = v.as_array() {
                for item in arr {
                    if let Some(ps) = item.get_str("project") {
                        push_cand(PathBuf::from(ps));
                    }
                }
            }
        }
    }

    let mut running: Vec<PathBuf> = Vec::new();
    for p in candidates {
        if let Some(conn) = read_bridge_connection(&p) {
            if conn.process_id > 0 && pid_alive(conn.process_id) {
                running.push(p);
            }
        }
    }
    match running.len() {
        0 => Ok(None),
        1 => Ok(running.into_iter().next()),
        _ => Err(running),
    }
}

fn bin_rpc_once(
    port: u16,
    token: &[u8],
    op: u8,
    meta: Option<&[u8]>,
    b1: Option<&[u8]>,
    timeout_ms: u64,
) -> Result<BridgeResponse, BridgeError> {
    let timeout = Duration::from_millis(timeout_ms.max(200));
    let meta_bytes = meta.unwrap_or(&[]);
    let b1_bytes = b1.unwrap_or(&[]);
    let total = 5 + 4 + token.len() + 4 + meta_bytes.len() + 4 + b1_bytes.len() + 4;
    let mut frame = Vec::with_capacity(total);
    frame.extend_from_slice(b"ULB1");
    frame.push(op);
    frame.extend_from_slice(&(token.len() as i32).to_le_bytes());
    frame.extend_from_slice(token);
    frame.extend_from_slice(&(meta_bytes.len() as i32).to_le_bytes());
    frame.extend_from_slice(meta_bytes);
    frame.extend_from_slice(&(b1_bytes.len() as i32).to_le_bytes());
    frame.extend_from_slice(b1_bytes);
    frame.extend_from_slice(&0i32.to_le_bytes());

    for attempt in 0..2 {
        let (mut stream, reused) = if attempt == 0 {
            if let Some(s) = pop_pooled_stream(&ULB_POOL, port) {
                (s, true)
            } else {
                (connect_loopback_fast(port)?, false)
            }
        } else {
            (connect_loopback_fast(port)?, false)
        };
        let _ = stream.set_nodelay(true);
        let _ = stream.set_read_timeout(Some(timeout));
        let _ = stream.set_write_timeout(Some(timeout));

        let step = (|| -> Result<BridgeResponse, BridgeError> {
            stream.write_all(&frame).map_err(map_io_err)?;
            let _ = stream.flush();

            let mut hdr = [0u8; 10];
            stream.read_exact(&mut hdr).map_err(map_io_err)?;
            if &hdr[0..4] != b"ULB1" {
                return Err(BridgeError::Protocol("ULB1 protocol error: invalid header".to_string()));
            }
            let status = u16::from_le_bytes([hdr[4], hdr[5]]);
            let body_len = i32::from_le_bytes([hdr[6], hdr[7], hdr[8], hdr[9]]);
            if !(0..=32 * 1024 * 1024).contains(&body_len) {
                return Err(BridgeError::Protocol("ULB1 protocol error: invalid frame length".to_string()));
            }
            let mut body = vec![0u8; body_len as usize];
            if body_len > 0 {
                stream.read_exact(&mut body).map_err(map_io_err)?;
            }
            let data = if body.is_empty() {
                JsonValue::Object(Vec::new())
            } else {
                let s = String::from_utf8_lossy(&body);
                parse_json(&s).unwrap_or_else(|_| JsonValue::Object(Vec::new()))
            };
            Ok(BridgeResponse { status, data })
        })();

        match step {
            Ok(resp) => {
                if resp.status == 503 {
                    drop_bin_pool(port);
                } else {
                    push_pooled_stream(&ULB_POOL, port, stream);
                }
                return Ok(resp);
            }
            Err(err) => {
                // Retry transparently once if a pooled keep-alive socket went stale (server restarted / idle closed)
                if reused && attempt == 0 && !matches!(err, BridgeError::Timeout(_)) {
                    continue;
                }
                if matches!(err, BridgeError::NotConnected(_)) {
                    drop_bin_pool(port);
                }
                return Err(err);
            }
        }
    }
    Err(BridgeError::NotConnected("ULB1 connection failed".to_string()))
}

fn read_more(stream: &mut TcpStream, buf: &mut Vec<u8>) -> Result<usize, BridgeError> {
    let mut tmp = [0u8; 4096];
    let n = stream.read(&mut tmp).map_err(map_io_err)?;
    if n > 0 {
        buf.extend_from_slice(&tmp[..n]);
    }
    Ok(n)
}

fn read_http_response(stream: &mut TcpStream) -> Result<(BridgeResponse, bool), BridgeError> {
    const MAX_HTTP_BODY: usize = 64 * 1024 * 1024;
    let mut buf = Vec::with_capacity(4096);
    let sep = loop {
        if let Some(pos) = buf.windows(4).position(|w| w == b"\r\n\r\n") {
            break pos;
        }
        if buf.len() > 128 * 1024 {
            return Err(BridgeError::Protocol("HTTP response headers too large".to_string()));
        }
        if read_more(stream, &mut buf)? == 0 {
            return Err(BridgeError::NotConnected("EOF reading HTTP headers".to_string()));
        }
    };

    let header_str = String::from_utf8_lossy(&buf[..sep]);
    let mut lines = header_str.split("\r\n");
    let status_line = lines.next().unwrap_or("");
    let status = status_line
        .split_whitespace()
        .nth(1)
        .and_then(|s| s.parse::<u16>().ok())
        .ok_or_else(|| BridgeError::Protocol(format!("invalid HTTP status line: {status_line}")))?;

    let mut chunked = false;
    let mut content_length: Option<usize> = None;
    let mut conn_close = false;
    for line in lines {
        if let Some((k, v)) = line.split_once(':') {
            let kl = k.trim();
            let vl = v.trim();
            if kl.eq_ignore_ascii_case("transfer-encoding")
                && vl.to_ascii_lowercase().contains("chunked")
            {
                chunked = true;
            } else if kl.eq_ignore_ascii_case("content-length") {
                if let Ok(n) = vl.parse::<usize>() {
                    content_length = Some(n);
                }
            } else if kl.eq_ignore_ascii_case("connection")
                && vl.to_ascii_lowercase().contains("close")
            {
                conn_close = true;
            }
        }
    }

    let body_start = sep + 4;
    let (body_bytes, can_keep_alive) = if let Some(cl) = content_length {
        if cl > MAX_HTTP_BODY {
            return Err(BridgeError::Protocol("HTTP body exceeds 64 MiB".to_string()));
        }
        let target = body_start + cl;
        if buf.len() < target {
            let have = buf.len();
            buf.resize(target, 0);
            stream.read_exact(&mut buf[have..target]).map_err(map_io_err)?;
        }
        (buf[body_start..target].to_vec(), !conn_close && status != 503)
    } else if chunked {
        let mut out = Vec::new();
        let mut pos = body_start;
        loop {
            let crlf = loop {
                if let Some(rel) = buf[pos..].windows(2).position(|w| w == b"\r\n") {
                    break pos + rel;
                }
                if read_more(stream, &mut buf)? == 0 {
                    return Err(BridgeError::Protocol("malformed chunked response".to_string()));
                }
            };
            let size_line = std::str::from_utf8(&buf[pos..crlf])
                .map_err(|_| BridgeError::Protocol("invalid chunk size utf8".to_string()))?;
            let size_hex = size_line.split(';').next().unwrap_or("").trim();
            let size = usize::from_str_radix(size_hex, 16)
                .map_err(|_| BridgeError::Protocol(format!("invalid chunk size '{size_hex}'")))?;
            pos = crlf + 2;
            if size == 0 {
                // Consume final CRLF (and any optional trailer headers) so socket stays aligned for keep-alive
                loop {
                    if buf.len() >= pos + 2 && &buf[pos..pos + 2] == b"\r\n" {
                        break;
                    }
                    if buf[pos..].windows(4).any(|w| w == b"\r\n\r\n") {
                        break;
                    }
                    if read_more(stream, &mut buf)? == 0 {
                        conn_close = true;
                        break;
                    }
                }
                break;
            }
            if out.len().saturating_add(size) > MAX_HTTP_BODY {
                return Err(BridgeError::Protocol("chunked body exceeds 64 MiB".to_string()));
            }
            let need = pos + size + 2;
            if buf.len() < need {
                let have = buf.len();
                buf.resize(need, 0);
                stream.read_exact(&mut buf[have..need]).map_err(map_io_err)?;
            }
            out.extend_from_slice(&buf[pos..pos + size]);
            pos = need;
        }
        (out, !conn_close && status != 503)
    } else {
        stream.read_to_end(&mut buf).map_err(map_io_err)?;
        (buf[body_start..].to_vec(), false)
    };

    let data = if body_bytes.is_empty() {
        JsonValue::Object(Vec::new())
    } else {
        let s = String::from_utf8_lossy(&body_bytes);
        parse_json(&s).unwrap_or_else(|_| JsonValue::Object(Vec::new()))
    };
    Ok((BridgeResponse { status, data }, can_keep_alive))
}

pub fn http_json_custom(
    port: u16,
    path: &str,
    method: &str,
    extra_headers: &[(&str, &str)],
    body: Option<&str>,
    timeout_ms: u64,
) -> Result<BridgeResponse, BridgeError> {
    let timeout = Duration::from_millis(timeout_ms.max(200));
    let payload = body.map(|b| b.as_bytes());
    let mut req = format!(
        "{method} /{path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: keep-alive\r\n"
    );
    for (k, v) in extra_headers {
        req.push_str(&format!("{k}: {v}\r\n"));
    }
    if let Some(bytes) = payload {
        if !extra_headers
            .iter()
            .any(|(k, _)| k.eq_ignore_ascii_case("content-type"))
        {
            req.push_str("Content-Type: application/json\r\n");
        }
        req.push_str(&format!("Content-Length: {}\r\n", bytes.len()));
    } else if !method.eq_ignore_ascii_case("GET") && !method.eq_ignore_ascii_case("HEAD") {
        req.push_str("Content-Length: 0\r\n");
    }
    req.push_str("\r\n");

    let mut wire = Vec::with_capacity(req.len() + payload.map(|b| b.len()).unwrap_or(0));
    wire.extend_from_slice(req.as_bytes());
    if let Some(bytes) = payload {
        wire.extend_from_slice(bytes);
    }

    for attempt in 0..2 {
        let (mut stream, reused) = if attempt == 0 {
            if let Some(s) = pop_pooled_stream(&HTTP_POOL, port) {
                (s, true)
            } else {
                (connect_loopback_fast(port)?, false)
            }
        } else {
            (connect_loopback_fast(port)?, false)
        };
        let _ = stream.set_nodelay(true);
        let _ = stream.set_read_timeout(Some(timeout));
        let _ = stream.set_write_timeout(Some(timeout));

        let step = (|| -> Result<(BridgeResponse, bool), BridgeError> {
            stream.write_all(&wire).map_err(map_io_err)?;
            let _ = stream.flush();
            read_http_response(&mut stream)
        })();

        match step {
            Ok((resp, keep)) => {
                if resp.status == 503 {
                    drop_http_pool(port);
                } else if keep {
                    push_pooled_stream(&HTTP_POOL, port, stream);
                }
                return Ok(resp);
            }
            Err(err) => {
                if reused && attempt == 0 && !matches!(err, BridgeError::Timeout(_)) {
                    continue;
                }
                if matches!(err, BridgeError::NotConnected(_)) {
                    drop_http_pool(port);
                }
                return Err(err);
            }
        }
    }
    Err(BridgeError::NotConnected("HTTP connection failed".to_string()))
}

fn http_json_once(
    port: u16,
    cmd: &str,
    method: &str,
    token: &str,
    req_id: Option<&str>,
    body: Option<&str>,
    timeout_ms: u64,
) -> Result<BridgeResponse, BridgeError> {
    let mut hdrs: Vec<(&str, &str)> = vec![("X-Bridge-Token", token)];
    if let Some(rid) = req_id {
        hdrs.push(("X-UnityLab-Request", rid));
    }
    http_json_custom(port, cmd, method, &hdrs, body, timeout_ms)
}

fn map_io_err(e: std::io::Error) -> BridgeError {
    use std::io::ErrorKind;
    match e.kind() {
        ErrorKind::TimedOut | ErrorKind::WouldBlock => BridgeError::Timeout(e.to_string()),
        ErrorKind::ConnectionRefused
        | ErrorKind::ConnectionReset
        | ErrorKind::ConnectionAborted
        | ErrorKind::BrokenPipe
        | ErrorKind::UnexpectedEof => BridgeError::NotConnected(e.to_string()),
        _ => BridgeError::NotConnected(e.to_string()),
    }
}

pub fn call_once(
    project: &Path,
    cmd: &str,
    method: &str,
    body: Option<&JsonValue>,
    timeout_ms: u64,
) -> Result<JsonValue, BridgeError> {
    let conn = read_bridge_connection(project)
        .ok_or_else(|| BridgeError::NotConnected("bridge.json or token.txt missing".to_string()))?;
    if conn.process_id > 0 && !pid_alive(conn.process_id) {
        invalidate_bridge_cache(project);
        return Err(BridgeError::NotConnected(format!(
            "Unity Editor (pid {}) is no longer running",
            conn.process_id
        )));
    }
    let is_probe = matches!(cmd, "status" | "peek" | "alive" | "wait" | "playlease");
    let req_id = if is_probe { None } else { Some(random_hex(12)) };
    let body_json = body.map(|b| b.to_compact_string());

    let use_bin = conn.bin_port > 0 && cmd != "wait" && cmd != "__test_pause";
    let res_try = if use_bin {
        let (op, meta_str, b1_str): (u8, Option<String>, Option<&str>) = if cmd == "status" {
            (3, body_json.as_ref().map(|_| "1".to_string()), None)
        } else if cmd == "peek" || cmd == "alive" {
            (5, None, None)
        } else {
            let mut m = JsonValue::Object(vec![("cmd".to_string(), JsonValue::Str(cmd.to_string()))]);
            if let Some(ref rid) = req_id {
                m.set("reqId", JsonValue::Str(rid.clone()));
            }
            (4, Some(m.to_compact_string()), body_json.as_deref())
        };
        match bin_rpc_once(
            conn.bin_port,
            conn.token.as_bytes(),
            op,
            meta_str.as_deref().map(|s| s.as_bytes()),
            b1_str.map(|s| s.as_bytes()),
            timeout_ms,
        ) {
            Ok(r) => {
                // Fallback to HTTP if older bridge doesn't recognize binary op=4/5
                let unknown_op = r.status == 400
                    && (r.data.get_str("message").unwrap_or("").to_ascii_lowercase().contains("unknown binary op")
                        || r.data.get_str("error").unwrap_or("").to_ascii_lowercase().contains("unknown binary op"));
                if unknown_op {
                    let eff_method = if body_json.is_some() { "POST" } else { method };
                    http_json_once(
                        conn.http_port,
                        cmd,
                        eff_method,
                        &conn.token,
                        req_id.as_deref(),
                        body_json.as_deref(),
                        timeout_ms,
                    )
                } else {
                    Ok(r)
                }
            }
            Err(e) => Err(e),
        }
    } else {
        let eff_method = if body_json.is_some() { "POST" } else { method };
        http_json_once(
            conn.http_port,
            cmd,
            eff_method,
            &conn.token,
            req_id.as_deref(),
            body_json.as_deref(),
            timeout_ms,
        )
    };
    let res = match res_try {
        Ok(r) => r,
        Err(e) => {
            if matches!(e, BridgeError::NotConnected(_)) {
                invalidate_bridge_cache(project);
            }
            return Err(e);
        }
    };

    if !(200..300).contains(&res.status) {
        if matches!(res.status, 401 | 423 | 503) {
            invalidate_bridge_cache(project);
        }
        let msg = res
            .data
            .get_str("error")
            .or_else(|| res.data.get_str("message"))
            .map(|s| s.to_string())
            .unwrap_or_else(|| format!("HTTP {}", res.status));
        let paused = res.status == 423
            || res.data.get_str("code") == Some("paused")
            || res.data.get_bool("paused") == Some(true);
        let license_error = res.status == 403
            && (res.data.get_str("code") == Some("license_invalid")
                || msg.to_ascii_lowercase().contains("unitylab license"));
        let reloading = res.status == 503;
        return Err(BridgeError::Http {
            status: res.status,
            message: msg,
            paused,
            license_error,
            reloading,
        });
    }
    Ok(res.data)
}

/// Fast non-throwing Editor status probe (returns Some(status) if Editor answers with codeVersion).
pub fn probe_status(project: &Path, timeout_ms: u64) -> Option<JsonValue> {
    let data = call_once(project, "status", "GET", None, timeout_ms).ok()?;
    if data.get_str("codeVersion").map(|s| !s.is_empty()).unwrap_or(false) {
        Some(data)
    } else {
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::net::TcpListener;
    use std::thread;

    #[test]
    fn ulb1_and_http_roundtrip() {
        // 1. Mock ULB1 TCP server
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        let srv = thread::spawn(move || {
            let (mut sock, _) = listener.accept().unwrap();
            let mut hdr = [0u8; 9];
            sock.read_exact(&mut hdr).unwrap();
            assert_eq!(&hdr[0..4], b"ULB1");
            assert_eq!(hdr[4], 3); // status op
            let tok_len = i32::from_le_bytes([hdr[5], hdr[6], hdr[7], hdr[8]]) as usize;
            let mut tok = vec![0u8; tok_len];
            sock.read_exact(&mut tok).unwrap();
            assert_eq!(&tok, b"secret-tok");
            let mut rest = [0u8; 12]; // 3 zero lengths (meta, b1, b2)
            sock.read_exact(&mut rest).unwrap();

            let resp_body = br#"{"codeVersion":"1.0.3","isPlaying":false,"batchMode":false}"#;
            let mut out = Vec::new();
            out.extend_from_slice(b"ULB1");
            out.extend_from_slice(&200u16.to_le_bytes());
            out.extend_from_slice(&(resp_body.len() as i32).to_le_bytes());
            out.extend_from_slice(resp_body);
            sock.write_all(&out).unwrap();
        });

        let r = bin_rpc_once(port, b"secret-tok", 3, None, None, 2000).unwrap();
        srv.join().unwrap();
        assert_eq!(r.status, 200);
        assert_eq!(r.data.get_str("codeVersion"), Some("1.0.3"));

        // 2. Mock HTTP chunked server
        let h_listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let h_port = h_listener.local_addr().unwrap().port();
        let h_srv = thread::spawn(move || {
            let (mut sock, _) = h_listener.accept().unwrap();
            let mut buf = [0u8; 1024];
            let _ = sock.read(&mut buf);
            let body = r#"{"ok":true,"text":"hello"}"#;
            let resp = format!(
                "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nContent-Type: application/json\r\n\r\n{:x}\r\n{}\r\n0\r\n\r\n",
                body.len(),
                body
            );
            sock.write_all(resp.as_bytes()).unwrap();
            let _ = sock.shutdown(std::net::Shutdown::Write);
        });

        let hr = http_json_once(h_port, "tree", "POST", "tok", Some("r1"), Some("{}"), 2000).unwrap();
        h_srv.join().unwrap();
        assert_eq!(hr.status, 200);
        assert_eq!(hr.data.get_str("text"), Some("hello"));

        // 3. Closed loopback port must fail fast (< 200 ms, NOT 2000 ms Windows default SYN backoff)
        let t0 = std::time::Instant::now();
        let closed = connect_loopback_fast(h_port);
        assert!(closed.is_err());
        assert!(
            t0.elapsed().as_millis() < 200,
            "closed loopback connect took too long: {} ms",
            t0.elapsed().as_millis()
        );
    }

    #[test]
    fn ulb1_and_http_connection_pooling_and_stale_retry() {
        // 1. Persistent ULB1 pool: 2 calls reuse 1 single accepted TCP socket
        let u_listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let u_port = u_listener.local_addr().unwrap().port();
        let u_srv = thread::spawn(move || {
            let (mut sock, _) = u_listener.accept().unwrap();
            for seq in 1..=2 {
                let mut hdr = [0u8; 9];
                sock.read_exact(&mut hdr).unwrap();
                assert_eq!(&hdr[0..4], b"ULB1");
                let tok_len = i32::from_le_bytes([hdr[5], hdr[6], hdr[7], hdr[8]]) as usize;
                let mut tok = vec![0u8; tok_len];
                sock.read_exact(&mut tok).unwrap();
                let mut rest = [0u8; 12];
                sock.read_exact(&mut rest).unwrap();
                let body = format!(r#"{{"ok":true,"seq":{seq}}}"#);
                let mut out = Vec::new();
                out.extend_from_slice(b"ULB1");
                out.extend_from_slice(&200u16.to_le_bytes());
                out.extend_from_slice(&(body.len() as i32).to_le_bytes());
                out.extend_from_slice(body.as_bytes());
                sock.write_all(&out).unwrap();
            }
            // Drop socket so a 3rd call tests stale-socket reconnect on a 2nd accept
            drop(sock);
            let (mut sock2, _) = u_listener.accept().unwrap();
            let mut hdr = [0u8; 9];
            sock2.read_exact(&mut hdr).unwrap();
            let tok_len = i32::from_le_bytes([hdr[5], hdr[6], hdr[7], hdr[8]]) as usize;
            let mut tok = vec![0u8; tok_len];
            sock2.read_exact(&mut tok).unwrap();
            let mut rest = [0u8; 12];
            sock2.read_exact(&mut rest).unwrap();
            let body = br#"{"ok":true,"seq":3}"#;
            let mut out = Vec::new();
            out.extend_from_slice(b"ULB1");
            out.extend_from_slice(&200u16.to_le_bytes());
            out.extend_from_slice(&(body.len() as i32).to_le_bytes());
            out.extend_from_slice(body);
            sock2.write_all(&out).unwrap();
        });

        let r1 = bin_rpc_once(u_port, b"tok", 3, None, None, 2000).unwrap();
        let r2 = bin_rpc_once(u_port, b"tok", 3, None, None, 2000).unwrap();
        // Give server a moment to close socket 1, then verify stale retry succeeds transparently
        thread::sleep(Duration::from_millis(20));
        let r3 = bin_rpc_once(u_port, b"tok", 3, None, None, 2000).unwrap();
        u_srv.join().unwrap();
        drop_bin_pool(u_port);
        assert_eq!(r1.data.get_i64("seq"), Some(1));
        assert_eq!(r2.data.get_i64("seq"), Some(2));
        assert_eq!(r3.data.get_i64("seq"), Some(3));

        // 2. Persistent HTTP/1.1 Keep-Alive pool: 2 requests over 1 single accepted socket
        let h_listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let h_port = h_listener.local_addr().unwrap().port();
        let h_srv = thread::spawn(move || {
            let (mut sock, _) = h_listener.accept().unwrap();
            for seq in 1..=2 {
                let mut req_buf = [0u8; 2048];
                let n = sock.read(&mut req_buf).unwrap();
                assert!(n > 0);
                let body = format!(r#"{{"ok":true,"n":{seq}}}"#);
                let resp = format!(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: keep-alive\r\n\r\n{}",
                    body.len(),
                    body
                );
                sock.write_all(resp.as_bytes()).unwrap();
            }
        });

        let hr1 = http_json_custom(h_port, "ping", "POST", &[], Some("{}"), 2000).unwrap();
        let hr2 = http_json_custom(h_port, "ping", "POST", &[], Some("{}"), 2000).unwrap();
        h_srv.join().unwrap();
        drop_http_pool(h_port);
        assert_eq!(hr1.data.get_i64("n"), Some(1));
        assert_eq!(hr2.data.get_i64("n"), Some(2));
    }
}
