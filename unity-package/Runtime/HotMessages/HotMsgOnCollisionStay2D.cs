// Proxy cho Unity message OnCollisionStay2D thêm bằng vá nóng (UnityLab, Editor/Core/NewMessages.cs): gắn ẩn lên GameObject có component cần nó lúc
// Play, Unity gọi OnCollisionStay2D của proxy, proxy chuyển cho hàm thay thế. Không lưu vào scene, không vào bản build (assembly có UNITY_EDITOR).
#if UNITY_EDITOR
#if UNITYLAB_PHYSICS2D
namespace UnityLab.HotMessages
{
    [UnityEngine.AddComponentMenu("")]
    public sealed class HotMsgOnCollisionStay2D : HotMsgProxy
    {
        void OnCollisionStay2D(UnityEngine.Collision2D a) => Fire(a);
    }
}
#endif
#endif
