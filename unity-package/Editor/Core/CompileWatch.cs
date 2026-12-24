// Theo dõi biên dịch C# để lệnh compile biết chắc khi nào xong và có lỗi gì.
// - Domain: số lần nạp domain trong phiên Editor (SessionState sống qua domain reload). Đổi = code mới đã nạp.
// - Started / Finished: đếm số lần biên dịch bắt đầu / kết thúc, LastMs: thời gian lần biên dịch gần nhất.
// - Errors: lỗi của lần biên dịch gần nhất ("assembly: file(dòng,cột): lỗi"). Biên dịch thành công thì domain nạp lại và danh sách
//   tự rỗng; lỗi thì Unity giữ domain cũ nên danh sách còn nguyên.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace UnityLab
{
    [InitializeOnLoad]
    internal static class CompileWatch
    {
        const string K = "UnityLab.Compile.";
        const int MaxErrors = 50;

        public static readonly int Domain;
        public static readonly List<string> Errors = new List<string>();
        public static int Warnings;

        static int started, finished, assemblies, lastMs, requested;
        static bool active;

        public static int Started => started;
        public static int Finished => finished;
        public static int Assemblies => assemblies;
        public static int LastMs => lastMs;
        public static bool Active => active;

        // Lúc Play với tùy chọn "Recompile After Finished Playing" (Preferences › General › Script Changes While Playing, mặc định), Refresh thấy
        // code đổi thì Unity giữ EditorApplication.isCompiling = true suốt tới khi thoát Play mà KHÔNG bắt đầu biên dịch (compilationStarted không nổ,
        // Active = false). Coi đó là đang biên dịch thì hàng lệnh của bridge (eval, stop...) kẹt tới khi thoát Play — mà lệnh stop cũng nằm trong hàng đó.
        public static bool Deferred => EditorApplication.isPlaying && EditorApplication.isCompiling && !Active;
        public static bool Compiling => EditorApplication.isCompiling && !Deferred;

        static string ManifestStamp()
        {
            try
            {
                var f = new FileInfo(Path.Combine("Packages", "manifest.json"));
                return f.Exists ? f.LastWriteTimeUtc.Ticks + ":" + f.Length : "none";
            }
            catch (Exception ex) { LabDebug.Swallow("CompileWatch.ManifestStamp", ex); return "none"; }
        }

        // Packages/manifest.json đổi từ ngoài (agent thêm / bỏ gói): Editor chạy ẩn hay không được focus thì Unity không tự resolve, AssetDatabase.Refresh
        // cũng không (đo 14/11: thêm com.unity.test-framework rồi compile / refresh -> vẫn thiếu gói, phải gọi Client.Resolve). Gọi trước Refresh;
        // resolve xong Unity nhập gói, biên dịch và nạp domain như một lần biên dịch đủ. true: đã gọi resolve
        public static bool ResolveIfManifestChanged()
        {
            string now = ManifestStamp();
            if (now == SessionState.GetString(K + "Manifest", now)) return false;
            SessionState.SetString(K + "Manifest", now);
            UnityEditor.PackageManager.Client.Resolve();
            return true;
        }

        static CompileWatch()
        {
            Domain = SessionState.GetInt(K + "Domain", 0) + 1;
            SessionState.SetInt(K + "Domain", Domain);
            SessionState.SetBool(K + "Active", false);
            active = false;
            started = SessionState.GetInt(K + "Started", 0);
            finished = SessionState.GetInt(K + "Finished", 0);
            assemblies = SessionState.GetInt(K + "Assemblies", 0);
            lastMs = SessionState.GetInt(K + "LastMs", 0);
            requested = SessionState.GetInt(K + "Requested", 0);
            if (!BridgeServer.ShouldRun()) return;
            // đầu phiên Editor: Unity vừa resolve manifest lúc mở -> mốc để biết agent sửa manifest.json sau đó
            if (SessionState.GetString(K + "Manifest", "") == "") SessionState.SetString(K + "Manifest", ManifestStamp());
            UnityEditor.PackageManager.Events.registeredPackages += _ => SessionState.SetString(K + "Manifest", ManifestStamp());

            CompilationPipeline.compilationStarted += _ =>
            {
                Errors.Clear();
                Warnings = 0;
                active = true;
                SessionState.SetBool(K + "Active", true);
                SessionState.SetInt(K + "Started", ++started);
                SessionState.SetString(K + "T0", DateTime.UtcNow.Ticks.ToString());
                // lần biên dịch này có phải do AI gọi compile không (MarkRequested trong vài giây trước)
                bool byAi = long.TryParse(SessionState.GetString(K + "AiAt", ""), out var at) && DateTime.UtcNow.Ticks - at < TimeSpan.TicksPerSecond * 15;
                SessionState.SetBool(K + "ByAi", byAi);
                SessionState.EraseString(K + "AiAt");
                BridgeServer.OnCompileEvent();
            };
            CompilationPipeline.assemblyCompilationFinished += OnAssembly;
            CompilationPipeline.compilationFinished += _ =>
            {
                active = false;
                SessionState.SetBool(K + "Active", false);
                if (long.TryParse(SessionState.GetString(K + "T0", ""), out var t0))
                    SessionState.SetInt(K + "LastMs", lastMs = (int)((DateTime.UtcNow.Ticks - t0) / TimeSpan.TicksPerMillisecond));
                SessionState.SetInt(K + "Finished", ++finished);
                // biên dịch do AI gọi: client gửi kết quả cuối (note) nên không ghi trùng; còn lại (người dùng lưu file...) thì ghi
                if (!SessionState.GetBool(K + "ByAi", false))
                {
                    int n = Errors.Count;
                    Activity.Add(n > 0 ? ActivityLevel.Error : ActivityLevel.Ok, "Unity",
                        n > 0 ? Lang.L($"Unity compile: {n} errors", $"Unity biên dịch: {n} lỗi") : Lang.L("Unity compiled", "Unity biên dịch xong"),
                        n > 0 ? string.Join("\n", Errors.Take(20)) : Warnings > 0 ? Warnings + Lang.L(" warnings", " cảnh báo") : null, LastMs, kind: "unity-compile");
                }
                SessionState.EraseBool(K + "ByAi");
                BridgeServer.OnCompileEvent();
            };
        }

        // AI vừa gọi compile (Refresh): lần biên dịch bắt đầu ngay sau đó là của AI
        // Requested: số lệnh compile bridge đã chạy (Refresh xong) trong phiên Editor: client biên dịch nền biết lệnh đã tới
        public static int Requested => requested;
        internal static void MarkRequested()
        {
            SessionState.SetString(K + "AiAt", DateTime.UtcNow.Ticks.ToString());
            SessionState.SetInt(K + "Requested", ++requested);
        }

        static void OnAssembly(string assemblyPath, CompilerMessage[] messages)
        {
            SessionState.SetInt(K + "Assemblies", ++assemblies);
            string asm = Path.GetFileNameWithoutExtension(assemblyPath);
            foreach (var m in messages)
            {
                if (m.type == CompilerMessageType.Warning) { Warnings++; continue; }
                if (m.type != CompilerMessageType.Error || Errors.Count >= MaxErrors) continue;
                // message thường đã có sẵn "file(dòng,cột): error CSxxxx: ..." thì không ghép thêm
                string where = m.column > 0 ? $"{m.file}({m.line},{m.column})" : $"{m.file}({m.line})";
                string msg = m.message ?? "";
                string text = !string.IsNullOrEmpty(m.file) && msg.StartsWith(m.file) ? msg : $"{where}: {msg}";
                Errors.Add($"{asm}: {text}");
            }
        }
    }
}
