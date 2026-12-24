// PhysicsDebug: truy vấn không gian 3D/2D (Raycast / SphereCast / OverlapSphere / CircleCast / OverlapCircle)
// và chẩn đoán va chạm whyNoCollision: [pathA, pathB] qua reflection (không phụ thuộc cứng Physics/Physics2D module).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace UnityLab
{
    internal static class PhysicsDebug
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        static Type Phys3D => Type.GetType("UnityEngine.Physics, UnityEngine.PhysicsModule");
        static Type Col3D => Type.GetType("UnityEngine.Collider, UnityEngine.PhysicsModule");
        static Type Rb3D => Type.GetType("UnityEngine.Rigidbody, UnityEngine.PhysicsModule");
        static Type Qti3D => Type.GetType("UnityEngine.QueryTriggerInteraction, UnityEngine.PhysicsModule");

        static Type Phys2D => Type.GetType("UnityEngine.Physics2D, UnityEngine.Physics2DModule");
        static Type Col2D => Type.GetType("UnityEngine.Collider2D, UnityEngine.Physics2DModule");
        static Type Rb2D => Type.GetType("UnityEngine.Rigidbody2D, UnityEngine.Physics2DModule");

        public static Dictionary<string, object> SpatialQuery(Dictionary<string, object> a)
        {
            var origList = a.TryGetValue("origin", out var ov) ? ov as List<object> : null;
            if (origList == null || origList.Count < 2)
                return Commands.Err("spatial hit requires origin: [x, y] or [x, y, z]");

            bool is2D = a.TryGetValue("is2D", out var v2d) && v2d != null
                ? AsBool(v2d)
                : origList.Count == 2;
            Vector3 origin = new Vector3(
                Convert.ToSingle(origList[0], Inv),
                Convert.ToSingle(origList[1], Inv),
                origList.Count >= 3 ? Convert.ToSingle(origList[2], Inv) : 0f);

            Vector3? dir = null;
            if (a.TryGetValue("dir", out var dv) && dv is List<object> dl && dl.Count >= 2)
            {
                var raw = new Vector3(
                    Convert.ToSingle(dl[0], Inv),
                    Convert.ToSingle(dl[1], Inv),
                    dl.Count >= 3 ? Convert.ToSingle(dl[2], Inv) : 0f);
                if (raw.sqrMagnitude < 1e-8f) return Commands.Err("spatial hit dir cannot be zero");
                dir = raw.normalized;
            }

            float radius = a.TryGetValue("radius", out var rv) && rv != null ? Convert.ToSingle(rv, Inv) : 0f;
            float maxDist = a.TryGetValue("maxDist", out var mdv) && mdv != null ? Convert.ToSingle(mdv, Inv) : 1000f;
            if (maxDist <= 0f) maxDist = 1000f;
            int layerMask = ParseLayerMask(a.TryGetValue("layerMask", out var lmv) ? lmv : null);
            bool includeTriggers = !a.TryGetValue("triggers", out var trv) || trv == null || AsBool(trv);

            if (!dir.HasValue && radius <= 0f)
                return Commands.Err("spatial hit requires dir: [dx,dy(,dz)] (raycast/cast) and/or radius > 0 (overlap/spherecast)");

            var hits = new List<object>();
            string queryKind;
            if (is2D)
            {
                if (Phys2D == null) return Commands.Err("UnityEngine.Physics2DModule is not available in this project");
                var o2 = new Vector2(origin.x, origin.y);
                if (dir.HasValue && radius > 0f)
                {
                    queryKind = "circlecast";
                    if (!Try2DCastWithContactFilter(hits, "CircleCast", o2, radius, new Vector2(dir.Value.x, dir.Value.y), maxDist, layerMask, includeTriggers))
                        Collect2DCast(hits, "CircleCastAll", new object[] { o2, radius, new Vector2(dir.Value.x, dir.Value.y), maxDist, layerMask },
                            new[] { typeof(Vector2), typeof(float), typeof(Vector2), typeof(float), typeof(int) }, includeTriggers);
                }
                else if (dir.HasValue)
                {
                    queryKind = "raycast";
                    if (!Try2DCastWithContactFilter(hits, "Raycast", o2, 0f, new Vector2(dir.Value.x, dir.Value.y), maxDist, layerMask, includeTriggers))
                        Collect2DCast(hits, "RaycastAll", new object[] { o2, new Vector2(dir.Value.x, dir.Value.y), maxDist, layerMask },
                            new[] { typeof(Vector2), typeof(Vector2), typeof(float), typeof(int) }, includeTriggers);
                }
                else
                {
                    queryKind = "overlap";
                    if (!Try2DOverlapWithContactFilter(hits, o2, radius, layerMask, includeTriggers))
                    {
                        var pQht = Phys2D.GetProperty("queriesHitTriggers");
                        bool prevQht = pQht != null && (bool)pQht.GetValue(null);
                        if (pQht != null && prevQht != includeTriggers) pQht.SetValue(null, includeTriggers);
                        try
                        {
                            var m = Phys2D.GetMethod("OverlapCircleAll", new[] { typeof(Vector2), typeof(float), typeof(int) });
                            if (m?.Invoke(null, new object[] { o2, radius, layerMask }) is Array arr)
                            {
                                foreach (var cObj in arr)
                                {
                                    var col = cObj as Component;
                                    if (col == null) continue;
                                    bool trig = ReadBool(col, "isTrigger");
                                    if (!includeTriggers && trig) continue;
                                    hits.Add(MakeColliderHit("2d", col, trig, null, null, null));
                                }
                            }
                        }
                        finally
                        {
                            if (pQht != null && prevQht != includeTriggers) pQht.SetValue(null, prevQht);
                        }
                    }
                }
            }
            else
            {
                if (Phys3D == null) return Commands.Err("UnityEngine.PhysicsModule is not available in this project");
                object qti = Qti3D != null ? Enum.ToObject(Qti3D, includeTriggers ? 2 : 1) : null; // 2=Collide, 1=Ignore
                if (dir.HasValue && radius > 0f)
                {
                    queryKind = "spherecast";
                    var m = Qti3D != null
                        ? Phys3D.GetMethod("SphereCastAll", new[] { typeof(Vector3), typeof(float), typeof(Vector3), typeof(float), typeof(int), Qti3D })
                        : Phys3D.GetMethod("SphereCastAll", new[] { typeof(Vector3), typeof(float), typeof(Vector3), typeof(float), typeof(int) });
                    var args = Qti3D != null
                        ? new object[] { origin, radius, dir.Value, maxDist, layerMask, qti }
                        : new object[] { origin, radius, dir.Value, maxDist, layerMask };
                    Collect3DCast(hits, m?.Invoke(null, args) as Array);
                }
                else if (dir.HasValue)
                {
                    queryKind = "raycast";
                    var m = Qti3D != null
                        ? Phys3D.GetMethod("RaycastAll", new[] { typeof(Vector3), typeof(Vector3), typeof(float), typeof(int), Qti3D })
                        : Phys3D.GetMethod("RaycastAll", new[] { typeof(Vector3), typeof(Vector3), typeof(float), typeof(int) });
                    var args = Qti3D != null
                        ? new object[] { origin, dir.Value, maxDist, layerMask, qti }
                        : new object[] { origin, dir.Value, maxDist, layerMask };
                    Collect3DCast(hits, m?.Invoke(null, args) as Array);
                }
                else
                {
                    queryKind = "overlap";
                    var m = Qti3D != null
                        ? Phys3D.GetMethod("OverlapSphere", new[] { typeof(Vector3), typeof(float), typeof(int), Qti3D })
                        : Phys3D.GetMethod("OverlapSphere", new[] { typeof(Vector3), typeof(float), typeof(int) });
                    var args = Qti3D != null
                        ? new object[] { origin, radius, layerMask, qti }
                        : new object[] { origin, radius, layerMask };
                    if (m?.Invoke(null, args) is Array arr)
                    {
                        foreach (var cObj in arr)
                        {
                            var col = cObj as Component;
                            if (col == null) continue;
                            bool trig = ReadBool(col, "isTrigger");
                            hits.Add(MakeColliderHit("3d", col, trig, null, null, null));
                        }
                    }
                }
            }

            hits.Sort((x, y) =>
            {
                var dx = x as Dictionary<string, object>;
                var dy = y as Dictionary<string, object>;
                double da = dx != null && dx.TryGetValue("distance", out var va) ? Convert.ToDouble(va, Inv) : double.MaxValue;
                double db = dy != null && dy.TryGetValue("distance", out var vb) ? Convert.ToDouble(vb, Inv) : double.MaxValue;
                int cmp = da.CompareTo(db);
                if (cmp != 0) return cmp;
                return string.CompareOrdinal(dx?["path"] as string ?? "", dy?["path"] as string ?? "");
            });

            var fields = ParseFields(a);
            if (fields != null)
            {
                var filtered = new List<object>(hits.Count);
                foreach (var h in hits)
                {
                    if (h is Dictionary<string, object> row)
                    {
                        var nr = new Dictionary<string, object>(StringComparer.Ordinal);
                        foreach (var kv in row)
                            if (fields.Contains(kv.Key)) nr[kv.Key] = kv.Value;
                        filtered.Add(nr);
                    }
                    else filtered.Add(h);
                }
                hits = filtered;
            }

            var res = new Dictionary<string, object>
            {
                ["ok"] = true,
                ["mode"] = "spatial",
                ["kind"] = is2D ? "2d" : "3d",
                ["query"] = queryKind,
                ["origin"] = is2D
                    ? new List<object> { Math.Round(origin.x, 3), Math.Round(origin.y, 3) }
                    : new List<object> { Math.Round(origin.x, 3), Math.Round(origin.y, 3), Math.Round(origin.z, 3) },
                ["layerMask"] = layerMask,
                ["count"] = hits.Count,
                ["physicsHits"] = hits,
            };
            if (dir.HasValue)
                res["dir"] = is2D
                    ? new List<object> { Math.Round(dir.Value.x, 3), Math.Round(dir.Value.y, 3) }
                    : new List<object> { Math.Round(dir.Value.x, 3), Math.Round(dir.Value.y, 3), Math.Round(dir.Value.z, 3) };
            if (radius > 0f) res["radius"] = Math.Round(radius, 3);
            if (dir.HasValue) res["maxDist"] = Math.Round(maxDist, 3);
            return res;
        }

        static void Collect3DCast(List<object> hits, Array arr)
        {
            if (arr == null) return;
            foreach (var item in arr)
            {
                var ht = item.GetType();
                var col = ht.GetProperty("collider")?.GetValue(item) as Component;
                if (col == null) continue;
                float dist = Convert.ToSingle(ht.GetProperty("distance")?.GetValue(item) ?? 0f, Inv);
                var pt = (Vector3)(ht.GetProperty("point")?.GetValue(item) ?? Vector3.zero);
                var nrm = (Vector3)(ht.GetProperty("normal")?.GetValue(item) ?? Vector3.zero);
                hits.Add(MakeColliderHit("3d", col, ReadBool(col, "isTrigger"), dist,
                    new List<object> { Math.Round(pt.x, 3), Math.Round(pt.y, 3), Math.Round(pt.z, 3) },
                    new List<object> { Math.Round(nrm.x, 3), Math.Round(nrm.y, 3), Math.Round(nrm.z, 3) }));
            }
        }

        static object BuildContactFilter2D(Type tFilter, int layerMask, bool includeTriggers)
        {
            var filter = Activator.CreateInstance(tFilter);
            tFilter.GetField("useTriggers")?.SetValue(filter, includeTriggers);
            tFilter.GetProperty("useTriggers")?.SetValue(filter, includeTriggers);
            var mSetMask = tFilter.GetMethod("SetLayerMask", new[] { typeof(LayerMask) });
            if (mSetMask != null) mSetMask.Invoke(filter, new object[] { (LayerMask)layerMask });
            else
            {
                tFilter.GetField("useLayerMask")?.SetValue(filter, true);
                tFilter.GetProperty("useLayerMask")?.SetValue(filter, true);
                tFilter.GetField("layerMask")?.SetValue(filter, (LayerMask)layerMask);
                tFilter.GetProperty("layerMask")?.SetValue(filter, (LayerMask)layerMask);
            }
            return filter;
        }

        static bool Try2DCastWithContactFilter(List<object> hits, string methodName, Vector2 origin, float radius, Vector2 dir, float maxDist, int layerMask, bool includeTriggers)
        {
            try
            {
                var tFilter = Type.GetType("UnityEngine.ContactFilter2D, UnityEngine.Physics2DModule");
                var tHit2D = Type.GetType("UnityEngine.RaycastHit2D, UnityEngine.Physics2DModule");
                if (Phys2D == null || tFilter == null || tHit2D == null) return false;
                var listType = typeof(List<>).MakeGenericType(tHit2D);
                var sig = radius > 0f
                    ? new[] { typeof(Vector2), typeof(float), typeof(Vector2), tFilter, listType, typeof(float) }
                    : new[] { typeof(Vector2), typeof(Vector2), tFilter, listType, typeof(float) };
                var m = Phys2D.GetMethod(methodName, sig);
                if (m == null) return false;

                var filter = BuildContactFilter2D(tFilter, layerMask, includeTriggers);
                var results = (IList)Activator.CreateInstance(listType);
                var callArgs = radius > 0f
                    ? new object[] { origin, radius, dir, filter, results, maxDist }
                    : new object[] { origin, dir, filter, results, maxDist };
                m.Invoke(null, callArgs);
                foreach (var item in results)
                {
                    var col = tHit2D.GetProperty("collider")?.GetValue(item) as Component;
                    if (col == null) continue;
                    bool trig = ReadBool(col, "isTrigger");
                    if (!includeTriggers && trig) continue;
                    float dist = Convert.ToSingle(tHit2D.GetProperty("distance")?.GetValue(item) ?? 0f, Inv);
                    var pt = (Vector2)(tHit2D.GetProperty("point")?.GetValue(item) ?? Vector2.zero);
                    var nrm = (Vector2)(tHit2D.GetProperty("normal")?.GetValue(item) ?? Vector2.zero);
                    hits.Add(MakeColliderHit("2d", col, trig, dist,
                        new List<object> { Math.Round(pt.x, 3), Math.Round(pt.y, 3) },
                        new List<object> { Math.Round(nrm.x, 3), Math.Round(nrm.y, 3) }));
                }
                return true;
            }
            catch (Exception ex) { LabDebug.Swallow("PhysicsDebug.Try2DCastWithContactFilter", ex); return false; }
        }

        static bool Try2DOverlapWithContactFilter(List<object> hits, Vector2 origin, float radius, int layerMask, bool includeTriggers)
        {
            try
            {
                var tFilter = Type.GetType("UnityEngine.ContactFilter2D, UnityEngine.Physics2DModule");
                if (Phys2D == null || tFilter == null || Col2D == null) return false;
                var listType = typeof(List<>).MakeGenericType(Col2D);
                var m = Phys2D.GetMethod("OverlapCircle", new[] { typeof(Vector2), typeof(float), tFilter, listType });
                if (m == null) return false;

                var filter = BuildContactFilter2D(tFilter, layerMask, includeTriggers);
                var results = (IList)Activator.CreateInstance(listType);
                m.Invoke(null, new object[] { origin, radius, filter, results });
                foreach (var cObj in results)
                {
                    var col = cObj as Component;
                    if (col == null) continue;
                    bool trig = ReadBool(col, "isTrigger");
                    if (!includeTriggers && trig) continue;
                    hits.Add(MakeColliderHit("2d", col, trig, null, null, null));
                }
                return true;
            }
            catch (Exception ex) { LabDebug.Swallow("PhysicsDebug.Try2DOverlapWithContactFilter", ex); return false; }
        }

        static void Collect2DCast(List<object> hits, string methodName, object[] args, Type[] sig, bool includeTriggers)
        {
            var m = Phys2D?.GetMethod(methodName, sig);
            if (m == null) return;
            var pQht = Phys2D.GetProperty("queriesHitTriggers");
            bool prevQht = pQht != null && (bool)pQht.GetValue(null);
            if (pQht != null && prevQht != includeTriggers) pQht.SetValue(null, includeTriggers);
            try
            {
                if (!(m.Invoke(null, args) is Array arr)) return;
                foreach (var item in arr)
                {
                    var ht = item.GetType();
                    var col = ht.GetProperty("collider")?.GetValue(item) as Component;
                    if (col == null) continue;
                    bool trig = ReadBool(col, "isTrigger");
                    if (!includeTriggers && trig) continue;
                    float dist = Convert.ToSingle(ht.GetProperty("distance")?.GetValue(item) ?? 0f, Inv);
                    var pt = (Vector2)(ht.GetProperty("point")?.GetValue(item) ?? Vector2.zero);
                    var nrm = (Vector2)(ht.GetProperty("normal")?.GetValue(item) ?? Vector2.zero);
                    hits.Add(MakeColliderHit("2d", col, trig, dist,
                        new List<object> { Math.Round(pt.x, 3), Math.Round(pt.y, 3) },
                        new List<object> { Math.Round(nrm.x, 3), Math.Round(nrm.y, 3) }));
                }
            }
            finally
            {
                if (pQht != null && prevQht != includeTriggers) pQht.SetValue(null, prevQht);
            }
        }

        static Dictionary<string, object> MakeColliderHit(string kind, Component col, bool isTrigger, float? dist, List<object> point, List<object> normal)
        {
            var d = new Dictionary<string, object>
            {
                ["kind"] = kind,
                ["path"] = Target.PathOf(col.gameObject),
                ["collider"] = col.GetType().Name,
                ["isTrigger"] = isTrigger,
                ["layer"] = LayerMask.LayerToName(col.gameObject.layer),
            };
            if (dist.HasValue) d["distance"] = Math.Round(dist.Value, 3);
            if (point != null) d["point"] = point;
            if (normal != null) d["normal"] = normal;
            return d;
        }

        // ---------- whyNoCollision: [pathA, pathB] ----------

        sealed class BodyInfo
        {
            public GameObject Go;
            public string Path;
            public bool Active;
            public int Layer;
            public string LayerName;
            public List<Component> All3D = new List<Component>(), Active3D = new List<Component>();
            public List<Component> All2D = new List<Component>(), Active2D = new List<Component>();
            public Component Rb3D, Rb2D;
            public bool Rb3DKinematic;
            public string Rb2DBodyType;
            public bool Rb2DFullKinematic;
            public bool HasBounds3D, HasBounds2D;
            public Bounds Bounds3D, Bounds2D;

            public bool AnyTrigger3D => Active3D.Any(c => ReadBool(c, "isTrigger"));
            public bool AnySolid3D => Active3D.Any(c => !ReadBool(c, "isTrigger"));
            public bool AnyTrigger2D => Active2D.Any(c => ReadBool(c, "isTrigger"));
            public bool AnySolid2D => Active2D.Any(c => !ReadBool(c, "isTrigger"));

            public Dictionary<string, object> ToDict() => new Dictionary<string, object>
            {
                ["path"] = Path,
                ["activeInHierarchy"] = Active,
                ["layer"] = LayerName + " (" + Layer + ")",
                ["colliders3D"] = Active3D.Select(c => (object)(c.GetType().Name + (ReadBool(c, "isTrigger") ? " [trigger]" : ""))).ToList(),
                ["colliders2D"] = Active2D.Select(c => (object)(c.GetType().Name + (ReadBool(c, "isTrigger") ? " [trigger]" : ""))).ToList(),
                ["rigidbody3D"] = Rb3D == null ? null : (Rb3DKinematic ? "kinematic" : "dynamic"),
                ["rigidbody2D"] = Rb2D == null ? null : Rb2DBodyType,
            };
        }

        static BodyInfo InspectBody(GameObject go)
        {
            var info = new BodyInfo
            {
                Go = go,
                Path = Target.PathOf(go),
                Active = go.activeInHierarchy,
                Layer = go.layer,
                LayerName = LayerMask.LayerToName(go.layer),
            };
            if (Col3D != null)
            {
                var pEn = Col3D.GetProperty("enabled");
                var pBounds = Col3D.GetProperty("bounds");
                foreach (var c in go.GetComponentsInChildren(Col3D, true))
                {
                    if (c == null) continue;
                    info.All3D.Add(c);
                    if (c.gameObject.activeInHierarchy && (pEn == null || (bool)pEn.GetValue(c)))
                    {
                        info.Active3D.Add(c);
                        if (pBounds != null && pBounds.GetValue(c) is Bounds b)
                        {
                            if (!info.HasBounds3D) { info.Bounds3D = b; info.HasBounds3D = true; }
                            else info.Bounds3D.Encapsulate(b);
                        }
                    }
                }
            }
            if (Rb3D != null)
            {
                info.Rb3D = go.GetComponentInParent(Rb3D, true);
                if (info.Rb3D != null) info.Rb3DKinematic = ReadBool(info.Rb3D, "isKinematic");
            }
            if (Col2D != null)
            {
                var pEn = Col2D.GetProperty("enabled");
                var pBounds = Col2D.GetProperty("bounds");
                foreach (var c in go.GetComponentsInChildren(Col2D, true))
                {
                    if (c == null) continue;
                    info.All2D.Add(c);
                    if (c.gameObject.activeInHierarchy && (pEn == null || (bool)pEn.GetValue(c)))
                    {
                        info.Active2D.Add(c);
                        if (pBounds != null && pBounds.GetValue(c) is Bounds b)
                        {
                            if (!info.HasBounds2D) { info.Bounds2D = b; info.HasBounds2D = true; }
                            else info.Bounds2D.Encapsulate(b);
                        }
                    }
                }
            }
            if (Rb2D != null)
            {
                info.Rb2D = go.GetComponentInParent(Rb2D, true);
                if (info.Rb2D != null)
                {
                    var bt = Rb2D.GetProperty("bodyType")?.GetValue(info.Rb2D);
                    info.Rb2DBodyType = bt != null ? bt.ToString() : "Dynamic";
                    info.Rb2DFullKinematic = ReadBool(info.Rb2D, "useFullKinematicContacts");
                }
            }
            return info;
        }

        public static Dictionary<string, object> WhyNoCollision(Dictionary<string, object> a, object spec)
        {
            string pathA = null, pathB = null;
            if (spec is List<object> l && l.Count >= 2)
            {
                pathA = Convert.ToString(l[0], Inv);
                pathB = Convert.ToString(l[1], Inv);
            }
            else if (spec is Dictionary<string, object> d)
            {
                pathA = d.TryGetValue("a", out var av) ? Convert.ToString(av, Inv) : null;
                pathB = d.TryGetValue("b", out var bv) ? Convert.ToString(bv, Inv) : null;
            }
            if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB))
                return Commands.Err("whyNoCollision requires [pathA, pathB] or { a: pathA, b: pathB }");

            BodyInfo infoA, infoB;
            using (var t = Target.Open(a, false))
            {
                infoA = InspectBody(t.Find(pathA));
                infoB = InspectBody(t.Find(pathB));
            }

            var reasons = new List<object>();
            bool layerIgnored = false;
            bool canCollide = false;
            bool canTrigger = false;
            bool overlapping = false;
            double? boundsGap = null;
            string dim = "none";

            if (!infoA.Active) reasons.Add($"'{infoA.Path}' is inactive in hierarchy");
            if (!infoB.Active) reasons.Add($"'{infoB.Path}' is inactive in hierarchy");
            if (infoA.Go == infoB.Go) reasons.Add("both paths refer to the same GameObject");

            bool a3 = infoA.All3D.Count > 0, b3 = infoB.All3D.Count > 0;
            bool a2 = infoA.All2D.Count > 0, b2 = infoB.All2D.Count > 0;
            bool both3D = a3 && b3;
            bool both2D = a2 && b2;

            if (both3D) dim = "3d";
            else if (both2D) dim = "2d";
            else if ((a3 && b2) || (a2 && b3))
            {
                dim = "mixed";
                reasons.Add("dimension mismatch: 3D Collider cannot collide with 2D Collider2D (Physics and Physics2D are separate worlds)");
            }
            else
            {
                if (!a3 && !a2) reasons.Add($"'{infoA.Path}' has no Collider or Collider2D (on itself or children)");
                if (!b3 && !b2) reasons.Add($"'{infoB.Path}' has no Collider or Collider2D (on itself or children)");
            }

            if (dim == "3d")
            {
                if (infoA.Active3D.Count == 0) reasons.Add($"'{infoA.Path}' has {infoA.All3D.Count} 3D Collider(s), but none are active & enabled");
                if (infoB.Active3D.Count == 0) reasons.Add($"'{infoB.Path}' has {infoB.All3D.Count} 3D Collider(s), but none are active & enabled");

                var mIgn = Phys3D?.GetMethod("GetIgnoreLayerCollision", new[] { typeof(int), typeof(int) });
                bool anyAllowedLayerPair = false, anySolidPair = false, anyTriggerPair = false;
                string firstIgnoredPair = null;
                if (infoA.Active3D.Count > 0 && infoB.Active3D.Count > 0)
                {
                    foreach (var cA in infoA.Active3D)
                    {
                        int lA = cA.gameObject.layer;
                        bool trigA = ReadBool(cA, "isTrigger");
                        foreach (var cB in infoB.Active3D)
                        {
                            int lB = cB.gameObject.layer;
                            bool trigB = ReadBool(cB, "isTrigger");
                            bool ign = mIgn != null && (bool)mIgn.Invoke(null, new object[] { lA, lB });
                            if (ign)
                            {
                                if (firstIgnoredPair == null)
                                    firstIgnoredPair = $"'{LayerMask.LayerToName(lA)}' ({lA}) vs '{LayerMask.LayerToName(lB)}' ({lB})";
                                continue;
                            }
                            anyAllowedLayerPair = true;
                            if (trigA || trigB) anyTriggerPair = true;
                            else anySolidPair = true;
                        }
                    }
                    if (!anyAllowedLayerPair)
                    {
                        layerIgnored = true;
                        reasons.Add("Physics layer matrix ignores " + (firstIgnoredPair ?? $"'{infoA.LayerName}' ({infoA.Layer}) vs '{infoB.LayerName}' ({infoB.Layer})"));
                    }
                    else if (firstIgnoredPair != null)
                    {
                        reasons.Add("some child collider layers are ignored by Physics layer matrix (" + firstIgnoredPair + ")");
                    }
                }
                else if (mIgn != null && (bool)mIgn.Invoke(null, new object[] { infoA.Layer, infoB.Layer }))
                {
                    layerIgnored = true;
                    reasons.Add($"Physics layer matrix ignores '{infoA.LayerName}' ({infoA.Layer}) vs '{infoB.LayerName}' ({infoB.Layer})");
                }

                bool anyRb = infoA.Rb3D != null || infoB.Rb3D != null;
                bool anyDynamicRb = (infoA.Rb3D != null && !infoA.Rb3DKinematic) || (infoB.Rb3D != null && !infoB.Rb3DKinematic);
                if (!anyRb)
                    reasons.Add("neither object (nor an ancestor) has a Rigidbody — Unity 3D requires at least one Rigidbody for OnCollision* or OnTrigger*");
                else if (!anyDynamicRb && !infoA.AnyTrigger3D && !infoB.AnyTrigger3D)
                    reasons.Add("only kinematic Rigidbody present and neither collider is a trigger — kinematic vs kinematic/static does NOT fire OnCollisionEnter (make one non-kinematic or set isTrigger = true)");

                bool sameRb = infoA.Rb3D != null && infoA.Rb3D == infoB.Rb3D;
                if (sameRb) reasons.Add("both colliders belong to the same Rigidbody (compound collider ignores self-collision)");

                bool baseOk = infoA.Active && infoB.Active && infoA.Active3D.Count > 0 && infoB.Active3D.Count > 0 && !layerIgnored && anyRb && !sameRb;
                canCollide = baseOk && anySolidPair && anyDynamicRb;
                canTrigger = baseOk && anyTriggerPair;
                if (canTrigger && !canCollide)
                    reasons.Add("one or both colliders have isTrigger = true -> fires OnTriggerEnter/Stay/Exit instead of OnCollisionEnter/Stay/Exit");

                if (infoA.HasBounds3D && infoB.HasBounds3D)
                {
                    overlapping = infoA.Bounds3D.Intersects(infoB.Bounds3D);
                    boundsGap = overlapping ? 0.0 : Math.Round(BoundsDistance(infoA.Bounds3D, infoB.Bounds3D), 3);
                    if (!overlapping)
                        reasons.Add($"collider bounds are currently separated by {boundsGap.Value.ToString("0.###", Inv)} units (not touching right now)");
                }
            }
            else if (dim == "2d")
            {
                if (infoA.Active2D.Count == 0) reasons.Add($"'{infoA.Path}' has {infoA.All2D.Count} Collider2D(s), but none are active & enabled");
                if (infoB.Active2D.Count == 0) reasons.Add($"'{infoB.Path}' has {infoB.All2D.Count} Collider2D(s), but none are active & enabled");

                var mIgn = Phys2D?.GetMethod("GetIgnoreLayerCollision", new[] { typeof(int), typeof(int) });
                bool anyAllowedLayerPair = false, anySolidPair = false, anyTriggerPair = false;
                string firstIgnoredPair = null;
                if (infoA.Active2D.Count > 0 && infoB.Active2D.Count > 0)
                {
                    foreach (var cA in infoA.Active2D)
                    {
                        int lA = cA.gameObject.layer;
                        bool trigA = ReadBool(cA, "isTrigger");
                        foreach (var cB in infoB.Active2D)
                        {
                            int lB = cB.gameObject.layer;
                            bool trigB = ReadBool(cB, "isTrigger");
                            bool ign = mIgn != null && (bool)mIgn.Invoke(null, new object[] { lA, lB });
                            if (ign)
                            {
                                if (firstIgnoredPair == null)
                                    firstIgnoredPair = $"'{LayerMask.LayerToName(lA)}' ({lA}) vs '{LayerMask.LayerToName(lB)}' ({lB})";
                                continue;
                            }
                            anyAllowedLayerPair = true;
                            if (trigA || trigB) anyTriggerPair = true;
                            else anySolidPair = true;
                        }
                    }
                    if (!anyAllowedLayerPair)
                    {
                        layerIgnored = true;
                        reasons.Add("Physics2D layer matrix ignores " + (firstIgnoredPair ?? $"'{infoA.LayerName}' ({infoA.Layer}) vs '{infoB.LayerName}' ({infoB.Layer})"));
                    }
                    else if (firstIgnoredPair != null)
                    {
                        reasons.Add("some child collider2D layers are ignored by Physics2D layer matrix (" + firstIgnoredPair + ")");
                    }
                }
                else if (mIgn != null && (bool)mIgn.Invoke(null, new object[] { infoA.Layer, infoB.Layer }))
                {
                    layerIgnored = true;
                    reasons.Add($"Physics2D layer matrix ignores '{infoA.LayerName}' ({infoA.Layer}) vs '{infoB.LayerName}' ({infoB.Layer})");
                }

                bool anyRb = infoA.Rb2D != null || infoB.Rb2D != null;
                bool anyDynamic = (infoA.Rb2D != null && infoA.Rb2DBodyType == "Dynamic") || (infoB.Rb2D != null && infoB.Rb2DBodyType == "Dynamic");
                bool anyFullKin = (infoA.Rb2D != null && infoA.Rb2DBodyType == "Kinematic" && infoA.Rb2DFullKinematic)
                               || (infoB.Rb2D != null && infoB.Rb2DBodyType == "Kinematic" && infoB.Rb2DFullKinematic);
                bool anyNonStatic = (infoA.Rb2D != null && infoA.Rb2DBodyType != "Static") || (infoB.Rb2D != null && infoB.Rb2DBodyType != "Static");
                if (!anyRb)
                    reasons.Add("neither object (nor an ancestor) has a Rigidbody2D — Unity 2D requires at least one Rigidbody2D for collision/trigger callbacks");
                else if (!anyNonStatic)
                    reasons.Add("both Rigidbody2D components are Static — two Static bodies never collide or trigger");
                else if (!anyDynamic && !anyFullKin && !infoA.AnyTrigger2D && !infoB.AnyTrigger2D)
                    reasons.Add("no Dynamic Rigidbody2D (and useFullKinematicContacts is false) — Kinematic vs Kinematic/Static does not fire OnCollisionEnter2D");

                bool sameRb = infoA.Rb2D != null && infoA.Rb2D == infoB.Rb2D;
                if (sameRb) reasons.Add("both Collider2Ds belong to the same Rigidbody2D");

                bool baseOk = infoA.Active && infoB.Active && infoA.Active2D.Count > 0 && infoB.Active2D.Count > 0 && !layerIgnored && anyRb && anyNonStatic && !sameRb;
                canCollide = baseOk && anySolidPair && (anyDynamic || anyFullKin);
                canTrigger = baseOk && anyTriggerPair;
                if (canTrigger && !canCollide)
                    reasons.Add("one or both Collider2Ds have isTrigger = true -> fires OnTriggerEnter2D instead of OnCollisionEnter2D");

                if (infoA.HasBounds2D && infoB.HasBounds2D)
                {
                    var ba = new Bounds(new Vector3(infoA.Bounds2D.center.x, infoA.Bounds2D.center.y, 0f), new Vector3(infoA.Bounds2D.size.x, infoA.Bounds2D.size.y, 1f));
                    var bb = new Bounds(new Vector3(infoB.Bounds2D.center.x, infoB.Bounds2D.center.y, 0f), new Vector3(infoB.Bounds2D.size.x, infoB.Bounds2D.size.y, 1f));
                    overlapping = ba.Intersects(bb);
                    boundsGap = overlapping ? 0.0 : Math.Round(BoundsDistance(ba, bb), 3);
                    if (!overlapping)
                        reasons.Add($"2D collider bounds are currently separated by {boundsGap.Value.ToString("0.###", Inv)} units (not touching right now)");
                }
            }

            var sb = new StringBuilder();
            sb.Append($"whyNoCollision [{dim}]: {infoA.Path} <-> {infoB.Path}\n");
            sb.Append($"  canCollide={canCollide} · canTrigger={canTrigger} · layerIgnored={layerIgnored} · overlapping={overlapping}");
            if (boundsGap.HasValue && !overlapping) sb.Append($" (gap {boundsGap.Value.ToString("0.###", Inv)})");
            sb.Append('\n');
            if (reasons.Count == 0) sb.Append("  no physics blockers found (colliders are active, compatible, and overlapping)");
            else foreach (var r in reasons) sb.Append("  - ").Append(r).Append('\n');

            var res = new Dictionary<string, object>
            {
                ["ok"] = true,
                ["mode"] = "whyNoCollision",
                ["dimension"] = dim,
                ["a"] = infoA.ToDict(),
                ["b"] = infoB.ToDict(),
                ["layerCollisionIgnored"] = layerIgnored,
                ["canCollide"] = canCollide,
                ["canTrigger"] = canTrigger,
                ["currentlyOverlapping"] = overlapping,
                ["reasons"] = reasons,
                ["text"] = sb.ToString().TrimEnd(),
            };
            if (boundsGap.HasValue) res["boundsGap"] = boundsGap.Value;
            return res;
        }

        static double BoundsDistance(Bounds a, Bounds b)
        {
            float dx = Math.Max(0f, Math.Max(a.min.x - b.max.x, b.min.x - a.max.x));
            float dy = Math.Max(0f, Math.Max(a.min.y - b.max.y, b.min.y - a.max.y));
            float dz = Math.Max(0f, Math.Max(a.min.z - b.max.z, b.min.z - a.max.z));
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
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

        static int ParseLayerMask(object val)
        {
            if (val == null) return ~0;
            if (val is long lv) return (int)lv;
            if (val is int iv) return iv;
            if (val is double d) return (int)d;
            if (val is List<object> list)
            {
                int mask = 0;
                foreach (var item in list) mask |= ParseSingleLayer(item);
                return mask;
            }
            string s = Convert.ToString(val, Inv)?.Trim() ?? "";
            if (s == "" || s == "*" || string.Equals(s, "Everything", StringComparison.OrdinalIgnoreCase)) return ~0;
            if (int.TryParse(s, NumberStyles.Integer, Inv, out int num)) return num;
            int combined = 0;
            foreach (var part in s.Split(new[] { ',', '|' }, StringSplitOptions.RemoveEmptyEntries))
                combined |= ParseSingleLayer(part.Trim());
            return combined;
        }

        static int ParseSingleLayer(object item)
        {
            if (item is long lv && lv >= 0 && lv < 32) return 1 << (int)lv;
            if (item is int iv && iv >= 0 && iv < 32) return 1 << iv;
            if (item is double d && d >= 0 && d < 32) return 1 << (int)d;
            string s = Convert.ToString(item, Inv)?.Trim() ?? "";
            if (int.TryParse(s, NumberStyles.Integer, Inv, out int idx) && idx >= 0 && idx < 32) return 1 << idx;
            int layer = LayerMask.NameToLayer(s);
            if (layer < 0) throw new Exception("unknown layer in layerMask: '" + s + "'");
            return 1 << layer;
        }

        static bool ReadBool(object obj, string propName)
        {
            try { return obj != null && obj.GetType().GetProperty(propName)?.GetValue(obj) is bool b && b; }
            catch (Exception ex) { LabDebug.Swallow("PhysicsDebug.ReadBool", ex); return false; }
        }

        static bool AsBool(object v) =>
            v is bool b ? b
            : v is long lv ? lv != 0
            : v is int iv ? iv != 0
            : v is double d ? d != 0
            : v is string s && (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || s == "1");
    }
}
