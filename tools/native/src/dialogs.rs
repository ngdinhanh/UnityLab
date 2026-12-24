// Direct Win32 user32.dll dialog inspector & button presser (zero PowerShell, < 1 ms).
// Matches tools/dialogs.mjs for standard Win32 #32770 dialogs (EditorUtility.DisplayDialog, Safe Mode, Save Scene, etc.).

use std::ptr;

const WM_GETTEXT: u32 = 0x000D;
const WM_GETTEXTLENGTH: u32 = 0x000E;
const WM_LBUTTONDOWN: u32 = 0x0201;
const WM_LBUTTONUP: u32 = 0x0202;
const SMTO_ABORTIFHUNG: u32 = 0x0002;

#[link(name = "user32")]
extern "system" {
    fn EnumWindows(cb: extern "system" fn(isize, isize) -> i32, lparam: isize) -> i32;
    fn EnumChildWindows(
        parent: isize,
        cb: extern "system" fn(isize, isize) -> i32,
        lparam: isize,
    ) -> i32;
    fn GetWindowThreadProcessId(hwnd: isize, pid: *mut u32) -> u32;
    fn GetWindowTextW(hwnd: isize, buf: *mut u16, max_count: i32) -> i32;
    fn GetClassNameW(hwnd: isize, buf: *mut u16, max_count: i32) -> i32;
    fn IsWindowVisible(hwnd: isize) -> i32;
    fn PostMessageW(hwnd: isize, msg: u32, wparam: usize, lparam: isize) -> i32;
    fn SendMessageTimeoutW(
        hwnd: isize,
        msg: u32,
        wparam: usize,
        lparam: isize,
        flags: u32,
        timeout_ms: u32,
        result: *mut usize,
    ) -> isize;
}

#[derive(Debug, Clone)]
pub struct DialogButton {
    pub name: String,
    pub hwnd: isize,
}

#[derive(Debug, Clone)]
#[allow(dead_code)]
pub struct DialogInfo {
    pub pid: u32,
    pub hwnd: isize,
    pub title: String,
    pub has_progress: bool,
    pub is_progress: bool,
    pub text: Vec<String>,
    pub buttons: Vec<DialogButton>,
}

fn win_text(hwnd: isize) -> String {
    let mut buf = [0u16; 1024];
    let n = unsafe { GetWindowTextW(hwnd, buf.as_mut_ptr(), buf.len() as i32) };
    if n <= 0 {
        return String::new();
    }
    String::from_utf16_lossy(&buf[..n as usize])
}

fn win_class(hwnd: isize) -> String {
    let mut buf = [0u16; 256];
    let n = unsafe { GetClassNameW(hwnd, buf.as_mut_ptr(), buf.len() as i32) };
    if n <= 0 {
        return String::new();
    }
    String::from_utf16_lossy(&buf[..n as usize])
}

fn ctrl_text(hwnd: isize) -> String {
    let mut len: usize = 0;
    let ok = unsafe {
        SendMessageTimeoutW(
            hwnd,
            WM_GETTEXTLENGTH,
            0,
            0,
            SMTO_ABORTIFHUNG,
            1000,
            &mut len,
        )
    };
    if ok == 0 || len == 0 || len > 32768 {
        return String::new();
    }
    let mut buf = vec![0u16; len + 1];
    let mut copied: usize = 0;
    let ok2 = unsafe {
        SendMessageTimeoutW(
            hwnd,
            WM_GETTEXT,
            buf.len(),
            buf.as_mut_ptr() as isize,
            SMTO_ABORTIFHUNG,
            1000,
            &mut copied,
        )
    };
    if ok2 == 0 {
        return String::new();
    }
    let end = buf.iter().position(|&c| c == 0).unwrap_or(copied.min(buf.len()));
    String::from_utf16_lossy(&buf[..end])
}

pub fn is_progress_dialog(title: &str, has_progress: bool, buttons: &[DialogButton]) -> bool {
    let clean_btns: Vec<String> = buttons
        .iter()
        .map(|b| b.name.replace('&', "").trim().to_ascii_lowercase())
        .filter(|s| !s.is_empty())
        .collect();
    let only_cancel_or_none = clean_btns.is_empty()
        || (clean_btns.len() == 1
            && matches!(clean_btns[0].as_str(), "cancel" | "cancel build" | "abort"));
    if has_progress && only_cancel_or_none {
        return true;
    }
    let tl = title.trim().to_ascii_lowercase();
    if tl.is_empty() || !only_cancel_or_none {
        return false;
    }
    const PREFIXES: &[&str] = &[
        "compiling scripts",
        "hold on",
        "importing",
        "updating asset database",
        "updating assetdatabase",
        "reloading script assemblies",
        "reloading domain",
        "opening scene",
        "saving scene",
        "building player",
        "processing",
        "refreshing",
        "baking",
        "generating lighting",
        "loading",
        "unity package manager",
        "resolving packages",
        "entering play mode",
        "exiting play mode",
        "applying changes",
        "asset import",
        "script compilation",
    ];
    PREFIXES.iter().any(|p| tl.starts_with(p))
}

struct EnumState<'a> {
    pids: &'a [u32],
    hwnds: Vec<(isize, u32)>,
}

extern "system" fn enum_win_cb(hwnd: isize, lparam: isize) -> i32 {
    unsafe {
        let st = &mut *(lparam as *mut EnumState);
        let mut pid: u32 = 0;
        GetWindowThreadProcessId(hwnd, &mut pid);
        if st.pids.contains(&pid) && IsWindowVisible(hwnd) != 0 && win_class(hwnd) == "#32770" {
            st.hwnds.push((hwnd, pid));
        }
    }
    1
}

extern "system" fn enum_child_cb(hwnd: isize, lparam: isize) -> i32 {
    unsafe {
        let list = &mut *(lparam as *mut Vec<isize>);
        if IsWindowVisible(hwnd) != 0 {
            list.push(hwnd);
        }
    }
    1
}

/// Lists visible Win32 `#32770` dialogs belonging to any of `pids`.
/// Returns `Ok(dialogs)` or `Err(())` if a TaskDialog (0 Win32 buttons & 0 text) was detected and UIA fallback is advised.
pub fn list_dialogs(pids: &[u32], include_progress: bool) -> Result<Vec<DialogInfo>, ()> {
    if pids.is_empty() {
        return Ok(Vec::new());
    }
    let mut state = EnumState {
        pids,
        hwnds: Vec::new(),
    };
    unsafe {
        EnumWindows(enum_win_cb, (&mut state as *mut EnumState) as isize);
    }
    let mut out = Vec::new();
    for (h, pid) in state.hwnds {
        let title = win_text(h);
        let mut children: Vec<isize> = Vec::new();
        unsafe {
            EnumChildWindows(h, enum_child_cb, (&mut children as *mut Vec<isize>) as isize);
        }
        let mut has_progress = false;
        let mut texts = Vec::new();
        let mut buttons = Vec::new();
        for c in children {
            let cls = win_class(c);
            if cls == "msctls_progress32" {
                has_progress = true;
                continue;
            }
            let t = ctrl_text(c);
            if t.is_empty() {
                continue;
            }
            if cls == "Button" {
                buttons.push(DialogButton { name: t, hwnd: c });
            } else if matches!(cls.as_str(), "Static" | "Edit" | "RichEdit20W") {
                texts.push(t.trim().to_string());
            }
        }
        // TaskDialog with DirectUIHWND has no Win32 Button controls -> let Node UIA handle it
        if buttons.is_empty() && !has_progress {
            return Err(());
        }
        let is_prog = is_progress_dialog(&title, has_progress, &buttons);
        if include_progress || !is_prog {
            out.push(DialogInfo {
                pid,
                hwnd: h,
                title,
                has_progress,
                is_progress: is_prog,
                text: texts,
                buttons,
            });
        }
    }
    Ok(out)
}

pub fn press_dialog(
    pids: &[u32],
    button: &str,
    title_filter: Option<&str>,
) -> Result<Result<DialogInfo, (String, Vec<DialogInfo>)>, ()> {
    let dialogs = list_dialogs(pids, true)?;
    if dialogs.is_empty() {
        return Ok(Err(("no dialog is open".to_string(), dialogs)));
    }
    let want = button.replace('&', "");
    for d in &dialogs {
        if let Some(tf) = title_filter {
            if !tf.is_empty() && !d.title.to_ascii_lowercase().contains(&tf.to_ascii_lowercase()) {
                continue;
            }
        }
        if let Some(btn) = d.buttons.iter().find(|b| b.name.replace('&', "") == want) {
            let at = ((6isize) << 16) | 6isize;
            let _ = unsafe { PostMessageW(btn.hwnd, WM_LBUTTONDOWN, 1, at) };
            let _ = unsafe { PostMessageW(btn.hwnd, WM_LBUTTONUP, 0, at) };
            let _ = ptr::null::<u8>();
            return Ok(Ok(d.clone()));
        }
    }
    Ok(Err((format!("no button \"{button}\""), dialogs)))
}

pub fn dialog_text(d: &DialogInfo) -> String {
    let prog = if d.is_progress {
        " [progress, auto-closes]"
    } else {
        ""
    };
    let text_part = if d.text.is_empty() {
        String::new()
    } else {
        format!(": {}", d.text.join(" / "))
    };
    let btn_part = if d.buttons.is_empty() {
        String::new()
    } else {
        let names: Vec<&str> = d.buttons.iter().map(|b| b.name.as_str()).collect();
        format!(" [buttons: {}]", names.join(", "))
    };
    format!("\"{}\"{text_part}{btn_part}{prog}", d.title)
}
