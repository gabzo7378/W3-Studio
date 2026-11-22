using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using W3Studio.Models;

namespace W3Studio.Services;

public sealed record PathTextureGrid(int Width, int Height, byte[] Cells);

public sealed record ClientObjectPathingOverride(
    string Rawcode,
    bool IsBuilding,
    bool IsDestructible,
    string PathTex,
    string PathTexDeath,
    string MoveType,
    float Collision,
    string PreventPlace,
    string RequirePlace,
    string UberSplat,
    string ShadowTex,
    string AnimProps = "",
    bool IsItem = false,
    bool Walkable = false,
    string ModelPath = "",
    int NumVariations = 1,
    float ModelScale = 1f,
    float SelectionScale = 1f,
    float MoveHeight = 0f,
    int Red = 255,
    int Green = 255,
    int Blue = 255,
    bool CustomTeamColor = false,
    int TeamColor = -1,
    float ShadowW = 0f,
    float ShadowH = 0f,
    float ShadowX = 0f,
    float ShadowY = 0f,
    int TexId = 0,
    string TexFile = "");

public sealed record PathingBrushDabResult(
    bool Modified,
    int MinSx,
    int MinSy,
    int MaxSx,
    int MaxSy,
    int SubWidth,
    int SubHeight,
    byte[] SubRectBytes)
{
    public static readonly PathingBrushDabResult Empty = new(false, 0, 0, -1, -1, 0, 0, Array.Empty<byte>());
}

/// <summary>
/// Decodes WC3 PathTextures (*.tga), computes official 32/64-unit grid snapping,
/// determines building/unit pathability, and regenerates binary war3map.wpm (MP3W) on save.
/// </summary>
public static class PathingService
{
    public const byte FlagWalkBlocked = 0x02;
    public const byte FlagFlyBlocked = 0x04;
    public const byte FlagBuildBlocked = 0x08;
    public const byte FlagBlight = 0x20;
    public const byte FlagNoWater = 0x40;
    public const byte SubcellWorldSize = 32;

    private static readonly HashSet<string> UnbuildableGroundTiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Lrok", "Arck", "Frok", "Drck", "Grck", "Nrck", "Crck", "Vrck", "Orck", "Krck", "Jrck", "Xrck",
        "Idki", "Ibkb", "Irbk", "Nice", "Bdsr", "Bdrh", "Daby", "Kaby", "Oaby", "Jaby", "Gaby", "Ybtl"
    };

    private static readonly ConcurrentDictionary<string, PathTextureGrid?> PathTextureCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Clears cached decoded TGA path textures (primarily for tests or MPQ path changes).
    /// </summary>
    public static void ClearCache() => PathTextureCache.Clear();

    private static readonly HashSet<string> KnownStandardBuildingRawcodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ngol", "egol", "ugol", "nmer", "ntav", "ngme", "ngad", "nmg0", "nmg1", "nfh0", "nfh1", "nmr0", "ndfl", "nbse", "nshp", "nwgt",
        "htow", "hkee", "hcas", "hbar", "hbla", "halt", "harm", "hars", "hlum", "hhou", "hwtw", "hgtw", "hctw", "hatw", "hvlt", "hgra", "hshy",
        "ogre", "ostr", "ofrt", "obar", "ofor", "oalt", "obea", "osld", "otto", "ovln", "otrb", "owtw", "oshy",
        "unpl", "unp1", "unp2", "usep", "ugrv", "uaod", "utod", "uslh", "ubon", "utom", "uzig", "uzg1", "uzg2", "ushp",
        "etol", "etoa", "etoe", "eaom", "eaow", "eaol", "eaoe", "edob", "emow", "etrp", "eden", "eshy"
    };

    /// <summary>
    /// Resolves whether a unit rawcode (base or customized in the map) is a building.
    /// </summary>
    public static bool IsUnitBuilding(string? rawcode, MapProject? project, WarcraftBaseDataService? baseData)
    {
        if (string.IsNullOrWhiteSpace(rawcode))
            return false;

        var custom = project?.Objects.FirstOrDefault(o =>
            o.Category == W3ObjectCategory.Units &&
            o.Rawcode.Equals(rawcode, StringComparison.OrdinalIgnoreCase));

        if (custom != null)
        {
            var customField = custom.Fields.FirstOrDefault(f =>
                f.FieldId.Equals("ubdg", StringComparison.OrdinalIgnoreCase));
            if (customField != null)
            {
                var val = !string.IsNullOrWhiteSpace(customField.RawValue)
                    ? customField.RawValue
                    : customField.ResolvedValue;
                if (!string.IsNullOrWhiteSpace(val))
                    return val == "1" || val.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
        }

        var baseMeta = baseData?.GetBaseObject(rawcode);
        if (baseMeta != null)
        {
            if (baseMeta.DefaultFields.TryGetValue("isbldg", out var isBldg) &&
                (isBldg == "1" || isBldg.Equals("true", StringComparison.OrdinalIgnoreCase)))
                return true;

            if (baseMeta.DefaultFields.TryGetValue("ubdg", out var ubdg) &&
                (ubdg == "1" || ubdg.Equals("true", StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        return KnownStandardBuildingRawcodes.Contains(rawcode.Trim());
    }

    /// <summary>
    /// Resolves an object metadata value (custom override in project.Objects first, then base SLK default field).
    /// </summary>
    public static string ResolveObjectField(
        string rawcode,
        bool isDoodadOrDestructible,
        MapProject? project,
        WarcraftBaseDataService? baseData,
        string objectFieldId,
        string slkColumnName)
    {
        if (string.IsNullOrWhiteSpace(rawcode))
            return string.Empty;

        var custom = project?.Objects.FirstOrDefault(o =>
            o.Rawcode.Equals(rawcode, StringComparison.OrdinalIgnoreCase) &&
            (isDoodadOrDestructible
                ? o.Category is W3ObjectCategory.Doodads or W3ObjectCategory.Destructables
                : o.Category is W3ObjectCategory.Units or W3ObjectCategory.Items));

        if (custom != null)
        {
            var f = custom.Fields.FirstOrDefault(x => x.FieldId.Equals(objectFieldId, StringComparison.OrdinalIgnoreCase));
            if (f != null)
            {
                var val = !string.IsNullOrWhiteSpace(f.RawValue) ? f.RawValue : f.ResolvedValue;
                if (!string.IsNullOrWhiteSpace(val))
                    return CleanSlkSentinel(val);
            }
        }

        var lookupKey = custom != null && !string.IsNullOrWhiteSpace(custom.BaseRawcode)
            ? custom.BaseRawcode
            : rawcode;
        var baseMeta = baseData?.GetBaseObject(lookupKey) ?? baseData?.GetBaseObject(rawcode);
        if (baseMeta != null && baseMeta.DefaultFields.TryGetValue(slkColumnName, out var slkVal))
            return CleanSlkSentinel(slkVal);

        return string.Empty;
    }

    /// <summary>
    /// Resolves an object field value without stripping "0" (needed for numeric fields such as RGB 0..255, teamColor 0, etc.).
    /// </summary>
    public static string ResolveObjectRawValue(
        string rawcode,
        bool isDoodadOrDestructible,
        MapProject? project,
        WarcraftBaseDataService? baseData,
        string objectFieldId,
        params string[] slkColumnNames)
    {
        if (string.IsNullOrWhiteSpace(rawcode))
            return string.Empty;

        var custom = project?.Objects.FirstOrDefault(o =>
            o.Rawcode.Equals(rawcode, StringComparison.OrdinalIgnoreCase) &&
            (isDoodadOrDestructible
                ? o.Category is W3ObjectCategory.Doodads or W3ObjectCategory.Destructables
                : o.Category is W3ObjectCategory.Units or W3ObjectCategory.Items));

        if (custom != null)
        {
            var f = custom.Fields.FirstOrDefault(x => x.FieldId.Equals(objectFieldId, StringComparison.OrdinalIgnoreCase));
            if (f != null)
            {
                var val = !string.IsNullOrWhiteSpace(f.RawValue) ? f.RawValue : f.ResolvedValue;
                if (!string.IsNullOrWhiteSpace(val))
                    return val.Trim();
            }
        }

        var lookupKey = custom != null && !string.IsNullOrWhiteSpace(custom.BaseRawcode)
            ? custom.BaseRawcode
            : rawcode;
        var baseMeta = baseData?.GetBaseObject(lookupKey) ?? baseData?.GetBaseObject(rawcode);
        if (baseMeta != null)
        {
            foreach (var col in slkColumnNames)
            {
                if (!string.IsNullOrWhiteSpace(col) &&
                    baseMeta.DefaultFields.TryGetValue(col, out var slkVal) &&
                    !string.IsNullOrWhiteSpace(slkVal))
                {
                    return slkVal.Trim();
                }
            }
        }

        return string.Empty;
    }

    private static float ResolveObjectFloat(
        string rawcode,
        bool isDoodadOrDestructible,
        MapProject? project,
        WarcraftBaseDataService? baseData,
        string objectFieldId,
        float defaultValue,
        params string[] slkColumnNames)
    {
        var raw = ResolveObjectRawValue(rawcode, isDoodadOrDestructible, project, baseData, objectFieldId, slkColumnNames);
        if (!string.IsNullOrWhiteSpace(raw) &&
            float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            float.IsFinite(parsed))
        {
            return parsed;
        }
        return defaultValue;
    }

    private static int ResolveObjectInt(
        string rawcode,
        bool isDoodadOrDestructible,
        MapProject? project,
        WarcraftBaseDataService? baseData,
        string objectFieldId,
        int defaultValue,
        params string[] slkColumnNames)
    {
        var raw = ResolveObjectRawValue(rawcode, isDoodadOrDestructible, project, baseData, objectFieldId, slkColumnNames);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedInt))
                return parsedInt;
            if (float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedFloat) && float.IsFinite(parsedFloat))
                return (int)MathF.Round(parsedFloat);
        }
        return defaultValue;
    }

    private static string CleanSlkSentinel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        var trimmed = value.Trim();
        return trimmed is "_" or "-" or "0" or "NULL" or "null" ? string.Empty : trimmed;
    }

    /// <summary>
    /// Loads and caches a WC3 PathTextures\*.tga file from MPQ or map imports.
    /// </summary>
    public static PathTextureGrid? GetPathTexture(string? pathTex, MapProject? project, BlpIconService? blpService)
    {
        if (string.IsNullOrWhiteSpace(pathTex))
            return null;

        var clean = CleanSlkSentinel(pathTex);
        if (string.IsNullOrEmpty(clean))
            return null;

        var normalized = clean.Replace('/', '\\').Trim();
        if (!normalized.EndsWith(".tga", StringComparison.OrdinalIgnoreCase))
            normalized += ".tga";

        if (PathTextureCache.TryGetValue(normalized, out var cached))
            return cached;

        byte[]? bytes = blpService?.FindRawFileBytes(normalized, project);
        if (bytes == null && blpService != null && !normalized.StartsWith("PathTextures\\", StringComparison.OrdinalIgnoreCase))
            bytes = blpService.FindRawFileBytes("PathTextures\\" + normalized, project);

        if (bytes == null && project != null)
        {
            var imp = project.Imports.FirstOrDefault(i =>
                !i.IsDeleted && i.Data != null && i.MpqPath.Equals(normalized, StringComparison.OrdinalIgnoreCase));
            bytes = imp?.Data;
            if (bytes == null && project.RawMpqFiles.TryGetValue(normalized, out var raw))
                bytes = raw;
        }

        var decoded = bytes != null ? DecodePathTextureTga(bytes) : null;
        PathTextureCache[normalized] = decoded;
        return decoded;
    }

    /// <summary>
    /// Decodes a WC3 PathTextures TGA (uncompressed 2/3 or RLE 10; 8/24/32 bpp) into MP3W subcell flags
    /// oriented bottom-to-top in world space (+Y up): Red=NoWalk(0x02), Green=NoFly(0x04), Blue=NoBuild(0x08).
    /// </summary>
    public static PathTextureGrid? DecodePathTextureTga(byte[] tga)
    {
        if (tga == null || tga.Length < 18)
            return null;

        int idLen = tga[0];
        int colorMapType = tga[1];
        int imageType = tga[2];
        if (colorMapType != 0 || (imageType != 2 && imageType != 3 && imageType != 10))
            return null;

        int width = BitConverter.ToUInt16(tga, 12);
        int height = BitConverter.ToUInt16(tga, 14);
        int bpp = tga[16];
        int desc = tga[17];
        bool topDown = (desc & 0x20) != 0;
        int bytesPerPx = bpp / 8;

        if (width <= 0 || height <= 0 || width > 256 || height > 256)
            return null;
        if (bytesPerPx is not (1 or 3 or 4))
            return null;

        int offset = 18 + idLen;
        int pixelCount = width * height;
        var pixels = new byte[pixelCount * 3]; // B, G, R in file order

        if (imageType is 2 or 3)
        {
            if (offset + pixelCount * bytesPerPx > tga.Length)
                return null;

            for (int i = 0; i < pixelCount; i++)
            {
                int s = offset + i * bytesPerPx;
                if (bytesPerPx == 1)
                {
                    byte g = tga[s];
                    pixels[i * 3 + 0] = g;
                    pixels[i * 3 + 1] = g;
                    pixels[i * 3 + 2] = g;
                }
                else
                {
                    pixels[i * 3 + 0] = tga[s];
                    pixels[i * 3 + 1] = tga[s + 1];
                    pixels[i * 3 + 2] = tga[s + 2];
                }
            }
        }
        else // imageType == 10 (RLE)
        {
            int p = offset;
            int outIdx = 0;
            while (outIdx < pixelCount && p < tga.Length)
            {
                byte packet = tga[p++];
                int runLen = (packet & 0x7F) + 1;
                bool isRle = (packet & 0x80) != 0;

                if (isRle)
                {
                    if (p + bytesPerPx > tga.Length) break;
                    byte b = tga[p];
                    byte g = bytesPerPx >= 3 ? tga[p + 1] : b;
                    byte r = bytesPerPx >= 3 ? tga[p + 2] : b;
                    p += bytesPerPx;
                    for (int k = 0; k < runLen && outIdx < pixelCount; k++, outIdx++)
                    {
                        pixels[outIdx * 3 + 0] = b;
                        pixels[outIdx * 3 + 1] = g;
                        pixels[outIdx * 3 + 2] = r;
                    }
                }
                else
                {
                    for (int k = 0; k < runLen && outIdx < pixelCount; k++, outIdx++)
                    {
                        if (p + bytesPerPx > tga.Length) break;
                        byte b = tga[p];
                        byte g = bytesPerPx >= 3 ? tga[p + 1] : b;
                        byte r = bytesPerPx >= 3 ? tga[p + 2] : b;
                        p += bytesPerPx;
                        pixels[outIdx * 3 + 0] = b;
                        pixels[outIdx * 3 + 1] = g;
                        pixels[outIdx * 3 + 2] = r;
                    }
                }
            }
        }

        var cells = new byte[pixelCount];
        for (int wy = 0; wy < height; wy++)
        {
            // Map world row (wy=0 is min Y) from TGA row order
            int srcRow = topDown ? (height - 1 - wy) : wy;
            for (int wx = 0; wx < width; wx++)
            {
                int srcOff = (srcRow * width + wx) * 3;
                byte blue = pixels[srcOff + 0];
                byte green = pixels[srcOff + 1];
                byte red = pixels[srcOff + 2];

                byte flags = 0;
                if (red >= 128) flags |= FlagWalkBlocked;
                if (green >= 128) flags |= FlagFlyBlocked;
                if (blue >= 128) flags |= FlagBuildBlocked;
                cells[wy * width + wx] = flags;
            }
        }

        return new PathTextureGrid(width, height, cells);
    }

    /// <summary>
    /// Computes the official Warcraft III World Editor 1.27b snapped placement center (X, Y)
    /// for a footprint in subcells (32 world units each).
    /// Even-sized footprints snap their origin to 64-unit grid (centering 4x4/8x8 on 64-multiples and 2x2/6x6/10x10 on +32 centers);
    /// odd-sized footprints snap their origin to 32-unit subcells.
    /// </summary>
    public static (float X, float Y) SnapPositionForFootprint(
        float worldX,
        float worldY,
        int fpWidth,
        int fpHeight,
        float terrainOffsetX,
        float terrainOffsetY)
    {
        float SnapAxis(float val, float offset, int sizeSubcells)
        {
            if (sizeSubcells <= 0)
                return val;

            float halfExtent = sizeSubcells * (SubcellWorldSize * 0.5f);
            float step = (sizeSubcells % 2 == 0) ? 64f : 32f;
            float relOrigin = (val - offset) - halfExtent;
            float snappedOrigin = MathF.Round(relOrigin / step) * step;
            return offset + snappedOrigin + halfExtent;
        }

        return (
            SnapAxis(worldX, terrainOffsetX, fpWidth),
            SnapAxis(worldY, terrainOffsetY, fpHeight)
        );
    }

    /// <summary>
    /// Captures the initial footprint list from an opened map so later edits can clear old entity footprints
    /// while preserving custom hand-painted pathing elsewhere in war3map.wpm.
    /// </summary>
    public static void CaptureInitialSnapshots(
        MapProject project,
        byte[]? originalWpmBytes,
        WarcraftBaseDataService baseData)
    {
        project.Terrain.InitialWpmBytes = originalWpmBytes != null ? (byte[])originalWpmBytes.Clone() : null;
        project.InitialPathingFootprints.Clear();

        foreach (var u in project.PlacedUnits)
        {
            if (!u.IsBuilding || u.IsStartLocation)
                continue;
            var pathTex = ResolveObjectField(u.Rawcode, false, project, baseData, "upat", "pathTex");
            if (!string.IsNullOrEmpty(pathTex))
            {
                project.InitialPathingFootprints.Add(new InitialEntityPathingSnapshot
                {
                    Rawcode = u.Rawcode,
                    IsDoodad = false,
                    IsBuilding = true,
                    X = u.X,
                    Y = u.Y,
                    PathTexture = pathTex
                });
            }
        }

        foreach (var d in project.PlacedDoodads)
        {
            bool isDead = d.Life == 0;
            var pathTex = ResolveObjectField(
                d.Rawcode,
                true,
                project,
                baseData,
                isDead ? "bptd" : "bptx",
                isDead ? "pathTexDeath" : "pathTex");
            if (string.IsNullOrEmpty(pathTex) && !isDead)
                pathTex = ResolveObjectField(d.Rawcode, true, project, baseData, "dptx", "pathTex");

            if (!string.IsNullOrEmpty(pathTex))
            {
                project.InitialPathingFootprints.Add(new InitialEntityPathingSnapshot
                {
                    Rawcode = d.Rawcode,
                    IsDoodad = true,
                    IsDead = isDead,
                    X = d.X,
                    Y = d.Y,
                    PathTexture = pathTex
                });
            }
        }
    }

    /// <summary>
    /// Regenerates or incrementally patches war3map.wpm (MP3W v0) from terrain + placed buildings/destructibles.
    /// </summary>
    public static byte[] BuildUpdatedWpmBytes(
        MapProject project,
        WarcraftBaseDataService baseData,
        BlpIconService? blpService)
    {
        var t = project.Terrain;
        int cellsW = Math.Max(1, t.GridWidth - 1);
        int cellsH = Math.Max(1, t.GridHeight - 1);
        int pw = cellsW * 4;
        int ph = cellsH * 4;
        var cells = new byte[pw * ph];

        bool canPatchExisting = !project.HasTerrainEdits &&
                                t.InitialWpmBytes != null &&
                                t.InitialWpmBytes.Length >= 16 + pw * ph &&
                                t.InitialWpmBytes[0] == (byte)'M' &&
                                t.InitialWpmBytes[1] == (byte)'P' &&
                                t.InitialWpmBytes[2] == (byte)'3' &&
                                t.InitialWpmBytes[3] == (byte)'W' &&
                                BitConverter.ToInt32(t.InitialWpmBytes, 8) == pw &&
                                BitConverter.ToInt32(t.InitialWpmBytes, 12) == ph;

        if (canPatchExisting)
        {
            Buffer.BlockCopy(t.InitialWpmBytes!, 16, cells, 0, pw * ph);

            // Clear old entity footprints back to terrain-derived pathing so moved/deleted buildings don't leave ghost blocks
            foreach (var snap in project.InitialPathingFootprints)
            {
                var grid = GetPathTexture(snap.PathTexture, project, blpService);
                if (grid == null) continue;
                RestoreTerrainSubcellsUnderFootprint(cells, pw, ph, t, snap.X, snap.Y, grid);
            }
        }
        else
        {
            for (int sy = 0; sy < ph; sy++)
            {
                for (int sx = 0; sx < pw; sx++)
                {
                    cells[sy * pw + sx] = ComputeBaseTerrainCellFlag(t, sx, sy);
                }
            }
        }

        // Stamp ONLY static non-destructible doodads with a PathTexture.
        // Buildings (CreateUnit) and Destructibles (CreateDestructable, trees/gates) must NEVER be baked into
        // war3map.wpm: WC3 checks war3map.wpm BEFORE CreateUnit/CreateDestructable and stamps their runtime pathing
        // dynamically. If a building's footprint is already baked as 0x08/0x02 in war3map.wpm, WC3 treats the
        // target spot as blocked and pushes the Gold Mine / building away to the nearest free coordinates.
        foreach (var d in project.PlacedDoodads)
        {
            if (IsPlacedDoodadDestructible(d, project, baseData))
                continue;

            var pathTex = ResolveObjectField(d.Rawcode, true, project, baseData, "dptx", "pathTex");
            if (string.IsNullOrEmpty(pathTex))
                pathTex = ResolveObjectField(d.Rawcode, true, project, baseData, "bptx", "pathTex");

            var grid = GetPathTexture(pathTex, project, blpService);
            if (grid != null)
                StampFootprint(cells, pw, ph, t, d.X, d.Y, grid);
        }

        // Apply any manual subcell pathing edits painted with the Pathing Brush
        if (t.ManualPathingOverrides.Count > 0)
        {
            foreach (var kvp in t.ManualPathingOverrides)
            {
                if ((uint)kvp.Key < (uint)cells.Length)
                    cells[kvp.Key] = kvp.Value;
            }
        }

        using var ms = new MemoryStream(16 + cells.Length);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("MP3W"));
        bw.Write(0);
        bw.Write(pw);
        bw.Write(ph);
        bw.Write(cells);
        bw.Flush();
        return ms.ToArray();
    }

    public static void SyncWpm(MapProject project, WarcraftBaseDataService baseData, BlpIconService? blpService)
    {
        project.RawMpqFiles["war3map.wpm"] = BuildUpdatedWpmBytes(project, baseData, blpService);
    }

    /// <summary>
    /// Paints or erases manual pathing flags directly onto war3map.wpm (32x32 subcells)
    /// and records overrides so future terrain/doodad syncs preserve manual pathing.
    /// </summary>
    public static PathingBrushDabResult ApplyPathingBrushDab(
        MapProject project,
        WarcraftBaseDataService baseData,
        BlpIconService? blpService,
        float worldX,
        float worldY,
        TerrainBrushOptions opts)
    {
        if (project?.Terrain == null || opts.PathingTool == TerrainPathingTool.None)
            return PathingBrushDabResult.Empty;

        var t = project.Terrain;
        int cellsW = Math.Max(1, t.GridWidth - 1);
        int cellsH = Math.Max(1, t.GridHeight - 1);
        int pw = cellsW * 4;
        int ph = cellsH * 4;

        if (!project.RawMpqFiles.TryGetValue("war3map.wpm", out var wpm) ||
            wpm.Length < 16 + pw * ph ||
            wpm[0] != (byte)'M' || wpm[1] != (byte)'P' || wpm[2] != (byte)'3' || wpm[3] != (byte)'W' ||
            BitConverter.ToInt32(wpm, 8) != pw || BitConverter.ToInt32(wpm, 12) != ph)
        {
            wpm = BuildUpdatedWpmBytes(project, baseData, blpService);
            project.RawMpqFiles["war3map.wpm"] = wpm;
        }

        byte targetBits = opts.PathingTool switch
        {
            TerrainPathingTool.BlockWalk => FlagWalkBlocked,
            TerrainPathingTool.BlockBuild => FlagBuildBlocked,
            TerrainPathingTool.BlockFly => FlagFlyBlocked,
            TerrainPathingTool.BlockWalkAndBuild => (byte)(FlagWalkBlocked | FlagBuildBlocked),
            TerrainPathingTool.BlockAll => (byte)(FlagWalkBlocked | FlagFlyBlocked | FlagBuildBlocked),
            TerrainPathingTool.Erase => (byte)(FlagWalkBlocked | FlagFlyBlocked | FlagBuildBlocked),
            _ => 0
        };
        if (targetBits == 0)
            return PathingBrushDabResult.Empty;

        bool erase = opts.PathingTool == TerrainPathingTool.Erase;
        float fcx = (worldX - t.OffsetX) / SubcellWorldSize - 0.5f;
        float fcy = (worldY - t.OffsetY) / SubcellWorldSize - 0.5f;
        float radiusSub = TerrainBrushService.GetBrushRadiusInCells(opts.BrushSize) * 4f;

        int minSx = Math.Max(0, (int)MathF.Floor(fcx - radiusSub));
        int maxSx = Math.Min(pw - 1, (int)MathF.Ceiling(fcx + radiusSub));
        int minSy = Math.Max(0, (int)MathF.Floor(fcy - radiusSub));
        int maxSy = Math.Min(ph - 1, (int)MathF.Ceiling(fcy + radiusSub));
        if (maxSx < minSx || maxSy < minSy)
            return PathingBrushDabResult.Empty;

        bool modified = false;
        for (int sy = minSy; sy <= maxSy; sy++)
        {
            for (int sx = minSx; sx <= maxSx; sx++)
            {
                if (TerrainBrushService.GetBrushDistance(sx - fcx, sy - fcy, opts.Shape) > radiusSub)
                    continue;

                int idx = sy * pw + sx;
                byte oldVal = wpm[16 + idx];
                byte newVal = erase
                    ? (byte)(oldVal & ~targetBits)
                    : (byte)(oldVal | targetBits);

                if (newVal != oldVal)
                {
                    wpm[16 + idx] = newVal;
                    t.ManualPathingOverrides[idx] = newVal;
                    modified = true;
                }
            }
        }

        if (!modified)
            return PathingBrushDabResult.Empty;

        project.HasUnitDoodadEdits = true;
        int subW = maxSx - minSx + 1;
        int subH = maxSy - minSy + 1;
        var rect = new byte[subW * subH];
        for (int row = 0; row < subH; row++)
        {
            Buffer.BlockCopy(wpm, 16 + (minSy + row) * pw + minSx, rect, row * subW, subW);
        }

        return new PathingBrushDabResult(true, minSx, minSy, maxSx, maxSy, subW, subH, rect);
    }

    /// <summary>
    /// Computes the terrain-only pathing byte (no-walk/no-fly/no-build) for a 32x32 subcell from W3E data.
    /// </summary>
    public static byte ComputeBaseTerrainCellFlag(W3TerrainData t, int sx, int sy)
    {
        int gx = Math.Clamp(sx >> 2, 0, Math.Max(0, t.GridWidth - 2));
        int gy = Math.Clamp(sy >> 2, 0, Math.Max(0, t.GridHeight - 2));

        // Boundary corners around the tile
        if (t.BoundaryFlags != null &&
            (t.BoundaryFlags[gx, gy] || t.BoundaryFlags[gx + 1, gy] ||
             t.BoundaryFlags[gx, gy + 1] || t.BoundaryFlags[gx + 1, gy + 1]))
        {
            return (byte)(FlagWalkBlocked | FlagFlyBlocked | FlagBuildBlocked);
        }

        byte flag = 0;

        // Water check at subcell
        bool hasWater = t.WaterFlags != null &&
                        (t.WaterFlags[gx, gy] || t.WaterFlags[gx + 1, gy] ||
                         t.WaterFlags[gx, gy + 1] || t.WaterFlags[gx + 1, gy + 1]);
        if (hasWater && t.WaterDepths != null)
        {
            float tx = ((sx & 3) + 0.5f) * 0.25f;
            float ty = ((sy & 3) + 0.5f) * 0.25f;
            float d00 = t.WaterDepths[gx, gy];
            float d10 = t.WaterDepths[gx + 1, gy];
            float d01 = t.WaterDepths[gx, gy + 1];
            float d11 = t.WaterDepths[gx + 1, gy + 1];
            float depth = (d00 * (1f - tx) + d10 * tx) * (1f - ty) + (d01 * (1f - tx) + d11 * tx) * ty;
            if (depth > 24f)
                flag |= FlagWalkBlocked | FlagBuildBlocked;
            else if (depth > 0f)
                flag |= FlagBuildBlocked;
        }

        // Cliff & ramp check
        bool isRamp = t.RampFlags != null &&
                      (t.RampFlags[gx, gy] || t.RampFlags[gx + 1, gy] ||
                       t.RampFlags[gx, gy + 1] || t.RampFlags[gx + 1, gy + 1]);
        if (!isRamp && t.CliffLevels != null)
        {
            byte c00 = t.CliffLevels[gx, gy];
            byte c10 = t.CliffLevels[gx + 1, gy];
            byte c01 = t.CliffLevels[gx, gy + 1];
            byte c11 = t.CliffLevels[gx + 1, gy + 1];
            if (c00 != c10 || c00 != c01 || c00 != c11)
                flag |= FlagWalkBlocked | FlagBuildBlocked;
        }

        if (!isRamp && t.GroundHeights != null)
        {
            float z00 = t.GroundHeights[gx, gy];
            float z10 = t.GroundHeights[gx + 1, gy];
            float z01 = t.GroundHeights[gx, gy + 1];
            float z11 = t.GroundHeights[gx + 1, gy + 1];
            float minZ = MathF.Min(MathF.Min(z00, z10), MathF.Min(z01, z11));
            float maxZ = MathF.Max(MathF.Max(z00, z10), MathF.Max(z01, z11));
            if (maxZ - minZ > 64f)
                flag |= FlagWalkBlocked | FlagBuildBlocked;
        }

        // Unbuildable tile textures
        if (t.TextureIndices != null && t.GroundTiles.Count > 0)
        {
            int cornerX = (sx & 3) >= 2 ? gx + 1 : gx;
            int cornerY = (sy & 3) >= 2 ? gy + 1 : gy;
            byte texIdx = t.TextureIndices[Math.Clamp(cornerX, 0, t.GridWidth - 1), Math.Clamp(cornerY, 0, t.GridHeight - 1)];
            if (texIdx < t.GroundTiles.Count && UnbuildableGroundTiles.Contains(t.GroundTiles[texIdx]))
                flag |= FlagBuildBlocked;
        }

        return flag;
    }

    private static bool IsPlacedDoodadDestructible(
        W3PlacedDoodad d,
        MapProject project,
        WarcraftBaseDataService? baseData)
    {
        if (d.IsDestructible)
            return true;

        var custom = project.Objects.FirstOrDefault(
            o => string.Equals(o.Rawcode, d.Rawcode, StringComparison.OrdinalIgnoreCase));
        if (custom != null)
            return custom.Category == W3ObjectCategory.Destructables;

        var baseMeta = baseData?.GetBaseObject(d.Rawcode);
        return baseMeta?.Category == W3ObjectCategory.Destructables;
    }

    private static void RestoreTerrainSubcellsUnderFootprint(
        byte[] cells, int pw, int ph, W3TerrainData t, float worldX, float worldY, PathTextureGrid grid)
    {
        int minIx = (int)MathF.Floor((worldX - t.OffsetX - grid.Width * 16f) / SubcellWorldSize);
        int minIy = (int)MathF.Floor((worldY - t.OffsetY - grid.Height * 16f) / SubcellWorldSize);

        for (int gy = 0; gy < grid.Height; gy++)
        {
            int sy = minIy + gy;
            if ((uint)sy >= (uint)ph) continue;
            for (int gx = 0; gx < grid.Width; gx++)
            {
                int sx = minIx + gx;
                if ((uint)sx >= (uint)pw) continue;
                if (grid.Cells[gy * grid.Width + gx] != 0)
                {
                    int idx = sy * pw + sx;
                    byte preservedHighBits = (byte)(cells[idx] & ~(FlagWalkBlocked | FlagFlyBlocked | FlagBuildBlocked));
                    cells[idx] = (byte)(preservedHighBits | ComputeBaseTerrainCellFlag(t, sx, sy));
                }
            }
        }
    }

    private static void StampFootprint(
        byte[] cells, int pw, int ph, W3TerrainData t, float worldX, float worldY, PathTextureGrid grid)
    {
        int minIx = (int)MathF.Floor((worldX - t.OffsetX - grid.Width * 16f) / SubcellWorldSize);
        int minIy = (int)MathF.Floor((worldY - t.OffsetY - grid.Height * 16f) / SubcellWorldSize);

        for (int gy = 0; gy < grid.Height; gy++)
        {
            int sy = minIy + gy;
            if ((uint)sy >= (uint)ph) continue;
            for (int gx = 0; gx < grid.Width; gx++)
            {
                int sx = minIx + gx;
                if ((uint)sx >= (uint)pw) continue;
                byte pf = grid.Cells[gy * grid.Width + gx];
                if (pf != 0)
                    cells[sy * pw + sx] |= (byte)(pf & (FlagWalkBlocked | FlagFlyBlocked | FlagBuildBlocked));
            }
        }
    }

    /// <summary>
    /// Builds custom object pathing/splat/shadow overrides for the WebView2 3D viewport.
    /// </summary>
    public static List<ClientObjectPathingOverride> BuildClientOverrides(
        MapProject project,
        WarcraftBaseDataService baseData)
    {
        var list = new List<ClientObjectPathingOverride>();
        var relevantCats = new HashSet<W3ObjectCategory>
        {
            W3ObjectCategory.Units,
            W3ObjectCategory.Items,
            W3ObjectCategory.Destructables,
            W3ObjectCategory.Doodads
        };

        foreach (var obj in project.Objects.Where(o => relevantCats.Contains(o.Category)))
        {
            bool isDoodadOrDest = obj.Category is W3ObjectCategory.Doodads or W3ObjectCategory.Destructables;
            bool isDest = obj.Category == W3ObjectCategory.Destructables;
            bool isDoodad = obj.Category == W3ObjectCategory.Doodads;
            bool isItem = obj.Category == W3ObjectCategory.Items;
            bool isBldg = !isDoodadOrDest && obj.Category == W3ObjectCategory.Units && IsUnitBuilding(obj.Rawcode, project, baseData);

            string pathTex = isDoodadOrDest
                ? ResolveObjectField(obj.Rawcode, true, project, baseData, isDest ? "bptx" : "dptx", "pathTex")
                : ResolveObjectField(obj.Rawcode, false, project, baseData, "upat", "pathTex");

            string pathTexDeath = isDest
                ? ResolveObjectField(obj.Rawcode, true, project, baseData, "bptd", "pathTexDeath")
                : string.Empty;

            string moveType = isDoodadOrDest
                ? string.Empty
                : ResolveObjectField(obj.Rawcode, false, project, baseData, "umvt", "movetp");

            float collision = isDoodadOrDest
                ? 0f
                : ResolveObjectFloat(obj.Rawcode, false, project, baseData, "ucol", 0f, "collision");

            string preventPlace = isDoodadOrDest
                ? string.Empty
                : ResolveObjectField(obj.Rawcode, false, project, baseData, "upap", "preventPlace");

            string requirePlace = isDoodadOrDest
                ? string.Empty
                : ResolveObjectField(obj.Rawcode, false, project, baseData, "upar", "requirePlace");

            string uberSplat = !isDoodadOrDest
                ? ResolveObjectField(obj.Rawcode, false, project, baseData, "uubs", "uberSplat")
                : string.Empty;

            string shadowTex = isBldg
                ? ResolveObjectField(obj.Rawcode, false, project, baseData, "ushb", "buildingShadow")
                : (isDest
                    ? ResolveObjectField(obj.Rawcode, true, project, baseData, "bshd", "shadow")
                    : (!isDoodadOrDest && !isItem ? ResolveObjectField(obj.Rawcode, false, project, baseData, "ushu", "unitShadow") : string.Empty));

            string animProps = !isDoodadOrDest && obj.Category == W3ObjectCategory.Units
                ? ResolveObjectField(obj.Rawcode, false, project, baseData, "uani", "animProps")
                : string.Empty;

            bool walkable = isDoodadOrDest &&
                            ResolveObjectInt(obj.Rawcode, true, project, baseData, isDest ? "bwal" : "dwlk", 0, "walkable") > 0;

            string modelFieldId = isDest ? "bfil" : (isDoodad ? "dfil" : (isItem ? "ifil" : "umdl"));
            string modelPath = ResolveObjectField(obj.Rawcode, isDoodadOrDest, project, baseData, modelFieldId, "file");

            int numVariations = isDoodadOrDest
                ? Math.Clamp(ResolveObjectInt(obj.Rawcode, true, project, baseData, isDest ? "bvar" : "dvar", 1, "numVar"), 1, 16)
                : 1;

            float modelScale = isItem
                ? Math.Clamp(ResolveObjectFloat(obj.Rawcode, false, project, baseData, "isca", 1f, "scale", "modelScale"), 0.05f, 20f)
                : (isDoodad
                    ? Math.Clamp(ResolveObjectFloat(obj.Rawcode, true, project, baseData, "ddes", 1f, "defScale"), 0.05f, 20f)
                    : (isDest
                        ? 1f
                        : Math.Clamp(ResolveObjectFloat(obj.Rawcode, false, project, baseData, "usca", 1f, "modelScale", "scale"), 0.05f, 20f)));

            float rawSelection = isItem
                ? ResolveObjectFloat(obj.Rawcode, false, project, baseData, "issc", 1f, "selSize", "scale")
                : (isDest
                    ? ResolveObjectFloat(obj.Rawcode, true, project, baseData, "bsel",
                        ResolveObjectFloat(obj.Rawcode, true, project, baseData, "bgsc", 1f, "selSize", "selcircsize"),
                        "selcircsize", "selSize")
                    : (isDoodad
                        ? ResolveObjectFloat(obj.Rawcode, true, project, baseData, "dsel", 1f, "selSize")
                        : ResolveObjectFloat(obj.Rawcode, false, project, baseData, "ussc", 1f, "scale")));
            float selectionScale = rawSelection > 15f
                ? Math.Clamp(rawSelection / 72f, 0.2f, 30f)
                : Math.Clamp(rawSelection > 0.05f ? rawSelection : 1f, 0.2f, 30f);

            float moveHeight = isDest
                ? ResolveObjectFloat(obj.Rawcode, true, project, baseData, "bflo", 0f, "flyH")
                : (!isDoodadOrDest && !isItem
                    ? ResolveObjectFloat(obj.Rawcode, false, project, baseData, "umvh", 0f, "moveHeight")
                    : 0f);

            int red = isItem
                ? Math.Clamp(ResolveObjectInt(obj.Rawcode, false, project, baseData, "iclr", 255, "colorR", "red"), 0, 255)
                : (isDest
                    ? Math.Clamp(ResolveObjectInt(obj.Rawcode, true, project, baseData, "bclr", 255, "colorR"), 0, 255)
                    : (isDoodad
                        ? Math.Clamp(ResolveObjectInt(obj.Rawcode, true, project, baseData, "dvr1", 255, "vertR01", "vertR"), 0, 255)
                        : Math.Clamp(ResolveObjectInt(obj.Rawcode, false, project, baseData, "uclr", 255, "red", "colorR"), 0, 255)));

            int green = isItem
                ? Math.Clamp(ResolveObjectInt(obj.Rawcode, false, project, baseData, "iclg", 255, "colorG", "green"), 0, 255)
                : (isDest
                    ? Math.Clamp(ResolveObjectInt(obj.Rawcode, true, project, baseData, "bclg", 255, "colorG"), 0, 255)
                    : (isDoodad
                        ? Math.Clamp(ResolveObjectInt(obj.Rawcode, true, project, baseData, "dvg1", 255, "vertG01", "vertG"), 0, 255)
                        : Math.Clamp(ResolveObjectInt(obj.Rawcode, false, project, baseData, "uclg", 255, "green", "colorG"), 0, 255)));

            int blue = isItem
                ? Math.Clamp(ResolveObjectInt(obj.Rawcode, false, project, baseData, "iclb", 255, "colorB", "blue"), 0, 255)
                : (isDest
                    ? Math.Clamp(ResolveObjectInt(obj.Rawcode, true, project, baseData, "bclb", 255, "colorB"), 0, 255)
                    : (isDoodad
                        ? Math.Clamp(ResolveObjectInt(obj.Rawcode, true, project, baseData, "dvb1", 255, "vertB01", "vertB"), 0, 255)
                        : Math.Clamp(ResolveObjectInt(obj.Rawcode, false, project, baseData, "uclb", 255, "blue", "colorB"), 0, 255)));

            bool customTeamColor = !isDoodadOrDest && !isItem &&
                                   ResolveObjectInt(obj.Rawcode, false, project, baseData, "utcc", 0, "customTeamColor") == 1;
            int teamColor = !isDoodadOrDest && !isItem
                ? ResolveObjectInt(obj.Rawcode, false, project, baseData, "utco", -1, "teamColor")
                : -1;

            float shadowW = !isDoodadOrDest && !isItem
                ? ResolveObjectFloat(obj.Rawcode, false, project, baseData, "ushw", 120f, "shadowW")
                : 0f;
            float shadowH = !isDoodadOrDest && !isItem
                ? ResolveObjectFloat(obj.Rawcode, false, project, baseData, "ushh", 120f, "shadowH")
                : 0f;
            float shadowX = !isDoodadOrDest && !isItem
                ? ResolveObjectFloat(obj.Rawcode, false, project, baseData, "ushx", 50f, "shadowX")
                : 0f;
            float shadowY = !isDoodadOrDest && !isItem
                ? ResolveObjectFloat(obj.Rawcode, false, project, baseData, "ushy", 50f, "shadowY")
                : 0f;

            int texId = isDest
                ? ResolveObjectInt(obj.Rawcode, true, project, baseData, "btxi", 0, "texID")
                : 0;
            string texFile = isDest
                ? ResolveObjectField(obj.Rawcode, true, project, baseData, "btxf", "texFile")
                : string.Empty;

            list.Add(new ClientObjectPathingOverride(
                obj.Rawcode,
                isBldg,
                isDest,
                pathTex,
                pathTexDeath,
                moveType,
                collision,
                preventPlace,
                requirePlace,
                uberSplat,
                shadowTex,
                animProps,
                isItem,
                walkable,
                modelPath,
                numVariations,
                modelScale,
                selectionScale,
                moveHeight,
                red,
                green,
                blue,
                customTeamColor,
                teamColor,
                shadowW,
                shadowH,
                shadowX,
                shadowY,
                texId,
                texFile));
        }

        return list;
    }
}
