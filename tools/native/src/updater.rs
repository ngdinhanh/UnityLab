// Native Rust signed self-updater (port of tools/updater.mjs & tools/cli/admin-cmd.mjs:cmdUpdate).
// Zero external crates:
//   - Windows WinHTTP (`winhttp.dll`) for TLS 1.2/1.3 HTTPS + system proxy + manual safe redirects
//   - Strict GitHub Releases host allowlist
//   - SHA-256 (`crate::crypto::sha256`) + ECDSA P-256 DER (`crypto::verify_ecdsa_p256_spki_b64`)
//   - Pure-Rust gzip (`crate::zlib::gzip_decompress`) + USTAR tar extractor with path-traversal protection

use std::collections::HashMap;
use std::env;
use std::fs;
use std::path::{Path, PathBuf};
use std::ptr;
use std::time::{SystemTime, UNIX_EPOCH};

use crate::crypto::{base64_decode, sha256, verify_ecdsa_p256_spki_b64};
use crate::json::{parse_json, JsonValue};
use crate::native_cmds::{norm_display, print_json_pretty, resolve_project_fast, NativeOutcome};
use crate::project_ops::{place_copy, write_agent_docs};
use crate::zlib::gzip_decompress;
use crate::{hex_lower, ParsedArgs, UPDATE_PUBKEY_B64};

const UPDATE_REPO: &str = "ngdinhanh/UnityLab";
const UPDATER_FEED_TAG: &str = "updater-feed";
const DOWNLOAD_PAGE: &str = "https://github.com/ngdinhanh/UnityLab/releases";
const MAX_DOWNLOAD_BYTES: usize = 512 * 1024 * 1024;
const DEFAULT_CACHE_TTL_MS: i64 = 6 * 60 * 60 * 1000;
const ALLOWED_HOSTS: [&str; 4] = [
    "github.com",
    "objects.githubusercontent.com",
    "release-assets.githubusercontent.com",
    "api.github.com",
];

// ---------- WinHTTP FFI (winhttp.dll) ----------

const WINHTTP_ACCESS_TYPE_DEFAULT_PROXY: u32 = 0;
const WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY: u32 = 4;
const WINHTTP_FLAG_SECURE: u32 = 0x0080_0000;
const WINHTTP_OPTION_REDIRECT_POLICY: u32 = 88;
const WINHTTP_OPTION_REDIRECT_POLICY_NEVER: u32 = 0;
const WINHTTP_QUERY_STATUS_CODE: u32 = 19;
const WINHTTP_QUERY_LOCATION: u32 = 33;
const WINHTTP_QUERY_FLAG_NUMBER: u32 = 0x2000_0000;
const WINHTTP_ADDREQ_FLAG_ADD: u32 = 0x2000_0000;

#[link(name = "winhttp")]
extern "system" {
    fn WinHttpOpen(
        psz_agent: *const u16,
        dw_access_type: u32,
        psz_proxy: *const u16,
        psz_proxy_bypass: *const u16,
        dw_flags: u32,
    ) -> isize;
    fn WinHttpSetTimeouts(
        h_internet: isize,
        n_resolve_timeout: i32,
        n_connect_timeout: i32,
        n_send_timeout: i32,
        n_receive_timeout: i32,
    ) -> i32;
    fn WinHttpConnect(
        h_session: isize,
        pswz_server_name: *const u16,
        n_server_port: u16,
        dw_reserved: u32,
    ) -> isize;
    fn WinHttpOpenRequest(
        h_connect: isize,
        pwsz_verb: *const u16,
        pwsz_object_name: *const u16,
        pwsz_version: *const u16,
        pwsz_referrer: *const u16,
        ppwsz_accept_types: *const *const u16,
        dw_flags: u32,
    ) -> isize;
    fn WinHttpSetOption(
        h_internet: isize,
        dw_option: u32,
        lp_buffer: *const u8,
        dw_buffer_length: u32,
    ) -> i32;
    fn WinHttpAddRequestHeaders(
        h_request: isize,
        lpsz_headers: *const u16,
        dw_headers_length: u32,
        dw_modifiers: u32,
    ) -> i32;
    fn WinHttpSendRequest(
        h_request: isize,
        lpsz_headers: *const u16,
        dw_headers_length: u32,
        lp_optional: *const u8,
        dw_optional_length: u32,
        dw_total_length: u32,
        dw_context: usize,
    ) -> i32;
    fn WinHttpReceiveResponse(h_request: isize, lp_reserved: *mut u8) -> i32;
    fn WinHttpQueryHeaders(
        h_request: isize,
        dw_info_level: u32,
        pwsz_name: *const u16,
        lp_buffer: *mut u8,
        lpdw_buffer_length: *mut u32,
        lpdw_index: *mut u32,
    ) -> i32;
    fn WinHttpReadData(
        h_request: isize,
        lp_buffer: *mut u8,
        dw_number_of_bytes_to_read: u32,
        lpdw_number_of_bytes_read: *mut u32,
    ) -> i32;
    fn WinHttpCloseHandle(h_internet: isize) -> i32;
}

fn to_wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

#[derive(Clone, Debug)]
struct ParsedUrl {
    scheme: String,
    host: String,
    port: u16,
    path_and_query: String,
}

impl ParsedUrl {
    fn origin(&self) -> String {
        let def_port = if self.scheme == "https" { 443 } else { 80 };
        if self.port == def_port {
            format!("{}://{}", self.scheme, self.host.to_ascii_lowercase())
        } else {
            format!(
                "{}://{}:{}",
                self.scheme,
                self.host.to_ascii_lowercase(),
                self.port
            )
        }
    }
}

fn parse_url(raw: &str) -> Option<ParsedUrl> {
    let s = raw.trim();
    let (scheme, rest) = if let Some(r) = s.strip_prefix("https://") {
        ("https".to_string(), r)
    } else if let Some(r) = s.strip_prefix("http://") {
        ("http".to_string(), r)
    } else {
        return None;
    };
    let (authority, path_and_query) = match rest.find('/') {
        Some(idx) => (&rest[..idx], &rest[idx..]),
        None => (rest, "/"),
    };
    if authority.contains('@') || authority.is_empty() {
        return None;
    }
    let (host, port) = match authority.rfind(':') {
        Some(idx) => {
            let p: u16 = authority[idx + 1..].parse().ok()?;
            (&authority[..idx], p)
        }
        None => (authority, if scheme == "https" { 443 } else { 80 }),
    };
    if host.is_empty() {
        return None;
    }
    Some(ParsedUrl {
        scheme,
        host: host.to_string(),
        port,
        path_and_query: path_and_query.to_string(),
    })
}

fn is_allowed_url(raw: &str, custom_base: Option<&str>) -> bool {
    let Some(u) = parse_url(raw) else {
        return false;
    };
    if let Some(cb) = custom_base {
        if let Some(base) = parse_url(cb) {
            if u.origin() == base.origin() {
                return true;
            }
        }
    }
    u.scheme == "https" && ALLOWED_HOSTS.contains(&u.host.to_ascii_lowercase().as_str())
}

fn resolve_redirect(cur: &ParsedUrl, location: &str) -> Option<String> {
    let loc = location.trim();
    if loc.starts_with("https://") || loc.starts_with("http://") {
        return Some(loc.to_string());
    }
    if loc.starts_with('/') {
        return Some(format!("{}{loc}", cur.origin()));
    }
    Some(format!("{}/{loc}", cur.origin()))
}

fn winhttp_get_once(
    u: &ParsedUrl,
    user_agent: &str,
    accept: Option<&str>,
    timeout_ms: i32,
    max_bytes: usize,
) -> Result<(u32, Option<String>, Vec<u8>), String> {
    let ua_w = to_wide(user_agent);
    let host_w = to_wide(&u.host);
    let verb_w = to_wide("GET");
    let path_w = to_wide(&u.path_and_query);

    unsafe {
        let mut h_sess = WinHttpOpen(
            ua_w.as_ptr(),
            WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
            ptr::null(),
            ptr::null(),
            0,
        );
        if h_sess == 0 {
            h_sess = WinHttpOpen(
                ua_w.as_ptr(),
                WINHTTP_ACCESS_TYPE_DEFAULT_PROXY,
                ptr::null(),
                ptr::null(),
                0,
            );
        }
        if h_sess == 0 {
            return Err("WinHttpOpen failed".into());
        }
        let _ = WinHttpSetTimeouts(h_sess, timeout_ms, timeout_ms, timeout_ms, timeout_ms);
        let h_conn = WinHttpConnect(h_sess, host_w.as_ptr(), u.port, 0);
        if h_conn == 0 {
            WinHttpCloseHandle(h_sess);
            return Err(format!("WinHttpConnect failed for {}", u.host));
        }
        let flags = if u.scheme == "https" { WINHTTP_FLAG_SECURE } else { 0 };
        let h_req = WinHttpOpenRequest(
            h_conn,
            verb_w.as_ptr(),
            path_w.as_ptr(),
            ptr::null(),
            ptr::null(),
            ptr::null(),
            flags,
        );
        if h_req == 0 {
            WinHttpCloseHandle(h_conn);
            WinHttpCloseHandle(h_sess);
            return Err("WinHttpOpenRequest failed".into());
        }
        let policy = WINHTTP_OPTION_REDIRECT_POLICY_NEVER;
        let _ = WinHttpSetOption(
            h_req,
            WINHTTP_OPTION_REDIRECT_POLICY,
            &policy as *const u32 as *const u8,
            4,
        );
        if let Some(acc) = accept {
            let hdr_w = to_wide(&format!("Accept: {acc}\r\n"));
            let _ = WinHttpAddRequestHeaders(
                h_req,
                hdr_w.as_ptr(),
                u32::MAX,
                WINHTTP_ADDREQ_FLAG_ADD,
            );
        }
        if WinHttpSendRequest(h_req, ptr::null(), 0, ptr::null(), 0, 0, 0) == 0
            || WinHttpReceiveResponse(h_req, ptr::null_mut()) == 0
        {
            WinHttpCloseHandle(h_req);
            WinHttpCloseHandle(h_conn);
            WinHttpCloseHandle(h_sess);
            return Err(format!("HTTP request failed for {}", u.host));
        }

        let mut status: u32 = 0;
        let mut status_len: u32 = 4;
        let _ = WinHttpQueryHeaders(
            h_req,
            WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
            ptr::null(),
            &mut status as *mut u32 as *mut u8,
            &mut status_len,
            ptr::null_mut(),
        );

        let mut location: Option<String> = None;
        if (300..400).contains(&status) {
            let mut loc_buf = vec![0u16; 2048];
            let mut loc_bytes = (loc_buf.len() * 2) as u32;
            if WinHttpQueryHeaders(
                h_req,
                WINHTTP_QUERY_LOCATION,
                ptr::null(),
                loc_buf.as_mut_ptr() as *mut u8,
                &mut loc_bytes,
                ptr::null_mut(),
            ) != 0
            {
                let n = (loc_bytes as usize) / 2;
                let end = loc_buf[..n].iter().position(|&c| c == 0).unwrap_or(n);
                location = Some(String::from_utf16_lossy(&loc_buf[..end]));
            }
            WinHttpCloseHandle(h_req);
            WinHttpCloseHandle(h_conn);
            WinHttpCloseHandle(h_sess);
            return Ok((status, location, Vec::new()));
        }

        let mut body = Vec::new();
        let mut chunk = [0u8; 32768];
        loop {
            let mut read: u32 = 0;
            if WinHttpReadData(h_req, chunk.as_mut_ptr(), chunk.len() as u32, &mut read) == 0 {
                WinHttpCloseHandle(h_req);
                WinHttpCloseHandle(h_conn);
                WinHttpCloseHandle(h_sess);
                return Err("WinHttpReadData failed".into());
            }
            if read == 0 {
                break;
            }
            if body.len() + (read as usize) > max_bytes {
                WinHttpCloseHandle(h_req);
                WinHttpCloseHandle(h_conn);
                WinHttpCloseHandle(h_sess);
                return Err("Update package exceeds maximum allowed size".into());
            }
            body.extend_from_slice(&chunk[..read as usize]);
        }

        WinHttpCloseHandle(h_req);
        WinHttpCloseHandle(h_conn);
        WinHttpCloseHandle(h_sess);
        Ok((status, None, body))
    }
}

fn fetch_safe_redirects(
    url_str: &str,
    user_agent: &str,
    accept: Option<&str>,
    custom_base: Option<&str>,
    timeout_ms: i32,
    max_bytes: usize,
) -> Result<(u32, String, Vec<u8>), String> {
    let mut cur_url = url_str.to_string();
    for _ in 0..=8 {
        if !is_allowed_url(&cur_url, custom_base) {
            return Err(format!("Redirected or targeted untrusted host: {cur_url}"));
        }
        let u = parse_url(&cur_url).ok_or_else(|| format!("Invalid URL: {cur_url}"))?;
        let (status, loc, body) = winhttp_get_once(&u, user_agent, accept, timeout_ms, max_bytes)?;
        if (300..400).contains(&status) {
            let next_raw = loc.ok_or_else(|| format!("HTTP {status} redirect missing Location header"))?;
            let next_url = resolve_redirect(&u, &next_raw)
                .ok_or_else(|| format!("Invalid redirect URL: {next_raw}"))?;
            if !is_allowed_url(&next_url, custom_base) {
                return Err(format!("Update redirected to untrusted host: {next_url}"));
            }
            cur_url = next_url;
            continue;
        }
        return Ok((status, cur_url, body));
    }
    Err("Update server exceeded maximum HTTP redirect hops".into())
}

// ---------- Semver & Canonical JSON ----------

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Semver {
    pub maj: u64,
    pub min: u64,
    pub pat: u64,
    pub pre: String,
}

pub fn parse_semver(raw: &str) -> Option<Semver> {
    let mut s = raw.trim();
    if let Some(r) = s.strip_prefix('v').or_else(|| s.strip_prefix('V')) {
        s = r;
    }
    if s.len() > 10 && s[s.len() - 10..].eq_ignore_ascii_case("-protected") {
        s = &s[..s.len() - 10];
    }
    let (core, pre) = match s.find('-') {
        Some(idx) => (&s[..idx], &s[idx + 1..]),
        None => (s, ""),
    };
    if !pre.is_empty()
        && (pre.contains("..")
            || pre.starts_with('.')
            || pre.ends_with('.')
            || !pre
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || b == b'.' || b == b'-'))
    {
        return None;
    }
    let parts: Vec<&str> = core.split('.').collect();
    if parts.len() < 2 || parts.len() > 3 {
        return None;
    }
    let maj = parts[0].parse::<u64>().ok()?;
    let min = parts[1].parse::<u64>().ok()?;
    let pat = if parts.len() == 3 {
        parts[2].parse::<u64>().ok()?
    } else {
        0
    };
    Some(Semver {
        maj,
        min,
        pat,
        pre: pre.to_string(),
    })
}

pub fn compare_semver(a: &str, b: &str) -> i32 {
    let (Some(pa), Some(pb)) = (parse_semver(a), parse_semver(b)) else {
        return 0;
    };
    if pa.maj != pb.maj {
        return if pa.maj < pb.maj { -1 } else { 1 };
    }
    if pa.min != pb.min {
        return if pa.min < pb.min { -1 } else { 1 };
    }
    if pa.pat != pb.pat {
        return if pa.pat < pb.pat { -1 } else { 1 };
    }
    if pa.pre == pb.pre {
        return 0;
    }
    if pa.pre.is_empty() {
        return 1;
    }
    if pb.pre.is_empty() {
        return -1;
    }
    if pa.pre < pb.pre { -1 } else { 1 }
}

pub fn canonical_json(v: &JsonValue) -> String {
    match v {
        JsonValue::Array(arr) => {
            let items: Vec<String> = arr.iter().map(canonical_json).collect();
            format!("[{}]", items.join(","))
        }
        JsonValue::Object(entries) => {
            let mut sorted: Vec<(&String, &JsonValue)> = entries.iter().map(|(k, v)| (k, v)).collect();
            sorted.sort_by(|a, b| a.0.cmp(b.0));
            let parts: Vec<String> = sorted
                .into_iter()
                .map(|(k, val)| format!("{}:{}", JsonValue::Str(k.clone()).to_compact_string(), canonical_json(val)))
                .collect();
            format!("{{{}}}", parts.join(","))
        }
        _ => v.to_compact_string(),
    }
}

fn verify_manifest_signature(
    manifest: &JsonValue,
    pubkey_b64: &str,
    channel: Option<&str>,
) -> bool {
    let Some(sig_b64) = manifest.get_str("manifestSignature") else {
        return false;
    };
    let Some(sig_bytes) = base64_decode(sig_b64.trim()) else {
        return false;
    };
    if !(40..=200).contains(&sig_bytes.len()) {
        return false;
    }
    let mut copy = manifest.clone();
    copy.remove("manifestSignature");
    let canon = canonical_json(&copy);
    if !verify_ecdsa_p256_spki_b64(canon.as_bytes(), &sig_bytes, pubkey_b64) {
        return false;
    }
    let Some(ver) = manifest.get_str("version") else {
        return false;
    };
    if parse_semver(ver).is_none() {
        return false;
    }
    if let Some(ch) = channel {
        if let Some(mch) = manifest.get_str("channel") {
            if mch != ch {
                return false;
            }
        }
        if manifest.get("channels").and_then(|c| c.get(ch)).is_none() {
            return false;
        }
    }
    true
}

// ---------- Pure-Rust USTAR Tar.gz Reader ----------

pub struct TarEntry {
    pub name: String,
    pub type_flag: u8,
    pub data: Vec<u8>,
}

pub fn read_tar_gz_entries(gz_buf: &[u8]) -> Result<Vec<TarEntry>, String> {
    let raw = gzip_decompress(gz_buf, MAX_DOWNLOAD_BYTES)?;
    let mut out = Vec::new();
    let mut pos = 0usize;
    while pos + 512 <= raw.len() {
        let hdr = &raw[pos..pos + 512];
        pos += 512;
        if hdr.iter().all(|&b| b == 0) {
            break;
        }
        let nul_str = |b: &[u8]| -> String {
            let end = b.iter().position(|&c| c == 0).unwrap_or(b.len());
            String::from_utf8_lossy(&b[..end]).into_owned()
        };
        let base_name = nul_str(&hdr[0..100]);
        let prefix = nul_str(&hdr[345..500]);
        let name = if prefix.is_empty() {
            base_name
        } else {
            format!("{prefix}/{base_name}")
        };
        if name.is_empty() {
            return Err("Malformed tar header: empty entry name".into());
        }
        let size_s = nul_str(&hdr[124..136]);
        let size_trim = size_s.trim();
        let size = if size_trim.is_empty() {
            0usize
        } else {
            usize::from_str_radix(size_trim, 8)
                .map_err(|_| format!("Malformed tar octal size \"{size_trim}\""))?
        };
        if size > MAX_DOWNLOAD_BYTES || pos + size > raw.len() {
            return Err(format!("Malformed tar entry size ({size}) for {name}"));
        }
        let type_flag = if hdr[156] == 0 { b'0' } else { hdr[156] };
        let data = raw[pos..pos + size].to_vec();
        let padded = ((size + 511) / 512) * 512;
        pos = pos.saturating_add(padded);
        out.push(TarEntry {
            name,
            type_flag,
            data,
        });
    }
    Ok(out)
}

fn sanitize_rel_tar_path(raw: &str) -> Option<PathBuf> {
    let norm = raw.replace('\\', "/");
    let trimmed = norm.trim_start_matches('/');
    if trimmed.is_empty() || trimmed.contains('\0') {
        return None;
    }
    if trimmed.len() >= 2 && trimmed.as_bytes()[1] == b':' {
        return None;
    }
    let mut parts = Vec::new();
    for seg in trimmed.split('/') {
        if seg.is_empty() || seg == "." {
            continue;
        }
        if seg == ".." {
            return None;
        }
        parts.push(seg);
    }
    if parts.is_empty() {
        return None;
    }
    let mut pb = PathBuf::new();
    for p in parts {
        pb.push(p);
    }
    Some(pb)
}

fn extract_tar_gz_safe(gz_buf: &[u8], dest_dir: &Path) -> Result<usize, String> {
    fs::create_dir_all(dest_dir).map_err(|e| format!("mkdir failed: {e}"))?;
    let mut count = 0usize;
    for e in read_tar_gz_entries(gz_buf)? {
        if e.type_flag != b'0' && e.type_flag != 0 {
            continue;
        }
        let Some(rel) = sanitize_rel_tar_path(&e.name) else {
            continue;
        };
        let full = dest_dir.join(&rel);
        if let Some(p) = full.parent() {
            let _ = fs::create_dir_all(p);
        }
        fs::write(&full, &e.data).map_err(|err| format!("write {} failed: {err}", full.display()))?;
        count += 1;
    }
    Ok(count)
}

fn current_installed_version(home: &Path, root: &Path) -> String {
    for p in [
        home.join("version.txt"),
        root.join("version.txt"),
    ] {
        if let Ok(raw) = fs::read_to_string(&p) {
            let t = raw.trim();
            if !t.is_empty() {
                return t.to_string();
            }
        }
    }
    if let Ok(raw) = fs::read_to_string(root.join("unity-package").join("package.json")) {
        if let Ok(v) = parse_json(&raw) {
            if let Some(ver) = v.get_str("version") {
                return ver.to_string();
            }
        }
    }
    "0.0.0".to_string()
}

fn is_repo_install(root: &Path) -> bool {
    root.join("unity-package")
        .join("Editor")
        .join("UnityLabVersion.cs")
        .is_file()
        && root.join("tools").join("unitylab.mjs").is_file()
}

pub fn check_for_update(
    home: &Path,
    cur_ver: &str,
    channel: &str,
    force: bool,
    manifest_url: Option<&str>,
) -> JsonValue {
    if !force && env::var("UNITYLAB_NO_UPDATE_CHECK").ok().as_deref() == Some("1") {
        return JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("current", JsonValue::Str(cur_ver.to_string())),
            ("hasUpdate", JsonValue::Bool(false)),
            ("skipped", JsonValue::Bool(true)),
            ("reason", JsonValue::Str("disabled by UNITYLAB_NO_UPDATE_CHECK".into())),
        ]);
    }
    let env_url = env::var("UNITYLAB_UPDATE_URL").ok().filter(|s| !s.trim().is_empty());
    let custom_url = manifest_url.or(env_url.as_deref());
    let default_url = format!(
        "https://github.com/{UPDATE_REPO}/releases/download/{UPDATER_FEED_TAG}/manifest.json"
    );
    let target_url = custom_url.unwrap_or(&default_url);

    let cache_file = home.join("state").join("update-check.json");
    let now_ms = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0);
    if !force && custom_url.is_none() {
        if let Ok(raw) = fs::read_to_string(&cache_file) {
            if let Ok(cached) = parse_json(&raw) {
                let checked_at = cached.get_i64("checkedAt").unwrap_or(0);
                if (now_ms - checked_at) < DEFAULT_CACHE_TTL_MS
                    && cached.get_str("current") == Some(cur_ver)
                    && cached.get_str("channel") == Some(channel)
                {
                    if let Some(mut res) = cached.get("result").cloned() {
                        res.set("cached", JsonValue::Bool(true));
                        return res;
                    }
                }
            }
        }
    }

    let ua = format!("UnityLab/{cur_ver}");
    let (status, _final_url, body) = match fetch_safe_redirects(
        target_url,
        &ua,
        Some("application/json"),
        custom_url,
        15_000,
        2 * 1024 * 1024,
    ) {
        Ok(v) => v,
        Err(e) => {
            return JsonValue::obj(vec![
                ("ok", JsonValue::Bool(false)),
                ("current", JsonValue::Str(cur_ver.to_string())),
                ("hasUpdate", JsonValue::Bool(false)),
                ("error", JsonValue::Str(e)),
            ]);
        }
    };
    if !(200..300).contains(&status) {
        return JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("current", JsonValue::Str(cur_ver.to_string())),
            ("hasUpdate", JsonValue::Bool(false)),
            ("error", JsonValue::Str(format!("Update server returned HTTP {status}"))),
        ]);
    }
    let Ok(manifest_str) = std::str::from_utf8(&body) else {
        return JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("current", JsonValue::Str(cur_ver.to_string())),
            ("hasUpdate", JsonValue::Bool(false)),
            ("error", JsonValue::Str("Update manifest is not valid UTF-8".into())),
        ]);
    };
    let Ok(manifest) = parse_json(manifest_str) else {
        return JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("current", JsonValue::Str(cur_ver.to_string())),
            ("hasUpdate", JsonValue::Bool(false)),
            ("error", JsonValue::Str("Update manifest is not valid JSON".into())),
        ]);
    };
    if !verify_manifest_signature(&manifest, UPDATE_PUBKEY_B64, Some(channel)) {
        return JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("current", JsonValue::Str(cur_ver.to_string())),
            ("hasUpdate", JsonValue::Bool(false)),
            (
                "error",
                JsonValue::Str("Update manifest ECDSA signature verification failed".into()),
            ),
        ]);
    }

    let latest = manifest.get_str("version").unwrap_or("").trim().to_string();
    let page_url = manifest
        .get_str("pageUrl")
        .filter(|u| u.starts_with(DOWNLOAD_PAGE) || is_allowed_url(u, custom_url))
        .unwrap_or(DOWNLOAD_PAGE)
        .to_string();

    if compare_semver(&latest, cur_ver) <= 0 {
        let res = JsonValue::obj(vec![
            ("ok", JsonValue::Bool(true)),
            ("current", JsonValue::Str(cur_ver.to_string())),
            ("latest", JsonValue::Str(latest)),
            ("channel", JsonValue::Str(channel.to_string())),
            ("hasUpdate", JsonValue::Bool(false)),
            ("pageUrl", JsonValue::Str(page_url)),
        ]);
        let _ = fs::create_dir_all(cache_file.parent().unwrap_or(home));
        let _ = fs::write(
            &cache_file,
            JsonValue::obj(vec![
                ("checkedAt", JsonValue::Int(now_ms)),
                ("current", JsonValue::Str(cur_ver.to_string())),
                ("channel", JsonValue::Str(channel.to_string())),
                ("result", res.clone()),
            ])
            .to_compact_string(),
        );
        return res;
    }

    let manual_required = manifest
        .get_str("minUpdaterVersion")
        .map(|mu| compare_semver(cur_ver, mu) < 0)
        .unwrap_or(false);
    let Some(ch_obj) = manifest.get("channels").and_then(|c| {
        c.get(channel)
            .or_else(|| c.get("release"))
            .or_else(|| c.get("protected"))
    }) else {
        return JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("current", JsonValue::Str(cur_ver.to_string())),
            ("latest", JsonValue::Str(latest.clone())),
            ("hasUpdate", JsonValue::Bool(false)),
            (
                "error",
                JsonValue::Str(format!("Release {latest} has no \"{channel}\" channel")),
            ),
        ]);
    };
    let (kind, chosen) = if let Some(u) = ch_obj.get("update") {
        ("update", u)
    } else if let Some(f) = ch_obj.get("full") {
        ("full", f)
    } else {
        return JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("current", JsonValue::Str(cur_ver.to_string())),
            ("latest", JsonValue::Str(latest.clone())),
            ("hasUpdate", JsonValue::Bool(false)),
            (
                "error",
                JsonValue::Str(format!("Release {latest} is missing signed asset metadata")),
            ),
        ]);
    };
    let (Some(url), Some(sha), Some(sig)) = (
        chosen.get_str("url"),
        chosen.get_str("sha256"),
        chosen.get_str("signature"),
    ) else {
        return JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("current", JsonValue::Str(cur_ver.to_string())),
            ("latest", JsonValue::Str(latest.clone())),
            ("hasUpdate", JsonValue::Bool(false)),
            (
                "error",
                JsonValue::Str(format!("Release {latest} is missing signed asset metadata")),
            ),
        ]);
    };
    if !is_allowed_url(url, custom_url) {
        return JsonValue::obj(vec![
            ("ok", JsonValue::Bool(false)),
            ("current", JsonValue::Str(cur_ver.to_string())),
            ("latest", JsonValue::Str(latest)),
            ("hasUpdate", JsonValue::Bool(false)),
            ("error", JsonValue::Str("Asset URL is not on an allowed host".into())),
        ]);
    }
    let asset_name = chosen
        .get_str("asset")
        .map(|s| s.to_string())
        .unwrap_or_else(|| url.rsplit('/').next().unwrap_or("update.tar.gz").to_string());
    let res = JsonValue::obj(vec![
        ("ok", JsonValue::Bool(true)),
        ("current", JsonValue::Str(cur_ver.to_string())),
        ("latest", JsonValue::Str(latest)),
        ("channel", JsonValue::Str(channel.to_string())),
        ("hasUpdate", JsonValue::Bool(true)),
        ("manualRequired", JsonValue::Bool(manual_required)),
        ("kind", JsonValue::Str(kind.to_string())),
        (
            "asset",
            JsonValue::obj(vec![
                ("name", JsonValue::Str(asset_name)),
                ("url", JsonValue::Str(url.to_string())),
                ("sha256", JsonValue::Str(sha.to_string())),
                ("size", JsonValue::Int(chosen.get_i64("size").unwrap_or(0))),
                ("signature", JsonValue::Str(sig.to_string())),
            ]),
        ),
        (
            "notes",
            manifest
                .get("notes")
                .cloned()
                .unwrap_or_else(|| JsonValue::Array(Vec::new())),
        ),
        ("pageUrl", JsonValue::Str(page_url)),
    ]);
    let _ = fs::create_dir_all(cache_file.parent().unwrap_or(home));
    let _ = fs::write(
        &cache_file,
        JsonValue::obj(vec![
            ("checkedAt", JsonValue::Int(now_ms)),
            ("current", JsonValue::Str(cur_ver.to_string())),
            ("channel", JsonValue::Str(channel.to_string())),
            ("result", res.clone()),
        ])
        .to_compact_string(),
    );
    res
}

fn download_and_verify(info: &JsonValue, custom_base: Option<&str>) -> Result<(PathBuf, String, Vec<u8>), String> {
    let asset = info
        .get("asset")
        .ok_or_else(|| "No update asset metadata".to_string())?;
    let url = asset.get_str("url").ok_or_else(|| "Missing asset URL".to_string())?;
    let expected_sha = asset.get_str("sha256").unwrap_or("");
    let sig_b64 = asset.get_str("signature").unwrap_or("");
    let sig_bytes = base64_decode(sig_b64.trim()).ok_or_else(|| "Invalid ECDSA signature".to_string())?;
    let cur = info.get_str("current").unwrap_or("0.0.0");
    let latest = info.get_str("latest").unwrap_or("0.0.0");
    if parse_semver(latest).is_none() {
        return Err(format!("Invalid version directory name: {latest}"));
    }

    let ver_dir = env::temp_dir().join("UnityLab-update").join(latest);
    fs::create_dir_all(&ver_dir).map_err(|e| format!("mkdir failed: {e}"))?;
    let safe_name: String = asset
        .get_str("name")
        .unwrap_or("update.tar.gz")
        .chars()
        .map(|c| {
            if c.is_ascii_alphanumeric() || matches!(c, '.' | '_' | '-') {
                c
            } else {
                '_'
            }
        })
        .collect();
    let final_path = ver_dir.join(&safe_name);

    let (status, _final_url, bytes) = fetch_safe_redirects(
        url,
        &format!("UnityLab/{cur}"),
        None,
        custom_base,
        300_000,
        MAX_DOWNLOAD_BYTES,
    )?;
    if !(200..300).contains(&status) {
        return Err(format!("Download failed (HTTP {status})"));
    }
    let actual_sha = hex_lower(&sha256(&bytes));
    if !expected_sha.is_empty() && !actual_sha.eq_ignore_ascii_case(expected_sha) {
        return Err("SHA-256 mismatch; downloaded file discarded".into());
    }
    if !verify_ecdsa_p256_spki_b64(&bytes, &sig_bytes, UPDATE_PUBKEY_B64) {
        return Err("ECDSA P-256 signature verification failed; downloaded file discarded".into());
    }
    fs::write(&final_path, &bytes).map_err(|e| format!("save update failed: {e}"))?;
    Ok((final_path, actual_sha, bytes))
}

fn copy_update_tree(src: &Path, dst: &Path) -> Result<usize, String> {
    fs::create_dir_all(dst).map_err(|e| format!("mkdir {} failed: {e}", dst.display()))?;
    let mut updated = 0usize;
    let entries = fs::read_dir(src).map_err(|e| format!("readdir {} failed: {e}", src.display()))?;
    for e in entries.flatten() {
        let name = e.file_name();
        let sp = e.path();
        let dp = dst.join(&name);
        if e.file_type().map(|t| t.is_dir()).unwrap_or(false) {
            updated += copy_update_tree(&sp, &dp)?;
        } else if e.file_type().map(|t| t.is_file()).unwrap_or(false) {
            // On Windows a running .exe can be renamed out of the way before writing the new one!
            if dp.is_file() && fs::copy(&sp, &dp).is_err() {
                let old = PathBuf::from(format!("{}.old", dp.to_string_lossy()));
                let _ = fs::remove_file(&old);
                if fs::rename(&dp, &old).is_ok() {
                    fs::copy(&sp, &dp).map_err(|err| format!("replace {} failed: {err}", dp.display()))?;
                } else {
                    return Err(format!("could not update locked file {}", dp.display()));
                }
            } else {
                fs::copy(&sp, &dp).map_err(|err| format!("copy {} failed: {err}", dp.display()))?;
            }
            updated += 1;
        }
    }
    Ok(updated)
}

fn apply_staged_update(
    bytes: &[u8],
    version: &str,
    home: &Path,
    target_project: Option<&Path>,
) -> Result<JsonValue, String> {
    let stage = env::temp_dir()
        .join("UnityLab-update")
        .join(format!("staged-{}", crate::bridge::random_hex(4)));
    fs::create_dir_all(&stage).map_err(|e| format!("mkdir stage failed: {e}"))?;

    // Handle either direct tools.tar.gz or outer .unitypackage containing GUID/pathname + GUID/asset
    let entries = read_tar_gz_entries(bytes)?;
    let is_unitypackage = entries.iter().any(|e| {
        let p: Vec<&str> = e.name.split('/').collect();
        p.len() == 2 && p[0].len() == 32 && (p[1] == "pathname" || p[1] == "asset")
    });

    if is_unitypackage {
        let mut by_guid: HashMap<String, (Option<String>, Option<Vec<u8>>)> = HashMap::new();
        for e in entries {
            let parts: Vec<&str> = e.name.split('/').collect();
            if parts.len() == 2 && parts[0].len() == 32 {
                let rec = by_guid.entry(parts[0].to_string()).or_insert((None, None));
                if parts[1] == "pathname" {
                    let s = String::from_utf8_lossy(&e.data);
                    rec.0 = s.lines().next().map(|l| l.trim().to_string());
                } else if parts[1] == "asset" {
                    rec.1 = Some(e.data);
                }
            }
        }
        for (_g, (p_opt, d_opt)) in by_guid {
            let (Some(pathname), Some(data)) = (p_opt, d_opt) else {
                continue;
            };
            if pathname.ends_with("UnityLab-tools.tar.gz") || pathname.ends_with("UnityLab-node.tar.gz") {
                let _ = extract_tar_gz_safe(&data, &stage)?;
            } else if let Some(rel) = pathname.strip_prefix("Assets/UnityLab/") {
                if let Some(clean) = sanitize_rel_tar_path(rel) {
                    let out_p = stage.join("bridge").join(clean);
                    if let Some(par) = out_p.parent() {
                        let _ = fs::create_dir_all(par);
                    }
                    let _ = fs::write(&out_p, &data);
                }
            }
        }
    } else {
        let _ = extract_tar_gz_safe(bytes, &stage)?;
    }

    let home_updated = copy_update_tree(&stage, home)?;
    let _ = fs::write(home.join("version.txt"), format!("{version}\n"));

    let mut proj_results = Vec::new();
    let bridge_src = home.join("bridge");
    if bridge_src.is_dir() {
        let mut projects: Vec<PathBuf> = Vec::new();
        if let Some(tp) = target_project {
            projects.push(tp.to_path_buf());
        } else if let Ok(raw) = fs::read_to_string(home.join("state").join("installs.json")) {
            if let Ok(v) = parse_json(&raw) {
                if let Some(o) = v.as_object() {
                    for (k, _) in o {
                        let p = PathBuf::from(k);
                        if p.is_dir() {
                            projects.push(p);
                        }
                    }
                }
            }
        }
        for proj in projects {
            if place_copy(&proj, &bridge_src).is_ok() {
                let _ = write_agent_docs(&proj, home, true);
                proj_results.push(JsonValue::obj(vec![
                    ("project", JsonValue::Str(norm_display(&proj))),
                    ("updated", JsonValue::Int(1)),
                    ("pruned", JsonValue::Int(0)),
                ]));
            }
        }
    }
    let _ = fs::remove_dir_all(&stage);

    Ok(JsonValue::obj(vec![
        ("ok", JsonValue::Bool(true)),
        ("version", JsonValue::Str(version.to_string())),
        ("homeUpdatedFiles", JsonValue::Int(home_updated as i64)),
        ("homePrunedFiles", JsonValue::Int(0)),
        ("projects", JsonValue::Array(proj_results)),
    ]))
}

pub fn cmd_update(parsed: &ParsedArgs, cwd: &Path, root: &Path, home: &Path) -> NativeOutcome {
    let repo = is_repo_install(root);
    let target_home = if repo { home } else { root };
    let as_json = parsed.has_bool("raw") || parsed.has_bool("json");
    let check_only = parsed.has_bool("check");
    let download_only = parsed.has_bool("download");
    let force = parsed.has_bool("force");
    let channel = parsed.get_str("channel").unwrap_or("release");

    if repo && !check_only && !download_only && !force {
        let msg = "This UnityLab runs from a development git repo; use git pull instead of self-update (or pass --check / --force).";
        if as_json {
            print_json_pretty(&JsonValue::obj(vec![
                ("ok", JsonValue::Bool(false)),
                ("error", JsonValue::Str(msg.into())),
            ]));
        } else {
            println!("· {msg}");
        }
        return NativeOutcome::Handled(0);
    }

    let cur_ver = current_installed_version(target_home, root);
    let custom_url = parsed.get_str("url");
    let info = check_for_update(target_home, &cur_ver, channel, force || !check_only, custom_url);
    if info.get_bool("ok") != Some(true) {
        if as_json {
            print_json_pretty(&info);
        } else {
            eprintln!(
                "✘ Update check failed: {}",
                info.get_str("error").unwrap_or("unknown")
            );
        }
        return NativeOutcome::Handled(1);
    }
    if info.get_bool("hasUpdate") != Some(true) {
        if as_json {
            print_json_pretty(&info);
        } else {
            let latest_note = info
                .get_str("latest")
                .map(|l| format!(", latest v{l}"))
                .unwrap_or_default();
            println!(
                "✔ UnityLab is up to date (v{}{latest_note})",
                info.get_str("current").unwrap_or(&cur_ver)
            );
        }
        return NativeOutcome::Handled(0);
    }
    if check_only {
        if as_json {
            print_json_pretty(&info);
        } else {
            let sz_mb = (info
                .get("asset")
                .and_then(|a| a.get_i64("size"))
                .unwrap_or(0) as f64)
                / 1_048_576.0;
            println!(
                "⬆ Update available: v{} → v{} ({sz_mb:.1} MB, {})",
                info.get_str("current").unwrap_or(&cur_ver),
                info.get_str("latest").unwrap_or("?"),
                info.get_str("kind").unwrap_or("update")
            );
            if let Some(notes) = info.get("notes").and_then(|v| v.as_array()) {
                for n in notes {
                    if let Some(s) = n.as_str() {
                        println!("  - {s}");
                    }
                }
            }
            if info.get_bool("manualRequired") == Some(true) {
                println!(
                    "  Manual install required: {}",
                    info.get_str("pageUrl").unwrap_or(DOWNLOAD_PAGE)
                );
            } else {
                println!("  Run: unitylab update");
            }
        }
        return NativeOutcome::Handled(0);
    }
    if info.get_bool("manualRequired") == Some(true) {
        let latest = info.get_str("latest").unwrap_or("?");
        let page = info.get_str("pageUrl").unwrap_or(DOWNLOAD_PAGE);
        let msg = format!("UnityLab v{latest} requires a manual reinstall from {page}");
        if as_json {
            print_json_pretty(&JsonValue::obj(vec![
                ("ok", JsonValue::Bool(false)),
                ("manualRequired", JsonValue::Bool(true)),
                ("pageUrl", JsonValue::Str(page.to_string())),
                ("latest", JsonValue::Str(latest.to_string())),
                ("error", JsonValue::Str(msg)),
            ]));
        } else {
            eprintln!("✘ {msg}");
        }
        return NativeOutcome::Handled(1);
    }

    let env_url = env::var("UNITYLAB_UPDATE_URL").ok().filter(|s| !s.trim().is_empty());
    let custom_base = custom_url.or(env_url.as_deref());
    let latest = info.get_str("latest").unwrap_or("0.0.0").to_string();
    if !as_json {
        let sz_mb = (info
            .get("asset")
            .and_then(|a| a.get_i64("size"))
            .unwrap_or(0) as f64)
            / 1_048_576.0;
        println!("Downloading UnityLab v{latest} ({sz_mb:.1} MB)…");
    }
    let (file_path, actual_sha, bytes) = match download_and_verify(&info, custom_base) {
        Ok(v) => v,
        Err(e) => {
            if as_json {
                print_json_pretty(&JsonValue::obj(vec![
                    ("ok", JsonValue::Bool(false)),
                    ("error", JsonValue::Str(e)),
                ]));
            } else {
                eprintln!("✘ {e}");
            }
            return NativeOutcome::Handled(1);
        }
    };
    if download_only {
        if as_json {
            print_json_pretty(&JsonValue::obj(vec![
                ("ok", JsonValue::Bool(true)),
                ("current", JsonValue::Str(cur_ver)),
                ("latest", JsonValue::Str(latest)),
                ("downloaded", JsonValue::Str(norm_display(&file_path))),
                ("sha256", JsonValue::Str(actual_sha)),
            ]));
        } else {
            println!("✔ Downloaded and verified v{latest} ({})", norm_display(&file_path));
        }
        return NativeOutcome::Handled(0);
    }

    if !as_json {
        println!("Applying UnityLab v{latest}…");
    }
    let proj = resolve_project_fast(parsed, cwd);
    match apply_staged_update(&bytes, &latest, target_home, proj.as_deref()) {
        Ok(applied) => {
            if as_json {
                print_json_pretty(&applied);
            } else {
                println!(
                    "✔ Updated UnityLab to v{} ({} updated, {} removed)",
                    applied.get_str("version").unwrap_or(&latest),
                    applied.get_i64("homeUpdatedFiles").unwrap_or(0),
                    applied.get_i64("homePrunedFiles").unwrap_or(0)
                );
            }
            NativeOutcome::Handled(0)
        }
        Err(e) => {
            if as_json {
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
    fn semver_canonical_json_and_allowlist_work() {
        assert_eq!(compare_semver("1.0.4", "1.0.3"), 1);
        assert_eq!(compare_semver("1.0.3", "1.0.3-dev"), 1);
        assert_eq!(compare_semver("1.0.3-protected", "1.0.3"), 0);
        assert!(is_allowed_url(
            "https://github.com/ngdinhanh/UnityLab/releases/download/v1.2.0/manifest.json",
            None
        ));
        assert!(!is_allowed_url("https://evil.example.com/manifest.json", None));
        assert!(!is_allowed_url("http://github.com/manifest.json", None));
        let j = JsonValue::obj(vec![
            ("z", JsonValue::Int(1)),
            ("a", JsonValue::Str("hi".into())),
        ]);
        assert_eq!(canonical_json(&j), r#"{"a":"hi","z":1}"#);
        assert!(sanitize_rel_tar_path("../evil.txt").is_none());
        assert!(sanitize_rel_tar_path("C:/Windows/win.ini").is_none());
        assert_eq!(
            sanitize_rel_tar_path("tools/unitylab.exe"),
            Some(PathBuf::from("tools").join("unitylab.exe"))
        );
    }
}
