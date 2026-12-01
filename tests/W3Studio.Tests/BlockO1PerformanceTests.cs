using System;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace W3Studio.Tests;

public sealed class BlockO1PerformanceTests
{
    private static string ResolveWebResourcesDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "W3Studio", "WebResources");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("No se encontró la carpeta src/W3Studio/WebResources.");
    }

    [Fact]
    public void MapViewerWebResources_ContainBlockO1CullingGlStateAndAdaptiveFpsHooks()
    {
        var webDir = ResolveWebResourcesDir();
        var fixesJs = File.ReadAllText(Path.Combine(webDir, "map_viewer_fixes.js"));
        var viewerJs = File.ReadAllText(Path.Combine(webDir, "map_viewer.js"));

        Assert.Contains("class TerrainFrustumCuller", fixesJs);
        Assert.Contains("proto._w3sDrawCulledCells", fixesJs);
        Assert.Contains("installGlPipelineStateTracker", fixesJs);
        Assert.Contains("updateRegion(minX, maxX, minY, maxY", fixesJs);

        Assert.Contains("window.__w3sPerf", viewerJs);
        Assert.Contains("scheduleNextFrame", viewerJs);
        Assert.Contains("isViewportIdle", viewerJs);
        Assert.Contains("markViewportInteractive", viewerJs);
    }

    [Fact]
    public void TerrainFrustumCullerAndGlPipelineTracker_ExecuteCorrectlyInNodeRuntime()
    {
        var webDir = ResolveWebResourcesDir();
        var fixesPath = Path.Combine(webDir, "map_viewer_fixes.js").Replace("\\", "/");
        var viewerPath = Path.Combine(webDir, "map_viewer.js").Replace("\\", "/");

        // Run syntax check & live unit test via Node.js if installed on the host
        string? nodeExe = null;
        foreach (var candidate in new[] { @"C:\Program Files\nodejs\node.exe", "node" })
        {
            try
            {
                var p = Process.Start(new ProcessStartInfo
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
                    if (p.ExitCode == 0) { nodeExe = candidate; break; }
                }
            }
            catch
            {
                // Ignore missing candidate
            }
        }

        if (nodeExe == null)
            return;

        // 1. Syntax check both scripts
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

        // 2. Functional test of TerrainFrustumCuller + GL pipeline state tracker
        var tempTestJs = Path.Combine(Path.GetTempPath(), $"w3s_o1_test_{Guid.NewGuid():N}.js");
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
                  console, Math, Float32Array, Int32Array, Uint8Array, Uint16Array, DataView, ArrayBuffer, Map, Set, Number, String, Object, Array
                };
                vm.runInNewContext(code, sandbox);
                const Culler = sandbox.window.W3StudioTerrainCuller;
                const InstallGL = sandbox.window.W3StudioInstallGlPipelineStateTracker;
                if (!Culler || !InstallGL) throw new Error('Missing exports');

                const cols = 256, rows = 256;
                const corners = [];
                for (let y = 0; y <= rows; y++) {
                  const row = [];
                  for (let x = 0; x <= cols; x++) row.push({ groundHeight: 0, layerHeight: 2, waterHeight: 0 });
                  corners.push(row);
                }
                const culler = new Culler(cols, rows, [-cols * 64, -rows * 64], corners, 0);
                const planes = [
                  [ 1,  0,  0, 1280],
                  [-1,  0,  0, 1280],
                  [ 0,  1,  0, 1280],
                  [ 0, -1,  0, 1280],
                  [ 0,  0,  1, 1000],
                  [ 0,  0, -1, 2000]
                ];
                culler.update({ planes });
                const st = culler.getStats();
                if (st.totalCells !== 65536) throw new Error('Unexpected totalCells: ' + st.totalCells);
                if (st.savedPercent < 85) throw new Error('Expected >=85% culled on 256x256 map, got ' + st.savedPercent);
                if (!culler.overlaps(-64, -64, 64, 64)) throw new Error('Center should overlap');
                if (culler.overlaps(12000, 12000, 12128, 12128)) throw new Error('Far corner should not overlap');

                // Incremental region update when sculpting a mountain
                corners[10][10].groundHeight = 25;
                culler.updateRegion(10, 10, 10, 10, corners);
                const boxIdx = (1 * culler.blockCols + 1) * 6;
                if (culler.boxes[boxIdx + 5] < 3200) throw new Error('updateRegion failed to raise block maxZ');

                // GL state mirror skips redundant calls & restores cleanly
                let calls = 0;
                const fakeGl = {
                  CULL_FACE: 1, DEPTH_TEST: 2, BLEND: 3, POLYGON_OFFSET_FILL: 4,
                  DEPTH_FUNC: 10, DEPTH_WRITEMASK: 11, BLEND_SRC_RGB: 12, BLEND_DST_RGB: 13, BLEND_SRC_ALPHA: 14, BLEND_DST_ALPHA: 15,
                  POLYGON_OFFSET_FACTOR: 16, POLYGON_OFFSET_UNITS: 17,
                  isEnabled: () => false,
                  getParameter: (p) => p === 11 ? true : 0,
                  enable: () => calls++, disable: () => calls++, depthFunc: () => calls++, depthMask: () => calls++,
                  blendFunc: () => calls++, blendFuncSeparate: () => calls++, polygonOffset: () => calls++
                };
                const tr = InstallGL(fakeGl);
                fakeGl.enable(fakeGl.BLEND);
                fakeGl.enable(fakeGl.BLEND);
                fakeGl.depthMask(true);
                fakeGl.blendFunc(770, 771);
                fakeGl.blendFunc(770, 771);
                const snap = tr.save();
                fakeGl.disable(fakeGl.BLEND);
                tr.restore(snap);
                if (calls !== 4 || tr.redundantSkipped !== 3) throw new Error(`GL tracker mismatch: calls=${calls} skipped=${tr.redundantSkipped}`);
                console.log(`O1_OK saved=${st.savedPercent}% visible=${st.visibleCells}/${st.totalCells} runs=${st.runs}`);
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
            Assert.True(run.ExitCode == 0, $"Node Block O1 test failed: {stderr}\n{stdout}");
            Assert.Contains("O1_OK", stdout);
        }
        finally
        {
            if (File.Exists(tempTestJs))
                File.Delete(tempTestJs);
        }
    }
}
