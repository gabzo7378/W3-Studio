using System;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace W3Studio.Tests;

public sealed class BlockO3WalkableDestructiblesTests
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
    public void MapViewerWebResources_ContainBlockO3WalkableSurfaceAndRaycastHooks()
    {
        var srcDir = ResolveW3StudioSrcDir();
        var fixesJs = File.ReadAllText(Path.Combine(srcDir, "WebResources", "map_viewer_fixes.js"));
        var viewerJs = File.ReadAllText(Path.Combine(srcDir, "WebResources", "map_viewer.js"));

        Assert.Contains("function parseMdxWalkableGeosets", fixesJs);
        Assert.Contains("class WalkableSurface", fixesJs);
        Assert.Contains("class WalkableSurfaces", fixesJs);
        Assert.Contains("proto.terrainHeightAt", fixesJs);
        Assert.Contains("proto.walkableHeightAt", fixesJs);
        Assert.Contains("regroundUnitsOverBox", fixesJs);
        Assert.Contains("syncWalkableSurfaceForDoodad", fixesJs);

        Assert.Contains("terrainHeightAt", viewerJs);
        Assert.Contains("_w3sWalkableSurfaces", viewerJs);
        Assert.Contains("walkables:", viewerJs);
    }

    [Fact]
    public void WalkableSurfacesAndMdxGeosetParser_ExecuteCorrectlyInNodeRuntime()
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

        // 2. Live Node.js VM tests for MDX GEOS parsing, bridge/ramp deck math, stacking, cliff level & heightAt
        var tempTestJs = Path.Combine(Path.GetTempPath(), $"w3s_o3_test_{Guid.NewGuid():N}.js");
        try
        {
            File.WriteAllText(tempTestJs, $$"""
                const fs = require('fs');
                const vm = require('vm');
                const code = fs.readFileSync('{{fixesPath}}', 'utf8');

                const war3MapProto = {
                  heightAt(x, y) {
                    // Simulated river canyon: banks at +73 for |x - 1216| >= 220, riverbed at -165 mid-span
                    return Math.abs(x - 1216) >= 220 ? 73 : -165;
                  }
                };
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

                const parseGeos = sandbox.window.W3StudioParseMdxWalkableGeosets;
                const WalkableSurfaces = sandbox.window.W3StudioWalkableSurfaces;
                if (!parseGeos || !WalkableSurfaces) {
                  throw new Error('Missing Block O3 global exports');
                }

                // Helper to build a genuine binary WC3 MDX (v800 or v900) with one or more GEOS entries
                function buildTestMdx(version, geosetSpecs) {
                  const chunks = [];
                  const writeStr = (arr, s) => { for (let i = 0; i < s.length; i++) arr.push(s.charCodeAt(i)); };
                  const writeU32 = (arr, v) => { arr.push(v & 255, (v >>> 8) & 255, (v >>> 16) & 255, (v >>> 24) & 255); };
                  const writeI32 = (arr, v) => writeU32(arr, v >>> 0);
                  const writeU16 = (arr, v) => { arr.push(v & 255, (v >>> 8) & 255); };
                  const f32Buf = new ArrayBuffer(4);
                  const f32View = new DataView(f32Buf);
                  const f32Bytes = new Uint8Array(f32Buf);
                  const writeF32 = (arr, v) => { f32View.setFloat32(0, v, true); arr.push(f32Bytes[0], f32Bytes[1], f32Bytes[2], f32Bytes[3]); };

                  // Header + VERS
                  const out = [];
                  writeStr(out, 'MDLX');
                  writeStr(out, 'VERS');
                  writeU32(out, 4);
                  writeU32(out, version);

                  // GEOS chunk payload
                  const geosPayload = [];
                  for (const gs of geosetSpecs) {
                    const body = [];
                    const vCount = gs.vertices.length / 3;
                    writeStr(body, 'VRTX'); writeU32(body, vCount);
                    for (const v of gs.vertices) writeF32(body, v);
                    writeStr(body, 'NRMS'); writeU32(body, vCount);
                    for (let i = 0; i < vCount; i++) { writeF32(body, 0); writeF32(body, 0); writeF32(body, 1); }
                    writeStr(body, 'PTYP'); writeU32(body, 1); writeU32(body, 4);
                    writeStr(body, 'PCNT'); writeU32(body, 1); writeU32(body, gs.faces.length);
                    writeStr(body, 'PVTX'); writeU32(body, gs.faces.length);
                    for (const f of gs.faces) writeU16(body, f);
                    writeStr(body, 'GNDX'); writeU32(body, vCount);
                    for (let i = 0; i < vCount; i++) body.push(0);
                    writeStr(body, 'MTGC'); writeU32(body, 1); writeU32(body, 1);
                    writeStr(body, 'MATS'); writeU32(body, 1); writeU32(body, 0);
                    writeU32(body, 0); // materialId
                    writeU32(body, 0); // selectionGroup
                    writeU32(body, 0); // selectionFlags
                    if (version > 800) {
                      writeI32(body, gs.lod ?? 0);
                      for (let i = 0; i < 80; i++) body.push(0);
                    }
                    // Extent (28B) + sequenceExtents count (4B) + UVAS (8B)
                    for (let i = 0; i < 32; i++) body.push(0);
                    writeStr(body, 'UVAS'); writeU32(body, 0);

                    writeU32(geosPayload, body.length + 4);
                    for (const b of body) geosPayload.push(b);
                  }
                  writeStr(out, 'GEOS');
                  writeU32(out, geosPayload.length);
                  for (const b of geosPayload) out.push(b);
                  return new Uint8Array(out);
                }

                // --- A. Binary MDX GEOS extraction (v800 classic + v900 Reforged LOD filter) ---
                // Bridge deck quad spanning X in [-256, 256], Y in [-128, 128], Z = 274 (plus a vertical wall triangle)
                const bridgeVerts = [
                  -256, -128, 274,
                   256, -128, 274,
                   256,  128, 274,
                  -256,  128, 274,
                  -256, -128, 100 // vertical side pier vertex
                ];
                const bridgeFaces = [
                  0, 1, 2,
                  0, 2, 3,
                  0, 1, 4 // vertical wall (edge-on in XY, must be ignored)
                ];
                const mdx800 = buildTestMdx(800, [{ vertices: bridgeVerts, faces: bridgeFaces }]);
                const parsed800 = parseGeos(mdx800);
                if (parsed800.length !== 1 || parsed800[0].vertices.length !== 15 || parsed800[0].faces.length !== 9) {
                  throw new Error('v800 GEOS parse mismatch');
                }

                const mdx900 = buildTestMdx(900, [
                  { vertices: bridgeVerts, faces: bridgeFaces, lod: 0 },
                  { vertices: bridgeVerts, faces: bridgeFaces, lod: 1 }
                ]);
                const parsed900 = parseGeos(mdx900);
                if (parsed900.length !== 1) {
                  throw new Error('v900 Reforged LOD filter failed: expected 1 LOD0 geoset, got ' + parsed900.length);
                }

                // --- B. Strahnbrad-style bridge height & proto.heightAt integration ---
                const map = Object.create(war3MapProto);
                map._w3sWalkableSurfaces = new WalkableSurfaces();
                map._w3sWalkableSurfaces.set(101, parsed800, {
                  x: 1216, y: -960, z: -114, angle: 0, scale: [1, 1, 1]
                });
                // Mid-span over riverbed (-165): bridge deck must lift heightAt to -114 + 274 = +160
                const midZ = map.heightAt(1216, -960);
                if (Math.abs(midZ - 160) > 0.01) {
                  throw new Error(`Expected bridge crown +160, got ${midZ}`);
                }
                // Raw terrainHeightAt must still report -165
                if (map.terrainHeightAt(1216, -960) !== -165) {
                  throw new Error('terrainHeightAt should remain raw terrain -165');
                }
                // Off the side of the bridge: falls back to terrain (-165)
                if (map.heightAt(1216, -1300) !== -165) {
                  throw new Error('Off-bridge heightAt should fall back to terrain');
                }

                // --- C. Rotated & scaled sloped ramp interpolation ---
                // Local ramp: X from 0..200, Y from -64..64, Z rises linearly 0..100 along +X
                const rampGeo = [{
                  vertices: new Float32Array([
                    0,   -64,   0,
                    200, -64, 100,
                    200,  64, 100,
                    0,    64,   0
                  ]),
                  faces: new Uint16Array([0, 1, 2, 0, 2, 3])
                }];
                // Rotate 90 deg CCW around +Z (local +X maps to world +Y) and scale Z by 1.5
                const rampSurfaces = new WalkableSurfaces();
                rampSurfaces.set(202, rampGeo, {
                  x: 0, y: 0, z: 50, angle: Math.PI / 2, scale: [1, 1, 1.5]
                });
                // At world (0, 100) => halfway up ramp => z = 50 + (50 * 1.5) = 125
                const rampMidZ = rampSurfaces.heightAt(0, 100);
                if (Math.abs(rampMidZ - 125) > 0.01) {
                  throw new Error(`Rotated ramp midpoint mismatch: expected 125, got ${rampMidZ}`);
                }

                // --- D. Stacked invisible platforms (second storey) & live move/remove ---
                const platGeo = [{
                  vertices: new Float32Array([-64, -64, 0, 64, -64, 0, 64, 64, 0, -64, 64, 0]),
                  faces: new Uint16Array([0, 1, 2, 0, 2, 3])
                }];
                rampSurfaces.set(301, platGeo, { x: 500, y: 500, z: 128, angle: 0, scale: [1, 1, 1] });
                rampSurfaces.set(302, platGeo, { x: 500, y: 500, z: 256, angle: 0, scale: [1, 1, 1] });
                if (Math.abs(rampSurfaces.heightAt(500, 500) - 256) > 0.01) {
                  throw new Error('Stacked platforms did not return highest deck');
                }
                // Live remove upper storey -> drops cleanly to lower storey (128)
                rampSurfaces.remove(302);
                if (Math.abs(rampSurfaces.heightAt(500, 500) - 128) > 0.01) {
                  throw new Error('Removing top platform did not drop to lower storey 128');
                }
                // Live update/move lower storey -> old spot misses, new spot hits
                rampSurfaces.set(301, platGeo, { x: 900, y: 900, z: 300, angle: 0, scale: [1, 1, 1] });
                if (rampSurfaces.heightAt(500, 500) !== -Infinity || Math.abs(rampSurfaces.heightAt(900, 900) - 300) > 0.01) {
                  throw new Error('Live set() move/update of walkable surface failed');
                }

                // --- E. Cliff levelAt across a canyon bridge ---
                const canyonSurfaces = new WalkableSurfaces();
                // Deck sits at z=+100 spanning X in [960, 1472]; banks at X<=1000 & X>=1420 have ground +96 & cliff level 640
                const flatBridgeGeo = [{
                  vertices: new Float32Array([-256, -64, 0, 256, -64, 0, 256, 64, 0, -256, 64, 0]),
                  faces: new Uint16Array([0, 1, 2, 0, 2, 3])
                }];
                canyonSurfaces.set(401, flatBridgeGeo, { x: 1216, y: 0, z: 100, angle: 0, scale: [1, 1, 1] });
                const groundFn = (x) => (x <= 1000 || x >= 1420) ? 96 : -128;
                const cliffFn = (x) => (x <= 1000 || x >= 1420) ? 640 : 512;
                const midSpanLevel = canyonSurfaces.levelAt(1216, 0, groundFn, cliffFn);
                if (midSpanLevel !== 640) {
                  throw new Error(`Expected mid-span cliff level 640 (bank level), got ${midSpanLevel}`);
                }

                console.log('O3_OK bridge=160 ramp=125 stack=256->128 level=640');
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
            Assert.True(run.ExitCode == 0, $"Node Block O3 test failed: {stderr}\n{stdout}");
            Assert.Contains("O3_OK", stdout);
        }
        finally
        {
            if (File.Exists(tempTestJs))
                File.Delete(tempTestJs);
        }
    }
}
