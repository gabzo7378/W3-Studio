using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace W3Studio.Services;

/// <summary>
/// Warcraft III 1.27b BLP1 texture & icon optimizer:
/// 1. Lossless single-mipmap stripping for 2D UI icons (works directly on raw BLP1 JPEG & Paletted bytes).
/// 2. Power-of-2 downscaling for oversized 3D model textures (e.g. > 512px or > 256px).
/// 3. Optional BLP1 JPEG quality recompression with full 8-bit alpha preservation and strict roundtrip verification.
/// </summary>
public static class BlpOptimizerService
{
    public static bool IsLikelyUiIcon(string mpqPath)
    {
        var norm = mpqPath.Replace('/', '\\');
        var lower = norm.ToLowerInvariant();
        if (lower.Contains(@"replaceabletextures\commandbuttons\") ||
            lower.Contains(@"replaceabletextures\commandbuttonsdisabled\") ||
            lower.Contains(@"replaceabletextures\passivebuttons\") ||
            lower.Contains(@"replaceabletextures\autocastbuttons\"))
            return true;

        var fn = Path.GetFileName(norm);
        return fn.StartsWith("BTN", StringComparison.OrdinalIgnoreCase) ||
               fn.StartsWith("DISBTN", StringComparison.OrdinalIgnoreCase) ||
               fn.StartsWith("PASBTN", StringComparison.OrdinalIgnoreCase) ||
               fn.StartsWith("DISPASBTN", StringComparison.OrdinalIgnoreCase) ||
               fn.StartsWith("ATCBTN", StringComparison.OrdinalIgnoreCase) ||
               fn.StartsWith("DISATCBTN", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Losslessly removes mipmap levels 1..15 from a BLP1 file (JPEG or Paletted) while keeping mip 0 bit-identical.
    /// </summary>
    public static byte[]? StripMipmapsToSingle(byte[] blp)
    {
        if (blp.Length < 160 || blp[0] != 'B' || blp[1] != 'L' || blp[2] != 'P' || blp[3] != '1')
            return null;

        uint compression = BitConverter.ToUInt32(blp, 4);
        uint mip0Offset = BitConverter.ToUInt32(blp, 28);
        uint mip0Size = BitConverter.ToUInt32(blp, 92);

        if (mip0Offset < 156 || mip0Size == 0 || (long)mip0Offset + mip0Size > blp.Length)
            return null;

        // Check if there are actually extra mipmaps present
        bool hasExtraMips = false;
        for (int i = 1; i < 16; i++)
        {
            if (BitConverter.ToUInt32(blp, 28 + i * 4) != 0 && BitConverter.ToUInt32(blp, 92 + i * 4) != 0)
            {
                hasExtraMips = true;
                break;
            }
        }
        if (!hasExtraMips)
            return null;

        int headerPayloadStart;
        int headerPayloadLen;
        if (compression == 0)
        {
            uint jpegHeaderSize = BitConverter.ToUInt32(blp, 156);
            if (160L + jpegHeaderSize > blp.Length)
                return null;
            headerPayloadStart = 156;
            headerPayloadLen = 4 + (int)jpegHeaderSize;
        }
        else if (compression == 1)
        {
            if (156 + 1024 > blp.Length)
                return null;
            headerPayloadStart = 156;
            headerPayloadLen = 1024;
        }
        else
        {
            return null;
        }

        int newMip0Offset = headerPayloadStart + headerPayloadLen;
        int totalLen = newMip0Offset + (int)mip0Size;
        if (totalLen >= blp.Length)
            return null;

        var dst = new byte[totalLen];
        Buffer.BlockCopy(blp, 0, dst, 0, 28);
        // Set hasMipmaps = 0 at offset 24
        WriteU32(dst, 24, 0);
        // Write mipOffsets[0] and mipSizes[0], leaving [1..15] zeroed
        WriteU32(dst, 28, (uint)newMip0Offset);
        WriteU32(dst, 92, mip0Size);
        // Copy JPEG header or 256-color palette
        Buffer.BlockCopy(blp, headerPayloadStart, dst, headerPayloadStart, headerPayloadLen);
        // Copy mip 0 data verbatim
        Buffer.BlockCopy(blp, (int)mip0Offset, dst, newMip0Offset, (int)mip0Size);

        return dst;
    }

    public static byte[]? OptimizeBlp(
        byte[] srcBlp,
        bool isIcon,
        bool iconOneMip,
        int maxModelTextureSize,
        int jpegQuality,
        out bool wasDownscaled)
    {
        wasDownscaled = false;
        if (srcBlp.Length < 160 || srcBlp[0] != 'B' || srcBlp[1] != 'L' || srcBlp[2] != 'P' || srcBlp[3] != '1')
            return null;

        byte[] best = srcBlp;

        // 1. Lossless 1-mip strip for 2D UI icons
        if (isIcon && iconOneMip)
        {
            var stripped = StripMipmapsToSingle(best);
            if (stripped != null && stripped.Length < best.Length)
                best = stripped;
        }

        int width = (int)BitConverter.ToUInt32(best, 12);
        int height = (int)BitConverter.ToUInt32(best, 16);
        uint alphaBits = BitConverter.ToUInt32(best, 8);
        bool needsDownscale = !isIcon && maxModelTextureSize > 0 && (width > maxModelTextureSize || height > maxModelTextureSize);
        bool wantsJpegRecompress = jpegQuality >= 30 && jpegQuality <= 95;

        if (needsDownscale || wantsJpegRecompress)
        {
            try
            {
                var decoded = BlpIconService.DecodeBlpOrTga(best);
                var bgra = IconProcessorService.ExtractBgraPixels(decoded, out int w, out int h);
                if (bgra != null && w > 0 && h > 0)
                {
                    if (needsDownscale)
                    {
                        int targetW = w;
                        int targetH = h;
                        while (targetW > maxModelTextureSize || targetH > maxModelTextureSize)
                        {
                            targetW = Math.Max(1, targetW / 2);
                            targetH = Math.Max(1, targetH / 2);
                        }
                        if (targetW != w || targetH != h)
                        {
                            bgra = ResampleBgra(bgra, w, h, targetW, targetH);
                            w = targetW;
                            h = targetH;
                            wasDownscaled = true;
                        }
                    }

                    bool includeMips = !(isIcon && iconOneMip);
                    int q = wantsJpegRecompress ? jpegQuality : 80;
                    byte[]? candidate = EncodeBlp1Jpeg(bgra, w, h, q, includeMips, hasAlpha: alphaBits > 0 || HasNonOpaqueAlpha(bgra));

                    if (candidate != null && (wasDownscaled || candidate.Length < best.Length))
                    {
                        // Strict roundtrip verification before accepting
                        var check = BlpIconService.DecodeBlpOrTga(candidate);
                        if (check != null && check.PixelWidth == w && check.PixelHeight == h)
                        {
                            best = candidate;
                        }
                    }
                    else if (wasDownscaled)
                    {
                        var palCandidate = IconProcessorService.EncodeBlp1Paletted(bgra, w, h, includeMips);
                        if (palCandidate.Length < best.Length)
                            best = palCandidate;
                    }
                }
            }
            catch
            {
                // Keep lossless best if recompression fails on any exotic BLP
            }
        }

        return ReferenceEquals(best, srcBlp) ? null : best;
    }

    /// <summary>
    /// Encodes BGRA32 pixels into a Warcraft III 1.27b compatible BLP1 JPEG (compression=0) with shared header and mipmaps.
    /// </summary>
    public static byte[]? EncodeBlp1Jpeg(byte[] bgra, int width, int height, int quality, bool includeMipmaps, bool hasAlpha)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            return null;

        quality = Math.Clamp(quality, 30, 98);

        var mipLevels = new List<(int w, int h, byte[] px)> { (width, height, bgra) };
        if (includeMipmaps)
        {
            int cw = width, ch = height;
            byte[] cur = bgra;
            while ((cw > 1 || ch > 1) && mipLevels.Count < 16)
            {
                int nw = Math.Max(1, cw / 2);
                int nh = Math.Max(1, ch / 2);
                cur = DownsampleBox2x(cur, cw, ch, nw, nh);
                mipLevels.Add((nw, nh, cur));
                cw = nw;
                ch = nh;
            }
        }

        // Encode each mip level via WIC Cmyk32 (inverted BGRA -> 4-channel raw JPEG transform=0, matching WC3 BLP1)
        var encodedMips = new List<byte[]>(mipLevels.Count);
        foreach (var (mw, mh, px) in mipLevels)
        {
            var jpg = EncodeSingleBgraAsWc3Jpeg(px, mw, mh, quality, hasAlpha);
            if (jpg == null)
                return null;
            encodedMips.Add(jpg);
        }

        // Compute shared prefix header across all mip JPEGs (capped at first SOF0 0xFF 0xC0 marker)
        int maxHeader = FindSof0Offset(encodedMips[0]);
        if (maxHeader <= 2)
            maxHeader = Math.Min(encodedMips[0].Length, 624);

        int sharedLen = maxHeader;
        for (int i = 1; i < encodedMips.Count; i++)
        {
            int lim = Math.Min(sharedLen, encodedMips[i].Length);
            int k = 0;
            while (k < lim && encodedMips[0][k] == encodedMips[i][k])
                k++;
            sharedLen = k;
        }

        uint[] mipOffsets = new uint[16];
        uint[] mipSizes = new uint[16];
        uint cursor = (uint)(160 + sharedLen);
        for (int i = 0; i < encodedMips.Count; i++)
        {
            int tailLen = encodedMips[i].Length - sharedLen;
            mipOffsets[i] = cursor;
            mipSizes[i] = (uint)tailLen;
            cursor += (uint)tailLen;
        }

        using var ms = new MemoryStream((int)cursor);
        using var bw = new BinaryWriter(ms);
        bw.Write((byte)'B');
        bw.Write((byte)'L');
        bw.Write((byte)'P');
        bw.Write((byte)'1');
        bw.Write((uint)0); // Compression = 0 (JPEG)
        bw.Write((uint)(hasAlpha ? 8 : 0));
        bw.Write((uint)width);
        bw.Write((uint)height);
        bw.Write((uint)(hasAlpha ? 4 : 3)); // Extra
        bw.Write((uint)(encodedMips.Count > 1 ? 1 : 0)); // HasMipmaps
        for (int i = 0; i < 16; i++) bw.Write(mipOffsets[i]);
        for (int i = 0; i < 16; i++) bw.Write(mipSizes[i]);
        bw.Write((uint)sharedLen);
        bw.Write(encodedMips[0], 0, sharedLen);
        for (int i = 0; i < encodedMips.Count; i++)
        {
            bw.Write(encodedMips[i], sharedLen, encodedMips[i].Length - sharedLen);
        }

        return ms.ToArray();
    }

    private static byte[]? EncodeSingleBgraAsWc3Jpeg(byte[] bgra, int w, int h, int quality, bool hasAlpha)
    {
        // WIC Cmyk32 encodes 4 channels inverted (255 - val) with Adobe APP14 transform=0,
        // which is the exact inverse of BlpIconService.DecodeBlp1 and WC3's BLP1 JPEG decoder.
        var cmyk = new byte[w * h * 4];
        for (int i = 0; i + 3 < cmyk.Length; i += 4)
        {
            cmyk[i] = (byte)(255 - bgra[i]);         // B
            cmyk[i + 1] = (byte)(255 - bgra[i + 1]); // G
            cmyk[i + 2] = (byte)(255 - bgra[i + 2]); // R
            cmyk[i + 3] = hasAlpha ? (byte)(255 - bgra[i + 3]) : (byte)0; // A (255-255 = 0)
        }

        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Cmyk32, null, cmyk, w * 4);
        var enc = new JpegBitmapEncoder { QualityLevel = quality };
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    private static int FindSof0Offset(byte[] jpeg)
    {
        for (int i = 2; i + 1 < jpeg.Length; i++)
        {
            if (jpeg[i] == 0xFF && (jpeg[i + 1] == 0xC0 || jpeg[i + 1] == 0xC2))
                return i;
        }
        return -1;
    }

    private static bool HasNonOpaqueAlpha(byte[] bgra)
    {
        for (int i = 3; i < bgra.Length; i += 4)
        {
            if (bgra[i] < 250)
                return true;
        }
        return false;
    }

    private static byte[] ResampleBgra(byte[] src, int sw, int sh, int dw, int dh)
    {
        var dst = new byte[dw * dh * 4];
        float scaleX = (float)sw / dw;
        float scaleY = (float)sh / dh;
        for (int y = 0; y < dh; y++)
        {
            int sy0 = Math.Clamp((int)(y * scaleY), 0, sh - 1);
            int sy1 = Math.Clamp((int)((y + 1) * scaleY) - 1, sy0, sh - 1);
            for (int x = 0; x < dw; x++)
            {
                int sx0 = Math.Clamp((int)(x * scaleX), 0, sw - 1);
                int sx1 = Math.Clamp((int)((x + 1) * scaleX) - 1, sx0, sw - 1);
                long sb = 0, sg = 0, sr = 0, sa = 0, cnt = 0;
                for (int sy = sy0; sy <= sy1; sy++)
                {
                    int row = sy * sw;
                    for (int sx = sx0; sx <= sx1; sx++)
                    {
                        int idx = (row + sx) * 4;
                        sb += src[idx];
                        sg += src[idx + 1];
                        sr += src[idx + 2];
                        sa += src[idx + 3];
                        cnt++;
                    }
                }
                int di = (y * dw + x) * 4;
                dst[di] = (byte)(sb / cnt);
                dst[di + 1] = (byte)(sg / cnt);
                dst[di + 2] = (byte)(sr / cnt);
                dst[di + 3] = (byte)(sa / cnt);
            }
        }
        return dst;
    }

    private static byte[] DownsampleBox2x(byte[] src, int sw, int sh, int dw, int dh)
    {
        var dst = new byte[dw * dh * 4];
        for (int y = 0; y < dh; y++)
        {
            int sy0 = Math.Min(sh - 1, y * 2);
            int sy1 = Math.Min(sh - 1, sy0 + 1);
            for (int x = 0; x < dw; x++)
            {
                int sx0 = Math.Min(sw - 1, x * 2);
                int sx1 = Math.Min(sw - 1, sx0 + 1);
                int i00 = (sy0 * sw + sx0) * 4;
                int i10 = (sy0 * sw + sx1) * 4;
                int i01 = (sy1 * sw + sx0) * 4;
                int i11 = (sy1 * sw + sx1) * 4;
                int di = (y * dw + x) * 4;
                for (int c = 0; c < 4; c++)
                    dst[di + c] = (byte)((src[i00 + c] + src[i10 + c] + src[i01 + c] + src[i11 + c] + 2) >> 2);
            }
        }
        return dst;
    }

    private static void WriteU32(byte[] b, int off, uint val)
    {
        b[off] = (byte)(val & 0xFF);
        b[off + 1] = (byte)((val >> 8) & 0xFF);
        b[off + 2] = (byte)((val >> 16) & 0xFF);
        b[off + 3] = (byte)((val >> 24) & 0xFF);
    }
}
