// Proxy cho Unity message OnParticleSystemStopped thêm bằng vá nóng (UnityLab, Editor/Core/NewMessages.cs): gắn ẩn lên GameObject có component cần nó lúc
// Play, Unity gọi OnParticleSystemStopped của proxy, proxy chuyển cho hàm thay thế. Không lưu vào scene, không vào bản build (assembly có UNITY_EDITOR).
#if UNITY_EDITOR
#if UNITYLAB_PARTICLES
namespace UnityLab.HotMessages
{
    [UnityEngine.AddComponentMenu("")]
    public sealed class HotMsgOnParticleSystemStopped : HotMsgProxy
    {
        void OnParticleSystemStopped() => Fire();
    }
}
#endif
#endif
