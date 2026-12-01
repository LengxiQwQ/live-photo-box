namespace LivePhotoBox.Services
{
    /// <summary>
    /// HEIC 缩略图提供者工厂，统一使用 MagicScaler + Libheif。
    /// </summary>
    public static class ThumbnailProviderFactory
    {
        private static readonly IThumbnailProvider _provider = new MagicScalerHeicThumbnailProvider();
        private static readonly IThumbnailProvider[] _providers = [_provider];

        /// <summary>保留兼容设置索引（始终返回 0）</summary>
        public static int ProviderIndex => 0;

        /// <summary>当前缩略图提供者</summary>
        public static IThumbnailProvider Current => _provider;

        /// <summary>所有可用提供者</summary>
        public static IThumbnailProvider[] All => _providers;
    }
}
