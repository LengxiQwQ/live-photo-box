/*
 * OppoLivePhotoProtocol.cs
 *
 * OPPO/OnePlus O-Live Photo 协议元数据定义。
 */

namespace LivePhotoBox.Services.Protocols
{
    public sealed class OppoLivePhotoProtocol : LivePhotoProtocol
    {
        public override int Id => 3;

        public override string Key => "OppoLivePhoto";

        public override string DisplayName => "OPPO/OnePlus Live Photo";
    }
}
