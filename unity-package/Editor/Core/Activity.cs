// Nhật ký việc bridge vừa làm, cho cửa sổ UnityLab (Window/UnityLabWindow.cs): AI gọi lệnh gì, vá nóng / biên dịch ra sao, lỗi gì.
// - Sống qua domain reload trong cùng phiên Editor (SessionState): biên dịch đủ nạp lại domain mà vẫn thấy các mục trước.
// - Chỉ gọi trên luồng chính (BridgeServer chạy mọi lệnh ở đó).
// - Kết quả compile do client gửi (POST /note sau mỗi lần compile): chỉ client biết kết quả cuối (vá nóng, kiểm nhanh trong daemon,
//   lý do phải biên dịch đủ). Client gửi kèm số liệu (result, patched, fields, restored, errors...) để tiêu đề viết theo ngôn ngữ của
//   cửa sổ (Lang.cs); chi tiết giữ nguyên. Unity tự biên dịch (người dùng lưu file) thì CompileWatch ghi.
// - kind: loại mục, để cửa sổ nhận biết không dựa vào chữ: hotpatch / compile (kết quả compile của AI), unity-compile, eval, set,
//   test, cmd, warn. Mục cũ (trước khi có kind) thì cửa sổ đoán theo tiêu đề.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace UnityLab
{
    internal enum ActivityLevel { Info, Ok, Warn, Error }

    [Serializable]
    internal class ActivityEntry
    {
        public int seq;                 // số thứ tự tăng dần ổn định qua domain reload
        public long ticks;              // giờ UTC
        public ActivityLevel level;
        public string source;           // AI / Unity
        public string title;
        public string detail;           // nhiều dòng; dòng dạng file(dòng,cột) bấm được trong cửa sổ
        public long ms = -1;
        public bool toast;              // cửa sổ hiện thông báo nổi khi mục này tới
        public string kind;             // xem đầu file
        public string tag;              // thêm cho kind: "quick" = lỗi từ kiểm nhanh của HotPatch (Unity chưa biên dịch)
        public bool canUndo;            // chỉ bật nút Undo trên Activity khi lệnh thực sự ghi Undo vào Undo stack của Unity
    }

    // Khởi tạo lười khi có lệnh / cửa sổ đọc lần đầu (tránh đọc JSON từ SessionState ngay trong ProcessInitializeOnLoadAttributes mỗi lần nạp domain)
    internal static class Activity
    {
        const string Key = "UnityLab.Activity";
        const int Max = 80;
        const int MaxDetail = 4000;

        [Serializable]
        class Store
        {
            public List<ActivityEntry> items = new List<ActivityEntry>();
            public int nextSeq;
            public long lastContact;
            public string lastCmd;
            public int commandCount;
            public int lastUndoGroup = -1;
            public string lastUndoGroupName;
        }

        static readonly Store S;

        // tăng mỗi lần có thay đổi (cả liên lạc của AI): cửa sổ biết lúc nào cần cập nhật chữ
        public static int Version { get; private set; }
        // chỉ tăng khi danh sách mục đổi (thêm / xóa): cửa sổ dựng lại danh sách
        public static int ItemsVersion { get; private set; }

        static bool dirty;
        static double lastSaveAt;

        static Activity()
        {
            string saved = SessionState.GetString(Key, "");
            if (saved != "")
            {
                try { S = JsonUtility.FromJson<Store>(saved); }
                catch (Exception ex) { LabDebug.Swallow("Activity.LoadStore", ex); }
            }
            if (S == null) S = new Store();
            // lần ghi liên lạc (status...) và nhiều lệnh liên tiếp không serialize ngay cho đỡ tốn: lưu trước khi domain nạp lại / thoát
            AssemblyReloadEvents.beforeAssemblyReload += Save;
            EditorApplication.quitting += Save;
            Undo.undoRedoPerformed += () => { S.lastUndoGroup = -1; S.lastUndoGroupName = null; ItemsVersion++; };
        }

        public static IReadOnlyList<ActivityEntry> Items => S.items; // cũ trước, mới sau
        public static DateTime? LastContact => S.lastContact > 0 ? new DateTime(S.lastContact, DateTimeKind.Utc) : (DateTime?)null;
        public static string LastCommand => S.lastCmd;
        public static int CommandCount => S.commandCount;

        // mọi request hợp lệ tới bridge (cả status mà client hỏi liên tục khi chờ): biết AI còn đang nối
        public static void Contact(string cmd)
        {
            S.lastContact = DateTime.UtcNow.Ticks;
            if (cmd != "status" && cmd != "playlease") { S.lastCmd = cmd; S.commandCount++; }
            Version++;
        }

        public static void Add(ActivityLevel level, string source, string title, string detail = null, long ms = -1, bool toast = false, string kind = null, string tag = null, bool canUndo = false)
        {
            if (detail != null)
            {
                detail = detail.TrimEnd();
                if (detail.Length == 0) detail = null;
                else if (detail.Length > MaxDetail) detail = detail.Substring(0, MaxDetail) + "…";
            }
            int seq = System.Threading.Interlocked.Increment(ref S.nextSeq);
            S.items.Add(new ActivityEntry { seq = seq, ticks = DateTime.UtcNow.Ticks, level = level, source = source, title = title, detail = detail, ms = ms, toast = toast, kind = kind, tag = tag, canUndo = canUndo });
            if (S.items.Count > Max) S.items.RemoveRange(0, S.items.Count - Max);
            Version++;
            ItemsVersion++;
            dirty = true;
            if (EditorApplication.timeSinceStartup - lastSaveAt >= 3.0) Save();
        }

        public static bool IsTopUndoOurs()
        {
            if (S.lastUndoGroup < 0 || string.IsNullOrEmpty(S.lastUndoGroupName)) return false;
            return Undo.GetCurrentGroup() == S.lastUndoGroup && string.Equals(Undo.GetCurrentGroupName(), S.lastUndoGroupName, StringComparison.Ordinal);
        }

        public static void ClearLastUndo()
        {
            S.lastUndoGroup = -1;
            S.lastUndoGroupName = null;
            dirty = true;
        }

        public static void Clear()
        {
            S.items.Clear();
            Version++;
            ItemsVersion++;
            dirty = true;
            Save();
        }

        static void Save()
        {
            if (!dirty && S.lastContact == 0) return;
            dirty = false;
            lastSaveAt = EditorApplication.timeSinceStartup;
            try { SessionState.SetString(Key, JsonUtility.ToJson(S)); }
            catch (Exception ex) { LabDebug.Swallow("Activity.Save", ex); }
        }

        static string L(string en, string vi) => Lang.L(en, vi);

        // ---------- tóm tắt lệnh của AI thành một mục ----------

        // lệnh chung (Commands.cs), gọi sau khi chạy xong. Lệnh chỉ đọc (tree, get, logs, hotctx) không thành mục.
        internal static void FromCommand(string cmd, Dictionary<string, object> a, Dictionary<string, object> r, long ms)
        {
            bool ok = !(r != null && r.TryGetValue("ok", out var o) && o is bool b && !b);
            string err = Str(r, "error");
            switch (cmd)
            {
                case "note":
                {
                    string kind = Str(a, "kind");
                    string title = Str(a, "title") ?? "?";
                    string tag = null;
                    if (kind == "compile")
                    {
                        string result = Str(a, "result");
                        title = CompileTitle(result, a) ?? title;
                        if (result == "hot") kind = "hotpatch";
                        if (result == "error" && Flag(a, "checked")) tag = "quick";
                    }
                    Add(Level(Str(a, "level")), Str(a, "source") ?? "AI", title, Str(a, "detail"), Num(a, "ms"), Flag(a, "toast"), kind, tag);
                    return;
                }

                case "evalrun":
                {
                    string code = Str(a, "code");
                    string shownCode = code == null ? null : string.Join("\n", code.Trim().Split('\n').Take(8).Select(l => l.TrimEnd()));
                    string outcome = ok ? "→ " + Clip(Str(r, "result") ?? "", 600) : err;
                    Add(ok ? ActivityLevel.Ok : ActivityLevel.Error, "AI", ok ? L("Ran C# (eval)", "Chạy C# (eval)") : L("C# (eval) failed", "Chạy C# (eval) lỗi"),
                        shownCode == null ? outcome : shownCode + "\n" + outcome, Num(r, "ms"), kind: "eval");
                    return;
                }

                case "set":
                    if (ok)
                    {
                        var changes = r != null && r.TryGetValue("changes", out var c) && c is List<object> list ? list.Select(x => Convert.ToString(x, CultureInfo.InvariantCulture)).ToList() : new List<string>();
                        string where = Str(r, "path") ?? Str(r, "asset") ?? Str(a, "path") ?? Str(a, "asset") ?? "";
                        bool live = r != null && r.TryGetValue("live", out var lv) && lv is bool lb && lb;
                        bool undoRec = r != null && r.TryGetValue("undoRecorded", out var urv) && urv is bool urb && urb;
                        if (undoRec) { S.lastUndoGroup = Undo.GetCurrentGroup(); S.lastUndoGroupName = Undo.GetCurrentGroupName(); }
                        Add(ActivityLevel.Ok, "AI", L($"Edited {where}", $"Sửa {where}") + (live ? L(" (in Play, lost on exit)", " (đang Play, thoát Play là mất)") : ""),
                            string.Join("\n", changes.Take(20)), ms, kind: "set", canUndo: undoRec);
                    }
                    else
                    {
                        string whereErr = Str(a, "path") ?? Str(a, "asset") ?? "";
                        Add(ActivityLevel.Error, "AI", L($"Edit {whereErr} failed", $"Sửa {whereErr} lỗi"), err, ms, kind: "set");
                    }
                    return;

                case "edit":
                    if (ok)
                    {
                        var results = r == null ? null : (r.TryGetValue("changes", out var chv) && chv is List<object> clist ? clist : (r.TryGetValue("results", out var rv) && rv is List<object> rlist ? rlist : null));
                        int n = results != null ? results.Count : 0;
                        string tgt = Str(r, "target") ?? Str(a, "scene") ?? Str(a, "prefab") ?? L("scene", "scene");
                        bool undoRec = r != null && r.TryGetValue("undoRecorded", out var urv) && urv is bool urb && urb;
                        if (undoRec) { S.lastUndoGroup = Undo.GetCurrentGroup(); S.lastUndoGroupName = Undo.GetCurrentGroupName(); }
                        Add(ActivityLevel.Ok, "AI", L($"Edited {tgt} ({n} op{(n == 1 ? "" : "s")})", $"Sửa {tgt} ({n} thao tác)"), null, ms, kind: "edit", canUndo: undoRec);
                    }
                    else Add(ActivityLevel.Error, "AI", L("Scene/prefab edit failed", "Sửa scene/prefab lỗi"), err, ms, kind: "edit");
                    return;

                case "assetsync":
                    if (ok)
                    {
                        int n = r != null && r.TryGetValue("imported", out var iv) && iv is List<object> il ? il.Count : 0;
                        if (n > 0) Add(ActivityLevel.Info, "AI", L($"Synced {n} asset{(n == 1 ? "" : "s")}", $"Đồng bộ {n} tài nguyên"), null, ms, kind: "cmd");
                    }
                    else Add(ActivityLevel.Error, "AI", L("Asset sync failed", "Đồng bộ tài nguyên lỗi"), err, ms, kind: "cmd");
                    return;

                case "input":
                case "fakeinput":
                    if (ok)
                    {
                        string act = Str(r, "action") ?? Str(a, "action") ?? cmd;
                        Add(ActivityLevel.Info, "AI", L($"Input: {act}", $"Nhập liệu: {act}"), null, ms, kind: "cmd");
                    }
                    else Add(ActivityLevel.Error, "AI", L($"Input failed ({cmd})", $"Nhập liệu lỗi ({cmd})"), err, ms, kind: "cmd");
                    return;

                case "time":
                    if (!ok) Add(ActivityLevel.Error, "AI", L("Time control failed", "Điều khiển thời gian lỗi"), err, ms, kind: "cmd");
                    return;

                case "watch":
                    Add(ok ? ActivityLevel.Info : ActivityLevel.Error, "AI", ok ? L("Sampled values (watch)", "Lấy mẫu giá trị (watch)") : L("Watch failed", "Watch lỗi"), ok ? null : err, ms, kind: "cmd");
                    return;

                case "trace":
                    Add(ok ? ActivityLevel.Info : ActivityLevel.Error, "AI", ok ? L("Traced method calls", "Ghi vết lời gọi hàm") : L("Trace failed", "Trace lỗi"), ok ? null : err, ms, kind: "cmd");
                    return;

                case "test":
                    // lượt test chạy nền, kết quả ghi ở TestRun.cs; ở đây chỉ báo không bắt đầu được
                    if (!ok) Add(ActivityLevel.Error, "AI", L("Could not run tests", "Không chạy được test"), err, ms, kind: "test");
                    return;

                case "hotpatch":
                    // áp bản vá lỗi ở mức cả lệnh (client sẽ biên dịch đủ, note ghi lý do); từng hàm thì note của client đã tóm tắt
                    return;
            }
        }

        // tiêu đề kết quả compile theo ngôn ngữ đang chọn, từ số liệu client gửi (null: dùng title client gửi, bridge / client cũ)
        static string CompileTitle(string result, Dictionary<string, object> a)
        {
            long patched = Math.Max(0, Num(a, "patched")), fields = Math.Max(0, Num(a, "fields")), restored = Math.Max(0, Num(a, "restored"));
            switch (result)
            {
                case "error":
                {
                    long n = Math.Max(0, Num(a, "errors"));
                    return Flag(a, "checked")
                        ? L($"Compile error (quick check, Unity hasn't compiled): {n}", $"Lỗi biên dịch (kiểm nhanh, Unity chưa biên dịch): {n} lỗi")
                        : L($"Compile error: {n}", $"Lỗi biên dịch: {n} lỗi");
                }
                case "hot":
                {
                    var parts = new List<string>();
                    if (patched > 0) parts.Add(L(patched == 1 ? "1 method" : $"{patched} methods", $"{patched} hàm"));
                    if (fields > 0) parts.Add(L(fields == 1 ? "1 new field" : $"{fields} new fields", $"{fields} field mới"));
                    string back = restored > 0 ? L($", restored {restored} to original", $", trả {restored} hàm về bản gốc") : "";
                    if (parts.Count > 0) return L("Hot-patched ", "Vá nóng ") + string.Join(", ", parts) + back;
                    return restored > 0 ? L($"Restored {restored} methods to original (code reverted)", $"Trả {restored} hàm về bản gốc (code đã sửa về như cũ)")
                        : L("Compile: no code changes", "Compile: không có code đổi");
                }
                case "full": return Flag(a, "reloaded") ? L("Full compile done, new code loaded", "Biên dịch đủ, đã nạp code mới") : L("Full compile done", "Biên dịch đủ");
                case "nochange": return L("Compile: no code changes", "Compile: không có code đổi");
                case "failed": return L("Compile did not finish", "Compile không xong");
                default: return null;
            }
        }

        // lệnh của pipeline PSD / Play (POST /cmd)
        internal static void FromPipeline(string name, Dictionary<string, object> a, object result, long ms)
        {
            if (name == "ping" || name == "buttons") return; // chỉ đọc
            var r = result as Dictionary<string, object>;
            bool ok = !(r != null && r.TryGetValue("ok", out var o) && o is bool b && !b);
            string title;
            switch (name)
            {
                case "play": title = L("Entered Play", "Vào Play") + (Str(a, "scene") is string sc ? " · " + sc : ""); break;
                case "stop": title = L("Exited Play", "Thoát Play"); break;
                case "playshot": title = L("Captured Game view", "Chụp Game view"); break;
                case "shotscene": title = L("Captured ", "Chụp ") + (Str(a, "object") ?? Str(a, "scene") ?? "scene"); break;
                case "click": title = L("Clicked ", "Bấm ") + (Str(a, "path") ?? Str(a, "name") ?? Str(a, "text") ?? L("button", "nút")); break;
                case "gamesize": title = L($"Game view size {Str(a, "w")}×{Str(a, "h")}", $"Đổi cỡ Game view {Str(a, "w")}×{Str(a, "h")}"); break;
                case "menu": title = L("Menu ", "Menu ") + Str(a, "item"); break;
                case "import": title = L("Built UI from PSD", "Dựng UI từ PSD") + (Str(a, "folder") is string f ? " · " + System.IO.Path.GetFileName(f.TrimEnd('/', '\\')) : ""); break;
                case "bind": title = L("Bound UI into scene", "Gắn UI vào scene"); break;
                case "open": title = L("Opened ", "Mở ") + Str(a, "prefab"); break;
                case "tmp": title = L("Imported TextMeshPro Essentials", "Nhập TextMeshPro Essentials"); break;
                case "overlay": case "overlay-off": title = L("Game view overlay", "Lớp phủ Game view") + (name == "overlay-off" ? L(" off", " tắt") : ""); break;
                default: title = L("Command ", "Lệnh ") + name; break;
            }
            Add(ok ? ActivityLevel.Ok : ActivityLevel.Error, "AI", ok ? title : title + L(" failed", " lỗi"), ok ? null : Str(r, "error") ?? Str(r, "message"), ms, kind: "cmd");
        }

        static ActivityLevel Level(string s)
        {
            switch ((s ?? "").ToLowerInvariant())
            {
                case "ok": return ActivityLevel.Ok;
                case "warn": return ActivityLevel.Warn;
                case "error": return ActivityLevel.Error;
                default: return ActivityLevel.Info;
            }
        }

        static bool Flag(Dictionary<string, object> d, string k) => d != null && d.TryGetValue(k, out var v) && v is bool b && b;

        static string Str(Dictionary<string, object> d, string k) =>
            d != null && d.TryGetValue(k, out var v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;

        static long Num(Dictionary<string, object> d, string k)
        {
            if (d == null || !d.TryGetValue(k, out var v) || v == null) return -1;
            try { return Convert.ToInt64(Convert.ToDouble(v, CultureInfo.InvariantCulture)); } catch { return -1; }
        }

        static string Clip(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "…";
    }
}
