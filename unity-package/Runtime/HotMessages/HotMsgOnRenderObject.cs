// Proxy cho Unity message OnRenderObject thêm bằng vá nóng (UnityLab, Editor/Core/NewMessages.cs): gắn ẩn lên GameObject có component cần nó lúc
// Play, Unity gọi OnRenderObject của proxy, proxy chuyển cho hàm thay thế. Không lưu vào scene, không vào bản build (assembly có UNITY_EDITOR).
#if UNITY_EDITOR
namespace UnityLab.HotMessages
{
    [UnityEngine.AddComponentMenu("")]
    public sealed class HotMsgOnRenderObject : HotMsgProxy
    {
        HotMsgOnRenderObject() { NeedsEnabled = true; }
        void OnRenderObject() => Fire();
    }
}
#endif
