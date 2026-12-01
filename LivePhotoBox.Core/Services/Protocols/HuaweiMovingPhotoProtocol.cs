/*
 * HuaweiMovingPhotoProtocol.cs
 *
 * HUAWEI Moving Photo 协议元数据定义及 60 字节 LIVE_ 尾标构造器（供差分对比测试使用）。
 */

using System;
using System.Text;

namespace LivePhotoBox.Services.Protocols
{
    public sealed class HuaweiMovingPhotoProtocol : LivePhotoProtocol
    {
        public override int Id => 6;

        public override string Key => "HuaweiMovingPhoto";

        public override string DisplayName => "HUAWEI Moving Photo";

        /// <summary>
        /// Build the 60-byte HUAWEI LIVE_ tail marker.
        /// The tail is appended after the MP4 video at the very end of the file.
        /// </summary>
        public static byte[] BuildTail(int coverFrame, int totalFrames, long mp4Size,
            string tailPrefix = "v6_f")
        {
            byte[] tail = new byte[60];
            for (int i = 0; i < 60; i++) tail[i] = 0x20;

            string vf = $"{tailPrefix}{coverFrame}";
            byte[] vfBytes = Encoding.ASCII.GetBytes(vf);
            int vfLen = Math.Min(vfBytes.Length, 6);
            Array.Copy(vfBytes, 0, tail, 0, vfLen);

            string pq = $"{coverFrame}:{totalFrames}";
            byte[] pqBytes = Encoding.ASCII.GetBytes(pq);
            int pqLen = Math.Min(pqBytes.Length, 8);
            Array.Copy(pqBytes, 0, tail, 20, pqLen);

            long liveValue = mp4Size + 20;
            string live = $"LIVE_{liveValue}";
            byte[] liveBytes = Encoding.ASCII.GetBytes(live);
            int liveLen = Math.Min(liveBytes.Length, 14);
            Array.Copy(liveBytes, 0, tail, 40, liveLen);

            return tail;
        }

        /// <summary>
        /// Build the 60-byte tail with preserved original PPP:QQQQ values.
        /// </summary>
        public static byte[] BuildTail(int coverFrame, int totalFrames, long mp4Size,
            int originalCoverMs, int originalDurationMs, string tailPrefix = "v6_f")
        {
            byte[] tail = BuildTail(coverFrame, totalFrames, mp4Size, tailPrefix);

            string pq = $"{originalCoverMs}:{originalDurationMs}";
            byte[] pqBytes = Encoding.ASCII.GetBytes(pq);
            int pqLen = Math.Min(pqBytes.Length, 8);
            for (int i = 20; i < 28; i++) tail[i] = 0x20;
            Array.Copy(pqBytes, 0, tail, 20, pqLen);

            return tail;
        }
    }
}
