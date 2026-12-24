// Giả lập chuột / chạm cho EventSystem lúc Play (lệnh input của UnityLab, Editor/Core/InputSim.cs): thay BaseInput của input module
// (inputOverride), nên mọi thứ đi qua EventSystem (Button, kéo thả, ScrollRect, IPointer*Handler, PhysicsRaycaster) nhận như người bấm,
// kể cả khi Unity chạy ẩn / cửa sổ không được chọn. Code đọc thẳng UnityEngine.Input (Input Manager cũ) thì không thấy.
// Nằm ở assembly runtime riêng (component phải ở assembly không phải Editor) có defineConstraints UNITY_EDITOR + UNITYLAB_UGUI: không vào bản build game và không lỗi khi thiếu com.unity.ugui.
#if UNITY_EDITOR && UNITYLAB_UGUI
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.EventSystems;

namespace UnityLab
{
    [DefaultExecutionOrder(-30000)] // trước EventSystem.Update: module đọc đúng trạng thái của khung hình này
    [AddComponentMenu("")]
    public class SimPointer : BaseInput
    {
        struct Frame
        {
            public Vector2 pos;
            public int buttons; // bit 0=left, 1=right, 2=middle
            public Vector2 scroll;
            public Touch[] touches;
        }

        // EventSystem bỏ qua input khi ứng dụng không có focus (Unity chạy ẩn luôn như vậy): lúc giả lập thì coi như có focus
        static readonly FieldInfo HasFocus = typeof(EventSystem).GetField("m_HasFocus", BindingFlags.Instance | BindingFlags.NonPublic);

        readonly Queue<Frame> frames = new Queue<Frame>();
        Vector2 pos, scroll;
        int buttons, downMask, upMask;
        Touch[] curTouches;
        int idle;
        bool destroying;
        BaseInputModule module;
        bool mirrorInputSystem;

        public int Pending => frames.Count;
        public bool Down => buttons != 0;
        public int Buttons => buttons;
        public Vector2 Position => pos;

        // gắn vào EventSystem đang chạy (một lần), các khung hình xếp hàng sau đó
        public static SimPointer Install(EventSystem es)
        {
            var module = es.currentInputModule != null ? es.currentInputModule : es.GetComponent<BaseInputModule>();
            if (module == null) throw new System.Exception("EventSystem " + es.name + " has no input module (StandaloneInputModule / InputSystemUIInputModule)");
            SimPointer sim = null;
            foreach (var candidate in es.GetComponents<SimPointer>())
            {
                if (candidate != null && !candidate.destroying)
                {
                    sim = candidate;
                    break;
                }
            }
            if (sim == null)
            {
                sim = es.gameObject.AddComponent<SimPointer>();
                sim.hideFlags = HideFlags.HideAndDontSave;
            }
            sim.module = module;
            sim.mirrorInputSystem = SimInputSystem.IsAvailable && SimInputSystem.IsInputSystemModule(module);
            if (!sim.mirrorInputSystem) module.inputOverride = sim;
            sim.idle = 0;
            sim.enabled = true;
            return sim;
        }

        public void Enqueue(Vector2 p, bool d, Vector2 s = default, int buttonIndex = 0)
        {
            int mask = d ? (1 << (buttonIndex >= 0 && buttonIndex <= 2 ? buttonIndex : 0)) : 0;
            frames.Enqueue(new Frame { pos = p, buttons = mask, scroll = s });
            idle = 0;
            if (!enabled) enabled = true;
            if (module != null && !mirrorInputSystem) module.inputOverride = this;
        }

        public void EnqueueMask(Vector2 p, int buttonMask, Vector2 s = default)
        {
            frames.Enqueue(new Frame { pos = p, buttons = buttonMask, scroll = s });
            idle = 0;
            if (!enabled) enabled = true;
            if (module != null && !mirrorInputSystem) module.inputOverride = this;
        }

        public void EnqueueTouches(Touch[] touches, Vector2 primaryPos)
        {
            frames.Enqueue(new Frame { pos = primaryPos, buttons = 0, touches = touches });
            idle = 0;
            if (!enabled) enabled = true;
            if (module != null && !mirrorInputSystem) module.inputOverride = this;
        }

        void Update()
        {
            if (destroying) return;
            var es = EventSystem.current;
            if (es != null && !es.isFocused) HasFocus?.SetValue(es, true);
            int was = buttons;
            if (frames.Count > 0)
            {
                var f = frames.Dequeue();
                pos = f.pos;
                buttons = f.buttons;
                scroll = f.scroll;
                curTouches = f.touches;
                idle = 0;
                if (mirrorInputSystem)
                {
                    if (curTouches != null && curTouches.Length > 0)
                    {
                        for (int i = 0; i < curTouches.Length; i++)
                        {
                            var t = curTouches[i];
                            int phase = t.phase == TouchPhase.Began ? 1 : t.phase == TouchPhase.Moved ? 2 : t.phase == TouchPhase.Ended ? 3 : t.phase == TouchPhase.Canceled ? 4 : 5;
                            SimInputSystem.QueueTouch(t.fingerId + 1, t.position, phase, i == 0);
                        }
                    }
                    else
                    {
                        SimInputSystem.QueueMouse(pos, buttons, scroll);
                    }
                }
            }
            else
            {
                scroll = Vector2.zero;
                curTouches = null;
                idle++;
            }
            downMask = buttons & ~was;
            upMask = ~buttons & was;
            // xong việc và đã nhả chuột: trả input thật cho module và tạm nghỉ để tái sử dụng, không Destroy(this) giữa frame
            if (idle > 2 && buttons == 0 && frames.Count == 0)
            {
                downMask = 0;
                upMask = 0;
                if (module != null && ReferenceEquals(module.inputOverride, this)) module.inputOverride = null;
                enabled = false;
            }
        }

        protected override void OnDisable()
        {
            base.OnDisable();
            if (module != null && ReferenceEquals(module.inputOverride, this)) module.inputOverride = null;
        }

        protected override void OnDestroy()
        {
            base.OnDestroy();
            destroying = true;
            if (module != null && ReferenceEquals(module.inputOverride, this)) module.inputOverride = null;
        }

        public override Vector2 mousePosition => pos;
        public override bool mousePresent => true;
        public override bool GetMouseButton(int button) => button >= 0 && button <= 2 && (buttons & (1 << button)) != 0;
        public override bool GetMouseButtonDown(int button) => button >= 0 && button <= 2 && (downMask & (1 << button)) != 0;
        public override bool GetMouseButtonUp(int button) => button >= 0 && button <= 2 && (upMask & (1 << button)) != 0;
        public override Vector2 mouseScrollDelta => scroll;
        public override bool touchSupported => curTouches != null && curTouches.Length > 0;
        public override int touchCount => curTouches != null ? curTouches.Length : 0;
        public override Touch GetTouch(int index) => curTouches != null && index >= 0 && index < curTouches.Length ? curTouches[index] : default;
    }
}
#endif
