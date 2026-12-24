// Proxy cho Unity message OnAnimatorIK thêm bằng vá nóng (UnityLab, Editor/Core/NewMessages.cs): gắn ẩn lên GameObject có component cần nó lúc
// Play, Unity gọi OnAnimatorIK của proxy, proxy chuyển cho hàm thay thế. Không lưu vào scene, không vào bản build (assembly có UNITY_EDITOR).
#if UNITY_EDITOR
#if UNITYLAB_ANIMATION
namespace UnityLab.HotMessages
{
    [UnityEngine.AddComponentMenu("")]
    public sealed class HotMsgOnAnimatorIK : HotMsgProxy
    {
        HotMsgOnAnimatorIK() { NeedsEnabled = true; }
        void OnAnimatorIK(int a) => Fire(a);
    }
}
#endif
#endif
