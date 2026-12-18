using System;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace W3Studio.Tests;

public sealed class BlockF1VisualFidelityTests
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

    private static (int ExitCode, string StdOut, string StdErr) RunNodeScript(string nodePath, string script)
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"w3s_f1_test_{Guid.NewGuid():N}.cjs");
        try
        {
            File.WriteAllText(tempPath, script);
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = nodePath,
                Arguments = $"\"{tempPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            Assert.NotNull(p);
            var stdout = p!.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(15000);
            return (p.ExitCode, stdout, stderr);
        }
        finally
        {
            try { File.Delete(tempPath); } catch { }
        }
    }

    [Fact]
    public void MapViewer_HasNoSimulated2DWeather_AndWiresReal3DWeatherAndDualDnc()
    {
        var srcDir = ResolveW3StudioSrcDir();
        var fixesJs = File.ReadAllText(Path.Combine(srcDir, "WebResources", "map_viewer_fixes.js"));
        var viewerJs = File.ReadAllText(Path.Combine(srcDir, "WebResources", "map_viewer.js"));
        var viewportCs = File.ReadAllText(Path.Combine(srcDir, "Controls", "WorldMap3DViewportControl.xaml.cs"));

        // 1. Simulated 2D canvas weather must be completely removed
        Assert.DoesNotContain("function drawWeatherOverlay", viewerJs);
        Assert.DoesNotContain("const weatherParticles", viewerJs);
        Assert.Contains("syncMapWeather3D()", viewerJs);
        Assert.Contains("viewer._w3sLastDtSec = dtMs / 1000;", viewerJs);
        Assert.Contains("window.__w3sCameraState = cameraState;", viewerJs);

        // 2. Host sends weatherId & weatherCode in set_regions
        Assert.Contains("weatherId = r.WeatherId", viewportCs);
        Assert.Contains("weatherCode,", viewportCs);

        // 3. Dual DNC ([TerrainLights] + [UnitLights]), MDX fog, RAW ground normals, cliff stitching, DoodadScale/Pitch, Weather.slk 3D
        Assert.Contains("parseIniSection(wedText, \"UnitLights\")", fixesJs);
        Assert.Contains("fetchText(\"TerrainArt/Weather.slk\")", fixesJs);
        Assert.Contains("class WeatherOverlay3D", fixesJs);
        Assert.Contains("function patchMdxSdShaderSource", fixesJs);
        Assert.Contains("function installMdxLayerBindHook", fixesJs);
        Assert.Contains("function syncGroundHeightMapWithRaw", fixesJs);
        Assert.Contains("gl.LUMINANCE_ALPHA", fixesJs);
        Assert.Contains("computeW3CliffLighting", fixesJs);
        Assert.Contains("function computeWorldAxisScale", fixesJs);
        Assert.Contains("function computeDoodadRotationQuat", fixesJs);
    }

    [Fact]
    public void NodeVm_VerifiesMdxShaderPatch_WeatherSlkParser_W3rParser_AndDoodadMath()
    {
        var node = FindNodeExecutable();
        if (node == null) return;

        var srcDir = ResolveW3StudioSrcDir();
        var fixesPath = Path.Combine(srcDir, "WebResources", "map_viewer_fixes.js");
        var viewerPath = Path.Combine(srcDir, "WebResources", "map_viewer.js");

        // Syntax check both scripts first
        foreach (var jsFile in new[] { fixesPath, viewerPath })
        {
            using var chk = Process.Start(new ProcessStartInfo
            {
                FileName = node,
                Arguments = $"--check \"{jsFile}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            Assert.NotNull(chk);
            var err = chk!.StandardError.ReadToEnd();
            chk.WaitForExit(10000);
            Assert.True(chk.ExitCode == 0, $"Syntax check failed for {Path.GetFileName(jsFile)}: {err}");
        }

        var escapedFixes = fixesPath.Replace("\\", "\\\\");
        var testScript = $@"
const fs = require('fs');
const vm = require('vm');
const assert = require('assert');

function DummyViewer() {{}}
DummyViewer.prototype.loadBaseFiles = async function() {{}};
DummyViewer.prototype.loadMap = function() {{}};
function DummyMap() {{}}
DummyMap.prototype.load = function() {{ return Promise.resolve(null); }};
DummyMap.prototype.loadMapInformation = function() {{}};
DummyMap.prototype.loadTerrainCliffsAndWater = async function() {{}};
DummyMap.prototype.loadDoodadsAndDestructibles = function() {{}};
DummyMap.prototype.loadUnitsAndItems = function() {{}};
DummyMap.prototype.renderShadows = function() {{}};
DummyMap.prototype.render = function() {{}};
DummyMap.prototype.die = function() {{}};
DummyMap.prototype.update = function() {{}};
DummyMap.prototype.addShadowDecal = function() {{}};

const sandbox = {{
  console,
  Math,
  Float32Array,
  Float64Array,
  Int32Array,
  Uint8Array,
  Uint16Array,
  Uint32Array,
  DataView,
  ArrayBuffer,
  Map,
  Set,
  Promise,
  TextDecoder,
  setTimeout,
  clearTimeout,
  window: {{}}
}};
sandbox.window = sandbox;
sandbox.ModelViewer = {{
  viewer: {{
    handlers: {{
      War3MapViewer: DummyViewer,
      War3Map: DummyMap
    }}
  }}
}};

const src = fs.readFileSync('{escapedFixes}', 'utf8');
vm.runInNewContext(src, sandbox, {{ filename: 'map_viewer_fixes.js' }});

// 1. MDX SD vertex + fragment shader patching
const patchFn = sandbox.W3StudioPatchMdxSdShaderSource;
assert.strictEqual(typeof patchFn, 'function');

const sampleVs = `
#define SKIN
uniform mat4 u_VP;
uniform vec3 u_lightPos;
varying vec3 v_lightDir;
void main() {{
  vec3 position = vec3(0.0);
  v_lightDir = normalize(u_lightPos - position);
  gl_Position = u_VP * vec4(position, 1.0);
}}`;
const patchedVs = patchFn(sampleVs);
assert(patchedVs.startsWith('\n#define SKIN'), 'Must preserve leading #define directive');
assert(patchedVs.includes('varying float v_fogDepth;'), 'Must add v_fogDepth varying');
assert(patchedVs.includes('v_fogDepth = gl_Position.w;'), 'Must write v_fogDepth');
assert.strictEqual(patchFn(patchedVs), patchedVs, 'Vertex patch must be idempotent');

const sampleFs = `
uniform sampler2D u_texture;
uniform float u_filterMode;
uniform bool u_unshaded;
varying vec3 v_normal;
varying vec3 v_lightDir;
vec4 getDiffuseColor() {{ return vec4(1.0); }}
void lambert() {{
  vec4 color = getDiffuseColor();
  if (!u_unshaded) {{
    float lambertFactor = clamp(dot(normalize(v_normal), normalize(v_lightDir)), 0.0, 1.0);
    lambertFactor = clamp(0.46 + 0.62 * lambertFactor, 0.36, 1.05);
    color.rgb *= lambertFactor;
  }}
  gl_FragColor = color;
}}`;
const patchedFs = patchFn(sampleFs);
assert(patchedFs.includes('uniform float u_w3sHasUnitLight;'));
assert(patchedFs.includes('uniform vec3 u_w3sUnitLightDir;'));
assert(patchedFs.includes('uniform float u_unfogged;'));
assert(patchedFs.includes('applyW3MdxFog(color.rgb)'));
assert.strictEqual(patchFn(patchedFs), patchedFs, 'Fragment patch must be idempotent');

// 2. Weather.slk SYLK parser (case-sensitive IDs, BLP path, ramps, head/tail)
const parseWeather = sandbox.W3StudioParseWeatherSlk;
assert.strictEqual(typeof parseWeather, 'function');
const sampleSlk = [
  'ID;PWXL;N;E',
  'C;Y1;X1;K""effectID""',
  'C;X2;K""texDir""',
  'C;X3;K""texFile""',
  'C;X4;K""alphaMode""',
  'C;X5;K""useFog""',
  'C;X6;K""height""',
  'C;X7;K""angx""',
  'C;X8;K""angy""',
  'C;X9;K""lifespan""',
  'C;X10;K""particles""',
  'C;X11;K""veloc""',
  'C;X12;K""head""',
  'C;X13;K""tail""',
  'C;X14;K""taillen""',
  'C;X15;K""texr""',
  'C;X16;K""texc""',
  'C;Y2;X1;K""RAhr""',
  'C;X2;K""ReplaceableTextures\\Weather""',
  'C;X3;K""rainTail""',
  'C;X4;K1',
  'C;X5;K0',
  'C;X6;K600',
  'C;X7;K5',
  'C;X8;K0',
  'C;X9;K0.9',
  'C;X10;K1800',
  'C;X11;K-1200',
  'C;X12;K0',
  'C;X13;K1',
  'C;X14;K0.1',
  'C;X15;K1',
  'C;X16;K1',
  'C;Y3;X1;K""WOcw""',
  'C;X2;K""Textures""',
  'C;X3;K""clouds8x8""',
  'C;X4;K1',
  'C;X5;K1',
  'C;X6;K150',
  'C;X7;K-50',
  'C;X8;K50',
  'C;X9;K4',
  'C;X10;K200',
  'C;X11;K-80',
  'C;X12;K1',
  'C;X13;K0',
  'C;X14;K0',
  'C;X15;K8',
  'C;X16;K8',
  'E'
].join('\n');
const wReg = parseWeather(sampleSlk, null);
assert.strictEqual(wReg.exact.size, 2);
const rahr = wReg.exact.get('RAhr');
assert(rahr, 'Must preserve mixed-case effectID RAhr');
assert.strictEqual(rahr.texture, 'ReplaceableTextures\\Weather\\rainTail.blp');
assert.strictEqual(rahr.additive, true);
assert.strictEqual(rahr.tail, true);
assert.strictEqual(rahr.head, false);
assert.strictEqual(rahr.particles, 1800);
assert.strictEqual(rahr.veloc, -1200);
assert(Math.abs(rahr.taillen - 0.1) < 1e-6);
const wocw = wReg.exact.get('WOcw');
assert.strictEqual(wocw.texRows, 8);
assert.strictEqual(wocw.texCols, 8);
assert.strictEqual(wocw.useFog, true);

// 3. Binary war3map.w3r v5 parser
const parseW3r = sandbox.W3StudioParseW3rRegions;
assert.strictEqual(typeof parseW3r, 'function');
const w3rBuf = new ArrayBuffer(64);
const dv = new DataView(w3rBuf);
const u8 = new Uint8Array(w3rBuf);
let p = 0;
dv.setInt32(p, 5, true); p += 4;
dv.setInt32(p, 1, true); p += 4;
dv.setFloat32(p, -512, true); p += 4;
dv.setFloat32(p, -256, true); p += 4;
dv.setFloat32(p, 512, true); p += 4;
dv.setFloat32(p, 768, true); p += 4;
for (const ch of 'SnowZone') u8[p++] = ch.charCodeAt(0);
u8[p++] = 0;
dv.setInt32(p, 7, true); p += 4;
for (const ch of 'SNls') u8[p++] = ch.charCodeAt(0);
u8[p++] = 0; // empty ambientSound
u8[p++] = 255; u8[p++] = 128; u8[p++] = 64; u8[p++] = 255;
const regs = parseW3r(u8.subarray(0, p));
assert.strictEqual(regs.length, 1);
assert.strictEqual(regs[0].name, 'SnowZone');
assert.strictEqual(regs[0].weatherCode, 'SNls');
assert.strictEqual(regs[0].left, -512);
assert.strictEqual(regs[0].top, 768);

// 4. Doodad world-axis scale + maxPitch/maxRoll terrain slope alignment
const dm = sandbox.W3StudioDoodadMath;
assert(dm);
const sc90 = dm.computeWorldAxisScale(18.5, 0.25, 0.01, Math.PI / 2);
assert(Math.abs(sc90[0] - 0.25) < 1e-5, '90 deg rotation swaps X/Y world-axis scale');
assert(Math.abs(sc90[1] - 18.5) < 1e-5);
assert(Math.abs(sc90[2] - 0.01) < 1e-5);

const qFlat = dm.computeDoodadRotationQuat(0, 0, 1, Math.PI / 2, 0, 0);
assert(Math.abs(qFlat[0]) < 1e-6 && Math.abs(qFlat[1]) < 1e-6);
assert(Math.abs(qFlat[2] - Math.sin(Math.PI / 4)) < 1e-6);
assert(Math.abs(qFlat[3] - Math.cos(Math.PI / 4)) < 1e-6);

// Positive maxPitch conforms to east-rising slope (nx < 0)
const qSlope = dm.computeDoodadRotationQuat(-0.5, 0, 0.8660254, 0, 0.785, 0);
assert(Math.abs(qSlope[1]) > 0.2, 'Positive maxPitch must tilt doodad along slope');

// Negative maxPitch forces fixed tilt even on flat ground (WC3 WE -3.14 upside-down trick)
const qFlipped = dm.computeDoodadRotationQuat(0, 0, 1, 0, -Math.PI, 0);
assert(Math.abs(Math.abs(qFlipped[1]) - 1.0) < 1e-5, 'Negative -PI maxPitch must flip doodad upside down');

console.log('BLOCK_F1_VM_OK');
";

        var (exitCode, stdout, stderr) = RunNodeScript(node, testScript);
        Assert.True(exitCode == 0, $"Node VM test failed (exit={exitCode}):\nSTDOUT: {stdout}\nSTDERR: {stderr}");
        Assert.Contains("BLOCK_F1_VM_OK", stdout);
    }
}
