/*
 * VivoLivePhotoProtocol.cs
 *
 * vivo Live Photo 协议元数据定义。
 */

namespace LivePhotoBox.Services.Protocols
{
    public sealed class VivoLivePhotoProtocol : MotionPhotoV2Protocol
    {
        public override int Id => 4;

        public override string Key => "VivoLivePhoto";

        public override string DisplayName => "vivo Live Photo";
    }
}
