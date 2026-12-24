// Proxy cho Unity message OnBeforeTransformParentChanged thêm bằng vá nóng (UnityLab, Editor/Core/NewMessages.cs): gắn ẩn lên GameObject có component cần nó lúc
// Play, Unity gọi OnBeforeTransformParentChanged của proxy, proxy chuyển cho hàm thay thế. Không lưu vào scene, không vào bản build (assembly có UNITY_EDITOR).
#if UNITY_EDITOR
namespace UnityLab.HotMessages
{
    [UnityEngine.AddComponentMenu("")]
    public sealed class HotMsgOnBeforeTransformParentChanged : HotMsgProxy
    {
        void OnBeforeTransformParentChanged() => Fire();
    }
}
#endif
