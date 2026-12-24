// logs: đọc Console của Unity (đúng những gì người dùng thấy, gồm cả lỗi biên dịch, sống qua domain reload).
//   { types?: "error,warning,log" (mặc định cả ba), since?: con trỏ "next" của lần trước (vẫn đúng khi Console bị xóa giữa chừng), limit?: 50,
//     filter?: chuỗi con (không phân biệt hoa thường), stack?: false (kèm stack trace), clear?: false (xóa Console sau khi đọc) }
//   -> { ok, total, next, entries: [{ i, type, message, file?, line?, stack? }] }
//   type: error | exception | assert | compile-error | warning | compile-warning | log. "error" trong types gồm cả exception, assert,
//   compile-error; "warning" gồm cả compile-warning.
// Console đọc qua API nội bộ UnityEditor.LogEntries (reflection). Bản Unity nào không có thì dùng sổ log riêng của bridge
// (Application.logMessageReceivedThreaded, chỉ từ lần nạp domain gần nhất): kết quả có source = "buffer".
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace UnityLab
{
    [InitializeOnLoad]
    internal static class ConsoleLog
    {
        // ConsoleWindow.Mode (bit của LogEntry.mode)
        const int ModeError = 1 << 0, ModeAssert = 1 << 1, ModeFatal = 1 << 4, ModeAssetImportError = 1 << 6, ModeAssetImportWarning = 1 << 7,
            ModeScriptingError = 1 << 8, ModeScriptingWarning = 1 << 9, ModeScriptCompileError = 1 << 11, ModeScriptCompileWarning = 1 << 12,
            ModeScriptingException = 1 << 17, ModeGraphCompileError = 1 << 20, ModeScriptingAssertion = 1 << 21, ModeVisualScriptingError = 1 << 22;
        // ConsoleWindow.ConsoleFlags: tạm hiện đủ log / cảnh báo / lỗi và bỏ gộp dòng khi đọc, xong trả lại như cũ
        const int FlagCollapse = 1 << 0, FlagLog = 1 << 7, FlagWarning = 1 << 8, FlagError = 1 << 9;
        const int MaxMessage = 2000, MaxStack = 4000;

        static readonly ConcurrentQueue<Dictionary<string, object>> Buffer = new ConcurrentQueue<Dictionary<string, object>>();
        static int bufferSeq;
        static int logEventSeq;
        static int errorEventSeq;

        internal static int EventSeq => System.Threading.Volatile.Read(ref logEventSeq);
        internal static int ErrorSeq => System.Threading.Volatile.Read(ref errorEventSeq);

        static readonly object[] CountArgs = new object[3];

        internal static void QuickStats(out int total, out int errors)
        {
            total = 0;
            errors = System.Threading.Volatile.Read(ref errorEventSeq);
            try
            {
                if (Api.Ready)
                {
                    if (Api.CountsFast != null)
                    {
                        int e = 0, w = 0, l = 0;
                        Api.CountsFast(ref e, ref w, ref l);
                        errors = e;
                        total = e + w + l;
                        return;
                    }
                    if (Api.GetCountsByType != null)
                    {
                        lock (CountArgs)
                        {
                            CountArgs[0] = 0; CountArgs[1] = 0; CountArgs[2] = 0;
                            Api.GetCountsByType.Invoke(null, CountArgs);
                            int e = (int)CountArgs[0], w = (int)CountArgs[1], l = (int)CountArgs[2];
                            errors = e;
                            total = e + w + l;
                            return;
                        }
                    }
                    total = Api.GetCountFast != null ? Api.GetCountFast() : (int)Api.GetCount.Invoke(null, null);
                    return;
                }
            }
            catch (Exception ex) { LabDebug.Swallow("ConsoleLog.QuickStats", ex); }
            total = System.Threading.Volatile.Read(ref bufferSeq);
        }

        static ConsoleLog()
        {
            if (!BridgeServer.ShouldRun()) return;
            bool recordBuffer = !Api.Ready;
            Application.logMessageReceivedThreaded += (msg, stack, type) =>
            {
                System.Threading.Interlocked.Increment(ref logEventSeq);
                if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert)
                    System.Threading.Interlocked.Increment(ref errorEventSeq);
                if (!recordBuffer) return;
                var e = new Dictionary<string, object>
                {
                    ["i"] = System.Threading.Interlocked.Increment(ref bufferSeq) - 1,
                    ["type"] = type == LogType.Exception ? "exception" : type == LogType.Assert ? "assert" :
                               type == LogType.Error ? "error" : type == LogType.Warning ? "warning" : "log",
                    ["message"] = msg ?? "",
                    ["stackText"] = stack ?? "",
                };
                Buffer.Enqueue(e);
                while (Buffer.Count > 1000 && Buffer.TryDequeue(out _)) { }
            };
        }

        public static Dictionary<string, object> Read(Dictionary<string, object> a)
        {
            var types = new HashSet<string>(S(a, "types", "error,warning,log").ToLowerInvariant().Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries));
            int since = I(a, "since", -1), limit = Math.Max(1, I(a, "limit", 50));
            string filter = S(a, "filter", "");
            bool stack = B(a, "stack"), clear = B(a, "clear");

            bool Want(string type, string message)
            {
                string group = type == "exception" || type == "assert" || type == "compile-error" ? "error" : type == "compile-warning" ? "warning" : type;
                if (!types.Contains(group) && !types.Contains(type)) return false;
                return filter.Length == 0 || message.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;
            }

            var res = Api.Ready ? ReadConsole(Want, since, limit, stack) : ReadBuffer(Want, since, limit, stack);
            if (clear)
            {
                if (Api.Ready)
                {
                    Api.Clear.Invoke(null, null);
                    int gen = SessionState.GetInt(GenKey, 1) % 2000 + 1;
                    SessionState.SetInt(GenKey, gen);
                    SessionState.SetString(HeadKey, "");
                    res["next"] = gen * GenMul;
                }
                else
                {
                    res["next"] = System.Threading.Volatile.Read(ref bufferSeq);
                }
                while (Buffer.TryDequeue(out _)) { }
            }
            return res;
        }

        static Dictionary<string, object> ReadConsole(Func<string, string, bool> want, int since, int limit, bool stack)
        {
            var found = new List<Dictionary<string, object>>();
            int total = 0, oldFlags = -1, next = 0;
            bool truncated = false, from = since >= 0; // from: đọc tiếp từ con trỏ; không: lấy limit dòng cuối
            bool entriesStarted = false;
            try
            {
                if (Api.Flags != null)
                {
                    oldFlags = (int)Api.Flags.GetValue(null);
                    int flags = (oldFlags | FlagLog | FlagWarning | FlagError) & ~FlagCollapse;
                    if (flags != oldFlags) Api.Flags.SetValue(null, flags);
                }
                Api.Start.Invoke(null, null);
                entriesStarted = true;
                total = (int)Api.GetCount.Invoke(null, null);
                var entry = Activator.CreateInstance(Api.EntryType);
                var args = new object[] { 0, entry };
                string head = total > 0 && (bool)Api.GetEntry.Invoke(null, args) ? (int)Api.Mode.GetValue(entry) + ":" + Clip((string)Api.Message.GetValue(entry) ?? "", 300) : "";
                int gen = Generation(head);
                if (since >= GenMul) since = since / GenMul == gen ? since % GenMul : 0; // con trỏ của Console trước khi bị xóa: đọc từ đầu
                if (since > total) since = 0; // con trỏ kiểu cũ (chỉ số): Console đã ngắn hơn
                next = gen * GenMul + total;
                if (from)
                {
                    for (int i = Math.Max(0, since); i < total; i++)
                    {
                        args[0] = i;
                        if (!(bool)Api.GetEntry.Invoke(null, args)) continue;
                        int mode = (int)Api.Mode.GetValue(entry);
                        string text = (string)Api.Message.GetValue(entry) ?? "";
                        string type = TypeOf(mode);
                        SplitStack(text, out var message, out var stackText);
                        if (!want(type, message)) continue;
                        var e = new Dictionary<string, object> { ["i"] = i, ["type"] = type, ["message"] = Clip(message, MaxMessage) };
                        string file = (string)Api.File?.GetValue(entry);
                        int line = Api.Line != null ? (int)Api.Line.GetValue(entry) : 0;
                        if (!string.IsNullOrEmpty(file)) { e["file"] = file; if (line > 0) e["line"] = line; }
                        if (stack && stackText != "") e["stack"] = Clip(stackText, MaxStack);
                        found.Add(e);
                        if (found.Count >= limit) { next = gen * GenMul + i + 1; truncated = i + 1 < total; break; }
                    }
                }
                else
                {
                    // không since: duyệt ngược từ cuối Console, dừng ngay khi đủ limit dòng khớp (khỏi quét cả nghìn dòng cũ)
                    for (int i = total - 1; i >= 0; i--)
                    {
                        args[0] = i;
                        if (!(bool)Api.GetEntry.Invoke(null, args)) continue;
                        int mode = (int)Api.Mode.GetValue(entry);
                        string text = (string)Api.Message.GetValue(entry) ?? "";
                        string type = TypeOf(mode);
                        SplitStack(text, out var message, out var stackText);
                        if (!want(type, message)) continue;
                        if (found.Count >= limit) { truncated = true; break; }
                        var e = new Dictionary<string, object> { ["i"] = i, ["type"] = type, ["message"] = Clip(message, MaxMessage) };
                        string file = (string)Api.File?.GetValue(entry);
                        int line = Api.Line != null ? (int)Api.Line.GetValue(entry) : 0;
                        if (!string.IsNullOrEmpty(file)) { e["file"] = file; if (line > 0) e["line"] = line; }
                        if (stack && stackText != "") e["stack"] = Clip(stackText, MaxStack);
                        found.Add(e);
                    }
                    found.Reverse();
                }
            }
            finally
            {
                if (entriesStarted)
                {
                    try { Api.End.Invoke(null, null); }
                    catch (Exception ex) { LabDebug.Swallow("ConsoleLog.EndGettingEntries", ex); }
                }
                if (oldFlags >= 0 && Api.Flags != null)
                {
                    try { if ((int)Api.Flags.GetValue(null) != oldFlags) Api.Flags.SetValue(null, oldFlags); }
                    catch (Exception ex) { LabDebug.Swallow("ConsoleLog.RestoreFlags", ex); }
                }
            }
            return new Dictionary<string, object>
            {
                ["ok"] = true, ["source"] = "console", ["total"] = total, ["next"] = next, ["more"] = truncated, ["entries"] = found,
            };
        }

        // next / since là con trỏ: thế hệ Console * GenMul + chỉ số dòng. Console bị xóa (vào Play, biên dịch lại, bấm Clear) rồi có log
        // mới thì số dòng có thể lại vượt con trỏ cũ: so chỉ số thì bỏ sót log mới. Dòng đầu Console đổi = đã bị xóa -> thế hệ mới, con trỏ
        // của thế hệ cũ đọc lại từ đầu. Giữ trong SessionState vì vào Play nạp lại domain.
        const int GenMul = 1000000;
        const string GenKey = "UnityLab.ConsoleGen", HeadKey = "UnityLab.ConsoleHead";

        static int Generation(string head)
        {
            int gen = SessionState.GetInt(GenKey, 1);
            if (SessionState.GetString(HeadKey, "") != head)
            {
                gen = gen % 2000 + 1; // con trỏ vẫn vừa int
                SessionState.SetInt(GenKey, gen);
                SessionState.SetString(HeadKey, head);
            }
            return gen;
        }

        static Dictionary<string, object> ReadBuffer(Func<string, string, bool> want, int since, int limit, bool stack)
        {
            var all = Buffer.ToArray();
            int total = all.Length == 0 ? bufferSeq : (int)all[all.Length - 1]["i"] + 1;
            var found = new List<Dictionary<string, object>>();
            int next = total;
            bool truncated = false;
            foreach (var x in all)
            {
                int i = (int)x["i"];
                if (i < since) continue;
                var type = (string)x["type"];
                var message = (string)x["message"];
                if (!want(type, message)) continue;
                var e = new Dictionary<string, object> { ["i"] = i, ["type"] = type, ["message"] = Clip(message, MaxMessage) };
                if (stack && (string)x["stackText"] != "") e["stack"] = Clip((string)x["stackText"], MaxStack);
                found.Add(e);
                if (since >= 0 && found.Count >= limit) { next = i + 1; truncated = i + 1 < total; break; }
            }
            if (since < 0 && found.Count > limit) { found = found.Skip(found.Count - limit).ToList(); truncated = true; }
            return new Dictionary<string, object>
            {
                ["ok"] = true, ["source"] = "buffer", ["total"] = total, ["next"] = next, ["more"] = truncated, ["entries"] = found,
            };
        }

        static string TypeOf(int mode)
        {
            if ((mode & ModeScriptCompileError) != 0) return "compile-error";
            if ((mode & ModeScriptCompileWarning) != 0) return "compile-warning";
            if ((mode & ModeScriptingException) != 0) return "exception";
            if ((mode & (ModeAssert | ModeScriptingAssertion)) != 0) return "assert";
            if ((mode & (ModeError | ModeFatal | ModeAssetImportError | ModeScriptingError | ModeGraphCompileError | ModeVisualScriptingError)) != 0) return "error";
            if ((mode & (ModeAssetImportWarning | ModeScriptingWarning)) != 0) return "warning";
            return "log";
        }

        // LogEntry.message = dòng thông báo + stack trace phía sau
        static void SplitStack(string text, out string message, out string stackText)
        {
            text = text.Replace("\r\n", "\n").TrimEnd('\n');
            int nl = text.IndexOf('\n');
            if (nl < 0) { message = text; stackText = ""; return; }
            message = text.Substring(0, nl);
            stackText = text.Substring(nl + 1);
        }

        static string Clip(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + $"…(+{s.Length - max} chars)";

        static string S(Dictionary<string, object> a, string k, string def) => a.TryGetValue(k, out var v) && v != null ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) : def;
        static int I(Dictionary<string, object> a, string k, int def) => a.TryGetValue(k, out var v) && v != null && int.TryParse(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture), out var n) ? n : def;
        static bool B(Dictionary<string, object> a, string k) => a.TryGetValue(k, out var v) && (v is bool b ? b : v is string s && (s == "1" || s == "true"));

        // UnityEditor.LogEntries / LogEntry (nội bộ, dùng ổn định từ Unity 2017 tới 6)
        static class Api
        {
            public delegate void CountsByTypeDelegate(ref int errorCount, ref int warningCount, ref int logCount);
            public delegate int CountDelegate();

            public static readonly bool Ready;
            public static readonly Type EntryType;
            public static readonly MethodInfo Start, End, GetCount, GetCountsByType, GetEntry, Clear;
            public static readonly CountsByTypeDelegate CountsFast;
            public static readonly CountDelegate GetCountFast;
            public static readonly PropertyInfo Flags;
            public static readonly FieldInfo Message, File, Line, Mode;

            static Api()
            {
                try
                {
                    var asm = typeof(EditorWindow).Assembly;
                    var entries = asm.GetType("UnityEditor.LogEntries");
                    EntryType = asm.GetType("UnityEditor.LogEntry");
                    if (entries == null || EntryType == null) return;
                    const BindingFlags SF = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                    const BindingFlags IF = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    Start = entries.GetMethod("StartGettingEntries", SF);
                    End = entries.GetMethod("EndGettingEntries", SF);
                    GetCount = entries.GetMethod("GetCount", SF);
                    GetCountsByType = entries.GetMethod("GetCountsByType", SF);
                    GetEntry = entries.GetMethod("GetEntryInternal", SF);
                    Clear = entries.GetMethod("Clear", SF);
                    Flags = entries.GetProperty("consoleFlags", SF);
                    Message = EntryType.GetField("message", IF);
                    File = EntryType.GetField("file", IF);
                    Line = EntryType.GetField("line", IF);
                    Mode = EntryType.GetField("mode", IF);
                    if (GetCountsByType != null)
                        CountsFast = Delegate.CreateDelegate(typeof(CountsByTypeDelegate), GetCountsByType, false) as CountsByTypeDelegate;
                    if (GetCount != null)
                        GetCountFast = Delegate.CreateDelegate(typeof(CountDelegate), GetCount, false) as CountDelegate;
                    Ready = Start != null && End != null && GetCount != null && GetEntry != null && Clear != null && Message != null && Mode != null;
                }
                catch (Exception ex)
                {
                    LabDebug.Swallow("ConsoleLog.Api", ex);
                    Ready = false;
                }
            }
        }
    }
}
