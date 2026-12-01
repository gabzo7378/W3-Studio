using System.Linq;
using War3Net.Build.Common;
using War3Net.Build.Info;
using War3Net.Build.Object;
using W3Studio.Models;
using W3Studio.Services;
using Xunit;

namespace W3Studio.Tests;

public sealed class BlockO5TooltipLoadingKeysTests
{
    private static W3ObjectEntry CreateTestAbility(string rawcode)
    {
        var entry = new W3ObjectEntry
        {
            Rawcode = rawcode,
            BaseRawcode = "AHtb",
            Name = "|cffffcc00Golpe de Tormenta|r",
            Category = W3ObjectCategory.Abilities,
            IsModified = true,
            Hotkey = "Q",
            ButtonPosX = 0,
            ButtonPosY = 0,
            TooltipBasic = "[|cffffcc00Q|r] Golpe de Tormenta"
        };
        entry.Fields.Add(new W3ObjectField { FieldId = "Htb1", Level = 1, DataPointer = 1, DataType = ObjectDataType.Real, RawValue = "125.0", ResolvedValue = "125.0", IsModified = true });
        entry.Fields.Add(new W3ObjectField { FieldId = "Htb2", Level = 1, DataPointer = 2, DataType = ObjectDataType.Real, RawValue = "0.35", ResolvedValue = "0.35", IsModified = true });
        entry.Fields.Add(new W3ObjectField { FieldId = "acdn", Level = 1, DataPointer = 0, DataType = ObjectDataType.Real, RawValue = "7.5", ResolvedValue = "7.5", IsModified = true });
        entry.Fields.Add(new W3ObjectField { FieldId = "amcs", Level = 1, DataPointer = 0, DataType = ObjectDataType.Int, RawValue = "75", ResolvedValue = "75", IsModified = true });
        entry.Fields.Add(new W3ObjectField { FieldId = "ahky", Level = 0, DataType = ObjectDataType.String, RawValue = "Q", ResolvedValue = "Q", IsModified = true });
        entry.Fields.Add(new W3ObjectField { FieldId = "atp1", Level = 1, DataType = ObjectDataType.String, RawValue = "[|cffffcc00Q|r] Golpe de Tormenta", ResolvedValue = "[|cffffcc00Q|r] Golpe de Tormenta", IsModified = true });
        entry.Fields.Add(new W3ObjectField { FieldId = "arhk", Level = 0, DataType = ObjectDataType.String, RawValue = "Q", ResolvedValue = "Q", IsModified = true });
        entry.Fields.Add(new W3ObjectField { FieldId = "aret", Level = 0, DataType = ObjectDataType.String, RawValue = "Aprender Golpe de Tormenta - [|cffffcc00Nivel %d|r]", ResolvedValue = "Aprender Golpe de Tormenta - [|cffffcc00Nivel %d|r]", IsModified = true });
        return entry;
    }

    [Fact]
    public void EvaluateTooltipFormulas_ResolvesIntegerPercentDecimalAndReportsUnresolved()
    {
        var project = new MapProject();
        var abil = CreateTestAbility("A000");
        project.Objects.Add(abil);

        string template = "Inflige <A000,DataA1> de daño, ralentiza <A000,DataB1,%>%, CD <A000,Cool1,.>s, Maná <A000,amcs>, Desconocido <ZZZZ,DataA1>.";
        var eval = Wc3TooltipAndCustomKeysService.EvaluateTooltipFormulas(template, project, baseData: null, contextEntry: abil);

        Assert.Equal(4, eval.ResolvedCount);
        Assert.Single(eval.UnresolvedTokens);
        Assert.Equal("<ZZZZ,DataA1>", eval.UnresolvedTokens[0]);
        Assert.Equal("Inflige 125 de daño, ralentiza 35%, CD 7.5s, Maná 75, Desconocido <ZZZZ,DataA1>.", eval.ResolvedText);

        var costs = Wc3TooltipAndCustomKeysService.ExtractTooltipCostSummary(abil, baseData: null, level: 1);
        Assert.Equal(75, costs.ManaCost);
        Assert.Equal(7.5, costs.CooldownSeconds, precision: 2);
    }

    [Fact]
    public void CustomKeys_ParseEnforces11KeyWhitelistAndHandlesLfAndBom()
    {
        string raw = "\uFEFF// Comment\n[a000]\nHotkey=W\nButtonpos=1,0\nTip=\"[|cffffcc00W|r] Storm Bolt\"\nDamage=9999\nHP=50000\nResearchhotkey=W\n";
        var parsed = Wc3TooltipAndCustomKeysService.ParseCustomKeys(raw);

        Assert.Single(parsed);
        Assert.True(parsed.ContainsKey("A000"));
        var sec = parsed["A000"];
        Assert.Equal("W", sec["Hotkey"]);
        Assert.Equal("1,0", sec["Buttonpos"]);
        Assert.Equal("[|cffffcc00W|r] Storm Bolt", sec["Tip"]);
        Assert.Equal("W", sec["Researchhotkey"]);
        // Non-whitelisted balance fields MUST be ignored
        Assert.False(sec.ContainsKey("Damage"));
        Assert.False(sec.ContainsKey("HP"));
    }

    [Fact]
    public void CustomKeys_ExportAndImportRoundTripUpdatesMatchingObjectsOnly()
    {
        var project = new MapProject();
        var abil = CreateTestAbility("A000");
        project.Objects.Add(abil);

        string exported = Wc3TooltipAndCustomKeysService.ExportCustomKeys(project, baseData: null);
        Assert.Contains("[A000]", exported);
        Assert.Contains("Hotkey=Q", exported);
        Assert.Contains("Buttonpos=0,0", exported);
        Assert.Contains("Researchhotkey=Q", exported);

        string editedKeys = exported
            .Replace("Hotkey=Q", "Hotkey=E")
            .Replace("Buttonpos=0,0", "Buttonpos=2,0")
            + "\r\n[ZZZZ]\r\nHotkey=X\r\n";

        var importRes = Wc3TooltipAndCustomKeysService.ImportCustomKeysIntoProject(editedKeys, project, baseData: null);

        Assert.Equal(2, importRes.ParsedSections);
        Assert.Equal(1, importRes.UpdatedEntries);
        Assert.Equal(1, importRes.SkippedSections);
        Assert.Equal("E", abil.Hotkey);
        Assert.Equal(2, abil.ButtonPosX);
        Assert.Equal(0, abil.ButtonPosY);
        Assert.True(project.HasObjectEdits);
    }

    [Fact]
    public void ResolveLoadingScreen_DetectsCustomSingleQuadMultiplayerOverrideAndDefaultModes()
    {
        // 1. Custom LoadingScreen.mdx + FullScreen.blp
        var pCustom = new MapProject
        {
            MapName = "Elder Siege Defense",
            MapInfo = new MapInfo(MapInfoFormatVersion.v25)
            {
                MapName = "Elder Siege Defense",
                LoadingScreenPath = "LoadingScreen.mdx",
                LoadingScreenTitle = "|cffffcc00Elder Siege|r",
                LoadingScreenSubtitle = "v0.203",
                LoadingScreenText = "Defiende la fortaleza."
            }
        };
        pCustom.Imports.Add(new W3ImportedFile { MpqPath = "FullScreen.blp" });
        var resCustom = Wc3TooltipAndCustomKeysService.ResolveLoadingScreen(pCustom);
        Assert.Equal(LoadingScreenMode.CustomModel, resCustom.Mode);
        Assert.Equal("FullScreen.blp", resCustom.SingleBackdropPath);
        Assert.False(resCustom.ShowsPlayerPanel);

        // 2. Multiplayer 4-quadrant override (no LoadingScreenPath, imports UI\Glues\Loading\Multiplayer\...) + war3mapPreview.tga
        var pQuad = new MapProject
        {
            MapName = "Arena Custom",
            MapInfo = new MapInfo(MapInfoFormatVersion.v25)
            {
                MapName = "Arena Custom",
                LoadingScreenBackgroundNumber = -1
            }
        };
        pQuad.MapInfo.Players.Add(new PlayerData { Id = 0, Name = "Jugador 1", Controller = PlayerController.User, Race = PlayerRace.Human });
        pQuad.Imports.Add(new W3ImportedFile { MpqPath = "UI\\Glues\\Loading\\Multiplayer\\Loading-Human-TopLeft.blp" });
        pQuad.Imports.Add(new W3ImportedFile { MpqPath = "war3mapPreview.tga" });
        var resQuad = Wc3TooltipAndCustomKeysService.ResolveLoadingScreen(pQuad);
        Assert.Equal(LoadingScreenMode.CustomQuadOverride, resQuad.Mode);
        Assert.True(resQuad.ShowsPlayerPanel);
        Assert.Equal("war3mapPreview.tga", resQuad.PreviewImagePath);
        Assert.Contains(resQuad.SeatedPlayers, s => s.Contains("Jugador 1"));

        // 3. Default Race Multiplayer Screen
        var pDef = new MapProject
        {
            MapName = "Melee Map",
            MapInfo = new MapInfo(MapInfoFormatVersion.v25)
            {
                MapName = "Melee Map",
                LoadingScreenBackgroundNumber = -1
            }
        };
        var resDef = Wc3TooltipAndCustomKeysService.ResolveLoadingScreen(pDef);
        Assert.Equal(LoadingScreenMode.DefaultRaceMultiplayer, resDef.Mode);
        Assert.True(resDef.ShowsPlayerPanel);
    }
}
