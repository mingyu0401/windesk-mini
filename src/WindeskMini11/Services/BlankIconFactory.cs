using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace WindeskMini11.Services
{
    /// <summary>
    /// 生成“看不见”的图标，供 Shell Icons 覆盖槽（29 小箭头 / 77 盾牌）使用。
    /// 16~256 每个整数像素尺寸各有一帧（PNG 压缩，几十 KB）：Explorer 按 DPI 缩放后会取
    /// 72、144 等任意像素尺寸的覆盖层，缺帧时整块画成黑方块。
    /// 每帧右上角有一个 Alpha=1 的像素：Alpha 全 0 的位图在部分绘制路径下会被当成不透明。
    /// </summary>
    public static class BlankIconFactory
    {
        private const int MinSize = 16;
        private const int MaxSize = 256;

        private static byte[]? _expected;

        public static byte[] Build()
        {
            var images = new List<byte[]>();
            for (var size = MinSize; size <= MaxSize; size++) images.Add(BuildPng(size));

            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);

            w.Write((ushort)0);                  // reserved
            w.Write((ushort)1);                  // type = icon
            w.Write((ushort)images.Count);

            var offset = 6 + 16 * images.Count;
            for (var i = 0; i < images.Count; i++)
            {
                var size = MinSize + i;
                var dim = (byte)(size >= 256 ? 0 : size);
                w.Write(dim);
                w.Write(dim);
                w.Write((byte)0);                // palette count
                w.Write((byte)0);                // reserved
                w.Write((ushort)1);              // planes
                w.Write((ushort)32);             // bpp
                w.Write((uint)images[i].Length);
                w.Write((uint)offset);
                offset += images[i].Length;
            }

            foreach (var image in images) w.Write(image);
            w.Flush();
            return ms.ToArray();
        }

        /// <summary>是否与当前版本生成的图标完全一致（旧格式会被判为不合格并重新生成）。</summary>
        public static bool IsCurrentFormat(byte[] data)
        {
            _expected ??= Build();
            return data.AsSpan().SequenceEqual(_expected);
        }

        private static byte[] BuildPng(int size)
        {
            // RGBA 8 位；每行前有 1 字节滤波类型 0
            var raw = new byte[(size * 4 + 1) * size];
            raw[size * 4] = 1;                   // 第一行最后一个像素的 Alpha（右上角）

            using var ms = new MemoryStream();
            ms.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

            var ihdr = new byte[13];
            WriteBigEndian(ihdr, 0, (uint)size);
            WriteBigEndian(ihdr, 4, (uint)size);
            ihdr[8] = 8;                         // bit depth
            ihdr[9] = 6;                         // RGBA
            WriteChunk(ms, "IHDR", ihdr);

            using var compressed = new MemoryStream();
            using (var z = new ZLibStream(compressed, CompressionLevel.SmallestSize, true))
            {
                z.Write(raw, 0, raw.Length);
            }
            WriteChunk(ms, "IDAT", compressed.ToArray());
            WriteChunk(ms, "IEND", Array.Empty<byte>());
            return ms.ToArray();
        }

        private static void WriteChunk(Stream s, string type, byte[] data)
        {
            var header = new byte[8];
            WriteBigEndian(header, 0, (uint)data.Length);
            for (var i = 0; i < 4; i++) header[4 + i] = (byte)type[i];
            s.Write(header);
            s.Write(data);

            var crc = Crc32(header.AsSpan(4), 0);
            crc = Crc32(data, crc);
            var tail = new byte[4];
            WriteBigEndian(tail, 0, crc);
            s.Write(tail);
        }

        private static void WriteBigEndian(byte[] buf, int offset, uint value)
        {
            buf[offset] = (byte)(value >> 24);
            buf[offset + 1] = (byte)(value >> 16);
            buf[offset + 2] = (byte)(value >> 8);
            buf[offset + 3] = (byte)value;
        }

        private static uint Crc32(ReadOnlySpan<byte> data, uint crc)
        {
            crc = ~crc;
            foreach (var b in data)
            {
                crc ^= b;
                for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
            return ~crc;
        }
    }
}
