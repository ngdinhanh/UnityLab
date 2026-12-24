// dialogs.mjs — hộp thoại đang chặn Unity Editor có giao diện (Windows), đọc từ ngoài, không cần Unity trả lời.
// Hộp thoại modal (lưu scene?, Safe Mode, API Updater, EditorUtility.DisplayDialog của game...) giữ luồng chính của Editor: mọi lệnh của
// bridge chờ tới hết giờ. Ở đây: tiêu đề, chữ, các nút; bấm một nút theo tên khi AI / người dùng quyết.
// Tìm hộp thoại bằng Win32 EnumWindows (cửa sổ #32770 đang hiện của tiến trình Unity): UI Automation duyệt từ gốc màn hình bỏ sót hộp
// thoại thuộc (owned) cửa sổ Unity đang thu nhỏ (thử thật 12/11/2026). Nút / chữ: cửa sổ con Button / Static (EnumChildWindows);
// hộp thoại kiểu TaskDialog (không có cửa sổ con Win32) thì đọc qua UI Automation từ chính handle của nó.
//   listDialogs(pids) -> Promise<[{ pid, hwnd, title, className, text: [...], buttons: [...] }]>  (lỗi gì cũng trả []: chỉ là chẩn đoán)
//   pressDialog(pids, button, { title? }) -> Promise<{ ok, pressed?, dialog?, error?, dialogs? }>
// Bất đồng bộ (execFile): MCP / CLI server phục vụ nhiều phiên trên một event loop, PowerShell chạy đồng bộ ~1–4 s mỗi lần làm đứng mọi phiên
// và trễ nhịp tim lượt giữ Editor. Phần C# biên dịch MỘT lần ra DLL trong <UnityLab home>/cache (Add-Type mỗi lần gọi tốn 1–3 s), lần sau chỉ nạp DLL.
// Tham số (pid, tên nút, tiêu đề) đi qua biến môi trường, mã PowerShell qua -EncodedCommand: không ghép chuỗi, dấu nháy (kể cả nháy cong ‘ ’
// mà PowerShell coi là nháy đơn) trong tên nút không làm vỡ cú pháp.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { execFile } from 'node:child_process';
import { unitylabHome } from './state-file.mjs';

const CS = String.raw`
using System; using System.Text; using System.Collections.Generic; using System.Runtime.InteropServices;
public static class UnityLabDlg {
  public delegate bool Cb(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(Cb f, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr p, Cb f, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] static extern int GetDlgCtrlID(IntPtr h);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr w, StringBuilder l, uint flags, uint ms, out IntPtr r);
  [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr r);
  public static string Text(IntPtr h) { var s = new StringBuilder(1024); GetWindowText(h, s, 1024); return s.ToString(); }
  // Text of controls belonging to another process requires WM_GETTEXT with timeout
  public static string CtrlText(IntPtr h) {
    IntPtr n; if (SendMessageTimeout(h, 0x000E, IntPtr.Zero, IntPtr.Zero, 2, 1000, out n) == IntPtr.Zero) return "";
    int len = (int)n; if (len <= 0) return ""; var s = new StringBuilder(len + 1); IntPtr r;
    SendMessageTimeout(h, 0x000D, (IntPtr)(len + 1), s, 2, 1000, out r); return s.ToString();
  }
  // Click button via mouse down/up so EditorUtility.DisplayDialog processes BN_CLICKED even when inactive
  public static bool Click(IntPtr dlg, IntPtr btn) {
    var at = (IntPtr)((6 << 16) | 6);
    return PostMessage(btn, 0x0201, (IntPtr)1, at) && PostMessage(btn, 0x0202, IntPtr.Zero, at);
  }
  public static string Cls(IntPtr h) { var s = new StringBuilder(256); GetClassName(h, s, 256); return s.ToString(); }
  public static List<IntPtr> Dialogs(uint[] pids) {
    var r = new List<IntPtr>();
    EnumWindows((h, l) => { uint pid; GetWindowThreadProcessId(h, out pid); if (Array.IndexOf(pids, pid) >= 0 && IsWindowVisible(h) && Cls(h) == "#32770") r.Add(h); return true; }, IntPtr.Zero);
    return r;
  }
  public static List<IntPtr> Children(IntPtr p) { var r = new List<IntPtr>(); EnumChildWindows(p, (h, l) => { if (IsWindowVisible(h)) r.Add(h); return true; }, IntPtr.Zero); return r; }
  public static uint Pid(IntPtr h) { uint pid; GetWindowThreadProcessId(h, out pid); return pid; }
}`;

const PS = String.raw`
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$PidList = [string]$env:UNITYLAB_DLG_PIDS; $Press = [string]$env:UNITYLAB_DLG_PRESS; $Title = [string]$env:UNITYLAB_DLG_TITLE
$Dll = [string]$env:UNITYLAB_DLG_DLL
if (-not ('UnityLabDlg' -as [type])) {
  $cached = $false
  if ($Dll -and (Test-Path -LiteralPath $Dll)) {
    # Cached DLL unreadable or blocked: delete and fall back to Add-Type
    try { [void][System.Reflection.Assembly]::LoadFrom($Dll); $cached = $true } catch { Remove-Item -LiteralPath $Dll -Force -ErrorAction SilentlyContinue; $Dll = '' }
  }
  if (-not $cached) {
    $src = [string]$env:UNITYLAB_DLG_CS
    $loaded = $false
    if ($Dll) {
      try {
        $tmp = $Dll + '.' + $PID + '.tmp'
        Add-Type -TypeDefinition $src -OutputAssembly $tmp -OutputType Library
        try { Move-Item -LiteralPath $tmp -Destination $Dll -ErrorAction Stop } catch { }
        if (Test-Path -LiteralPath $Dll) { [void][System.Reflection.Assembly]::LoadFrom($Dll); Remove-Item -LiteralPath $tmp -ErrorAction SilentlyContinue }
        else { [void][System.Reflection.Assembly]::LoadFrom($tmp) }
        $loaded = $true
      } catch { }
    }
    if (-not $loaded) { Add-Type -TypeDefinition $src }
  }
}
$pids = [uint32[]]@($PidList -split ',' | Where-Object { $_ } | ForEach-Object { [uint32]$_ })
$out = New-Object System.Collections.ArrayList
$pressed = $null
foreach ($h in [UnityLabDlg]::Dialogs($pids)) {
  $title = [UnityLabDlg]::Text($h)
  $texts = New-Object System.Collections.ArrayList
  $btns = New-Object System.Collections.ArrayList
  $hasProgress = $false
  foreach ($c in [UnityLabDlg]::Children($h)) {
    $cls = [UnityLabDlg]::Cls($c)
    if ($cls -eq 'msctls_progress32') { $hasProgress = $true; continue }
    $t = [UnityLabDlg]::CtrlText($c)
    if (-not $t) { continue }
    if ($cls -eq 'Button') { [void]$btns.Add(@{ name = $t; hwnd = $c; el = $null }) }
    elseif ($cls -eq 'Static' -or $cls -eq 'Edit' -or $cls -eq 'RichEdit20W') { [void]$texts.Add($t.Trim()) }
  }
  if ($btns.Count -eq 0) {
    try {
      Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
      $A = [System.Windows.Automation.AutomationElement]; $CT = [System.Windows.Automation.ControlType]
      foreach ($e in $A::FromHandle($h).FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
        if ($e.Current.ControlType -eq $CT::ProgressBar) { $hasProgress = $true; continue }
        $n = $e.Current.Name
        if (-not $n) { continue }
        if ($e.Current.ControlType -eq $CT::Button) { [void]$btns.Add(@{ name = $n; hwnd = [IntPtr]::Zero; el = $e }) }
        elseif ($e.Current.ControlType -eq $CT::Text) { [void]$texts.Add($n) }
      }
    } catch {}
  }
  $d = [ordered]@{ pid = [int][UnityLabDlg]::Pid($h); hwnd = [int64]$h; title = $title; className = '#32770'; hasProgress = $hasProgress; text = @($texts); buttons = @($btns | ForEach-Object { $_.name }) }
  [void]$out.Add($d)
  if ($Press -and -not $pressed -and (-not $Title -or $title.IndexOf($Title, [System.StringComparison]::OrdinalIgnoreCase) -ge 0)) {
    $want = $Press.Replace('&', '')
    $b = $btns | Where-Object { $_.name.Replace('&', '') -eq $want } | Select-Object -First 1
    if ($b) {
      if ($b.hwnd -ne [IntPtr]::Zero) { [void][UnityLabDlg]::Click($h, $b.hwnd) }
      else { $b.el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
      $pressed = $d
    }
  }
}
[ordered]@{ dialogs = $out; pressed = $pressed } | ConvertTo-Json -Depth 5 -Compress
`;

// DLL đã biên dịch của phần C# (tên theo băm mã nguồn: sửa C# là biên dịch lại)
const DLL = () => path.join(unitylabHome(), 'cache', `dialogs-${crypto.createHash('sha1').update(CS).digest('hex').slice(0, 12)}.dll`);
const ENCODED = Buffer.from(PS, 'utf16le').toString('base64');

const PROGRESS_TITLE_RE = /^(?:compiling scripts|hold on\.{0,3}|importing(?:\s+assets|\s+small\s+assets|\s+package)?|updating asset\s?database|reloading script assemblies|reloading domain|opening scene|saving scene|building player|processing\.{0,3}|refreshing(?:\s+assets)?|baking|generating lighting|loading\.{0,3}|unity package manager|resolving packages|entering play mode|exiting play mode|applying changes|asset import|script compilation)/i;
const CANCEL_ONLY_RE = /^(?:cancel(?:\s+build)?|abort)$/i;

// Hộp thoại tiến trình tạm thời của Unity (Compiling Scripts, Hold on..., Importing Assets...): có progress bar (msctls_progress32 / UIA ProgressBar)
// hoặc tiêu đề tiến trình quen thuộc và không có nút chọn nào khác ngoài Cancel -> tự đóng khi xong, KHÔNG phải hộp thoại modal đang treo Editor.
export function isProgressDialog(d) {
  if (!d || typeof d !== 'object') return false;
  const btns = (Array.isArray(d.buttons) ? d.buttons : [])
    .map((b) => String(b || '').replace(/&/g, '').trim())
    .filter(Boolean);
  const onlyCancelOrNone = btns.length === 0 || (btns.length === 1 && CANCEL_ONLY_RE.test(btns[0]));
  if (d.hasProgress === true && onlyCancelOrNone) return true;
  const title = String(d.title || '').trim();
  if (title && PROGRESS_TITLE_RE.test(title) && onlyCancelOrNone) return true;
  return false;
}

// -> Promise<{ dialogs, pressed }>; ném lỗi khi PowerShell hỏng
export function runDialogScript(pids, press = '', title = '') {
  if (process.platform !== 'win32') return Promise.resolve({ dialogs: [], pressed: null, unsupported: true });
  const list = [...new Set((pids || []).filter((x) => Number.isInteger(Number(x)) && Number(x) > 0).map(Number))];
  if (!list.length) return Promise.resolve({ dialogs: [], pressed: null });
  const dll = DLL();
  // UNITYLAB_DLG_CS luôn gửi kèm (~3 KB): DLL cache hỏng (LoadFrom lỗi) thì script xóa nó và biên dịch lại bằng Add-Type ngay lượt này
  const env = { ...process.env, UNITYLAB_DLG_PIDS: list.join(','), UNITYLAB_DLG_PRESS: String(press || ''), UNITYLAB_DLG_TITLE: String(title || ''), UNITYLAB_DLG_DLL: dll, UNITYLAB_DLG_CS: CS };
  if (!fs.existsSync(dll)) {
    try { fs.mkdirSync(path.dirname(dll), { recursive: true }); } catch { env.UNITYLAB_DLG_DLL = ''; }
  }
  return new Promise((resolve, reject) => {
    execFile('powershell', ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', ENCODED],
      { encoding: 'utf8', timeout: 30000, windowsHide: true, maxBuffer: 8 << 20, env }, (err, stdout) => {
        if (err) return reject(err);
        try {
          const r = JSON.parse(String(stdout).trim() || '{}');
          const arr = (x) => (x == null ? [] : Array.isArray(x) ? x : [x]); // ConvertTo-Json: một phần tử thì không thành mảng
          const fix = (d) => {
            if (!d) return d;
            const norm = { ...d, hasProgress: !!d.hasProgress, text: arr(d.text), buttons: arr(d.buttons) };
            norm.isProgress = isProgressDialog(norm);
            return norm;
          };
          resolve({ dialogs: arr(r.dialogs).map(fix), pressed: fix(r.pressed) });
        } catch (e) { reject(e); }
      });
  });
}

export async function listDialogs(pids, { includeProgress = false } = {}) {
  try {
    const all = (await runDialogScript(pids)).dialogs;
    return includeProgress ? all : all.filter((d) => !isProgressDialog(d));
  } catch {
    return [];
  }
}

export async function pressDialog(pids, button, { title } = {}) {
  if (!button) return { ok: false, error: 'button required (see the list action)' };
  let r;
  try { r = await runDialogScript(pids, button, title || ''); } catch (e) { return { ok: false, error: `could not read the dialogs (${String(e?.message || e).split(/\r?\n/)[0]})` }; }
  if (r.pressed) return { ok: true, pressed: button, dialog: r.pressed };
  if (!r.dialogs.length) return { ok: false, error: 'no dialog is open' };
  return { ok: false, error: `no button "${button}"`, dialogs: r.dialogs };
}

export function dialogText(d) {
  const prog = d?.isProgress || isProgressDialog(d) ? ' [progress, auto-closes]' : '';
  return `"${d.title}"${d.text.length ? ': ' + d.text.join(' / ') : ''}${d.buttons.length ? ` [buttons: ${d.buttons.join(', ')}]` : ''}${prog}`;
}
