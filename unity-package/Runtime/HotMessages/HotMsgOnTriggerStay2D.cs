// Proxy cho Unity message OnTriggerStay2D thêm bằng vá nóng (UnityLab, Editor/Core/NewMessages.cs): gắn ẩn lên GameObject có component cần nó lúc
// Play, Unity gọi OnTriggerStay2D của proxy, proxy chuyển cho hàm thay thế. Không lưu vào scene, không vào bản build (assembly có UNITY_EDITOR).
#if UNITY_EDITOR
#if UNITYLAB_PHYSICS2D
namespace UnityLab.HotMessages
{
    [UnityEngine.AddComponentMenu("")]
    public sealed class HotMsgOnTriggerStay2D : HotMsgProxy
    {
        void OnTriggerStay2D(UnityEngine.Collider2D a) => Fire(a);
    }
}
#endif
#endif
