using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using W3Studio.Models;
using W3Studio.Services;
using Xunit;

namespace W3Studio.Tests;

public sealed class BlockBVjassZincTests : IDisposable
{
    private readonly string _tempDir;

    public BlockBVjassZincTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"W3Studio_BlockB_{Guid.NewGuid():N}");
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
    public void TextMacros_ExpandParametersOptionalAndDetectMissingMacros()
    {
        const string source = """
            //! textmacro MakeAdder takes NAME, DELTA
            function Add_$NAME$ takes integer x returns integer
                return x + $DELTA$
            endfunction
            //! endtextmacro

            //! runtextmacro MakeAdder("Five", "5")
            //! runtextmacro optional NonExistentOptional("Ignored")

            function main takes nothing returns nothing
                local integer v = Add_Five(10)
            endfunction
            """;

        var res = NativeVjassTranspilerService.Transpile(source, "macros.j");
        Assert.True(res.Success);
        Assert.Equal(1, res.TextMacrosExpanded);
        Assert.Contains("function Add_Five takes integer x returns integer", res.CompiledScript);
        Assert.Contains("return x + 5", res.CompiledScript);
        Assert.DoesNotContain("//! textmacro", res.CompiledScript);

        const string missingNonOptional = """
            //! runtextmacro MissingRequired("1")
            """;
        var errRes = NativeVjassTranspilerService.Transpile(missingNonOptional, "missing.j");
        Assert.False(errRes.Success);
        Assert.Contains(errRes.Diagnostics, d => d.Message.Contains("MissingRequired", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VjassLibrariesScopesStructsAndGlobals_CompileNativelyAndPassPjass()
    {
        const string source = """
            globals
                integer udg_GlobalCounter = 0
            endglobals

            library HighLevel initializer InitHigh requires CoreMath, optional OptionalLib
                globals
                    private integer callCount = 0
                endglobals

                private function Increment takes integer by returns nothing
                    set callCount = callCount + by
                    set udg_GlobalCounter = udg_GlobalCounter + callCount
                endfunction

                public function RunStep takes nothing returns nothing
                    local Vec2 v = Vec2.create(3.0, 4.0)
                    call v.scale(2.0)
                    call Increment(1)
                    call v.destroy()
                endfunction

                private function InitHigh takes nothing returns nothing
                    call RunStep()
                endfunction
            endlibrary

            library CoreMath
                public struct Vec2
                    real x = 0.0
                    real y = 0.0
                    static integer activeCount = 0

                    static method create takes real ax, real ay returns thistype
                        local thistype this = allocate()
                        set this.x = ax
                        set .y = ay
                        set activeCount = activeCount + 1
                        return this
                    endmethod

                    method scale takes real factor returns nothing
                        set .x = .x * factor
                        set this.y = this.y * factor
                    endmethod

                    method onDestroy takes nothing returns nothing
                        set Vec2.activeCount = Vec2.activeCount - 1
                    endmethod
                endstruct
            endlibrary

            scope ArenaHelper initializer SetupArena
                globals
                    private string tag = "Arena"
                endglobals

                public function Announce takes player p returns nothing
                    call DisplayTextToPlayer(p, 0.0, 0.0, tag)
                endfunction

                private function SetupArena takes nothing returns nothing
                    call HighLevel_RunStep()
                endfunction
            endscope

            function InitGlobals takes nothing returns nothing
            endfunction

            function main takes nothing returns nothing
                call InitGlobals()
                call ArenaHelper_Announce(Player(0))
            endfunction
            """;

        // Isolate settings copy where CliJassHelperPath points to a non-existent folder
        // so we prove zero reliance on 32-bit clijasshelper.exe, while using Tools/common.j + blizzard.j + pjass.exe if present.
        var compiler = new JassCompilerService();
        var settings = new WorkspaceSettings { EnableNativeVjassCompiler = true, EnableAutoNullLocals = true };
        var res = await compiler.ValidateAndCompileAsync(source, settings, "vjass_full.j");

        Assert.True(res.Success, string.Join("\n", res.Diagnostics.Select(d => $"{d.Severity}: {d.Message}")));
        Assert.Equal(0, res.ErrorCount);

        // Single consolidated globals block at top
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(res.CompiledScript, @"^\s*globals\b", System.Text.RegularExpressions.RegexOptions.Multiline));

        // CoreMath emitted BEFORE HighLevel because HighLevel requires CoreMath
        int idxCore = res.CompiledScript.IndexOf("function s__CoreMath_Vec2__allocate", StringComparison.Ordinal);
        int idxHigh = res.CompiledScript.IndexOf("function HighLevel_RunStep", StringComparison.Ordinal);
        Assert.True(idxCore >= 0 && idxHigh > idxCore, "CoreMath must appear before HighLevel after topological sort.");

        // Visibility & Struct lowering
        Assert.Contains("HighLevel__Increment", res.CompiledScript);
        Assert.Contains("HighLevel__callCount", res.CompiledScript);
        Assert.Contains("ArenaHelper__tag", res.CompiledScript);
        Assert.Contains("function ArenaHelper_Announce", res.CompiledScript);
        Assert.Contains("s__CoreMath_Vec2_onDestroy", res.CompiledScript);
        Assert.Contains("s__CoreMath_Vec2_destroy", res.CompiledScript);
        Assert.Contains("call HighLevel__InitHigh()", res.CompiledScript);
        Assert.Contains("call ArenaHelper__SetupArena()", res.CompiledScript);
        Assert.DoesNotContain("endlibrary", res.CompiledScript);
        Assert.DoesNotContain("endstruct", res.CompiledScript);
        Assert.DoesNotContain("endscope", res.CompiledScript);
    }

    [Fact]
    public async Task ZincBlocks_TranspileConstructsHoistLocalsAndPassPjass()
    {
        const string source = """
            //! zinc
            library ZincCombat requires optional MissingOpt {
                public constant integer MAX_ROUNDS = 5;
                private integer roundCounter = 0;

                public struct Bullet {
                    real speed = 400.0;
                    static integer spawned = 0;

                    static method create(real spd) -> thistype {
                        thistype b = allocate();
                        b.speed = spd;
                        spawned += 1;
                        return b;
                    }

                    method step(real dt) {
                        .speed += 10.0 * dt;
                    }
                }

                public function SimulateWave(unit target) -> boolean {
                    integer i = 0;
                    real acc = 0.0;
                    Bullet b = Bullet.create(550.0);

                    if (target == null && roundCounter <= MAX_ROUNDS) {
                        roundCounter++;
                        b.destroy();
                        return false;
                    }

                    for (0 <= i < MAX_ROUNDS) {
                        if (i == 3) { break; }
                        acc += 12.5;
                    }

                    // Local declared AFTER executable code must be hoisted cleanly for WC3 1.27b JASS
                    integer bonus = 2;
                    while (bonus > 0) {
                        call b.step(0.03);
                        bonus--;
                    }

                    if (!(acc < 1.0) && (acc > 0.0 || false)) {
                        trigger trig = CreateTrigger();
                        call TriggerAddAction(trig, function() {
                            call BJDebugMsg("Zinc lambda OK");
                        });
                    }

                    call b.destroy();
                    return true;
                }

                function onInit() {
                    roundCounter = 1;
                }
            }
            //! endzinc

            function InitGlobals takes nothing returns nothing
            endfunction

            function main takes nothing returns nothing
                call InitGlobals()
            endfunction
            """;

        var compiler = new JassCompilerService();
        var settings = new WorkspaceSettings { EnableNativeVjassCompiler = true, EnableAutoNullLocals = true };
        var res = await compiler.ValidateAndCompileAsync(source, settings, "zinc_test.j");

        Assert.True(res.Success, string.Join("\n", res.Diagnostics.Select(d => $"{d.Severity}: {d.Message}")));
        Assert.Equal(0, res.ErrorCount);
        Assert.DoesNotContain("//! zinc", res.CompiledScript);
        Assert.DoesNotContain("//! endzinc", res.CompiledScript);
        Assert.Contains("function ZincCombat_SimulateWave takes unit target returns boolean", res.CompiledScript);
        Assert.Contains("call ZincCombat__onInit()", res.CompiledScript);
        Assert.Contains("zn__anon_1", res.CompiledScript);
        Assert.Contains("exitwhen true", res.CompiledScript);
        Assert.Contains("local trigger trig", res.CompiledScript);
        // Auto-null cleans up local handle variable 'trig' declared inside Zinc
        Assert.Contains("set trig = null", res.CompiledScript);
        Assert.Contains(res.Diagnostics, d => d.Source.Contains("Compilador Nativo vJASS/Zinc", StringComparison.Ordinal));
        Assert.DoesNotContain(res.Diagnostics, d => d.Source.Contains("clijasshelper", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task NativeCompiler_DetectsCircularDependenciesStaticIfAnd127bBlzNatives()
    {
        const string circularSource = """
            library Alpha requires Beta
            endlibrary
            library Beta requires Alpha
            endlibrary
            """;
        var circRes = NativeVjassTranspilerService.Transpile(circularSource, "circ.j");
        Assert.False(circRes.Success);
        Assert.Contains(circRes.Diagnostics, d => d.Message.Contains("circular", StringComparison.OrdinalIgnoreCase));

        const string staticIfAndBlzSource = """
            library FeatureCheck
                function Test takes nothing returns nothing
                    static if LIBRARY_FeatureCheck then
                        call BlzSetUnitName(null, "Invalid129Native")
                    else
                        call BJDebugMsg("Skipped")
                    endif
                endfunction
            endlibrary
            """;
        var compiler = new JassCompilerService();
        var res = await compiler.ValidateAndCompileAsync(staticIfAndBlzSource, new WorkspaceSettings { EnableNativeVjassCompiler = true }, "blz.j");
        Assert.False(res.Success);
        Assert.Contains(res.Diagnostics, d => d.Message.Contains("BlzSetUnitName", StringComparison.Ordinal));
        Assert.DoesNotContain("Skipped", res.CompiledScript);
    }
}
