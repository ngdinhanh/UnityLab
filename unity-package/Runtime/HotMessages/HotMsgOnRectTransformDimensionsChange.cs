// Proxy cho Unity message OnRectTransformDimensionsChange thêm bằng vá nóng (UnityLab, Editor/Core/NewMessages.cs): gắn ẩn lên GameObject có component cần nó lúc
// Play, Unity gọi OnRectTransformDimensionsChange của proxy, proxy chuyển cho hàm thay thế. Không lưu vào scene, không vào bản build (assembly có UNITY_EDITOR).
#if UNITY_EDITOR
namespace UnityLab.HotMessages
{
    [UnityEngine.AddComponentMenu("")]
    public sealed class HotMsgOnRectTransformDimensionsChange : HotMsgProxy
    {
        void OnRectTransformDimensionsChange() => Fire();
    }
}
#endif
