/*
 * MicroVideoV1Protocol.cs
 *
 * Google MicroVideo V1 协议元数据定义（已废弃）。
 */

namespace LivePhotoBox.Services.Protocols
{
    public sealed class MicroVideoV1Protocol : LivePhotoProtocol
    {
        public override int Id => 1;

        public override string Key => "MicroVideoV1";

        public override string DisplayName => "Google Micro Video (v1)";
    }
}
