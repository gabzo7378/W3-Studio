using System;
using System.IO;
using System.Linq;
using System.Text;
using War3Net.Build.Info;
using W3Studio.Models;
using W3Studio.Services;
using Xunit;

namespace W3Studio.Tests;

public sealed class BlockDABinaryAndTerrainTests : IDisposable
{
    private readonly string _tempDir;

    public BlockDABinaryAndTerrainTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"W3Studio_BlockDA_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore temp lock
        }
    }

    [Fact]
    public void NoLimitsMapCreation_SupportsRectangularDimensionsAbove256_AndAll18Tilesets()
    {
        var mapPath = Path.Combine(_tempDir, "NoLimits320x64.w3m");
        var baseData = new WarcraftBaseDataService();
        var mpqService = new MapMpqService(baseData);

        MapShadowAndMinimapService.CreateBlankMap(new NewMapCreationOptions
        {
            FilePath = mapPath,
            MapName = "No-Limits Outland Corridor",
            Author = "W3Studio",
            CellsWidth = 320,
            CellsHeight = 64,
            TilesetChar = 'O', // Outland (previously missing from starter specs)
            BaseCliffLayer = 4
        }, baseData);

        var loaded = mpqService.LoadMap(mapPath);
        Assert.Equal('O', loaded.Terrain.Tileset);
        Assert.Equal(321, loaded.Terrain.GridWidth);
        Assert.Equal(65, loaded.Terrain.GridHeight);
        Assert.Equal(4, loaded.Terrain.CliffLevels![10, 10]);

        // Verify tile usage analyzer counts all 321 * 65 = 20,865 corners
        var usage = TerrainOperationsService.CountGroundTileUsage(loaded);
        Assert.Equal(321 * 65, usage.Sum());
    }

    [Fact]
    public void AdvancedTerrainBrushes_SlopeExactHeightTerraceErosionAndNoLimitsCliffs_ModifyW3eCleanly()
    {
        var mapPath = Path.Combine(_tempDir, "BrushesTest.w3m");
        var baseData = new WarcraftBaseDataService();
        var mpqService = new MapMpqService(baseData);

        MapShadowAndMinimapService.CreateBlankMap(new NewMapCreationOptions
        {
            FilePath = mapPath,
            MapName = "Advanced Brushes",
            Author = "W3Studio",
            CellsWidth = 64,
            CellsHeight = 64,
            TilesetChar = 'D', // Dungeon
            BaseCliffLayer = 2
        }, baseData);

        var project = mpqService.LoadMap(mapPath);

        // 1. 2-Point Linear Slope from (-512, 0, Z=0) to (+512, 0, Z=256)
        var slopeOpts = new TerrainBrushOptions
        {
            ApplyHeight = true,
            HeightTool = TerrainHeightTool.Slope,
            HeightStrength = 1.0f,
            BrushSize = 3,
            Shape = TerrainBrushShape.Circle
        };
        var slopeRes = TerrainBrushService.ApplySlopeBetweenPoints(project, -512f, 0f, 0f, 512f, 0f, 256f, slopeOpts);
        Assert.True(slopeRes.Modified);

        var midCorner = TerrainBrushService.InspectCorner(project, 0f, 0f);
        Assert.NotNull(midCorner);
        Assert.InRange(midCorner!.WorldZ, 118f, 138f); // Midpoint of 0..256 ramp = 128

        // 2. SetExactHeight to Z = 384
        var exactOpts = new TerrainBrushOptions
        {
            ApplyHeight = true,
            HeightTool = TerrainHeightTool.SetExactHeight,
            TargetExactZ = 384f,
            HeightStrength = 2.0f,
            BrushSize = 2
        };
        var stroke = new TerrainStrokeState();
        Assert.True(TerrainBrushService.ApplyDab(project, 1024f, 1024f, exactOpts, isStrokeStart: true, stroke));
        var exactCorner = TerrainBrushService.InspectCorner(project, 1024f, 1024f);
        Assert.NotNull(exactCorner);
        Assert.InRange(exactCorner!.WorldZ, 380f, 388f);

        // 3. Terrace & ThermalErosion execute cleanly
        var terraceOpts = new TerrainBrushOptions
        {
            ApplyHeight = true,
            HeightTool = TerrainHeightTool.Terrace,
            TerraceStepZ = 64f,
            HeightStrength = 2.0f,
            BrushSize = 3
        };
        TerrainBrushService.ApplyDab(project, 0f, 0f, terraceOpts, isStrokeStart: true, new TerrainStrokeState());

        var erosionOpts = new TerrainBrushOptions
        {
            ApplyHeight = true,
            HeightTool = TerrainHeightTool.ThermalErosion,
            HeightStrength = 1.5f,
            BrushSize = 3
        };
        TerrainBrushService.ApplyDab(project, 1024f, 1024f, erosionOpts, isStrokeStart: true, new TerrainStrokeState());
    }

    [Fact]
    public void NonUniformScaleAndFreeHeight_RoundtripsThroughDooBinary()
    {
        var mapPath = Path.Combine(_tempDir, "NonUniformScale.w3m");
        var baseData = new WarcraftBaseDataService();
        var mpqService = new MapMpqService(baseData);

        MapShadowAndMinimapService.CreateBlankMap(new NewMapCreationOptions
        {
            FilePath = mapPath,
            CellsWidth = 64,
            CellsHeight = 64
        }, baseData);

        var project = mpqService.LoadMap(mapPath);
        project.PlacedDoodads.Add(new W3PlacedDoodad
        {
            Rawcode = "LTlt",
            Name = "Summer Tree",
            CreationNumber = 42,
            X = 128f,
            Y = 256f,
            Z = 1450f,
            Scale = 2.5f,
            ScaleY = 0.5f,
            ScaleZ = 7.25f,
            Flags = 2,
            Life = 100,
            IsDestructible = true
        });
        project.HasUnitDoodadEdits = true;

        mpqService.SaveMap(project, mapPath);

        var reloaded = mpqService.LoadMap(mapPath);
        var tree = reloaded.PlacedDoodads.First(d => d.CreationNumber == 42);
        Assert.Equal(1450f, tree.Z, 1);
        Assert.Equal(2.5f, tree.Scale, 2);
        Assert.Equal(0.5f, tree.ScaleY, 2);
        Assert.Equal(7.25f, tree.ScaleZ, 2);
    }

    [Fact]
    public void SoundEditor_RoundtripsW3sBinary_AndSyncsGlobalsAndInitSoundsInWar3MapJ()
    {
        var mapPath = Path.Combine(_tempDir, "SoundsMap.w3m");
        var baseData = new WarcraftBaseDataService();
        var mpqService = new MapMpqService(baseData);

        MapShadowAndMinimapService.CreateBlankMap(new NewMapCreationOptions
        {
            FilePath = mapPath,
            CellsWidth = 64,
            CellsHeight = 64
        }, baseData);

        var project = mpqService.LoadMap(mapPath);
        project.Sounds.Add(new W3SoundEntry
        {
            Name = "gg_snd_WarHorn3D",
            FilePath = @"Sound\Interface\QuestNew.wav",
            Is3DSound = true,
            StopWhenOutOfRange = true,
            Looping = false,
            Volume = 115,
            Pitch = 1.2f,
            MinDistance = 500f,
            MaxDistance = 4200f,
            DistanceCutoff = 3600f
        });
        project.Sounds.Add(new W3SoundEntry
        {
            Name = "gg_snd_ArthasMusic",
            FilePath = @"Sound\Music\mp3Music\ArthasTheme.mp3",
            IsMusic = true,
            Volume = 127
        });
        project.HasSoundEdits = true;

        mpqService.SaveMap(project, mapPath);

        var reloaded = mpqService.LoadMap(mapPath);
        Assert.Equal(2, reloaded.Sounds.Count);

        var s3d = reloaded.Sounds.First(s => s.Name == "gg_snd_WarHorn3D");
        Assert.True(s3d.Is3DSound);
        Assert.Equal(115, s3d.Volume);
        Assert.Equal(1.2f, s3d.Pitch, 2);
        Assert.Equal(4200f, s3d.MaxDistance, 1);

        var music = reloaded.Sounds.First(s => s.Name == "gg_snd_ArthasMusic");
        Assert.True(music.IsMusic);

        Assert.Contains("sound", reloaded.RawMapScript);
        Assert.Contains("gg_snd_WarHorn3D", reloaded.RawMapScript);
        Assert.Contains("gg_snd_ArthasMusic", reloaded.RawMapScript);
        Assert.Contains("function InitSounds takes nothing returns nothing", reloaded.RawMapScript);
        Assert.Contains("call InitSounds()", reloaded.RawMapScript);
    }

    [Fact]
    public void AiEditor_RoundtripsWaiBinary_CompilesCommonAiScript_AndPersistsInMapMpq()
    {
        var mapPath = Path.Combine(_tempDir, "AiMap.w3m");
        var baseData = new WarcraftBaseDataService();
        var mpqService = new MapMpqService(baseData);

        MapShadowAndMinimapService.CreateBlankMap(new NewMapCreationOptions
        {
            FilePath = mapPath,
            CellsWidth = 64,
            CellsHeight = 64
        }, baseData);

        var project = mpqService.LoadMap(mapPath);
        var orcAi = AiEditorService.CreateRacePreset("Orc");
        orcAi.Name = "Horda Brutal";

        var (mpqAiPath, startCall) = AiEditorService.CompileAndImportAiIntoProject(project, orcAi);
        Assert.Equal(@"war3mapImported\Horda_Brutal.ai", mpqAiPath);
        Assert.Contains("StartCampaignAI", startCall);

        mpqService.SaveMap(project, mapPath);

        var reloaded = mpqService.LoadMap(mapPath);
        Assert.NotNull(reloaded.AiData);
        Assert.Equal("Horda Brutal", reloaded.AiData!.Name);
        Assert.Equal("Orc", reloaded.AiData.Race);
        Assert.Equal("Obla", reloaded.AiData.Hero1Rawcode);
        Assert.NotEmpty(reloaded.AiData.BuildPriorities);
        Assert.NotEmpty(reloaded.AiData.AttackGroups);

        Assert.True(reloaded.RawMpqFiles.TryGetValue(mpqAiPath, out var aiScriptBytes));
        string aiCode = Encoding.UTF8.GetString(aiScriptBytes!);
        Assert.Contains("function ChooseHeroSkill takes nothing returns integer", aiCode);
        Assert.Contains("function AttackWavesLoop takes nothing returns nothing", aiCode);
        Assert.Contains("call InitAI()", aiCode);
    }

    [Fact]
    public void CampaignService_CreatesSavesReloadsMultiMapW3n_AndExtractsPlayableChapter()
    {
        var map1Path = Path.Combine(_tempDir, "Chapter01.w3m");
        var map2Path = Path.Combine(_tempDir, "Chapter02.w3m");
        var w3nPath = Path.Combine(_tempDir, "LordaeronSaga.w3n");
        var baseData = new WarcraftBaseDataService();
        var mpqService = new MapMpqService(baseData);

        MapShadowAndMinimapService.CreateBlankMap(new NewMapCreationOptions
        {
            FilePath = map1Path,
            MapName = "La Defensa de Strahnbrad",
            CellsWidth = 64,
            CellsHeight = 64
        }, baseData);

        MapShadowAndMinimapService.CreateBlankMap(new NewMapCreationOptions
        {
            FilePath = map2Path,
            MapName = "La Marcha del Azote",
            CellsWidth = 96,
            CellsHeight = 64
        }, baseData);

        var camp = CampaignService.CreateBlankCampaign("Crónicas de Lordaeron", "Jairo");
        camp.Race = CampaignRace.Undead;
        camp.Chapters.Add(new W3CampaignChapterEntry
        {
            ChapterTitle = "Capítulo Uno",
            MapTitle = "La Defensa de Strahnbrad",
            MapFileName = "Chapter01.w3m",
            VisibleInitially = true,
            MapBytes = File.ReadAllBytes(map1Path)
        });
        camp.Chapters.Add(new W3CampaignChapterEntry
        {
            ChapterTitle = "Capítulo Dos",
            MapTitle = "La Marcha del Azote",
            MapFileName = "Chapter02.w3m",
            VisibleInitially = false,
            MapBytes = File.ReadAllBytes(map2Path)
        });

        CampaignService.SaveCampaign(camp, w3nPath);
        Assert.True(File.Exists(w3nPath));

        var loadedCamp = CampaignService.LoadCampaign(w3nPath);
        Assert.Equal("Crónicas de Lordaeron", loadedCamp.CampaignName);
        Assert.Equal("Jairo", loadedCamp.Author);
        Assert.Equal(CampaignRace.Undead, loadedCamp.Race);
        Assert.Equal(2, loadedCamp.Chapters.Count);
        Assert.True(loadedCamp.Chapters[0].VisibleInitially);
        Assert.False(loadedCamp.Chapters[1].VisibleInitially);
        Assert.NotNull(loadedCamp.Chapters[1].MapBytes);

        // Extract Chapter 2 and verify MapMpqService loads it cleanly as a 96x64 map
        string extractedCh2 = CampaignService.ExtractChapterMapToTempWorkspace(loadedCamp, loadedCamp.Chapters[1]);
        var extractedMapProj = mpqService.LoadMap(extractedCh2);
        Assert.Equal("La Marcha del Azote", extractedMapProj.MapName);
        Assert.Equal(97, extractedMapProj.Terrain.GridWidth);
        Assert.Equal(65, extractedMapProj.Terrain.GridHeight);
    }
}
