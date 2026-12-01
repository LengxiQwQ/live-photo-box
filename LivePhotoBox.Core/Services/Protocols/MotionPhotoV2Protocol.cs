/*
 * MotionPhotoV2Protocol.cs
 *
 * Google Motion Photo V2 协议元数据定义。
 */

namespace LivePhotoBox.Services.Protocols
{
    public class MotionPhotoV2Protocol : LivePhotoProtocol
    {
        public override int Id => 2;

        public override string Key => "MotionPhotoV2";

        public override string DisplayName => "Google Motion Photo (v2)";
    }
}
