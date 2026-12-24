// Proxy cho Unity message OnAnimatorMove thêm bằng vá nóng (UnityLab, Editor/Core/NewMessages.cs): gắn ẩn lên GameObject có component cần nó lúc
// Play, Unity gọi OnAnimatorMove của proxy, proxy chuyển cho hàm thay thế. Không lưu vào scene, không vào bản build (assembly có UNITY_EDITOR).
#if UNITY_EDITOR
#if UNITYLAB_ANIMATION
namespace UnityLab.HotMessages
{
    [UnityEngine.AddComponentMenu("")]
    public sealed class HotMsgOnAnimatorMove : HotMsgProxy
    {
        HotMsgOnAnimatorMove() { NeedsEnabled = true; }
        void OnAnimatorMove() => Fire();
    }
}
#endif
#endif
