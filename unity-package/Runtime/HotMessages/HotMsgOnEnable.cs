// Proxy vòng đời cho Unity message OnEnable thêm bằng vá nóng (UnityLab, Editor/Core/NewMessages.cs): GameObject activated: the targets get their new OnEnable.
// Lần OnEnable ngay lúc gắn proxy do chính lúc gắn sinh ra thì bỏ (NewMessages tự gọi theo trạng thái component).
#if UNITY_EDITOR
namespace UnityLab.HotMessages
{
    [UnityEngine.AddComponentMenu("")]
    public sealed class HotMsgOnEnable : HotMsgProxy
    {
        void OnEnable() => Lifecycle("OnEnable");
    }
}
#endif
