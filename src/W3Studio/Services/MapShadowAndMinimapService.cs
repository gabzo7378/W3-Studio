using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;
using War3Net.Build.Common;
using War3Net.Build.Environment;
using War3Net.Build.Extensions;
using War3Net.Build.Info;
using War3Net.Build.Widget;
using War3Net.IO.Mpq;
using W3Studio.Models;

namespace W3Studio.Services;

public sealed class NewMapCreationOptions
{
    public string FilePath { get; set; } = string.Empty;
    public string MapName { get; set; } = "Nuevo Mapa";
    public string Author { get; set; } = "W3 Studio";
    public string Description { get; set; } = "Mapa creado con W3 Studio (1.27b).";
    public int CellsWidth { get; set; } = 64;
    public int CellsHeight { get; set; } = 64;
    public char TilesetChar { get; set; } = 'L';
    public bool InitialDeepWater { get; set; }
    public int BaseCliffLayer { get; set; } = 2;
}

/// <summary>
/// Generates directional shadow maps (war3map.shd), paletted minimaps (war3mapMap.blp),
/// and clean blank Warcraft III 1.27b maps (.w3m).
/// </summary>
public static class MapShadowAndMinimapService
{
    private readonly record struct TilesetStarterSpec(
        Tileset EnumVal,
        string DisplayName,
        string[] GroundTiles,
        string[] CliffTiles);

    private static readonly Dictionary<char, TilesetStarterSpec> TilesetSpecs = new()
    {
        ['L'] = new TilesetStarterSpec(Tileset.LordaeronSummer, "Lordaeron Summer",
            new[] { "Ldrt", "Ldro", "Ldrg", "Lrok", "Lgrs", "Lgrd" }, new[] { "CLdi", "CLgr" }),
        ['F'] = new TilesetStarterSpec(Tileset.LordaeronFall, "Lordaeron Fall",
            new[] { "Fdrt", "Fdro", "Fdrg", "Frok", "Fgrs", "Fgrd" }, new[] { "CFdi", "CFgr" }),
        ['W'] = new TilesetStarterSpec(Tileset.LordaeronWinter, "Lordaeron Winter",
            new[] { "Wdrt", "Wdro", "Wsng", "Wrok", "Wgrs", "Wsnw" }, new[] { "CWdi", "CWsn" }),
        ['A'] = new TilesetStarterSpec(Tileset.Ashenvale, "Ashenvale",
            new[] { "Adrt", "Adrd", "Agrs", "Arck", "Agrd", "Adrg" }, new[] { "CAdi", "CAgr" }),
        ['B'] = new TilesetStarterSpec(Tileset.Barrens, "Barrens",
            new[] { "Bdrt", "Bdrh", "Bdrr", "Bdrg", "Bdsr", "Bgrs" }, new[] { "CBde", "CBds" }),
        ['C'] = new TilesetStarterSpec(Tileset.Felwood, "Felwood",
            new[] { "Cdrt", "Cdrd", "Cpos", "Crck", "Cvin", "Cgrs" }, new[] { "CCdi", "CCgr" }),
        ['D'] = new TilesetStarterSpec(Tileset.Dungeon, "Dungeon",
            new[] { "Ddrt", "Dbrk", "Drds", "Dlvc", "Dlav", "Ddkr" }, new[] { "CDdi", "CDsq" }),
        ['G'] = new TilesetStarterSpec(Tileset.Underground, "Underground",
            new[] { "Gdrt", "Gbrk", "Grds", "Glvc", "Glav", "Gdkr" }, new[] { "CGdi", "CGsq" }),
        ['I'] = new TilesetStarterSpec(Tileset.IcecrownGlacier, "Icecrown Glacier",
            new[] { "Idrt", "Idtr", "Idki", "Ibkb", "Irbk", "Isnw" }, new[] { "CIdi", "CIsn" }),
        ['J'] = new TilesetStarterSpec(Tileset.DalaranRuins, "Dalaran Ruins",
            new[] { "Jdrt", "Jdtr", "Jblm", "Jbtl", "Jsqd", "Jrtl" }, new[] { "CJdi", "CJsq" }),
        ['K'] = new TilesetStarterSpec(Tileset.BlackCitadel, "Black Citadel",
            new[] { "Kdrt", "Kfsl", "Kdtr", "Kfst", "Ksmb", "Klgb" }, new[] { "CKdi", "CKsq" }),
        ['N'] = new TilesetStarterSpec(Tileset.Northrend, "Northrend",
            new[] { "Ndrt", "Ndrd", "Nrck", "Ngrs", "Nice", "Nsnw" }, new[] { "CNdi", "CNsn" }),
        ['O'] = new TilesetStarterSpec(Tileset.Outland, "Outland",
            new[] { "Odrt", "Odtr", "Osmb", "Ofst", "Olgb", "Orok" }, new[] { "COdi", "COsq" }),
        ['Q'] = new TilesetStarterSpec(Tileset.VillageFall, "Village Fall",
            new[] { "Qdrt", "Qdrr", "Qcrp", "Qcbp", "Qstp", "Qgrs" }, new[] { "CQdi", "CQgr" }),
        ['V'] = new TilesetStarterSpec(Tileset.Village, "Village",
            new[] { "Vdrt", "Vdrr", "Vcrp", "Vcbp", "Vstp", "Vgrs" }, new[] { "CVdi", "CVgr" }),
        ['X'] = new TilesetStarterSpec(Tileset.Dalaran, "Dalaran",
            new[] { "Xdrt", "Xdtr", "Xblm", "Xbtl", "Xsqd", "Xrtl" }, new[] { "CXdi", "CXsq" }),
        ['Y'] = new TilesetStarterSpec(Tileset.Cityscape, "Cityscape",
            new[] { "Ydrt", "Ydtr", "Yblm", "Ybtl", "Ysqd", "Yrtl" }, new[] { "CYdi", "CYsq" }),
        ['Z'] = new TilesetStarterSpec(Tileset.SunkenRuins, "Sunken Ruins",
            new[] { "Zdrt", "Zdtr", "Zdrg", "Zbks", "Zsan", "Zgrs" }, new[] { "CZdi", "CZgr" })
    };

    /// <summary>
    /// Creates an unsimulated, clean war3map.shd buffer (4x4 subcells per tile, initialized to 0x00)
    /// matching World Editor's default blank shadow map when "Calculate Shadows and Save Map" has not been run.
    /// Existing maps preserve their original war3map.shd via <see cref="EnsureAndCleanShadowMapShd"/>.
    /// </summary>
    public static byte[] GenerateShadowMapShd(
        MapProject project,
        WarcraftBaseDataService? baseData = null,
        BlpIconService? blpService = null)
    {
        var t = project.Terrain;
        int cellsW = Math.Max(1, t.GridWidth - 1);
        int cellsH = Math.Max(1, t.GridHeight - 1);
        int shdW = cellsW * 4;
        int shdH = cellsH * 4;
        return new byte[shdW * shdH];
    }

    public sealed record ShadowBakeStats(
        int Width,
        int Height,
        int ShadowedSubcells,
        int TerrainShadowedSubcells,
        int DoodadMeshCount,
        Vector3 SunDirection);

    /// <summary>
    /// Authentic Warcraft III 1.27b "Calculate Shadows and Save Map" baker for war3map.shd (1-bit 0x00/0xFF, 4x4 subcells/tile).
    /// Reads the tileset's real DNC*Terrain.mdx sun direction, raymarches terrain + cliff heights from war3map.w3e,
    /// and raycasts actual MDX GEOS meshes of static doodads/trees from war3map.doo.
    /// Never bakes live PlacedUnits (units/buildings use their own BLP shadow decals in WC3).
    /// </summary>
    public static byte[] CalculateShadowMapShd(
        MapProject project,
        WarcraftBaseDataService? baseData,
        BlpIconService? blpService,
        out ShadowBakeStats stats,
        Action<int, string>? onProgress = null)
    {
        var t = project.Terrain;
        int gridW = Math.Max(2, t.GridWidth);
        int gridH = Math.Max(2, t.GridHeight);
        int cellsW = gridW - 1;
        int cellsH = gridH - 1;
        int shdW = cellsW * 4;
        int shdH = cellsH * 4;
        var shd = new byte[shdW * shdH];

        onProgress?.Invoke(5, "Leyendo dirección solar real (DNC*Terrain.mdx)...");
        Vector3 sunDir = ResolveTilesetSunDirection(project, blpService);
        if (sunDir.Z < 0.08f)
            sunDir = Vector3.Normalize(new Vector3(sunDir.X, sunDir.Y, 0.35f));

        // 1. Build exact corner heights matching WC3 / WE 1.27b (avoiding double-counting cliff layer!)
        var heights = new float[gridW * gridH];
        float maxMapZ = float.MinValue;
        float minMapZ = float.MaxValue;
        byte[]? rawW3e = t.RawW3eBytes;
        int w3eHdr = rawW3e != null ? TerrainBrushService.GetW3eCornerDataOffset(rawW3e) : -1;
        bool hasRawW3e = rawW3e != null && w3eHdr >= 0 && rawW3e.Length >= w3eHdr + gridW * gridH * 7;
        bool hasHeights = t.GroundHeights != null && t.GroundHeights.GetLength(0) >= gridW && t.GroundHeights.GetLength(1) >= gridH;
        bool hasLayers = t.CliffLevels != null && t.CliffLevels.GetLength(0) >= gridW && t.CliffLevels.GetLength(1) >= gridH;
        bool hasRamps = t.RampFlags != null && t.RampFlags.GetLength(0) >= gridW && t.RampFlags.GetLength(1) >= gridH;

        for (int y = 0; y < gridH; y++)
        {
            for (int x = 0; x < gridW; x++)
            {
                float rampDeltaZ = 0f;
                if (hasRamps && t.RampFlags![x, y] && hasLayers)
                {
                    int myL = t.CliffLevels![x, y];
                    bool hasHigherRamp = false;
                    for (int dy = -1; dy <= 1 && !hasHigherRamp; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = x + dx, ny = y + dy;
                            if (nx >= 0 && nx < gridW && ny >= 0 && ny < gridH &&
                                t.RampFlags![nx, ny] && t.CliffLevels![nx, ny] > myL)
                            {
                                hasHigherRamp = true;
                                break;
                            }
                        }
                    }
                    if (hasHigherRamp) rampDeltaZ = 64f; // +0.5 cliff layer
                }

                float z;
                if (hasRawW3e)
                {
                    int off = w3eHdr + (y * gridW + x) * 7;
                    ushort gRaw = BitConverter.ToUInt16(rawW3e!, off);
                    int layer = rawW3e![off + 6] & 0x0F;
                    z = ((gRaw - 8192f) / 4f) + ((layer - 2) * 128f) + rampDeltaZ;
                }
                else
                {
                    // Fallback for synthetic in-memory W3TerrainData without RawW3eBytes
                    float gh = hasHeights ? t.GroundHeights![x, y] : 0f;
                    int layer = hasLayers ? t.CliffLevels![x, y] : 2;
                    z = gh + ((layer - 2) * 128f) + rampDeltaZ;
                }
                heights[y * gridW + x] = z;
                if (z > maxMapZ) maxMapZ = z;
                if (z < minMapZ) minMapZ = z;
            }
        }

        float ox = t.OffsetX;
        float oy = t.OffsetY;
        float maxWx = ox + cellsW * 128f;
        float maxWy = oy + cellsH * 128f;

        float SampleTerrainZ(float wx, float wy)
        {
            float fx = (wx - ox) / 128f;
            float fy = (wy - oy) / 128f;
            int x0 = Math.Clamp((int)MathF.Floor(fx), 0, gridW - 2);
            int y0 = Math.Clamp((int)MathF.Floor(fy), 0, gridH - 2);
            float tx = Math.Clamp(fx - x0, 0f, 1f);
            float ty = Math.Clamp(fy - y0, 0f, 1f);
            float h00 = heights[y0 * gridW + x0];
            float h10 = heights[y0 * gridW + x0 + 1];
            float h01 = heights[(y0 + 1) * gridW + x0];
            float h11 = heights[(y0 + 1) * gridW + x0 + 1];
            return (h00 * (1f - tx) + h10 * tx) * (1f - ty) + (h01 * (1f - tx) + h11 * tx) * ty;
        }

        // 2. Terrain & cliff self-shadowing raymarch
        onProgress?.Invoke(18, "Trazando sombras de relieve y acantilados (war3map.w3e)...");
        float horizLen = MathF.Sqrt(sunDir.X * sunDir.X + sunDir.Y * sunDir.Y);
        if (horizLen > 1e-4f && (maxMapZ - minMapZ) > 8f)
        {
            const float stepWorld = 32f;
            float dxStep = (sunDir.X / horizLen) * stepWorld;
            float dyStep = (sunDir.Y / horizLen) * stepWorld;
            float dzStep = (sunDir.Z / horizLen) * stepWorld;
            int maxSteps = Math.Clamp((int)MathF.Ceiling((maxMapZ - minMapZ) / MathF.Max(1f, dzStep)) + 2, 1, 256);

            Parallel.For(0, shdH, sy =>
            {
                float wy = oy + (sy + 0.5f) * 32f;
                int rowOff = sy * shdW;
                for (int sx = 0; sx < shdW; sx++)
                {
                    float wx = ox + (sx + 0.5f) * 32f;
                    float baseZ = SampleTerrainZ(wx, wy);
                    float rx = wx + dxStep;
                    float ry = wy + dyStep;
                    float rz = baseZ + 8f + dzStep;
                    for (int step = 0; step < maxSteps; step++)
                    {
                        if (rz > maxMapZ || rx < ox || rx > maxWx || ry < oy || ry > maxWy)
                            break;
                        if (SampleTerrainZ(rx, ry) > rz)
                        {
                            shd[rowOff + sx] = 0xFF;
                            break;
                        }
                        rx += dxStep;
                        ry += dyStep;
                        rz += dzStep;
                    }
                }
            });
        }

        int terrainShadowed = 0;
        for (int i = 0; i < shd.Length; i++)
            if (shd[i] == 0xFF) terrainShadowed++;

        // 3. Static Doodad / Tree MDX GEOS mesh raycasting (never PlacedUnits!)
        onProgress?.Invoke(50, "Cargando geometría MDX de árboles y decorados...");
        var meshCache = new Dictionary<string, MdxTriangleMesh?>(StringComparer.OrdinalIgnoreCase);
        var overrideModelMap = BuildDoodadModelOverrideMap(project);
        string tilesetKey = t.Tileset.ToString();

        var casters = new List<(W3PlacedDoodad Doodad, MdxTriangleMesh Mesh, float EffSx, float EffSy, float EffSz)>();
        foreach (var d in project.PlacedDoodads)
        {
            if (d.Flags == 0 || d.Life == 0 || string.IsNullOrWhiteSpace(d.Rawcode))
                continue;

            var meta = baseData?.GetBaseObject(d.Rawcode);
            if (!ShouldDoodadCastBakedShadow(d, meta, overrideModelMap))
                continue;

            string? mdxPath = ResolveDoodadMdxPath(d, meta, overrideModelMap);
            if (string.IsNullOrWhiteSpace(mdxPath))
                continue;

            if (!meshCache.TryGetValue(mdxPath, out var mesh))
            {
                byte[]? mdxBytes = blpService?.FindRawFileBytes(mdxPath, project, tilesetKey);
                if (mdxBytes == null && project.RawMpqFiles.TryGetValue(mdxPath, out var mapMdx))
                    mdxBytes = mapMdx;
                mesh = mdxBytes != null ? ParseMdxGeosetTriangles(mdxBytes) : null;
                meshCache[mdxPath] = mesh;
            }
            if (mesh == null || mesh.Triangles.Length == 0)
                continue;

            float sx = d.Scale > 0.01f ? d.Scale : 1f;
            float sy = d.ScaleY > 0.01f ? d.ScaleY : sx;
            float sz = d.ScaleZ > 0.01f ? d.ScaleZ : sx;
            if (!d.IsDestructible && MathF.Abs(sx - sy) > 1e-5f)
            {
                float c = MathF.Cos(d.AngleRadians);
                float s = MathF.Sin(d.AngleRadians);
                float wxS = MathF.Sqrt((sx * c) * (sx * c) + (sy * s) * (sy * s));
                float wyS = MathF.Sqrt((sx * s) * (sx * s) + (sy * c) * (sy * c));
                sx = wxS;
                sy = wyS;
            }
            casters.Add((d, mesh, sx, sy, sz));
        }

        onProgress?.Invoke(65, $"Proyectando sombras reales de {casters.Count} decorados/árboles...");
        float invSunZ = 1f / MathF.Max(0.08f, sunDir.Z);

        Parallel.For(0, casters.Count, idx =>
        {
            var (d, mesh, sx, sy, sz) = casters[idx];
            float cosA = MathF.Cos(d.AngleRadians);
            float sinA = MathF.Sin(d.AngleRadians);
            float baseZ = SampleTerrainZ(d.X, d.Y);
            float dzOrigin = MathF.Abs(d.Z) > 0.001f ? d.Z : baseZ;

            Vector3 Xform(Vector3 v)
            {
                float lx = v.X * sx;
                float ly = v.Y * sy;
                float lz = v.Z * sz;
                return new Vector3(
                    d.X + lx * cosA - ly * sinA,
                    d.Y + lx * sinA + ly * cosA,
                    dzOrigin + lz);
            }

            var verts = mesh.Vertices;
            var tris = mesh.Triangles;
            for (int ti = 0; ti + 2 < tris.Length; ti += 3)
            {
                var v0 = Xform(verts[tris[ti]]);
                var v1 = Xform(verts[tris[ti + 1]]);
                var v2 = Xform(verts[tris[ti + 2]]);

                // Project triangle vertices along -sunDir onto minimum local ground plane to bound subcells tightly
                float refGround = MathF.Min(baseZ, minMapZ);
                float t0 = MathF.Max(0f, (v0.Z - refGround) * invSunZ);
                float t1 = MathF.Max(0f, (v1.Z - refGround) * invSunZ);
                float t2 = MathF.Max(0f, (v2.Z - refGround) * invSunZ);

                float p0x = v0.X - sunDir.X * t0, p0y = v0.Y - sunDir.Y * t0;
                float p1x = v1.X - sunDir.X * t1, p1y = v1.Y - sunDir.Y * t1;
                float p2x = v2.X - sunDir.X * t2, p2y = v2.Y - sunDir.Y * t2;

                float triMinX = MathF.Min(MathF.Min(v0.X, MathF.Min(v1.X, v2.X)), MathF.Min(p0x, MathF.Min(p1x, p2x)));
                float triMaxX = MathF.Max(MathF.Max(v0.X, MathF.Max(v1.X, v2.X)), MathF.Max(p0x, MathF.Max(p1x, p2x)));
                float triMinY = MathF.Min(MathF.Min(v0.Y, MathF.Min(v1.Y, v2.Y)), MathF.Min(p0y, MathF.Min(p1y, p2y)));
                float triMaxY = MathF.Max(MathF.Max(v0.Y, MathF.Max(v1.Y, v2.Y)), MathF.Max(p0y, MathF.Max(p1y, p2y)));

                int sMinX = Math.Clamp((int)MathF.Floor((triMinX - ox) / 32f), 0, shdW - 1);
                int sMaxX = Math.Clamp((int)MathF.Ceiling((triMaxX - ox) / 32f), 0, shdW - 1);
                int sMinY = Math.Clamp((int)MathF.Floor((triMinY - oy) / 32f), 0, shdH - 1);
                int sMaxY = Math.Clamp((int)MathF.Ceiling((triMaxY - oy) / 32f), 0, shdH - 1);

                var edge1 = v1 - v0;
                var edge2 = v2 - v0;
                var hVec = Vector3.Cross(sunDir, edge2);
                float det = Vector3.Dot(edge1, hVec);
                if (MathF.Abs(det) < 1e-6f) continue;
                float invDet = 1f / det;

                for (int syIdx = sMinY; syIdx <= sMaxY; syIdx++)
                {
                    int rowOff = syIdx * shdW;
                    float py = oy + (syIdx + 0.5f) * 32f;
                    for (int sxIdx = sMinX; sxIdx <= sMaxX; sxIdx++)
                    {
                        if (shd[rowOff + sxIdx] == 0xFF) continue;
                        float px = ox + (sxIdx + 0.5f) * 32f;
                        float pz = SampleTerrainZ(px, py) + 2f;
                        var sVec = new Vector3(px - v0.X, py - v0.Y, pz - v0.Z);
                        float u = invDet * Vector3.Dot(sVec, hVec);
                        if (u < 0f || u > 1f) continue;
                        var qVec = Vector3.Cross(sVec, edge1);
                        float v = invDet * Vector3.Dot(sunDir, qVec);
                        if (v < 0f || u + v > 1f) continue;
                        float hitT = invDet * Vector3.Dot(edge2, qVec);
                        if (hitT > 1.5f)
                        {
                            shd[rowOff + sxIdx] = 0xFF;
                        }
                    }
                }
            }
        });

        int totalShadowed = 0;
        for (int i = 0; i < shd.Length; i++)
            if (shd[i] == 0xFF) totalShadowed++;

        stats = new ShadowBakeStats(shdW, shdH, totalShadowed, terrainShadowed, casters.Count, sunDir);
        onProgress?.Invoke(100, $"Sombras calculadas ({totalShadowed:N0} subceldas, {casters.Count:N0} modelos MDX).");
        return shd;
    }

    private sealed record MdxTriangleMesh(Vector3[] Vertices, int[] Triangles);

    /// <summary>
    /// Resolves the authentic directional sun vector (pointing toward the sun, Z > 0)
    /// from the map's tileset DNC*Terrain.mdx via UI\WorldEditData.txt [TerrainLights].
    /// </summary>
    public static Vector3 ResolveTilesetSunDirection(MapProject project, BlpIconService? blpService)
    {
        // Measured Lordaeron DNCLordaeronTerrain.mdx sun vector fallback
        var fallback = Vector3.Normalize(new Vector3(-0.675f, -0.406f, 0.616f));
        if (blpService == null)
            return fallback;

        try
        {
            char envChar = project.Terrain.Tileset;
            if (project.MapInfo != null && project.MapInfo.LightEnvironment != Tileset.Unspecified)
            {
                char le = (char)project.MapInfo.LightEnvironment;
                if (char.IsLetter(le)) envChar = char.ToUpperInvariant(le);
            }
            string envKey = char.ToUpperInvariant(envChar).ToString();

            string dncPath = @"Environment\DNC\DNCLordaeron\DNCLordaeronTerrain\DNCLordaeronTerrain.mdx";
            var wedBytes = blpService.FindRawFileBytes(@"UI\WorldEditData.txt", project);
            if (wedBytes != null && wedBytes.Length > 0)
            {
                string wedText = Encoding.UTF8.GetString(wedBytes);
                bool inTerrainLights = false;
                foreach (var rawLine in wedText.Split('\n'))
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("//") || line.StartsWith(";")) continue;
                    if (line.StartsWith("["))
                    {
                        inTerrainLights = line.Equals("[TerrainLights]", StringComparison.OrdinalIgnoreCase);
                        continue;
                    }
                    if (!inTerrainLights) continue;
                    int eq = line.IndexOf('=');
                    if (eq > 0 && line.Substring(0, eq).Trim().Equals(envKey, StringComparison.OrdinalIgnoreCase))
                    {
                        dncPath = line.Substring(eq + 1).Trim().Replace(".mdl", ".mdx", StringComparison.OrdinalIgnoreCase);
                        break;
                    }
                }
            }

            var dncBytes = blpService.FindRawFileBytes(dncPath, project);
            if (dncBytes != null)
            {
                var parsed = ExtractDncSunDirection(dncBytes);
                if (parsed.HasValue)
                    return parsed.Value;
            }
        }
        catch
        {
            // Fall back to Lordaeron DNC sun vector
        }
        return fallback;
    }

    /// <summary>
    /// Extracts the directional light's sun vector (pointing toward the sun, Z > 0)
    /// from a binary Warcraft III DNC*Terrain.mdx LITE chunk (KGRT quaternion).
    /// </summary>
    public static Vector3? ExtractDncSunDirection(byte[] mdxBytes)
    {
        if (mdxBytes == null || mdxBytes.Length < 16)
            return null;
        if (mdxBytes[0] != 'M' || mdxBytes[1] != 'D' || mdxBytes[2] != 'L' || mdxBytes[3] != 'X')
            return null;

        int p = 4;
        while (p + 8 <= mdxBytes.Length)
        {
            string tag = Encoding.ASCII.GetString(mdxBytes, p, 4);
            p += 4;
            int chunkSize = BitConverter.ToInt32(mdxBytes, p);
            p += 4;
            int chunkEnd = Math.Min(mdxBytes.Length, p + Math.Max(0, chunkSize));

            if (tag == "LITE")
            {
                while (p + 8 <= chunkEnd)
                {
                    int lightStart = p;
                    int lightSize = BitConverter.ToInt32(mdxBytes, p);
                    int lightEnd = Math.Min(chunkEnd, lightStart + Math.Max(8, lightSize));
                    p += 4;

                    int nodeStart = p;
                    int nodeSize = BitConverter.ToInt32(mdxBytes, p);
                    int nodeEnd = Math.Min(lightEnd, nodeStart + Math.Max(96, nodeSize));
                    p += 4 + 80 + 12; // name[80], objectId, parentId, flags

                    Quaternion? kgrtQuat = null;
                    while (p + 16 <= nodeEnd)
                    {
                        string trTag = Encoding.ASCII.GetString(mdxBytes, p, 4);
                        if (trTag != "KGTR" && trTag != "KGRT" && trTag != "KGSC")
                            break;
                        p += 4;
                        int keyCount = BitConverter.ToInt32(mdxBytes, p); p += 4;
                        int interp = BitConverter.ToInt32(mdxBytes, p); p += 4;
                        p += 4; // globalSeqId
                        int comps = trTag == "KGRT" ? 4 : 3;
                        int valsPerKey = interp > 1 ? comps * 3 : comps;
                        for (int k = 0; k < keyCount && p + 4 + valsPerKey * 4 <= nodeEnd; k++)
                        {
                            p += 4; // time
                            if (trTag == "KGRT" && k == 0)
                            {
                                float qx = BitConverter.ToSingle(mdxBytes, p);
                                float qy = BitConverter.ToSingle(mdxBytes, p + 4);
                                float qz = BitConverter.ToSingle(mdxBytes, p + 8);
                                float qw = BitConverter.ToSingle(mdxBytes, p + 12);
                                kgrtQuat = new Quaternion(qx, qy, qz, qw);
                            }
                            p += valsPerKey * 4;
                        }
                    }

                    p = nodeEnd;
                    int lightType = p + 4 <= lightEnd ? BitConverter.ToInt32(mdxBytes, p) : 0;
                    if (lightType == 1 && kgrtQuat.HasValue)
                    {
                        var q = kgrtQuat.Value;
                        var dir = new Vector3(
                            2f * (q.X * q.Z + q.W * q.Y),
                            2f * (q.Y * q.Z - q.W * q.X),
                            1f - 2f * (q.X * q.X + q.Y * q.Y));
                        if (dir.LengthSquared() > 1e-6f)
                        {
                            dir = Vector3.Normalize(dir);
                            if (dir.Z < 0f) dir = -dir;
                            return dir;
                        }
                    }
                    p = lightEnd;
                }
            }
            p = chunkEnd;
        }
        return null;
    }

    /// <summary>
    /// Parses LOD-0 vertices (VRTX) and triangle indices (PVTX) from a binary Warcraft III MDX GEOS chunk.
    /// </summary>
    private static MdxTriangleMesh? ParseMdxGeosetTriangles(byte[] mdxBytes)
    {
        if (mdxBytes == null || mdxBytes.Length < 16)
            return null;
        if (mdxBytes[0] != 'M' || mdxBytes[1] != 'D' || mdxBytes[2] != 'L' || mdxBytes[3] != 'X')
            return null;

        var allVerts = new List<Vector3>();
        var allTris = new List<int>();
        int p = 4;
        while (p + 8 <= mdxBytes.Length)
        {
            string tag = Encoding.ASCII.GetString(mdxBytes, p, 4);
            p += 4;
            int chunkSize = BitConverter.ToInt32(mdxBytes, p);
            p += 4;
            int chunkEnd = Math.Min(mdxBytes.Length, p + Math.Max(0, chunkSize));

            if (tag == "GEOS")
            {
                while (p + 4 <= chunkEnd)
                {
                    int geosStart = p;
                    int geosSize = BitConverter.ToInt32(mdxBytes, p);
                    if (geosSize < 8) break;
                    int geosEnd = Math.Min(chunkEnd, geosStart + geosSize);
                    p += 4;

                    Vector3[]? gVerts = null;
                    ushort[]? gIndices = null;
                    while (p + 8 <= geosEnd)
                    {
                        string sub = Encoding.ASCII.GetString(mdxBytes, p, 4);
                        p += 4;
                        if (sub == "VRTX")
                        {
                            int cnt = BitConverter.ToInt32(mdxBytes, p); p += 4;
                            if (cnt > 0 && p + cnt * 12 <= geosEnd)
                            {
                                gVerts = new Vector3[cnt];
                                for (int i = 0; i < cnt; i++)
                                {
                                    gVerts[i] = new Vector3(
                                        BitConverter.ToSingle(mdxBytes, p),
                                        BitConverter.ToSingle(mdxBytes, p + 4),
                                        BitConverter.ToSingle(mdxBytes, p + 8));
                                    p += 12;
                                }
                            }
                            else break;
                        }
                        else if (sub == "NRMS")
                        {
                            int cnt = BitConverter.ToInt32(mdxBytes, p); p += 4 + cnt * 12;
                        }
                        else if (sub == "PTYP" || sub == "PCNT")
                        {
                            int cnt = BitConverter.ToInt32(mdxBytes, p); p += 4 + cnt * 4;
                        }
                        else if (sub == "PVTX")
                        {
                            int cnt = BitConverter.ToInt32(mdxBytes, p); p += 4;
                            if (cnt > 0 && p + cnt * 2 <= geosEnd)
                            {
                                gIndices = new ushort[cnt];
                                for (int i = 0; i < cnt; i++)
                                {
                                    gIndices[i] = BitConverter.ToUInt16(mdxBytes, p);
                                    p += 2;
                                }
                            }
                            else break;
                        }
                        else if (sub == "GNDX")
                        {
                            int cnt = BitConverter.ToInt32(mdxBytes, p); p += 4 + cnt;
                        }
                        else if (sub == "MTGC" || sub == "MATS")
                        {
                            int cnt = BitConverter.ToInt32(mdxBytes, p); p += 4 + cnt * 4;
                        }
                        else
                        {
                            break;
                        }
                    }

                    if (gVerts != null && gIndices != null && gIndices.Length >= 3)
                    {
                        int baseIdx = allVerts.Count;
                        allVerts.AddRange(gVerts);
                        for (int i = 0; i + 2 < gIndices.Length; i += 3)
                        {
                            int i0 = gIndices[i], i1 = gIndices[i + 1], i2 = gIndices[i + 2];
                            if (i0 < gVerts.Length && i1 < gVerts.Length && i2 < gVerts.Length)
                            {
                                allTris.Add(baseIdx + i0);
                                allTris.Add(baseIdx + i1);
                                allTris.Add(baseIdx + i2);
                            }
                        }
                    }
                    p = geosEnd;
                }
            }
            p = chunkEnd;
        }

        return allTris.Count >= 3 ? new MdxTriangleMesh(allVerts.ToArray(), allTris.ToArray()) : null;
    }

    private static Dictionary<string, (string? ModelPath, int? NumVar, string? Shadow)> BuildDoodadModelOverrideMap(MapProject project)
    {
        var map = new Dictionary<string, (string?, int?, string?)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in project.Objects)
        {
            if (entry.Category != W3ObjectCategory.Doodads && entry.Category != W3ObjectCategory.Destructables)
                continue;
            string? modelPath = null;
            int? numVar = null;
            string? shadow = null;
            foreach (var f in entry.Fields)
            {
                if (f.FieldId.Equals("dfil", StringComparison.OrdinalIgnoreCase) || f.FieldId.Equals("bfil", StringComparison.OrdinalIgnoreCase))
                    modelPath = f.RawValue;
                else if ((f.FieldId.Equals("dvar", StringComparison.OrdinalIgnoreCase) || f.FieldId.Equals("bvar", StringComparison.OrdinalIgnoreCase)) && int.TryParse(f.RawValue, out int nv))
                    numVar = nv;
                else if (f.FieldId.Equals("dshd", StringComparison.OrdinalIgnoreCase) || f.FieldId.Equals("bshd", StringComparison.OrdinalIgnoreCase))
                    shadow = f.RawValue;
            }
            if (modelPath != null || numVar != null || shadow != null)
                map[entry.Rawcode] = (modelPath, numVar, shadow);
        }
        return map;
    }

    private static bool ShouldDoodadCastBakedShadow(
        W3PlacedDoodad d,
        BaseObjectMetadata? meta,
        Dictionary<string, (string? ModelPath, int? NumVar, string? Shadow)> overrides)
    {
        string? shdVal = null;
        if (overrides.TryGetValue(d.Rawcode, out var ov) && !string.IsNullOrWhiteSpace(ov.Shadow))
            shdVal = ov.Shadow;
        else if (meta != null && meta.DefaultFields.TryGetValue("shadow", out var dfShd))
            shdVal = dfShd;

        if (!string.IsNullOrWhiteSpace(shdVal))
        {
            var s = shdVal.Trim();
            if (s == "0" || s == "_" || s == "-" || s.Equals("false", StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }

        if (d.IsDestructible && meta != null && meta.DefaultFields.TryGetValue("occh", out var occhStr) &&
            float.TryParse(occhStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float occh) &&
            occh > 0f)
        {
            return true;
        }
        return false;
    }

    private static string? ResolveDoodadMdxPath(
        W3PlacedDoodad d,
        BaseObjectMetadata? meta,
        Dictionary<string, (string? ModelPath, int? NumVar, string? Shadow)> overrides)
    {
        string? raw = null;
        int numVar = 1;
        if (overrides.TryGetValue(d.Rawcode, out var ov))
        {
            if (!string.IsNullOrWhiteSpace(ov.ModelPath)) raw = ov.ModelPath;
            if (ov.NumVar.HasValue && ov.NumVar.Value > 0) numVar = ov.NumVar.Value;
        }
        if (string.IsNullOrWhiteSpace(raw) && meta != null)
            raw = meta.ModelFile;
        if (numVar == 1 && meta != null && meta.DefaultFields.TryGetValue("numVar", out var nvStr) && int.TryParse(nvStr, out int nv) && nv > 0)
            numVar = nv;

        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var clean = raw.Trim().Replace('/', '\\');
        if (clean.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) || clean.EndsWith(".mdx", StringComparison.OrdinalIgnoreCase))
            clean = clean.Substring(0, clean.Length - 4);
        if (numVar > 1)
        {
            int varIdx = Math.Clamp(d.Variation, 0, numVar - 1);
            return $"{clean}{varIdx}.mdx";
        }
        return clean + ".mdx";
    }

    /// <summary>
    /// Preserves the map's authentic war3map.shd when valid, or heals it if it was previously overwritten
    /// by an older W3 Studio build that stamped synthetic 0xFF circles under buildings (+36,+36) or trees (+20,+20).
    /// </summary>
    public static void EnsureAndCleanShadowMapShd(MapProject project)
    {
        var t = project.Terrain;
        int cellsW = Math.Max(1, t.GridWidth - 1);
        int cellsH = Math.Max(1, t.GridHeight - 1);
        int shdW = cellsW * 4;
        int shdH = cellsH * 4;
        int expectedLen = shdW * shdH;

        if (!project.RawMpqFiles.TryGetValue("war3map.shd", out var shd) ||
            shd == null ||
            shd.Length != expectedLen)
        {
            project.RawMpqFiles["war3map.shd"] = new byte[expectedLen];
            return;
        }

        if (IsSimulatedShdGeneratedByW3Studio(project, shd, shdW, shdH))
        {
            Array.Clear(shd, 0, shd.Length);
        }
    }

    /// <summary>
    /// Detects whether a war3map.shd buffer was generated by older W3 Studio simulated shadow stamping
    /// (which baked solid 0xFF disks at (u.X + 36, u.Y + 36) under buildings and (d.X + 20, d.Y + 20) under trees).
    /// Authentic Warcraft III war3map.shd files never bakePlacedUnits buildings or DestructableData trees into war3map.shd.
    /// </summary>
    public static bool IsSimulatedShdGeneratedByW3Studio(MapProject project, byte[] shd, int shdW, int shdH)
    {
        var t = project.Terrain;
        if (shd.Length < shdW * shdH || shdW <= 0 || shdH <= 0)
            return false;

        bool HasSolidDiskAt(float wx, float wy, float checkRadius)
        {
            int minSx = Math.Max(0, (int)MathF.Floor((wx - t.OffsetX - checkRadius) / 32f));
            int maxSx = Math.Min(shdW - 1, (int)MathF.Ceiling((wx - t.OffsetX + checkRadius) / 32f));
            int minSy = Math.Max(0, (int)MathF.Floor((wy - t.OffsetY - checkRadius) / 32f));
            int maxSy = Math.Min(shdH - 1, (int)MathF.Ceiling((wy - t.OffsetY + checkRadius) / 32f));
            float r2 = checkRadius * checkRadius;
            int total = 0;
            int filled = 0;
            for (int sy = minSy; sy <= maxSy; sy++)
            {
                float py = t.OffsetY + (sy + 0.5f) * 32f;
                float dy = py - wy;
                for (int sx = minSx; sx <= maxSx; sx++)
                {
                    float px = t.OffsetX + (sx + 0.5f) * 32f;
                    float dx = px - wx;
                    if (dx * dx + dy * dy <= r2)
                    {
                        total++;
                        if (shd[sy * shdW + sx] == 0xFF)
                            filled++;
                    }
                }
            }
            return total >= 4 && filled == total;
        }

        int totalBuildings = 0;
        int taintedBuildings = 0;
        foreach (var u in project.PlacedUnits)
        {
            if (!u.IsBuilding || string.IsNullOrWhiteSpace(u.Rawcode) || u.Rawcode == "sloc")
                continue;
            totalBuildings++;
            if (HasSolidDiskAt(u.X + 36f, u.Y + 36f, 64f) || HasSolidDiskAt(u.X + 20f, u.Y + 20f, 64f))
                taintedBuildings++;
        }

        if (totalBuildings > 0 && taintedBuildings * 2 >= totalBuildings)
            return true;

        int totalTrees = 0;
        int taintedTrees = 0;
        foreach (var d in project.PlacedDoodads)
        {
            if (!d.IsTree || d.Life == 0)
                continue;
            totalTrees++;
            if (HasSolidDiskAt(d.X + 20f, d.Y + 20f, 28f))
                taintedTrees++;
            if (totalTrees >= 40)
                break;
        }

        if (totalTrees >= 3 && taintedTrees * 2 >= totalTrees)
            return true;

        return false;
    }

    /// <summary>
    /// Renders a 256x256 terrain + water + trees minimap encoded as BLP1 paletted image for war3mapMap.blp.
    /// </summary>
    public static byte[] GenerateMinimapBlp(MapProject project)
    {
        const int size = MinimapRenderService.MinimapSize;
        var bgra = MinimapRenderService.BuildTerrainBasePixels256(project, showDoodads: true);
        return IconProcessorService.EncodeBlp1Paletted(bgra, size, size, includeMipmaps: true);
    }

    /// <summary>
    /// Creates a complete blank WC3 1.27b map (.w3m) with valid terrain, pathing, shadows, minimap, widgets, and JASS script.
    /// </summary>
    public static void CreateBlankMap(NewMapCreationOptions opts, WarcraftBaseDataService baseData)
    {
        if (!TilesetSpecs.TryGetValue(opts.TilesetChar, out var spec))
            spec = TilesetSpecs['L'];

        int cellsW = (Math.Clamp(opts.CellsWidth, 32, 480) / 32) * 32;
        int cellsH = (Math.Clamp(opts.CellsHeight, 32, 480) / 32) * 32;
        opts.BaseCliffLayer = Math.Clamp(opts.BaseCliffLayer, 0, 14);
        int gridW = cellsW + 1;
        int gridH = cellsH + 1;
        float offsetX = -(cellsW * 128f) * 0.5f;
        float offsetY = -(cellsH * 128f) * 0.5f;
        float halfW = cellsW * 64f;
        float halfH = cellsH * 64f;

        var project = new MapProject
        {
            FilePath = opts.FilePath,
            MapName = opts.MapName,
            MapAuthor = opts.Author,
            MapDescription = opts.Description,
            SuggestedPlayers = "1-2",
            FormatVersion = 25
        };

        // 1. Terrain (war3map.w3e)
        project.Terrain.Tileset = opts.TilesetChar;
        project.Terrain.GridWidth = gridW;
        project.Terrain.GridHeight = gridH;
        project.Terrain.OffsetX = offsetX;
        project.Terrain.OffsetY = offsetY;
        project.Terrain.GroundTiles.AddRange(spec.GroundTiles);
        project.Terrain.CliffTiles.AddRange(spec.CliffTiles);
        project.Terrain.RawW3eBytes = BuildW3eBytes(opts, spec, gridW, gridH, offsetX, offsetY);

        // Populate arrays cleanly for shd/minimap generation
        project.Terrain.GroundHeights = new float[gridW, gridH];
        project.Terrain.WaterDepths = new float[gridW, gridH];
        project.Terrain.TextureIndices = new byte[gridW, gridH];
        project.Terrain.CliffLevels = new byte[gridW, gridH];
        project.Terrain.WaterFlags = new bool[gridW, gridH];
        project.Terrain.RampFlags = new bool[gridW, gridH];

        int cornerHeader = TerrainBrushService.GetW3eCornerDataOffset(project.Terrain.RawW3eBytes);
        for (int y = 0; y < gridH; y++)
        {
            for (int x = 0; x < gridW; x++)
            {
                int off = cornerHeader + (y * gridW + x) * 7;
                TerrainBrushService.SyncCornerArraysFromRaw(project.Terrain, project.Terrain.RawW3eBytes, x, y, off);
            }
        }
        project.RawMpqFiles["war3map.w3e"] = project.Terrain.RawW3eBytes;

        // 2. MapInfo (war3map.w3i)
        var info = new MapInfo(MapInfoFormatVersion.v25)
        {
            MapVersion = 1,
            EditorVersion = EditorVersion.v6059,
            MapName = opts.MapName,
            MapAuthor = opts.Author,
            MapDescription = opts.Description,
            RecommendedPlayers = "1-2",
            CameraBoundsComplements = new RectangleMargins(4, 4, 4, 4),
            PlayableMapAreaWidth = cellsW - 8,
            PlayableMapAreaHeight = cellsH - 8,
            MapFlags = MapFlags.MaskedAreasArePartiallyVisible |
                       MapFlags.ShowWaterWavesOnCliffShores |
                       MapFlags.ShowWaterWavesOnRollingShores |
                       MapFlags.UseItemClassificationSystem,
            Tileset = spec.EnumVal,
            FogStyle = FogStyle.Linear,
            FogStartZ = 3000f,
            FogEndZ = 5000f,
            FogDensity = 0.5f,
            WaterTintingColor = System.Drawing.Color.FromArgb(255, 255, 255, 255)
        };
        info.CameraBounds ??= new Quadrilateral(offsetX + 512f, -offsetX - 512f, -offsetY - 512f, offsetY + 512f);
        info.CameraBounds.BottomLeft = new Vector2(offsetX + 512f, offsetY + 512f);
        info.CameraBounds.TopRight = new Vector2(-offsetX - 512f, -offsetY - 512f);
        info.CameraBounds.TopLeft = new Vector2(offsetX + 512f, -offsetY - 512f);
        info.CameraBounds.BottomRight = new Vector2(-offsetX - 512f, offsetY + 512f);

        float p1X = Math.Clamp(-halfW * 0.55f, offsetX + 1024f, -1024f);
        float p2X = Math.Clamp(halfW * 0.55f, 1024f, -offsetX - 1024f);
        info.Players.Add(new PlayerData
        {
            Id = 0,
            Controller = PlayerController.User,
            Race = PlayerRace.Selectable,
            Flags = PlayerFlags.FixedStartPosition | PlayerFlags.RaceSelectable,
            Name = "Player 1",
            StartPosition = new Vector2(p1X, 0f),
            AllyLowPriorityFlags = new Bitmask32(0),
            AllyHighPriorityFlags = new Bitmask32(0),
            EnemyLowPriorityFlags = new Bitmask32(0),
            EnemyHighPriorityFlags = new Bitmask32(0)
        });
        info.Players.Add(new PlayerData
        {
            Id = 1,
            Controller = PlayerController.Computer,
            Race = PlayerRace.Selectable,
            Flags = PlayerFlags.FixedStartPosition | PlayerFlags.RaceSelectable,
            Name = "Player 2",
            StartPosition = new Vector2(p2X, 0f),
            AllyLowPriorityFlags = new Bitmask32(0),
            AllyHighPriorityFlags = new Bitmask32(0),
            EnemyLowPriorityFlags = new Bitmask32(0),
            EnemyHighPriorityFlags = new Bitmask32(0)
        });

        var force1 = new ForceData
        {
            Name = "Force 1",
            Players = new Bitmask32(0b11)
        };
        info.Forces.Add(force1);
        project.MapInfo = info;

        // 3. Default Start Locations (war3mapUnits.doo + empty war3map.doo)
        project.PlacedUnits.Add(new W3PlacedUnit
        {
            Rawcode = "sloc",
            Name = "Start Location (Jugador 1)",
            CreationNumber = 0,
            PlayerId = 0,
            X = p1X,
            Y = 0f,
            Z = project.Terrain.GroundHeights[gridW / 4, gridH / 2],
            AngleRadians = (float)(270.0 * Math.PI / 180.0),
            Flags = 2,
            Level = 1
        });
        project.PlacedUnits.Add(new W3PlacedUnit
        {
            Rawcode = "sloc",
            Name = "Start Location (Jugador 2)",
            CreationNumber = 1,
            PlayerId = 1,
            X = p2X,
            Y = 0f,
            Z = project.Terrain.GroundHeights[(gridW * 3) / 4, gridH / 2],
            AngleRadians = (float)(270.0 * Math.PI / 180.0),
            Flags = 2,
            Level = 1
        });

        // 4. Blank JASS script + wts + wtg + wct + wpm + w3r + w3c + shd + blp
        project.RawMapScript = BuildStarterMeleeScript(opts.MapName, opts.Author, p1X, p2X);
        project.RawMpqFiles["war3map.wts"] = Encoding.UTF8.GetBytes("STRING 1\r\n{\r\n" + opts.MapName + "\r\n}\r\n");
        project.RawMpqFiles["war3map.wpm"] = BuildWpmBytes(cellsW, cellsH);
        project.RawMpqFiles["war3map.wtg"] = BuildEmptyWtgBytes();
        project.RawMpqFiles["war3map.wct"] = BuildEmptyWctBytes();
        project.RawMpqFiles["war3map.w3r"] = MapScriptSyncService.WriteRegionsW3r(project.Regions);
        project.RawMpqFiles["war3map.w3c"] = MapMpqService.WriteCamerasW3c(project);
        project.RawMpqFiles["war3map.shd"] = GenerateShadowMapShd(project);
        project.RawMpqFiles["war3mapMap.blp"] = GenerateMinimapBlp(project);

        MapScriptSyncService.SyncScenarioToW3iAndJass(project);
        MapScriptSyncService.SyncUnitsAndDoodadsToDooAndJass(project, baseData);
        project.RawMpqFiles["war3map.j"] = Encoding.UTF8.GetBytes(project.RawMapScript);

        // 5. Write HM3W 512-byte header + MPQ archive
        byte[] hm3w = BuildHm3wHeader(opts.MapName, (uint)info.MapFlags, maxPlayers: 2);
        var mpqFiles = new List<MpqFile>();
        foreach (var kvp in project.RawMpqFiles)
            mpqFiles.Add(MpqFile.New(new MemoryStream(kvp.Value), kvp.Key));

        var dir = Path.GetDirectoryName(opts.FilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var outFs = new FileStream(opts.FilePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        outFs.Write(hm3w, 0, hm3w.Length);
        var createOpts = new MpqArchiveCreateOptions
        {
            ListFileCreateMode = MpqFileCreateMode.Overwrite,
            AttributesCreateMode = MpqFileCreateMode.None,
            BlockSize = 3,
            HashTableSize = 1024
        };
        using var archive = MpqArchive.Create(outFs, mpqFiles, createOpts, leaveOpen: true);
    }

    private static byte[] BuildW3eBytes(
        NewMapCreationOptions opts, TilesetStarterSpec spec,
        int gridW, int gridH, float offsetX, float offsetY)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("W3E!"));
        bw.Write(11); // version 11 (classic TFT/RoC)
        bw.Write((byte)opts.TilesetChar);
        bw.Write(1); // custom tileset flag
        bw.Write(spec.GroundTiles.Length);
        foreach (var gt in spec.GroundTiles)
            bw.Write(WarcraftBaseDataService.RawcodeToInt(gt));
        bw.Write(spec.CliffTiles.Length);
        foreach (var ct in spec.CliffTiles)
            bw.Write(WarcraftBaseDataService.RawcodeToInt(ct));
        bw.Write(gridW);
        bw.Write(gridH);
        bw.Write(offsetX);
        bw.Write(offsetY);

        int layer = opts.InitialDeepWater ? 0 : Math.Clamp(opts.BaseCliffLayer, 1, 12);
        byte flagsAndTex = opts.InitialDeepWater ? (byte)0x40 : (byte)0x00;
        ushort waterRaw = 8448;
        ushort groundRaw = 8192;

        for (int y = 0; y < gridH; y++)
        {
            for (int x = 0; x < gridW; x++)
            {
                bool isBoundary = x < 4 || x >= gridW - 4 || y < 4 || y >= gridH - 4;
                byte f = isBoundary ? (byte)(flagsAndTex | 0x80) : flagsAndTex;
                byte varByte = (byte)(((x * 7 + y * 13) & 0x03) << 4 | ((x + y) & 0x0F));
                byte cliffAndLayer = (byte)(layer & 0x0F);

                bw.Write(groundRaw);
                bw.Write(waterRaw);
                bw.Write(f);
                bw.Write(varByte);
                bw.Write(cliffAndLayer);
            }
        }
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildWpmBytes(int cellsW, int cellsH)
    {
        int pw = cellsW * 4;
        int ph = cellsH * 4;
        using var ms = new MemoryStream(16 + pw * ph);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("MP3W"));
        bw.Write(0); // version 0
        bw.Write(pw);
        bw.Write(ph);
        bw.Write(new byte[pw * ph]);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildEmptyWtgBytes()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("WTG!"));
        bw.Write(7); // version 7 (TFT)
        bw.Write(1); // 1 default category
        bw.Write(0); // category id
        bw.Write(Encoding.UTF8.GetBytes("Inicialización"));
        bw.Write((byte)0);
        bw.Write(0); // isComment = false
        bw.Write(2); // unknown (2)
        bw.Write(0); // variables count
        bw.Write(0); // triggers count
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildEmptyWctBytes()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(1); // WCT version 1
        bw.Write((byte)0); // custom script comment empty
        bw.Write(0); // custom script header len
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildHm3wHeader(string mapName, uint flags, int maxPlayers)
    {
        var buf = new byte[512];
        buf[0] = (byte)'H';
        buf[1] = (byte)'M';
        buf[2] = (byte)'3';
        buf[3] = (byte)'W';
        // Bytes 4..7 = 0 (unknown)
        var nameBytes = Encoding.UTF8.GetBytes(string.IsNullOrWhiteSpace(mapName) ? "New Map" : mapName);
        int copyLen = Math.Min(nameBytes.Length, 480);
        Buffer.BlockCopy(nameBytes, 0, buf, 8, copyLen);
        int pos = 8 + copyLen;
        buf[pos++] = 0;
        Buffer.BlockCopy(BitConverter.GetBytes(flags), 0, buf, pos, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(maxPlayers), 0, buf, pos + 4, 4);
        return buf;
    }

    private static string BuildStarterMeleeScript(string mapName, string author, float p1X, float p2X)
    {
        string safeName = mapName.Replace("\\", "\\\\").Replace("\"", "\\\"");
        string safeAuthor = author.Replace("\\", "\\\\").Replace("\"", "\\\"");
        return $@"//===========================================================================
// Map: {safeName}
// Author: {safeAuthor}
// Generated by W3 Studio (1.27b)
//===========================================================================

globals
endglobals

function InitGlobals takes nothing returns nothing
endfunction

function CreateRegions takes nothing returns nothing
    local weathereffect we
endfunction

function CreateAllDestructables takes nothing returns nothing
endfunction

function CreateAllItems takes nothing returns nothing
endfunction

function CreateAllUnits takes nothing returns nothing
endfunction

function InitCustomPlayerSlots takes nothing returns nothing
    call SetPlayerStartLocation( Player(0), 0 )
    call SetPlayerColor( Player(0), ConvertPlayerColor(0) )
    call SetPlayerRacePreference( Player(0), RACE_PREF_RANDOM )
    call SetPlayerRaceSelectable( Player(0), true )
    call SetPlayerController( Player(0), MAP_CONTROL_USER )

    call SetPlayerStartLocation( Player(1), 1 )
    call SetPlayerColor( Player(1), ConvertPlayerColor(1) )
    call SetPlayerRacePreference( Player(1), RACE_PREF_RANDOM )
    call SetPlayerRaceSelectable( Player(1), true )
    call SetPlayerController( Player(1), MAP_CONTROL_COMPUTER )
endfunction

function InitCustomTeams takes nothing returns nothing
    call SetPlayerTeam( Player(0), 0 )
    call SetPlayerTeam( Player(1), 0 )
endfunction

function main takes nothing returns nothing
    call SetCameraBounds( -3328.0 + GetCameraMargin(CAMERA_MARGIN_LEFT), -3584.0 + GetCameraMargin(CAMERA_MARGIN_BOTTOM), 3328.0 - GetCameraMargin(CAMERA_MARGIN_RIGHT), 3072.0 - GetCameraMargin(CAMERA_MARGIN_TOP), -3328.0 + GetCameraMargin(CAMERA_MARGIN_LEFT), 3072.0 - GetCameraMargin(CAMERA_MARGIN_TOP), 3328.0 - GetCameraMargin(CAMERA_MARGIN_RIGHT), -3584.0 + GetCameraMargin(CAMERA_MARGIN_BOTTOM) )
    call SetDayNightModels( ""Environment\\DNC\\DNCLordaeron\\DNCLordaeronTerrain\\DNCLordaeronTerrain.mdl"", ""Environment\\DNC\\DNCLordaeron\\DNCLordaeronUnit\\DNCLordaeronUnit.mdl"" )
    call NewSoundEnvironment( ""Default"" )
    call SetAmbientDaySound( ""LordaeronSummerDay"" )
    call SetAmbientNightSound( ""LordaeronSummerNight"" )
    call SetMapMusic( ""Music"", true, 0 )
    call CreateRegions(  )
    call InitBlizzard(  )
    call InitGlobals(  )
    call MeleeStartingVisibility(  )
    call MeleeStartingHeroLimit(  )
    call MeleeGrantHeroItems(  )
    call MeleeStartingResources(  )
    call MeleeStartingUnits(  )
    call MeleeStartingAI(  )
    call MeleeInitVictoryDefeat(  )
endfunction

function config takes nothing returns nothing
    call SetMapName( ""{safeName}"" )
    call SetMapDescription( ""Creado con W3 Studio"" )
    call SetPlayers( 2 )
    call SetTeams( 1 )
    call SetGamePlacement( MAP_PLACEMENT_TEAMS_TOGETHER )
    call DefineStartLocation( 0, {p1X:0.0}, 0.0 )
    call DefineStartLocation( 1, {p2X:0.0}, 0.0 )
    call InitCustomPlayerSlots(  )
    call SetPlayerSlotAvailable( Player(0), MAP_CONTROL_USER )
    call SetPlayerSlotAvailable( Player(1), MAP_CONTROL_COMPUTER )
    call InitGenericPlayerSlots(  )
endfunction
";
    }

    private static void GetTerrainTileColor(string rawcode, int texIdx, out byte r, out byte g, out byte b)
    {
        if (!string.IsNullOrEmpty(rawcode) && rawcode.Length >= 4)
        {
            var suffix = rawcode.Substring(1, 3).ToLowerInvariant();
            if (suffix.Contains("grs")) { r = 46; g = 118; b = 34; return; }
            if (suffix.Contains("grd") || suffix.Contains("vin")) { r = 28; g = 86; b = 24; return; }
            if (suffix.Contains("drt") || suffix.Contains("dro")) { r = 132; g = 96; b = 58; return; }
            if (suffix.Contains("rck") || suffix.Contains("flr")) { r = 116; g = 112; b = 104; return; }
            if (suffix.Contains("lvd")) { r = 98; g = 114; b = 38; return; }
            if (suffix.Contains("snw") || suffix.Contains("ice")) { r = 215; g = 228; b = 238; return; }
        }

        (r, g, b) = (texIdx % 6) switch
        {
            0 => ((byte)128, (byte)94, (byte)58),
            1 => ((byte)108, (byte)82, (byte)52),
            2 => ((byte)48, (byte)118, (byte)36),
            3 => ((byte)112, (byte)110, (byte)104),
            4 => ((byte)28, (byte)88, (byte)24),
            _ => ((byte)68, (byte)108, (byte)42)
        };
    }
}
