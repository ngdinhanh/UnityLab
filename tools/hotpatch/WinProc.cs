// Win32 native process query & breakaway spawn: thay thế lệnh PowerShell CIM (~500 ms) bằng gọi thẳng kernel32/ntdll (~15 ms).
// Khi quyền đọc PEB hoặc breakaway khỏi Job Object bị từ chối, trả mã dự phòng để phía Node tự rơi về PowerShell CIM an toàn.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace HotPatch;

static class WinProc
{
    const uint TH32CS_SNAPPROCESS = 0x00000002;
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    const uint PROCESS_VM_READ = 0x0010;
    const uint CREATE_NO_WINDOW = 0x08000000;
    const uint DETACHED_PROCESS = 0x00000008;
    const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
    const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000;
    const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_0;
        public IntPtr Reserved2_1;
        public IntPtr UniqueProcessId;
        public IntPtr Reserved3;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFOW
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetProcessTimes(IntPtr hProcess, out FILETIME creation, out FILETIME exit, out FILETIME kernel, out FILETIME user);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, nuint dwSize, out nuint lpNumberOfBytesRead);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);
    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass, ref PROCESS_BASIC_INFORMATION pbi, int length, out int returnLength);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
        bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory, ref STARTUPINFOW lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    static readonly IntPtr INVALID_HANDLE = new(-1);

    public static int RunQueryUnity() => RunQuery("Unity.exe", null);

    public static int RunQueryPids(IEnumerable<string> pidArgs)
    {
        var set = new HashSet<uint>();
        foreach (var s in pidArgs)
            if (uint.TryParse(s, out uint id) && id > 0) set.Add(id);
        if (set.Count == 0) return 0;
        return RunQuery(null, set);
    }

    static int RunQuery(string exactName, HashSet<uint> pids)
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8) return 2;
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == INVALID_HANDLE) return 2;
        var lines = new List<string>();
        try
        {
            var pe = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref pe)) return 2;
            do
            {
                if (exactName != null && !string.Equals(pe.szExeFile, exactName, StringComparison.OrdinalIgnoreCase)) continue;
                if (pids != null && !pids.Contains(pe.th32ProcessID)) continue;
                if (!TryReadProcessInfo(pe.th32ProcessID, out string exe, out long createdMs, out string cmd, out bool exited))
                {
                    if (exited) continue;
                    return 2; // tiến trình còn sống nhưng không đọc được PEB/CommandLine (vd. quyền admin) -> rơi về PowerShell CIM
                }
                string cleanExe = (exe ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
                string cleanName = (pe.szExeFile ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
                string cleanCmd = (cmd ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
                lines.Add($"{pe.th32ProcessID}\t{pe.th32ParentProcessID}\t{createdMs}\t{cleanExe}\t{cleanName}\t{cleanCmd}");
            } while (Process32NextW(snap, ref pe));
        }
        finally
        {
            CloseHandle(snap);
        }
        Console.OutputEncoding = Encoding.UTF8;
        foreach (var l in lines) Console.WriteLine(l);
        return 0;
    }

    static bool TryReadProcessInfo(uint pid, out string exe, out long createdMs, out string cmd, out bool exited)
    {
        exe = ""; createdMs = 0; cmd = ""; exited = false;
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_VM_READ, false, pid);
        if (h == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            if (err == 87 /* ERROR_INVALID_PARAMETER: tiến trình vừa thoát */) { exited = true; return false; }
            return false;
        }
        try
        {
            var sb = new StringBuilder(1024);
            uint cap = (uint)sb.Capacity;
            if (QueryFullProcessImageNameW(h, 0, sb, ref cap)) exe = sb.ToString();
            if (GetProcessTimes(h, out var ftCreate, out _, out _, out _))
            {
                long fileTime = ((long)ftCreate.dwHighDateTime << 32) | ftCreate.dwLowDateTime;
                if (fileTime > 0) createdMs = DateTimeOffset.FromFileTime(fileTime).ToUnixTimeMilliseconds();
            }
            var pbi = new PROCESS_BASIC_INFORMATION();
            int status = NtQueryInformationProcess(h, 0, ref pbi, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _);
            if (status != 0 || pbi.PebBaseAddress == IntPtr.Zero) return false;
            var ptrBuf = new byte[8];
            // x64 PEB + 0x20 = ProcessParameters (RTL_USER_PROCESS_PARAMETERS*)
            if (!ReadProcessMemory(h, IntPtr.Add(pbi.PebBaseAddress, 0x20), ptrBuf, (nuint)8, out _)) return false;
            IntPtr procParams = new(BitConverter.ToInt64(ptrBuf, 0));
            if (procParams == IntPtr.Zero) return false;
            // x64 RTL_USER_PROCESS_PARAMETERS + 0x70 = CommandLine (UNICODE_STRING: 16 bytes)
            var usBuf = new byte[16];
            if (!ReadProcessMemory(h, IntPtr.Add(procParams, 0x70), usBuf, (nuint)16, out _)) return false;
            ushort len = BitConverter.ToUInt16(usBuf, 0);
            IntPtr strPtr = new(BitConverter.ToInt64(usBuf, 8));
            if (len == 0 || strPtr == IntPtr.Zero) { cmd = ""; return true; }
            if (len > 65534) return false;
            var strBytes = new byte[len];
            if (!ReadProcessMemory(h, strPtr, strBytes, (nuint)len, out _)) return false;
            cmd = Encoding.Unicode.GetString(strBytes);
            return true;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    public static int RunSpawnDetached(string specPath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(specPath) || !File.Exists(specPath))
        {
            Console.WriteLine("fallback");
            return 0;
        }
        string raw;
        try { raw = File.ReadAllText(specPath, Encoding.UTF8); }
        catch { Console.WriteLine("fallback"); return 0; }
        JsonDocument parsedDoc;
        try { parsedDoc = JsonDocument.Parse(raw); }
        catch { Console.WriteLine("fallback"); return 0; }
        using var doc = parsedDoc;
        var root = doc.RootElement;
        string cmdLine = root.TryGetProperty("commandLine", out var cl) ? cl.GetString() : null;
        string cwd = root.TryGetProperty("cwd", out var cw) ? cw.GetString() : null;
        if (string.IsNullOrEmpty(cmdLine)) { Console.WriteLine("fallback"); return 0; }
        IntPtr envPtr = IntPtr.Zero;
        try
        {
            if (root.TryGetProperty("env", out var envEl) && envEl.ValueKind == JsonValueKind.Object)
            {
                var pairs = new List<(string k, string v)>();
                foreach (var prop in envEl.EnumerateObject())
                    pairs.Add((prop.Name, prop.Value.ValueKind == JsonValueKind.String ? (prop.Value.GetString() ?? "") : prop.Value.ToString()));
                pairs.Sort((a, b) => string.Compare(a.k, b.k, StringComparison.OrdinalIgnoreCase));
                var sbEnv = new StringBuilder();
                if (pairs.Count == 0) sbEnv.Append("\0\0");
                else
                {
                    foreach (var (k, v) in pairs) sbEnv.Append(k).Append('=').Append(v).Append('\0');
                    sbEnv.Append('\0');
                }
                var bytes = Encoding.Unicode.GetBytes(sbEnv.ToString());
                envPtr = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, envPtr, bytes.Length);
            }
            var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>() };
            uint flags = CREATE_NEW_PROCESS_GROUP | CREATE_NO_WINDOW | CREATE_BREAKAWAY_FROM_JOB
                | (envPtr != IntPtr.Zero ? CREATE_UNICODE_ENVIRONMENT : 0);
            var sbCmd = new StringBuilder(cmdLine);
            if (!CreateProcessW(null, sbCmd, IntPtr.Zero, IntPtr.Zero, false, flags, envPtr, string.IsNullOrEmpty(cwd) ? null : cwd, ref si, out var pi))
            {
                // Job Object không cho phép BREAKAWAY (ERROR_ACCESS_DENIED = 5) hoặc lỗi trước khi tạo -> trả fallback để Node gọi WMI
                Console.WriteLine("fallback");
                return 0;
            }
            try { if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread); } catch (Exception ex) { Log.Swallow("WinProc.CloseThread", ex); }
            try { if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess); } catch (Exception ex) { Log.Swallow("WinProc.CloseProcess", ex); }
            Console.WriteLine(pi.dwProcessId);
            return 0;
        }
        finally
        {
            if (envPtr != IntPtr.Zero) Marshal.FreeHGlobal(envPtr);
        }
    }
}
