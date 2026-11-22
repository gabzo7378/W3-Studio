using System;
using System.Collections.Generic;
using System.IO;
using W3Studio.Models;
using W3Studio.Services;
using Xunit;

namespace W3Studio.Tests;

public class MapRoundtripAndScriptsTests : IDisposable
{
    private readonly string _tempDir;

    public MapRoundtripAndScriptsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "W3StudioMapTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
        }
        catch
        {
            // Ignore cleanup locks
        }
    }

    [Fact]
    public void WriteRegionsW3rAndSyncJass_UpdatesBinaryAndJassCreateRegions()
    {
        var project = new MapProject
        {
            RawMapScript = """
                globals
                endglobals
                function CreateRegions takes nothing returns nothing
                    // old
                endfunction
                function main takes nothing returns nothing
                    call CreateRegions()
                endfunction
                """
        };
        project.Regions.Add(new W3MapRegion
        {
            CreationNumber = 3,
            Name = "Hero Spawn",
            Left = -256f,
            Bottom = -512f,
            Right = 256f,
            Top = 512f,
            WeatherId = WarcraftBaseDataService.RawcodeToInt("RAhr"),
            AmbientSound = "Sound\\Ambient\\Rain.wav",
            ColorR = 64,
            ColorG = 192,
            ColorB = 255
        });

        MapScriptSyncService.SyncRegionsToW3rAndJass(project);

        Assert.True(project.RawMpqFiles.TryGetValue("war3map.w3r", out var w3rBytes));
        Assert.NotNull(w3rBytes);
        Assert.Equal(5, BitConverter.ToInt32(w3rBytes, 0));
        Assert.Equal(1, BitConverter.ToInt32(w3rBytes, 4));
        Assert.Contains("gg_rct_Hero_Spawn", project.RawMapScript);
        Assert.Contains("Rect( -256.0, -512.0, 256.0, 512.0 )", project.RawMapScript);
        Assert.Contains("EnableWeatherEffect", project.RawMapScript);
    }

    [Fact]
    public void WriteCamerasW3cAndParseCameras_RoundtripsClassicCameras()
    {
        var src = new MapProject();
        src.Cameras.Add(new W3MapCamera
        {
            Name = "Intro Cam",
            TargetX = 512f,
            TargetY = -768f,
            ZOffset = 64f,
            Rotation = 90f,
            AngleOfAttack = 304f,
            Distance = 1850f,
            Roll = 0f,
            FieldOfView = 70f,
            FarClip = 5000f,
            NearClip = 100f
        });

        var bytes = MapMpqService.WriteCamerasW3c(src);

        var dst = new MapProject();
        using var ms = new MemoryStream(bytes);
        MapMpqService.ParseCameras(ms, dst);

        Assert.Single(dst.Cameras);
        var c = dst.Cameras[0];
        Assert.Equal("Intro Cam", c.Name);
        Assert.Equal(512f, c.TargetX);
        Assert.Equal(-768f, c.TargetY);
        Assert.Equal(64f, c.ZOffset);
        Assert.Equal(90f, c.Rotation);
        Assert.Equal(304f, c.AngleOfAttack);
        Assert.Equal(1850f, c.Distance);
        Assert.Equal(70f, c.FieldOfView);
    }

    [Fact]
    public void CreateBlankMap_SaveAndLoadRoundtrip_PreservesTerrainRegionsCamerasAndShadows()
    {
        var mapPath = Path.Combine(_tempDir, "TestBlankMap.w3m");
        var baseData = new WarcraftBaseDataService();
        var mpqService = new MapMpqService(baseData);

        MapShadowAndMinimapService.CreateBlankMap(new NewMapCreationOptions
        {
            FilePath = mapPath,
            MapName = "Automated Test Map",
            Author = "Test Suite",
            Description = "Roundtrip test map",
            CellsWidth = 32,
            CellsHeight = 32,
            TilesetChar = 'L',
            BaseCliffLayer = 2
        }, baseData);

        Assert.True(File.Exists(mapPath));

        var loaded = mpqService.LoadMap(mapPath);
        Assert.Equal(33, loaded.Terrain.GridWidth);
        Assert.Equal(33, loaded.Terrain.GridHeight);
        Assert.Equal('L', loaded.Terrain.Tileset);
        Assert.NotNull(loaded.Terrain.RawW3eBytes);
        Assert.NotEmpty(loaded.PlacedUnits); // Initial sloc start location(s)

        // Mutate region, camera & script, save back cleanly
        loaded.Regions.Add(new W3MapRegion
        {
            CreationNumber = 1,
            Name = "Arena Center",
            Left = -384f,
            Bottom = -384f,
            Right = 384f,
            Top = 384f,
            ColorR = 255,
            ColorG = 128,
            ColorB = 0
        });
        loaded.HasRegionEdits = true;

        loaded.Cameras.Add(new W3MapCamera
        {
            Name = "Boss Cam",
            TargetX = 128f,
            TargetY = 256f,
            Distance = 2100f,
            Rotation = 45f,
            AngleOfAttack = 310f,
            FieldOfView = 70f,
            FarClip = 5000f,
            NearClip = 100f
        });
        loaded.HasCameraEdits = true;
        loaded.HasTerrainEdits = true;

        var savedPath = Path.Combine(_tempDir, "TestSavedMap.w3m");
        mpqService.SaveMap(loaded, savedPath);

        var reloaded = mpqService.LoadMap(savedPath);
        Assert.Contains(reloaded.Regions, r => r.Name == "Arena Center");
        Assert.Contains(reloaded.Cameras, c => c.Name == "Boss Cam" && Math.Abs(c.Distance - 2100f) < 0.01f);
        Assert.True(reloaded.RawMpqFiles.ContainsKey("war3map.shd"));
        Assert.Equal(32 * 4 * 32 * 4, reloaded.RawMpqFiles["war3map.shd"].Length);
        Assert.True(reloaded.RawMpqFiles.ContainsKey("war3mapMap.blp"));
        Assert.True(reloaded.RawMpqFiles["war3mapMap.blp"].Length > 100);
    }

    [Fact]
    public void AtomicFileHelper_PreservesOriginalFileWhenWriteFails_AndCreatesBackupOnSuccess()
    {
        var target = Path.Combine(_tempDir, "atomic_test.w3x");
        var originalBytes = new byte[] { 0x48, 0x4D, 0x33, 0x57, 0x11, 0x22, 0x33 };
        File.WriteAllBytes(target, originalBytes);

        // 1. Mid-write failure must leave original intact and clean up temp file
        Assert.Throws<InvalidOperationException>(() =>
            AtomicFileHelper.WriteAtomically(target, fs =>
            {
                fs.Write(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });
                throw new InvalidOperationException("Simulated mid-write crash");
            }, createBackup: true));

        Assert.Equal(originalBytes, File.ReadAllBytes(target));
        Assert.False(File.Exists(target + ".bak"));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

        // 2. Successful write updates target, writes old contents to .bak, leaves no .tmp
        var updatedBytes = new byte[] { 0x48, 0x4D, 0x33, 0x57, 0x99, 0x88, 0x77, 0x66 };
        AtomicFileHelper.WriteAtomically(target, fs => fs.Write(updatedBytes), createBackup: true);

        Assert.Equal(updatedBytes, File.ReadAllBytes(target));
        Assert.Equal(originalBytes, File.ReadAllBytes(target + ".bak"));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
    }

    [Fact]
    public void LoadMap_RecordsLoadWarnings_WhenCorruptObjectSubfileIsPresent()
    {
        var mapPath = Path.Combine(_tempDir, "CorruptSubfileBase.w3m");
        var corruptPath = Path.Combine(_tempDir, "CorruptSubfileSaved.w3m");
        var baseData = new WarcraftBaseDataService();
        var mpqService = new MapMpqService(baseData);

        MapShadowAndMinimapService.CreateBlankMap(new NewMapCreationOptions
        {
            FilePath = mapPath,
            MapName = "Corrupt Subfile Warning Test",
            Author = "Tests",
            CellsWidth = 32,
            CellsHeight = 32,
            TilesetChar = 'L',
            BaseCliffLayer = 2
        }, baseData);

        var loaded = mpqService.LoadMap(mapPath);
        Assert.Empty(loaded.LoadWarnings);

        // Inject a malformed war3map.w3u payload into the map MPQ
        loaded.RawMpqFiles["war3map.w3u"] = new byte[] { 0xFF, 0xFF, 0x00, 0x01 };
        mpqService.SaveMap(loaded, corruptPath);

        var reloaded = mpqService.LoadMap(corruptPath);
        Assert.Contains(reloaded.LoadWarnings, w => w.Contains("war3map.w3u", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void EnsureAndCleanShadowMapShd_NeverSimulatesShadows_PreservesOfficialShd_AndCleansLegacySyntheticDisks()
    {
        var mapPath = Path.Combine(_tempDir, "shadows_authentic.w3m");
        var baseData = new WarcraftBaseDataService();
        MapShadowAndMinimapService.CreateBlankMap(new NewMapCreationOptions
        {
            FilePath = mapPath,
            CellsWidth = 64,
            CellsHeight = 64,
            TilesetChar = 'L',
            BaseCliffLayer = 2
        }, baseData);

        var mpqService = new MapMpqService(baseData);
        var project = mpqService.LoadMap(mapPath);
        project.PlacedUnits.Clear();
        project.PlacedDoodads.Clear();

        project.PlacedUnits.Add(new W3PlacedUnit { Rawcode = "ngol", CreationNumber = 1, PlayerId = 15, X = -512f, Y = -512f, IsBuilding = true, Scale = 1f });
        project.PlacedUnits.Add(new W3PlacedUnit { Rawcode = "htow", CreationNumber = 2, PlayerId = 0, X = 0f, Y = -512f, IsBuilding = true, Scale = 1f });
        project.PlacedDoodads.Add(new W3PlacedDoodad { Rawcode = "LTlt", CreationNumber = 12, X = 512f, Y = 512f, IsDestructible = true, Life = 100, Scale = 1f });

        // 1. GenerateShadowMapShd produces a 100% clean, unsimulated buffer (all 0x00)
        var cleanShd = MapShadowAndMinimapService.GenerateShadowMapShd(project);
        int shdW = (project.Terrain.GridWidth - 1) * 4;
        int shdH = (project.Terrain.GridHeight - 1) * 4;
        Assert.Equal(shdW * shdH, cleanShd.Length);
        Assert.All(cleanShd, b => Assert.Equal(0, b));

        // 2. An authentic official war3map.shd (e.g. cliff shadow away from buildings/trees) is preserved intact on Save
        var officialShd = new byte[shdW * shdH];
        officialShd[20 * shdW + 20] = 0xFF;
        officialShd[20 * shdW + 21] = 0xFF;
        project.RawMpqFiles["war3map.shd"] = officialShd;
        project.HasUnitDoodadEdits = true;
        mpqService.SaveMap(project, mapPath);

        var reloaded = mpqService.LoadMap(mapPath);
        Assert.Equal(0xFF, reloaded.RawMpqFiles["war3map.shd"][20 * shdW + 20]);
        Assert.Equal(0xFF, reloaded.RawMpqFiles["war3map.shd"][20 * shdW + 21]);

        // 3. A legacy tainted war3map.shd (with solid 0xFF disks stamped at (u.X + 36, u.Y + 36) under buildings) is automatically healed to 0x00
        var taintedShd = new byte[shdW * shdH];
        void StampLegacyCircle(float wx, float wy, float rad)
        {
            for (int sy = 0; sy < shdH; sy++)
            {
                float py = reloaded.Terrain.OffsetY + (sy + 0.5f) * 32f;
                for (int sx = 0; sx < shdW; sx++)
                {
                    float px = reloaded.Terrain.OffsetX + (sx + 0.5f) * 32f;
                    if ((px - wx) * (px - wx) + (py - wy) * (py - wy) <= rad * rad)
                        taintedShd[sy * shdW + sx] = 0xFF;
                }
            }
        }
        StampLegacyCircle(-512f + 36f, -512f + 36f, 160f);
        StampLegacyCircle(0f + 36f, -512f + 36f, 160f);

        Assert.True(MapShadowAndMinimapService.IsSimulatedShdGeneratedByW3Studio(reloaded, taintedShd, shdW, shdH));
        reloaded.RawMpqFiles["war3map.shd"] = taintedShd;
        MapShadowAndMinimapService.EnsureAndCleanShadowMapShd(reloaded);
        Assert.All(reloaded.RawMpqFiles["war3map.shd"], b => Assert.Equal(0, b));
    }

    [Fact]
    public void MinimapRenderService_ClustersCreepCamps_AndRendersDynamicGoldMinesNeutralBuildingsAndStartLocations()
    {
        var mapPath = Path.Combine(_tempDir, "minimap_dynamic.w3m");
        var baseData = new WarcraftBaseDataService();
        MapShadowAndMinimapService.CreateBlankMap(new NewMapCreationOptions
        {
            FilePath = mapPath,
            CellsWidth = 64,
            CellsHeight = 64,
            TilesetChar = 'L',
            BaseCliffLayer = 2
        }, baseData);

        var mpqService = new MapMpqService(baseData);
        var project = mpqService.LoadMap(mapPath);
        project.PlacedUnits.Clear();

        var baseTerrainPixels = MinimapRenderService.BuildMinimapPixels256(
            project, baseData, null, showDoodads: true, showUnits: false, showNeutralBuildings: false, showCreepCamps: false);

        // Add Gold Mine, Mercenary Camp (neutral building), Player 1 Red Start Location, Player 1 Barracks,
        // and 3 distinct Creep Camps: Weak (lvl 4), Medium (lvl 14), Strong (lvl 25)
        project.PlacedUnits.Add(new W3PlacedUnit { Rawcode = "ngol", CreationNumber = 1, PlayerId = 15, X = -1500f, Y = 1500f, IsBuilding = true });
        project.PlacedUnits.Add(new W3PlacedUnit { Rawcode = "nmer", CreationNumber = 2, PlayerId = 15, X = 0f, Y = 0f, IsBuilding = true });
        project.PlacedUnits.Add(new W3PlacedUnit { Rawcode = "sloc", CreationNumber = 3, PlayerId = 0, X = 1500f, Y = 1500f });
        project.PlacedUnits.Add(new W3PlacedUnit { Rawcode = "hbar", CreationNumber = 4, PlayerId = 0, X = 1200f, Y = 1200f, IsBuilding = true });

        // Weak camp (total level 6) near (-1500, -1500)
        project.PlacedUnits.Add(new W3PlacedUnit { Rawcode = "ngno", CreationNumber = 10, PlayerId = 12, X = -1500f, Y = -1500f, Level = 3 });
        project.PlacedUnits.Add(new W3PlacedUnit { Rawcode = "ngno", CreationNumber = 11, PlayerId = 12, X = -1420f, Y = -1480f, Level = 3 });

        // Medium camp (total level 14) near (0, -1500)
        project.PlacedUnits.Add(new W3PlacedUnit { Rawcode = "nogr", CreationNumber = 12, PlayerId = 12, X = 0f, Y = -1500f, Level = 7 });
        project.PlacedUnits.Add(new W3PlacedUnit { Rawcode = "nogr", CreationNumber = 13, PlayerId = 12, X = 80f, Y = -1500f, Level = 7 });

        // Strong camp (total level 24) near (1500, -1500)
        project.PlacedUnits.Add(new W3PlacedUnit { Rawcode = "nrdr", CreationNumber = 14, PlayerId = 12, X = 1500f, Y = -1500f, Level = 12 });
        project.PlacedUnits.Add(new W3PlacedUnit { Rawcode = "nrdr", CreationNumber = 15, PlayerId = 12, X = 1560f, Y = -1460f, Level = 12 });

        var camps = MinimapRenderService.ComputeCreepCamps(project, baseData);
        Assert.Equal(3, camps.Count);
        Assert.Contains(camps, c => c.Strength == CreepCampStrength.Weak && c.TotalLevel == 6);
        Assert.Contains(camps, c => c.Strength == CreepCampStrength.Medium && c.TotalLevel == 14);
        Assert.Contains(camps, c => c.Strength == CreepCampStrength.Strong && c.TotalLevel == 24);

        var overlayPixels = MinimapRenderService.BuildMinimapPixels256(
            project, baseData, null, showDoodads: true, showUnits: true, showNeutralBuildings: true, showCreepCamps: true);

        Assert.Equal(256 * 256 * 4, overlayPixels.Length);

        int changedPixels = 0;
        for (int i = 0; i < overlayPixels.Length; i += 4)
        {
            if (overlayPixels[i] != baseTerrainPixels[i] ||
                overlayPixels[i + 1] != baseTerrainPixels[i + 1] ||
                overlayPixels[i + 2] != baseTerrainPixels[i + 2])
            {
                changedPixels++;
            }
        }
        Assert.True(changedPixels > 80, $"Expected dynamic minimap overlays to paint >80 pixels, got {changedPixels}");
    }
}
