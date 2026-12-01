/*
 * SamsungMotionPhotoProtocol.cs
 *
 * Samsung Motion Photo 协议元数据定义。
 */

namespace LivePhotoBox.Services.Protocols
{
    public class SamsungMotionPhotoProtocol : MotionPhotoV2Protocol
    {
        public override int Id => 5;

        public override string Key => "SamsungMotionPhoto";

        public override string DisplayName => "Samsung Motion Photo";
    }
}
