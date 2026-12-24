// SpatialAudit: kiểm tra không gian 3D/2D, NavMesh, Ánh sáng, Render Pipeline (URP/Volume/CameraStack) và VRAM cho AI.
//   POST /spatial { mode: "frustum" | "navmesh" | "lighting" | "render" | "vram" | "all", camera?, from?, to?, point?, radius?, max?, includeBuiltin? }
// Dùng 100% reflection cho module tùy chọn (Physics, AI/NavMesh, URP, Volume) để biên dịch sạch mọi template Unity & Protected DLL.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;

namespace UnityLab
{
    internal static class SpatialAudit
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        static string S(Dictionary<string, object> a, string k, string def = "") =>
            a != null && a.TryGetValue(k, out var v) && v != null ? Convert.ToString(v, Inv) : def;
        static int I(Dictionary<string, object> a, string k, int def) =>
            a != null && a.TryGetValue(k, out var v) && v != null ? Convert.ToInt32(v, Inv) : def;
        static float F(Dictionary<string, object> a, string k, float def) =>
            a != null && a.TryGetValue(k, out var v) && v != null ? Convert.ToSingle(v, Inv) : def;
        static bool B(Dictionary<string, object> a, string k, bool def = false) =>
            a != null && a.TryGetValue(k, out var v) && v is bool b ? b : def;

        public static Dictionary<string, object> Run(Dictionary<string, object> a)
        {
            string mode = S(a, "mode", "frustum").Trim().ToLowerInvariant();
            int max = Math.Max(5, Math.Min(300, I(a, "max", 40)));
            var fields = ParseFields(a);
            Dictionary<string, object> res;
            switch (mode)
            {
                case "frustum": res = AuditFrustum(a, max); break;
                case "navmesh": res = AuditNavMesh(a, max); break;
                case "lighting": res = AuditLighting(max); break;
                case "render": res = AuditRender(max); break;
                case "vram": res = AuditVram(max, B(a, "includeBuiltin")); break;
                case "all":
                {
                    var fr = ApplyFieldsFilter(AuditFrustum(a, Math.Min(max, 20)), fields);
                    var nm = ApplyFieldsFilter(AuditNavMesh(a, Math.Min(max, 20)), fields);
                    var lt = ApplyFieldsFilter(AuditLighting(Math.Min(max, 20)), fields);
                    var rd = ApplyFieldsFilter(AuditRender(Math.Min(max, 20)), fields);
                    var vr = ApplyFieldsFilter(AuditVram(Math.Min(max, 10), B(a, "includeBuiltin")), fields);
                    var sb = new StringBuilder();
                    foreach (var part in new[] { fr, nm, lt, rd, vr })
                        if (part.TryGetValue("text", out var tv) && tv is string ts && !string.IsNullOrEmpty(ts))
                            sb.AppendLine(ts).AppendLine();
                    return new Dictionary<string, object>
                    {
                        ["ok"] = true, ["mode"] = "all",
                        ["frustum"] = fr, ["navmesh"] = nm, ["lighting"] = lt, ["render"] = rd, ["vram"] = vr,
                        ["text"] = sb.ToString().TrimEnd(),
                    };
                }
                default:
                    return Commands.Err("unknown spatial mode '" + mode + "' (expected frustum, navmesh, lighting, render, vram, or all)");
            }
            return ApplyFieldsFilter(res, fields);
        }

        static HashSet<string> ParseFields(Dictionary<string, object> a)
        {
            if (a == null || !a.TryGetValue("fields", out var fv) || fv == null) return null;
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (fv is IEnumerable list && !(fv is string))
            {
                foreach (var item in list)
                {
                    string s = Convert.ToString(item, Inv)?.Trim();
                    if (!string.IsNullOrEmpty(s)) set.Add(s);
                }
            }
            else if (fv is string fs)
            {
                foreach (var part in fs.Split(','))
                {
                    string s = part.Trim();
                    if (!string.IsNullOrEmpty(s)) set.Add(s);
                }
            }
            return set.Count > 0 ? set : null;
        }

        static readonly string[] SpatialListKeys = { "visible", "agents", "lights", "cameras", "volumes", "rendererFeatures", "top" };

        static Dictionary<string, object> ApplyFieldsFilter(Dictionary<string, object> res, HashSet<string> fields)
        {
            if (fields == null || res == null) return res;
            foreach (var key in SpatialListKeys)
            {
                if (!res.TryGetValue(key, out var lv) || !(lv is List<object> items)) continue;
                var filtered = new List<object>(items.Count);
                foreach (var item in items)
                {
                    if (item is Dictionary<string, object> row)
                    {
                        var nr = new Dictionary<string, object>(StringComparer.Ordinal);
                        foreach (var kv in row)
                            if (fields.Contains(kv.Key)) nr[kv.Key] = kv.Value;
                        filtered.Add(nr);
                    }
                    else filtered.Add(item);
                }
                res[key] = filtered;
            }
            return res;
        }

        static T[] FindObjects<T>(bool includeInactive = false) where T : UnityEngine.Object
        {
#if UNITY_2022_2_OR_NEWER
            return UnityEngine.Object.FindObjectsByType<T>(includeInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude, FindObjectsSortMode.None);
#else
            return UnityEngine.Object.FindObjectsOfType<T>(includeInactive);
#endif
        }

        static UnityEngine.Object[] FindObjects(Type t, bool includeInactive = false)
        {
#if UNITY_2022_2_OR_NEWER
            return UnityEngine.Object.FindObjectsByType(t, includeInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude, FindObjectsSortMode.None);
#else
            return UnityEngine.Object.FindObjectsOfType(t, includeInactive);
#endif
        }

        // ---------- 1. Frustum & LOS ----------
        static Dictionary<string, object> AuditFrustum(Dictionary<string, object> a, int max)
        {
            string camName = S(a, "camera");
            Camera cam = null;
            if (!string.IsNullOrEmpty(camName))
            {
                foreach (var c in FindObjects<Camera>())
                    if (string.Equals(c.name, camName, StringComparison.OrdinalIgnoreCase) || string.Equals(Target.PathOf(c.gameObject), camName, StringComparison.OrdinalIgnoreCase))
                    { cam = c; break; }
            }
            cam = cam ?? Camera.main ?? Camera.allCameras.FirstOrDefault(c => c != null && c.isActiveAndEnabled);

            var res = new Dictionary<string, object> { ["ok"] = true, ["mode"] = "frustum" };

            // Optional point-to-point distance & LOS between two scene objects/positions
            if (a != null && a.ContainsKey("from") && a.ContainsKey("to"))
            {
                if (TryResolveWorldPos(a["from"], out var pA, out var labelA) && TryResolveWorldPos(a["to"], out var pB, out var labelB))
                {
                    float dist = Vector3.Distance(pA, pB);
                    string blocker = LinecastBlocker(pA, pB, null, null, cam != null ? cam.cullingMask : ~0);
                    res["pair"] = new Dictionary<string, object>
                    {
                        ["from"] = labelA, ["to"] = labelB,
                        ["fromPos"] = Vec3List(pA), ["toPos"] = Vec3List(pB),
                        ["distance"] = Math.Round(dist, 3),
                        ["clearLos"] = blocker == null,
                        ["blockedBy"] = blocker ?? "",
                    };
                }
            }

            if (cam == null)
            {
                res["camera"] = null;
                res["visible"] = new List<object>();
                res["text"] = "frustum: no active Camera found in scene";
                return res;
            }

            var planes = GeometryUtility.CalculateFrustumPlanes(cam);
            var renderers = FindObjects<Renderer>();
            var visible = new List<(Dictionary<string, object> row, float dist, Vector3 center, GameObject go)>();
            int totalActive = 0, totalCulled = 0;

            foreach (var r in renderers)
            {
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                totalActive++;
                if ((cam.cullingMask & (1 << r.gameObject.layer)) == 0) { totalCulled++; continue; }
                var b = r.bounds;
                if (!GeometryUtility.TestPlanesAABB(planes, b)) { totalCulled++; continue; }
                float dist = Vector3.Distance(cam.transform.position, b.center);
                float screenPct = EstimateScreenCoverage(cam, b);
                int tris = 0;
                Mesh mesh = null;
                if (r is MeshRenderer mr && mr.TryGetComponent<MeshFilter>(out var mf)) mesh = mf.sharedMesh;
                else if (r is SkinnedMeshRenderer smr) mesh = smr.sharedMesh;
                if (mesh != null)
                {
                    // Dùng GetIndexCount thay cho sharedMesh.triangles để không gây lỗi Console trên mesh isReadable=false và không cấp phát mảng int[]
                    int subCount = mesh.subMeshCount;
                    for (int si = 0; si < subCount; si++)
                        tris += (int)(mesh.GetIndexCount(si) / 3);
                }
                var row = new Dictionary<string, object>
                {
                    ["path"] = Target.PathOf(r.gameObject),
                    ["type"] = r.GetType().Name,
                    ["distance"] = Math.Round(dist, 2),
                    ["screenPct"] = Math.Round(screenPct, 1),
                    ["boundsSize"] = Vec3List(b.size),
                    ["layer"] = LayerMask.LayerToName(r.gameObject.layer),
                    ["materials"] = r.sharedMaterials?.Length ?? 0,
                    ["triangles"] = tris,
                };
                visible.Add((row, dist, b.center, r.gameObject));
            }
            visible.Sort((x, y) => x.dist.CompareTo(y.dist));
            var top = visible.Take(max).ToList();
            int rayCap = Math.Min(top.Count, 80);
            var camPos = cam.transform.position;
            var camGo = cam.gameObject;
            for (int i = 0; i < rayCap; i++)
            {
                string occ = LinecastBlocker(camPos, top[i].center, camGo, top[i].go, cam.cullingMask);
                if (occ != null) top[i].row["occludedBy"] = occ;
            }
            var outList = top.Select(x => (object)x.row).ToList();

            var sb = new StringBuilder();
            sb.Append("frustum [").Append(Target.PathOf(cam.gameObject)).Append("] pos=").Append(FmtV3(cam.transform.position))
              .Append(cam.orthographic ? " orthoSize=" + Math.Round(cam.orthographicSize, 2) : " fov=" + Math.Round(cam.fieldOfView, 1))
              .Append(" clip=").Append(cam.nearClipPlane).Append("..").Append(cam.farClipPlane)
              .Append(" · ").Append(visible.Count).Append('/').Append(totalActive).Append(" visible (").Append(totalCulled).Append(" outside)");
            if (res.TryGetValue("pair", out var pv) && pv is Dictionary<string, object> pd)
                sb.Append("\n  pair ").Append(pd["from"]).Append(" -> ").Append(pd["to"]).Append(": dist=").Append(pd["distance"]).Append("m los=").Append((bool)pd["clearLos"] ? "clear" : "blocked by " + pd["blockedBy"]);
            foreach (Dictionary<string, object> item in outList.Take(20))
            {
                sb.Append("\n  ").Append(item["path"]).Append("  dist=").Append(item["distance"]).Append("m ~").Append(item["screenPct"]).Append("%");
                if (Convert.ToInt32(item["triangles"], Inv) > 0) sb.Append(" tris=").Append(item["triangles"]);
                if (item.TryGetValue("occludedBy", out var ov)) sb.Append(" [occluded by ").Append(ov).Append(']');
            }

            res["camera"] = Target.PathOf(cam.gameObject);
            res["orthographic"] = cam.orthographic;
            if (cam.orthographic) res["orthographicSize"] = Math.Round(cam.orthographicSize, 2);
            else res["fov"] = Math.Round(cam.fieldOfView, 1);
            res["cameraPos"] = Vec3List(cam.transform.position);
            res["cameraForward"] = Vec3List(cam.transform.forward);
            res["totalRenderers"] = totalActive;
            res["visibleCount"] = visible.Count;
            res["culledCount"] = totalCulled;
            res["visible"] = outList;
            res["text"] = sb.ToString();
            return res;
        }

        static readonly int[] BoxEdgeA = { 0, 1, 2, 3, 4, 5, 6, 7, 0, 1, 2, 3 };
        static readonly int[] BoxEdgeB = { 1, 3, 0, 2, 5, 7, 4, 6, 4, 5, 6, 7 };

        static float EstimateScreenCoverage(Camera cam, Bounds b)
        {
            Vector3 c = b.center, e = b.extents;
            Vector3 camPos = cam.transform.position, camFwd = cam.transform.forward;
            float near = cam.orthographic ? cam.nearClipPlane : Math.Max(0.001f, cam.nearClipPlane);
            float far = cam.farClipPlane;

            var corners = new Vector3[8];
            var depths = new float[8];
            int idx = 0;
            bool anyInFront = false;
            for (int sx = -1; sx <= 1; sx += 2)
                for (int sy = -1; sy <= 1; sy += 2)
                    for (int sz = -1; sz <= 1; sz += 2)
                    {
                        var pt = c + new Vector3(e.x * sx, e.y * sy, e.z * sz);
                        corners[idx] = pt;
                        float d = Vector3.Dot(pt - camPos, camFwd);
                        depths[idx] = d;
                        if (d >= near) anyInFront = true;
                        idx++;
                    }
            if (!anyInFront) return 0f;

            float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
            float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
            bool anyProjected = false;

            void AccumViewport(Vector3 worldPt)
            {
                var vp = cam.WorldToViewportPoint(worldPt);
                if (vp.x < minX) minX = vp.x; if (vp.x > maxX) maxX = vp.x;
                if (vp.y < minY) minY = vp.y; if (vp.y > maxY) maxY = vp.y;
                anyProjected = true;
            }

            for (int i = 0; i < 8; i++)
            {
                if (depths[i] < near) continue;
                if (cam.orthographic && depths[i] > far) continue;
                AccumViewport(corners[i]);
            }

            for (int edge = 0; edge < 12; edge++)
            {
                int u = BoxEdgeA[edge], v = BoxEdgeB[edge];
                bool uBehind = depths[u] < near, vBehind = depths[v] < near;
                if (uBehind != vBehind)
                {
                    float denom = depths[v] - depths[u];
                    if (Mathf.Abs(denom) > 1e-6f)
                    {
                        float t = Mathf.Clamp01((near - depths[u]) / denom);
                        AccumViewport(Vector3.Lerp(corners[u], corners[v], t));
                    }
                }
            }

            if (!anyProjected || minX >= maxX || minY >= maxY) return 0f;
            float w = Mathf.Clamp01(maxX) - Mathf.Clamp01(minX);
            float h = Mathf.Clamp01(maxY) - Mathf.Clamp01(minY);
            return w > 0f && h > 0f ? w * h * 100f : 0f;
        }

        static bool s_linecastInit;
        static MethodInfo s_linecast5Method;
        static MethodInfo s_linecast3Method;
        static object s_qtiIgnore;
        static Type s_hitType;
        static PropertyInfo s_hitColliderProp;

        static string LinecastBlocker(Vector3 a, Vector3 b, GameObject ignoreA, GameObject ignoreB, int layerMask)
        {
            try
            {
                if (!s_linecastInit)
                {
                    s_linecastInit = true;
                    var tPhys = Type.GetType("UnityEngine.Physics, UnityEngine.PhysicsModule");
                    s_hitType = Type.GetType("UnityEngine.RaycastHit, UnityEngine.PhysicsModule");
                    var tQti = Type.GetType("UnityEngine.QueryTriggerInteraction, UnityEngine.PhysicsModule");
                    if (tPhys != null && s_hitType != null)
                    {
                        if (tQti != null)
                        {
                            s_linecast5Method = tPhys.GetMethod("Linecast", new[] { typeof(Vector3), typeof(Vector3), s_hitType.MakeByRefType(), typeof(int), tQti });
                            s_qtiIgnore = Enum.ToObject(tQti, 1);
                        }
                        s_linecast3Method = tPhys.GetMethod("Linecast", new[] { typeof(Vector3), typeof(Vector3), s_hitType.MakeByRefType() });
                        s_hitColliderProp = s_hitType.GetProperty("collider");
                    }
                }
                if ((s_linecast5Method == null && s_linecast3Method == null) || s_hitType == null) return null;
                object hitBox = Activator.CreateInstance(s_hitType);
                bool hit;
                if (s_linecast5Method != null && s_qtiIgnore != null)
                {
                    var args = new object[] { a, b, hitBox, layerMask, s_qtiIgnore };
                    hit = (bool)s_linecast5Method.Invoke(null, args);
                    hitBox = args[2];
                }
                else
                {
                    var args = new object[] { a, b, hitBox };
                    hit = (bool)s_linecast3Method.Invoke(null, args);
                    hitBox = args[2];
                }
                if (hit)
                {
                    var col = s_hitColliderProp?.GetValue(hitBox) as Component;
                    if (col != null)
                    {
                        var go = col.gameObject;
                        if (ignoreA != null && (go == ignoreA || go.transform.IsChildOf(ignoreA.transform))) return null;
                        if (ignoreB != null && (go == ignoreB || go.transform.IsChildOf(ignoreB.transform))) return null;
                        return Target.PathOf(go);
                    }
                }
            }
            catch (Exception ex) { LabDebug.Swallow("SpatialAudit.LinecastBlocker", ex); }
            return null;
        }

        // ---------- 2. NavMesh & Agents ----------
        static Dictionary<string, object> AuditNavMesh(Dictionary<string, object> a, int max)
        {
            var tNav = Type.GetType("UnityEngine.AI.NavMesh, UnityEngine.AIModule");
            if (tNav == null)
                return new Dictionary<string, object> { ["ok"] = true, ["mode"] = "navmesh", ["available"] = false, ["text"] = "navmesh: UnityEngine.AIModule not present in this project" };

            int verts = 0, tris = 0;
            try
            {
                var mTri = tNav.GetMethod("CalculateTriangulation", Type.EmptyTypes);
                var tri = mTri?.Invoke(null, null);
                if (tri != null)
                {
                    var vArr = tri.GetType().GetField("vertices")?.GetValue(tri) as Array;
                    var iArr = tri.GetType().GetField("indices")?.GetValue(tri) as Array;
                    verts = vArr?.Length ?? 0;
                    tris = (iArr?.Length ?? 0) / 3;
                }
            }
            catch (Exception ex) { LabDebug.Swallow("SpatialAudit.NavMeshTriangulation", ex); }

            var agents = new List<object>();
            var tAgent = Type.GetType("UnityEngine.AI.NavMeshAgent, UnityEngine.AIModule");
            if (tAgent != null)
            {
                foreach (var obj in FindObjects(tAgent))
                {
                    if (agents.Count >= max) break;
                    if (!(obj is Component comp)) continue;
                    bool onMesh = false;
                    string status = "";
                    float speed = 0f, rad = 0f, height = 0f;
                    try { onMesh = Convert.ToBoolean(tAgent.GetProperty("isOnNavMesh")?.GetValue(comp) ?? false, Inv); } catch (Exception ex) { LabDebug.Swallow("SpatialAudit.NavAgent.isOnNavMesh", ex); }
                    try { status = Convert.ToString(tAgent.GetProperty("pathStatus")?.GetValue(comp) ?? "", Inv); } catch (Exception ex) { LabDebug.Swallow("SpatialAudit.NavAgent.pathStatus", ex); }
                    try { speed = Convert.ToSingle(tAgent.GetProperty("speed")?.GetValue(comp) ?? 0f, Inv); } catch (Exception ex) { LabDebug.Swallow("SpatialAudit.NavAgent.speed", ex); }
                    try { rad = Convert.ToSingle(tAgent.GetProperty("radius")?.GetValue(comp) ?? 0f, Inv); } catch (Exception ex) { LabDebug.Swallow("SpatialAudit.NavAgent.radius", ex); }
                    try { height = Convert.ToSingle(tAgent.GetProperty("height")?.GetValue(comp) ?? 0f, Inv); } catch (Exception ex) { LabDebug.Swallow("SpatialAudit.NavAgent.height", ex); }
                    agents.Add(new Dictionary<string, object>
                    {
                        ["path"] = Target.PathOf(comp.gameObject),
                        ["pos"] = Vec3List(comp.transform.position),
                        ["isOnNavMesh"] = onMesh,
                        ["pathStatus"] = status,
                        ["speed"] = Math.Round(speed, 2),
                        ["radius"] = Math.Round(rad, 2),
                        ["height"] = Math.Round(height, 2),
                    });
                }
            }

            var res = new Dictionary<string, object>
            {
                ["ok"] = true, ["mode"] = "navmesh", ["available"] = true,
                ["hasNavMesh"] = tris > 0, ["vertices"] = verts, ["triangles"] = tris, ["agents"] = agents,
            };

            // Optional SamplePosition check
            if (a != null && a.ContainsKey("point") && TryResolveWorldPos(a["point"], out var pt, out var ptLabel))
            {
                float rad = F(a, "radius", 5f);
                try
                {
                    var tHit = Type.GetType("UnityEngine.AI.NavMeshHit, UnityEngine.AIModule");
                    var mSample = tNav.GetMethod("SamplePosition", new[] { typeof(Vector3), tHit.MakeByRefType(), typeof(float), typeof(int) });
                    var args = new object[] { pt, Activator.CreateInstance(tHit), rad, -1 };
                    bool hit = (bool)mSample.Invoke(null, args);
                    var hitPos = hit ? (Vector3)tHit.GetProperty("position").GetValue(args[1]) : Vector3.zero;
                    float dist = hit ? Convert.ToSingle(tHit.GetProperty("distance").GetValue(args[1]), Inv) : -1f;
                    res["sample"] = new Dictionary<string, object> { ["point"] = ptLabel, ["onNavMesh"] = hit, ["hitPos"] = Vec3List(hitPos), ["distance"] = Math.Round(dist, 3) };
                }
                catch (Exception ex) { LabDebug.Swallow("SpatialAudit.SamplePosition", ex); }
            }

            // Optional CalculatePath check
            if (a != null && a.ContainsKey("from") && a.ContainsKey("to")
                && TryResolveWorldPos(a["from"], out var pA, out var lA) && TryResolveWorldPos(a["to"], out var pB, out var lB))
            {
                try
                {
                    var tPath = Type.GetType("UnityEngine.AI.NavMeshPath, UnityEngine.AIModule");
                    var mCalc = tNav.GetMethod("CalculatePath", new[] { typeof(Vector3), typeof(Vector3), typeof(int), tPath });
                    var navPath = Activator.CreateInstance(tPath);
                    bool ok = (bool)mCalc.Invoke(null, new object[] { pA, pB, -1, navPath });
                    var st = Convert.ToString(tPath.GetProperty("status")?.GetValue(navPath) ?? "");
                    var corners = tPath.GetProperty("corners")?.GetValue(navPath) as Vector3[] ?? Array.Empty<Vector3>();
                    float len = 0f;
                    for (int i = 1; i < corners.Length; i++) len += Vector3.Distance(corners[i - 1], corners[i]);
                    res["pathQuery"] = new Dictionary<string, object>
                    {
                        ["from"] = lA, ["to"] = lB, ["found"] = ok, ["status"] = st,
                        ["cornerCount"] = corners.Length, ["length"] = Math.Round(len, 3),
                        ["corners"] = corners.Take(20).Select(c => (object)Vec3List(c)).ToList(),
                    };
                }
                catch (Exception ex) { LabDebug.Swallow("SpatialAudit.CalculatePath", ex); }
            }

            var sb = new StringBuilder();
            sb.Append("navmesh: ").Append(tris > 0 ? $"{tris} tris ({verts} verts)" : "NOT BAKED (0 tris)").Append(" · ").Append(agents.Count).Append(" NavMeshAgent(s)");
            foreach (Dictionary<string, object> ag in agents.Take(15))
                sb.Append("\n  ").Append(ag["path"]).Append("  onMesh=").Append(ag["isOnNavMesh"]).Append(" status=").Append(ag["pathStatus"]);
            if (res.TryGetValue("pathQuery", out var pqv) && pqv is Dictionary<string, object> pq)
                sb.Append("\n  path ").Append(pq["from"]).Append(" -> ").Append(pq["to"]).Append(": ").Append(pq["status"]).Append(" (").Append(pq["length"]).Append("m, ").Append(pq["cornerCount"]).Append(" corners)");
            res["text"] = sb.ToString();
            return res;
        }

        // ---------- 3. Lighting ----------
        static Dictionary<string, object> AuditLighting(int max)
        {
            var lights = FindObjects<Light>();
            var list = new List<object>();
            var issues = new List<object>();
            int realtimeShadowDir = 0;
            foreach (var l in lights.Take(max))
            {
                bool castsRealtimeShadow = l.shadows != LightShadows.None && l.lightmapBakeType != LightmapBakeType.Baked;
                if (l.type == LightType.Directional && castsRealtimeShadow) realtimeShadowDir++;
                list.Add(new Dictionary<string, object>
                {
                    ["path"] = Target.PathOf(l.gameObject),
                    ["type"] = l.type.ToString(),
                    ["bakeType"] = l.lightmapBakeType.ToString(),
                    ["intensity"] = Math.Round(l.intensity, 2),
                    ["color"] = "#" + ColorUtility.ToHtmlStringRGB(l.color),
                    ["shadows"] = l.shadows.ToString(),
                    ["range"] = Math.Round(l.range, 2),
                    ["cullingMask"] = l.cullingMask,
                });
            }
            if (lights.Length == 0 && RenderSettings.ambientIntensity < 0.05f)
                issues.Add("No active Light in scene and very low ambientIntensity");
            if (realtimeShadowDir > 1)
                issues.Add($"{realtimeShadowDir} realtime shadow-casting Directional lights (expensive)");
            int lightmaps = LightmapSettings.lightmaps?.Length ?? 0;
            int probes = LightmapSettings.lightProbes != null ? LightmapSettings.lightProbes.count : 0;

            var sb = new StringBuilder();
            sb.Append("lighting: ").Append(lights.Length).Append(" active light(s) · skybox=").Append(RenderSettings.skybox != null ? RenderSettings.skybox.name : "(none)")
              .Append(" · ambient=").Append(RenderSettings.ambientMode).Append(" · fog=").Append(RenderSettings.fog)
              .Append(" · lightmaps=").Append(lightmaps).Append(" · probes=").Append(probes);
            foreach (Dictionary<string, object> li in list.Take(15))
                sb.Append("\n  ").Append(li["path"]).Append(" [").Append(li["type"]).Append(", ").Append(li["bakeType"]).Append(", I=").Append(li["intensity"]).Append(", shadows=").Append(li["shadows"]).Append(']');
            foreach (string iss in issues) sb.Append("\n  ⚠ ").Append(iss);

            return new Dictionary<string, object>
            {
                ["ok"] = true, ["mode"] = "lighting",
                ["ambientMode"] = RenderSettings.ambientMode.ToString(),
                ["ambientIntensity"] = Math.Round(RenderSettings.ambientIntensity, 2),
                ["skybox"] = RenderSettings.skybox != null ? RenderSettings.skybox.name : null,
                ["fog"] = RenderSettings.fog,
                ["lightmaps"] = lightmaps, ["lightProbes"] = probes,
                ["lights"] = list, ["issues"] = issues, ["text"] = sb.ToString(),
            };
        }

        // ---------- 4. Render Pipeline / URP / Camera Stack / Volumes ----------
        static Dictionary<string, object> AuditRender(int max)
        {
            var rp = GraphicsSettings.currentRenderPipeline;
            string rpName = rp != null ? rp.GetType().Name + " (" + rp.name + ")" : "Built-in Render Pipeline";
            var rpInfo = new Dictionary<string, object> { ["pipeline"] = rpName, ["colorSpace"] = QualitySettings.activeColorSpace.ToString() };
            var features = new List<object>();

            if (rp != null)
            {
                var rt = rp.GetType();
                void TryProp(string name)
                {
                    var p = rt.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                    if (p != null) try { var v = p.GetValue(rp); if (v != null) rpInfo[name] = v is float f ? (object)Math.Round(f, 3) : v.ToString(); } catch (Exception ex) { LabDebug.Swallow("SpatialAudit.Render.prop", ex); }
                }
                foreach (var pn in new[] { "renderScale", "msaaSampleCount", "supportsHDR", "shadowDistance", "shadowCascadeCount", "supportsCameraDepthTexture", "supportsCameraOpaqueTexture" })
                    TryProp(pn);

                // URP RendererFeatures via serialized m_RendererDataList
                try
                {
                    var fList = rt.GetField("m_RendererDataList", BindingFlags.NonPublic | BindingFlags.Instance);
                    if (fList?.GetValue(rp) is Array rdatas)
                    {
                        foreach (var rd in rdatas)
                        {
                            if (rd == null) continue;
                            var rfProp = rd.GetType().GetProperty("rendererFeatures", BindingFlags.Public | BindingFlags.Instance);
                            if (rfProp?.GetValue(rd) is IEnumerable rfList)
                            {
                                foreach (var feat in rfList)
                                {
                                    if (feat == null) continue;
                                    bool active = true;
                                    var ap = feat.GetType().GetProperty("isActive", BindingFlags.Public | BindingFlags.Instance);
                                    if (ap != null) try { active = (bool)ap.GetValue(feat); } catch (Exception ex) { LabDebug.Swallow("SpatialAudit.Render.featureActive", ex); }
                                    features.Add(new Dictionary<string, object>
                                    {
                                        ["renderer"] = (rd as UnityEngine.Object)?.name ?? rd.GetType().Name,
                                        ["feature"] = feat.GetType().Name,
                                        ["name"] = (feat as UnityEngine.Object)?.name ?? "",
                                        ["active"] = active,
                                    });
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) { LabDebug.Swallow("SpatialAudit.Render.features", ex); }
            }

            // Cameras + URP Camera Stack
            var cameras = new List<object>();
            var tUrpCam = AppDomain.CurrentDomain.GetAssemblies()
                .Select(asm => asm.GetType("UnityEngine.Rendering.Universal.UniversalAdditionalCameraData", false))
                .FirstOrDefault(t => t != null);
            foreach (var c in FindObjects<Camera>(includeInactive: true).Take(max))
            {
                var cd = new Dictionary<string, object>
                {
                    ["path"] = Target.PathOf(c.gameObject),
                    ["active"] = c.isActiveAndEnabled,
                    ["depth"] = c.depth,
                    ["clearFlags"] = c.clearFlags.ToString(),
                    ["cullingMask"] = c.cullingMask,
                    ["targetTexture"] = c.targetTexture != null ? c.targetTexture.name : null,
                };
                if (tUrpCam != null && c.TryGetComponent(tUrpCam, out var ucd))
                {
                    try { cd["urpRenderType"] = Convert.ToString(tUrpCam.GetProperty("renderType")?.GetValue(ucd) ?? "", Inv); } catch (Exception ex) { LabDebug.Swallow("SpatialAudit.UrpCam.renderType", ex); }
                    try { cd["postProcessing"] = Convert.ToBoolean(tUrpCam.GetProperty("renderPostProcessing")?.GetValue(ucd) ?? false, Inv); } catch (Exception ex) { LabDebug.Swallow("SpatialAudit.UrpCam.postProcessing", ex); }
                    try { cd["antialiasing"] = Convert.ToString(tUrpCam.GetProperty("antialiasing")?.GetValue(ucd) ?? "", Inv); } catch (Exception ex) { LabDebug.Swallow("SpatialAudit.UrpCam.antialiasing", ex); }
                    try
                    {
                        if (tUrpCam.GetProperty("cameraStack")?.GetValue(ucd) is IEnumerable stack)
                        {
                            var sn = new List<object>();
                            foreach (var oc in stack) if (oc is Camera ocam) sn.Add(Target.PathOf(ocam.gameObject));
                            if (sn.Count > 0) cd["cameraStack"] = sn;
                        }
                    }
                    catch (Exception ex) { LabDebug.Swallow("SpatialAudit.UrpCam.stack", ex); }
                }
                cameras.Add(cd);
            }

            // Post-Processing Volumes (UnityEngine.Rendering.Volume)
            var volumes = new List<object>();
            var tVol = AppDomain.CurrentDomain.GetAssemblies()
                .Select(asm => asm.GetType("UnityEngine.Rendering.Volume", false))
                .FirstOrDefault(t => t != null);
            if (tVol != null)
            {
                foreach (var vo in FindObjects(tVol).Take(max))
                {
                    if (!(vo is Component vc)) continue;
                    bool isGlobal = false; float prio = 0f, weight = 1f;
                    var overrides = new List<object>();
                    try { isGlobal = Convert.ToBoolean(tVol.GetProperty("isGlobal")?.GetValue(vc) ?? false, Inv); } catch (Exception ex) { LabDebug.Swallow("SpatialAudit.Volume.isGlobal", ex); }
                    try { prio = Convert.ToSingle(tVol.GetProperty("priority")?.GetValue(vc) ?? 0f, Inv); } catch (Exception ex) { LabDebug.Swallow("SpatialAudit.Volume.priority", ex); }
                    try { weight = Convert.ToSingle(tVol.GetProperty("weight")?.GetValue(vc) ?? 1f, Inv); } catch (Exception ex) { LabDebug.Swallow("SpatialAudit.Volume.weight", ex); }
                    try
                    {
                        var prof = tVol.GetProperty("sharedProfile")?.GetValue(vc);
                        var comps = prof?.GetType().GetField("components")?.GetValue(prof) as IEnumerable;
                        if (comps != null)
                            foreach (var cmp in comps)
                                if (cmp != null)
                                {
                                    bool active = true;
                                    var ap = cmp.GetType().GetField("active");
                                    if (ap != null) try { active = Convert.ToBoolean(ap.GetValue(cmp), Inv); } catch (Exception ex) { LabDebug.Swallow("SpatialAudit.Volume.compActive", ex); }
                                    if (active) overrides.Add(cmp.GetType().Name);
                                }
                    }
                    catch (Exception ex) { LabDebug.Swallow("SpatialAudit.Volume.profile", ex); }
                    volumes.Add(new Dictionary<string, object>
                    {
                        ["path"] = Target.PathOf(vc.gameObject), ["isGlobal"] = isGlobal,
                        ["priority"] = Math.Round(prio, 1), ["weight"] = Math.Round(weight, 2),
                        ["overrides"] = overrides,
                    });
                }
            }

            var sb = new StringBuilder();
            sb.Append("render: ").Append(rpName).Append(" · colorSpace=").Append(QualitySettings.activeColorSpace)
              .Append(" · ").Append(cameras.Count).Append(" camera(s)");
            if (features.Count > 0) sb.Append(" · ").Append(features.Count).Append(" RendererFeature(s)");
            if (volumes.Count > 0) sb.Append(" · ").Append(volumes.Count).Append(" Volume(s)");
            foreach (Dictionary<string, object> cam in cameras.Take(10))
            {
                sb.Append("\n  cam ").Append(cam["path"]).Append(" depth=").Append(cam["depth"]).Append((bool)cam["active"] ? "" : " (off)");
                if (cam.TryGetValue("urpRenderType", out var ut)) sb.Append(" [").Append(ut).Append(']');
                if (cam.TryGetValue("cameraStack", out var cs) && cs is List<object> csl) sb.Append(" stack=[").Append(string.Join(", ", csl)).Append(']');
            }
            foreach (Dictionary<string, object> v in volumes.Take(8))
                sb.Append("\n  vol ").Append(v["path"]).Append((bool)v["isGlobal"] ? " [Global]" : " [Local]").Append(" prio=").Append(v["priority"]).Append(" overrides=").Append(string.Join(",", (List<object>)v["overrides"]));

            return new Dictionary<string, object>
            {
                ["ok"] = true, ["mode"] = "render",
                ["pipeline"] = rpInfo, ["rendererFeatures"] = features,
                ["cameras"] = cameras, ["volumes"] = volumes, ["text"] = sb.ToString(),
            };
        }

        // ---------- 5. VRAM & Asset Memory Census ----------
        static Dictionary<string, object> AuditVram(int max, bool includeBuiltin)
        {
            long texBytes = 0, rtBytes = 0, meshBytes = 0, audioBytes = 0;
            int texCount = 0, rtCount = 0, meshCount = 0, audioCount = 0;
            var entries = new List<(string kind, string name, string assetPath, long bytes, string detail, string issue)>();

            bool SkipBuiltIn(UnityEngine.Object o, out string ap)
            {
                ap = AssetDatabase.GetAssetPath(o) ?? "";
                if (!includeBuiltin)
                {
                    if (ap.StartsWith("Resources/unity_builtin_extra", StringComparison.OrdinalIgnoreCase) ||
                        ap.StartsWith("Library/unity default resources", StringComparison.OrdinalIgnoreCase) ||
                        ap.StartsWith("Library/unity editor resources", StringComparison.OrdinalIgnoreCase) ||
                        ap.IndexOf("Editor Default Resources", StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                    if (string.IsNullOrEmpty(ap) && (o.hideFlags & HideFlags.HideAndDontSave) == HideFlags.HideAndDontSave)
                        return true;
                }
                return false;
            }

            foreach (var tex in Resources.FindObjectsOfTypeAll<Texture>())
            {
                if (tex == null || SkipBuiltIn(tex, out var ap)) continue;
                long sz = Profiler.GetRuntimeMemorySizeLong(tex);
                if (tex is RenderTexture rt)
                {
                    rtBytes += sz; rtCount++;
                    entries.Add(("RenderTexture", rt.name, ap, sz, $"{rt.width}x{rt.height} {rt.format}", null));
                }
                else
                {
                    texBytes += sz; texCount++;
                    string detail = $"{tex.width}x{tex.height}";
                    string issue = null;
                    if (tex is Texture2D t2)
                    {
                        detail += " " + t2.format;
                        if (t2.isReadable && sz >= 512 * 1024) issue = "Read/Write enabled (2x RAM)";
                        else if ((t2.width > 2048 || t2.height > 2048) && sz >= 4 * 1024 * 1024) issue = "Oversized texture (>2048px)";
                    }
                    entries.Add(("Texture", tex.name, ap, sz, detail, issue));
                }
            }
            foreach (var m in Resources.FindObjectsOfTypeAll<Mesh>())
            {
                if (m == null || SkipBuiltIn(m, out var ap)) continue;
                long sz = Profiler.GetRuntimeMemorySizeLong(m);
                meshBytes += sz; meshCount++;
                string issue = m.isReadable && sz >= 512 * 1024 ? "Read/Write enabled (2x RAM)" : null;
                entries.Add(("Mesh", m.name, ap, sz, $"{m.vertexCount} verts", issue));
            }
            foreach (var ac in Resources.FindObjectsOfTypeAll<AudioClip>())
            {
                if (ac == null || SkipBuiltIn(ac, out var ap)) continue;
                long sz = Profiler.GetRuntimeMemorySizeLong(ac);
                audioBytes += sz; audioCount++;
                string issue = ac.loadType == AudioClipLoadType.DecompressOnLoad && sz >= 2 * 1024 * 1024 ? "DecompressOnLoad >2MB" : null;
                entries.Add(("AudioClip", ac.name, ap, sz, $"{ac.length:0.1}s {ac.loadType}", issue));
            }
            int shaderCount = 0;
            foreach (var sh in Resources.FindObjectsOfTypeAll<Shader>())
            {
                if (sh == null || SkipBuiltIn(sh, out _)) continue;
                shaderCount++;
            }

            entries.Sort((a, b) => b.bytes.CompareTo(a.bytes));
            double Mb(long b) => Math.Round(b / (1024.0 * 1024.0), 2);
            var top = entries.Take(max).Select(e => (object)new Dictionary<string, object>
            {
                ["kind"] = e.kind, ["name"] = e.name, ["asset"] = e.assetPath,
                ["mb"] = Mb(e.bytes), ["bytes"] = e.bytes, ["detail"] = e.detail,
                ["issue"] = e.issue ?? "",
            }).ToList();
            var issues = entries.Where(e => e.issue != null).Take(20).Select(e => (object)$"{e.kind} '{(string.IsNullOrEmpty(e.assetPath) ? e.name : e.assetPath)}' ({Mb(e.bytes)} MB): {e.issue}").ToList();

            var sb = new StringBuilder();
            sb.Append("vram: total=").Append(Mb(texBytes + rtBytes + meshBytes + audioBytes)).Append(" MB")
              .Append(" (Textures=").Append(Mb(texBytes)).Append("MB/").Append(texCount)
              .Append(", RT=").Append(Mb(rtBytes)).Append("MB/").Append(rtCount)
              .Append(", Meshes=").Append(Mb(meshBytes)).Append("MB/").Append(meshCount)
              .Append(", Audio=").Append(Mb(audioBytes)).Append("MB/").Append(audioCount)
              .Append(", Shaders=").Append(shaderCount).Append(')');
            foreach (Dictionary<string, object> t in top.Take(12))
                sb.Append("\n  ").Append(t["mb"]).Append(" MB  [").Append(t["kind"]).Append("] ").Append(string.IsNullOrEmpty((string)t["asset"]) ? t["name"] : t["asset"]).Append("  (").Append(t["detail"]).Append(')');
            foreach (string iss in issues.Take(8)) sb.Append("\n  ⚠ ").Append(iss);

            return new Dictionary<string, object>
            {
                ["ok"] = true, ["mode"] = "vram",
                ["totalsMb"] = new Dictionary<string, object>
                {
                    ["total"] = Mb(texBytes + rtBytes + meshBytes + audioBytes),
                    ["textures"] = Mb(texBytes), ["renderTextures"] = Mb(rtBytes),
                    ["meshes"] = Mb(meshBytes), ["audio"] = Mb(audioBytes),
                },
                ["counts"] = new Dictionary<string, object> { ["textures"] = texCount, ["renderTextures"] = rtCount, ["meshes"] = meshCount, ["audio"] = audioCount, ["shaders"] = shaderCount },
                ["top"] = top, ["issues"] = issues, ["text"] = sb.ToString(),
            };
        }

        static bool TryResolveWorldPos(object raw, out Vector3 pos, out string label)
        {
            pos = Vector3.zero; label = "";
            if (raw is List<object> arr && arr.Count >= 3)
            {
                pos = new Vector3(Convert.ToSingle(arr[0], Inv), Convert.ToSingle(arr[1], Inv), Convert.ToSingle(arr[2], Inv));
                label = FmtV3(pos);
                return true;
            }
            if (raw is string path && !string.IsNullOrEmpty(path))
            {
                try
                {
                    using (var t = Target.Open(new Dictionary<string, object>(), false))
                    {
                        var go = t.Find(path);
                        pos = go.transform.position;
                        label = Target.PathOf(go);
                        return true;
                    }
                }
                catch (Exception ex) { LabDebug.Swallow("SpatialAudit.TryResolveWorldPos", ex); }
            }
            return false;
        }

        static List<object> Vec3List(Vector3 v) => new List<object> { Math.Round(v.x, 3), Math.Round(v.y, 3), Math.Round(v.z, 3) };
        static string FmtV3(Vector3 v) => $"({v.x:0.##}, {v.y:0.##}, {v.z:0.##})";
    }
}
