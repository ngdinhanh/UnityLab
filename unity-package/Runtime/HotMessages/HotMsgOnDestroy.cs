// Proxy vòng đời cho Unity message OnDestroy thêm bằng vá nóng (UnityLab, Editor/Core/NewMessages.cs): GameObject destroyed: the targets get their new OnDestroy.
// Lần gọi đầu do chính lúc gắn sinh ra thì bỏ (NewMessages tự gọi theo trạng thái component).
#if UNITY_EDITOR
namespace UnityLab.HotMessages
{
    [UnityEngine.AddComponentMenu("")]
    public sealed class HotMsgOnDestroy : HotMsgProxy
    {
        void OnDestroy() => Lifecycle("OnDestroy");
    }
}
#endif
