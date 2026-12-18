using System;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace W3Studio.Tests;

public sealed class BlockO2VisualRealismTests
{
    private static string ResolveW3StudioSrcDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "W3Studio");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("No se encontró la carpeta src/W3Studio.");
    }

    private static string? FindNodeExecutable()
    {
        foreach (var candidate in new[] { @"C:\Program Files\nodejs\node.exe", "node" })
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = candidate,
                    Arguments = "--version",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                if (p != null)
                {
                    p.WaitForExit(3000);
                    if (p.ExitCode == 0) return candidate;
                }
            }
            catch
            {
                // Ignore missing candidate
            }
        }
        return null;
    }

    [Fact]
    public void MapViewerAndWpfHost_ContainBlockO2SkyShorelineAndSoftShadowHooks()
    {
        var srcDir = ResolveW3StudioSrcDir();
        var fixesJs = File.ReadAllText(Path.Combine(srcDir, "WebResources", "map_viewer_fixes.js"));
        var viewerJs = File.ReadAllText(Path.Combine(srcDir, "WebResources", "map_viewer.js"));
        var viewportCs = File.ReadAllText(Path.Combine(srcDir, "Controls", "WorldMap3DViewportControl.xaml.cs"));
        var mainXaml = File.ReadAllText(Path.Combine(srcDir, "MainWindow.xaml"));

        Assert.Contains("class SkyDome", fixesJs);
        Assert.Contains("W3_SKY_PRESETS", fixesJs);
        Assert.Contains("detectSkyModelFromMap", fixesJs);
        Assert.Contains("computeShorelinePlacements", fixesJs);
        Assert.Contains("updateShorelineVisibility", fixesJs);
        Assert.Contains("refreshBoundaryOnShadowWorkBuf", fixesJs);
        Assert.Contains("smoothstep(0.0, 0.04, edge)", fixesJs);
        Assert.Contains("_w3sHasAuthenticShd", fixesJs);
        Assert.Contains("gl.depthFunc(gl.LEQUAL)", fixesJs);
        Assert.Contains("extended ? (0.5 / 512.0) : (0.5 / 256.0)", fixesJs);
        Assert.DoesNotContain("|| !under[2]", fixesJs);

        Assert.Contains("unprojectNdc(ndcX, ndcY, -1, invVP)", viewerJs);
        Assert.Contains("unprojectNdc(ndcX, ndcY, 1, invVP)", viewerJs);
        Assert.DoesNotContain("unprojectNdc(invVP,", viewerJs);
        Assert.Contains("data.action === 'set_sky'", viewerJs);
        Assert.Contains("window.setW3SkyModel", viewerJs);
        Assert.Contains("shorelines:", viewerJs);

        Assert.Contains("public void SetSkyModel(", viewportCs);
        Assert.Contains("TxtSidebarSky", mainXaml);
    }

    [Fact]
    public void SkyDomeAndShorelinePlacement_ExecuteCorrectlyInNodeRuntime()
    {
        var srcDir = ResolveW3StudioSrcDir();
        var fixesPath = Path.Combine(srcDir, "WebResources", "map_viewer_fixes.js").Replace("\\", "/");
        var viewerPath = Path.Combine(srcDir, "WebResources", "map_viewer.js").Replace("\\", "/");

        var nodeExe = FindNodeExecutable();
        if (nodeExe == null)
            return;

        // 1. Verify JS syntax of both patched scripts
        foreach (var scriptPath in new[] { fixesPath, viewerPath })
        {
            using var chk = Process.Start(new ProcessStartInfo
            {
                FileName = nodeExe,
                Arguments = $"--check \"{scriptPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            string err = chk.StandardError.ReadToEnd();
            chk.WaitForExit(5000);
            Assert.True(chk.ExitCode == 0, $"Syntax error in {scriptPath}: {err}");
        }

        // 2. Functional Node.js VM tests for SkyDome, SetSkyModel detection & Shoreline bitmask placement
        var tempTestJs = Path.Combine(Path.GetTempPath(), $"w3s_o2_test_{Guid.NewGuid():N}.js");
        try
        {
            File.WriteAllText(tempTestJs, $$"""
                const fs = require('fs');
                const vm = require('vm');
                const code = fs.readFileSync('{{fixesPath}}', 'utf8');
                const sandbox = {
                  window: {
                    ModelViewer: {
                      viewer: {
                        handlers: {
                          War3MapViewer: { prototype: {} },
                          War3Map: { prototype: {} }
                        }
                      }
                    }
                  },
                  console, Math, Float32Array, Int32Array, Uint8Array, Uint16Array, DataView, ArrayBuffer,
                  Map, Set, Number, String, Object, Array, Promise, TextDecoder, setTimeout, clearTimeout
                };
                vm.runInNewContext(code, sandbox);

                const SkyDome = sandbox.window.W3StudioSkyDome;
                const normalizeSky = sandbox.window.W3StudioNormalizeSkyModelPath;
                const detectSky = sandbox.window.W3StudioDetectSkyModel;
                const computeShores = sandbox.window.W3StudioComputeShorelinePlacements;
                if (!SkyDome || !normalizeSky || !detectSky || !computeShores) {
                  throw new Error('Missing Block O2 global exports');
                }

                // --- A. Sky path normalization & SetSkyModel parser ---
                if (normalizeSky('lordaeron_summer') !== 'Environment\\Sky\\LordaeronSummerSky\\LordaeronSummerSky.mdx') {
                  throw new Error('Preset resolution failed');
                }
                if (normalizeSky('none') !== '' || normalizeSky('') !== '') {
                  throw new Error('Empty/none normalization failed');
                }
                if (normalizeSky('Environment\\\\Sky//Outland_Sky\\\\Outland_Sky.mdl') !== 'Environment\\Sky\\Outland_Sky\\Outland_Sky.mdx') {
                  throw new Error('Path slash/ext normalization failed');
                }
                const sampleJass = [
                  '// call SetSkyModel("Environment\\\\Sky\\\\BlizzardSky\\\\BlizzardSky.mdl")',
                  'function main takes nothing returns nothing',
                  '    call SetSkyModel("Environment\\\\Sky\\\\FelwoodSky\\\\FelwoodSky.mdl")',
                  'endfunction'
                ].join('\n');
                const detected = detectSky(sampleJass);
                if (detected !== 'Environment\\Sky\\FelwoodSky\\FelwoodSky.mdx') {
                  throw new Error('SetSkyModel detection mismatch: ' + detected);
                }

                // --- B. SkyDome lifecycle & depth buffer restoration ---
                (async () => {
                  let depthTestEnabled = true;
                  let depthMaskVal = false;
                  let clearedMask = 0;
                  let opaqueDraws = 0;
                  let transDraws = 0;
                  const fakeGl = {
                    DEPTH_TEST: 0x0B71,
                    DEPTH_BUFFER_BIT: 0x0100,
                    isEnabled: (cap) => cap === 0x0B71 ? depthTestEnabled : false,
                    enable: (cap) => { if (cap === 0x0B71) depthTestEnabled = true; },
                    disable: (cap) => { if (cap === 0x0B71) depthTestEnabled = false; },
                    depthMask: (v) => { depthMaskVal = !!v; },
                    clear: (m) => { clearedMask |= m; }
                  };
                  const worldScene = { camera: { location: [100, 200, 300] }, viewport: [0, 0, 1280, 720] };
                  const viewer = {
                    gl: fakeGl,
                    scenes: [worldScene],
                    addScene() {
                      const s = {
                        alpha: false,
                        camera: null,
                        viewport: null,
                        renderOpaque() { opaqueDraws++; fakeGl.disable(fakeGl.DEPTH_TEST); },
                        renderTranslucent() { transDraws++; }
                      };
                      this.scenes.push(s);
                      return s;
                    }
                  };
                  const dome = new SkyDome(viewer, worldScene);
                  if (viewer.scenes[0] !== dome.scene) throw new Error('Sky scene must be placed at index 0');

                  let instLoc = null;
                  let instSeq = -1;
                  let instLoop = -1;
                  let instScene = null;
                  const fakeModel = {
                    sequences: [{ name: 'Birth' }, { name: 'Stand' }],
                    addInstance() {
                      return {
                        setSequence(i) { instSeq = i; },
                        setSequenceLoopMode(m) { instLoop = m; },
                        setLocation(loc) { instLoc = loc.slice(); },
                        setScene(s) { instScene = s; }
                      };
                    }
                  };

                  const loaded = await dome.setModel('dalaran', async () => fakeModel);
                  if (!loaded || !dome.active) throw new Error('SkyDome.setModel failed');
                  if (instSeq !== 1 || instLoop !== 2) throw new Error(`Unexpected sequence=${instSeq} loop=${instLoop}`);
                  if (instScene !== dome.scene) throw new Error('Sky instance not attached to sky scene');

                  worldScene.camera.location = [512, -256, 800];
                  dome.renderBehind();
                  if (!instLoc || instLoc[0] !== 512 || instLoc[1] !== -256 || instLoc[2] !== 800) {
                    throw new Error('SkyDome.follow did not track camera location');
                  }
                  if (opaqueDraws !== 1 || transDraws !== 1) throw new Error('SkyDome did not draw opaque + translucent');
                  if (!depthTestEnabled || !depthMaskVal || (clearedMask & fakeGl.DEPTH_BUFFER_BIT) === 0) {
                    throw new Error('SkyDome.renderBehind failed to restore DEPTH_TEST/depthMask or clear DEPTH_BUFFER_BIT');
                  }

                  dome.dispose();
                  if (dome.active || instScene !== null || viewer.scenes.length !== 1) {
                    throw new Error('SkyDome.dispose did not clean up scene & instance');
                  }

                  // --- C. Shoreline placement: all 4 straight sides + 4 inside + 4 outside corners ---
                  const wet = (layer = 2) => ({ water: true, groundHeight: -1.0, waterHeight: 1.0, layerHeight: layer });
                  const dry = (layer = 2) => ({ water: false, groundHeight: 1.0, waterHeight: 0.0, layerHeight: layer });
                  const evalCell = (bl, br, tl, tr, visuals) => computeShores([[bl, br], [tl, tr]], 1, 1, [0, 0], 0, null, visuals);

                  // All 4 straight orientations (including West & South which legacy !under[2] dropped!)
                  const straightCases = [
                    { name: 'East (BR|TR)',  cell: [dry(), wet(), dry(), wet()], expectedTurn: 0 },
                    { name: 'North (TL|TR)', cell: [dry(), dry(), wet(), wet()], expectedTurn: 1 },
                    { name: 'West (BL|TL)',  cell: [wet(), dry(), wet(), dry()], expectedTurn: 2 },
                    { name: 'South (BL|BR)', cell: [wet(), wet(), dry(), dry()], expectedTurn: 3 }
                  ];
                  for (const tc of straightCases) {
                    const p = evalCell(...tc.cell);
                    if (p.straight.length !== 1 || p.straight[0].turn !== tc.expectedTurn) {
                      throw new Error(`Straight ${tc.name} failed: got ${JSON.stringify(p.straight)}`);
                    }
                  }

                  // Diagonal wet corners must not spawn straight waves
                  const diag1 = evalCell(wet(), dry(), dry(), wet());
                  const diag2 = evalCell(dry(), wet(), wet(), dry());
                  if (diag1.straight.length !== 0 || diag2.straight.length !== 0) {
                    throw new Error('Diagonal water corners must not spawn straight waves');
                  }

                  // All 4 inside corners (1 wet corner)
                  const insideCases = [
                    { name: 'TL', cell: [dry(), dry(), wet(), dry()], expectedTurn: 0 },
                    { name: 'BL', cell: [wet(), dry(), dry(), dry()], expectedTurn: 1 },
                    { name: 'BR', cell: [dry(), wet(), dry(), dry()], expectedTurn: 2 },
                    { name: 'TR', cell: [dry(), dry(), dry(), wet()], expectedTurn: 3 }
                  ];
                  for (const tc of insideCases) {
                    const p = evalCell(...tc.cell);
                    if (p.inside.length !== 1 || p.inside[0].turn !== tc.expectedTurn) {
                      throw new Error(`Inside corner ${tc.name} failed: got ${JSON.stringify(p.inside)}`);
                    }
                  }

                  // All 4 outside corners (3 wet corners, 1 dry)
                  const outsideCases = [
                    { name: 'dry TL', cell: [wet(), wet(), dry(), wet()], expectedTurn: 0 },
                    { name: 'dry BL', cell: [dry(), wet(), wet(), wet()], expectedTurn: 1 },
                    { name: 'dry BR', cell: [wet(), dry(), wet(), wet()], expectedTurn: 2 },
                    { name: 'dry TR', cell: [wet(), wet(), wet(), dry()], expectedTurn: 3 }
                  ];
                  for (const tc of outsideCases) {
                    const p = evalCell(...tc.cell);
                    if (p.outside.length !== 1 || p.outside[0].turn !== tc.expectedTurn) {
                      throw new Error(`Outside corner ${tc.name} failed: got ${JSON.stringify(p.outside)}`);
                    }
                  }

                  // Respect cliffShores / rollingShores map flags
                  const cliffShoreBlocked = evalCell(wet(2), wet(2), dry(3), dry(3), { cliffShores: false, rollingShores: true });
                  const rollingShoreAllowed = evalCell(wet(2), wet(2), dry(2), dry(2), { cliffShores: false, rollingShores: true });
                  if (cliffShoreBlocked.straight.length !== 0 || rollingShoreAllowed.straight.length !== 1) {
                    throw new Error('cliffShores/rollingShores flag filtering failed');
                  }

                  console.log('O2_OK sky=verified shores=12/12');
                })().catch((err) => {
                  console.error(err);
                  process.exit(1);
                });
                """);

            using var run = Process.Start(new ProcessStartInfo
            {
                FileName = nodeExe,
                Arguments = $"\"{tempTestJs}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            string stdout = run.StandardOutput.ReadToEnd();
            string stderr = run.StandardError.ReadToEnd();
            run.WaitForExit(8000);
            Assert.True(run.ExitCode == 0, $"Node Block O2 test failed: {stderr}\n{stdout}");
            Assert.Contains("O2_OK", stdout);
        }
        finally
        {
            if (File.Exists(tempTestJs))
                File.Delete(tempTestJs);
        }
    }
}
