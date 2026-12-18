using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using War3Net.Build.Common;
using War3Net.Build.Info;
using W3Studio.Models;

namespace W3Studio.Services;

/// <summary>
/// High-level terrain utilities inspired by HiveWE / World Editor:
/// 16-bit grayscale heightmap import/export and war3map.w3e tileset editing.
/// </summary>
public static class TerrainOperationsService
{
    public static readonly (char Code, string Name)[] OfficialTilesets =
    {
        ('L', "Lordaeron Summer"),
        ('F', "Lordaeron Fall"),
        ('W', "Lordaeron Winter"),
        ('A', "Ashenvale"),
        ('B', "Barrens"),
        ('C', "Felwood"),
        ('D', "Dungeon"),
        ('G', "Underground"),
        ('I', "Icecrown Glacier"),
        ('J', "Dalaran Ruins"),
        ('K', "Black Citadel"),
        ('N', "Northrend"),
        ('O', "Outland"),
        ('Q', "Village Fall"),
        ('V', "Village"),
        ('X', "Dalaran"),
        ('Y', "Cityscape"),
        ('Z', "Sunken Ruins")
    };

    private static readonly TerrainTileDefinition[] FallbackGroundTiles =
    {
        new("Ldrt", "Lordaeron Dirt", @"TerrainArt\LordaeronSummer\Lords_Dirt.blp", true),
        new("Ldro", "Lordaeron Rough Dirt", @"TerrainArt\LordaeronSummer\Lords_DirtRough.blp", true),
        new("Ldrg", "Lordaeron Grassy Dirt", @"TerrainArt\LordaeronSummer\Lords_DirtGrass.blp", true),
        new("Lrok", "Lordaeron Rock", @"TerrainArt\LordaeronSummer\Lords_Rock.blp", false),
        new("Lgrs", "Lordaeron Grass", @"TerrainArt\LordaeronSummer\Lords_Grass.blp", true),
        new("Lgrd", "Lordaeron Dark Grass", @"TerrainArt\LordaeronSummer\Lords_GrassDark.blp", true),
        new("Fdrt", "Lordaeron Fall Dirt", @"TerrainArt\LordaeronFall\Lordf_Dirt.blp", true),
        new("Fgrs", "Lordaeron Fall Grass", @"TerrainArt\LordaeronFall\Lordf_Grass.blp", true),
        new("Wdrt", "Lordaeron Winter Dirt", @"TerrainArt\LordaeronWinter\Lordw_Dirt.blp", true),
        new("Wsnw", "Lordaeron Winter Snow", @"TerrainArt\LordaeronWinter\Lordw_Snow.blp", true),
        new("Adrt", "Ashenvale Dirt", @"TerrainArt\Ashenvale\Ashen_Dirt.blp", true),
        new("Agrs", "Ashenvale Grass", @"TerrainArt\Ashenvale\Ashen_Grass.blp", true),
        new("Alvd", "Ashenvale Leaves", @"TerrainArt\Ashenvale\Ashen_Leaves.blp", true),
        new("Bdrt", "Barrens Dirt", @"TerrainArt\Barrens\Barrens_Dirt.blp", true),
        new("Bdsr", "Barrens Desert", @"TerrainArt\Barrens\Barrens_Desert.blp", false),
        new("Bgrs", "Barrens Grass", @"TerrainArt\Barrens\Barrens_Grass.blp", true),
        new("Ndrt", "Northrend Dirt", @"TerrainArt\Northrend\North_Dirt.blp", true),
        new("Nsnw", "Northrend Snow", @"TerrainArt\Northrend\North_Snow.blp", true),
        new("Vdrt", "Village Dirt", @"TerrainArt\Village\Village_Dirt.blp", true),
        new("Vgrs", "Village Grass", @"TerrainArt\Village\Village_Grass.blp", true),
        new("Vcbb", "Village Cobble Path", @"TerrainArt\Village\Village_CobblePath.blp", true),
        new("Ydrt", "Cityscape Dirt", @"TerrainArt\Cityscape\City_Dirt.blp", true),
        new("Ysqd", "Cityscape Square Tiles", @"TerrainArt\Cityscape\City_SquareTiles.blp", false),
        new("Ygsb", "Cityscape Black Marble", @"TerrainArt\Cityscape\City_BlackMarble.blp", false),
        new("Idrt", "Icecrown Dirt", @"TerrainArt\Icecrown\Ice_Dirt.blp", true),
        new("Isnw", "Icecrown Snow", @"TerrainArt\Icecrown\Ice_Snow.blp", true)
    };

    private static readonly CliffTileDefinition[] FallbackCliffTiles =
    {
        new("CLdi", "Lordaeron Dirt Cliff", "Ldrt", @"ReplaceableTextures\Cliff\Cliff0.blp"),
        new("CLgr", "Lordaeron Grass Cliff", "Lgrs", @"ReplaceableTextures\Cliff\Cliff1.blp"),
        new("CAdi", "Ashenvale Dirt Cliff", "Adrt", @"ReplaceableTextures\Cliff\Cliff0.blp"),
        new("CAgr", "Ashenvale Grass Cliff", "Agrs", @"ReplaceableTextures\Cliff\Cliff1.blp"),
        new("CBde", "Barrens Desert Cliff", "Bdsr", @"ReplaceableTextures\Cliff\Cliff0.blp"),
        new("CNdi", "Northrend Dirt Cliff", "Ndrt", @"ReplaceableTextures\Cliff\Cliff0.blp"),
        new("CNsn", "Northrend Snow Cliff", "Nsnw", @"ReplaceableTextures\Cliff\Cliff1.blp"),
        new("CYdi", "Cityscape Dirt Cliff", "Ydrt", @"ReplaceableTextures\Cliff\Cliff0.blp"),
        new("CYsq", "Cityscape Square Cliff", "Ysqd", @"ReplaceableTextures\Cliff\Cliff1.blp")
    };

    public static IReadOnlyList<TerrainTileDefinition> GetGroundTileCatalog(WarcraftBaseDataService? baseData)
    {
        if (baseData != null && baseData.TerrainTileCatalog.Count > 0)
            return baseData.TerrainTileCatalog;
        return FallbackGroundTiles;
    }

    public static IReadOnlyList<CliffTileDefinition> GetCliffTileCatalog(WarcraftBaseDataService? baseData)
    {
        if (baseData != null && baseData.CliffTileCatalog.Count > 0)
            return baseData.CliffTileCatalog;
        return FallbackCliffTiles;
    }

    public static (float MinZ, float MaxZ) ExportHeightmapPng(MapProject project, string outputPath)
    {
        var t = project?.Terrain ?? throw new ArgumentNullException(nameof(project));
        var raw = t.RawW3eBytes ?? throw new InvalidOperationException("El mapa no tiene datos de terreno (war3map.w3e).");

        int w = t.GridWidth;
        int h = t.GridHeight;
        int headerLen = TerrainBrushService.GetW3eCornerDataOffset(raw);
        if (headerLen < 0 || raw.Length < headerLen + w * h * 7)
            throw new InvalidOperationException("Cabecera war3map.w3e inválida.");

        float minZ = float.MaxValue;
        float maxZ = float.MinValue;
        var heights = new float[w * h];

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int off = headerLen + (y * w + x) * 7;
                ushort gRaw = BitConverter.ToUInt16(raw, off);
                int layer = raw[off + 6] & 0x0F;
                float z = ((gRaw - 8192) / 4f) + ((layer - 2) * 128f);
                heights[y * w + x] = z;
                if (z < minZ) minZ = z;
                if (z > maxZ) maxZ = z;
            }
        }

        float span = MathF.Max(1f, maxZ - minZ);
        var pixels = new ushort[w * h];
        for (int imgY = 0; imgY < h; imgY++)
        {
            // Flip vertically so North (+Y) is top of image
            int w3eY = h - 1 - imgY;
            for (int x = 0; x < w; x++)
            {
                float norm = Math.Clamp((heights[w3eY * w + x] - minZ) / span, 0f, 1f);
                pixels[imgY * w + x] = (ushort)MathF.Round(norm * 65535f);
            }
        }

        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Gray16, null, pixels, w * 2);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write);
        encoder.Save(fs);
        return (minZ, maxZ);
    }

    public static int ImportHeightmapFromImage(
        MapProject project,
        string imagePath,
        float targetMinZ,
        float targetMaxZ,
        bool smoothPass = false)
    {
        var t = project?.Terrain ?? throw new ArgumentNullException(nameof(project));
        var raw = t.RawW3eBytes ?? throw new InvalidOperationException("El mapa no tiene datos de terreno (war3map.w3e).");

        int w = t.GridWidth;
        int h = t.GridHeight;
        int headerLen = TerrainBrushService.GetW3eCornerDataOffset(raw);
        if (headerLen < 0 || raw.Length < headerLen + w * h * 7)
            throw new InvalidOperationException("Cabecera war3map.w3e inválida.");

        if (targetMaxZ < targetMinZ)
            (targetMinZ, targetMaxZ) = (targetMaxZ, targetMinZ);

        BitmapSource src;
        using (var fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            src = decoder.Frames[0];
        }

        var gray16 = src.Format == PixelFormats.Gray16
            ? src
            : new FormatConvertedBitmap(src, PixelFormats.Gray16, null, 0);

        int sw = gray16.PixelWidth;
        int sh = gray16.PixelHeight;
        if (sw <= 0 || sh <= 0)
            throw new InvalidOperationException("La imagen de heightmap está vacía.");

        var srcPixels = new ushort[sw * sh];
        gray16.CopyPixels(srcPixels, sw * 2, 0);

        var gridNorm = new float[w, h];
        for (int y = 0; y < h; y++)
        {
            // North (+Y) corresponds to top row of image (imgY = 0)
            float v = h > 1 ? ((h - 1 - y) / (float)(h - 1)) * (sh - 1) : 0f;
            int y0 = Math.Clamp((int)MathF.Floor(v), 0, sh - 1);
            int y1 = Math.Clamp(y0 + 1, 0, sh - 1);
            float fy = v - y0;

            for (int x = 0; x < w; x++)
            {
                float u = w > 1 ? (x / (float)(w - 1)) * (sw - 1) : 0f;
                int x0 = Math.Clamp((int)MathF.Floor(u), 0, sw - 1);
                int x1 = Math.Clamp(x0 + 1, 0, sw - 1);
                float fx = u - x0;

                float p00 = srcPixels[y0 * sw + x0] / 65535f;
                float p10 = srcPixels[y0 * sw + x1] / 65535f;
                float p01 = srcPixels[y1 * sw + x0] / 65535f;
                float p11 = srcPixels[y1 * sw + x1] / 65535f;
                gridNorm[x, y] = (p00 * (1f - fx) + p10 * fx) * (1f - fy) + (p01 * (1f - fx) + p11 * fx) * fy;
            }
        }

        if (smoothPass)
        {
            var smoothed = new float[w, h];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    float sum = 0f;
                    int cnt = 0;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = y + dy;
                        if ((uint)ny >= (uint)h) continue;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = x + dx;
                            if ((uint)nx >= (uint)w) continue;
                            sum += gridNorm[nx, ny];
                            cnt++;
                        }
                    }
                    smoothed[x, y] = cnt > 0 ? sum / cnt : gridNorm[x, y];
                }
            }
            gridNorm = smoothed;
        }

        t.GroundHeights ??= new float[w, h];
        float span = targetMaxZ - targetMinZ;
        int modified = 0;

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int off = headerLen + (y * w + x) * 7;
                int layer = raw[off + 6] & 0x0F;
                float worldZ = targetMinZ + gridNorm[x, y] * span;
                float relZ = worldZ - ((layer - 2) * 128f);
                ushort rawH = (ushort)Math.Clamp((int)MathF.Round(relZ * 4f + 8192f), 0, 16383);

                ushort prevH = BitConverter.ToUInt16(raw, off);
                if (prevH != rawH)
                {
                    raw[off] = (byte)(rawH & 0xFF);
                    raw[off + 1] = (byte)((rawH >> 8) & 0xFF);
                    modified++;
                }
                t.GroundHeights[x, y] = ((rawH - 8192) / 4f) + ((layer - 2) * 128f);
            }
        }

        project.HasTerrainEdits = true;
        project.RawMpqFiles["war3map.w3e"] = raw;
        return modified;
    }

    public static void ApplyTilesetConfiguration(
        MapProject project,
        char newTileset,
        IReadOnlyList<string> newGroundTiles,
        IReadOnlyList<string> newCliffTiles,
        IReadOnlyDictionary<int, int>? groundIndexRemap = null)
    {
        var t = project?.Terrain ?? throw new ArgumentNullException(nameof(project));
        var oldRaw = t.RawW3eBytes ?? throw new InvalidOperationException("El mapa no tiene datos de terreno (war3map.w3e).");
        if (newGroundTiles.Count == 0 || newGroundTiles.Count > 16)
            throw new ArgumentOutOfRangeException(nameof(newGroundTiles), "Debe haber entre 1 y 16 texturas de suelo.");
        if (newCliffTiles.Count == 0 || newCliffTiles.Count > 16)
            throw new ArgumentOutOfRangeException(nameof(newCliffTiles), "Debe haber entre 1 y 16 texturas de acantilado.");

        int oldHeaderLen = TerrainBrushService.GetW3eCornerDataOffset(oldRaw);
        int w = t.GridWidth;
        int h = t.GridHeight;
        int cornerBytesLen = w * h * 7;
        if (oldHeaderLen < 0 || oldRaw.Length < oldHeaderLen + cornerBytesLen)
            throw new InvalidOperationException("Cabecera war3map.w3e inválida.");

        using var ms = new MemoryStream(37 + 4 * newGroundTiles.Count + 4 * newCliffTiles.Count + cornerBytesLen);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        bw.Write(Encoding.ASCII.GetBytes("W3E!"));
        bw.Write(11); // version
        bw.Write((byte)newTileset);
        bw.Write(1); // custom tileset = true

        bw.Write(newGroundTiles.Count);
        foreach (var tile in newGroundTiles)
        {
            var code = (tile ?? "Ldrt").PadRight(4).Substring(0, 4);
            bw.Write(Encoding.ASCII.GetBytes(code));
        }

        bw.Write(newCliffTiles.Count);
        foreach (var cliff in newCliffTiles)
        {
            var code = (cliff ?? "CLdi").PadRight(4).Substring(0, 4);
            bw.Write(Encoding.ASCII.GetBytes(code));
        }

        bw.Write(w);
        bw.Write(h);
        bw.Write(t.OffsetX);
        bw.Write(t.OffsetY);

        var cornerData = new byte[cornerBytesLen];
        Buffer.BlockCopy(oldRaw, oldHeaderLen, cornerData, 0, cornerBytesLen);

        int maxGroundIdx = newGroundTiles.Count - 1;
        int maxCliffIdx = newCliffTiles.Count - 1;
        t.TextureIndices ??= new byte[w, h];

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int off = (y * w + x) * 7;
                int oldGround = cornerData[off + 4] & 0x0F;
                int mappedGround = groundIndexRemap != null && groundIndexRemap.TryGetValue(oldGround, out var remapped)
                    ? Math.Clamp(remapped, 0, maxGroundIdx)
                    : Math.Clamp(oldGround, 0, maxGroundIdx);
                cornerData[off + 4] = (byte)((cornerData[off + 4] & 0xF0) | mappedGround);
                t.TextureIndices[x, y] = (byte)mappedGround;

                int oldCliffTex = (cornerData[off + 6] >> 4) & 0x0F;
                if (oldCliffTex > maxCliffIdx)
                    cornerData[off + 6] = (byte)((maxCliffIdx << 4) | (cornerData[off + 6] & 0x0F));
            }
        }

        bw.Write(cornerData);
        bw.Flush();

        t.Tileset = newTileset;
        t.GroundTiles.Clear();
        t.GroundTiles.AddRange(newGroundTiles.Select(c => c.PadRight(4).Substring(0, 4)));
        t.CliffTiles.Clear();
        t.CliffTiles.AddRange(newCliffTiles.Select(c => c.PadRight(4).Substring(0, 4)));
        t.RawW3eBytes = ms.ToArray();

        project.HasTerrainEdits = true;
        project.RawMpqFiles["war3map.w3e"] = t.RawW3eBytes;
    }

    /// <summary>
    /// Counts how many terrain corners use each ground texture index (0..15) in war3map.w3e.
    /// </summary>
    public static int[] CountGroundTileUsage(MapProject project)
    {
        var counts = new int[16];
        var t = project?.Terrain;
        var raw = t?.RawW3eBytes;
        if (t == null || raw == null)
            return counts;

        int headerLen = TerrainBrushService.GetW3eCornerDataOffset(raw);
        int totalCorners = t.GridWidth * t.GridHeight;
        if (headerLen < 0 || totalCorners <= 0 || raw.Length < headerLen + totalCorners * 7)
            return counts;

        for (int i = 0; i < totalCorners; i++)
        {
            int texIdx = raw[headerLen + i * 7 + 4] & 0x0F;
            counts[texIdx]++;
        }
        return counts;
    }

    public sealed record MapResizeResult(
        int OldCellsWidth,
        int OldCellsHeight,
        int NewCellsWidth,
        int NewCellsHeight,
        float ShiftWorldX,
        float ShiftWorldY,
        int ShiftedUnits,
        int ShiftedDoodads,
        int ShiftedRegions,
        int ShiftedCameras);

    public sealed class TerrainClipboardBlock
    {
        public int WidthCorners { get; init; }
        public int HeightCorners { get; init; }
        public int OriginCornerX { get; init; }
        public int OriginCornerY { get; init; }
        public byte[] Corners7Bytes { get; init; } = Array.Empty<byte>();
        public List<(float RelX, float RelY, W3PlacedUnit Unit)> Units { get; } = new();
        public List<(float RelX, float RelY, W3PlacedDoodad Doodad)> Doodads { get; } = new();
    }

    /// <summary>
    /// Expands or crops the map in official World Editor 1.27b multiples of 32 cells on each edge,
    /// synchronizing war3map.w3e, war3map.wpm, war3map.shd, war3map.w3i (CameraBounds &amp; Complements),
    /// and world coordinates of all placed units, doodads, regions, cameras, and player start locations.
    /// </summary>
    public static MapResizeResult ResizeMapTerrain(
        MapProject project,
        int deltaLeftCells,
        int deltaRightCells,
        int deltaBottomCells,
        int deltaTopCells,
        int? compLeft = null,
        int? compRight = null,
        int? compBottom = null,
        int? compTop = null)
    {
        var t = project?.Terrain ?? throw new ArgumentNullException(nameof(project));
        var oldRaw = t.RawW3eBytes ?? throw new InvalidOperationException("El mapa no tiene datos de terreno (war3map.w3e).");

        if (deltaLeftCells % 32 != 0 || deltaRightCells % 32 != 0 ||
            deltaBottomCells % 32 != 0 || deltaTopCells % 32 != 0)
        {
            throw new ArgumentException("Los cambios de tamaño del mapa deben ser múltiplos exactos de 32 celdas (regla de Warcraft III 1.27b).");
        }

        int oldW = t.GridWidth;
        int oldH = t.GridHeight;
        int oldCellsW = oldW - 1;
        int oldCellsH = oldH - 1;
        int newCellsW = oldCellsW + deltaLeftCells + deltaRightCells;
        int newCellsH = oldCellsH + deltaBottomCells + deltaTopCells;

        if (newCellsW < 32 || newCellsW > 480 || newCellsH < 32 || newCellsH > 480)
        {
            throw new ArgumentOutOfRangeException(nameof(deltaLeftCells),
                $"El tamaño resultante ({newCellsW}×{newCellsH}) está fuera del rango soportado (32×32 a 480×480).");
        }

        int headerLen = TerrainBrushService.GetW3eCornerDataOffset(oldRaw);
        if (headerLen < 37 || oldRaw.Length < headerLen + oldW * oldH * 7)
            throw new InvalidOperationException("Cabecera war3map.w3e inválida.");

        int newW = newCellsW + 1;
        int newH = newCellsH + 1;
        float oldOffsetX = t.OffsetX;
        float oldOffsetY = t.OffsetY;
        float newOffsetX = -newCellsW * 64f;
        float newOffsetY = -newCellsH * 64f;

        // World shift so every preserved corner (oldX -> oldX + deltaLeftCells) stays anchored under its entities
        float shiftX = (newOffsetX + deltaLeftCells * 128f) - oldOffsetX;
        float shiftY = (newOffsetY + deltaBottomCells * 128f) - oldOffsetY;

        // 1. Rebuild war3map.w3e with exact header + resized 7-byte corners
        int dimsOffset = headerLen - 16; // width(4) + height(4) + offsetX(4) + offsetY(4)
        var newW3e = new byte[headerLen + newW * newH * 7];
        Buffer.BlockCopy(oldRaw, 0, newW3e, 0, dimsOffset);
        Buffer.BlockCopy(BitConverter.GetBytes(newW), 0, newW3e, dimsOffset, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(newH), 0, newW3e, dimsOffset + 4, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(newOffsetX), 0, newW3e, dimsOffset + 8, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(newOffsetY), 0, newW3e, dimsOffset + 12, 4);

        for (int ny = 0; ny < newH; ny++)
        {
            int srcY = Math.Clamp(ny - deltaBottomCells, 0, oldH - 1);
            bool outsideY = (ny - deltaBottomCells) < 0 || (ny - deltaBottomCells) >= oldH;
            for (int nx = 0; nx < newW; nx++)
            {
                int srcX = Math.Clamp(nx - deltaLeftCells, 0, oldW - 1);
                bool outsideX = (nx - deltaLeftCells) < 0 || (nx - deltaLeftCells) >= oldW;
                int srcOff = headerLen + (srcY * oldW + srcX) * 7;
                int dstOff = headerLen + (ny * newW + nx) * 7;
                Buffer.BlockCopy(oldRaw, srcOff, newW3e, dstOff, 7);

                if (outsideX || outsideY)
                {
                    // Clear ramp flag on extrapolated border corners so newly added areas stay clean
                    newW3e[dstOff + 4] &= unchecked((byte)~0x10);
                }
            }
        }

        // Update W3TerrainData in-memory arrays
        t.GridWidth = newW;
        t.GridHeight = newH;
        t.OffsetX = newOffsetX;
        t.OffsetY = newOffsetY;
        t.RawW3eBytes = newW3e;
        t.GroundHeights = new float[newW, newH];
        t.TextureIndices = new byte[newW, newH];
        t.CliffLevels = new byte[newW, newH];
        t.WaterFlags = new bool[newW, newH];
        t.WaterDepths = new float[newW, newH];
        t.RampFlags = new bool[newW, newH];
        t.BoundaryFlags = new bool[newW, newH];

        for (int ny = 0; ny < newH; ny++)
        {
            for (int nx = 0; nx < newW; nx++)
            {
                int off = headerLen + (ny * newW + nx) * 7;
                TerrainBrushService.SyncCornerArraysFromRaw(t, newW3e, nx, ny, off);
            }
        }

        project.RawMpqFiles["war3map.w3e"] = newW3e;

        // 2. Resize war3map.wpm (4x4 pathing subcells per terrain cell)
        int oldWpmW = oldCellsW * 4;
        int oldWpmH = oldCellsH * 4;
        int newWpmW = newCellsW * 4;
        int newWpmH = newCellsH * 4;
        var newWpm = new byte[16 + newWpmW * newWpmH];
        Encoding.ASCII.GetBytes("MP3W").CopyTo(newWpm, 0);
        BitConverter.GetBytes(0).CopyTo(newWpm, 4);
        BitConverter.GetBytes(newWpmW).CopyTo(newWpm, 8);
        BitConverter.GetBytes(newWpmH).CopyTo(newWpm, 12);

        if (project.RawMpqFiles.TryGetValue("war3map.wpm", out var oldWpm) &&
            oldWpm != null && oldWpm.Length >= 16 + oldWpmW * oldWpmH)
        {
            int shiftSubX = deltaLeftCells * 4;
            int shiftSubY = deltaBottomCells * 4;
            for (int ny = 0; ny < newWpmH; ny++)
            {
                int sy = ny - shiftSubY;
                if (sy < 0 || sy >= oldWpmH) continue;
                for (int nx = 0; nx < newWpmW; nx++)
                {
                    int sx = nx - shiftSubX;
                    if (sx < 0 || sx >= oldWpmW) continue;
                    newWpm[16 + ny * newWpmW + nx] = oldWpm[16 + sy * oldWpmW + sx];
                }
            }
        }
        project.RawMpqFiles["war3map.wpm"] = newWpm;

        // 3. Resize war3map.shd (4x4 1-byte shadow subcells per terrain cell)
        var newShd = new byte[newWpmW * newWpmH];
        var oldShd = project.RawMpqFiles.TryGetValue("war3map.shd", out var rawShd) ? rawShd : null;
        if (oldShd != null && oldShd.Length >= oldWpmW * oldWpmH)
        {
            int shiftSubX = deltaLeftCells * 4;
            int shiftSubY = deltaBottomCells * 4;
            for (int ny = 0; ny < newWpmH; ny++)
            {
                int sy = ny - shiftSubY;
                if (sy < 0 || sy >= oldWpmH) continue;
                for (int nx = 0; nx < newWpmW; nx++)
                {
                    int sx = nx - shiftSubX;
                    if (sx < 0 || sx >= oldWpmW) continue;
                    newShd[ny * newWpmW + nx] = oldShd[sy * oldWpmW + sx];
                }
            }
        }
        project.RawMpqFiles["war3map.shd"] = newShd;

        // 4. Shift placed units, doodads, regions, cameras, and player start locations
        float minWorldX = t.OffsetX;
        float maxWorldX = t.MaxX;
        float minWorldY = t.OffsetY;
        float maxWorldY = t.MaxY;

        int shiftedUnits = 0;
        foreach (var u in project.PlacedUnits)
        {
            u.X = Math.Clamp(u.X + shiftX, minWorldX, maxWorldX);
            u.Y = Math.Clamp(u.Y + shiftY, minWorldY, maxWorldY);
            shiftedUnits++;
        }

        int shiftedDoodads = 0;
        foreach (var d in project.PlacedDoodads)
        {
            d.X = Math.Clamp(d.X + shiftX, minWorldX, maxWorldX);
            d.Y = Math.Clamp(d.Y + shiftY, minWorldY, maxWorldY);
            shiftedDoodads++;
        }

        int shiftedRegions = 0;
        foreach (var r in project.Regions)
        {
            r.Left = Math.Clamp(r.Left + shiftX, minWorldX, maxWorldX);
            r.Right = Math.Clamp(r.Right + shiftX, minWorldX, maxWorldX);
            r.Bottom = Math.Clamp(r.Bottom + shiftY, minWorldY, maxWorldY);
            r.Top = Math.Clamp(r.Top + shiftY, minWorldY, maxWorldY);
            shiftedRegions++;
        }

        int shiftedCameras = 0;
        foreach (var c in project.Cameras)
        {
            c.TargetX = Math.Clamp(c.TargetX + shiftX, minWorldX, maxWorldX);
            c.TargetY = Math.Clamp(c.TargetY + shiftY, minWorldY, maxWorldY);
            shiftedCameras++;
        }

        // 5. Sync MapInfo (war3map.w3i): Player start positions, CameraBoundsComplements, PlayableMapArea, CameraBounds
        if (project.MapInfo != null)
        {
            foreach (var p in project.MapInfo.Players)
            {
                p.StartPosition = new Vector2(
                    Math.Clamp(p.StartPosition.X + shiftX, minWorldX, maxWorldX),
                    Math.Clamp(p.StartPosition.Y + shiftY, minWorldY, maxWorldY));
            }

            var oldComp = project.MapInfo.CameraBoundsComplements;
            int cL = compLeft ?? (oldComp?.Left > 0 ? oldComp.Left : 6);
            int cR = compRight ?? (oldComp?.Right > 0 ? oldComp.Right : 6);
            int cB = compBottom ?? (oldComp?.Bottom > 0 ? oldComp.Bottom : 4);
            int cT = compTop ?? (oldComp?.Top > 0 ? oldComp.Top : 4);
            UpdateCameraBounds(project, cL, cR, cB, cT);
        }

        project.HasTerrainEdits = true;
        project.HasScenarioEdits = true;
        project.HasUnitDoodadEdits = true;

        return new MapResizeResult(
            oldCellsW, oldCellsH,
            newCellsW, newCellsH,
            shiftX, shiftY,
            shiftedUnits, shiftedDoodads, shiftedRegions, shiftedCameras);
    }

    /// <summary>
    /// Updates war3map.w3i CameraBoundsComplements, PlayableMapAreaWidth/Height, and CameraBounds quadrilateral
    /// according to Warcraft III 1.27b's exact cell margin rules.
    /// </summary>
    public static void UpdateCameraBounds(MapProject project, int compLeft, int compRight, int compBottom, int compTop)
    {
        if (project?.MapInfo == null)
            return;

        var t = project.Terrain;
        int cellsW = Math.Max(32, t.GridWidth - 1);
        int cellsH = Math.Max(32, t.GridHeight - 1);

        int cL = Math.Clamp(compLeft, 0, Math.Max(0, cellsW / 2 - 4));
        int cR = Math.Clamp(compRight, 0, Math.Max(0, cellsW / 2 - 4));
        int cB = Math.Clamp(compBottom, 0, Math.Max(0, cellsH / 2 - 4));
        int cT = Math.Clamp(compTop, 0, Math.Max(0, cellsH / 2 - 4));

        var info = project.MapInfo;
        info.CameraBoundsComplements = new RectangleMargins(cL, cR, cB, cT);
        info.PlayableMapAreaWidth = Math.Max(8, cellsW - cL - cR);
        info.PlayableMapAreaHeight = Math.Max(8, cellsH - cB - cT);

        float minX = t.OffsetX + cL * 128f;
        float maxX = t.OffsetX + (cellsW - cR) * 128f;
        float minY = t.OffsetY + cB * 128f;
        float maxY = t.OffsetY + (cellsH - cT) * 128f;

        // WC3 WE shrinks camera bounds by 2 tiles (256u) inside playable bounds on each side
        float camMinX = Math.Min(maxX, minX + 256f);
        float camMaxX = Math.Max(camMinX, maxX - 256f);
        float camMinY = Math.Min(maxY, minY + 256f);
        float camMaxY = Math.Max(camMinY, maxY - 256f);

        info.CameraBounds = new Quadrilateral(
            new Vector2(camMinX, camMinY),
            new Vector2(camMaxX, camMaxY),
            new Vector2(camMinX, camMaxY),
            new Vector2(camMaxX, camMinY));
        project.HasScenarioEdits = true;
    }

    /// <summary>
    /// Copies a rectangular block of war3map.w3e 7-byte terrain corners (heights, water, textures, blight,
    /// cliff layers, ramps, variations) and optionally all units &amp; doodads inside the block bounds.
    /// </summary>
    public static TerrainClipboardBlock CopyTerrainBlock(
        MapProject project,
        int minCornerX,
        int minCornerY,
        int maxCornerX,
        int maxCornerY,
        bool includeEntities = true)
    {
        var t = project?.Terrain ?? throw new ArgumentNullException(nameof(project));
        var raw = t.RawW3eBytes ?? throw new InvalidOperationException("El mapa no tiene datos de terreno (war3map.w3e).");
        int w = t.GridWidth;
        int h = t.GridHeight;
        int headerLen = TerrainBrushService.GetW3eCornerDataOffset(raw);
        if (headerLen < 0 || raw.Length < headerLen + w * h * 7)
            throw new InvalidOperationException("Cabecera war3map.w3e inválida.");

        int x0 = Math.Clamp(Math.Min(minCornerX, maxCornerX), 0, w - 1);
        int x1 = Math.Clamp(Math.Max(minCornerX, maxCornerX), 0, w - 1);
        int y0 = Math.Clamp(Math.Min(minCornerY, maxCornerY), 0, h - 1);
        int y1 = Math.Clamp(Math.Max(minCornerY, maxCornerY), 0, h - 1);

        int bw = x1 - x0 + 1;
        int bh = y1 - y0 + 1;
        var bytes = new byte[bw * bh * 7];

        for (int ly = 0; ly < bh; ly++)
        {
            for (int lx = 0; lx < bw; lx++)
            {
                int srcOff = headerLen + ((y0 + ly) * w + (x0 + lx)) * 7;
                int dstOff = (ly * bw + lx) * 7;
                Buffer.BlockCopy(raw, srcOff, bytes, dstOff, 7);
            }
        }

        var block = new TerrainClipboardBlock
        {
            WidthCorners = bw,
            HeightCorners = bh,
            OriginCornerX = x0,
            OriginCornerY = y0,
            Corners7Bytes = bytes
        };

        if (includeEntities)
        {
            float worldMinX = t.OffsetX + x0 * 128f;
            float worldMaxX = t.OffsetX + x1 * 128f;
            float worldMinY = t.OffsetY + y0 * 128f;
            float worldMaxY = t.OffsetY + y1 * 128f;

            foreach (var u in project.PlacedUnits)
            {
                if (u.IsStartLocation) continue;
                if (u.X >= worldMinX && u.X <= worldMaxX && u.Y >= worldMinY && u.Y <= worldMaxY)
                {
                    block.Units.Add((u.X - worldMinX, u.Y - worldMinY, CloneUnitShallow(u)));
                }
            }

            foreach (var d in project.PlacedDoodads)
            {
                if (d.X >= worldMinX && d.X <= worldMaxX && d.Y >= worldMinY && d.Y <= worldMaxY)
                {
                    block.Doodads.Add((d.X - worldMinX, d.Y - worldMinY, CloneDoodadShallow(d)));
                }
            }
        }

        return block;
    }

    /// <summary>
    /// Pastes a previously copied <see cref="TerrainClipboardBlock"/> into <paramref name="project"/> at
    /// (<paramref name="targetCornerX"/>, <paramref name="targetCornerY"/>), returning a <see cref="TerrainDabResult"/>
    /// plus before/after byte patches for Undo/Redo and the newly created units/doodads.
    /// </summary>
    public static TerrainDabResult PasteTerrainBlock(
        MapProject project,
        int targetCornerX,
        int targetCornerY,
        TerrainClipboardBlock block,
        bool pasteEntities,
        out List<(int CornerIndex, byte[] Bytes7)> undoBefore,
        out List<(int CornerIndex, byte[] Bytes7)> undoAfter,
        out List<W3PlacedUnit> pastedUnits,
        out List<W3PlacedDoodad> pastedDoodads)
    {
        undoBefore = new List<(int, byte[])>();
        undoAfter = new List<(int, byte[])>();
        pastedUnits = new List<W3PlacedUnit>();
        pastedDoodads = new List<W3PlacedDoodad>();

        var result = new TerrainDabResult();
        var t = project?.Terrain ?? throw new ArgumentNullException(nameof(project));
        var raw = t.RawW3eBytes ?? throw new InvalidOperationException("El mapa no tiene datos de terreno (war3map.w3e).");
        if (block == null || block.WidthCorners <= 0 || block.HeightCorners <= 0)
            return result;

        int w = t.GridWidth;
        int h = t.GridHeight;
        int headerLen = TerrainBrushService.GetW3eCornerDataOffset(raw);
        if (headerLen < 0 || raw.Length < headerLen + w * h * 7)
            return result;

        int maxGroundIdx = Math.Max(0, t.GroundTiles.Count - 1);
        int maxCliffIdx = Math.Max(0, t.CliffTiles.Count - 1);
        int dirtyMinX = int.MaxValue, dirtyMaxX = int.MinValue;
        int dirtyMinY = int.MaxValue, dirtyMaxY = int.MinValue;

        for (int ly = 0; ly < block.HeightCorners; ly++)
        {
            int dy = targetCornerY + ly;
            if (dy < 0 || dy >= h) continue;
            for (int lx = 0; lx < block.WidthCorners; lx++)
            {
                int dx = targetCornerX + lx;
                if (dx < 0 || dx >= w) continue;

                int cornerIdx = dy * w + dx;
                int dstOff = headerLen + cornerIdx * 7;
                int srcOff = (ly * block.WidthCorners + lx) * 7;

                var before = new byte[7];
                Buffer.BlockCopy(raw, dstOff, before, 0, 7);

                var after = new byte[7];
                Buffer.BlockCopy(block.Corners7Bytes, srcOff, after, 0, 7);

                // Clamp ground & cliff texture indices to destination tileset palette
                int gTex = Math.Clamp(after[4] & 0x0F, 0, maxGroundIdx);
                after[4] = (byte)((after[4] & 0xF0) | gTex);
                int cTex = Math.Clamp((after[6] >> 4) & 0x0F, 0, maxCliffIdx);
                after[6] = (byte)((cTex << 4) | (after[6] & 0x0F));

                bool changed = false;
                for (int b = 0; b < 7; b++)
                {
                    if (before[b] != after[b]) { changed = true; break; }
                }
                if (!changed) continue;

                if (before[6] != after[6] || ((before[4] & 0x50) != (after[4] & 0x50)) ||
                    (BitConverter.ToUInt16(before, 2) != BitConverter.ToUInt16(after, 2) && (after[4] & 0x40) != 0))
                {
                    result.CliffsChanged = true;
                }

                Buffer.BlockCopy(after, 0, raw, dstOff, 7);
                undoBefore.Add((cornerIdx, before));
                undoAfter.Add((cornerIdx, after));
                result.Patches.Add(TerrainBrushService.SyncCornerArraysFromRaw(t, raw, dx, dy, dstOff));
                result.Modified = true;

                dirtyMinX = Math.Min(dirtyMinX, dx);
                dirtyMaxX = Math.Max(dirtyMaxX, dx);
                dirtyMinY = Math.Min(dirtyMinY, dy);
                dirtyMaxY = Math.Max(dirtyMaxY, dy);
            }
        }

        if (result.Modified)
        {
            result.MinX = dirtyMinX;
            result.MaxX = dirtyMaxX;
            result.MinY = dirtyMinY;
            result.MaxY = dirtyMaxY;
            project.HasTerrainEdits = true;
            project.RawMpqFiles["war3map.w3e"] = raw;
        }

        if (pasteEntities)
        {
            float targetOriginX = t.OffsetX + targetCornerX * 128f;
            float targetOriginY = t.OffsetY + targetCornerY * 128f;
            int nextUnitNum = project.PlacedUnits.Count > 0 ? project.PlacedUnits.Max(u => u.CreationNumber) + 1 : 0;
            int nextDoodadNum = project.PlacedDoodads.Count > 0 ? project.PlacedDoodads.Max(d => d.CreationNumber) + 1 : 0;

            foreach (var (relX, relY, srcUnit) in block.Units)
            {
                float wx = targetOriginX + relX;
                float wy = targetOriginY + relY;
                if (wx < t.OffsetX || wx > t.MaxX || wy < t.OffsetY || wy > t.MaxY)
                    continue;
                var clone = CloneUnitShallow(srcUnit);
                clone.CreationNumber = nextUnitNum++;
                clone.X = wx;
                clone.Y = wy;
                project.PlacedUnits.Add(clone);
                pastedUnits.Add(clone);
            }

            foreach (var (relX, relY, srcDoodad) in block.Doodads)
            {
                float wx = targetOriginX + relX;
                float wy = targetOriginY + relY;
                if (wx < t.OffsetX || wx > t.MaxX || wy < t.OffsetY || wy > t.MaxY)
                    continue;
                var clone = CloneDoodadShallow(srcDoodad);
                clone.CreationNumber = nextDoodadNum++;
                clone.X = wx;
                clone.Y = wy;
                project.PlacedDoodads.Add(clone);
                pastedDoodads.Add(clone);
            }

            if (pastedUnits.Count > 0 || pastedDoodads.Count > 0)
                project.HasUnitDoodadEdits = true;
        }

        return result;
    }

    private static W3PlacedUnit CloneUnitShallow(W3PlacedUnit src)
    {
        var copy = new W3PlacedUnit
        {
            Rawcode = src.Rawcode,
            Name = src.Name,
            CreationNumber = src.CreationNumber,
            Variation = src.Variation,
            PlayerId = src.PlayerId,
            X = src.X,
            Y = src.Y,
            Z = src.Z,
            AngleRadians = src.AngleRadians,
            Scale = src.Scale,
            ScaleY = src.ScaleY,
            ScaleZ = src.ScaleZ,
            Flags = src.Flags,
            HP = src.HP,
            MP = src.MP,
            GoldAmount = src.GoldAmount,
            TargetAcquisition = src.TargetAcquisition,
            Level = src.Level,
            HeroStrength = src.HeroStrength,
            HeroAgility = src.HeroAgility,
            HeroIntelligence = src.HeroIntelligence,
            CustomPlayerColorId = src.CustomPlayerColorId,
            WaygateDestinationRegionId = src.WaygateDestinationRegionId,
            ItemTablePointer = src.ItemTablePointer,
            RandomDataMode = src.RandomDataMode,
            RandomAnyLevel = src.RandomAnyLevel,
            RandomAnyItemClass = src.RandomAnyItemClass,
            RandomGlobalTableId = src.RandomGlobalTableId,
            RandomGlobalTableColumn = src.RandomGlobalTableColumn,
            IsItem = src.IsItem,
            IsBuilding = src.IsBuilding
        };
        foreach (var set in src.ItemDropSets)
            copy.ItemDropSets.Add(set.Select(i => new W3UnitItemDrop { ItemRawcode = i.ItemRawcode, Chance = i.Chance }).ToList());
        foreach (var inv in src.InventoryItems)
            copy.InventoryItems.Add(new W3InventorySlotItem { Slot = inv.Slot, ItemRawcode = inv.ItemRawcode });
        foreach (var ru in src.RandomCustomUnits)
            copy.RandomCustomUnits.Add(new W3RandomUnitEntry { UnitRawcode = ru.UnitRawcode, Chance = ru.Chance });
        return copy;
    }

    private static W3PlacedDoodad CloneDoodadShallow(W3PlacedDoodad src)
    {
        return new W3PlacedDoodad
        {
            Rawcode = src.Rawcode,
            Name = src.Name,
            CreationNumber = src.CreationNumber,
            Variation = src.Variation,
            X = src.X,
            Y = src.Y,
            Z = src.Z,
            AngleRadians = src.AngleRadians,
            Scale = src.Scale,
            ScaleY = src.ScaleY,
            ScaleZ = src.ScaleZ,
            Flags = src.Flags,
            Life = src.Life,
            IsDestructible = src.IsDestructible
        };
    }
}

