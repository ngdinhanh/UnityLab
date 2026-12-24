// Proxy cho Unity message OnControllerColliderHit thêm bằng vá nóng (UnityLab, Editor/Core/NewMessages.cs): gắn ẩn lên GameObject có component cần nó lúc
// Play, Unity gọi OnControllerColliderHit của proxy, proxy chuyển cho hàm thay thế. Không lưu vào scene, không vào bản build (assembly có UNITY_EDITOR).
#if UNITY_EDITOR
#if UNITYLAB_PHYSICS
namespace UnityLab.HotMessages
{
    [UnityEngine.AddComponentMenu("")]
    public sealed class HotMsgOnControllerColliderHit : HotMsgProxy
    {
        void OnControllerColliderHit(UnityEngine.ControllerColliderHit a) => Fire(a);
    }
}
#endif
#endif
