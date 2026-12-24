// Proxy cho Unity message OnTriggerEnter2D thêm bằng vá nóng (UnityLab, Editor/Core/NewMessages.cs): gắn ẩn lên GameObject có component cần nó lúc
// Play, Unity gọi OnTriggerEnter2D của proxy, proxy chuyển cho hàm thay thế. Không lưu vào scene, không vào bản build (assembly có UNITY_EDITOR).
#if UNITY_EDITOR
#if UNITYLAB_PHYSICS2D
namespace UnityLab.HotMessages
{
    [UnityEngine.AddComponentMenu("")]
    public sealed class HotMsgOnTriggerEnter2D : HotMsgProxy
    {
        void OnTriggerEnter2D(UnityEngine.Collider2D a) => Fire(a);
    }
}
#endif
#endif
