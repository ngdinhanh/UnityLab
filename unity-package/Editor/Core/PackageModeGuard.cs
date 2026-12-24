// Tự động phát hiện và dọn phần thừa khi người dùng nhập gói .unitypackage hoặc chạy install/sync đè qua lại giữa hai dạng trong Editor đang mở:
//   - Nhập bản che mã (DLL + .pak) đè lên bản nguồn (.cs + .asmdef): chỉ xóa đúng danh sách đường dẫn thuộc gói nguồn UnityLab từ manifest (files-gz:).
//   - Nhập bản nguồn (.cs + .asmdef) hoặc chạy `install --dev` / `sync` đè lên bản che mã (DLL + .pak): chỉ gỡ đúng 3 file nhị phân cố định của gói che mã
//     (không đòi package-mode.txt vì placeCopy tỉa mất file đó trong khi DLL đang bị Unity khóa; chỉ cần gốc là Assets/.../UnityLab + có UnityLab.Editor.asmdef + UnityLabVersion.cs).
//     File nhị phân được xóa hoặc dời sang Temp/UnityLab-stale/*.bak TRƯỚC rồi mới xóa .meta để lỗi giữa chừng không làm mất GUID.
// Rào chắn an toàn (S2): chỉ hành động khi gốc gói thực sự là thư mục mang tên UnityLab nằm dưới Assets/ (không phải Assets hay thư mục khác như Assets/Plugins),
// và tuyệt đối không bao giờ quét xóa theo đuôi file (.cs / .dll).
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace UnityLab
{
    [InitializeOnLoad]
    internal sealed class PackageModeGuard : AssetPostprocessor
    {
        static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        static readonly string[] FixedProtectedBinaries = new[]
        {
            "Editor/UnityLab.Editor.dll",
            "Editor/UnityLab.Modules.pak",
            "Runtime/UnityLab.Runtime.dll",
        };
        static bool refreshQueued;

        static PackageModeGuard()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;
            CompilationPipeline.compilationFinished += _ => Reconcile(null);
            // Đẩy kiểm tra đĩa ra khỏi đường đồng bộ của [InitializeOnLoad] khi nạp domain (bỏ qua luôn khi đang vào Play)
            if (!EditorApplication.isPlayingOrWillChangePlaymode)
            {
                EditorApplication.delayCall += () =>
                {
                    if (EditorApplication.isPlayingOrWillChangePlaymode) return;
                    SweepStaleTemp();
                    Reconcile(null);
                };
            }
        }

        static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;
            if (importedAssets == null || importedAssets.Length == 0) return;
            bool touchedPackage = false;
            string rootPrefix = GetPackageRootRel() + "/";
            for (int i = 0; i < importedAssets.Length; i++)
            {
                string p = importedAssets[i]?.Replace('\\', '/');
                if (p != null && (p.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) || p.IndexOf("/UnityLab/", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    touchedPackage = true;
                    break;
                }
            }
            if (touchedPackage) Reconcile(importedAssets);
        }

        static string GetPackageRootRel()
        {
            string r = LabSetup.PackageRoot;
            return string.IsNullOrEmpty(r) ? "Assets/UnityLab" : r.Replace('\\', '/').TrimEnd('/');
        }

        static void SweepStaleTemp()
        {
            try
            {
                string dir = Path.Combine(LabSetup.ProjectPath.Replace('/', Path.DirectorySeparatorChar), "Temp", "UnityLab-stale");
                if (!Directory.Exists(dir)) return;
                foreach (var f in Directory.GetFiles(dir))
                {
                    try { File.Delete(f); }
                    catch (Exception ex) { LabDebug.Swallow("PackageModeGuard.SweepFile", ex); }
                }
            }
            catch (Exception ex) { LabDebug.Swallow("PackageModeGuard.SweepDir", ex); }
        }

        // Kiểm tra nghiêm ngặt gốc gói phải là thư mục mang tên UnityLab nằm dưới Assets/ (không phải Assets, Assets/Plugins, Assets/Editor...).
        internal static bool IsUnityLabPackageDir(string relRoot, string pkgDir, string projRoot)
        {
            if (string.IsNullOrWhiteSpace(relRoot) || string.IsNullOrWhiteSpace(pkgDir) || string.IsNullOrWhiteSpace(projRoot))
                return false;

            string normRel = relRoot.Replace('\\', '/').Trim('/');
            if (normRel.IndexOf("..", StringComparison.Ordinal) >= 0) return false;
            if (!normRel.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)) return false;

            var parts = normRel.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return false;
            // Thư mục lá của gói bắt buộc phải mang tên UnityLab
            if (!string.Equals(parts[parts.Length - 1], "UnityLab", StringComparison.OrdinalIgnoreCase))
                return false;

            string fullProj = Path.GetFullPath(projRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullAssets = Path.Combine(fullProj, "Assets") + Path.DirectorySeparatorChar;
            string fullPkg = Path.GetFullPath(pkgDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!fullPkg.StartsWith(fullAssets, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.Equals(Path.GetFileName(fullPkg), "UnityLab", StringComparison.OrdinalIgnoreCase)) return false;
            if (!Directory.Exists(fullPkg)) return false;
            return true;
        }

        // Kiểm tra gốc UnityLab kèm đầy đủ version.txt và package-mode.txt chứa manifest (bắt buộc cho chiều xóa file nguồn .cs/.asmdef).
        internal static bool IsVerifiedUnityLabRoot(string relRoot, string pkgDir, string projRoot, out string declaredMode, out List<string> manifestSourceRels, out List<string> manifestBinaryRels)
        {
            declaredMode = null;
            manifestSourceRels = null;
            manifestBinaryRels = null;
            if (!IsUnityLabPackageDir(relRoot, pkgDir, projRoot))
                return false;

            string fullPkg = Path.GetFullPath(pkgDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string modeFile = Path.Combine(fullPkg, "package-mode.txt");
            string verFile = Path.Combine(fullPkg, "version.txt");
            if (!File.Exists(modeFile) || !File.Exists(verFile)) return false;

            return TryReadPackageManifest(modeFile, out declaredMode, out manifestSourceRels, out _, out manifestBinaryRels);
        }

        static string TryReadDeclaredModeLine(string modeFile)
        {
            try
            {
                if (!File.Exists(modeFile)) return null;
                string raw = File.ReadAllText(modeFile, Encoding.UTF8).TrimStart('\uFEFF');
                var lines = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) return null;
                string m = lines[0].Trim().ToLowerInvariant();
                return (m == "protected" || m == "source") ? m : null;
            }
            catch (Exception ex) { LabDebug.Swallow("PackageModeGuard.ReadModeLine", ex); return null; }
        }

        static bool IsSafeManifestRelPath(string rel, bool isSourceFile)
        {
            if (string.IsNullOrWhiteSpace(rel)) return false;
            string p = rel.Trim();
            if (p.IndexOf('\\') >= 0 || p.IndexOf(':') >= 0 || p.IndexOf('\0') >= 0 || p.StartsWith("/", StringComparison.Ordinal))
                return false;
            if (p.IndexOf("..", StringComparison.Ordinal) >= 0) return false;
            if (!p.StartsWith("Editor/", StringComparison.Ordinal) && !p.StartsWith("Runtime/", StringComparison.Ordinal))
                return false;
            string ext = Path.GetExtension(p).ToLowerInvariant();
            if (isSourceFile)
                return ext == ".cs" || ext == ".asmdef" || ext == ".asmref";
            return p == "Editor/UnityLab.Editor.dll" || p == "Editor/UnityLab.Modules.pak" || p == "Runtime/UnityLab.Runtime.dll";
        }

        static string HashRelPath(string rel)
        {
            string norm = rel.Replace('\\', '/').Trim().ToLowerInvariant();
            using (var sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(Utf8NoBom.GetBytes("ul-s2|" + norm));
                var sb = new StringBuilder(16);
                for (int i = 0; i < 8; i++) sb.Append(h[i].ToString("x2"));
                return sb.ToString();
            }
        }

        static bool IsSafeHashToken(string h)
        {
            if (string.IsNullOrEmpty(h) || h.Length != 16) return false;
            for (int i = 0; i < 16; i++)
            {
                char c = h[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            return true;
        }

        static bool TryReadPackageManifest(string modeFile, out string declaredMode, out List<string> sourceRels, out HashSet<string> sourceHashes, out List<string> binaryRels)
        {
            declaredMode = null;
            sourceRels = new List<string>();
            sourceHashes = new HashSet<string>(StringComparer.Ordinal);
            binaryRels = new List<string>();
            try
            {
                string raw = File.ReadAllText(modeFile, Encoding.UTF8).TrimStart('\uFEFF');
                var lines = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) return false;
                string m = lines[0].Trim().ToLowerInvariant();
                if (m != "protected" && m != "source") return false;
                declaredMode = m;

                for (int i = 1; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.StartsWith("files-gz:", StringComparison.Ordinal))
                    {
                        byte[] gz = Convert.FromBase64String(line.Substring("files-gz:".Length).Trim());
                        using (var ms = new MemoryStream(gz))
                        using (var gs = new GZipStream(ms, CompressionMode.Decompress))
                        using (var sr = new StreamReader(gs, Encoding.UTF8))
                        {
                            string listText = sr.ReadToEnd();
                            foreach (var item in listText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                            {
                                string trimmed = item.Trim();
                                if (IsSafeManifestRelPath(trimmed, isSourceFile: true))
                                    sourceRels.Add(trimmed);
                            }
                        }
                    }
                    else if (line.StartsWith("files-sha256-gz:", StringComparison.Ordinal))
                    {
                        byte[] gz = Convert.FromBase64String(line.Substring("files-sha256-gz:".Length).Trim());
                        using (var ms = new MemoryStream(gz))
                        using (var gs = new GZipStream(ms, CompressionMode.Decompress))
                        using (var sr = new StreamReader(gs, Encoding.UTF8))
                        {
                            string listText = sr.ReadToEnd();
                            foreach (var item in listText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                            {
                                string trimmed = item.Trim().ToLowerInvariant();
                                if (IsSafeHashToken(trimmed))
                                    sourceHashes.Add(trimmed);
                            }
                        }
                    }
                    else if (line.StartsWith("bins:", StringComparison.Ordinal))
                    {
                        foreach (var item in line.Substring("bins:".Length).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string trimmed = item.Trim();
                            if (IsSafeManifestRelPath(trimmed, isSourceFile: false))
                                binaryRels.Add(trimmed);
                        }
                    }
                }
                if (binaryRels.Count == 0)
                {
                    binaryRels.Add("Editor/UnityLab.Editor.dll");
                    binaryRels.Add("Editor/UnityLab.Modules.pak");
                    binaryRels.Add("Runtime/UnityLab.Runtime.dll");
                }
                return sourceRels.Count > 0 || sourceHashes.Count > 0;
            }
            catch (Exception ex)
            {
                LabDebug.Swallow("PackageModeGuard.ReadManifest", ex);
                return false;
            }
        }

        static List<string> ResolveExistingManifestFilesByHash(string fullPkgDir, HashSet<string> hashes)
        {
            var existing = new List<string>();
            if (hashes == null || hashes.Count == 0) return existing;
            string rootNorm = Path.GetFullPath(fullPkgDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string prefix = rootNorm + Path.DirectorySeparatorChar;
            foreach (var sub in new[] { "Editor", "Runtime" })
            {
                string subDir = Path.Combine(rootNorm, sub);
                if (!Directory.Exists(subDir)) continue;
                foreach (var file in Directory.GetFiles(subDir, "*", SearchOption.AllDirectories))
                {
                    string ext = Path.GetExtension(file).ToLowerInvariant();
                    if (ext != ".cs" && ext != ".asmdef" && ext != ".asmref") continue;
                    string full = Path.GetFullPath(file);
                    if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    string rel = full.Substring(prefix.Length).Replace('\\', '/');
                    if (hashes.Contains(HashRelPath(rel))) existing.Add(full);
                }
            }
            return existing;
        }

        static List<string> ResolveExistingManifestFiles(string fullPkgDir, IList<string> relList)
        {
            var existing = new List<string>();
            string prefix = Path.GetFullPath(fullPkgDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            for (int i = 0; i < relList.Count; i++)
            {
                string candidate = Path.GetFullPath(Path.Combine(fullPkgDir, relList[i].Replace('/', Path.DirectorySeparatorChar)));
                if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (File.Exists(candidate)) existing.Add(candidate);
            }
            return existing;
        }

        static string BuildCleanStamp(string fullPkgDir, string modeFile, string verFile, string editorDll, string editorAsmdef, string editorVersionCs)
        {
            var mf = new FileInfo(modeFile);
            var vf = new FileInfo(verFile);
            var df = new FileInfo(editorDll);
            string edDir = Path.Combine(fullPkgDir, "Editor");
            string rtDir = Path.Combine(fullPkgDir, "Runtime");
            long edTicks = Directory.Exists(edDir) ? Directory.GetLastWriteTimeUtc(edDir).Ticks : 0;
            long rtTicks = Directory.Exists(rtDir) ? Directory.GetLastWriteTimeUtc(rtDir).Ticks : 0;
            return string.Concat(
                fullPkgDir, "|",
                mf.Exists ? mf.Length.ToString() : "-1", ":", mf.Exists ? mf.LastWriteTimeUtc.Ticks.ToString() : "0", "|",
                vf.Exists ? vf.Length.ToString() : "-1", ":", vf.Exists ? vf.LastWriteTimeUtc.Ticks.ToString() : "0", "|",
                df.Exists ? df.Length.ToString() : "-1", ":", df.Exists ? df.LastWriteTimeUtc.Ticks.ToString() : "0", "|",
                File.Exists(editorAsmdef) ? "1" : "0", File.Exists(editorVersionCs) ? "1" : "0", "|",
                edTicks.ToString(), ":", rtTicks.ToString());
        }

        static bool IsCachedClean(string projRoot, string stamp)
        {
            try
            {
                string cacheFile = Path.Combine(projRoot, "Library", "UnityLab", "pkg-guard.json");
                if (!File.Exists(cacheFile)) return false;
                string raw = File.ReadAllText(cacheFile, Utf8NoBom);
                const string key = "\"stamp\":\"";
                int i = raw.IndexOf(key, StringComparison.Ordinal);
                if (i < 0) return false;
                i += key.Length;
                int j = raw.IndexOf('"', i);
                if (j < 0) return false;
                string saved = raw.Substring(i, j - i).Replace("\\\\", "\\");
                return string.Equals(saved, stamp, StringComparison.Ordinal);
            }
            catch (Exception ex) { LabDebug.Swallow("PackageModeGuard.ReadCache", ex); return false; }
        }

        static void SaveCleanCache(string projRoot, string stamp)
        {
            try
            {
                string cacheFile = Path.Combine(projRoot, "Library", "UnityLab", "pkg-guard.json");
                string esc = (stamp ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
                AtomicFile.WriteAllText(cacheFile, "{\"v\":1,\"stamp\":\"" + esc + "\"}\n");
            }
            catch (Exception ex) { LabDebug.Swallow("PackageModeGuard.WriteCache", ex); }
        }

        internal static void Reconcile(string[] importedAssets)
        {
            try
            {
                string projRoot = LabSetup.ProjectPath.Replace('/', Path.DirectorySeparatorChar);
                string relRoot = GetPackageRootRel();
                string pkgDir = Path.Combine(projRoot, relRoot.Replace('/', Path.DirectorySeparatorChar));
                // Bước 1: bắt buộc gốc phải là thư mục mang tên UnityLab nằm dưới Assets/ (chặn Assets, Assets/Plugins, Assets/Editor...)
                if (!IsUnityLabPackageDir(relRoot, pkgDir, projRoot))
                    return;

                string editorDll = Path.Combine(pkgDir, "Editor", "UnityLab.Editor.dll");
                string editorAsmdef = Path.Combine(pkgDir, "Editor", "UnityLab.Editor.asmdef");
                string editorVersionCs = Path.Combine(pkgDir, "Editor", "UnityLabVersion.cs");
                string modeFile = Path.Combine(pkgDir, "package-mode.txt");
                string verFile = Path.Combine(pkgDir, "version.txt");

                // Đường nhanh 1: không có bất kỳ DLL protected nào -> cài đặt thuần nguồn, không thể xung đột
                if (!File.Exists(editorDll) && ResolveExistingManifestFiles(pkgDir, FixedProtectedBinaries).Count == 0)
                    return;
                // Đường nhanh 2: bản protected sạch (không có asmdef/Version.cs nguồn) và lượt import không chạm vào thư mục UnityLab -> bỏ qua đọc manifest
                if (File.Exists(editorDll) && !File.Exists(editorAsmdef) && !File.Exists(editorVersionCs)
                    && importedAssets != null && importedAssets.Length > 0)
                {
                    string prefix = relRoot.TrimEnd('/') + "/";
                    bool touchedPkg = false;
                    for (int i = 0; i < importedAssets.Length; i++)
                    {
                        var a = importedAssets[i];
                        if (a != null && a.Replace('\\', '/').StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            touchedPkg = true;
                            break;
                        }
                    }
                    if (!touchedPkg) return;
                }

                // Đường nhanh 3: cache (size, mtime) trong Library/UnityLab/pkg-guard.json để tránh giải nén & SHA-256 lại mỗi lần nạp domain
                string fullPkgNorm = Path.GetFullPath(pkgDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string cleanStamp = null;
                if ((importedAssets == null || importedAssets.Length == 0)
                    && File.Exists(editorDll) && !File.Exists(editorAsmdef) && !File.Exists(editorVersionCs)
                    && File.Exists(modeFile) && File.Exists(verFile))
                {
                    cleanStamp = BuildCleanStamp(fullPkgNorm, modeFile, verFile, editorDll, editorAsmdef, editorVersionCs);
                    if (IsCachedClean(projRoot, cleanStamp)) return;
                }

                string declaredMode = null;
                List<string> manifestSourceRels = null;
                HashSet<string> manifestSourceHashes = null;
                List<string> manifestBinaryRels = null;
                bool hasFullManifest = File.Exists(modeFile)
                    && File.Exists(verFile)
                    && TryReadPackageManifest(modeFile, out declaredMode, out manifestSourceRels, out manifestSourceHashes, out manifestBinaryRels);
                if (!hasFullManifest)
                {
                    declaredMode = TryReadDeclaredModeLine(modeFile);
                    manifestBinaryRels = new List<string>(FixedProtectedBinaries);
                }

                bool hasSourceBridgeMarkers = File.Exists(editorAsmdef) && File.Exists(editorVersionCs);
                var existingBins = ResolveExistingManifestFiles(pkgDir, manifestBinaryRels);
                var existingSources = new List<string>();
                if (hasFullManifest)
                {
                    if (manifestSourceRels != null && manifestSourceRels.Count > 0)
                        existingSources.AddRange(ResolveExistingManifestFiles(pkgDir, manifestSourceRels));
                    if (manifestSourceHashes != null && manifestSourceHashes.Count > 0)
                    {
                        var seenSrc = new HashSet<string>(existingSources, StringComparer.OrdinalIgnoreCase);
                        foreach (var f in ResolveExistingManifestFilesByHash(pkgDir, manifestSourceHashes))
                            if (seenSrc.Add(f)) existingSources.Add(f);
                    }
                }

                string targetMode;
                if (hasFullManifest)
                {
                    if (existingBins.Count == 0 || existingSources.Count == 0)
                    {
                        if (cleanStamp != null && existingSources.Count == 0) SaveCleanCache(projRoot, cleanStamp);
                        return;
                    }
                    targetMode = DetermineTargetMode(declaredMode, editorDll, editorAsmdef, importedAssets);
                }
                else if (hasSourceBridgeMarkers && declaredMode != "protected")
                {
                    // R1: `install --dev` / `sync` (hoặc gói nguồn cũ chưa có manifest) đè lên bản che mã khi Editor đang mở:
                    // placeCopy tỉa mất package-mode.txt/version.txt nhưng DLL bị khóa còn lại -> chỉ cần dời 3 file nhị phân cố định.
                    if (existingBins.Count == 0) return;
                    targetMode = "source";
                }
                else
                {
                    return;
                }

                if (targetMode == "protected" && hasFullManifest && File.Exists(editorDll))
                {
                    int removed = 0;
                    foreach (var sf in existingSources)
                    {
                        if (RemoveFileAndMeta(sf, projRoot)) removed++;
                    }
                    PrunePackageSubdirs(pkgDir);
                    if (removed > 0)
                    {
                        UpdateModeMarkerLine(modeFile, "protected");
                        Debug.Log($"[UnityLab] Cleaned up {removed} UnityLab source/asmdef file(s) under {relRoot} after importing protected package.");
                        QueueRefresh();
                    }
                    if (removed == existingSources.Count && File.Exists(modeFile) && File.Exists(verFile))
                    {
                        SaveCleanCache(projRoot, BuildCleanStamp(fullPkgNorm, modeFile, verFile, editorDll, editorAsmdef, editorVersionCs));
                    }
                }
                else if (targetMode == "source" && hasSourceBridgeMarkers)
                {
                    int removed = 0;
                    foreach (var bf in existingBins)
                    {
                        if (RemoveFileAndMeta(bf, projRoot)) removed++;
                    }
                    PrunePackageSubdirs(pkgDir);
                    if (removed > 0)
                    {
                        UpdateModeMarkerLine(modeFile, "source");
                        Debug.Log($"[UnityLab] Cleaned up {removed} UnityLab precompiled binary file(s) under {relRoot} after switching to source bridge.");
                        QueueRefresh();
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("[UnityLab] Package mode cleanup warning: " + e.Message);
            }
        }

        static string DetermineTargetMode(string declaredMode, string editorDll, string editorAsmdef, string[] importedAssets)
        {
            if (importedAssets != null && importedAssets.Length > 0)
            {
                bool impDll = false, impAsm = false;
                for (int i = 0; i < importedAssets.Length; i++)
                {
                    string p = importedAssets[i]?.Replace('\\', '/');
                    if (p == null) continue;
                    if (p.EndsWith("/UnityLab.Editor.dll", StringComparison.OrdinalIgnoreCase) || p.EndsWith("/UnityLab.Modules.pak", StringComparison.OrdinalIgnoreCase)) impDll = true;
                    if (p.EndsWith("/UnityLab.Editor.asmdef", StringComparison.OrdinalIgnoreCase) || p.EndsWith("/UnityLab.Runtime.asmdef", StringComparison.OrdinalIgnoreCase)) impAsm = true;
                }
                if (impDll && !impAsm) return "protected";
                if (impAsm && !impDll) return "source";
            }
            if (declaredMode == "protected" || declaredMode == "source")
                return declaredMode;
            if (File.Exists(editorDll) && File.Exists(editorAsmdef))
                return File.GetLastWriteTimeUtc(editorDll) >= File.GetLastWriteTimeUtc(editorAsmdef) ? "protected" : "source";
            return File.Exists(editorDll) ? "protected" : "source";
        }

        // Chỉ cập nhật dòng đầu (mode), giữ nguyên phần manifest (files-gz / bins) ở các dòng tiếp theo.
        static void UpdateModeMarkerLine(string modeFile, string mode)
        {
            try
            {
                if (!File.Exists(modeFile)) return;
                string raw = File.ReadAllText(modeFile, Encoding.UTF8).TrimStart('\uFEFF');
                var lines = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                var sb = new StringBuilder();
                sb.Append(mode).Append('\n');
                for (int i = 1; i < lines.Length; i++)
                    sb.Append(lines[i].Trim()).Append('\n');
                File.WriteAllText(modeFile, sb.ToString(), Utf8NoBom);
            }
            catch (Exception ex) { LabDebug.Swallow("PackageModeGuard.UpdateModeMarker", ex); }
        }

        // Xóa hoặc dời file TRƯỚC, chỉ khi thành công mới xóa .meta để lỗi giữa chừng không làm mất GUID của asset.
        static bool RemoveFileAndMeta(string fullPath, string projRoot)
        {
            if (!File.Exists(fullPath)) return false;
            bool removed = false;
            try
            {
                File.Delete(fullPath);
                removed = true;
            }
            catch
            {
                // Trên Windows, DLL đang nạp trong Mono không xóa trực tiếp được nhưng dời sang thư mục Temp ngoài Assets/ luôn thành công.
                try
                {
                    string staleDir = Path.Combine(projRoot, "Temp", "UnityLab-stale");
                    Directory.CreateDirectory(staleDir);
                    string dst = Path.Combine(staleDir, Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".bak");
                    File.Move(fullPath, dst);
                    removed = true;
                }
                catch (Exception mex) { LabDebug.Swallow("PackageModeGuard.MoveStale", mex); return false; }
            }
            if (removed)
            {
                string meta = fullPath + ".meta";
                try { if (File.Exists(meta)) File.Delete(meta); }
                catch (Exception dex) { LabDebug.Swallow("PackageModeGuard.DeleteMeta", dex); }
            }
            return removed;
        }

        static void PrunePackageSubdirs(string pkgDir)
        {
            foreach (var subName in new[] { "Editor", "Runtime" })
            {
                string sub = Path.Combine(pkgDir, subName);
                if (Directory.Exists(sub)) PruneEmptyDirsSub(sub);
            }
        }

        static void PruneEmptyDirsSub(string dir)
        {
            foreach (var sub in Directory.GetDirectories(dir))
                PruneEmptyDirsSub(sub);
            try
            {
                if (Directory.GetFiles(dir).Length == 0 && Directory.GetDirectories(dir).Length == 0)
                {
                    Directory.Delete(dir, false);
                    string meta = dir + ".meta";
                    if (File.Exists(meta)) File.Delete(meta);
                }
            }
            catch (Exception ex) { LabDebug.Swallow("PackageModeGuard.PruneEmptyDir", ex); }
        }

        static void QueueRefresh()
        {
            if (refreshQueued) return;
            refreshQueued = true;
            EditorApplication.delayCall += () =>
            {
                refreshQueued = false;
                AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
            };
        }
    }
}
