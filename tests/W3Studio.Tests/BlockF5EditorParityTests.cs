using System;
using System.IO;
using System.Linq;
using War3Net.Build.Object;
using W3Studio.Controls;
using W3Studio.Models;
using W3Studio.Services;
using Xunit;

namespace W3Studio.Tests;

public class BlockF5EditorParityTests
{
    private const string Wc3Dir = @"F:\WARCRAFT\Warcraft III 1.27";

    [Fact]
    public void AssetMount127b_PriorityChainDirectHashLookupAndTilesetSubArchive_WorkWithoutListfile()
    {
        if (!Directory.Exists(Wc3Dir))
            return;

        using var mount = Wc3AssetMountService.OpenMount(Wc3Dir, "1.27b");
        Assert.Equal("1.27b", mount.VersionId);
        Assert.True(mount.MountedArchives.Count >= 3, "Expected War3Patch.mpq, War3x.mpq, and war3.mpq to mount.");

        // Verify strict 1.27b override order: War3Patch before War3x before war3
        int idxPatch = mount.MountedArchives.ToList().FindIndex(n => n.Equals("War3Patch.mpq", StringComparison.OrdinalIgnoreCase));
        int idxX = mount.MountedArchives.ToList().FindIndex(n => n.Equals("War3x.mpq", StringComparison.OrdinalIgnoreCase));
        int idxBase = mount.MountedArchives.ToList().FindIndex(n => n.Equals("war3.mpq", StringComparison.OrdinalIgnoreCase));
        Assert.True(idxPatch >= 0 && idxX > idxPatch && idxBase > idxX,
            $"Unexpected 1.27b MPQ order: {string.Join(", ", mount.MountedArchives)}");

        // Direct hash lookup on core 1.27b files
        Assert.True(mount.FileExists(@"UI\TriggerData.txt"));
        Assert.True(mount.FileExists(@"Units\UnitMetaData.slk"));
        Assert.True(mount.FileExists(@"TerrainArt\Weather.slk"));
        Assert.True(mount.FileExists(@"UI\SoundInfo\AmbienceSounds.slk"));

        var weatherText = mount.ReadAllText(@"TerrainArt\Weather.slk");
        Assert.False(string.IsNullOrEmpty(weatherText));
        Assert.Contains("RAlr", weatherText);

        // Tileset asset lookup (both direct & nested <letter>.mpq support)
        var dncBytes = mount.ReadTilesetAsset('L', @"Environment\DNC\DNCLordaeron\DNCLordaeronTerrain\DNCLordaeronTerrain.mdx");
        Assert.NotNull(dncBytes);
        Assert.True(dncBytes!.Length > 100);
    }

    [Fact]
    public void ObjectMetaDataSlk_LoadsRealMinMaxAndShiftEnterBypassesLimits()
    {
        // 1. Validate Shift+Enter bypass semantics directly on EditFieldDialog.ValidateNumericValue
        // Normal mode rejects out-of-range and negative Unreal
        Assert.False(EditFieldDialog.ValidateNumericValue(ObjectDataType.Int, "-50", 0, 1000, null, null, allowOutOfRange: false, out _));
        Assert.False(EditFieldDialog.ValidateNumericValue(ObjectDataType.Int, "5000", 0, 1000, null, null, allowOutOfRange: false, out _));
        Assert.False(EditFieldDialog.ValidateNumericValue(ObjectDataType.Unreal, "-1.5", null, null, 0.0, 100.0, allowOutOfRange: false, out _));
        Assert.True(EditFieldDialog.ValidateNumericValue(ObjectDataType.Unreal, "12.5", null, null, 0.0, 100.0, allowOutOfRange: false, out _));

        // Shift+Enter mode allows negative and out-of-range values exactly like classic WE 1.27b
        Assert.True(EditFieldDialog.ValidateNumericValue(ObjectDataType.Int, "-50", 0, 1000, null, null, allowOutOfRange: true, out _));
        Assert.True(EditFieldDialog.ValidateNumericValue(ObjectDataType.Int, "500000", 0, 1000, null, null, allowOutOfRange: true, out _));
        Assert.True(EditFieldDialog.ValidateNumericValue(ObjectDataType.Unreal, "-25.5", null, null, 0.0, 100.0, allowOutOfRange: true, out _));
        Assert.True(EditFieldDialog.ValidateNumericValue(ObjectDataType.Real, "-9999999", null, null, 0.0, 100.0, allowOutOfRange: true, out _));

        // Still rejects non-numeric garbage even with Shift+Enter
        Assert.False(EditFieldDialog.ValidateNumericValue(ObjectDataType.Int, "abc", 0, 100, null, null, allowOutOfRange: true, out _));
        Assert.False(EditFieldDialog.ValidateNumericValue(ObjectDataType.Real, "xyz", null, null, 0.0, 100.0, allowOutOfRange: true, out _));

        // 2. Verify real 1.27b *MetaData.slk minVal/maxVal population
        if (!Directory.Exists(Wc3Dir))
            return;

        var baseData = new WarcraftBaseDataService();
        baseData.LoadFromWarcraftFolder(Wc3Dir);
        Assert.True(baseData.IsLoaded);

        var hpMeta = baseData.GetFieldMeta("uhpm");
        Assert.NotNull(hpMeta);
        Assert.True(hpMeta!.MinInt.HasValue && hpMeta.MaxInt.HasValue, "Expected uhpm to have MinInt/MaxInt from UnitMetaData.slk.");
        Assert.True(hpMeta.MinInt >= 1);

        var colMeta = baseData.GetFieldMeta("ucol");
        Assert.NotNull(colMeta);
        Assert.True(colMeta!.MinReal.HasValue && colMeta.MaxReal.HasValue, "Expected ucol to have MinReal/MaxReal from UnitMetaData.slk.");
    }

    [Fact]
    public void ObjectDataExchange_PerTabAndFullW3oBundle_RoundtripsLosslessly()
    {
        var source = new MapProject { FilePath = "source_f5.w3x" };

        // 1. Custom Unit (.w3u)
        var customUnit = new W3ObjectEntry
        {
            Category = W3ObjectCategory.Units,
            OldId = WarcraftBaseDataService.RawcodeToInt("hfoo"),
            NewId = WarcraftBaseDataService.RawcodeToInt("h000"),
            BaseRawcode = "hfoo",
            Rawcode = "h000",
            Name = "Elite Footman",
            IsModified = true
        };
        customUnit.Fields.Add(new W3ObjectField
        {
            FieldIntId = WarcraftBaseDataService.RawcodeToInt("unam"),
            FieldId = "unam",
            DataType = ObjectDataType.String,
            RawValue = "Elite Footman",
            ResolvedValue = "Elite Footman",
            IsModified = true
        });
        customUnit.Fields.Add(new W3ObjectField
        {
            FieldIntId = WarcraftBaseDataService.RawcodeToInt("uhpm"),
            FieldId = "uhpm",
            DataType = ObjectDataType.Int,
            RawValue = "850",
            ResolvedValue = "850",
            IsModified = true
        });
        source.Objects.Add(customUnit);

        // 2. Custom Item (.w3t)
        var customItem = new W3ObjectEntry
        {
            Category = W3ObjectCategory.Items,
            OldId = WarcraftBaseDataService.RawcodeToInt("rat6"),
            NewId = WarcraftBaseDataService.RawcodeToInt("I000"),
            BaseRawcode = "rat6",
            Rawcode = "I000",
            Name = "Blade of Fidelity",
            IsModified = true
        };
        customItem.Fields.Add(new W3ObjectField
        {
            FieldIntId = WarcraftBaseDataService.RawcodeToInt("unam"),
            FieldId = "unam",
            DataType = ObjectDataType.String,
            RawValue = "Blade of Fidelity",
            ResolvedValue = "Blade of Fidelity",
            IsModified = true
        });
        source.Objects.Add(customItem);

        // 3. Custom Ability (.w3a) with level + data pointer
        var customAbil = new W3ObjectEntry
        {
            Category = W3ObjectCategory.Abilities,
            OldId = WarcraftBaseDataService.RawcodeToInt("AHbz"),
            NewId = WarcraftBaseDataService.RawcodeToInt("A000"),
            BaseRawcode = "AHbz",
            Rawcode = "A000",
            Name = "Frost Nova Storm",
            IsModified = true
        };
        customAbil.Fields.Add(new W3ObjectField
        {
            FieldIntId = WarcraftBaseDataService.RawcodeToInt("anam"),
            FieldId = "anam",
            DataType = ObjectDataType.String,
            RawValue = "Frost Nova Storm",
            ResolvedValue = "Frost Nova Storm",
            Level = 0,
            DataPointer = 0,
            IsModified = true
        });
        customAbil.Fields.Add(new W3ObjectField
        {
            FieldIntId = WarcraftBaseDataService.RawcodeToInt("Hbz2"),
            FieldId = "Hbz2",
            DataType = ObjectDataType.Real,
            RawValue = "125.5",
            ResolvedValue = "125.5",
            Level = 2,
            DataPointer = 2,
            IsModified = true
        });
        source.Objects.Add(customAbil);

        // 4. Custom Doodad (.w3d) with variation
        var customDoodad = new W3ObjectEntry
        {
            Category = W3ObjectCategory.Doodads,
            OldId = WarcraftBaseDataService.RawcodeToInt("LTlt"),
            NewId = WarcraftBaseDataService.RawcodeToInt("D000"),
            BaseRawcode = "LTlt",
            Rawcode = "D000",
            Name = "Giant Tree",
            IsModified = true
        };
        customDoodad.Fields.Add(new W3ObjectField
        {
            FieldIntId = WarcraftBaseDataService.RawcodeToInt("dnam"),
            FieldId = "dnam",
            DataType = ObjectDataType.String,
            RawValue = "Giant Tree",
            ResolvedValue = "Giant Tree",
            Variation = 0,
            IsModified = true
        });
        source.Objects.Add(customDoodad);

        // Per-tab export & import (.w3u and .w3a)
        byte[] w3uBytes = ObjectDataExchangeService.ExportCategoryBytes(source, W3ObjectCategory.Units);
        byte[] w3aBytes = ObjectDataExchangeService.ExportCategoryBytes(source, W3ObjectCategory.Abilities);
        Assert.True(w3uBytes.Length > 12);
        Assert.True(w3aBytes.Length > 12);

        var targetTab = new MapProject { FilePath = "target_tab.w3x" };
        int impUnits = ObjectDataExchangeService.ImportCategoryBytes(targetTab, W3ObjectCategory.Units, w3uBytes, baseData: null);
        int impAbils = ObjectDataExchangeService.ImportCategoryBytes(targetTab, W3ObjectCategory.Abilities, w3aBytes, baseData: null);
        Assert.Equal(1, impUnits);
        Assert.Equal(1, impAbils);

        var restoredUnit = targetTab.Objects.Single(o => o.Rawcode == "h000");
        Assert.Equal("Elite Footman", restoredUnit.Name);
        Assert.Equal("850", restoredUnit.Fields.Single(f => f.FieldId == "uhpm").ResolvedValue);

        var restoredAbil = targetTab.Objects.Single(o => o.Rawcode == "A000");
        var dmgField = restoredAbil.Fields.Single(f => f.FieldId == "Hbz2");
        Assert.Equal(2, dmgField.Level);
        Assert.Equal(2, dmgField.DataPointer);
        Assert.Equal("125.5", dmgField.ResolvedValue);

        // Full .w3o bundle export & import
        byte[] w3oBytes = ObjectDataExchangeService.ExportAllObjectDataW3o(source);
        Assert.True(w3oBytes.Length > 40);

        var targetW3o = new MapProject { FilePath = "target_w3o.w3x" };
        int totalImported = ObjectDataExchangeService.ImportAllObjectDataW3o(targetW3o, w3oBytes, baseData: null);
        Assert.Equal(4, totalImported);
        Assert.Contains(targetW3o.Objects, o => o.Category == W3ObjectCategory.Units && o.Rawcode == "h000");
        Assert.Contains(targetW3o.Objects, o => o.Category == W3ObjectCategory.Items && o.Rawcode == "I000");
        Assert.Contains(targetW3o.Objects, o => o.Category == W3ObjectCategory.Abilities && o.Rawcode == "A000");
        Assert.Contains(targetW3o.Objects, o => o.Category == W3ObjectCategory.Doodads && o.Rawcode == "D000");
    }

    [Fact]
    public void Sound3D_FullW3sFlagsConeAnglesAndAmbientSlkResolution_RoundtripAndResolveRealAudio()
    {
        var project = new MapProject
        {
            FilePath = "sound_f5.w3x",
            RawMapScript =
@"globals
    integer udg_x = 0
endglobals

function main takes nothing returns nothing
    call InitBlizzard()
endfunction
"
        };

        var snd3D = new W3SoundEntry
        {
            Name = "gg_snd_Waterfall3D",
            FilePath = @"Sound\Ambient\DoodadEffects\WaterFallLoop1.wav",
            EaxSetting = "DoodadsEAX",
            Looping = true,
            Is3DSound = true,
            StopWhenOutOfRange = true,
            IsMusic = false,
            FadeInRate = 25,
            FadeOutRate = 40,
            Volume = 110,
            Pitch = 1.15f,
            PitchVariance = 0.25f,
            Priority = 12,
            Channel = 10,
            MinDistance = 450f,
            MaxDistance = 2800f,
            DistanceCutoff = 2500f,
            ConeAngleInside = 45f,
            ConeAngleOutside = 120f,
            ConeOutsideVolume = 64,
            ConeOrientationX = 1.0f,
            ConeOrientationY = 0.5f,
            ConeOrientationZ = -0.25f
        };
        project.Sounds.Add(snd3D);

        // 1. Lossless binary war3map.w3s roundtrip
        byte[] w3sBytes = SoundEditorService.WriteW3s(project.Sounds);
        using var ms = new MemoryStream(w3sBytes);
        var parsed = SoundEditorService.ParseW3s(ms, project);
        Assert.Single(parsed);

        var p = parsed[0];
        Assert.Equal("gg_snd_Waterfall3D", p.Name);
        Assert.True(p.Looping);
        Assert.True(p.Is3DSound);
        Assert.True(p.StopWhenOutOfRange);
        Assert.Equal(25, p.FadeInRate);
        Assert.Equal(40, p.FadeOutRate);
        Assert.Equal(110, p.Volume);
        Assert.Equal(1.15f, p.Pitch, 2);
        Assert.Equal(0.25f, p.PitchVariance, 2);
        Assert.Equal(10, p.Channel);
        Assert.Equal("DoodadsEAX", p.EaxSetting);
        Assert.Equal(450f, p.MinDistance, 1);
        Assert.Equal(2800f, p.MaxDistance, 1);
        Assert.Equal(2500f, p.DistanceCutoff, 1);
        Assert.Equal(45f, p.ConeAngleInside, 1);
        Assert.Equal(120f, p.ConeAngleOutside, 1);
        Assert.Equal(64, p.ConeOutsideVolume);
        Assert.Equal(1.0f, p.ConeOrientationX, 2);
        Assert.Equal(0.5f, p.ConeOrientationY, 2);
        Assert.Equal(-0.25f, p.ConeOrientationZ, 2);

        // 2. Verify JASS InitSounds emits exact ConeAngles & ConeOrientation
        SoundEditorService.SyncSoundsToW3sAndJass(project);
        Assert.Contains("call SetSoundDistances( gg_snd_Waterfall3D, 450.0, 2800.0 )", project.RawMapScript);
        Assert.Contains("call SetSoundDistanceCutoff( gg_snd_Waterfall3D, 2500.0 )", project.RawMapScript);
        Assert.Contains("call SetSoundConeAngles( gg_snd_Waterfall3D, 45.0, 120.0, 64 )", project.RawMapScript);
        Assert.Contains("call SetSoundConeOrientation( gg_snd_Waterfall3D, 1.0, 0.5, -0.3 )", project.RawMapScript);
        Assert.Contains("call InitSounds()", project.RawMapScript);

        // 3. Real 1.27b Weather.slk -> AmbienceSounds.slk ambient audio resolution
        if (Directory.Exists(Wc3Dir))
        {
            using var mount = Wc3AssetMountService.OpenMount(Wc3Dir);
            var rainPaths = SoundEditorService.ResolveAmbientSoundPaths("RAlr", mount, project);
            Assert.NotEmpty(rainPaths);
            Assert.True(rainPaths.Any(rp => mount.FileExists(rp)),
                $"Expected at least one resolved rain ambient sound to exist in 1.27b MPQs: {string.Join(", ", rainPaths)}");
        }
    }

    [Fact]
    public void ViewportFixes_RealDtAnimationClock_NoTreeFlyHOffset_PureBlackBoundaryChannel()
    {
        string fixesPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "W3Studio", "WebResources", "map_viewer_fixes.js"));
        Assert.True(File.Exists(fixesPath));
        string js = File.ReadAllText(fixesPath);

        // 1. Real dtMs forwarding on War3MapViewer.prototype.update (prevents 120/144/240Hz speedup)
        Assert.Contains("War3MapViewer.prototype.update = function (dtMs)", js);
        Assert.Contains("BaseModelViewer.prototype.update.call(this, safeDtMs);", js);

        // 2. Doodads/Destructibles sit at exact war3map.doo Z without adding DestructableData.slk flyH
        Assert.Contains("doodadObj.instance.setLocation([loc[0], loc[1], loc[2] || 0]);", js);
        Assert.DoesNotContain("(loc[2] || 0) + flyH", js);

        // 3. u_shadowMap packs Boundary (LUMINANCE -> pure black 1.0 - boundaryMask) separate from raw war3map.shd (ALPHA)
        Assert.Contains("gl.texImage2D(gl.TEXTURE_2D, 0, gl.LUMINANCE_ALPHA, shdW, shdH, 0, gl.LUMINANCE_ALPHA", js);
        Assert.Contains("* (1.0 - boundaryMask)", js);

        // 4. Authentic WC3 1.27b CliffTypes.slk upperTile support (prevents Outland COrd from painting Oaby on upper cliff rims)
        Assert.Contains("proto.cliffUpperIndex = function (cliffIndex)", js);
        Assert.Contains("cliffRow.string(\"upperTile\")", js);
        Assert.Contains("corner.layerHeight > minLayer ? this.cliffUpperIndex(ct) : this.cliffGroundIndex(ct)", js);

        // 5. Authentic WC3 1.27b building & destructible shadow BLP stamping onto live 32x32 shadow map (never skipped by war3map.shd)
        Assert.Contains("function extractShadowMaskFromGlTexture(map, tex, fileKey)", js);
        Assert.Contains("function stampBuildingOrDestructibleShadow(map, shadowName, bx, by)", js);
        Assert.Contains("stampBuildingOrDestructibleShadow(map, bldgSh, u.dooUnit.location[0], u.dooUnit.location[1]);", js);
        Assert.Contains("stampBuildingOrDestructibleShadow(map, sh, d.dooDoodad.location[0], d.dooDoodad.location[1]);", js);
    }
}
