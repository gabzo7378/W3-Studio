using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using W3Studio.Models;

namespace W3Studio.Services;

public enum CreepCampStrength
{
    Weak = 0,   // Total level 1..9   (Green)
    Medium = 1, // Total level 10..19 (Orange)
    Strong = 2  // Total level >= 20  (Red)
}

public readonly record struct MinimapCreepCamp(
    float X,
    float Y,
    int TotalLevel,
    int UnitCount,
    CreepCampStrength Strength);

/// <summary>
/// Renders authentic Warcraft III World Editor 256x256 minimaps:
/// - Decodes the map's real war3mapMap.blp (or war3mapMap.tga) when present and terrain is unmodified,
///   or synthesizes terrain + deep/shallow water + cliff shading + forest trees when terrain is edited.
/// - Dynamically overlays Player Units &amp; Buildings (in WC3 team colors), Gold Mines, Neutral Passive Buildings
///   (yellow house icon), Clustered Creep Camps (green/orange/red dots by total level), and Player Start Locations (team-colored X).
/// </summary>
public static class MinimapRenderService
{
    public const int MinimapSize = 256;
    public const float CreepCampClusterRadius = 750f;

    private static readonly (byte R, byte G, byte B)[] PlayerTeamColors =
    {
        (0xFF, 0x03, 0x03), // 0: Red
        (0x00, 0x42, 0xFF), // 1: Blue
        (0x1C, 0xE6, 0xB9), // 2: Teal
        (0x54, 0x00, 0x81), // 3: Purple
        (0xFF, 0xFC, 0x00), // 4: Yellow
        (0xFE, 0x8A, 0x0E), // 5: Orange
        (0x20, 0xC0, 0x00), // 6: Green
        (0xE5, 0x5B, 0xB0), // 7: Pink
        (0x95, 0x96, 0x97), // 8: Gray
        (0x7E, 0xBF, 0xF1), // 9: Light Blue
        (0x10, 0x62, 0x46), // 10: Dark Green
        (0x4E, 0x2A, 0x04), // 11: Brown
    };

    private static readonly HashSet<string> GoldMineRawcodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ngol", "ugol", "egol"
    };

    private static readonly HashSet<string> KnownNeutralBuildingRawcodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "nmer", "ntav", "ngme", "nmrk", "nfoh", "nfom", "nwgt", "ngad", "nshp",
        "ndrk", "nbse", "nbsm", "nmoo", "npgf", "npgr", "nemp", "nfrt", "nban",
        "ncop", "ncp2", "ncp3", "nten", "ntn2"
    };

    private static byte[]? _cachedGoldIconBgra;
    private static int _cachedGoldW;
    private static int _cachedGoldH;

    private static byte[]? _cachedNeutralBldgBgra;
    private static int _cachedNeutralW;
    private static int _cachedNeutralH;

    public static (byte R, byte G, byte B) GetPlayerTeamColor(int playerId)
    {
        if (playerId >= 0 && playerId < PlayerTeamColors.Length)
            return PlayerTeamColors[playerId];
        return (0xE8, 0xE8, 0xE8);
    }

    public static bool IsGoldMine(string? rawcode) =>
        !string.IsNullOrWhiteSpace(rawcode) && GoldMineRawcodes.Contains(rawcode.Trim());

    public static bool IsNeutralPassiveBuilding(
        W3PlacedUnit unit,
        MapProject project,
        WarcraftBaseDataService? baseData)
    {
        if (unit.IsStartLocation || string.IsNullOrWhiteSpace(unit.Rawcode) || IsGoldMine(unit.Rawcode))
            return false;

        if (KnownNeutralBuildingRawcodes.Contains(unit.Rawcode))
            return true;

        bool isBldg = unit.IsBuilding || PathingService.IsUnitBuilding(unit.Rawcode, project, baseData);
        return isBldg && unit.PlayerId >= 12;
    }

    public static List<MinimapCreepCamp> ComputeCreepCamps(
        MapProject project,
        WarcraftBaseDataService? baseData = null)
    {
        var creeps = new List<(float X, float Y, int Level)>();
        foreach (var u in project.PlacedUnits)
        {
            if (u.PlayerId != 12 || u.IsStartLocation || string.IsNullOrWhiteSpace(u.Rawcode))
                continue;
            if (IsGoldMine(u.Rawcode))
                continue;
            bool isBldg = u.IsBuilding || PathingService.IsUnitBuilding(u.Rawcode, project, baseData);
            if (isBldg)
                continue;

            int level = u.Level > 0 ? u.Level : ResolveUnitLevel(u.Rawcode, project, baseData);
            creeps.Add((u.X, u.Y, Math.Max(1, level)));
        }

        var camps = new List<MinimapCreepCamp>();
        if (creeps.Count == 0)
            return camps;

        var visited = new bool[creeps.Count];
        float r2 = CreepCampClusterRadius * CreepCampClusterRadius;

        for (int i = 0; i < creeps.Count; i++)
        {
            if (visited[i])
                continue;

            visited[i] = true;
            var queue = new Queue<int>();
            queue.Enqueue(i);

            float sumX = 0f;
            float sumY = 0f;
            int totalLevel = 0;
            int count = 0;

            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                var c = creeps[cur];
                sumX += c.X;
                sumY += c.Y;
                totalLevel += c.Level;
                count++;

                for (int j = 0; j < creeps.Count; j++)
                {
                    if (visited[j])
                        continue;
                    float dx = creeps[j].X - c.X;
                    float dy = creeps[j].Y - c.Y;
                    if (dx * dx + dy * dy <= r2)
                    {
                        visited[j] = true;
                        queue.Enqueue(j);
                    }
                }
            }

            var strength = totalLevel >= 20
                ? CreepCampStrength.Strong
                : totalLevel >= 10
                    ? CreepCampStrength.Medium
                    : CreepCampStrength.Weak;

            camps.Add(new MinimapCreepCamp(sumX / count, sumY / count, totalLevel, count, strength));
        }

        return camps;
    }

    private static int ResolveUnitLevel(string rawcode, MapProject project, WarcraftBaseDataService? baseData)
    {
        if (baseData != null)
        {
            var lvlStr = PathingService.ResolveObjectField(rawcode, false, project, baseData, "ulev", "level");
            if (int.TryParse(lvlStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lvl) && lvl > 0)
                return lvl;
        }
        return 2;
    }

    public static byte[] BuildMinimapPixels256(
        MapProject project,
        WarcraftBaseDataService? baseData = null,
        BlpIconService? blpService = null,
        bool showDoodads = true,
        bool showUnits = true,
        bool showNeutralBuildings = true,
        bool showCreepCamps = true)
    {
        var pixels = BuildTerrainBasePixels256(project, showDoodads);
        OverlayMinimapEntities256(
            pixels,
            project,
            baseData,
            blpService,
            showUnits,
            showNeutralBuildings,
            showCreepCamps);
        return pixels;
    }

    public static byte[] BuildTerrainBasePixels256(MapProject project, bool showDoodads = true)
    {
        const int size = MinimapSize;
        var pixels = new byte[size * size * 4];
        var t = project.Terrain;

        // 1. If terrain hasn't been painted yet, prefer the map's authentic war3mapMap.blp (or war3mapMap.tga)
        if (!project.HasTerrainEdits)
        {
            if (project.RawMpqFiles.TryGetValue("war3mapMap.blp", out var blpBytes) && blpBytes is { Length: > 24 })
            {
                var decoded = BlpIconService.DecodeBlpOrTga(blpBytes);
                if (decoded != null && TryResampleBitmapTo256(decoded, pixels))
                {
                    if (showDoodads && project.HasUnitDoodadEdits)
                        StampTrees256(pixels, project);
                    return pixels;
                }
            }

            if (t.MinimapTgaBytes is { Length: > 18 })
            {
                var decodedTga = BlpIconService.DecodeBlpOrTga(t.MinimapTgaBytes);
                if (decodedTga != null && TryResampleBitmapTo256(decodedTga, pixels))
                {
                    if (showDoodads)
                        StampTrees256(pixels, project);
                    return pixels;
                }
            }
        }

        // 2. Synthesize rich Warcraft III terrain + water + cliffs + boundary
        int gw = Math.Max(2, t.GridWidth);
        int gh = Math.Max(2, t.GridHeight);

        for (int py = 0; py < size; py++)
        {
            double vNorm = 1.0 - (py / (double)(size - 1));
            int gy = (int)Math.Clamp(vNorm * (gh - 1), 0, gh - 1);

            for (int px = 0; px < size; px++)
            {
                double uNorm = px / (double)(size - 1);
                int gx = (int)Math.Clamp(uNorm * (gw - 1), 0, gw - 1);

                byte r = 36, g = 88, b = 32;
                if (t.TextureIndices != null)
                {
                    var texIdx = t.TextureIndices[gx, gy];
                    var code = texIdx < t.GroundTiles.Count ? t.GroundTiles[texIdx] : string.Empty;
                    GetTerrainTileColor(code, texIdx, t.Tileset, out r, out g, out b);
                }

                if (t.WaterFlags != null && t.WaterFlags[gx, gy])
                {
                    float depth = t.WaterDepths != null ? Math.Clamp(t.WaterDepths[gx, gy] / 96f, 0.20f, 1f) : 0.65f;
                    r = (byte)Math.Clamp(r * (1f - 0.78f * depth) + 14f * depth, 0f, 255f);
                    g = (byte)Math.Clamp(g * (1f - 0.70f * depth) + 46f * depth, 0f, 255f);
                    b = (byte)Math.Clamp(b * (1f - 0.45f * depth) + 142f * depth, 0f, 255f);
                }
                else if (t.GroundHeights != null && gx > 0 && gy > 0)
                {
                    float slope = (t.GroundHeights[gx, gy] - t.GroundHeights[gx - 1, gy - 1]) * 0.16f;
                    int cliffDelta = t.CliffLevels != null ? (t.CliffLevels[gx, gy] - 2) * 8 : 0;
                    int shade = Math.Clamp((int)slope + cliffDelta, -36, 36);
                    r = (byte)Math.Clamp(r + shade, 0, 255);
                    g = (byte)Math.Clamp(g + shade, 0, 255);
                    b = (byte)Math.Clamp(b + shade, 0, 255);
                }

                if (t.BoundaryFlags != null && t.BoundaryFlags[gx, gy])
                {
                    r = (byte)(r * 0.48f);
                    g = (byte)(g * 0.48f);
                    b = (byte)(b * 0.52f);
                }

                int o = (py * size + px) * 4;
                pixels[o] = b;
                pixels[o + 1] = g;
                pixels[o + 2] = r;
                pixels[o + 3] = 255;
            }
        }

        if (showDoodads)
            StampTrees256(pixels, project);

        return pixels;
    }

    private static void StampTrees256(byte[] pixels, MapProject project)
    {
        const int size = MinimapSize;
        var t = project.Terrain;
        if (t.WorldWidth <= 1 || t.WorldHeight <= 1)
            return;

        foreach (var d in project.PlacedDoodads)
        {
            if (!d.IsTree || d.Life == 0)
                continue;
            double u = (d.X - t.OffsetX) / t.WorldWidth;
            double v = (d.Y - t.OffsetY) / t.WorldHeight;
            if (u < 0 || u > 1 || v < 0 || v > 1)
                continue;

            int cx = (int)(u * (size - 1));
            int cy = (int)((1.0 - v) * (size - 1));

            for (int dy = -1; dy <= 1; dy++)
            {
                int py = cy + dy;
                if (py < 0 || py >= size) continue;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int px = cx + dx;
                    if (px < 0 || px >= size) continue;
                    int idx = (py * size + px) * 4;
                    bool center = dx == 0 && dy == 0;
                    pixels[idx] = center ? (byte)10 : (byte)14;     // B
                    pixels[idx + 1] = center ? (byte)76 : (byte)64; // G
                    pixels[idx + 2] = center ? (byte)10 : (byte)14; // R
                    pixels[idx + 3] = 255;
                }
            }
        }
    }

    public static void OverlayMinimapEntities256(
        byte[] pixels,
        MapProject project,
        WarcraftBaseDataService? baseData,
        BlpIconService? blpService,
        bool showUnits,
        bool showNeutralBuildings,
        bool showCreepCamps)
    {
        var t = project.Terrain;
        if (t.WorldWidth <= 1 || t.WorldHeight <= 1)
            return;

        EnsureOfficialMinimapIconsLoaded(blpService);

        // 1. Player units and buildings (Players 0..11)
        if (showUnits)
        {
            foreach (var u in project.PlacedUnits)
            {
                if (u.IsStartLocation || string.IsNullOrWhiteSpace(u.Rawcode) || u.Rawcode == "sloc")
                    continue;
                if (IsGoldMine(u.Rawcode) || IsNeutralPassiveBuilding(u, project, baseData))
                    continue;
                if (u.PlayerId == 12) // Creep units are drawn via creep camp indicators
                    continue;
                if (u.PlayerId < 0 || u.PlayerId > 11)
                    continue;

                if (!TryWorldToPixel(u.X, u.Y, t, out int px, out int py))
                    continue;

                var (r, g, b) = GetPlayerTeamColor(u.PlayerId);
                bool isBldg = u.IsBuilding || PathingService.IsUnitBuilding(u.Rawcode, project, baseData);
                int half = isBldg ? 2 : 1;
                FillRect(pixels, px - half, py - half, half * 2 + 1, half * 2 + 1, r, g, b);
            }
        }

        // 2. Neutral Passive buildings (yellow house icon)
        if (showNeutralBuildings)
        {
            foreach (var u in project.PlacedUnits)
            {
                if (!IsNeutralPassiveBuilding(u, project, baseData))
                    continue;
                if (!TryWorldToPixel(u.X, u.Y, t, out int px, out int py))
                    continue;

                if (_cachedNeutralBldgBgra != null && _cachedNeutralW > 0 && _cachedNeutralH > 0)
                    BlitSpriteCentered(pixels, px, py, 14, 14, _cachedNeutralBldgBgra, _cachedNeutralW, _cachedNeutralH);
                else
                    DrawProceduralNeutralHouse(pixels, px, py);
            }
        }

        // 3. Gold Mines (golden circle icon with black outline)
        foreach (var u in project.PlacedUnits)
        {
            if (!IsGoldMine(u.Rawcode))
                continue;
            if (!TryWorldToPixel(u.X, u.Y, t, out int px, out int py))
                continue;

            if (_cachedGoldIconBgra != null && _cachedGoldW > 0 && _cachedGoldH > 0)
                BlitSpriteCentered(pixels, px, py, 14, 14, _cachedGoldIconBgra, _cachedGoldW, _cachedGoldH);
            else
                DrawCircleWithOutline(pixels, px, py, 5.2f, 0xFF, 0xE8, 0x10);
        }

        // 4. Creep Camps (green / orange / red dots with black border)
        if (showCreepCamps)
        {
            var camps = ComputeCreepCamps(project, baseData);
            foreach (var camp in camps)
            {
                if (!TryWorldToPixel(camp.X, camp.Y, t, out int px, out int py))
                    continue;

                var (r, g, b, rad) = camp.Strength switch
                {
                    CreepCampStrength.Strong => ((byte)0xE6, (byte)0x18, (byte)0x18, 4.6f),
                    CreepCampStrength.Medium => ((byte)0xEA, (byte)0x7A, (byte)0x10, 4.1f),
                    _ => ((byte)0x14, (byte)0xC4, (byte)0x14, 3.7f)
                };
                DrawCircleWithOutline(pixels, px, py, rad, r, g, b);
            }
        }

        // 5. Player Start Locations (team-colored flared X marker)
        foreach (var u in project.PlacedUnits)
        {
            if (!u.IsStartLocation && !string.Equals(u.Rawcode, "sloc", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!TryWorldToPixel(u.X, u.Y, t, out int px, out int py))
                continue;

            var (r, g, b) = GetPlayerTeamColor(u.PlayerId);
            DrawStartLocationCross(pixels, px, py, r, g, b);
        }
    }

    private static bool TryLoadOfficialIconPixels(
        BlpIconService blpService,
        string path,
        out byte[] pixels,
        out int width,
        out int height)
    {
        pixels = Array.Empty<byte>();
        width = 0;
        height = 0;

        var raw = blpService.FindRawFileBytes(path);
        if (raw == null || raw.Length <= 20)
            return false;

        var bmp = BlpIconService.DecodeBlpOrTga(raw);
        var extracted = IconProcessorService.ExtractBgraPixels(bmp, out width, out height);
        if (extracted == null || width <= 0 || height <= 0)
            return false;

        pixels = extracted;
        return true;
    }

    private static void EnsureOfficialMinimapIconsLoaded(BlpIconService? blpService)
    {
        if (blpService == null)
            return;

        if (_cachedGoldIconBgra == null)
        {
            if (TryLoadOfficialIconPixels(blpService, @"UI\MiniMap\minimap-gold.blp", out var gp, out int gw, out int gh) ||
                TryLoadOfficialIconPixels(blpService, @"UI\MiniMap\MiniMapIcon\MinimapIconGold.blp", out gp, out gw, out gh))
            {
                _cachedGoldIconBgra = gp;
                _cachedGoldW = gw;
                _cachedGoldH = gh;
            }
        }

        if (_cachedNeutralBldgBgra == null)
        {
            if (TryLoadOfficialIconPixels(blpService, @"UI\MiniMap\minimap-neutralbuilding.blp", out var np, out int nw, out int nh) ||
                TryLoadOfficialIconPixels(blpService, @"UI\MiniMap\MiniMapIcon\MinimapIconNeutralBuilding.blp", out np, out nw, out nh))
            {
                _cachedNeutralBldgBgra = np;
                _cachedNeutralW = nw;
                _cachedNeutralH = nh;
            }
        }
    }

    private static bool TryWorldToPixel(float wx, float wy, W3TerrainData t, out int px, out int py)
    {
        px = 0;
        py = 0;
        double u = (wx - t.OffsetX) / t.WorldWidth;
        double v = (wy - t.OffsetY) / t.WorldHeight;
        if (u < 0 || u > 1 || v < 0 || v > 1)
            return false;

        px = (int)Math.Clamp(Math.Round(u * (MinimapSize - 1)), 0, MinimapSize - 1);
        py = (int)Math.Clamp(Math.Round((1.0 - v) * (MinimapSize - 1)), 0, MinimapSize - 1);
        return true;
    }

    private static void FillRect(byte[] pixels, int x0, int y0, int w, int h, byte r, byte g, byte b)
    {
        int x1 = Math.Min(MinimapSize - 1, x0 + w - 1);
        int y1 = Math.Min(MinimapSize - 1, y0 + h - 1);
        x0 = Math.Max(0, x0);
        y0 = Math.Max(0, y0);

        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                int i = (y * MinimapSize + x) * 4;
                pixels[i] = b;
                pixels[i + 1] = g;
                pixels[i + 2] = r;
                pixels[i + 3] = 255;
            }
        }
    }

    private static void DrawCircleWithOutline(byte[] pixels, int cx, int cy, float radius, byte r, byte g, byte b)
    {
        int minY = Math.Max(0, (int)MathF.Floor(cy - radius - 1.5f));
        int maxY = Math.Min(MinimapSize - 1, (int)MathF.Ceiling(cy + radius + 1.5f));
        int minX = Math.Max(0, (int)MathF.Floor(cx - radius - 1.5f));
        int maxX = Math.Min(MinimapSize - 1, (int)MathF.Ceiling(cx + radius + 1.5f));

        float innerR = Math.Max(1f, radius - 1.25f);
        for (int y = minY; y <= maxY; y++)
        {
            for (int x = minX; x <= maxX; x++)
            {
                float dx = x - cx;
                float dy = y - cy;
                float dist = MathF.Sqrt(dx * dx + dy * dy);
                if (dist > radius + 0.35f)
                    continue;

                int i = (y * MinimapSize + x) * 4;
                if (dist >= innerR)
                {
                    // Crisp black outline
                    pixels[i] = 8;
                    pixels[i + 1] = 8;
                    pixels[i + 2] = 8;
                    pixels[i + 3] = 255;
                }
                else
                {
                    // Subtle top-left specular highlight
                    float shade = Math.Clamp(1.12f - ((dx + dy) / (radius * 4f)), 0.78f, 1.22f);
                    pixels[i] = (byte)Math.Clamp(b * shade, 0f, 255f);
                    pixels[i + 1] = (byte)Math.Clamp(g * shade, 0f, 255f);
                    pixels[i + 2] = (byte)Math.Clamp(r * shade, 0f, 255f);
                    pixels[i + 3] = 255;
                }
            }
        }
    }

    private static void DrawProceduralNeutralHouse(byte[] pixels, int cx, int cy)
    {
        // 13x13 pixel-art yellow house with black outline & door matching UI\MiniMap\minimap-neutralbuilding.blp
        string[] mask =
        {
            ".....BBB.....",
            "....BYYYB....",
            "...BYYYYYB...",
            "..BYYYYYYYB..",
            ".BYYYYYYYYYB.",
            "BYYYYBBBBYYYB",
            "BBYYB....BYYB",
            ".BYYB.BB.BYYB",
            ".BYYB.BB.BYYB",
            ".BYYB....BYYB",
            ".BYYYYYYYYYYB",
            ".BBBBBBBBBBBB"
        };

        int h = mask.Length;
        int w = mask[0].Length;
        int ox = cx - w / 2;
        int oy = cy - h / 2;

        for (int sy = 0; sy < h; sy++)
        {
            int py = oy + sy;
            if (py < 0 || py >= MinimapSize) continue;
            var row = mask[sy];
            for (int sx = 0; sx < w; sx++)
            {
                int px = ox + sx;
                if (px < 0 || px >= MinimapSize) continue;
                char c = row[sx];
                if (c == '.') continue;
                int i = (py * MinimapSize + px) * 4;
                if (c == 'B')
                {
                    pixels[i] = 10; pixels[i + 1] = 10; pixels[i + 2] = 10; pixels[i + 3] = 255;
                }
                else
                {
                    pixels[i] = 0x10; pixels[i + 1] = 0xF0; pixels[i + 2] = 0xFF; pixels[i + 3] = 255;
                }
            }
        }
    }

    private static void DrawStartLocationCross(byte[] pixels, int cx, int cy, byte r, byte g, byte b)
    {
        // Flared team-colored X marker matching WC3 World Editor start location icon
        const int radius = 6;
        for (int dy = -radius; dy <= radius; dy++)
        {
            int py = cy + dy;
            if (py < 0 || py >= MinimapSize) continue;
            for (int dx = -radius; dx <= radius; dx++)
            {
                int px = cx + dx;
                if (px < 0 || px >= MinimapSize) continue;

                int dDiag1 = Math.Abs(dx - dy);
                int dDiag2 = Math.Abs(dx + dy);
                int dMin = Math.Min(dDiag1, dDiag2);
                int cheb = Math.Max(Math.Abs(dx), Math.Abs(dy));
                int allow = cheb >= 4 ? 2 : 1;

                if (dMin > allow + 1)
                    continue;

                int i = (py * MinimapSize + px) * 4;
                if (dMin == allow + 1)
                {
                    pixels[i] = (byte)(pixels[i] * 0.35f);
                    pixels[i + 1] = (byte)(pixels[i + 1] * 0.35f);
                    pixels[i + 2] = (byte)(pixels[i + 2] * 0.35f);
                }
                else
                {
                    pixels[i] = b;
                    pixels[i + 1] = g;
                    pixels[i + 2] = r;
                    pixels[i + 3] = 255;
                }
            }
        }
    }

    private static void BlitSpriteCentered(
        byte[] dstPixels,
        int cx,
        int cy,
        int drawW,
        int drawH,
        byte[] srcBgra,
        int srcW,
        int srcH)
    {
        int x0 = cx - drawW / 2;
        int y0 = cy - drawH / 2;

        for (int dy = 0; dy < drawH; dy++)
        {
            int py = y0 + dy;
            if (py < 0 || py >= MinimapSize) continue;
            int sy = Math.Clamp((dy * srcH) / drawH, 0, srcH - 1);

            for (int dx = 0; dx < drawW; dx++)
            {
                int px = x0 + dx;
                if (px < 0 || px >= MinimapSize) continue;
                int sx = Math.Clamp((dx * srcW) / drawW, 0, srcW - 1);

                int si = (sy * srcW + sx) * 4;
                byte sb = srcBgra[si];
                byte sg = srcBgra[si + 1];
                byte sr = srcBgra[si + 2];
                byte sa = srcBgra[si + 3];
                if (sa < 24) continue;

                int di = (py * MinimapSize + px) * 4;
                if (sa >= 240)
                {
                    dstPixels[di] = sb;
                    dstPixels[di + 1] = sg;
                    dstPixels[di + 2] = sr;
                    dstPixels[di + 3] = 255;
                }
                else
                {
                    float a = sa / 255f;
                    dstPixels[di] = (byte)(dstPixels[di] * (1f - a) + sb * a);
                    dstPixels[di + 1] = (byte)(dstPixels[di + 1] * (1f - a) + sg * a);
                    dstPixels[di + 2] = (byte)(dstPixels[di + 2] * (1f - a) + sr * a);
                    dstPixels[di + 3] = 255;
                }
            }
        }
    }

    private static bool TryResampleBitmapTo256(BitmapSource src, byte[] dstBgra256)
    {
        try
        {
            int sw = src.PixelWidth;
            int sh = src.PixelHeight;
            if (sw <= 0 || sh <= 0)
                return false;

            BitmapSource bgra = src.Format == PixelFormats.Bgra32
                ? src
                : new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);

            if (sw == MinimapSize && sh == MinimapSize)
            {
                bgra.CopyPixels(dstBgra256, MinimapSize * 4, 0);
                for (int i = 3; i < dstBgra256.Length; i += 4)
                    dstBgra256[i] = 255;
                return true;
            }

            var srcPixels = new byte[sw * sh * 4];
            bgra.CopyPixels(srcPixels, sw * 4, 0);

            for (int y = 0; y < MinimapSize; y++)
            {
                int sy = Math.Clamp((y * sh) / MinimapSize, 0, sh - 1);
                for (int x = 0; x < MinimapSize; x++)
                {
                    int sx = Math.Clamp((x * sw) / MinimapSize, 0, sw - 1);
                    int si = (sy * sw + sx) * 4;
                    int di = (y * MinimapSize + x) * 4;
                    dstBgra256[di] = srcPixels[si];
                    dstPixelsAlphaOpaque(dstBgra256, srcPixels, di, si);
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void dstPixelsAlphaOpaque(byte[] dst, byte[] src, int di, int si)
    {
        dst[di + 1] = src[si + 1];
        dst[di + 2] = src[si + 2];
        dst[di + 3] = 255;
    }

    private static void GetTerrainTileColor(string rawcode, int texIdx, char tileset, out byte r, out byte g, out byte b)
    {
        if (!string.IsNullOrEmpty(rawcode) && rawcode.Length >= 4)
        {
            var suffix = rawcode.Substring(1, 3).ToLowerInvariant();
            if (suffix.Contains("grs")) { r = 34; g = 104; b = 28; return; }
            if (suffix.Contains("grd") || suffix.Contains("vin") || suffix.Contains("lfs")) { r = 20; g = 74; b = 20; return; }
            if (suffix.Contains("drg") || suffix.Contains("dsr")) { r = 64; g = 82; b = 38; return; }
            if (suffix.Contains("drt") || suffix.Contains("dro") || suffix.Contains("dtr")) { r = 92; g = 74; b = 52; return; }
            if (suffix.Contains("rck") || suffix.Contains("rok") || suffix.Contains("flr") || suffix.Contains("cbp") || suffix.Contains("stp") || suffix.Contains("sqd"))
            {
                r = 72; g = 76; b = 92; return;
            }
            if (suffix.Contains("blm") || suffix.Contains("btl") || suffix.Contains("bkb") || suffix.Contains("rbk"))
            {
                r = 62; g = 66; b = 82; return;
            }
            if (suffix.Contains("lvd")) { r = 82; g = 98; b = 34; return; }
            if (suffix.Contains("snw") || suffix.Contains("ice") || suffix.Contains("dki")) { r = 198; g = 214; b = 228; return; }
        }

        (r, g, b) = (texIdx % 6) switch
        {
            0 => ((byte)86, (byte)70, (byte)48),
            1 => ((byte)68, (byte)74, (byte)44),
            2 => ((byte)36, (byte)102, (byte)28),
            3 => ((byte)70, (byte)74, (byte)88),
            4 => ((byte)22, (byte)76, (byte)22),
            _ => ((byte)48, (byte)92, (byte)34)
        };
    }
}
