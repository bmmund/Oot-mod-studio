namespace OotModStudio.Preview.Textures;

/// Pure managed Tegra block-linear deswizzler for Switch 1 (Tegra X1) and Switch 2 (Tegra Orin / "Ounc") surfaces.
/// Matches tegra_swizzle's deswizzle_block_linear layout: 64-byte x 8-row (512-byte) GOBs stacked into
/// 1 x blockHeight x blockDepth blocks, with X1 or Orin intra-GOB 16-byte sector ordering.
public static class TegraSwizzle
{
    const int GobWidth = 64;   // bytes
    const int GobHeight = 8;   // block rows
    const int GobSize = GobWidth * GobHeight;   // 512 bytes

    // Intra-GOB byte offset for (x in 0..63, y in 0..7):
    //   X1:   ((x & 0x3F) >> 5) * 256 + ((y & 7) >> 1) * 64  + ((x & 0x1F) >> 4) * 32 + (y & 1) * 16 + (x & 0xF)
    //   Orin: ((x & 0x3F) >> 5) * 256 + ((y & 7) >> 2) * 128 + ((x & 0x1F) >> 4) * 64 + (y & 3) * 16 + (x & 0xF)
    // Each row's 64 bytes split into four contiguous 16-byte sectors at rowOffsets[y] + colOffsets[0..3].
    static ReadOnlySpan<int> X1RowOffsets => [0, 16, 64, 80, 128, 144, 192, 208];
    static ReadOnlySpan<int> X1ColOffsets => [0, 32, 256, 288];
    static ReadOnlySpan<int> OrinRowOffsets => [0, 16, 32, 48, 128, 144, 160, 176];
    static ReadOnlySpan<int> OrinColOffsets => [0, 64, 256, 320];

    /// Tegra hardware block depth in GOBs (power of two in 1..16; matches tegra_swizzle's block_depth).
    static int BlockDepth(int depth)
    {
        int dh = depth + (depth / 2);
        if (dh >= 16) return 16;
        if (dh >= 8) return 8;
        if (dh >= 4) return 4;
        if (dh >= 2) return 2;
        return 1;
    }

    /// Block-linear -> linear blocks (first <paramref name="depth"/> slices).
    /// Width and height are in texel blocks (or pixels for uncompressed formats); <paramref name="blockHeight"/> is in GOBs.
    /// Any bytes past the end of <paramref name="source"/> are read as zero.
    public static byte[] DeswizzleBlockLinear(ReadOnlySpan<byte> source, int widthInBlocks, int heightInBlocks, int depth, int blockHeight, int bytesPerBlock, bool isOrin)
    {
        if (widthInBlocks <= 0 || heightInBlocks <= 0 || depth <= 0 || bytesPerBlock <= 0) return [];
        long outLen = (long)widthInBlocks * heightInBlocks * depth * bytesPerBlock;
        var dst = new byte[outLen];
        DeswizzleBlockLinear(source, dst, widthInBlocks, heightInBlocks, depth, blockHeight, bytesPerBlock, isOrin);
        return dst;
    }

    /// Block-linear -> linear blocks into <paramref name="destination"/>.
    /// Any bytes past the end of <paramref name="source"/> are written as zero.
    public static void DeswizzleBlockLinear(ReadOnlySpan<byte> source, Span<byte> destination, int widthInBlocks, int heightInBlocks, int depth, int blockHeight, int bytesPerBlock, bool isOrin)
    {
        if (widthInBlocks <= 0 || heightInBlocks <= 0 || depth <= 0 || bytesPerBlock <= 0) return;
        long rowBytes = (long)widthInBlocks * bytesPerBlock;
        long sliceLinearBytes = rowBytes * heightInBlocks;
        long outLen = sliceLinearBytes * depth;
        if (destination.Length < outLen)
            throw new ArgumentException($"Destination buffer too small ({destination.Length} < {outLen} bytes).", nameof(destination));

        int bh = Math.Max(1, blockHeight);
        int bd = BlockDepth(depth);
        long widthInGobs = (rowBytes + GobWidth - 1) / GobWidth;
        long blockHeightRows = (long)bh * GobHeight;
        long blockSizeBytes = (long)GobSize * bh * bd;
        long robSizeBytes = blockSizeBytes * widthInGobs;
        long heightInBlocksOfGobs = (heightInBlocks + blockHeightRows - 1) / blockHeightRows;
        long sliceSwizzledBytes = heightInBlocksOfGobs * robSizeBytes;

        var rowOffsets = isOrin ? OrinRowOffsets : X1RowOffsets;
        var colOffsets = isOrin ? OrinColOffsets : X1ColOffsets;
        int c1 = colOffsets[1], c3 = colOffsets[3];

        for (int z = 0; z < depth; z++)
        {
            long offsetZ = (z / bd) * sliceSwizzledBytes + (z & (bd - 1)) * (long)GobSize * bh;
            long sliceBase = z * sliceLinearBytes;

            for (long y0 = 0; y0 < heightInBlocks; y0 += GobHeight)
            {
                long blockY = y0 / blockHeightRows;
                long innerGobY = (y0 % blockHeightRows) / GobHeight;
                long offsetY = blockY * robSizeBytes + innerGobY * GobSize;

                for (long gobX = 0, x0 = 0; gobX < widthInGobs; gobX++, x0 += GobWidth)
                {
                    long gobAddr = offsetZ + offsetY + gobX * blockSizeBytes;
                    if (x0 + GobWidth <= rowBytes && y0 + GobHeight <= heightInBlocks && gobAddr >= 0 && source.Length - GobSize >= gobAddr)
                    {
                        int srcGob = (int)gobAddr;
                        long dstRow = sliceBase + y0 * rowBytes + x0;
                        for (int y = 0; y < GobHeight; y++, dstRow += rowBytes)
                        {
                            int s = srcGob + rowOffsets[y];
                            int d = (int)dstRow;
                            source.Slice(s, 16).CopyTo(destination.Slice(d, 16));
                            source.Slice(s + c1, 16).CopyTo(destination.Slice(d + 16, 16));
                            source.Slice(s + 256, 16).CopyTo(destination.Slice(d + 32, 16));
                            source.Slice(s + c3, 16).CopyTo(destination.Slice(d + 48, 16));
                        }
                    }
                    else
                    {
                        int maxY = (int)Math.Min(GobHeight, heightInBlocks - y0);
                        int maxX = (int)Math.Min(GobWidth, rowBytes - x0);
                        long dstRow = sliceBase + y0 * rowBytes + x0;
                        for (int y = 0; y < maxY; y++, dstRow += rowBytes)
                        {
                            long sRow = gobAddr + rowOffsets[y];
                            for (int x = 0, col = 0; x < maxX; x += 16, col++)
                            {
                                int len = Math.Min(16, maxX - x);
                                long s = sRow + colOffsets[col];
                                var dstChunk = destination.Slice((int)(dstRow + x), len);
                                if (s >= 0 && s < source.Length)
                                {
                                    int avail = (int)Math.Min(len, source.Length - s);
                                    source.Slice((int)s, avail).CopyTo(dstChunk);
                                    if (avail < len) dstChunk[avail..].Clear();
                                }
                                else dstChunk.Clear();
                            }
                        }
                    }
                }
            }
        }
    }
}
