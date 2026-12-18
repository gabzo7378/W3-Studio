using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Media;
using War3Net.Build.Info;
using War3Net.Build.Object;
using W3Studio.Models;
using W3Studio.Services;
using Xunit;

namespace W3Studio.Tests;

public sealed class BlockCEWorkflowTests : IDisposable
{
    private readonly string _tempDir;

    public BlockCEWorkflowTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"W3Studio_BlockCE_{Guid.NewGuid():N}");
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
            // Ignore temp cleanup lock
        }
    }

    [Fact]
    public void TestMapRunner_BuildPlayerRemappedTestCopy_RemapsW3iAndConfigWithoutModifyingOriginalMap()
    {
        var srcMapPath = Path.Combine(_tempDir, "OriginalSource.w3m");
        var testCopyPath = Path.Combine(_tempDir, "WorldEditTestMap.w3m");
        var baseData = new WarcraftBaseDataService();
        var mpqService = new MapMpqService(baseData);

        MapShadowAndMinimapService.CreateBlankMap(new NewMapCreationOptions
        {
            FilePath = srcMapPath,
            MapName = "Test As Any Player",
            Author = "W3Studio",
            CellsWidth = 32,
            CellsHeight = 32,
            TilesetChar = 'L',
            BaseCliffLayer = 2
        }, baseData);

        byte[] originalBytesBefore = File.ReadAllBytes(srcMapPath);

        // Remap temporary test copy so tester plays as Player 4 (Purple, 0-based slot = 3)
        TestMapRunnerService.BuildPlayerRemappedTestCopy(srcMapPath, testCopyPath, targetPlayerSlot: 3);

        // 1. Source map must be byte-for-byte untouched
        Assert.Equal(originalBytesBefore, File.ReadAllBytes(srcMapPath));

        // 2. Temporary test copy must set Player(3) as the SOLE User slot and convert Player(0) to Computer
        var remappedProject = mpqService.LoadMap(testCopyPath);
        Assert.NotNull(remappedProject.MapInfo);

        var info = remappedProject.MapInfo!;
        Assert.True(info.MapFlags.HasFlag(MapFlags.UseCustomForces));
        Assert.True(info.MapFlags.HasFlag(MapFlags.FixedPlayerSettingsForCustomForces));

        var userPlayers = info.Players.Where(p => p.Controller == PlayerController.User).ToList();
        Assert.Single(userPlayers);
        Assert.Equal(3, userPlayers[0].Id);

        var player0 = info.Players.FirstOrDefault(p => p.Id == 0);
        if (player0 != null)
            Assert.Equal(PlayerController.Computer, player0.Controller);

        // 3. war3map.j InitCustomPlayerSlots/config() must reflect Player(3) = MAP_CONTROL_USER with valid WC3 natives (never invalid SetPlayerSlotState)
        Assert.Matches(@"SetPlayerController\s*\(\s*Player\s*\(\s*3\s*\)\s*,\s*MAP_CONTROL_USER\s*\)", remappedProject.RawMapScript);
        Assert.DoesNotContain("SetPlayerSlotState", remappedProject.RawMapScript);
        Assert.DoesNotMatch(@"SetPlayerController\s*\(\s*Player\s*\(\s*0\s*\)\s*,\s*MAP_CONTROL_USER\s*\)", remappedProject.RawMapScript);
    }

    [Fact]
    public void SmartRawcodeGenerator_PreservesCaseSensitivity_AndStepsBase36Series()
    {
        // 'H000' (Hero) used must NOT block 'h000' (normal unit) because WC3 4-byte rawcodes are case-sensitive
        var used = new HashSet<string>(new[] { "H000", "A008", "A00B" }, StringComparer.Ordinal);

        Assert.Equal("h000", ObjectEditorHelper.GenerateNextFreeRawcode('h', used));
        Assert.Equal("H001", ObjectEditorHelper.GenerateNextFreeRawcode('H', used));

        // Base-36 series stepping: A008 -> A009 -> A00A -> skips A00B -> A00C
        string step1 = ObjectEditorHelper.GenerateNextInSeriesRawcode("A008", 'A', used);
        Assert.Equal("A009", step1);

        string step2 = ObjectEditorHelper.GenerateNextInSeriesRawcode(step1, 'A', used);
        Assert.Equal("A00A", step2);

        string step3 = ObjectEditorHelper.GenerateNextInSeriesRawcode(step2, 'A', used);
        Assert.Equal("A00C", step3);
    }

    [Fact]
    public void HiddenUnitPalette_DetectsLocustUloc_ResolvesFallbacks_AndFiltersDedicatedCategory()
    {
        var ulocMeta = new BaseObjectMetadata
        {
            Rawcode = "uloc",
            Category = W3ObjectCategory.Units,
            Race = "commoner",
            Name = "uloc",
            IconPath = "_"
        };
        ulocMeta.DefaultFields["file"] = "_";
        ulocMeta.DefaultFields["inEditor"] = "0";

        Assert.True(UnitPaletteFilterHelper.IsHiddenEditorUnit(ulocMeta));

        var (name, model, icon) = UnitPaletteFilterHelper.ResolveHiddenUnitFallbacks(ulocMeta);
        Assert.Contains("Locust", name, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".mdl", model, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("BTNLocustSwarm.blp", icon, StringComparison.OrdinalIgnoreCase);

        Assert.True(UnitPaletteFilterHelper.MatchesTypeFilter("hidden", isHero: false, isBuilding: false, isItem: false, rawcode: "uloc", isHidden: true));
        Assert.False(UnitPaletteFilterHelper.MatchesTypeFilter("hidden", isHero: false, isBuilding: false, isItem: false, rawcode: "hfoo", isHidden: false));
    }

    [Fact]
    public void ColorizerEngine_Applies2And3StopGradients_PreservesNewlines_AndStripsCleanly()
    {
        const string sample = "Espada de Escarcha|n+25 Daño";
        var start = Color.FromRgb(0xFF, 0xCC, 0x00);
        var mid = Color.FromRgb(0x00, 0xBF, 0xFF);
        var end = Color.FromRgb(0xA3, 0x35, 0xEE);

        string grad2 = Wc3ColorizerAndHotkeyService.ApplyGradient(sample, start, end);
        Assert.StartsWith("|cffffcc00", grad2, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("|r|n|cff", grad2, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("|r", grad2, StringComparison.Ordinal);
        Assert.Equal(sample, Wc3ColorizerAndHotkeyService.StripColorTags(grad2));

        string grad3 = Wc3ColorizerAndHotkeyService.ApplyGradient(sample, start, end, mid);
        Assert.Equal(sample, Wc3ColorizerAndHotkeyService.StripColorTags(grad3));
    }

    [Fact]
    public void QwerHotkeyEngine_Maps4x3Grid_FormatsMultiLevelHeroAbilityIdempotently_AndDetectsConflicts()
    {
        Assert.Equal('Q', Wc3ColorizerAndHotkeyService.ResolveGridHotkey(0, 0));
        Assert.Equal('R', Wc3ColorizerAndHotkeyService.ResolveGridHotkey(3, 0));
        Assert.Equal('S', Wc3ColorizerAndHotkeyService.ResolveGridHotkey(1, 1));
        Assert.Equal('V', Wc3ColorizerAndHotkeyService.ResolveGridHotkey(3, 2));
        Assert.Null(Wc3ColorizerAndHotkeyService.ResolveGridHotkey(0, -11));

        var abilA = new W3ObjectEntry
        {
            Category = W3ObjectCategory.Abilities,
            BaseRawcode = "AHtb",
            Rawcode = "A000",
            Name = "Rayo Arcano",
            ButtonPosX = 2,
            ButtonPosY = 0
        };
        abilA.Fields.Add(new W3ObjectField { FieldId = "alev", DataType = ObjectDataType.Int, RawValue = "3", ResolvedValue = "3", IsModified = true });
        abilA.Fields.Add(new W3ObjectField { FieldId = "aher", DataType = ObjectDataType.Int, RawValue = "1", ResolvedValue = "1", IsModified = true });
        abilA.Fields.Add(new W3ObjectField { FieldId = "abpx", DataType = ObjectDataType.Int, RawValue = "2", ResolvedValue = "2", IsModified = true });
        abilA.Fields.Add(new W3ObjectField { FieldId = "abpy", DataType = ObjectDataType.Int, RawValue = "0", ResolvedValue = "0", IsModified = true });
        abilA.Fields.Add(new W3ObjectField { FieldId = "arpx", DataType = ObjectDataType.Int, RawValue = "2", ResolvedValue = "2", IsModified = true });
        abilA.Fields.Add(new W3ObjectField { FieldId = "arpy", DataType = ObjectDataType.Int, RawValue = "0", ResolvedValue = "0", IsModified = true });

        Assert.True(Wc3ColorizerAndHotkeyService.ApplyQwerHotkeyToEntry(abilA, null, HotkeyTooltipStyle.BracketPrefix, alsoFormatTooltip: true));
        Assert.Equal("E", abilA.Hotkey);
        Assert.Equal("E", abilA.Fields.First(f => f.FieldId == "arhk").ResolvedValue);

        string firstPassTip = abilA.TooltipBasic;
        Assert.StartsWith("[|cffffcc00E|r] ", firstPassTip, StringComparison.Ordinal);
        Assert.Equal(3, abilA.Fields.Count(f => f.FieldId == "atp1" && f.Level >= 1));

        // Running QWER again must be idempotent (no double [E] [E])
        Assert.True(Wc3ColorizerAndHotkeyService.ApplyQwerHotkeyToEntry(abilA, null, HotkeyTooltipStyle.BracketPrefix, alsoFormatTooltip: true));
        Assert.Equal(firstPassTip, abilA.TooltipBasic);

        // Colliding second ability on same Hero at (2, 0) / 'E'
        var abilB = new W3ObjectEntry
        {
            Category = W3ObjectCategory.Abilities,
            BaseRawcode = "AHhb",
            Rawcode = "A001",
            Name = "Escudo Solar",
            ButtonPosX = 2,
            ButtonPosY = 0
        };
        abilB.Fields.Add(new W3ObjectField { FieldId = "abpx", DataType = ObjectDataType.Int, RawValue = "2", ResolvedValue = "2", IsModified = true });
        abilB.Fields.Add(new W3ObjectField { FieldId = "abpy", DataType = ObjectDataType.Int, RawValue = "0", ResolvedValue = "0", IsModified = true });
        Wc3ColorizerAndHotkeyService.ApplyQwerHotkeyToEntry(abilB, null, HotkeyTooltipStyle.BracketPrefix);

        var hero = new W3ObjectEntry
        {
            Category = W3ObjectCategory.Units,
            BaseRawcode = "Hamg",
            Rawcode = "H000",
            Name = "Archimago Supremo"
        };
        hero.Fields.Add(new W3ObjectField { FieldId = "uhab", DataType = ObjectDataType.String, RawValue = "A000,A001", ResolvedValue = "A000,A001", IsModified = true });

        var project = new MapProject();
        project.Objects.Add(abilA);
        project.Objects.Add(abilB);
        project.Objects.Add(hero);

        var conflicts = Wc3ColorizerAndHotkeyService.DetectUnitAbilityConflicts(project, null);
        Assert.Equal(2, conflicts.Count); // 1 command card cell (2,0) conflict + 1 hotkey 'E' conflict
        Assert.All(conflicts, c => Assert.Equal("H000", c.OwnerUnitRawcode));
    }
}
