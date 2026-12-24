// Proxy vòng đời cho Unity message OnDisable thêm bằng vá nóng (UnityLab, Editor/Core/NewMessages.cs): GameObject deactivated: the targets get their new OnDisable.
// Lần gọi đầu do chính lúc gắn sinh ra thì bỏ (NewMessages tự gọi theo trạng thái component).
#if UNITY_EDITOR
namespace UnityLab.HotMessages
{
    [UnityEngine.AddComponentMenu("")]
    public sealed class HotMsgOnDisable : HotMsgProxy
    {
        void OnDisable() => Lifecycle("OnDisable");
    }
}
#endif
