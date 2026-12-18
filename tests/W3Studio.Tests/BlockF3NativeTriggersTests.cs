using System;
using System.IO;
using System.Linq;
using W3Studio.Models;
using W3Studio.Services;
using Xunit;

namespace W3Studio.Tests;

public sealed class BlockF3NativeTriggersTests
{
    private const string DefaultWar3Dir = @"F:\WARCRAFT\Warcraft III 1.27";

    private static TriggerDataCatalogService BuildSampleCatalog()
    {
        var catalog = new TriggerDataCatalogService();
        const string td = """
[TriggerCategories]
TC_MAP=Map
TC_MELEE=Melee
TC_UNIT=Unit
TC_GENERAL=General

[TriggerTypes]
integer=0,1,1,Integer
boolean=0,1,1,Boolean
string=0,1,1,String
force=0,1,0,Player Group

[TriggerParams]
OperatorEqualENE=0,EqualNotEqualOperator,`==`,Equal to
BooleanTrue=0,boolean,true,True

[TriggerEvents]
MapInitializationEvent=0,nothing
_MapInitializationEvent_Category=TC_MAP

[TriggerConditions]
OperatorCompareInteger=0,integer,EqualNotEqualOperator,integer
_OperatorCompareInteger_Category=TC_GENERAL

[TriggerActions]
MeleeStartingVisibility=0,nothing
_MeleeStartingVisibility_Category=TC_MELEE
DisplayTimedTextToForce=0,force,real,StringExt
_DisplayTimedTextToForce_Category=TC_GENERAL
SetVariable=0,any,any
_SetVariable_Category=TC_GENERAL
IfThenElseMultiple=0,nothing
_IfThenElseMultiple_Category=TC_GENERAL
CustomScriptCode=0,scriptcode
_CustomScriptCode_Category=TC_GENERAL

[TriggerCalls]
GetPlayersAll=0,0,force,nothing
_GetPlayersAll_Category=TC_GENERAL
""";

        const string ts = """
[TriggerEventStrings]
MapInitializationEvent="Map Initialization"
MapInitializationEvent="Map initialization"

[TriggerConditionStrings]
OperatorCompareInteger="Integer Comparison"
OperatorCompareInteger=~Value," ",~Operator," ",~Value

[TriggerActionStrings]
MeleeStartingVisibility="Melee Game - Use melee time of day"
MeleeStartingVisibility="Melee Game - Use melee time of day (for all players)"
DisplayTimedTextToForce="Game - Text Message (Explicitly Timed)"
DisplayTimedTextToForce="Display to ",~Player Group," for ",~Duration," seconds the text: ",~Text
SetVariable="Set Variable"
SetVariable="Set ",~Variable," = ",~Value
IfThenElseMultiple="If / Then / Else, Multiple Functions"
IfThenElseMultiple="If (All Conditions are True) then do (Then Actions) else do (Else Actions)"

[TriggerCallStrings]
GetPlayersAll="All Players"
GetPlayersAll="(All players)"
""";
        catalog.LoadFromText(td, ts);
        return catalog;
    }

    [Fact]
    public void WtgBinaryCodec_LosslessRoundtrip_PreservesNestedIfThenElse_SubCalls_Arrays_AndGuiFlag()
    {
        var catalog = BuildSampleCatalog();
        Assert.True(catalog.IsLoaded);
        Assert.Equal(0, catalog.GetParameterCount(WtgEcaType.Event, "MapInitializationEvent"));
        Assert.Equal(3, catalog.GetParameterCount(WtgEcaType.Condition, "OperatorCompareInteger"));
        Assert.Equal(3, catalog.GetParameterCount(WtgEcaType.Action, "DisplayTimedTextToForce"));

        var doc = new WtgDocument { Version = 7 };
        doc.Categories.Add(new WtgCategory { Id = 0, Name = "Initialization", IsComment = false });
        doc.Categories.Add(new WtgCategory { Id = 1, Name = "Notes", IsComment = true });
        doc.Variables.Add(new W3GlobalVariable { Name = "Scores", Type = "integer", IsArray = true, ArraySize = 12, InitialValue = "0" });

        var guiTrg = new WtgTrigger
        {
            Name = "Melee Initialization",
            Description = "Official startup trigger",
            IsEnabled = true,
            IsCustomText = false,
            IsInitiallyOff = false,
            RunOnMapInit = true,
            CategoryId = 0
        };
        guiTrg.Ecas.Add(new WtgEca { Type = WtgEcaType.Event, Name = "MapInitializationEvent", IsEnabled = true });

        var ifEca = new WtgEca { Type = WtgEcaType.Action, Name = "IfThenElseMultiple", IsEnabled = true };
        var condChild = new WtgEca { Type = WtgEcaType.Condition, Branch = 0, Name = "OperatorCompareInteger", IsEnabled = true };
        condChild.Parameters.Add(new WtgParameter
        {
            Type = WtgParameterType.Variable,
            Value = "Scores",
            ArrayIndex = new WtgParameter { Type = WtgParameterType.String, Value = "1" }
        });
        condChild.Parameters.Add(new WtgParameter { Type = WtgParameterType.Preset, Value = "OperatorEqualENE" });
        condChild.Parameters.Add(new WtgParameter { Type = WtgParameterType.String, Value = "0" });
        ifEca.Children.Add(condChild);

        var thenChild = new WtgEca { Type = WtgEcaType.Action, Branch = 1, Name = "DisplayTimedTextToForce", IsEnabled = true };
        thenChild.Parameters.Add(new WtgParameter
        {
            Type = WtgParameterType.Function,
            Value = "GetPlayersAll",
            SubFunction = new WtgEca { Type = WtgEcaType.Call, Name = "GetPlayersAll" }
        });
        thenChild.Parameters.Add(new WtgParameter { Type = WtgParameterType.String, Value = "10.00" });
        thenChild.Parameters.Add(new WtgParameter { Type = WtgParameterType.String, Value = "Hello 1.27b" });
        ifEca.Children.Add(thenChild);

        var elseChild = new WtgEca { Type = WtgEcaType.Action, Branch = 2, Name = "MeleeStartingVisibility", IsEnabled = true };
        ifEca.Children.Add(elseChild);

        guiTrg.Ecas.Add(ifEca);
        doc.Triggers.Add(guiTrg);

        doc.Triggers.Add(new WtgTrigger
        {
            Name = "Custom JASS Helper",
            IsEnabled = true,
            IsCustomText = true,
            CategoryId = 0
        });

        // Write -> Read -> Write must be byte-for-byte identical
        byte[] bytes1 = WtgBinaryCodec.Write(doc);
        var parsed = WtgBinaryCodec.Read(bytes1, catalog);
        Assert.NotNull(parsed);
        Assert.True(parsed!.TriggersFullyParsed);
        Assert.Equal(2, parsed.Categories.Count);
        Assert.Single(parsed.Variables);
        Assert.Equal(2, parsed.Triggers.Count);
        Assert.False(parsed.Triggers[0].IsCustomText);
        Assert.True(parsed.Triggers[1].IsCustomText);
        Assert.Equal(2, parsed.Triggers[0].Ecas.Count);
        Assert.Equal(3, parsed.Triggers[0].Ecas[1].Children.Count);
        Assert.Equal("1", parsed.Triggers[0].Ecas[1].Children[0].Parameters[0].ArrayIndex?.Value);
        Assert.Equal("GetPlayersAll", parsed.Triggers[0].Ecas[1].Children[1].Parameters[0].SubFunction?.Name);

        byte[] bytes2 = WtgBinaryCodec.Write(parsed);
        Assert.Equal(bytes1, bytes2);

        // Verify authentic JASS emission & TriggerStrings display formatting
        string display = catalog.FormatEcaDisplayText(parsed.Triggers[0].Ecas[1].Children[1]);
        Assert.Contains("All players", display, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Hello 1.27b", display);

        string jass = WtgBinaryCodec.EmitActionJass(parsed.Triggers[0].Ecas[1], catalog);
        Assert.Contains("udg_Scores[1] == 0", jass);
        Assert.Contains("call DisplayTimedTextToForce(GetPlayersAll(), 10.00, \"Hello 1.27b\")", jass);
        Assert.Contains("call MeleeStartingVisibility()", jass);
    }

    [Fact]
    public void WriteWtgAndWctFromProject_PreservesGuiTriggersAsNonCustomText_AndWritesZeroWctBytesForGui()
    {
        var catalog = BuildSampleCatalog();
        var project = new MapProject();
        var cat = new TriggerNode { Name = "Initialization", CategoryId = 0, Kind = TriggerNodeKind.Category };

        var guiNode = new TriggerNode
        {
            Name = "Start GUI",
            Kind = TriggerNodeKind.GuiTrigger,
            IsCustomText = false,
            CategoryId = 0,
            IsEnabled = true,
            IsInitiallyOn = true
        };
        guiNode.Events.Add(new GuiTriggerElement
        {
            ElementType = GuiTriggerElementType.Event,
            FunctionName = "MapInitialization",
            DisplayText = "Map Initialization"
        });
        guiNode.Actions.Add(new GuiTriggerElement
        {
            ElementType = GuiTriggerElementType.Action,
            FunctionName = "MeleeStartingVisibility",
            DisplayText = "Melee Starting Visibility"
        });

        var jassNode = new TriggerNode
        {
            Name = "My Custom Script",
            Kind = TriggerNodeKind.CustomTextTrigger,
            IsCustomText = true,
            CategoryId = 0,
            Code = "function Foo takes nothing returns nothing\nendfunction"
        };

        cat.Children.Add(guiNode);
        cat.Children.Add(jassNode);
        project.TriggerTree.Add(cat);
        project.AllTriggerNodes.Add(guiNode);
        project.AllTriggerNodes.Add(jassNode);

        MapMpqService.WriteWtgAndWctFromProject(project, catalog);

        Assert.True(project.RawMpqFiles.TryGetValue("war3map.wtg", out var wtgBytes));
        Assert.True(project.RawMpqFiles.TryGetValue("war3map.wct", out var wctBytes));

        var roundtrip = WtgBinaryCodec.Read(wtgBytes!, catalog);
        Assert.NotNull(roundtrip);
        Assert.True(roundtrip!.TriggersFullyParsed);
        Assert.Equal(2, roundtrip.Triggers.Count);

        // GUI trigger stays GUI (isCustomText == false) with real ECAs!
        Assert.False(roundtrip.Triggers[0].IsCustomText);
        Assert.Equal(2, roundtrip.Triggers[0].Ecas.Count);
        Assert.Equal("MapInitializationEvent", roundtrip.Triggers[0].Ecas[0].Name);
        Assert.Equal("MeleeStartingVisibility", roundtrip.Triggers[0].Ecas[1].Name);

        // Custom text trigger stays Custom Text (isCustomText == true, 0 ECAs)
        Assert.True(roundtrip.Triggers[1].IsCustomText);
        Assert.Empty(roundtrip.Triggers[1].Ecas);

        // Verify paired WCT has 0 bytes for GUI trigger [0] and non-empty code for Custom Text trigger [1]
        using var wctMs = new MemoryStream(wctBytes!);
        using var br = new BinaryReader(wctMs);
        Assert.Equal(1, br.ReadInt32()); // version 1
        while (br.ReadByte() != 0) { } // header comment
        Assert.Equal(0, br.ReadInt32()); // header len
        Assert.Equal(2, br.ReadInt32()); // trigger count
        Assert.Equal(0, br.ReadInt32()); // GUI trigger -> 0 bytes in WCT!
        int customLen = br.ReadInt32();
        Assert.True(customLen > 0, "Custom text trigger must store its JASS code in war3map.wct.");
    }

    [Fact]
    public void OfficialWarcraft127b_TriggerDataAndOfficialMaps_ParseAndRoundtripLosslessly()
    {
        if (!Directory.Exists(DefaultWar3Dir))
            return;

        var catalog = new TriggerDataCatalogService();
        Assert.True(catalog.LoadFromWarcraftDir(DefaultWar3Dir), "Must load real UI\\TriggerData.txt from WC3 1.27b MPQs.");
        Assert.True(catalog.Events.Count >= 30, $"Expected >=30 official events, got {catalog.Events.Count}");
        Assert.True(catalog.Conditions.Count >= 10, $"Expected >=10 official conditions, got {catalog.Conditions.Count}");
        Assert.True(catalog.Actions.Count > 300, $"Expected >300 official actions, got {catalog.Actions.Count}");
        Assert.True(catalog.Calls.Count > 200, $"Expected >200 official calls, got {catalog.Calls.Count}");
        Assert.True(catalog.Presets.Count > 100, $"Expected >100 official presets, got {catalog.Presets.Count}");

        var mapsDir = Path.Combine(DefaultWar3Dir, "Maps", "FrozenThrone");
        if (!Directory.Exists(mapsDir))
            return;

        var sampleMaps = Directory.GetFiles(mapsDir, "*.w3x", SearchOption.AllDirectories).Take(5).ToList();
        Assert.NotEmpty(sampleMaps);

        var mpqSvc = new MapMpqService(new WarcraftBaseDataService());
        foreach (var mapPath in sampleMaps)
        {
            var project = mpqSvc.LoadMap(mapPath);
            Assert.NotNull(project.NativeWtgDocument);
            Assert.True(project.NativeWtgDocument!.TriggersFullyParsed,
                $"war3map.wtg in official map '{Path.GetFileName(mapPath)}' must parse completely. Diag: {project.NativeWtgDocument.ParseDiagnostic}");

            int origGuiCount = project.NativeWtgDocument.Triggers.Count(t => !t.IsCustomText);
            Assert.True(origGuiCount > 0, $"Expected GUI triggers in {Path.GetFileName(mapPath)}");

            MapMpqService.WriteWtgAndWctFromProject(project, catalog);
            var reparsed = WtgBinaryCodec.Read(project.RawMpqFiles["war3map.wtg"], catalog);
            Assert.NotNull(reparsed);
            Assert.True(reparsed!.TriggersFullyParsed, $"Re-serialized WTG of '{Path.GetFileName(mapPath)}' must parse cleanly.");
            Assert.Equal(origGuiCount, reparsed.Triggers.Count(t => !t.IsCustomText));
        }
    }
}
