/*
 * MotionPhotoFusionProtocol.cs
 *
 * Motion Photo Fusion 协议元数据定义。
 */

namespace LivePhotoBox.Services.Protocols
{
    public sealed class MotionPhotoFusionProtocol : SamsungMotionPhotoProtocol
    {
        public override int Id => 0;

        public override string Key => "MotionPhotoFusion";

        public override string DisplayName => "融合 - Motion Photo";
    }
}
