using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using War3Net.Build.Extensions;
using War3Net.Build.Object;
using W3Studio.Models;
using W3Studio.Services;
using Xunit;

namespace W3Studio.Tests;

public sealed class Phase3OptimizerTests : IDisposable
{
    private readonly string _tempDir;

    public Phase3OptimizerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"W3Studio_OptTests_{Guid.NewGuid():N}");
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
            // Ignore cleanup lock
        }
    }

    [Fact]
    public void MdxOptimizer_ExtractsTextures_CleansStringGarbage_AndReducesStaticKeyframes()
    {
        var mdx = BuildSyntheticMdxWithGarbageAndStaticKeys();

        var textures = MdxOptimizerService.ExtractReferencedTextures(mdx);
        Assert.Contains(@"Units\Custom\HeroSkin.blp", textures);

        var cleaned = (byte[])mdx.Clone();
        bool didClean = MdxOptimizerService.CleanStringGarbage(cleaned, out int zeroed);
        Assert.True(didClean);
        Assert.True(zeroed >= 20);
        // Texture path must still be intact after zeroing trailing garbage
        Assert.Contains(@"Units\Custom\HeroSkin.blp", MdxOptimizerService.ExtractReferencedTextures(cleaned));

        var reduced = MdxOptimizerService.ReduceRedundantKeyframes(cleaned, out int keysBefore, out int keysAfter);
        Assert.NotNull(reduced);
        Assert.Equal(5, keysBefore);
        Assert.Equal(3, keysAfter); // Keeps t=0 (start), t=600 (last identical before change), t=1000 (end)
        Assert.True(reduced!.Length < cleaned.Length);
        // Textures still readable from reduced MDX
        Assert.Contains(@"Units\Custom\HeroSkin.blp", MdxOptimizerService.ExtractReferencedTextures(reduced));
    }

    [Fact]
    public void BlpOptimizer_StripsIconMipmapsLosslessly_AndDownscalesModelTextures()
    {
        // 1. 64x64 UI Icon with full mipmaps -> strip to 1 mipmap losslessly
        var iconPixels = CreateGradientBgra(64, 64);
        var palIconWithMips = IconProcessorService.EncodeBlp1Paletted(iconPixels, 64, 64, includeMipmaps: true);

        var stripped = BlpOptimizerService.StripMipmapsToSingle(palIconWithMips);
        Assert.NotNull(stripped);
        Assert.True(stripped!.Length < palIconWithMips.Length);

        var decodedIcon = BlpIconService.DecodeBlpOrTga(stripped);
        Assert.NotNull(decodedIcon);
        Assert.Equal(64, decodedIcon!.PixelWidth);
        Assert.Equal(64, decodedIcon.PixelHeight);

        // 2. 128x128 BLP1 JPEG model texture -> downscale to 64x64 and roundtrip verify
        var texPixels = CreateGradientBgra(128, 128);
        var jpgBlp = BlpOptimizerService.EncodeBlp1Jpeg(texPixels, 128, 128, quality: 85, includeMipmaps: true, hasAlpha: true);
        Assert.NotNull(jpgBlp);
        var decOrig = BlpIconService.DecodeBlpOrTga(jpgBlp!);
        Assert.NotNull(decOrig);
        Assert.Equal(128, decOrig!.PixelWidth);
        Assert.Equal(128, decOrig.PixelHeight);

        var downscaled = BlpOptimizerService.OptimizeBlp(
            jpgBlp!,
            isIcon: false,
            iconOneMip: true,
            maxModelTextureSize: 64,
            jpegQuality: 75,
            out bool wasDownscaled);

        Assert.NotNull(downscaled);
        Assert.True(wasDownscaled);
        Assert.True(downscaled!.Length < jpgBlp!.Length);
        var decSmall = BlpIconService.DecodeBlpOrTga(downscaled);
        Assert.NotNull(decSmall);
        Assert.Equal(64, decSmall!.PixelWidth);
        Assert.Equal(64, decSmall.PixelHeight);
    }

    [Fact]
    public void ObjectDataOptimizer_InlinesWtsIntoBinaryW3u_PrunesEmptyBaseUnits_AndGuardsSlkStrings()
    {
        Assert.True(ObjectDataAndSlkOptimizer.IsSafeSlkString("Footman"));
        Assert.True(ObjectDataAndSlkOptimizer.IsSafeSlkString(@"Units\Human\Footman\Footman.mdl"));
        Assert.False(ObjectDataAndSlkOptimizer.IsSafeSlkString("123 Units"));
        Assert.False(ObjectDataAndSlkOptimizer.IsSafeSlkString("-50 Armor"));
        Assert.False(ObjectDataAndSlkOptimizer.IsSafeSlkString(".hidden"));
        Assert.False(ObjectDataAndSlkOptimizer.IsSafeSlkString("TRIGSTR_001"));
        Assert.False(ObjectDataAndSlkOptimizer.IsSafeSlkString("Line1\nLine2"));

        var unitData = new UnitObjectData(ObjectDataFormatVersion.v2);
        // Empty base unit that should be pruned
        unitData.BaseUnits.Add(new SimpleObjectModification
        {
            OldId = WarcraftBaseDataService.RawcodeToInt("hpea"),
            NewId = 0
        });
        // Base unit with TRIGSTR_001 name + HP modification
        var footman = new SimpleObjectModification
        {
            OldId = WarcraftBaseDataService.RawcodeToInt("hfoo"),
            NewId = 0
        };
        footman.Modifications.Add(new SimpleObjectDataModification
        {
            Id = WarcraftBaseDataService.RawcodeToInt("unam"),
            Type = ObjectDataType.String,
            Value = "TRIGSTR_001"
        });
        footman.Modifications.Add(new SimpleObjectDataModification
        {
            Id = WarcraftBaseDataService.RawcodeToInt("uhpm"),
            Type = ObjectDataType.Int,
            Value = 650
        });
        unitData.BaseUnits.Add(footman);

        byte[] w3uBytes;
        using (var ms = new MemoryStream())
        {
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                bw.Write(unitData);
            w3uBytes = ms.ToArray();
        }

        var fileMap = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["war3map.w3u"] = w3uBytes
        };
        var wts = new Dictionary<int, string>
        {
            [1] = "Elite Footman"
        };

        var stats = ObjectDataAndSlkOptimizer.InlineWtsAndCleanObjectData(fileMap, wts);
        Assert.Equal(1, stats.InlinedStrings);
        Assert.Equal(1, stats.EmptyObjectsRemoved);
        Assert.Equal(1, stats.FilesUpdated);

        using var br = new BinaryReader(new MemoryStream(fileMap["war3map.w3u"]));
        var roundtripped = br.ReadUnitObjectData();
        Assert.Single(roundtripped.BaseUnits);
        Assert.Equal("Elite Footman", roundtripped.BaseUnits[0].Modifications.First(m => m.Id == WarcraftBaseDataService.RawcodeToInt("unam")).Value);
    }

    [Fact]
    public void MapOptimizerService_EndToEndPipeline_OptimizesJassObjectDataMdxBlpAndSlk()
    {
        var baseMapPath = Path.Combine(_tempDir, "Phase3Base.w3m");
        var outMapPath = Path.Combine(_tempDir, "Phase3Base_optimized.w3m");
        var baseData = new WarcraftBaseDataService();
        var mpq = new MapMpqService(baseData);

        MapShadowAndMinimapService.CreateBlankMap(new NewMapCreationOptions
        {
            FilePath = baseMapPath,
            MapName = "Phase 3 Optimizer Test",
            Author = "Tests",
            CellsWidth = 32,
            CellsHeight = 32,
            TilesetChar = 'L',
            BaseCliffLayer = 2
        }, baseData);

        var project = mpq.LoadMap(baseMapPath);

        // Inject synthetic icon BLP (with mips), synthetic MDX (with garbage & redundant keys), and WTS-referenced unit mod
        var iconBlp = IconProcessorService.EncodeBlp1Paletted(CreateGradientBgra(64, 64), 64, 64, includeMipmaps: true);
        project.RawMpqFiles[@"ReplaceableTextures\CommandButtons\BTNCustomTest.blp"] = iconBlp;
        project.RawMpqFiles[@"war3mapImported\TestHero.mdx"] = BuildSyntheticMdxWithGarbageAndStaticKeys();

        var unitData = new UnitObjectData(ObjectDataFormatVersion.v2);
        var foot = new SimpleObjectModification { OldId = WarcraftBaseDataService.RawcodeToInt("hfoo"), NewId = 0 };
        foot.Modifications.Add(new SimpleObjectDataModification
        {
            Id = WarcraftBaseDataService.RawcodeToInt("uhpm"),
            Type = ObjectDataType.Int,
            Value = 777
        });
        unitData.BaseUnits.Add(foot);
        using (var ms = new MemoryStream())
        {
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                bw.Write(unitData);
            project.RawMpqFiles["war3map.w3u"] = ms.ToArray();
        }

        var settings = new WorkspaceSettings();
        var opts = new MapOptimizerOptions
        {
            RemoveJassComments = true,
            CompactJassWhitespace = true,
            InlineTrigStrings = true,
            RemoveDebugLines = true,
            AutoNullJassLocals = true,
            CompressJassNames = false,
            ValidateWithPjass = false,
            RemoveEditorTriggerFiles = true,
            CleanUnusedWtsStrings = true,
            CleanObjectDataStrings = true,
            OptimizeSlkObjects = File.Exists(settings.War3MpqPath),
            CleanMdxModels = true,
            ReduceMdxKeyframes = true,
            StripIconMipmaps = true,
            RecompressAllMpqFiles = true
        };

        var res = MapOptimizerService.OptimizeMapFile(baseMapPath, outMapPath, opts, settings, liveProject: project);
        Assert.True(res.Success, res.ErrorMessage);
        Assert.True(File.Exists(outMapPath));
        Assert.Equal(1, res.MdxModelsCleaned);
        Assert.Equal(2, res.MdxKeysRemoved);
        Assert.Equal(1, res.BlpTexturesOptimized);

        if (opts.OptimizeSlkObjects)
        {
            Assert.True(res.SlkFieldsMigrated >= 1);
        }
    }

    private static byte[] CreateGradientBgra(int w, int h)
    {
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                px[i] = (byte)(x * 255 / Math.Max(1, w - 1));
                px[i + 1] = (byte)(y * 255 / Math.Max(1, h - 1));
                px[i + 2] = (byte)((x + y) * 127 / Math.Max(1, w + h - 2));
                px[i + 3] = 255;
            }
        }
        return px;
    }

    private static byte[] BuildSyntheticMdxWithGarbageAndStaticKeys()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        bw.Write(Encoding.ASCII.GetBytes("MDLX"));

        // SEQS chunk (1 sequence: 0..1000, 132 bytes)
        bw.Write(Encoding.ASCII.GetBytes("SEQS"));
        bw.Write((uint)132);
        var seqName = new byte[80];
        Encoding.ASCII.GetBytes("Stand").CopyTo(seqName, 0);
        for (int i = 10; i < 30; i++) seqName[i] = 0xAB; // Trailing garbage after '\0'
        bw.Write(seqName);
        bw.Write(0);    // intervalStart
        bw.Write(1000); // intervalEnd
        bw.Write(new byte[132 - 88]);

        // TEXS chunk (1 texture: 268 bytes)
        bw.Write(Encoding.ASCII.GetBytes("TEXS"));
        bw.Write((uint)268);
        bw.Write((uint)0); // replaceableId
        var texName = new byte[260];
        Encoding.ASCII.GetBytes(@"Units\Custom\HeroSkin.blp").CopyTo(texName, 0);
        for (int i = 40; i < 65; i++) texName[i] = 0xCD; // Trailing garbage after '\0'
        bw.Write(texName);
        bw.Write((uint)0); // flags

        // BONE chunk: 1 bone with Node(96 + KGTR(16 + 5*16)) + geosetId(4) + geosetAnimId(4)
        int kgtrSize = 16 + 5 * 16; // 5 keyframes * (4 time + 12 vec3) = 96
        int nodeInc = 96 + kgtrSize;
        int boneChunkSize = nodeInc + 8;

        bw.Write(Encoding.ASCII.GetBytes("BONE"));
        bw.Write((uint)boneChunkSize);
        bw.Write((uint)nodeInc);
        var boneName = new byte[80];
        Encoding.ASCII.GetBytes("Bone_Root").CopyTo(boneName, 0);
        for (int i = 15; i < 25; i++) boneName[i] = 0xEF; // Garbage
        bw.Write(boneName);
        bw.Write(0);  // objectId
        bw.Write(-1); // parentId
        bw.Write(256); // flags (Bone)

        // KGTR linear track: t=0:(1,2,3), t=200:(1,2,3), t=400:(1,2,3), t=600:(1,2,3), t=1000:(5,6,7)
        bw.Write(Encoding.ASCII.GetBytes("KGTR"));
        bw.Write(5);  // count
        bw.Write(1);  // Linear
        bw.Write(-1); // globalSeqId
        WriteKey3(bw, 0, 1f, 2f, 3f);
        WriteKey3(bw, 200, 1f, 2f, 3f);
        WriteKey3(bw, 400, 1f, 2f, 3f);
        WriteKey3(bw, 600, 1f, 2f, 3f);
        WriteKey3(bw, 1000, 5f, 6f, 7f);

        bw.Write(-1); // geosetId
        bw.Write(-1); // geosetAnimationId

        return ms.ToArray();
    }

    private static void WriteKey3(BinaryWriter bw, int time, float x, float y, float z)
    {
        bw.Write(time);
        bw.Write(x);
        bw.Write(y);
        bw.Write(z);
    }
}
