// Proxy cho Unity message OnPreCull thêm bằng vá nóng (UnityLab, Editor/Core/NewMessages.cs): gắn ẩn lên GameObject có component cần nó lúc
// Play, Unity gọi OnPreCull của proxy, proxy chuyển cho hàm thay thế. Không lưu vào scene, không vào bản build (assembly có UNITY_EDITOR).
#if UNITY_EDITOR
namespace UnityLab.HotMessages
{
    [UnityEngine.AddComponentMenu("")]
    public sealed class HotMsgOnPreCull : HotMsgProxy
    {
        HotMsgOnPreCull() { NeedsEnabled = true; }
        void OnPreCull() => Fire();
    }
}
#endif
