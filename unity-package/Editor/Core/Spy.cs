// spy: kiểm tra các listener đang gắn trên một GameObject / component (cả UnityEvent persistent + runtime lẫn C# event/delegate lúc Play).
//   POST /spy { scene? | prefab?, path, component? }
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.Events;

namespace UnityLab
{
    internal static class Spy
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static Dictionary<string, object> Run(Dictionary<string, object> a)
        {
            a = a ?? new Dictionary<string, object>();
            string path = a.TryGetValue("path", out var pv) && pv != null ? Convert.ToString(pv, Inv).Trim() : "";
            string compSpec = a.TryGetValue("component", out var cv) && cv != null ? Convert.ToString(cv, Inv).Trim() : "";
            using (var t = Target.Open(a, false))
            {
                var go = t.Find(path);
                var picked = Inspector.Pick(go, compSpec);
                var events = new List<object>();
                var sb = new StringBuilder();
                sb.Append("# spy ").Append(Target.PathOf(go)).Append(t.Live ? " (live)\n" : " (edit)\n");

                foreach (var (label, obj) in picked)
                {
                    if (!(obj is Component comp)) continue;
                    var seenUnityEvents = new HashSet<UnityEventBase>();
                    for (var type = comp.GetType(); type != null && type != typeof(Component) && type != typeof(Behaviour) && type != typeof(MonoBehaviour); type = type.BaseType)
                    {
                        foreach (var f in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        {
                            if (typeof(UnityEventBase).IsAssignableFrom(f.FieldType))
                            {
                                UnityEventBase ev = null;
                                try { ev = f.GetValue(comp) as UnityEventBase; } catch (Exception ex) { LabDebug.Swallow("Spy.Inspect.unityEvent", ex); }
                                if (ev == null || !seenUnityEvents.Add(ev)) continue;
                                RecordUnityEvent(label, f.Name, ev, events, sb);
                            }
                            else if (typeof(Delegate).IsAssignableFrom(f.FieldType))
                            {
                                Delegate del = null;
                                try { del = f.GetValue(comp) as Delegate; } catch (Exception ex) { LabDebug.Swallow("Spy.Inspect.delegate", ex); }
                                RecordDelegate(label, f.Name, del, false, events, sb);
                            }
                        }
                        foreach (var sf in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        {
                            if (!typeof(Delegate).IsAssignableFrom(sf.FieldType)) continue;
                            Delegate del = null;
                            try { del = sf.GetValue(null) as Delegate; } catch (Exception ex) { LabDebug.Swallow("Spy.Inspect.staticDelegate", ex); }
                            if (del != null) RecordDelegate(label, sf.Name, del, true, events, sb);
                        }
                    }
                }

                if (events.Count == 0) sb.Append("  (no UnityEvents or C# delegates found)\n");
                return new Dictionary<string, object>
                {
                    ["ok"] = true,
                    ["path"] = Target.PathOf(go),
                    ["live"] = t.Live,
                    ["events"] = events,
                    ["text"] = sb.ToString(),
                };
            }
        }

        static void RecordUnityEvent(string label, string fieldName, UnityEventBase ev, List<object> outList, StringBuilder sb)
        {
            var persistent = new List<object>();
            int pc = ev.GetPersistentEventCount();
            for (int i = 0; i < pc; i++)
            {
                var target = ev.GetPersistentTarget(i);
                string method = ev.GetPersistentMethodName(i) ?? "";
                string state = ev.GetPersistentListenerState(i).ToString();
                string targetStr = target == null ? "<null>" : (target is Component tc ? Target.PathOf(tc.gameObject) + " [" + tc.GetType().Name + "]" : target.name + " [" + target.GetType().Name + "]");
                persistent.Add(new Dictionary<string, object>
                {
                    ["target"] = targetStr,
                    ["method"] = method,
                    ["state"] = state,
                });
            }

            var runtime = ReadRuntimeUnityListeners(ev);
            outList.Add(new Dictionary<string, object>
            {
                ["component"] = label,
                ["field"] = fieldName,
                ["kind"] = "UnityEvent",
                ["persistent"] = persistent,
                ["runtime"] = runtime,
            });
            sb.Append("  ").Append(label).Append('.').Append(fieldName).Append(" [UnityEvent] persistent=").Append(persistent.Count).Append(" runtime=").Append(runtime.Count).Append('\n');
            foreach (Dictionary<string, object> p in persistent)
                sb.Append("    [persistent] ").Append(p["target"]).Append('.').Append(p["method"]).Append(" (").Append(p["state"]).Append(")\n");
            foreach (Dictionary<string, object> rt in runtime)
                sb.Append("    [runtime] ").Append(rt["target"]).Append('.').Append(rt["method"]).Append('\n');
        }

        static List<object> ReadRuntimeUnityListeners(UnityEventBase ev)
        {
            var list = new List<object>();
            try
            {
                var callsField = typeof(UnityEventBase).GetField("m_Calls", BindingFlags.Instance | BindingFlags.NonPublic);
                var calls = callsField?.GetValue(ev);
                if (calls == null) return list;
                var rtField = calls.GetType().GetField("m_RuntimeCalls", BindingFlags.Instance | BindingFlags.NonPublic);
                if (!(rtField?.GetValue(calls) is IEnumerable rtCalls)) return list;
                foreach (var call in rtCalls)
                {
                    if (call == null) continue;
                    var delField = call.GetType().GetField("Delegate", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                        ?? call.GetType().GetField("m_Delegate", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    var del = delField?.GetValue(call) as Delegate;
                    if (del != null)
                    {
                        foreach (var d in del.GetInvocationList())
                            list.Add(FormatDelegateEntry(d));
                    }
                    else
                    {
                        list.Add(new Dictionary<string, object> { ["target"] = call.GetType().Name, ["method"] = "(invokable)" });
                    }
                }
            }
            catch (Exception ex) { LabDebug.Swallow("Spy.ReadRuntimeCalls", ex); }
            return list;
        }

        static void RecordDelegate(string label, string fieldName, Delegate del, bool isStatic, List<object> outList, StringBuilder sb)
        {
            var subs = new List<object>();
            if (del != null)
                foreach (var d in del.GetInvocationList()) subs.Add(FormatDelegateEntry(d));
            outList.Add(new Dictionary<string, object>
            {
                ["component"] = label,
                ["field"] = fieldName,
                ["kind"] = isStatic ? "C# static event/delegate" : "C# event/delegate",
                ["subscribers"] = subs,
            });
            sb.Append("  ").Append(label).Append('.').Append(fieldName).Append(isStatic ? " [static delegate] " : " [delegate] ").Append(subs.Count).Append(" subscriber(s)\n");
            foreach (Dictionary<string, object> s in subs)
                sb.Append("    -> ").Append(s["target"]).Append('.').Append(s["method"]).Append('\n');
        }

        static Dictionary<string, object> FormatDelegateEntry(Delegate d)
        {
            var m = d.Method;
            string targetStr;
            if (d.Target == null) targetStr = m?.DeclaringType?.FullName ?? "<static>";
            else if (d.Target is UnityEngine.Object uo)
            {
                // Kiểm tra UnityEngine.Object == null (gọi toán tử overload của Unity) để bắt object đã Destroy thay vì ném MissingReferenceException
                if (uo == null) targetStr = "<destroyed " + d.Target.GetType().Name + ">";
                else if (uo is Component tc) targetStr = Target.PathOf(tc.gameObject) + " [" + tc.GetType().Name + "]";
                else targetStr = uo.name + " [" + uo.GetType().Name + "]";
            }
            else targetStr = d.Target.GetType().FullName;
            return new Dictionary<string, object>
            {
                ["target"] = targetStr,
                ["method"] = m != null ? m.Name : "?",
                ["isStatic"] = d.Target == null,
            };
        }
    }
}
