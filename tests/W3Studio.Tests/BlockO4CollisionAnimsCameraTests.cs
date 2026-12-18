using System;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace W3Studio.Tests;

public sealed class BlockO4CollisionAnimsCameraTests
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
    public void MapViewerWebResources_ContainBlockO4PickingAnimsAndCameraHeightHooks()
    {
        var srcDir = ResolveW3StudioSrcDir();
        var fixesJs = File.ReadAllText(Path.Combine(srcDir, "WebResources", "map_viewer_fixes.js"));
        var viewerJs = File.ReadAllText(Path.Combine(srcDir, "WebResources", "map_viewer.js"));

        Assert.Contains("function modelPickVolumes", fixesJs);
        Assert.Contains("function rayPickVolume", fixesJs);
        Assert.Contains("function applyWc3AnimProps", fixesJs);
        Assert.Contains("function buildWc3AnimSet", fixesJs);
        Assert.Contains("class CameraHeightField", fixesJs);
        Assert.Contains("proto.cameraHeightAt", fixesJs);

        Assert.Contains("function sampleCameraTargetHeight", viewerJs);
        Assert.Contains("viewer.map.cameraHeightAt", viewerJs);
    }

    [Fact]
    public void CollisionPickingUnitAnimsAndCameraHeightField_ExecuteCorrectlyInNodeRuntime()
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

        // 2. Live Node.js VM tests for Collision Picking, Authentic Unit Anims & Gaussian Camera Height Field
        var tempTestJs = Path.Combine(Path.GetTempPath(), $"w3s_o4_test_{Guid.NewGuid():N}.js");
        try
        {
            File.WriteAllText(tempTestJs, $$"""
                const fs = require('fs');
                const vm = require('vm');
                const code = fs.readFileSync('{{fixesPath}}', 'utf8');

                const war3MapProto = { heightAt: () => 0 };
                const sandbox = {
                  window: {
                    ModelViewer: {
                      viewer: {
                        handlers: {
                          War3MapViewer: { prototype: {} },
                          War3Map: { prototype: war3MapProto }
                        }
                      }
                    }
                  },
                  console, Math, Float32Array, Float64Array, Int32Array, Uint8Array, Uint16Array, DataView, ArrayBuffer,
                  Map, Set, Number, String, Object, Array, Promise, TextDecoder, setTimeout, clearTimeout
                };
                vm.runInNewContext(code, sandbox);

                const modelPickVolumes = sandbox.window.W3StudioModelPickVolumes;
                const rayPickVolume = sandbox.window.W3StudioRayPickVolume;
                const buildAnimSet = sandbox.window.W3StudioBuildAnimSet;
                const pickStand = sandbox.window.W3StudioPickStandSequence;
                const resolveAnimProps = sandbox.window.W3StudioResolveUnitAnimProps;
                const CameraHeightField = sandbox.window.W3StudioCameraHeightField;
                if (!modelPickVolumes || !rayPickVolume || !buildAnimSet || !pickStand || !resolveAnimProps || !CameraHeightField) {
                  throw new Error('Missing Block O4 global exports');
                }

                // =========================================================
                // A. 3D Model Collision-Shape Picking (Box, Sphere, Capsule)
                // =========================================================
                const c45 = Math.SQRT1_2, s45 = Math.SQRT1_2;
                // Column-major 45-deg Z-rotated matrix translated to (100, 200, 0)
                const rot45Mat = [
                  c45,  s45, 0, 0,
                 -s45,  c45, 0, 0,
                    0,    0, 1, 0,
                  100,  200, 0, 1
                ];
                const fakeInst = {
                  nodes: [{ worldMatrix: rot45Mat }],
                  model: {
                    collisionShapes: [
                      // Oriented box: X in [-100, 100], Y in [-20, 20], Z in [0, 80]
                      { type: 0, index: 0, vertices: [[-100, -20, 0], [100, 20, 80]], boundsRadius: 0 },
                      // Sphere at local (0, 0, 120) radius 30
                      { type: 2, index: 0, vertices: [[0, 0, 120]], boundsRadius: 30 },
                      // Cylinder along local Z from 0 to 100 radius 15
                      { type: 3, index: 0, vertices: [[0, 0, 0], [0, 0, 100]], boundsRadius: 15 }
                    ]
                  }
                };
                const vols = [];
                const nVols = modelPickVolumes(fakeInst, vols);
                if (nVols !== 3 || vols[0].kind !== 'box' || vols[1].kind !== 'sphere' || vols[2].kind !== 'capsule') {
                  throw new Error('Unexpected collision volumes extracted: ' + JSON.stringify(vols));
                }
                // Ray straight down through rotated box's long diagonal at (100 + 60*c45, 200 + 60*s45)
                const hitBox = rayPickVolume(vols[0], 100 + 60 * c45, 200 + 60 * s45, 300, 0, 0, -400, 0);
                if (hitBox < 0 || hitBox > 1) throw new Error('Expected hit on rotated OBB, got ' + hitBox);
                // Ray through the perpendicular side (outside narrow 20-unit half-width) must miss
                const missBox = rayPickVolume(vols[0], 100 - 60 * s45, 200 + 60 * c45, 300, 0, 0, -400, 0);
                if (missBox >= 0) throw new Error('Expected miss outside rotated OBB narrow axis, got ' + missBox);
                // Ray hitting sphere top
                const hitSph = rayPickVolume(vols[1], 100, 200, 300, 0, 0, -400, 0);
                if (hitSph < 0) throw new Error('Expected hit on CLID sphere');
                // Ray hitting capsule side
                const hitCap = rayPickVolume(vols[2], 110, 200, 50, -50, 0, 0, 0);
                if (hitCap < 0) throw new Error('Expected hit on CLID capsule');

                // End-to-end pickEntityAtRay: front CLID unit beats rear fallback-sphere building
                const map = Object.create(war3MapProto);
                map.units = [
                  {
                    creationNumber: 1,
                    baseModelScale: 1,
                    moveHeight: 0,
                    selectionScale: 1,
                    dooUnit: { id: 'hfoo', location: [0, 0, 0], angle: 0, scale: [1, 1, 1], player: 0 },
                    instance: {
                      nodes: [{ worldMatrix: [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1] }],
                      model: { collisionShapes: [{ type: 2, index: 0, vertices: [[0, 0, 40]], boundsRadius: 28 }] }
                    }
                  },
                  {
                    creationNumber: 2,
                    baseModelScale: 1,
                    moveHeight: 0,
                    selectionScale: 3.5,
                    dooUnit: { id: 'ogre', location: [0, 250, 0], angle: 0, scale: [1, 1, 1], player: 0 },
                    instance: { nodes: [], model: { collisionShapes: [] } } // no CLID -> fallback sphere
                  }
                ];
                map.doodads = [];
                const pickedFront = map.pickEntityAtRay([0, -500, 40], [0, 600, 40], 'unit');
                if (!pickedFront || pickedFront.creationNumber !== 1) {
                  throw new Error('Front CLID unit should win over rear fallback building');
                }
                const pickedRear = map.pickEntityAtRay([140, -500, 120], [140, 600, 120], 'unit');
                if (!pickedRear || pickedRear.creationNumber !== 2) {
                  throw new Error('Fallback building should still be selectable when ray misses front unit');
                }

                // =========================================================
                // B. Authentic WC3 Animation Selection (OpenWar3 unitAnims)
                // =========================================================
                // 1. HumanTower.mdx (Scout / Guard / Cannon / Arcane)
                const towerSeqs = [
                  { name: 'Stand Ready Attack' },
                  { name: 'Stand Upgrade First Ready Attack' },
                  { name: 'Attack Stand  Ready Upgrade Second' },
                  { name: 'Stand Upgrade Third Attack Ready' },
                  { name: 'Birth Upgrade First Second third' },
                  { name: 'Death' }
                ];
                if (pickStand(towerSeqs, []) !== 0) throw new Error('Scout Tower must pick index 0');
                if (pickStand(towerSeqs, ['upgrade', 'first']) !== 1) throw new Error('Guard Tower must pick index 1');
                if (pickStand(towerSeqs, ['upgrade', 'second']) !== 2) throw new Error('Cannon Tower must pick index 2');
                if (pickStand(towerSeqs, ['upgrade', 'third']) !== 3) throw new Error('Arcane Tower must pick index 3');

                // 2. Druid of the Claw (alternateex -> alternate world-model alias)
                const druidSeqs = [
                  { name: 'Stand' },
                  { name: 'Stand - 2' },
                  { name: 'Stand Alternate' },
                  { name: 'Attack Alternate' },
                  { name: 'Death' }
                ];
                if (pickStand(druidSeqs, ['alternateex']) !== 2) {
                  throw new Error('Bear form (alternateex) must pick Stand Alternate (index 2)');
                }
                const elfSet = buildAnimSet(druidSeqs, []);
                if (!elfSet.standVariants.includes(0) || elfSet.standVariants.includes(2)) {
                  throw new Error('Elf form must exclude Stand Alternate');
                }

                // 3. Tree of Ages (exclusive STATE_PROPS vs inclusive TIER_PROPS)
                const treeSeqs = [
                  { name: 'Stand Upgrade First Second' },
                  { name: 'Stand Alternate Upgrade First Second' },
                  { name: 'Death' }
                ];
                if (pickStand(treeSeqs, ['upgrade', 'first']) !== 0) {
                  throw new Error('Uprooted Tree of Ages must NEVER pick planted Alternate clip');
                }
                if (pickStand(treeSeqs, ['upgrade', 'first', 'alternate']) !== 1) {
                  throw new Error('Planted Tree of Ages must pick Stand Alternate Upgrade First Second');
                }

                // 4. Naga / land unit swim & carry exclusion
                const nagaSeqs = [
                  { name: 'Stand Swim' },
                  { name: 'Stand Gold' },
                  { name: 'Stand Ready' },
                  { name: 'Stand' },
                  { name: 'Stand - 2' }
                ];
                const nagaSet = buildAnimSet(nagaSeqs, []);
                if (nagaSet.standVariants.length !== 2 || !nagaSet.standVariants.includes(3) || !nagaSet.standVariants.includes(4)) {
                  throw new Error('Naga plain stands should be only [3, 4], got ' + JSON.stringify(nagaSet.standVariants));
                }

                // 5. Planted Night Elf Ancients & Custom Rooted Buildings in Editor
                const fullTreeSeqs = [
                  { name: 'Stand Upgrade First Second' },
                  { name: 'Walk' },
                  { name: 'Morph' },
                  { name: 'stand birth alternate work upgrade first second' },
                  { name: 'Stand Alternate Upgrade First Second' },
                  { name: 'Morph Alternate' }
                ];
                const etolProps = resolveAnimProps('etol', [], true, '', fullTreeSeqs);
                if (pickStand(fullTreeSeqs, etolProps) !== 4) {
                  throw new Error('Planted Tree of Life (etol) must pick Stand Alternate Upgrade First Second');
                }
                const etoaProps = resolveAnimProps('etoa', ['upgrade', 'first'], true, '', fullTreeSeqs);
                if (pickStand(fullTreeSeqs, etoaProps) !== 4) {
                  throw new Error('Planted Tree of Ages (etoa) must pick Stand Alternate Upgrade First Second');
                }
                const aowSeqs = [
                  { name: '' }, { name: 'Stand - 1' }, { name: 'Stand- 2' }, { name: 'Walk' },
                  { name: 'Morph' }, { name: 'stand alternate' }, { name: 'Morph Alternate' }, { name: 'stand work alternate' }
                ];
                const eaomProps = resolveAnimProps('eaom', [], true, '', aowSeqs);
                if (pickStand(aowSeqs, eaomProps) !== 5) {
                  throw new Error('Planted Ancient of War (eaom) must pick stand alternate (index 5)');
                }
                const customAncientProps = resolveAnimProps('e000', [], true, '', aowSeqs);
                if (pickStand(aowSeqs, customAncientProps) !== 5) {
                  throw new Error('Custom rooted Ancient building (e000) must auto-detect alternate stand');
                }
                const protSeqs = [
                  { name: 'Stand' }, { name: 'Stand 2' }, { name: 'Walk' },
                  { name: 'Morph' }, { name: 'Stand Walk Alternate' }, { name: 'Morph Alternate' }
                ];
                const etrpProps = resolveAnimProps('etrp', [], true, '', protSeqs);
                if (pickStand(protSeqs, etrpProps) !== 4) {
                  throw new Error('Planted Ancient Protector (etrp) must pick Stand Walk Alternate (index 4)');
                }
                const waygateSeqs = [{ name: 'Stand' }, { name: 'Stand Alternate' }, { name: 'Death' }];
                const nwgtProps = resolveAnimProps('nwgt', [], true, '', waygateSeqs);
                if (pickStand(waygateSeqs, nwgtProps) !== 0) {
                  throw new Error('Waygate (no Walk/Morph) must keep plain Stand (index 0)');
                }

                // =========================================================
                // C. Gaussian Camera Height Field (sigma = 4 cells)
                // =========================================================
                const cols = 32, rows = 32;
                const makeGrid = (fn) => {
                  const g = [];
                  for (let y = 0; y <= rows; y++) {
                    const row = [];
                    for (let x = 0; x <= cols; x++) row.push({ groundHeight: fn(x, y) / 128, layerHeight: 2 });
                    g.push(row);
                  }
                  return g;
                };

                // 1. Flat terrain stays constant even at edges
                const flatField = new CameraHeightField(makeGrid(() => 256), cols, rows, [0, 0], null, 4);
                if (Math.abs(flatField.heightAt(0, 0) - 256) > 0.01 || Math.abs(flatField.heightAt(2048, 2048) - 256) > 0.01) {
                  throw new Error('Flat camera height field drifted from 256');
                }

                // 2. 4-layer cliff (0 on x < 16, 512 on x >= 16): smooth ramp across cliff foot
                const cliffField = new CameraHeightField(makeGrid((x) => x < 16 ? 0 : 512), cols, rows, [0, 0], null, 4);
                const zBefore = cliffField.heightAt(14 * 128, 16 * 128);
                const zEdge = cliffField.heightAt(15.5 * 128, 16 * 128);
                const zAfter = cliffField.heightAt(17 * 128, 16 * 128);
                if (!(zBefore > 80 && zBefore < 256 && Math.abs(zEdge - 256) < 20 && zAfter > 256 && zAfter < 440)) {
                  throw new Error(`Cliff smoothing unexpected: before=${zBefore} edge=${zEdge} after=${zAfter}`);
                }

                // 3. Small pond depression (2x2 pit at z=0 surrounded by z=256): camera floats over pond
                const pondField = new CameraHeightField(
                  makeGrid((x, y) => (x >= 15 && x <= 16 && y >= 15 && y <= 16) ? 0 : 256),
                  cols, rows, [0, 0], null, 4
                );
                const zPond = pondField.heightAt(15.5 * 128, 15.5 * 128);
                if (zPond < 200 || zPond >= 256) {
                  throw new Error(`Camera should float smoothly over small pond, got ${zPond}`);
                }

                console.log(`O4_OK clid=3vols anims=4cases camCliff=${zBefore.toFixed(1)}/${zEdge.toFixed(1)}/${zAfter.toFixed(1)} pond=${zPond.toFixed(1)}`);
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
            Assert.True(run.ExitCode == 0, $"Node Block O4 test failed: {stderr}\n{stdout}");
            Assert.Contains("O4_OK", stdout);
        }
        finally
        {
            if (File.Exists(tempTestJs))
                File.Delete(tempTestJs);
        }
    }
}
