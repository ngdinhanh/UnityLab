// Lớp chung của proxy cho Unity message thêm bằng vá nóng (Editor/Core/NewMessages.cs). Unity chỉ dò message của một kiểu lúc nạp code, nên
// hàm mới (OnTriggerEnter, OnGUI...) của MonoBehaviour có sẵn không được gọi. NewMessages gắn proxy (ẩn, không lưu) lên GameObject có component
// đó; Unity gọi message của proxy, proxy gọi hàm thay thế cho từng component đích (Calls: Action<MonoBehaviour> / Action<MonoBehaviour, T>
// do Editor dựng). Mỗi message một lớp: proxy có OnGUI / OnAnimatorMove / OnCollisionStay... làm Unity đổi cách chạy GameObject đó (vẽ GUI,
// tắt root motion, báo va chạm), chỉ được gắn khi chính kiểu đích có message đó.
// Message gửi theo kiểu SendMessage (va chạm, trigger, chuột, hiện / ẩn...) tới cả component đang tắt, như Unity; OnGUI, OnRenderObject,
// OnAnimatorMove... chỉ tới component đang bật (NeedsEnabled).
#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace UnityLab.HotMessages
{
    public abstract class HotMsgProxy : MonoBehaviour
    {
        public readonly List<MonoBehaviour> Targets = new List<MonoBehaviour>();
        public readonly List<Delegate> Calls = new List<Delegate>();
        protected bool NeedsEnabled;
        // vòng đời: NewMessages nhận (proxy, message, đích) - Editor gắn khi tải
        public static Action<HotMsgProxy, string> LifecycleSink;
        [NonSerialized] public bool Attached;   // false trong lúc AddComponent (OnEnable của chính lúc gắn)

        public void Set(MonoBehaviour target, Delegate call)
        {
            for (int i = 0; i < Targets.Count; i++)
                if (ReferenceEquals(Targets[i], target)) { Calls[i] = call; return; }
            Targets.Add(target);
            Calls.Add(call);
        }

        public void Remove(MonoBehaviour target)
        {
            for (int i = Targets.Count - 1; i >= 0; i--)
                if (ReferenceEquals(Targets[i], target)) { Targets.RemoveAt(i); Calls.RemoveAt(i); }
        }

        bool Ok(MonoBehaviour t) => !ReferenceEquals(t, null) && t != null && (!NeedsEnabled || t.isActiveAndEnabled);

        static void RunResult(MonoBehaviour t, Delegate call)
        {
            if (call is Action<MonoBehaviour> f) f(t);
            else if (call is Func<MonoBehaviour, IEnumerator> cf)
            {
                var en = cf(t);
                if (en != null && t.isActiveAndEnabled) t.StartCoroutine(en);
            }
        }

        protected void Fire()
        {
            if (Targets.Count == 0) return;
            var snapTargets = new MonoBehaviour[Targets.Count];
            var snapCalls = new Delegate[Calls.Count];
            Targets.CopyTo(snapTargets);
            Calls.CopyTo(snapCalls);
            for (int i = snapTargets.Length - 1; i >= 0; i--)
            {
                var t = snapTargets[i];
                if (ReferenceEquals(t, null) || t == null) { Remove(t); continue; }
                if (!Ok(t)) continue;
                var call = i < snapCalls.Length ? snapCalls[i] : null;
                if (call == null) continue;
                try { RunResult(t, call); } catch (Exception e) { Debug.LogException(e, t); }
            }
        }

        protected void Fire<T>(T a)
        {
            if (Targets.Count == 0) return;
            var snapTargets = new MonoBehaviour[Targets.Count];
            var snapCalls = new Delegate[Calls.Count];
            Targets.CopyTo(snapTargets);
            Calls.CopyTo(snapCalls);
            for (int i = snapTargets.Length - 1; i >= 0; i--)
            {
                var t = snapTargets[i];
                if (ReferenceEquals(t, null) || t == null) { Remove(t); continue; }
                if (!Ok(t)) continue;
                var call = i < snapCalls.Length ? snapCalls[i] : null;
                if (call == null) continue;
                try
                {
                    if (call is Action<MonoBehaviour, T> f) f(t, a);
                    else if (call is Func<MonoBehaviour, T, IEnumerator> cf)
                    {
                        var en = cf(t, a);
                        if (en != null && t.isActiveAndEnabled) t.StartCoroutine(en);
                    }
                    else RunResult(t, call); // OnCollisionEnter() không tham số: Unity cho phép
                }
                catch (Exception e) { Debug.LogException(e, t); }
            }
        }

        protected void Lifecycle(string message)
        {
            if (!Attached) return;
            try { LifecycleSink?.Invoke(this, message); } catch (Exception e) { Debug.LogException(e, this); }
        }
    }
}
#endif
