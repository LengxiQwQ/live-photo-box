/*
 * LivePhotoProtocol.cs
 *
 * Live Photo 打包协议抽象基类：提供协议 Id / Key / DisplayName 契约与注册表查询。
 */

namespace LivePhotoBox.Services.Protocols
{
    public abstract class LivePhotoProtocol
    {
        public abstract int Id { get; }

        public abstract string Key { get; }

        public abstract string DisplayName { get; }

        private static readonly LivePhotoProtocol[] _all =
        [
            new MotionPhotoFusionProtocol(),     // 0 — fusion (V2 + OPPO + VIVO + Samsung)
            new MicroVideoV1Protocol(),          // 1
            new MotionPhotoV2Protocol(),         // 2 — default
            new OppoLivePhotoProtocol(),         // 3
            new VivoLivePhotoProtocol(),         // 4
            new SamsungMotionPhotoProtocol(),    // 5
            new HuaweiMovingPhotoProtocol(),     // 6 — HUAWEI Moving Photo
        ];

        public static LivePhotoProtocol[] All => _all;

        public static LivePhotoProtocol FromIndex(int index)
        {
            foreach (var p in _all)
            {
                if (p.Id == index) return p;
            }
            foreach (var p in _all)
            {
                if (p.Id == 2) return p;
            }
            return _all[2];
        }
    }
}
