using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using War3Net.Build.Extensions;
using War3Net.Build.Info;
using War3Net.IO.Mpq;
using W3Studio.Services;
using Xunit;

namespace W3Studio.Tests;

public class TestMapRunnerTests
{
    private const string SampleWorldEditorScript = """
function InitCustomPlayerSlots takes nothing returns nothing
    // Player 0
    call SetPlayerStartLocation( Player(0), 0 )
    call SetPlayerColor( Player(0), ConvertPlayerColor(0) )
    call SetPlayerRacePreference( Player(0), RACE_PREF_HUMAN )
    call SetPlayerRaceSelectable( Player(0), true )
    call SetPlayerController( Player(0), MAP_CONTROL_USER )

    // Player 1
    call SetPlayerStartLocation( Player(1), 1 )
    call SetPlayerColor( Player(1), ConvertPlayerColor(1) )
    call SetPlayerRacePreference( Player(1), RACE_PREF_ORC )
    call SetPlayerRaceSelectable( Player(1), true )
    call SetPlayerController( Player(1), MAP_CONTROL_USER )
endfunction

function InitCustomTeams takes nothing returns nothing
    call SetPlayerTeam( Player(0), 0 )
    call SetPlayerTeam( Player(1), 0 )
endfunction

function main takes nothing returns nothing
endfunction

function config takes nothing returns nothing
    call SetMapName( "Test" )
    call SetPlayers( 2 )
    call SetTeams( 2 )
    call DefineStartLocation( 0, -5184.0, 2944.0 )
    call DefineStartLocation( 1, 4672.0, 2944.0 )
    call InitCustomPlayerSlots(  )
    call SetPlayerSlotAvailable( Player(0), MAP_CONTROL_USER )
    call SetPlayerSlotAvailable( Player(1), MAP_CONTROL_USER )
    call InitGenericPlayerSlots(  )
endfunction
""";

    [Fact]
    public void ReleaseNamedEventHandle_Releases_Live_Windows_Named_Event()
    {
        string uniqueEventName = "W3StudioTestEvent_" + Guid.NewGuid().ToString("N");
        // Keep handle open in our own process (simulating war3.exe holding "Warcraft III Game Application")
        var ev1 = new EventWaitHandle(false, EventResetMode.ManualReset, uniqueEventName, out bool created1);
        Assert.True(created1);

        // Before release: opening the same named event reports createdNew == false (just like a 2nd war3.exe)
        using (var probeBefore = new EventWaitHandle(false, EventResetMode.ManualReset, uniqueEventName, out bool createdBefore))
        {
            Assert.False(createdBefore);
        }

        // Release ONLY that named Event handle from our process
        bool released = TestMapRunnerService.ReleaseNamedEventHandleInProcess(Environment.ProcessId, uniqueEventName);
        Assert.True(released);

        // After release: creating the same named event succeeds as BRAND NEW (createdNew == true)!
        using var ev2 = new EventWaitHandle(false, EventResetMode.ManualReset, uniqueEventName, out bool createdAfter);
        Assert.True(createdAfter);

        // Suppress finalizer on ev1 whose native handle was intentionally closed via DUPLICATE_CLOSE_SOURCE
        GC.SuppressFinalize(ev1);
        GC.SuppressFinalize(ev1.SafeWaitHandle);
    }

    [Fact]
    public void RemapConfigFunctionForPlayer_Player2_Rewrites_InitCustomPlayerSlots_And_Config_Without_Invalid_Natives()
    {
        string remapped = TestMapRunnerService.RemapConfigFunctionForPlayer(SampleWorldEditorScript, targetPlayerSlot: 1);

        Assert.DoesNotContain("SetPlayerSlotState", remapped);
        Assert.Contains("call SetPlayerController( Player(0), MAP_CONTROL_COMPUTER )", remapped);
        Assert.Contains("call SetPlayerController( Player(1), MAP_CONTROL_USER )", remapped);
        Assert.Contains("call SetPlayerSlotAvailable( Player(0), MAP_CONTROL_COMPUTER )", remapped);
        Assert.Contains("call SetPlayerSlotAvailable( Player(1), MAP_CONTROL_USER )", remapped);
        AssertValidWithPjassIfPresent(remapped);
    }

    [Fact]
    public void RemapConfigFunctionForPlayer_Player5_On_2PlayerMap_Adds_Slot_StartLoc_Team_And_Bumps_SetPlayers()
    {
        string remapped = TestMapRunnerService.RemapConfigFunctionForPlayer(SampleWorldEditorScript, targetPlayerSlot: 4);

        Assert.DoesNotContain("SetPlayerSlotState", remapped);
        Assert.Contains("call SetPlayers( 5 )", remapped);
        Assert.Contains("call DefineStartLocation( 4, -5184.0, 2944.0 )", remapped);
        Assert.Contains("call SetPlayerController( Player(0), MAP_CONTROL_COMPUTER )", remapped);
        Assert.Contains("call SetPlayerController( Player(1), MAP_CONTROL_COMPUTER )", remapped);
        Assert.Contains("call SetPlayerController( Player(4), MAP_CONTROL_USER )", remapped);
        Assert.Contains("call SetPlayerSlotAvailable( Player(4), MAP_CONTROL_USER )", remapped);
        Assert.Contains("call SetPlayerTeam( Player(4), 0 )", remapped);
        AssertValidWithPjassIfPresent(remapped);
    }

    [Fact]
    public void BuildPlayerRemappedTestCopy_Updates_W3i_Hm3w_And_Script_On_Real_Map()
    {
        const string sampleMap = @"F:\WARCRAFT\Warcraft III 1.27\Maps\Test\(2)EchoIsles.w3x";
        if (!File.Exists(sampleMap))
            return;

        string tmpOut = Path.Combine(Path.GetTempPath(), $"W3StudioRemapTest_{Guid.NewGuid():N}.w3x");
        try
        {
            TestMapRunnerService.BuildPlayerRemappedTestCopy(sampleMap, tmpOut, targetPlayerSlot: 1);
            Assert.True(File.Exists(tmpOut));

            // Verify HM3W header flags cleared MeleeMap and enabled CustomForces
            var raw = File.ReadAllBytes(tmpOut);
            Assert.Equal((byte)'H', raw[0]);
            Assert.Equal((byte)'M', raw[1]);
            int pos = 8;
            while (pos < 480 && raw[pos] != 0) pos++;
            int hm3wFlags = BitConverter.ToInt32(raw, pos + 1);
            Assert.True((hm3wFlags & (int)MapFlags.UseCustomForces) != 0);
            Assert.True((hm3wFlags & (int)MapFlags.FixedPlayerSettingsForCustomForces) != 0);
            Assert.Equal(0, hm3wFlags & (int)MapFlags.MeleeMap);

            // Verify war3map.w3i and war3map.j inside repacked MPQ
            using var fs = new FileStream(tmpOut, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Position = 512;
            using var arc = MpqArchive.Open(fs, false);

            using (var w3iStream = arc.OpenFile("war3map.w3i"))
            using (var br = new BinaryReader(w3iStream))
            {
                var info = br.ReadMapInfo();
                Assert.False(info.MapFlags.HasFlag(MapFlags.MeleeMap));
                Assert.True(info.MapFlags.HasFlag(MapFlags.UseCustomForces));
                Assert.Equal(PlayerController.Computer, info.Players.First(p => p.Id == 0).Controller);
                Assert.Equal(PlayerController.User, info.Players.First(p => p.Id == 1).Controller);
            }

            using (var jStream = arc.OpenFile("war3map.j"))
            using (var sr = new StreamReader(jStream, Encoding.UTF8))
            {
                var jass = sr.ReadToEnd();
                Assert.DoesNotContain("SetPlayerSlotState", jass);
                Assert.Contains("SetPlayerController( Player(0), MAP_CONTROL_COMPUTER )", jass);
                Assert.Contains("SetPlayerController( Player(1), MAP_CONTROL_USER )", jass);
                AssertValidWithPjassIfPresent(jass);
            }
        }
        finally
        {
            try { if (File.Exists(tmpOut)) File.Delete(tmpOut); } catch { }
        }
    }

    private static void AssertValidWithPjassIfPresent(string jassScript)
    {
        var toolsDir = @"F:\WARCRAFT\HERRAMIENTAS\W3 STUDIO\src\W3Studio\Tools";
        var pjass = Path.Combine(toolsDir, "pjass.exe");
        var commonJ = Path.Combine(toolsDir, "common.j");
        var blizzardJ = Path.Combine(toolsDir, "blizzard.j");
        if (!File.Exists(pjass) || !File.Exists(commonJ) || !File.Exists(blizzardJ))
            return;

        var tmpJ = Path.Combine(Path.GetTempPath(), $"w3test_{Guid.NewGuid():N}.j");
        try
        {
            File.WriteAllText(tmpJ, jassScript, new UTF8Encoding(false));
            var psi = new ProcessStartInfo
            {
                FileName = pjass,
                Arguments = $"\"{commonJ}\" \"{blizzardJ}\" \"{tmpJ}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(15_000);
            Assert.True(p.ExitCode == 0, $"pjass failed (exit {p.ExitCode}):\n{stdout}\n{stderr}");
        }
        finally
        {
            try { if (File.Exists(tmpJ)) File.Delete(tmpJ); } catch { }
        }
    }
}
