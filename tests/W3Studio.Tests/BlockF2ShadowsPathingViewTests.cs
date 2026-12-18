using System;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Text;
using W3Studio.Models;
using W3Studio.Services;
using Xunit;

namespace W3Studio.Tests;

public sealed class BlockF2ShadowsPathingViewTests
{
    private static string ResolveW3StudioSrcDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "W3Studio");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("No se encontró la carpeta src/W3Studio.");
    }

    private static string? FindNodeExecutable()
    {
        foreach (var candidate in new[] { @"C:\Program Files\nodejs\node.exe", "node" })
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = candidate,
                    Arguments = "--version",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                if (p != null)
                {
                    p.WaitForExit(3000);
                    if (p.ExitCode == 0) return candidate;
                }
            }
            catch { }
        }
        return null;
    }

    private static MapProject CreateTestTerrainProject(int cellsW, int cellsH)
    {
        int gw = cellsW + 1;
        int gh = cellsH + 1;
        var project = new MapProject
        {
            MapName = "F2 Shadow Test"
        };
        project.Terrain.Tileset = 'L';
        project.Terrain.GridWidth = gw;
        project.Terrain.GridHeight = gh;
        project.Terrain.OffsetX = -(cellsW * 128f) * 0.5f;
        project.Terrain.OffsetY = -(cellsH * 128f) * 0.5f;
        project.Terrain.GroundHeights = new float[gw, gh];
        project.Terrain.WaterDepths = new float[gw, gh];
        project.Terrain.TextureIndices = new byte[gw, gh];
        project.Terrain.CliffLevels = new byte[gw, gh];
        project.Terrain.WaterFlags = new bool[gw, gh];
        project.Terrain.RampFlags = new bool[gw, gh];
        for (int y = 0; y < gh; y++)
            for (int x = 0; x < gw; x++)
                project.Terrain.CliffLevels[x, y] = 2;
        return project;
    }

    private static byte[] BuildMinimalMdxBoxMesh(float halfW, float height)
    {
        // Minimal valid binary MDLX with a single GEOS containing a vertical 2-triangle quad facing the sun
        using var geosMs = new MemoryStream();
        using var gbw = new BinaryWriter(geosMs, Encoding.ASCII, leaveOpen: true);

        Vector3[] verts =
        {
            new(-halfW, -halfW, 0f),
            new( halfW,  halfW, 0f),
            new( halfW,  halfW, height),
            new(-halfW, -halfW, height),
            new(-halfW,  halfW, 0f),
            new( halfW, -halfW, 0f),
            new( halfW, -halfW, height),
            new(-halfW,  halfW, height),
        };
        ushort[] indices = { 0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7 };

        gbw.Write(0); // placeholder geosSize
        gbw.Write(Encoding.ASCII.GetBytes("VRTX"));
        gbw.Write(verts.Length);
        foreach (var v in verts) { gbw.Write(v.X); gbw.Write(v.Y); gbw.Write(v.Z); }
        gbw.Write(Encoding.ASCII.GetBytes("PVTX"));
        gbw.Write(indices.Length);
        foreach (var idx in indices) gbw.Write(idx);
        gbw.Flush();

        var geosBytes = geosMs.ToArray();
        BitConverter.GetBytes(geosBytes.Length).CopyTo(geosBytes, 0);

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("MDLX"));
        bw.Write(Encoding.ASCII.GetBytes("GEOS"));
        bw.Write(geosBytes.Length);
        bw.Write(geosBytes);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildMinimalDncLightMdx(Quaternion q)
    {
        using var nodeMs = new MemoryStream();
        using var nbw = new BinaryWriter(nodeMs, Encoding.ASCII, leaveOpen: true);
        nbw.Write(0); // nodeSize placeholder
        nbw.Write(new byte[80]); // name
        nbw.Write(0); // objectId
        nbw.Write(-1); // parentId
        nbw.Write(0); // flags
        nbw.Write(Encoding.ASCII.GetBytes("KGRT"));
        nbw.Write(1); // keyCount
        nbw.Write(0); // interp None
        nbw.Write(-1); // globalSeq
        nbw.Write(0); // time
        nbw.Write(q.X); nbw.Write(q.Y); nbw.Write(q.Z); nbw.Write(q.W);
        nbw.Flush();
        var nodeBytes = nodeMs.ToArray();
        BitConverter.GetBytes(nodeBytes.Length).CopyTo(nodeBytes, 0);

        using var lightMs = new MemoryStream();
        using var lbw = new BinaryWriter(lightMs, Encoding.ASCII, leaveOpen: true);
        lbw.Write(0); // lightSize placeholder
        lbw.Write(nodeBytes);
        lbw.Write(1); // directional light
        lbw.Write(0f); lbw.Write(0f); // atten
        lbw.Write(1f); lbw.Write(1f); lbw.Write(1f); lbw.Write(1f); // color + intensity
        lbw.Write(0.3f); lbw.Write(0.3f); lbw.Write(0.3f); lbw.Write(0.5f); // ambColor + ambIntensity
        lbw.Flush();
        var lightBytes = lightMs.ToArray();
        BitConverter.GetBytes(lightBytes.Length).CopyTo(lightBytes, 0);

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("MDLX"));
        bw.Write(Encoding.ASCII.GetBytes("LITE"));
        bw.Write(lightBytes.Length);
        bw.Write(lightBytes);
        bw.Flush();
        return ms.ToArray();
    }

    [Fact]
    public void CalculateShadowMapShd_RaymarchesCliffs_RaycastsMdxDoodads_AndNeverBakesPlacedUnits()
    {
        var project = CreateTestTerrainProject(32, 32);

        // 1. Raise a cliff plateau on the SW quadrant so Lordaeron SW sun casts shadow onto NE lowland
        for (int y = 4; y <= 10; y++)
            for (int x = 4; x <= 10; x++)
                project.Terrain.CliffLevels![x, y] = 4; // +256 world units

        // 2. Add a static doodad with a real MDX GEOS pillar mesh in the SE quadrant
        const string pillarPath = @"Doodads\Custom\TestPillar.mdx";
        project.RawMpqFiles[pillarPath] = BuildMinimalMdxBoxMesh(40f, 320f);
        var doodEntry = new W3ObjectEntry
        {
            Rawcode = "D001",
            BaseRawcode = "LOtr",
            Category = W3ObjectCategory.Doodads
        };
        doodEntry.Fields.Add(new W3ObjectField { FieldId = "dfil", RawValue = pillarPath });
        doodEntry.Fields.Add(new W3ObjectField { FieldId = "dshd", RawValue = "1" });
        project.Objects.Add(doodEntry);

        project.PlacedDoodads.Add(new W3PlacedDoodad
        {
            Rawcode = "D001",
            CreationNumber = 1,
            X = 640f,
            Y = -640f,
            Z = 0f,
            AngleRadians = 0f,
            Scale = 1f,
            ScaleY = 1f,
            ScaleZ = 1f,
            Flags = 2,
            Life = 100
        });

        // 3. Place a live building unit in the open NW quadrant — must NEVER be baked into war3map.shd
        project.PlacedUnits.Add(new W3PlacedUnit
        {
            Rawcode = "htow",
            CreationNumber = 2,
            X = -1024f,
            Y = 1024f,
            Z = 0f,
            IsBuilding = true
        });

        var shd = MapShadowAndMinimapService.CalculateShadowMapShd(project, baseData: null, blpService: null, out var stats);

        Assert.Equal(32 * 4 * 32 * 4, shd.Length);
        Assert.True(stats.TerrainShadowedSubcells > 0, "Cliff plateau must cast real directional terrain shadows.");
        Assert.Equal(1, stats.DoodadMeshCount);
        Assert.True(stats.ShadowedSubcells > stats.TerrainShadowedSubcells, "MDX doodad geometry must cast additional shadow subcells.");
        Assert.All(shd, b => Assert.True(b == 0x00 || b == 0xFF, "war3map.shd must remain a strict 1-bit mask (0x00 or 0xFF)."));

        // Verify live building area in open NW quadrant has zero baked shadows (0x00)
        int bSx = (int)MathF.Floor((-1024f - project.Terrain.OffsetX) / 32f);
        int bSy = (int)MathF.Floor((1024f - project.Terrain.OffsetY) / 32f);
        int buildingAreaShadowed = 0;
        for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
                if (shd[(bSy + dy) * stats.Width + (bSx + dx)] == 0xFF)
                    buildingAreaShadowed++;
        Assert.Equal(0, buildingAreaShadowed);
    }

    [Fact]
    public void ExtractDncSunDirection_ParsesBinaryMdxLiteKgrtQuaternion()
    {
        // Rotate +Z by 45 deg around Y -> (+0.7071, 0, +0.7071)
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 4f);
        var mdx = BuildMinimalDncLightMdx(q);

        var dir = MapShadowAndMinimapService.ExtractDncSunDirection(mdx);
        Assert.True(dir.HasValue);
        Assert.InRange(dir!.Value.X, 0.69f, 0.72f);
        Assert.InRange(dir.Value.Y, -0.02f, 0.02f);
        Assert.InRange(dir.Value.Z, 0.69f, 0.72f);
    }

    [Fact]
    public void MapViewerAndMainWindow_WirePathing3D_ViewMenuParity_AndCalculateShadows()
    {
        var srcDir = ResolveW3StudioSrcDir();
        var fixesJs = File.ReadAllText(Path.Combine(srcDir, "WebResources", "map_viewer_fixes.js"));
        var viewerJs = File.ReadAllText(Path.Combine(srcDir, "WebResources", "map_viewer.js"));
        var mainXaml = File.ReadAllText(Path.Combine(srcDir, "MainWindow.xaml"));
        var mainCs = File.ReadAllText(Path.Combine(srcDir, "MainWindow.xaml.cs"));
        var viewportCs = File.ReadAllText(Path.Combine(srcDir, "Controls", "WorldMap3DViewportControl.xaml.cs"));

        // 2D canvas pathing dots removed; replaced by coplanar 3D WebGL PathingOverlay3D
        Assert.DoesNotContain("function drawPathingOverlay", viewerJs);
        Assert.Contains("class PathingOverlay3D", fixesJs);
        Assert.Contains("proto.reloadShadowMapBytes", fixesJs);
        Assert.Contains("proto.setViewOptions", fixesJs);

        // WE 1.27b View menu & Calculate Shadows and Save Map wiring
        Assert.Contains("BtnCalculateShadowsAndSave_Click", mainXaml);
        Assert.Contains("BtnGameViewSettings_Click", mainXaml);
        Assert.Contains("MenuLockGameView", mainXaml);
        Assert.Contains("MenuCycleTerrainMode", mainXaml);
        Assert.Contains("MenuToggleLighting", mainXaml);
        Assert.Contains("MenuToggleFog", mainXaml);
        Assert.Contains("MenuToggleShadows", mainXaml);
        Assert.Contains("MenuToggleWater", mainXaml);
        Assert.Contains("MenuToggleSky", mainXaml);
        Assert.Contains("CalculateShadowMapShd", mainCs);
        Assert.Contains("ReloadShadowMap", viewportCs);
        Assert.Contains("ApplyGameViewSettings", viewportCs);
        Assert.Contains("SetViewOptions", viewportCs);

        var node = FindNodeExecutable();
        if (node != null)
        {
            foreach (var rel in new[] { "map_viewer_fixes.js", "map_viewer.js" })
            {
                var pPath = Path.Combine(srcDir, "WebResources", rel);
                using var chk = Process.Start(new ProcessStartInfo
                {
                    FileName = node,
                    Arguments = $"--check \"{pPath}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardError = true
                });
                Assert.NotNull(chk);
                var err = chk!.StandardError.ReadToEnd();
                chk.WaitForExit(10000);
                Assert.True(chk.ExitCode == 0, $"Syntax check failed for {rel}: {err}");
            }
        }
    }
}
