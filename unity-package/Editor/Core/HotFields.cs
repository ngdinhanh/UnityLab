// Field thêm lúc vá nóng (tools/hotpatch): kiểu gốc trong DLL không có field đó, nên giá trị giữ ở đây. Code đã vá đọc / ghi
// HotFields.Get<T>(obj, "Kiểu::tên", khởi tạo).f — f là field thật của một hộp nên gán, +=, ++, ref, out, sửa field con đều đúng
// như field thường. Khởi tạo chạy lần đầu đọc (object có sẵn lẫn object tạo sau khi vá). Bảng theo object (ConditionalWeakTable):
// object bị thu gom thì giá trị đi theo. Mất khi nạp lại domain; lần biên dịch đủ sau thì field thành field thật của kiểu.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using UnityEditor;

namespace UnityLab
{
    public sealed class HotFieldBox<T>
    {
        public T f;
    }

    [InitializeOnLoad]
    public static class HotFields
    {
        static volatile ConditionalWeakTable<object, Dictionary<string, object>> Instances = new ConditionalWeakTable<object, Dictionary<string, object>>();
        static readonly Dictionary<string, object> Statics = new Dictionary<string, object>();
        static readonly object TrackLock = new object();
        static readonly List<WeakReference<object>> TrackedOwners = new List<WeakReference<object>>();
        static int nextPrune = 512;
        static double nextMainSweepTime;

        static HotFields()
        {
            EditorApplication.update += SweepDestroyedOwnersMainThread;
        }

        // Dọn UnityEngine.Object đã Destroy chỉ trên luồng chính Unity (không bao giờ gọi op_Equality từ luồng nền)
        static void SweepDestroyedOwnersMainThread()
        {
            if (TrackedOwners.Count == 0) return;
            double now = EditorApplication.timeSinceStartup;
            if (now < nextMainSweepTime) return;
            nextMainSweepTime = now + 2.0;
            lock (TrackLock)
            {
                for (int i = TrackedOwners.Count - 1; i >= 0; i--)
                {
                    if (!TrackedOwners[i].TryGetTarget(out var t) || object.ReferenceEquals(t, null) || (t is UnityEngine.Object uo && uo == null))
                        TrackedOwners.RemoveAt(i);
                }
                nextPrune = Math.Max(512, TrackedOwners.Count * 2);
            }
        }

        // lab đổi sang phiên AI khác (HotPatch.Apply): field thêm lúc vá của phiên trước không thuộc code của phiên này
        public static void Reset()
        {
            Instances = new ConditionalWeakTable<object, Dictionary<string, object>>();
            lock (Statics) Statics.Clear();
            lock (TrackLock)
            {
                TrackedOwners.Clear();
                nextPrune = 512;
            }
        }

        public static HotFieldBox<T> Get<T>(object owner, string key, Func<T> init)
        {
            if (object.ReferenceEquals(owner, null)) throw new NullReferenceException("reading new field " + key + " on null");
            bool created = false;
            var map = Instances.GetValue(owner, _ => { created = true; return new Dictionary<string, object>(); });
            if (created && owner is UnityEngine.Object) TrackOwner(owner);
            return Box(map, key, init);
        }

        static void TrackOwner(object owner)
        {
            lock (TrackLock)
            {
                if (TrackedOwners.Count >= nextPrune)
                {
                    // Trên luồng nền tuyệt đối không gọi UnityEngine.Object.op_Equality; chỉ lọc GC weak ref
                    TrackedOwners.RemoveAll(wr => !wr.TryGetTarget(out var t) || object.ReferenceEquals(t, null));
                    nextPrune = Math.Max(512, TrackedOwners.Count * 2);
                }
                TrackedOwners.Add(new WeakReference<object>(owner));
            }
        }

        internal static List<UnityEngine.Object> LiveTrackedUnityObjects()
        {
            var res = new List<UnityEngine.Object>();
            var seen = new HashSet<int>();
            lock (TrackLock)
            {
                for (int i = TrackedOwners.Count - 1; i >= 0; i--)
                {
                    if (!TrackedOwners[i].TryGetTarget(out var o) || !(o is UnityEngine.Object uo) || uo == null)
                    {
                        TrackedOwners.RemoveAt(i);
                        continue;
                    }
                    if (seen.Add(uo.GetInstanceID())) res.Add(uo);
                }
            }
            return res;
        }

        public static HotFieldBox<T> Static<T>(string key, Func<T> init)
        {
            return Box(Statics, key, init);
        }

        // field đổi tên (vá nóng): khởi tạo field mới = giá trị field cũ của object này. Field cũ là field mới của bản vá trước (hộp ở bảng phụ)
        // hoặc field thật trong DLL (đọc qua reflection); không có thì chạy khởi tạo của field mới
        public static Func<T> Carry<T>(object owner, Type type, string oldKey, string oldName, Func<T> init) => () =>
        {
            try
            {
                Dictionary<string, object> map = null;
                if (object.ReferenceEquals(owner, null)) map = Statics;
                else Instances.TryGetValue(owner, out map);
                if (map != null)
                    lock (map)
                        if (map.TryGetValue(oldKey, out var o) && o != null)
                        {
                            if (o is HotFieldBox<T> oldBox) return oldBox.f;
                            if (o is PendingBox<T> pendBox && pendBox.Ready) return pendBox.Box.f;
                            var ff = o.GetType().GetField("f");
                            if (ff != null && typeof(T).IsAssignableFrom(ff.FieldType)) return (T)ff.GetValue(o);
                        }
                var fi = type.GetField(oldName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (fi != null && typeof(T).IsAssignableFrom(fi.FieldType) && fi.IsStatic == object.ReferenceEquals(owner, null)) return (T)fi.GetValue(owner);
            }
            catch (Exception ex) { LabDebug.Swallow("HotFields.Carry", ex); }
            return init != null ? init() : default;
        };

        sealed class PendingBox<T>
        {
            public readonly int OwnerThreadId = Thread.CurrentThread.ManagedThreadId;
            public readonly HotFieldBox<T> Box = new HotFieldBox<T>();
            public volatile bool Ready;
            public Exception Error;
        }

        static HotFieldBox<T> Box<T>(Dictionary<string, object> map, string key, Func<T> init)
        {
            while (true)
            {
                PendingBox<T> pending;
                lock (map)
                {
                    if (map.TryGetValue(key, out var o))
                    {
                        if (o is HotFieldBox<T> existing) return existing;
                        if (o is PendingBox<T> inflight)
                        {
                            // Đệ quy trên cùng luồng -> trả box hiện tại để không tự deadlock; luồng khác -> chờ init xong mới đọc
                            if (inflight.OwnerThreadId == Thread.CurrentThread.ManagedThreadId) return inflight.Box;
                            pending = inflight;
                            goto WaitPending;
                        }
                    }
                    if (init == null)
                    {
                        var immediate = new HotFieldBox<T>();
                        map[key] = immediate;
                        return immediate;
                    }
                    pending = new PendingBox<T>();
                    map[key] = pending;
                }

                try
                {
                    T val = init();
                    pending.Box.f = val;
                    lock (map)
                    {
                        if (map.TryGetValue(key, out var cur) && ReferenceEquals(cur, pending))
                            map[key] = pending.Box;
                    }
                    lock (pending) { pending.Ready = true; Monitor.PulseAll(pending); }
                    return pending.Box;
                }
                catch (Exception ex)
                {
                    lock (map)
                    {
                        if (map.TryGetValue(key, out var cur) && ReferenceEquals(cur, pending))
                            map.Remove(key);
                    }
                    lock (pending) { pending.Error = ex; pending.Ready = true; Monitor.PulseAll(pending); }
                    throw;
                }

            WaitPending:
                lock (pending)
                {
                    while (!pending.Ready) Monitor.Wait(pending);
                    if (pending.Error == null) return pending.Box;
                }
                // Nếu luồng khởi tạo ném lỗi, vòng lặp thử lại (hoặc nhận kết quả mới)
            }
        }
    }
}
