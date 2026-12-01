using System;
using System.Linq;
using System.Threading.Tasks;
using War3Net.Build.Info;
using W3Studio.Models;
using W3Studio.Services;
using Xunit;

namespace W3Studio.Tests;

public sealed class BlockO6CompatibilityTests
{
    [Fact]
    public void NativeVjassTranspiler_HandlesBareCrLineEndingsAndUtf8Bom()
    {
        // Classic map-protector style bare-CR ('\r') script with leading UTF-8 BOM (\uFEFF)
        string bareCrScript = "\uFEFF" + string.Join("\r", new[]
        {
            "library BareCrLib",
            "    globals",
            "        public integer Counter = 0",
            "    endglobals",
            "    public function Bump takes nothing returns nothing",
            "        set Counter = Counter + 1",
            "    endfunction",
            "endlibrary",
            "function main takes nothing returns nothing",
            "    call BareCrLib_Bump()",
            "endfunction"
        });

        Assert.True(NativeVjassTranspilerService.ContainsVjassOrZincConstructs(bareCrScript));

        var res = NativeVjassTranspilerService.Transpile(bareCrScript, "dota_protector_style.j");
        Assert.True(res.Success, string.Join(" | ", res.Diagnostics.Select(d => d.Message)));
        Assert.False(res.CompiledScript.StartsWith('\uFEFF'));
        Assert.DoesNotContain("\r", res.CompiledScript);
        Assert.Contains("integer BareCrLib_Counter = 0", res.CompiledScript);
        Assert.Contains("function BareCrLib_Bump takes nothing returns nothing", res.CompiledScript);
    }

    [Fact]
    public async Task JassCompiler_IgnoresBlzInsideStringsAndChecksDebugLocalsAndConstantFunctions()
    {
        var compiler = new JassCompilerService();
        var settings = new WorkspaceSettings
        {
            EnableNativeVjassCompiler = true,
            EnableAutoNullLocals = false
        };

        // Valid 1.27b script with "BlzSetUnitName(" inside a string literal + constant function + bare-CR endings
        string validScript = string.Join("\r", new[]
        {
            "constant function GetMagic takes nothing returns integer",
            "    local integer x = 42",
            "    return x",
            "endfunction",
            "function main takes nothing returns nothing",
            "    local string msg = \"Do not use BlzSetUnitName(u) on 1.27b\"",
            "    debug call BJDebugMsg(msg)",
            "endfunction"
        });
        var ok = await compiler.ValidateAndCompileAsync(validScript, settings, "valid_127b.j");
        Assert.True(ok.Success, string.Join(" | ", ok.Diagnostics.Select(d => $"{d.Severity} L{d.Line}: {d.Message}")));

        // Invalid 1.27b script: local declared AFTER a 'debug call' inside a constant function + real Blz call
        string invalidScript = string.Join("\n", new[]
        {
            "constant function BadFunc takes nothing returns nothing",
            "    debug call BJDebugMsg(\"hi\")",
            "    local integer lateVar = 1",
            "    call BlzSetUnitMaxHP(null, 500)",
            "endfunction"
        });
        var bad = await compiler.ValidateAndCompileAsync(invalidScript, settings, "bad_127b.j");
        Assert.False(bad.Success);
        Assert.Contains(bad.Diagnostics, d => d.Message.Contains("local", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(bad.Diagnostics, d => d.Message.Contains("BlzSetUnitMaxHP", StringComparison.Ordinal));
    }

    [Fact]
    public void MapFormatProfileService_DiagnosesClassicRocBareCrAndReforgedEraMaps()
    {
        // 1. Classic TFT 1.27b melee map with bare-CR + BOM script
        var classic = new MapProject
        {
            RawMapScript = "\uFEFFfunction config takes nothing returns nothing\rendfunction",
            MapInfo = new MapInfo(MapInfoFormatVersion.v25)
            {
                MapFlags = MapFlags.MeleeMap
            }
        };
        classic.Terrain.RawW3eBytes = new byte[] { (byte)'W', (byte)'3', (byte)'E', (byte)'!', 11, 0, 0, 0 };
        classic.RawMpqFiles["war3map.w3u"] = BitConverter.GetBytes(2);

        var profClassic = Wc3MapFormatProfileService.AnalyzeProject(classic);
        Assert.Equal(25, profClassic.W3iVersion);
        Assert.Equal(11, profClassic.W3eVersion);
        Assert.Equal(2, profClassic.MaxObjectDataVersion);
        Assert.Equal("JASS", profClassic.ScriptLanguage);
        Assert.True(profClassic.IsMeleeMap);
        Assert.True(profClassic.HasBareCrLineEndings);
        Assert.True(profClassic.HasUtf8BomScript);
        Assert.False(profClassic.IsReforgedEra);

        // 2. Reforged v33 + v12 w3e + v3 object data + war3map.lua
        var reforged = new MapProject();
        reforged.RawMpqFiles["war3map.w3i"] = BitConverter.GetBytes(33);
        reforged.RawMpqFiles["war3map.w3e"] = new byte[] { (byte)'W', (byte)'3', (byte)'E', (byte)'!', 12, 0, 0, 0 };
        reforged.RawMpqFiles["war3map.w3u"] = BitConverter.GetBytes(3);
        reforged.RawMpqFiles["war3map.lua"] = System.Text.Encoding.UTF8.GetBytes("function main() end");

        var profRef = Wc3MapFormatProfileService.AnalyzeProject(reforged);
        Assert.Equal(33, profRef.W3iVersion);
        Assert.Equal(12, profRef.W3eVersion);
        Assert.Equal(3, profRef.MaxObjectDataVersion);
        Assert.Equal("Lua", profRef.ScriptLanguage);
        Assert.True(profRef.IsReforgedEra);
        Assert.Contains(profRef.CompatibilityNotes, n => n.Contains("Lua", StringComparison.OrdinalIgnoreCase));

        // 3. RoC v1 w3u without w3t
        var roc = new MapProject();
        roc.RawMpqFiles["war3map.w3u"] = BitConverter.GetBytes(1);
        var profRoc = Wc3MapFormatProfileService.AnalyzeProject(roc);
        Assert.True(profRoc.HasRocW3uWithoutW3t);
    }
}
