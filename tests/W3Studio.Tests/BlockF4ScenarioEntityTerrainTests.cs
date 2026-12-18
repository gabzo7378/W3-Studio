using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using War3Net.Build.Common;
using War3Net.Build.Extensions;
using War3Net.Build.Info;
using War3Net.Build.Widget;
using W3Studio.Models;
using W3Studio.Services;
using Xunit;

namespace W3Studio.Tests;

public class BlockF4ScenarioEntityTerrainTests
{
    private static MapProject CreateSyntheticMap(int cellsW = 64, int cellsH = 64)
    {
        int w = cellsW + 1;
        int h = cellsH + 1;
        float offX = -cellsW * 64f;
        float offY = -cellsH * 64f;

        var groundTiles = new[] { "Ldrt", "Lgrs", "Lrok", "Lgrd" };
        var cliffTiles = new[] { "CLdi", "CLgr" };

        byte[] w3e;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(Encoding.ASCII.GetBytes("W3E!"));
            bw.Write(11);
            bw.Write((byte)'L');
            bw.Write(0);
            bw.Write(groundTiles.Length);
            foreach (var g in groundTiles) bw.Write(Encoding.ASCII.GetBytes(g));
            bw.Write(cliffTiles.Length);
            foreach (var c in cliffTiles) bw.Write(Encoding.ASCII.GetBytes(c));
            bw.Write(w);
            bw.Write(h);
            bw.Write(offX);
            bw.Write(offY);

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    bw.Write((ushort)8192); // ground height 0
                    bw.Write((ushort)8192); // default dry water raw
                    bw.Write((byte)1);      // Lgrs texture, no flags
                    bw.Write((byte)0);      // variations
                    bw.Write((byte)2);      // cliffTex=0, layer=2
                }
            }
            bw.Flush();
            w3e = ms.ToArray();
        }

        var terrain = new W3TerrainData
        {
            Tileset = 'L',
            GridWidth = w,
            GridHeight = h,
            OffsetX = offX,
            OffsetY = offY,
            RawW3eBytes = w3e,
            GroundHeights = new float[w, h],
            TextureIndices = new byte[w, h],
            CliffLevels = new byte[w, h],
            WaterFlags = new bool[w, h],
            WaterDepths = new float[w, h],
            RampFlags = new bool[w, h],
            BoundaryFlags = new bool[w, h]
        };
        terrain.GroundTiles.AddRange(groundTiles);
        terrain.CliffTiles.AddRange(cliffTiles);

        int headerLen = TerrainBrushService.GetW3eCornerDataOffset(w3e);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                TerrainBrushService.SyncCornerArraysFromRaw(terrain, w3e, x, y, headerLen + (y * w + x) * 7);

        int wpmW = cellsW * 4;
        int wpmH = cellsH * 4;
        var wpm = new byte[16 + wpmW * wpmH];
        Encoding.ASCII.GetBytes("MP3W").CopyTo(wpm, 0);
        BitConverter.GetBytes(0).CopyTo(wpm, 4);
        BitConverter.GetBytes(wpmW).CopyTo(wpm, 8);
        BitConverter.GetBytes(wpmH).CopyTo(wpm, 12);

        var shd = new byte[wpmW * wpmH];

        var info = new MapInfo(MapInfoFormatVersion.v25)
        {
            MapName = "F4 Test Map",
            MapAuthor = "W3Studio",
            MapDescription = "Synthetic F4 fidelity test",
            RecommendedPlayers = "Any",
            Tileset = Tileset.LordaeronSummer,
            FogStyle = FogStyle.Linear,
            GlobalWeather = WeatherType.None,
            CameraBoundsComplements = new RectangleMargins(6, 6, 4, 4),
            PlayableMapAreaWidth = cellsW - 12,
            PlayableMapAreaHeight = cellsH - 8,
            CameraBounds = new Quadrilateral(
                new Vector2(offX + 1024f, offY + 768f),
                new Vector2(-offX - 1024f, -offY - 768f),
                new Vector2(offX + 1024f, -offY - 768f),
                new Vector2(-offX - 1024f, offY + 768f))
        };
        info.Players.Add(new PlayerData
        {
            Id = 0,
            Name = "Player 1",
            Controller = PlayerController.User,
            Race = PlayerRace.Human,
            StartPosition = new Vector2(0f, 0f),
            AllyLowPriorityFlags = new Bitmask32(0),
            AllyHighPriorityFlags = new Bitmask32(0),
            EnemyLowPriorityFlags = new Bitmask32(0),
            EnemyHighPriorityFlags = new Bitmask32(0)
        });
        info.Forces.Add(new ForceData
        {
            Name = "Force 1",
            Flags = ForceFlags.Allied,
            Players = new Bitmask32(1)
        });

        var project = new MapProject
        {
            FilePath = "f4_test.w3x",
            MapName = info.MapName,
            MapAuthor = info.MapAuthor,
            MapDescription = info.MapDescription,
            Terrain = terrain,
            MapInfo = info,
            RawMapScript =
@"globals
    integer udg_dummy = 0
endglobals

function CreateAllDestructables takes nothing returns nothing
endfunction

function CreateAllItems takes nothing returns nothing
endfunction

function CreateAllUnits takes nothing returns nothing
endfunction

function InitCustomPlayerSlots takes nothing returns nothing
endfunction

function InitCustomTeams takes nothing returns nothing
endfunction

function main takes nothing returns nothing
    call SetCameraBounds( -3328.0 + GetCameraMargin(CAMERA_MARGIN_LEFT), -3584.0 + GetCameraMargin(CAMERA_MARGIN_BOTTOM), 3328.0 - GetCameraMargin(CAMERA_MARGIN_RIGHT), 3072.0 - GetCameraMargin(CAMERA_MARGIN_TOP), -3328.0 + GetCameraMargin(CAMERA_MARGIN_LEFT), 3072.0 - GetCameraMargin(CAMERA_MARGIN_TOP), 3328.0 - GetCameraMargin(CAMERA_MARGIN_RIGHT), -3584.0 + GetCameraMargin(CAMERA_MARGIN_BOTTOM) )
    call InitBlizzard(  )
    call CreateAllDestructables(  )
    call CreateAllItems(  )
    call CreateAllUnits(  )
endfunction

function config takes nothing returns nothing
endfunction
"
        };

        project.RawMpqFiles["war3map.w3e"] = w3e;
        project.RawMpqFiles["war3map.wpm"] = wpm;
        project.RawMpqFiles["war3map.shd"] = shd;
        return project;
    }

    [Fact]
    public void ResizeMapTerrain_ExpandsAndCropsIn32CellSteps_SyncsW3eWpmShdW3iAndEntityCoordinates()
    {
        var project = CreateSyntheticMap(64, 64);

        // Non-multiple of 32 must be rejected per WC3 1.27b binary rules
        Assert.Throws<ArgumentException>(() =>
            TerrainOperationsService.ResizeMapTerrain(project, 0, 16, 0, 0));

        // Stamp a distinct terrain corner at (32, 32), pathing subcell at (128, 128), and shadow subcell at (128, 128)
        int hdr = TerrainBrushService.GetW3eCornerDataOffset(project.Terrain.RawW3eBytes!);
        int off32 = hdr + (32 * 65 + 32) * 7;
        project.Terrain.RawW3eBytes![off32] = (byte)(8600 & 0xFF);
        project.Terrain.RawW3eBytes![off32 + 1] = (byte)((8600 >> 8) & 0xFF);
        project.Terrain.RawW3eBytes![off32 + 4] = 0x22; // blight + texture 2
        project.Terrain.RawW3eBytes![off32 + 6] = 0x13; // cliffTex=1, layer=3

        project.RawMpqFiles["war3map.wpm"][16 + 128 * 256 + 128] = 0x0E;
        project.RawMpqFiles["war3map.shd"][128 * 256 + 128] = 0xFF;

        // Place unit right on corner (32, 32) -> world (0, 0)
        var unit = new W3PlacedUnit { Rawcode = "hfoo", CreationNumber = 1, X = 0f, Y = 0f, PlayerId = 0 };
        var doodad = new W3PlacedDoodad { Rawcode = "LTlt", CreationNumber = 2, X = 128f, Y = -128f, IsDestructible = true };
        var region = new W3MapRegion { Name = "Center", CreationNumber = 0, Left = -256f, Right = 256f, Bottom = -256f, Top = 256f };
        var cam = new W3MapCamera { Name = "Cam 1", TargetX = 0f, TargetY = 0f };
        project.PlacedUnits.Add(unit);
        project.PlacedDoodads.Add(doodad);
        project.Regions.Add(region);
        project.Cameras.Add(cam);

        // Expand East (+32) and North (+32): 64x64 -> 96x96
        var res = TerrainOperationsService.ResizeMapTerrain(project, 0, 32, 0, 32, compLeft: 6, compRight: 6, compBottom: 4, compTop: 4);

        Assert.Equal(64, res.OldCellsWidth);
        Assert.Equal(96, res.NewCellsWidth);
        Assert.Equal(96, res.NewCellsHeight);
        Assert.Equal(-2048f, res.ShiftWorldX, 1);
        Assert.Equal(-2048f, res.ShiftWorldY, 1);

        Assert.Equal(97, project.Terrain.GridWidth);
        Assert.Equal(97, project.Terrain.GridHeight);
        Assert.Equal(-6144f, project.Terrain.OffsetX, 1);
        Assert.Equal(-6144f, project.Terrain.OffsetY, 1);

        // Check war3map.w3e, war3map.wpm, war3map.shd byte sizes
        var w3e = project.RawMpqFiles["war3map.w3e"];
        Assert.Equal(hdr + 97 * 97 * 7, w3e.Length);
        int newOff32 = hdr + (32 * 97 + 32) * 7;
        Assert.Equal(8600, BitConverter.ToUInt16(w3e, newOff32));
        Assert.Equal(0x22, w3e[newOff32 + 4]);
        Assert.Equal(0x13, w3e[newOff32 + 6]);

        var wpm = project.RawMpqFiles["war3map.wpm"];
        Assert.Equal(16 + 384 * 384, wpm.Length);
        Assert.Equal(384, BitConverter.ToInt32(wpm, 8));
        Assert.Equal(384, BitConverter.ToInt32(wpm, 12));
        Assert.Equal((byte)0x0E, wpm[16 + 128 * 384 + 128]);

        var shd = project.RawMpqFiles["war3map.shd"];
        Assert.Equal(384 * 384, shd.Length);
        Assert.Equal((byte)0xFF, shd[128 * 384 + 128]);

        // Entity stays anchored on corner (32, 32)!
        Assert.Equal(32f, (unit.X - project.Terrain.OffsetX) / 128f, 2);
        Assert.Equal(32f, (unit.Y - project.Terrain.OffsetY) / 128f, 2);
        Assert.Equal(33f, (doodad.X - project.Terrain.OffsetX) / 128f, 2);
        Assert.Equal(31f, (doodad.Y - project.Terrain.OffsetY) / 128f, 2);
        Assert.Equal(-2304f, region.Left, 1);
        Assert.Equal(-2048f, cam.TargetX, 1);

        // MapInfo playable area & camera bounds updated
        Assert.Equal(84, project.MapInfo!.PlayableMapAreaWidth);
        Assert.Equal(88, project.MapInfo!.PlayableMapAreaHeight);

        // Crop back (-32 East, -32 North) -> 64x64 and verify restoration
        var crop = TerrainOperationsService.ResizeMapTerrain(project, 0, -32, 0, -32);
        Assert.Equal(64, crop.NewCellsWidth);
        Assert.Equal(64, crop.NewCellsHeight);
        Assert.Equal(0f, unit.X, 1);
        Assert.Equal(0f, unit.Y, 1);
    }

    [Fact]
    public void ScenarioW3iRoundtrip_TechUpgradesRandomTables_SerializesBinaryAndValidJass()
    {
        var project = CreateSyntheticMap(64, 64);
        var info = project.MapInfo!;
        info.MapFlags |= MapFlags.UseCustomTechtree | MapFlags.UseCustomAbilities | MapFlags.UseCustomUpgrades;

        info.TechData.Add(new TechData
        {
            Id = WarcraftBaseDataService.RawcodeToInt("hfoo"),
            Players = new Bitmask32(0b0011) // Players 1 & 2
        });
        info.TechData.Add(new TechData
        {
            Id = WarcraftBaseDataService.RawcodeToInt("AHbz"),
            Players = new Bitmask32(0b0001) // Player 1
        });

        info.UpgradeData.Add(new UpgradeData
        {
            Id = WarcraftBaseDataService.RawcodeToInt("Rhme"),
            Level = 2,
            Availability = UpgradeAvailability.Researched,
            Players = new Bitmask32(0b0001)
        });
        info.UpgradeData.Add(new UpgradeData
        {
            Id = WarcraftBaseDataService.RawcodeToInt("Rhar"),
            Level = 0,
            Availability = UpgradeAvailability.Unavailable,
            Players = new Bitmask32(0b0010)
        });

        var rut = new RandomUnitTable
        {
            Index = 0,
            Name = "Creep Camp A",
            Types = new List<WidgetType> { WidgetType.Unit, WidgetType.Unit },
            UnitSets = new List<RandomUnitSet>
            {
                new()
                {
                    Chance = 60,
                    UnitIds = new[]
                    {
                        WarcraftBaseDataService.RawcodeToInt("ngna"),
                        WarcraftBaseDataService.RawcodeToInt("ngns")
                    }
                },
                new()
                {
                    Chance = 40,
                    UnitIds = new[]
                    {
                        WarcraftBaseDataService.RawcodeToInt("ntrt"),
                        WarcraftBaseDataService.RawcodeToInt("ntrh")
                    }
                }
            }
        };
        Assert.NotNull(info.RandomUnitTables);
        info.RandomUnitTables!.Add(rut);

        var rit = new RandomItemTable
        {
            Index = 0,
            Name = "Potion Drops",
            ItemSets = new List<RandomItemSet>
            {
                new()
                {
                    Items = new List<RandomItemSetItem>
                    {
                        new() { ItemId = WarcraftBaseDataService.RawcodeToInt("phea"), Chance = 50 },
                        new() { ItemId = WarcraftBaseDataService.RawcodeToInt("pman"), Chance = 50 }
                    }
                }
            }
        };
        Assert.NotNull(info.RandomItemTables);
        info.RandomItemTables!.Add(rit);

        MapScriptSyncService.SyncScenarioToW3iAndJass(project);

        // 1. Verify lossless binary roundtrip of war3map.w3i
        Assert.True(project.RawMpqFiles.TryGetValue("war3map.w3i", out var w3iBytes));
        MapInfo roundtripped;
        using (var ms = new MemoryStream(w3iBytes!))
        using (var br = new BinaryReader(ms, Encoding.UTF8))
            roundtripped = br.ReadMapInfo();

        Assert.Equal(2, roundtripped.TechData.Count);
        Assert.Equal("hfoo", WarcraftBaseDataService.IntToRawcode(roundtripped.TechData[0].Id));
        Assert.True(roundtripped.TechData[0].Players[0]);
        Assert.True(roundtripped.TechData[0].Players[1]);
        Assert.False(roundtripped.TechData[0].Players[2]);

        Assert.Equal(2, roundtripped.UpgradeData.Count);
        Assert.Equal(UpgradeAvailability.Researched, roundtripped.UpgradeData[0].Availability);
        Assert.Equal(2, roundtripped.UpgradeData[0].Level);
        Assert.Equal(UpgradeAvailability.Unavailable, roundtripped.UpgradeData[1].Availability);

        Assert.NotNull(roundtripped.RandomUnitTables);
        Assert.Single(roundtripped.RandomUnitTables);
        Assert.Equal("Creep Camp A", roundtripped.RandomUnitTables[0].Name);
        Assert.Equal(2, roundtripped.RandomUnitTables[0].UnitSets.Count);
        Assert.Equal(60, roundtripped.RandomUnitTables[0].UnitSets[0].Chance);

        Assert.NotNull(roundtripped.RandomItemTables);
        Assert.Single(roundtripped.RandomItemTables);
        Assert.Equal("Potion Drops", roundtripped.RandomItemTables[0].Name);
        Assert.Equal(2, roundtripped.RandomItemTables[0].ItemSets[0].Items.Count);

        // 2. Verify authentic war3map.j functions emitted
        var jass = project.RawMapScript;
        Assert.Contains("function InitTechTree takes nothing returns nothing", jass);
        Assert.Contains("call SetPlayerTechMaxAllowed( Player(0), 'hfoo', 0 )", jass);
        Assert.Contains("call SetPlayerAbilityAvailable( Player(0), 'AHbz', false )", jass);
        Assert.Contains("call SetPlayerTechResearched( Player(0), 'Rhme', 3 )", jass);
        Assert.Contains("call SetPlayerTechMaxAllowed( Player(1), 'Rhar', 0 )", jass);
        Assert.Contains("call InitTechTree(  )", jass);

        Assert.Contains("integer array           gg_rg_000", jass);
        Assert.Contains("function InitRandomGroups takes nothing returns nothing", jass);
        Assert.Contains("call RandomDistReset(  )", jass);
        Assert.Contains("call RandomDistAddItem( 0, 60 )", jass);
        Assert.Contains("set gg_rg_000[0] = 'ngna'", jass);
        Assert.Contains("set gg_rg_000[1] = 'ngns'", jass);
        Assert.Contains("call InitRandomGroups(  )", jass);
    }

    [Fact]
    public void UnitInventoryRandomDataAndDoodadFlags_RoundtripInDooAndJass()
    {
        var project = CreateSyntheticMap(64, 64);
        var baseData = new WarcraftBaseDataService();

        var hero = new W3PlacedUnit
        {
            Rawcode = "Hpal",
            Name = "Paladin",
            CreationNumber = 10,
            PlayerId = 0,
            X = 100f,
            Y = 200f,
            Level = 5,
            TargetAcquisition = -2f, // Camp
            RandomDataMode = -1
        };
        hero.InventoryItems.Add(new W3InventorySlotItem { Slot = 0, ItemRawcode = "phea" });
        hero.InventoryItems.Add(new W3InventorySlotItem { Slot = 2, ItemRawcode = "rat6" });
        hero.InventoryItems.Add(new W3InventorySlotItem { Slot = 5, ItemRawcode = "stwp" });
        project.PlacedUnits.Add(hero);

        var randGlobal = new W3PlacedUnit
        {
            Rawcode = "YYU0",
            Name = "Random Unit",
            CreationNumber = 11,
            PlayerId = 12,
            X = -300f,
            Y = 150f,
            RandomDataMode = 1,
            RandomGlobalTableId = 0,
            RandomGlobalTableColumn = 1
        };
        project.PlacedUnits.Add(randGlobal);

        var randCustom = new W3PlacedUnit
        {
            Rawcode = "uDNR",
            Name = "Custom Random",
            CreationNumber = 12,
            PlayerId = 12,
            X = -400f,
            Y = 150f,
            RandomDataMode = 2
        };
        randCustom.RandomCustomUnits.Add(new W3RandomUnitEntry { UnitRawcode = "ngna", Chance = 70 });
        randCustom.RandomCustomUnits.Add(new W3RandomUnitEntry { UnitRawcode = "ngns", Chance = 30 });
        project.PlacedUnits.Add(randCustom);

        var dest = new W3PlacedDoodad
        {
            Rawcode = "LTlt",
            Name = "Summer Tree Wall",
            CreationNumber = 20,
            X = 256f,
            Y = 256f,
            Scale = 1.5f,
            ScaleY = 0.8f,
            ScaleZ = 2.0f,
            Variation = 3,
            Life = 75,
            Flags = (byte)(DoodadState.Normal | DoodadState.WithZ), // 6 = Normal | WithZ
            IsDestructible = true
        };
        project.PlacedDoodads.Add(dest);

        MapScriptSyncService.SyncUnitsAndDoodadsToDooAndJass(project, baseData);

        // 1. Verify war3mapUnits.doo binary roundtrip
        var uBytes = project.RawMpqFiles["war3mapUnits.doo"];
        MapUnits parsedUnits;
        using (var ms = new MemoryStream(uBytes))
        using (var br = new BinaryReader(ms, Encoding.UTF8))
            parsedUnits = br.ReadMapUnits();

        Assert.Equal(3, parsedUnits.Units.Count);
        var uHero = parsedUnits.Units[0];
        Assert.Equal(-2f, uHero.TargetAcquisition);
        Assert.Equal(3, uHero.InventoryData.Count);
        Assert.Equal(0, uHero.InventoryData[0].Slot);
        Assert.Equal("phea", WarcraftBaseDataService.IntToRawcode(uHero.InventoryData[0].ItemId));
        Assert.Equal(2, uHero.InventoryData[1].Slot);
        Assert.Equal("rat6", WarcraftBaseDataService.IntToRawcode(uHero.InventoryData[1].ItemId));
        Assert.Equal(5, uHero.InventoryData[2].Slot);
        Assert.Equal("stwp", WarcraftBaseDataService.IntToRawcode(uHero.InventoryData[2].ItemId));

        var uRandGlobal = Assert.IsType<RandomUnitGlobalTable>(parsedUnits.Units[1].RandomData);
        Assert.Equal(0, uRandGlobal.TableId);
        Assert.Equal(1, uRandGlobal.Column);

        var uRandCustom = Assert.IsType<RandomUnitCustomTable>(parsedUnits.Units[2].RandomData);
        Assert.Equal(2, uRandCustom.RandomUnits.Count);
        Assert.Equal("ngna", WarcraftBaseDataService.IntToRawcode(uRandCustom.RandomUnits[0].UnitId));
        Assert.Equal(70, uRandCustom.RandomUnits[0].Chance);

        // 2. Verify war3map.doo binary roundtrip (non-uniform scale, variation, life, state)
        var dBytes = project.RawMpqFiles["war3map.doo"];
        MapDoodads parsedDoodads;
        using (var ms = new MemoryStream(dBytes))
        using (var br = new BinaryReader(ms, Encoding.UTF8))
            parsedDoodads = br.ReadMapDoodads();

        Assert.Single(parsedDoodads.Doodads);
        var dd = parsedDoodads.Doodads[0];
        Assert.Equal(1.5f, dd.Scale.X, 2);
        Assert.Equal(0.8f, dd.Scale.Y, 2);
        Assert.Equal(2.0f, dd.Scale.Z, 2);
        Assert.Equal(3, dd.Variation);
        Assert.Equal((byte)75, dd.Life);
        Assert.Equal(DoodadState.Normal | DoodadState.WithZ, dd.State);

        // 3. Verify war3map.j emits UnitAddItemToSlotById + SetUnitAcquireRange(200.0)
        var jass = project.RawMapScript;
        Assert.Contains("call SetUnitAcquireRange( u, 200.0 )", jass);
        Assert.Contains("call UnitAddItemToSlotById( u, 'phea', 0 )", jass);
        Assert.Contains("call UnitAddItemToSlotById( u, 'rat6', 2 )", jass);
        Assert.Contains("call UnitAddItemToSlotById( u, 'stwp', 5 )", jass);
    }

    [Fact]
    public void TerrainBlockCopyPaste_PreservesRawW3eCornersAndRelativeEntities()
    {
        var project = CreateSyntheticMap(64, 64);
        var raw = project.Terrain.RawW3eBytes!;
        int hdr = TerrainBrushService.GetW3eCornerDataOffset(raw);
        int w = project.Terrain.GridWidth;

        // Paint distinct terrain inside (10..15, 10..15)
        for (int y = 10; y <= 15; y++)
        {
            for (int x = 10; x <= 15; x++)
            {
                int off = hdr + (y * w + x) * 7;
                ushort hRaw = (ushort)(8192 + (x - 10) * 20 + (y - 10) * 12);
                raw[off] = (byte)(hRaw & 0xFF);
                raw[off + 1] = (byte)((hRaw >> 8) & 0xFF);
                raw[off + 4] = 0x23; // blight + groundTex 3
                raw[off + 6] = 0x13; // cliffTex 1, layer 3
                TerrainBrushService.SyncCornerArraysFromRaw(project.Terrain, raw, x, y, off);
            }
        }

        float srcOriginX = project.Terrain.OffsetX + 10 * 128f;
        float srcOriginY = project.Terrain.OffsetY + 10 * 128f;
        project.PlacedUnits.Add(new W3PlacedUnit
        {
            Rawcode = "hfoo",
            CreationNumber = 1,
            PlayerId = 0,
            X = srcOriginX + 192f,
            Y = srcOriginY + 256f
        });
        project.PlacedDoodads.Add(new W3PlacedDoodad
        {
            Rawcode = "LTlt",
            CreationNumber = 2,
            X = srcOriginX + 320f,
            Y = srcOriginY + 128f,
            IsDestructible = true
        });

        var block = TerrainOperationsService.CopyTerrainBlock(project, 10, 10, 15, 15, includeEntities: true);
        Assert.Equal(6, block.WidthCorners);
        Assert.Equal(6, block.HeightCorners);
        Assert.Single(block.Units);
        Assert.Single(block.Doodads);

        var dab = TerrainOperationsService.PasteTerrainBlock(
            project, 30, 30, block, pasteEntities: true,
            out var undoBefore, out var undoAfter,
            out var pastedUnits, out var pastedDoodads);

        Assert.True(dab.Modified);
        Assert.True(dab.CliffsChanged);
        Assert.Equal(36, undoBefore.Count);
        Assert.Equal(36, undoAfter.Count);
        Assert.Single(pastedUnits);
        Assert.Single(pastedDoodads);

        // Verify byte-for-byte corner parity between (10..15) and (30..35)
        for (int ly = 0; ly < 6; ly++)
        {
            for (int lx = 0; lx < 6; lx++)
            {
                int srcOff = hdr + ((10 + ly) * w + (10 + lx)) * 7;
                int dstOff = hdr + ((30 + ly) * w + (30 + lx)) * 7;
                for (int b = 0; b < 7; b++)
                    Assert.Equal(raw[srcOff + b], raw[dstOff + b]);
            }
        }

        // Verify relative entity placement + fresh CreationNumbers
        float dstOriginX = project.Terrain.OffsetX + 30 * 128f;
        float dstOriginY = project.Terrain.OffsetY + 30 * 128f;
        Assert.Equal(dstOriginX + 192f, pastedUnits[0].X, 1);
        Assert.Equal(dstOriginY + 256f, pastedUnits[0].Y, 1);
        Assert.NotEqual(1, pastedUnits[0].CreationNumber);
        Assert.Equal(dstOriginX + 320f, pastedDoodads[0].X, 1);
        Assert.Equal(dstOriginY + 128f, pastedDoodads[0].Y, 1);
        Assert.NotEqual(2, pastedDoodads[0].CreationNumber);
    }

    [Fact]
    public void TerrainBrush_WaterShorelinePropagationAndStrictRampRules_MatchWe127b()
    {
        var project = CreateSyntheticMap(64, 64);
        var raw = project.Terrain.RawW3eBytes!;
        int hdr = TerrainBrushService.GetW3eCornerDataOffset(raw);
        int w = project.Terrain.GridWidth;

        // 1. Paint shallow water at center corner (20, 20)
        float wx20 = project.Terrain.OffsetX + 20 * 128f;
        float wy20 = project.Terrain.OffsetY + 20 * 128f;
        var waterState = new TerrainStrokeState();
        var waterOpts = new TerrainBrushOptions
        {
            ApplyCliff = true,
            CliffTool = TerrainCliffTool.Water,
            WaterDepthMode = TerrainWaterDepthMode.Shallow,
            BrushSize = 1
        };

        var waterDab = TerrainBrushService.ApplyDabDetailed(project, wx20, wy20, waterOpts, true, waterState);
        Assert.True(waterDab.Modified);
        Assert.True(waterDab.CliffsChanged);

        int off20 = hdr + (20 * w + 20) * 7;
        Assert.Equal(1, raw[off20 + 6] & 0x0F); // Shallow bed = layer 1
        Assert.True((raw[off20 + 4] & 0x40) != 0); // Water flag set
        Assert.Equal((ushort)8448, (ushort)(BitConverter.ToUInt16(raw, off20 + 2) & 0x3FFF));

        // Adjacent dry shoreline corner (21, 20) must remain dry (no 0x40) BUT inherit waterRaw == 8448
        int off21 = hdr + (20 * w + 21) * 7;
        Assert.Equal(0, raw[off21 + 4] & 0x40);
        Assert.Equal((ushort)8448, (ushort)(BitConverter.ToUInt16(raw, off21 + 2) & 0x3FFF));

        // 2. Build a 1-level cliff step at x >= 40 (layer 3) and a 2-level cliff step at x >= 50 (layer 4)
        for (int y = 30; y <= 40; y++)
        {
            for (int x = 40; x <= 44; x++)
            {
                int off = hdr + (y * w + x) * 7;
                raw[off + 6] = 3; // 1-level step from layer 2
            }
            for (int x = 50; x <= 54; x++)
            {
                int off = hdr + (y * w + x) * 7;
                raw[off + 6] = 4; // 2-level step from layer 2
            }
        }

        var rampOpts = new TerrainBrushOptions
        {
            ApplyCliff = true,
            CliffTool = TerrainCliffTool.Ramp,
            BrushSize = 2
        };

        // Paint ramp on 1-level cliff edge (x = 40, y = 35): MUST apply 0x10
        float wx40 = project.Terrain.OffsetX + 40 * 128f;
        float wy35 = project.Terrain.OffsetY + 35 * 128f;
        var ramp1 = TerrainBrushService.ApplyDabDetailed(project, wx40, wy35, rampOpts, true, new TerrainStrokeState());
        Assert.True(ramp1.Modified);
        Assert.True((raw[hdr + (35 * w + 40) * 7 + 4] & 0x10) != 0);
        Assert.True((raw[hdr + (35 * w + 39) * 7 + 4] & 0x10) != 0);

        // Paint ramp on 2-level cliff edge (x = 50, y = 35): WE 1.27b MUST reject 0x10
        float wx50 = project.Terrain.OffsetX + 50 * 128f;
        var ramp2 = TerrainBrushService.ApplyDabDetailed(project, wx50, wy35, rampOpts, true, new TerrainStrokeState());
        Assert.False(ramp2.Modified);
        Assert.Equal(0, raw[hdr + (35 * w + 50) * 7 + 4] & 0x10);
        Assert.Equal(0, raw[hdr + (35 * w + 49) * 7 + 4] & 0x10);
    }
}
