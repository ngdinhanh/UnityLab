// Proxy cho Unity message OnCollisionExit2D thêm bằng vá nóng (UnityLab, Editor/Core/NewMessages.cs): gắn ẩn lên GameObject có component cần nó lúc
// Play, Unity gọi OnCollisionExit2D của proxy, proxy chuyển cho hàm thay thế. Không lưu vào scene, không vào bản build (assembly có UNITY_EDITOR).
#if UNITY_EDITOR
#if UNITYLAB_PHYSICS2D
namespace UnityLab.HotMessages
{
    [UnityEngine.AddComponentMenu("")]
    public sealed class HotMsgOnCollisionExit2D : HotMsgProxy
    {
        void OnCollisionExit2D(UnityEngine.Collision2D a) => Fire(a);
    }
}
#endif
#endif
