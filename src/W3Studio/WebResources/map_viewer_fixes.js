// map_viewer_fixes.js — Warcraft III 1.27b Faithful Renderer & Edge-Case Fixes
// Loaded after viewer.min.js and before map_viewer.js.
(function () {
  "use strict";

  const MV = window.ModelViewer;
  if (!MV || !MV.viewer || !MV.viewer.handlers) {
    console.warn("[W3Studio Fixes] ModelViewer.viewer.handlers not found.");
    return;
  }

  const handlers = MV.viewer.handlers;
  const War3MapViewer = handlers.War3MapViewer;
  const War3Map = handlers.War3Map;

  if (!War3MapViewer || !War3Map) {
    console.warn("[W3Studio Fixes] War3MapViewer or War3Map missing; skipping patches.");
    return;
  }

  const GL_PREC =
    "\n#ifdef GL_FRAGMENT_PRECISION_HIGH\nprecision highp float;\n#else\nprecision mediump float;\n#endif\n";

  // =========================================================================
  // 0. Helpers: War3MapViewer.w3i, DNC MDX parser, TerrainLights INI, UberSplats
  // =========================================================================
  const SHORE_DEPTH = 24.5;
  const MAP_FLAG_CLIFF_SHORES = 0x0800;
  const MAP_FLAG_ROLLING_SHORES = 0x1000;
  const MAP_FLAG_TERRAIN_FOG = 0x2000;
  const MAP_FLAG_WATER_TINTING = 0x10000;
  const PRESET_HOURS = { dawn: 6, noon: 12, dusk: 18, midnight: 0 };

  function parseIniSection(text, sectionName) {
    const out = new Map();
    if (!text) return out;
    const targetHeader = `[${sectionName.toLowerCase()}]`;
    let inSection = false;
    for (const rawLine of text.split(/\r?\n/)) {
      const line = rawLine.trim();
      if (!line || line.startsWith("//") || line.startsWith(";")) continue;
      if (line.startsWith("[")) {
        inSection = line.toLowerCase() === targetHeader;
        continue;
      }
      if (!inSection) continue;
      const eq = line.indexOf("=");
      if (eq > 0) {
        out.set(line.slice(0, eq).trim().toUpperCase(), line.slice(eq + 1).trim());
      }
    }
    return out;
  }

  function parseW3iVisuals(bytes) {
    if (!bytes || bytes.length < 64) return null;
    try {
      const dv = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
      let p = 0;
      const i32 = () => { const v = dv.getInt32(p, true); p += 4; return v; };
      const u32 = () => { const v = dv.getUint32(p, true); p += 4; return v; };
      const f32 = () => { const v = dv.getFloat32(p, true); p += 4; return v; };
      const cstr = () => {
        const start = p;
        while (p < bytes.length && bytes[p] !== 0) p++;
        p++;
        return new TextDecoder().decode(bytes.subarray(start, p - 1));
      };

      const version = i32();
      i32(); // saves
      i32(); // editorVersion
      if (version > 27) p += 16; // buildVersion[4]
      cstr(); cstr(); cstr(); cstr(); // name, author, description, recommendedPlayers
      let cameraBounds = null;
      if (p + 32 <= bytes.length) {
        const vals = [f32(), f32(), f32(), f32(), f32(), f32(), f32(), f32()];
        const xs = [vals[0], vals[2], vals[4], vals[6]].filter(Number.isFinite);
        const ys = [vals[1], vals[3], vals[5], vals[7]].filter(Number.isFinite);
        if (xs.length === 4 && ys.length === 4) {
          const minX = Math.min(...xs), maxX = Math.max(...xs);
          const minY = Math.min(...ys), maxY = Math.max(...ys);
          if (maxX > minX && maxY > minY) {
            cameraBounds = { minX, minY, maxX, maxY };
          }
        }
      } else {
        p += 32;
      }
      const complements = p + 16 <= bytes.length
        ? [i32(), i32(), i32(), i32()]
        : [0, 0, 0, 0];
      const playableSize = p + 8 <= bytes.length
        ? [i32(), i32()]
        : [0, 0];
      const flags = u32();
      const tileset = String.fromCharCode(bytes[p++]);
      i32(); // campaignBackground
      if (version > 24) cstr(); // loadingScreenModel
      cstr(); cstr(); cstr(); // loadingScreenText, Title, Subtitle
      i32(); // loadingScreen
      if (version > 24) cstr(); // prologueScreenModel
      cstr(); cstr(); cstr(); // prologueScreenText, Title, Subtitle

      let fog = null;
      let lightEnv = tileset;
      let waterTint = [1, 1, 1, 1];
      let globalWeather = "";
      if (version > 24 && p + 25 <= bytes.length) {
        const style = i32();
        const start = f32();
        const end = f32();
        const density = f32();
        const fb = bytes[p++], fg = bytes[p++], fr = bytes[p++], fa = bytes[p++];
        if (flags & MAP_FLAG_TERRAIN_FOG) {
          fog = { style, start, end, density, color: [fr / 255, fg / 255, fb / 255] };
        }
        const weatherCode = i32();
        if (weatherCode !== 0) {
          const wChars = String.fromCharCode(
            weatherCode & 0xff,
            (weatherCode >> 8) & 0xff,
            (weatherCode >> 16) & 0xff,
            (weatherCode >> 24) & 0xff
          );
          if (/^[A-Za-z0-9]{4}$/.test(wChars)) {
            globalWeather = wChars;
          }
        }
        cstr(); // soundEnvironment
        const leChar = String.fromCharCode(bytes[p++]);
        if (/^[A-Za-z]$/.test(leChar)) lightEnv = leChar;
        const wb = bytes[p++], wg = bytes[p++], wr = bytes[p++], wa = bytes[p++];
        if (flags & MAP_FLAG_WATER_TINTING) {
          waterTint = [wr / 255, wg / 255, wb / 255, wa / 255];
        }
      }
      return {
        flags,
        tileset: tileset.toUpperCase(),
        lightEnv: lightEnv.toUpperCase(),
        fog,
        waterTint,
        globalWeather,
        cameraBounds,
        complements,
        playableSize,
        cliffShores: (flags & MAP_FLAG_CLIFF_SHORES) !== 0,
        rollingShores: (flags & MAP_FLAG_ROLLING_SHORES) !== 0
      };
    } catch (err) {
      console.debug("[W3Studio Fixes] war3map.w3i visuals read skipped:", err);
      return null;
    }
  }

  function parseWpmPathing(bytes) {
    try {
      if (!bytes || bytes.length < 16) return null;
      if (bytes[0] !== 0x4d || bytes[1] !== 0x50 || bytes[2] !== 0x33 || bytes[3] !== 0x57) return null; // 'MP3W'
      const dv = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
      const width = dv.getInt32(8, true);
      const height = dv.getInt32(12, true);
      if (width <= 0 || height <= 0 || bytes.length < 16 + width * height) return null;
      return {
        width,
        height,
        cells: bytes.slice(16, 16 + width * height)
      };
    } catch {
      return null;
    }
  }

  function isSimulatedW3sShd(map, sb, shdW, shdH) {
    if (!map || !sb || sb.length < shdW * shdH || !map.centerOffset) return false;
    const ox = map.centerOffset[0];
    const oy = map.centerOffset[1];

    const hasSolidDiskAt = (wx, wy, rad) => {
      const minSx = Math.max(0, Math.floor((wx - ox - rad) / 32));
      const maxSx = Math.min(shdW - 1, Math.ceil((wx - ox + rad) / 32));
      const minSy = Math.max(0, Math.floor((wy - oy - rad) / 32));
      const maxSy = Math.min(shdH - 1, Math.ceil((wy - oy + rad) / 32));
      const r2 = rad * rad;
      let total = 0, filled = 0;
      for (let sy = minSy; sy <= maxSy; sy++) {
        const dy = oy + (sy + 0.5) * 32 - wy;
        for (let sx = minSx; sx <= maxSx; sx++) {
          const dx = ox + (sx + 0.5) * 32 - wx;
          if (dx * dx + dy * dy <= r2) {
            total++;
            if (sb[sy * shdW + sx] === 255) filled++;
          }
        }
      }
      return total >= 4 && filled === total;
    };

    if (Array.isArray(map.units) && map.units.length > 0) {
      let totalB = 0, taintedB = 0;
      for (const u of map.units) {
        if (!u || !u.dooUnit || !u.dooUnit.id || u.dooUnit.id === "sloc") continue;
        const spec = map.getEntityPathingSpec ? map.getEntityPathingSpec("unit", u.dooUnit.id) : null;
        if (!spec || !spec.isBuilding) continue;
        totalB++;
        const x = u.dooUnit.location[0], y = u.dooUnit.location[1];
        if (hasSolidDiskAt(x + 36, y + 36, 64) || hasSolidDiskAt(x + 20, y + 20, 64)) taintedB++;
      }
      if (totalB > 0 && taintedB * 2 >= totalB) return true;
    }

    if (Array.isArray(map.doodads) && map.doodads.length > 0) {
      let totalT = 0, taintedT = 0;
      for (const d of map.doodads) {
        if (!d || !d.dooDoodad || d.dooDoodad.life === 0) continue;
        const id = d.dooDoodad.id || "";
        if (!/T(?:lt|tw|tr|tc|st|sh|ms)$/i.test(id)) continue;
        totalT++;
        if (hasSolidDiskAt(d.dooDoodad.location[0] + 20, d.dooDoodad.location[1] + 20, 28)) taintedT++;
        if (totalT >= 40) break;
      }
      if (totalT >= 3 && taintedT * 2 >= totalT) return true;
    }

    return false;
  }

  function ensureLiveShadowWorkBuf(map) {
    if (!map || !map.columns || !map.rows) return null;
    const shdW = (map.columns | 0) * 4;
    const shdH = (map.rows | 0) * 4;
    if (shdW <= 0 || shdH <= 0) return null;
    if (map._w3sShadowWorkBuf && map._w3sShadowWorkBuf.length === shdW * shdH) {
      return map._w3sShadowWorkBuf;
    }

    let buf = null;
    const shdFile = map.map && map.map.get("war3map.shd");
    if (shdFile) {
      try {
        const sb = shdFile.bytes();
        if (sb && sb.length >= shdW * shdH) {
          if (isSimulatedW3sShd(map, sb, shdW, shdH)) {
            buf = new Uint8Array(shdW * shdH);
          } else {
            buf = typeof map.softenShadowMap === "function"
              ? new Uint8Array(map.softenShadowMap(sb, shdW, shdH))
              : new Uint8Array(sb.subarray(0, shdW * shdH));
          }
        }
      } catch {
        buf = null;
      }
    }
    if (!buf) {
      buf = new Uint8Array(shdW * shdH);
    }

    if (map.corners) {
      const cols = map.columns | 0;
      const rows = map.rows | 0;
      for (let y = 0; y < rows; y++) {
        const row0 = map.corners[y];
        const row1 = map.corners[y + 1];
        if (!row0 || !row1) continue;
        for (let x = 0; x < cols; x++) {
          const c00 = row0[x], c10 = row0[x + 1], c01 = row1[x], c11 = row1[x + 1];
          const b00 = c00 && (c00.boundary || c00.mapEdge);
          const b10 = c10 && (c10.boundary || c10.mapEdge);
          const b01 = c01 && (c01.boundary || c01.mapEdge);
          const b11 = c11 && (c11.boundary || c11.mapEdge);
          if (!b00 && !b10 && !b01 && !b11) continue;

          for (let sy = 0; sy < 4; sy++) {
            const fy = sy >= 2;
            for (let sx = 0; sx < 4; sx++) {
              const fx = sx >= 2;
              const cornerFlag = fy ? (fx ? b11 : b01) : (fx ? b10 : b00);
              if (cornerFlag && buf[(y * 4 + sy) * shdW + (x * 4 + sx)] < 228) {
                buf[(y * 4 + sy) * shdW + (x * 4 + sx)] = 228;
              }
            }
          }
        }
      }
    }

    map._w3sShadowWorkBuf = buf;
    return buf;
  }

  function uploadShadowWorkBuf(map) {
    if (!map || !map.viewer || !map.viewer.gl || !map._w3sShadowWorkBuf) return;
    const gl = map.viewer.gl;
    const shdW = (map.columns | 0) * 4;
    const shdH = (map.rows | 0) * 4;
    if (shdW <= 0 || shdH <= 0) return;
    if (!map.shadowMap) {
      map.shadowMap = gl.createTexture();
    }
    gl.bindTexture(gl.TEXTURE_2D, map.shadowMap);
    gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.ALPHA, shdW, shdH, 0, gl.ALPHA, gl.UNSIGNED_BYTE, map._w3sShadowWorkBuf);
    map.hasStaticShadowMap = true;
  }

  function applyBoundaryToShadowMap(map) {
    try {
      if (!map || !map.viewer || !map.viewer.gl || !map.corners || !map.columns || !map.rows) return;
      const cols = map.columns | 0;
      const rows = map.rows | 0;
      if (cols <= 0 || rows <= 0) return;

      ensureLiveShadowWorkBuf(map);
      uploadShadowWorkBuf(map);
    } catch (err) {
      console.debug("[W3Studio Fixes] Boundary shadow mask skipped:", err);
    }
  }

  function readLightMdx(buf) {
    if (!buf || buf.length < 12) return null;
    const dv = new DataView(buf.buffer, buf.byteOffset, buf.byteLength);
    let p = 0;
    const tagAt = (off) => String.fromCharCode(buf[off], buf[off + 1], buf[off + 2], buf[off + 3]);
    if (tagAt(0) !== "MDLX") return null;
    p = 4;
    const u32 = () => { const v = dv.getUint32(p, true); p += 4; return v; };
    const i32 = () => { const v = dv.getInt32(p, true); p += 4; return v; };
    const f32 = () => { const v = dv.getFloat32(p, true); p += 4; return v; };
    const floats = (n) => { const a = []; for (let i = 0; i < n; i++) a.push(f32()); return a; };
    const readTrack = (width) => {
      p += 4;
      const n = u32(), interp = u32(), globalSeq = i32();
      const keys = [];
      for (let i = 0; i < n; i++) {
        const k = { time: i32(), value: floats(width) };
        if (interp > 1) { k.inTan = floats(width); k.outTan = floats(width); }
        keys.push(k);
      }
      return { interp, globalSeq, keys };
    };
    const NODE_TRACKS = { KGTR: ["translation", 3], KGRT: ["rotation", 4], KGSC: ["scaling", 3] };
    const LIGHT_TRACKS = { KLAS: ["attenuationStart", 1], KLAE: ["attenuationEnd", 1], KLAC: ["color", 3], KLAI: ["intensity", 1], KLBC: ["ambColor", 3], KLBI: ["ambIntensity", 1], KLAV: ["visibility", 1] };

    const model = { version: 800, sequences: [], lights: [] };
    while (p + 8 <= buf.length) {
      const tag = tagAt(p); p += 4;
      const chunkSize = u32();
      const end = Math.min(buf.length, p + chunkSize);
      if (tag === "VERS") {
        model.version = u32();
      } else if (tag === "SEQS") {
        while (p + 132 <= end) {
          p += 80;
          const start = u32(), stop = u32();
          p += 44; // moveSpeed, flags, rarity, syncPoint, bounds(28)
          model.sequences.push({ start, end: stop });
        }
      } else if (tag === "LITE") {
        while (p + 8 <= end) {
          const lightStart = p;
          const lightEnd = Math.min(end, lightStart + u32());
          const nodeStart = p;
          const nodeEnd = Math.min(lightEnd, nodeStart + u32());
          p += 80 + 12; // name, objectId, parentId, flags
          const node = {};
          while (p + 4 <= nodeEnd) {
            const spec = NODE_TRACKS[tagAt(p)];
            if (!spec) break;
            node[spec[0]] = readTrack(spec[1]);
          }
          p = nodeEnd;
          const type = u32();
          if (model.version > 800) u32(); // Reforged unknown u32
          const attStart = f32(), attEnd = f32();
          const color = floats(3), intensity = f32();
          const ambColor = floats(3), ambIntensity = f32();
          if (model.version > 800) p += 24; // Reforged shadow/falloff fields
          const light = {
            type,
            attenuationStart: { value: [attStart] },
            attenuationEnd: { value: [attEnd] },
            color: { value: color },
            intensity: { value: [intensity] },
            ambColor: { value: ambColor },
            ambIntensity: { value: [ambIntensity] },
            ...node
          };
          while (p + 4 <= lightEnd) {
            const spec = LIGHT_TRACKS[tagAt(p)];
            if (!spec) break;
            const tr = readTrack(spec[1]);
            if (spec[0] === "visibility") light.visibility = tr;
            else light[spec[0]] = { track: tr };
          }
          model.lights.push(light);
          p = lightEnd;
        }
      }
      p = end;
    }
    return model;
  }

  function sampleTrack(track, time) {
    const keys = track.keys;
    if (!keys || keys.length === 0) return [];
    if (time <= keys[0].time) return keys[0].value;
    const last = keys[keys.length - 1];
    if (time >= last.time) return last.value;
    let i = 0;
    while (i < keys.length - 2 && keys[i + 1].time <= time) i++;
    const a = keys[i], b = keys[i + 1];
    if (track.interp === 0 || b.time === a.time) return a.value;
    const u = (time - a.time) / (b.time - a.time);
    if (track.interp === 1 || !a.outTan || !b.inTan) {
      return a.value.map((v, k) => v + (b.value[k] - v) * u);
    }
    if (track.interp === 2) {
      const u2 = u * u, u3 = u2 * u;
      const h1 = 2 * u3 - 3 * u2 + 1, h2 = -2 * u3 + 3 * u2, h3 = u3 - 2 * u2 + u, h4 = u3 - u2;
      return a.value.map((v, k) => h1 * v + h2 * b.value[k] + h3 * a.outTan[k] + h4 * b.inTan[k]);
    }
    const iu = 1 - u;
    return a.value.map((v, k) => iu * iu * iu * v + 3 * iu * iu * u * a.outTan[k] + 3 * iu * u * u * b.inTan[k] + u * u * u * b.value[k]);
  }

  function evaluateDncLight(model, hour) {
    if (!model || !model.lights || model.lights.length === 0) return null;
    const l = model.lights.find((x) => x.type === 1) || model.lights[0];
    const seq = model.sequences[0] || { start: 0, end: 60000 };
    const hNorm = (((hour % 24) + 24) % 24) / 24;
    const time = seq.start + hNorm * (seq.end - seq.start);
    const propAt = (p) => p.track ? sampleTrack(p.track, p.track.globalSeq >= 0 ? 0 : time) : p.value;
    const q = l.rotation ? sampleTrack(l.rotation, l.rotation.globalSeq >= 0 ? 0 : time) : [0, 0, 0, 1];
    const [x, y, z, w] = q.length === 4 ? q : [0, 0, 0, 1];
    const dir = [2 * (x * z + w * y), 2 * (y * z - w * x), 1 - 2 * (x * x + y * y)];
    const intensity = propAt(l.intensity)[0] ?? 1;
    const ambIntensity = propAt(l.ambIntensity)[0] ?? 0;
    const bgr = (c, k) => [(c[2] ?? 1) * k, (c[1] ?? 1) * k, (c[0] ?? 1) * k];
    return {
      dir,
      diffuse: bgr(propAt(l.color), intensity),
      ambient: bgr(propAt(l.ambColor), ambIntensity),
      levels: [ambIntensity, intensity]
    };
  }

  function setFogUniforms(gl, u, fog) {
    if (u.u_fogColor !== undefined) {
      if (fog) gl.uniform4f(u.u_fogColor, fog.color[0], fog.color[1], fog.color[2], 1);
      else gl.uniform4f(u.u_fogColor, 0, 0, 0, 0);
    }
    if (u.u_fogRange !== undefined) {
      gl.uniform3f(u.u_fogRange, fog ? fog.start : 0, fog ? fog.end : 0, fog ? fog.density : 0);
    }
    if (u.u_fogStyle !== undefined) {
      gl.uniform1f(u.u_fogStyle, fog ? fog.style : 0);
    }
  }

  function setLightingUniforms(gl, u, sceneLight) {
    if (u.u_hasDncLight !== undefined) {
      gl.uniform1f(u.u_hasDncLight, sceneLight ? 1 : 0);
    }
    if (sceneLight) {
      if (u.u_lightDir !== undefined) gl.uniform3fv(u.u_lightDir, sceneLight.dir);
      if (u.u_lightDiffuse !== undefined) gl.uniform3fv(u.u_lightDiffuse, sceneLight.diffuse);
      if (u.u_lightAmbient !== undefined) gl.uniform3fv(u.u_lightAmbient, sceneLight.ambient);
    }
  }

  window.setW3LightingPreset = function (preset) {
    const key = String(preset || "noon").trim().toLowerCase();
    const hour = Object.prototype.hasOwnProperty.call(PRESET_HOURS, key) ? PRESET_HOURS[key] : 12;
    const v = window.__w3sViewer;
    if (v) {
      v._w3sLightingHour = hour;
      v._w3sLightingPreset = key;
      if (v.map && v.map._w3sDncModel) {
        v.map._w3sSceneLight = evaluateDncLight(v.map._w3sDncModel, hour);
      }
    }
  };

  // =========================================================================
  // 1. Shader upgrades (WC3 1.27b DNC lighting, shared distance fog, >14 tiles, water, 8 cliffs, UberSplats)
  // Attribute names MUST remain identical so VAO bindings in viewer.min.js stay valid.
  // =========================================================================
  const FOG_FS_BLOCK = `
varying float v_fogDepth;
uniform vec4 u_fogColor;
uniform vec3 u_fogRange;
uniform float u_fogStyle;

vec3 applyW3Fog(vec3 rgb) {
  if (u_fogColor.a < 0.5) return rgb;
  float amt;
  if (u_fogStyle < 0.5) {
    amt = u_fogRange.y > u_fogRange.x
      ? clamp((v_fogDepth - u_fogRange.x) / (u_fogRange.y - u_fogRange.x), 0.0, 1.0)
      : (v_fogDepth >= u_fogRange.y ? 1.0 : 0.0);
  } else {
    float d = min(max(v_fogDepth, 0.0) * u_fogRange.z, 20.0);
    amt = clamp(1.0 - exp(u_fogStyle < 1.5 ? -d : -d * d), 0.0, 1.0);
  }
  return mix(rgb, u_fogColor.rgb, amt);
}
`;

  const DNC_LIGHT_FS_BLOCK = `
uniform vec3 u_lightDir;
uniform vec3 u_lightDiffuse;
uniform vec3 u_lightAmbient;
uniform float u_hasDncLight;
const vec3 defaultLightDirection = normalize(vec3(-0.35, -0.35, 0.5));

vec3 computeW3Lighting(vec3 normal) {
  vec3 n = normalize(normal);
  if (u_hasDncLight > 0.5) {
    vec3 dir = normalize(u_lightDir);
    float ndl = max(dot(n, dir), 0.0);
    float softWrap = clamp(dot(n, dir) * 0.5 + 0.5, 0.0, 1.0);
    float lit = mix(ndl, softWrap, 0.22);
    return max(u_lightAmbient + u_lightDiffuse * lit, vec3(0.05));
  }
  float halfLambert = clamp(dot(n, defaultLightDirection) * 0.5 + 0.5, 0.0, 1.0);
  float diffuse = smoothstep(0.08, 0.95, halfLambert);
  return vec3(0.56, 0.60, 0.66) + vec3(0.48, 0.47, 0.44) * diffuse;
}
`;

  const GROUND_VS = `
uniform mat4 u_VP;
uniform sampler2D u_heightMap;
uniform vec2 u_size;
uniform vec2 u_offset;
uniform bool u_extended[14];
uniform float u_baseTileset;

attribute vec2 a_position;
attribute float a_InstanceID;
attribute vec4 a_textures;
attribute vec4 a_variations;

varying vec4 v_tilesets;
varying vec2 v_uv[4];
varying vec3 v_normal;
varying vec2 v_mapUv;
varying float v_fogDepth;

vec2 getCell(float variation) {
  if (variation < 16.0) {
    return vec2(mod(variation, 4.0), floor(variation / 4.0));
  } else {
    variation -= 16.0;
    return vec2(4.0 + mod(variation, 4.0), floor(variation / 4.0));
  }
}

bool isExtendedSlot(int idx) {
  for (int k = 0; k < 14; k++) {
    if (k == idx) {
      return u_extended[k];
    }
  }
  return false;
}

vec2 getUV(vec2 position, bool extended, float variation) {
  vec2 cell = getCell(variation);
  vec2 cellSize = vec2(extended ? 0.125 : 0.25, 0.25);
  vec2 uv = vec2(position.x, 1.0 - position.y);
  vec2 pixelSize = vec2(1.0 / 512.0, 1.0 / 256.0);
  return clamp((cell + uv) * cellSize, cell * cellSize + pixelSize, (cell + 1.0) * cellSize - pixelSize);
}

void main() {
  vec4 textures = a_textures - u_baseTileset;

  float t0 = (textures[0] > 0.5 && textures[0] < 14.5) ? textures[0] : 0.0;
  float t1 = (textures[1] > 0.5 && textures[1] < 14.5) ? textures[1] : 0.0;
  float t2 = (textures[2] > 0.5 && textures[2] < 14.5) ? textures[2] : 0.0;
  float t3 = (textures[3] > 0.5 && textures[3] < 14.5) ? textures[3] : 0.0;

  if (t0 > 0.5 || t1 > 0.5 || t2 > 0.5 || t3 > 0.5) {
    v_tilesets = vec4(t0, t1, t2, t3);

    v_uv[0] = t0 > 0.5 ? getUV(a_position, isExtendedSlot(int(t0 - 0.6)), a_variations[0]) : vec2(0.0);
    v_uv[1] = t1 > 0.5 ? getUV(a_position, isExtendedSlot(int(t1 - 0.6)), a_variations[1]) : vec2(0.0);
    v_uv[2] = t2 > 0.5 ? getUV(a_position, isExtendedSlot(int(t2 - 0.6)), a_variations[2]) : vec2(0.0);
    v_uv[3] = t3 > 0.5 ? getUV(a_position, isExtendedSlot(int(t3 - 0.6)), a_variations[3]) : vec2(0.0);

    vec2 corner = vec2(mod(a_InstanceID, u_size.x), floor(a_InstanceID / u_size.x));
    vec2 base = corner + a_position;
    vec2 heightSize = u_size + vec2(1.0);
    float height = texture2D(u_heightMap, (base + vec2(0.5)) / heightSize).a;

    float hL = texture2D(u_heightMap, (base + vec2(-0.5, 0.5)) / heightSize).a;
    float hR = texture2D(u_heightMap, (base + vec2(1.5, 0.5)) / heightSize).a;
    float hD = texture2D(u_heightMap, (base + vec2(0.5, -0.5)) / heightSize).a;
    float hU = texture2D(u_heightMap, (base + vec2(0.5, 1.5)) / heightSize).a;

    v_normal = normalize(vec3(hL - hR, hD - hU, 2.0));
    v_mapUv = base / u_size;

    gl_Position = u_VP * vec4(base * 128.0 + u_offset, height * 128.0, 1.0);
    v_fogDepth = gl_Position.w;
  } else {
    v_tilesets = vec4(0.0);
    v_uv[0] = vec2(0.0);
    v_uv[1] = vec2(0.0);
    v_uv[2] = vec2(0.0);
    v_uv[3] = vec2(0.0);
    v_normal = vec3(0.0, 0.0, 1.0);
    v_mapUv = vec2(0.0);
    v_fogDepth = 0.0;
    gl_Position = vec4(0.0);
  }
}
`;

  const GROUND_FS = `${GL_PREC}
uniform sampler2D u_tilesets[14];
uniform sampler2D u_shadowMap;

varying vec4 v_tilesets;
varying vec2 v_uv[4];
varying vec3 v_normal;
varying vec2 v_mapUv;
${FOG_FS_BLOCK}
${DNC_LIGHT_FS_BLOCK}

vec4 sampleTileset(float tileset, vec2 uv) {
  int i = int(tileset - 0.6);
  if (i == 0) return texture2D(u_tilesets[0], uv);
  else if (i == 1) return texture2D(u_tilesets[1], uv);
  else if (i == 2) return texture2D(u_tilesets[2], uv);
  else if (i == 3) return texture2D(u_tilesets[3], uv);
  else if (i == 4) return texture2D(u_tilesets[4], uv);
  else if (i == 5) return texture2D(u_tilesets[5], uv);
  else if (i == 6) return texture2D(u_tilesets[6], uv);
  else if (i == 7) return texture2D(u_tilesets[7], uv);
  else if (i == 8) return texture2D(u_tilesets[8], uv);
  else if (i == 9) return texture2D(u_tilesets[9], uv);
  else if (i == 10) return texture2D(u_tilesets[10], uv);
  else if (i == 11) return texture2D(u_tilesets[11], uv);
  else if (i == 12) return texture2D(u_tilesets[12], uv);
  else if (i == 13) return texture2D(u_tilesets[13], uv);
  return vec4(0.0);
}

void main() {
  vec3 colorRgb = vec3(0.0);
  float coverage = 0.0;

  if (v_tilesets[0] > 0.5) {
    vec4 t0 = sampleTileset(v_tilesets[0], v_uv[0]);
    colorRgb = t0.rgb;
    coverage = 1.0;
  }

  if (v_tilesets[1] > 0.5) {
    vec4 t1 = sampleTileset(v_tilesets[1], v_uv[1]);
    if (coverage < 0.001) {
      colorRgb = t1.rgb;
      coverage = t1.a;
    } else {
      colorRgb = mix(colorRgb, t1.rgb, t1.a);
      coverage = mix(coverage, 1.0, t1.a);
    }
  }

  if (v_tilesets[2] > 0.5) {
    vec4 t2 = sampleTileset(v_tilesets[2], v_uv[2]);
    if (coverage < 0.001) {
      colorRgb = t2.rgb;
      coverage = t2.a;
    } else {
      colorRgb = mix(colorRgb, t2.rgb, t2.a);
      coverage = mix(coverage, 1.0, t2.a);
    }
  }

  if (v_tilesets[3] > 0.5) {
    vec4 t3 = sampleTileset(v_tilesets[3], v_uv[3]);
    if (coverage < 0.001) {
      colorRgb = t3.rgb;
      coverage = t3.a;
    } else {
      colorRgb = mix(colorRgb, t3.rgb, t3.a);
      coverage = mix(coverage, 1.0, t3.a);
    }
  }

  if (coverage < 0.004) {
    discard;
  }

  vec3 lighting = computeW3Lighting(v_normal);
  float shadow = texture2D(u_shadowMap, clamp(v_mapUv, 0.0, 1.0)).a;
  vec3 lit = colorRgb * lighting * mix(vec3(1.0), vec3(0.60, 0.63, 0.70), shadow);

  gl_FragColor = vec4(applyW3Fog(lit), coverage);
}
`;

  const WATER_VS = `
uniform mat4 u_VP;
uniform sampler2D u_heightMap;
uniform sampler2D u_waterHeightMap;
uniform vec2 u_size;
uniform vec2 u_offset;
uniform float u_offsetHeight;
uniform vec2 u_waterUvOffset;
uniform vec2 u_waterScale;

attribute vec2 a_position;
attribute float a_InstanceID;
attribute float a_isWater;

varying vec2 v_uv;
varying vec2 v_mapUv;
varying float v_depth;
varying float v_fogDepth;

void main() {
  if (a_isWater > 0.5) {
    vec2 corner = vec2(mod(a_InstanceID, u_size.x), floor(a_InstanceID / u_size.x));
    vec2 base = corner + a_position;
    vec2 heightUv = (base + vec2(0.5)) / (u_size + vec2(1.0));
    v_mapUv = base / u_size;

    vec2 scale = length(u_waterScale) > 0.001 ? u_waterScale : vec2(0.5);
    v_uv = base * scale + u_waterUvOffset;

    float height = texture2D(u_heightMap, heightUv).a;
    float waterHeight = texture2D(u_waterHeightMap, heightUv).a + u_offsetHeight;
    v_depth = waterHeight - height;

    gl_Position = u_VP * vec4(base * 128.0 + u_offset, waterHeight * 128.0, 1.0);
    v_fogDepth = gl_Position.w;
  } else {
    v_uv = vec2(0.0);
    v_mapUv = vec2(0.0);
    v_depth = 0.0;
    v_fogDepth = 0.0;
    gl_Position = vec4(0.0);
  }
}
`;

  const WATER_FS = `${GL_PREC}
uniform sampler2D u_waterTexture;
uniform sampler2D u_shadowMap;
uniform vec4 u_minDeepColor;
uniform vec4 u_maxDeepColor;
uniform vec4 u_minShallowColor;
uniform vec4 u_maxShallowColor;
uniform float u_minDepth;
uniform float u_deepLevel;
uniform float u_maxDepth;
uniform vec4 u_waterTint;
uniform vec3 u_waterLightTint;

varying vec2 v_uv;
varying vec2 v_mapUv;
varying float v_depth;
${FOG_FS_BLOCK}

void main() {
  if (v_depth <= 0.005) {
    discard;
  }

  float minD = u_minDepth > 0.001 ? u_minDepth : (10.0 / 128.0);
  float deepL = u_deepLevel > 0.001 ? u_deepLevel : (64.0 / 128.0);
  float maxD = u_maxDepth > 0.001 ? u_maxDepth : (72.0 / 128.0);
  if (deepL <= minD + 0.01) deepL = minD + 0.25;
  if (maxD <= deepL + 0.01) maxD = deepL + 0.10;

  float value = clamp(v_depth, 0.0, 2.0);
  vec4 wColor;
  if (value <= deepL) {
    float t = smoothstep(minD, deepL, value);
    wColor = mix(u_minShallowColor, u_maxShallowColor, t) / 255.0;
  } else {
    float t = smoothstep(deepL, maxD, value);
    wColor = mix(u_minDeepColor, u_maxDeepColor, t) / 255.0;
  }
  wColor *= u_waterTint;

  vec4 tex = texture2D(u_waterTexture, v_uv);
  float shoreFade = smoothstep(0.005, 0.18, v_depth);
  float rippleFoam = (1.0 - smoothstep(0.02, 0.14, v_depth)) * smoothstep(0.005, 0.035, v_depth);

  vec3 tint = mix(vec3(1.0), tex.rgb * 1.15, 0.58) * wColor.rgb;
  vec3 finalRgb = mix(tint, max(tint, tex.rgb * 0.90), rippleFoam * 0.30);
  float shadow = texture2D(u_shadowMap, clamp(v_mapUv, 0.0, 1.0)).a;
  float alpha = clamp(wColor.a * mix(0.65, 1.0, tex.a) * shoreFade, 0.0, 0.92);

  if (alpha < 0.01) {
    discard;
  }

  vec3 shaded = finalRgb * u_waterLightTint * mix(vec3(1.0), vec3(0.66, 0.70, 0.76), shadow * 0.75);
  gl_FragColor = vec4(applyW3Fog(shaded), alpha);
}
`;

  const CLIFF_VS = `
uniform mat4 u_VP;
uniform sampler2D u_heightMap;
uniform vec2 u_pixel;
uniform vec2 u_centerOffset;
uniform vec2 u_mapSize;

attribute vec3 a_position;
attribute vec3 a_normal;
attribute vec2 a_uv;
attribute vec3 a_instancePosition;
attribute float a_instanceTexture;

varying vec3 v_normal;
varying vec2 v_uv;
varying float v_texture;
varying vec3 v_position;
varying vec2 v_mapUv;
varying float v_fogDepth;

void main() {
  vec2 halfPixel = u_pixel * 0.5;
  vec2 worldXY = a_instancePosition.xy + a_position.xy;
  vec2 gridPos = (worldXY - u_centerOffset.xy) / 128.0;
  vec2 corner = clamp(floor(gridPos - vec2(0.0005)), vec2(0.0), u_mapSize - vec2(1.0));
  vec2 frac = clamp(gridPos - corner, vec2(0.0), vec2(1.0));

  float bottomLeft = texture2D(u_heightMap, corner * u_pixel + halfPixel).a;
  float bottomRight = texture2D(u_heightMap, (corner + vec2(1.0, 0.0)) * u_pixel + halfPixel).a;
  float topLeft = texture2D(u_heightMap, (corner + vec2(0.0, 1.0)) * u_pixel + halfPixel).a;
  float topRight = texture2D(u_heightMap, (corner + vec2(1.0, 1.0)) * u_pixel + halfPixel).a;

  float bottom = mix(bottomLeft, bottomRight, frac.x);
  float top = mix(topLeft, topRight, frac.x);
  float height = mix(bottom, top, frac.y);

  v_normal = a_normal;
  v_uv = a_uv;
  v_texture = a_instanceTexture;
  v_position = vec3(worldXY, a_position.z + a_instancePosition.z + height * 128.0);
  v_mapUv = clamp((v_position.xy - u_centerOffset) / (u_mapSize * 128.0), 0.0, 1.0);

  gl_Position = u_VP * vec4(v_position, 1.0);
  v_fogDepth = gl_Position.w;
}
`;

  const CLIFF_FS = `${GL_PREC}
uniform sampler2D u_cliffTextures[8];
uniform sampler2D u_shadowMap;

varying vec3 v_normal;
varying vec2 v_uv;
varying float v_texture;
varying vec3 v_position;
varying vec2 v_mapUv;
${FOG_FS_BLOCK}
${DNC_LIGHT_FS_BLOCK}

vec4 sampleCliff(float texIdx, vec2 uv) {
  int i = int(texIdx + 0.1);
  if (i <= 0) return texture2D(u_cliffTextures[0], uv);
  else if (i == 1) return texture2D(u_cliffTextures[1], uv);
  else if (i == 2) return texture2D(u_cliffTextures[2], uv);
  else if (i == 3) return texture2D(u_cliffTextures[3], uv);
  else if (i == 4) return texture2D(u_cliffTextures[4], uv);
  else if (i == 5) return texture2D(u_cliffTextures[5], uv);
  else if (i == 6) return texture2D(u_cliffTextures[6], uv);
  else return texture2D(u_cliffTextures[7], uv);
}

void main() {
  vec4 color = sampleCliff(v_texture, v_uv);

  vec3 lighting = computeW3Lighting(v_normal);
  float shadow = texture2D(u_shadowMap, clamp(v_mapUv, 0.0, 1.0)).a;
  vec3 lit = color.rgb * lighting * mix(vec3(1.0), vec3(0.60, 0.63, 0.70), shadow);

  gl_FragColor = vec4(applyW3Fog(lit), color.a);
}
`;

  const SPLAT_VS = `
uniform mat4 u_VP;
uniform sampler2D u_heightMap;
uniform vec2 u_offset;
uniform vec2 u_size;

attribute vec2 a_position;
attribute vec2 a_uv;
attribute vec4 a_color;

varying vec2 v_uv;
varying vec4 v_color;
varying vec2 v_mapUv;
varying float v_fogDepth;

void main() {
  vec2 pixel = 1.0 / (u_size + vec2(1.0));
  vec2 halfPixel = pixel * 0.5;
  vec2 gridPos = (a_position - u_offset) / 128.0;
  vec2 corner = clamp(floor(gridPos), vec2(0.0), u_size - vec2(1.0));
  vec2 frac = clamp(gridPos - corner, vec2(0.0), vec2(1.0));

  float h00 = texture2D(u_heightMap, corner * pixel + halfPixel).a;
  float h10 = texture2D(u_heightMap, (corner + vec2(1.0, 0.0)) * pixel + halfPixel).a;
  float h01 = texture2D(u_heightMap, (corner + vec2(0.0, 1.0)) * pixel + halfPixel).a;
  float h11 = texture2D(u_heightMap, (corner + vec2(1.0, 1.0)) * pixel + halfPixel).a;
  float height = mix(mix(h00, h10, frac.x), mix(h01, h11, frac.x), frac.y) * 128.0;

  v_uv = a_uv;
  v_color = a_color;
  v_mapUv = clamp((a_position - u_offset) / (u_size * 128.0), 0.0, 1.0);

  gl_Position = u_VP * vec4(a_position, height + 1.8, 1.0);
  v_fogDepth = gl_Position.w;
}
`;

  const SPLAT_FS = `${GL_PREC}
uniform sampler2D u_splatTexture;
uniform sampler2D u_shadowMap;
uniform vec3 u_splatLightTint;
uniform float u_additive;

varying vec2 v_uv;
varying vec4 v_color;
varying vec2 v_mapUv;
${FOG_FS_BLOCK}

void main() {
  vec4 tex = texture2D(u_splatTexture, v_uv) * v_color;
  if (tex.a < 0.01) discard;
  if (u_additive > 0.5) {
    gl_FragColor = tex;
  } else {
    float shadow = texture2D(u_shadowMap, clamp(v_mapUv, 0.0, 1.0)).a;
    vec3 lit = tex.rgb * u_splatLightTint * mix(vec3(1.0), vec3(0.60, 0.63, 0.70), shadow);
    gl_FragColor = vec4(applyW3Fog(lit), tex.a);
  }
}
`;

  const SHADOW_VS = `
uniform mat4 u_VP;
uniform vec2 u_offset;
uniform vec2 u_size;
uniform sampler2D u_heightMap;

attribute vec2 a_position;
attribute vec2 a_uv;
attribute float a_alpha;

varying vec2 v_uv;
varying float v_alpha;
varying float v_fogDepth;

void main() {
  vec2 halfPixel = 0.5 / (u_size + 1.0);
  vec2 pixel = 1.0 / (u_size + 1.0);
  vec2 tile = (a_position - u_offset) / 128.0;
  vec2 corner = floor(tile);
  vec2 frac = tile - corner;

  float h00 = texture2D(u_heightMap, corner * pixel + halfPixel).a;
  float h10 = texture2D(u_heightMap, (corner + vec2(1.0, 0.0)) * pixel + halfPixel).a;
  float h01 = texture2D(u_heightMap, (corner + vec2(0.0, 1.0)) * pixel + halfPixel).a;
  float h11 = texture2D(u_heightMap, (corner + vec2(1.0, 1.0)) * pixel + halfPixel).a;
  float height = mix(mix(h00, h10, frac.x), mix(h01, h11, frac.x), frac.y) * 128.0;

  v_uv = a_uv;
  v_alpha = a_alpha;

  gl_Position = u_VP * vec4(a_position, height + 2.5, 1.0);
  v_fogDepth = gl_Position.w;
}
`;

  const SHADOW_FS = `${GL_PREC}
uniform sampler2D u_texture;

varying vec2 v_uv;
varying float v_alpha;
${FOG_FS_BLOCK}

void main() {
  vec4 texel = texture2D(u_texture, v_uv);
  float mask = texel.a * (1.0 - max(texel.g, texel.b));
  float a = clamp(mask * v_alpha, 0.0, 0.65);
  if (a < 0.01) discard;
  gl_FragColor = vec4(applyW3Fog(vec3(0.02, 0.03, 0.06)), a);
}
`;

  function upgradeViewerShaders(viewer) {
    if (!viewer || viewer._w3sShadersUpgraded) return;
    viewer._w3sShadersUpgraded = true;
    const webgl = viewer.webgl;
    try {
      const g = webgl.createShader(GROUND_VS, GROUND_FS);
      if (g) viewer.groundShader = g;
      const w = webgl.createShader(WATER_VS, WATER_FS);
      if (w) viewer.waterShader = w;
      const c = webgl.createShader(CLIFF_VS, CLIFF_FS);
      if (c) viewer.cliffShader = c;
      const s = webgl.createShader(SPLAT_VS, SPLAT_FS);
      if (s) viewer.splatShader = s;
      const sh = webgl.createShader(SHADOW_VS, SHADOW_FS);
      if (sh) viewer.shadowShader = sh;
    } catch (err) {
      console.error("[W3Studio Fixes] Shader compile error:", err);
    }
  }

  // =========================================================================
  // 2. Safe SLK row fallbacks & texture helpers
  // =========================================================================
  function makeClonedRow(templateRow, overrides) {
    const newMap = Object.assign({}, templateRow && templateRow.map ? templateRow.map : {}, overrides || {});
    return {
      map: newMap,
      string(key) {
        const v = newMap[key] !== undefined ? newMap[key] : newMap[String(key).toLowerCase()];
        return v !== undefined && v !== null ? String(v) : "";
      },
      number(key) {
        const v = newMap[key] !== undefined ? newMap[key] : newMap[String(key).toLowerCase()];
        const n = Number(v);
        return Number.isFinite(n) ? n : 0;
      },
    };
  }

  function installSafeBaseDataWrappers(viewer) {
    if (!viewer || viewer._w3sDataWrapped) return;
    viewer._w3sDataWrapped = true;

    const wrapTable = (table, fallbackFn) => {
      if (!table || typeof table.getRow !== "function" || table._w3sWrapped) return;
      table._w3sWrapped = true;
      const origGetRow = table.getRow.bind(table);
      table.getRow = function (id) {
        let row = origGetRow(id);
        if (!row && id !== undefined && id !== null) {
          row = origGetRow(String(id).trim());
        }
        if (!row && table.map instanceof Map) {
          const wanted = String(id || "").trim().toLowerCase();
          for (const [k, v] of table.map.entries()) {
            if (String(k).toLowerCase() === wanted) {
              row = v;
              break;
            }
          }
        }
        if (!row) {
          row = fallbackFn(table, id);
        }
        return row;
      };
    };

    wrapTable(viewer.terrainData, (table, id) => {
      const first = table.map instanceof Map ? table.map.values().next().value : null;
      if (!first) return makeClonedRow(null, { tileID: String(id || "Ldrt"), dir: "TerrainArt\\LordaeronSummer", file: "Lords_Dirt" });
      console.warn("[W3Studio Fixes] Unknown terrain tileset ID:", id, "-> falling back to", first.string("tileID"));
      return makeClonedRow(first, { tileID: String(id || first.string("tileID")) });
    });

    wrapTable(viewer.cliffTypesData, (table, id) => {
      const preferred = table.map instanceof Map ? (table.map.get("CLdi") || table.map.values().next().value) : null;
      if (!preferred) return makeClonedRow(null, { cliffID: String(id || "CLdi"), cliffModelDir: "Cliffs", rampModelDir: "CliffTrans", texDir: "ReplaceableTextures\\Cliff", texFile: "Cliff0", groundTile: "Ldrt" });
      console.warn("[W3Studio Fixes] Unknown cliff tileset ID:", id, "-> falling back to", preferred.string("cliffID"));
      return makeClonedRow(preferred, null);
    });

    wrapTable(viewer.waterData, (table, id) => {
      const preferred = table.map instanceof Map ? (table.map.get("LSha") || table.map.values().next().value) : null;
      console.warn("[W3Studio Fixes] Unknown water ID:", id, "-> falling back to LSha");
      return preferred || makeClonedRow(null, { height: 0, texRate: 20, numTex: 45, texFile: "ReplaceableTextures\\Water\\Water", minDepth: 10, deepLevel: 64, maxDepth: 72, Smin_R: 255, Smin_G: 255, Smin_B: 255, Smin_A: 0, Smax_R: 60, Smax_G: 160, Smax_B: 160, Smax_A: 200, Dmin_R: 255, Dmin_G: 255, Dmin_B: 255, Dmin_A: 128, Dmax_R: 15, Dmax_G: 40, Dmax_B: 80, Dmax_A: 245 });
    });
  }

  function createFallbackTexture(gl) {
    const tex = gl.createTexture();
    gl.bindTexture(gl.TEXTURE_2D, tex);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, 1, 1, 0, gl.RGBA, gl.UNSIGNED_BYTE, new Uint8Array([96, 96, 96, 255]));
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    return tex;
  }

  function ensureFallbackResource(map) {
    if (!map._w3sFallbackTex) {
      map._w3sFallbackTex = {
        width: 256,
        height: 256,
        webglResource: createFallbackTexture(map.viewer.gl),
      };
    }
    return map._w3sFallbackTex;
  }

  function normalizeAssetPath(path) {
    if (typeof path !== "string") return "";
    let p = path.trim();
    if (!p) return "";
    // Collapse accidental double extensions (.mdl.mdx, .mdx.mdx, .tga.blp, .blp.blp)
    p = p.replace(/\.mdl\.mdx$/i, ".mdx");
    p = p.replace(/\.mdx\.mdx$/i, ".mdx");
    p = p.replace(/\.tga\.blp$/i, ".tga");
    p = p.replace(/\.blp\.blp$/i, ".blp");
    p = p.replace(/\.dds\.blp$/i, ".dds");
    const lower = p.toLowerCase();
    const base = lower.split(/[\\/]/).pop() || "";
    if (!base || base === ".mdx" || base === ".blp" || base === "none" || base === "none.mdx" || base === "none.blp" || base === "_.mdx" || base === "_.blp" || base === "0.mdx" || base === "0.blp" || base === "_.tga" || base === "none.tga" || base === "0.tga") {
      return "";
    }
    return p;
  }

  // =========================================================================
  // 3. Patch War3MapViewer prototype (extra SLK/TXT + shaders)
  // =========================================================================
  function ensureExtraBaseFiles(viewer) {
    if (viewer._w3sExtraBasePromise) return viewer._w3sExtraBasePromise;
    viewer._w3sExtraBasePromise = (async () => {
      try {
        const fetchText = async (rel) => {
          const resp = await fetch("https://w3studio.local/mpq/" + rel.replace(/\\/g, "/"));
          return resp.ok ? await resp.text() : null;
        };
        const [splatText, wedText] = await Promise.all([
          fetchText("Splats/UberSplatData.slk"),
          fetchText("UI/WorldEditData.txt")
        ]);
        if (splatText && viewer.waterData && viewer.waterData.constructor) {
          const tbl = new viewer.waterData.constructor();
          tbl.load(splatText);
          viewer._w3sUberSplatData = tbl;
        }
        if (wedText) {
          viewer._w3sTerrainLights = parseIniSection(wedText, "TerrainLights");
        }
      } catch (err) {
        console.debug("[W3Studio Fixes] Extra base files skipped:", err);
      }
    })();
    return viewer._w3sExtraBasePromise;
  }

  const UNIT_FUNC_TXT_FILES = [
    "Units/HumanUnitFunc.txt",
    "Units/OrcUnitFunc.txt",
    "Units/UndeadUnitFunc.txt",
    "Units/NightElfUnitFunc.txt",
    "Units/NeutralUnitFunc.txt",
    "Units/CampaignUnitFunc.txt",
    "Units/ItemFunc.txt"
  ];

  function mergeUnitFuncIntoTable(table, funcText) {
    if (!table || !table.map || !funcText || typeof table.constructor !== "function") return;
    const tmp = new table.constructor();
    tmp.load(funcText);
    const lowerToKey = new Map();
    for (const k of Object.keys(table.map)) {
      lowerToKey.set(k.toLowerCase(), k);
    }
    for (const [secKey, funcRow] of Object.entries(tmp.map || {})) {
      if (!funcRow || !funcRow.map) continue;
      const existingKey = lowerToKey.get(secKey.toLowerCase()) || secKey;
      let dstRow = table.map[existingKey];
      if (!dstRow) {
        dstRow = makeClonedRow(null, null);
        table.map[existingKey] = dstRow;
        lowerToKey.set(secKey.toLowerCase(), existingKey);
      }
      if (funcRow.map.animprops) {
        dstRow.map.animprops = funcRow.map.animprops;
      }
      if (funcRow.map.attachmentanimprops && !dstRow.map.attachmentanimprops) {
        dstRow.map.attachmentanimprops = funcRow.map.attachmentanimprops;
      }
    }
  }

  function ensureUnitFuncDataLoaded(viewer) {
    if (!viewer) return Promise.resolve();
    if (viewer._w3sUnitFuncPromise) return viewer._w3sUnitFuncPromise;
    viewer._w3sUnitFuncPromise = (async () => {
      try {
        const texts = await Promise.all(UNIT_FUNC_TXT_FILES.map(async (rel) => {
          try {
            const resp = await fetch("https://w3studio.local/mpq/" + rel);
            return resp.ok ? await resp.text() : null;
          } catch {
            return null;
          }
        }));
        for (const txt of texts) {
          if (!txt) continue;
          mergeUnitFuncIntoTable(viewer.unitsData, txt);
          if (viewer.map && viewer.map.unitsData) {
            mergeUnitFuncIntoTable(viewer.map.unitsData, txt);
          }
        }
        if (viewer.map && Array.isArray(viewer.map.units)) {
          for (const u of viewer.map.units) {
            applyUnitAnimProps(viewer.map, u);
          }
        }
      } catch (err) {
        console.debug("[W3Studio Fixes] UnitFunc.txt load skipped:", err);
      }
    })();
    return viewer._w3sUnitFuncPromise;
  }

  const origLoadBaseFiles = War3MapViewer.prototype.loadBaseFiles;
  War3MapViewer.prototype.loadBaseFiles = async function () {
    ensureExtraBaseFiles(this);
    const res = await origLoadBaseFiles.apply(this, arguments);
    await ensureExtraBaseFiles(this);
    await ensureUnitFuncDataLoaded(this);
    upgradeViewerShaders(this);
    installSafeBaseDataWrappers(this);
    return res;
  };

  const origViewerLoadMap = War3MapViewer.prototype.loadMap;
  War3MapViewer.prototype.loadMap = function () {
    window.__w3sViewer = this;
    ensureExtraBaseFiles(this);
    upgradeViewerShaders(this);
    installSafeBaseDataWrappers(this);
    return origViewerLoadMap.apply(this, arguments);
  };

  // =========================================================================
  // 4. Patch War3Map prototype methods
  // =========================================================================
  const proto = War3Map.prototype;

  // 4a. Path sanitization in load() & W3I metadata / DNC light setup
  const origMapLoad = proto.load;
  proto.load = function (path) {
    const cleaned = normalizeAssetPath(path);
    if (!cleaned) {
      return Promise.resolve(null);
    }
    return origMapLoad.call(this, cleaned);
  };

  async function loadMapDncLight(map) {
    try {
      const viewer = map.viewer;
      await ensureExtraBaseFiles(viewer);
      const env = (map._w3sVisuals && map._w3sVisuals.lightEnv) || (map.solverParams && map.solverParams.tileset || "L").toUpperCase();
      const mapEntry = viewer._w3sTerrainLights && viewer._w3sTerrainLights.get(env);
      if (!mapEntry) return;
      const mdxPath = mapEntry.replace(/\.mdl$/i, ".mdx").replace(/\\/g, "/");
      const resp = await fetch("https://w3studio.local/mpq/" + mdxPath);
      if (!resp.ok || map._w3sDead) return;
      const buf = await resp.arrayBuffer();
      if (!buf || map._w3sDead) return;
      const dncModel = readLightMdx(new Uint8Array(buf));
      if (!dncModel) return;
      map._w3sDncModel = dncModel;
      const hour = Number.isFinite(viewer._w3sLightingHour) ? viewer._w3sLightingHour : 12;
      map._w3sSceneLight = evaluateDncLight(dncModel, hour);
    } catch (err) {
      console.debug("[W3Studio Fixes] DNC lighting load skipped:", err);
    }
  }

  const origLoadMapInfo = proto.loadMapInformation;
  proto.loadMapInformation = function () {
    origLoadMapInfo.apply(this, arguments);
    const wpmFile = this.map && this.map.get("war3map.wpm");
    this._w3sPathing = wpmFile ? parseWpmPathing(wpmFile.bytes()) : null;
    const w3iFile = this.map && this.map.get("war3map.w3i");
    this._w3sVisuals = (w3iFile && parseW3iVisuals(w3iFile.bytes())) || {
      flags: MAP_FLAG_CLIFF_SHORES | MAP_FLAG_ROLLING_SHORES,
      tileset: ((this.solverParams && this.solverParams.tileset) || "L").toUpperCase(),
      lightEnv: ((this.solverParams && this.solverParams.tileset) || "L").toUpperCase(),
      fog: null,
      waterTint: [1, 1, 1, 1],
      globalWeather: "",
      cameraBounds: null,
      complements: [0, 0, 0, 0],
      playableSize: [0, 0],
      cliffShores: true,
      rollingShores: true
    };
    this._w3sDncPromise = loadMapDncLight(this);
  };

  // 4b. loadTerrainCliffsAndWater(): pre-detect static shadow map, guard null textures, extract Water.slk params
  const origLoadTerrain = proto.loadTerrainCliffsAndWater;
  proto.loadTerrainCliffsAndWater = async function () {
    installSafeBaseDataWrappers(this.viewer);
    upgradeViewerShaders(this.viewer);

    // Synchronously detect war3map.shd BEFORE loadDoodadsAndDestructibles / loadUnitsAndItems run
    const shdFile = this.map && this.map.get("war3map.shd");
    let hasShdFile = false;
    if (shdFile) {
      try {
        const bytes = shdFile.bytes();
        hasShdFile = !!(bytes && bytes.length >= 256);
      } catch (e) {
        hasShdFile = false;
      }
    }
    this._mapHasShdFile = hasShdFile;
    this.hasStaticShadowMap = hasShdFile;
    this._waterUvOffset = [0, 0];
    this._waterMinDepth = 10 / 128;
    this._waterDeepLevel = 64 / 128;
    this._waterMaxDepth = 72 / 128;
    this._waterScrollRate = [0.02, 0.01];

    // Look up Water.slk depth & flow rate for this map's tileset
    try {
      const w3eFile = this.map && this.map.get("war3map.w3e");
      if (w3eFile) {
        const wBytes = w3eFile.bytes();
        // 'W3E!' header: 4B magic + 4B version + 1B tileset char at offset 8
        const tsChar = wBytes && wBytes.length > 8 ? String.fromCharCode(wBytes[8]) : "L";
        const wRow = this.viewer.waterData.getRow(tsChar + "Sha");
        if (wRow) {
          const minD = wRow.number("minDepth");
          const deepL = wRow.number("deepLevel");
          const maxD = wRow.number("maxDepth");
          if (minD > 0) this._waterMinDepth = minD / 128;
          if (deepL > 0) this._waterDeepLevel = deepL / 128;
          if (maxD > 0) this._waterMaxDepth = maxD / 128;
          const rx = wRow.number("rateX");
          const ry = wRow.number("rateY");
          if (Number.isFinite(rx) || Number.isFinite(ry)) {
            this._waterScrollRate = [rx * 0.0025, ry * 0.0025];
          }
        }
      }
    } catch (err) {
      console.debug("[W3Studio Fixes] Water.slk meta read skipped:", err);
    }

    await origLoadTerrain.apply(this, arguments);

    // Replace any null textures with 1x1 safe fallback so renderGround / renderCliffs never throw
    const fallbackTex = ensureFallbackResource(this);
    if (Array.isArray(this.tilesetTextures)) {
      for (let i = 0; i < this.tilesetTextures.length; i++) {
        if (!this.tilesetTextures[i]) {
          this.tilesetTextures[i] = fallbackTex;
        }
      }
    }
    if (Array.isArray(this.cliffTextures)) {
      if (this.cliffTextures.length === 0) {
        this.cliffTextures.push(fallbackTex);
      } else {
        for (let i = 0; i < this.cliffTextures.length; i++) {
          if (!this.cliffTextures[i]) {
            this.cliffTextures[i] = this.cliffTextures[0] || fallbackTex;
          }
        }
      }
    }
    if (Array.isArray(this.waterTextures)) {
      this.waterTextures = this.waterTextures.filter(Boolean);
    }

    // Darken WC3 boundary (0x80) and mapEdge cells directly on terrain shadowMap
    applyBoundaryToShadowMap(this);

    // Spawn classic WC3 shoreline foam emitters after terrain & water corners are ready
    try {
      const w3eFile = this.map && this.map.get("war3map.w3e");
      const tsChar = w3eFile && w3eFile.bytes().length > 8
        ? String.fromCharCode(w3eFile.bytes()[8])
        : ((this.solverParams && this.solverParams.tileset) || "L").toUpperCase();
      spawnShorelineInstances(this, this.viewer.waterData.getRow(tsChar + "Sha"));
    } catch (err) {
      console.debug("[W3Studio Fixes] Shoreline setup skipped:", err);
    }
  };

  async function spawnShorelineInstances(map, waterRow) {
    if (!waterRow || !map.corners || map.corners.length < 2 || map._w3sDead) return;
    const vis = map._w3sVisuals || { cliffShores: true, rollingShores: true };
    if (!vis.cliffShores && !vis.rollingShores) return;

    const shoreDir = (waterRow.string("shoreDir") || "").replace(/[\\/]+$/, "");
    const sFile = waterRow.string("shoreSFile");
    const ocFile = waterRow.string("shoreOCFile");
    const icFile = waterRow.string("shoreICFile");
    if (!shoreDir || !sFile || !ocFile || !icFile) return;

    const CORNERS = [[-1, -1], [1, -1], [1, 1], [-1, 1]];
    const placements = { straight: [], outside: [], inside: [] };
    const cols = map.columns, rows = map.rows;
    const layers = map.effectiveLayers;
    const offX = map.centerOffset[0], offY = map.centerOffset[1];
    const wOff = map.waterHeightOffset || 0;

    for (let y = 0; y < rows; y++) {
      const row0 = map.corners[y], row1 = map.corners[y + 1];
      if (!row0 || !row1) continue;
      for (let x = 0; x < cols; x++) {
        const cs = [row0[x], row0[x + 1], row1[x + 1], row1[x]];
        if (!cs[0].water && !cs[1].water && !cs[2].water && !cs[3].water) continue;
        let underCount = 0;
        const under = [false, false, false, false];
        let maxWaterZ = -1e9;
        for (let k = 0; k < 4; k++) {
          const c = cs[k];
          if (!c.water) continue;
          const lx = (k === 1 || k === 2) ? x + 1 : x;
          const ly = (k >= 2) ? y + 1 : y;
          const effL = (layers && layers[ly] && layers[ly][lx] !== undefined) ? layers[ly][lx] : c.layerHeight;
          const groundZ = (c.groundHeight + effL - 2) * 128;
          const waterZ = (c.waterHeight + wOff) * 128;
          if (waterZ > maxWaterZ) maxWaterZ = waterZ;
          if (waterZ - groundZ > SHORE_DEPTH) {
            under[k] = true;
            underCount++;
          }
        }
        // Only tiles with +X +Y corner (index 2) deep enough under water get shoreline waves
        if (underCount === 0 || underCount === 4 || !under[2]) continue;
        const isCliff = !(cs[0].layerHeight === cs[1].layerHeight && cs[0].layerHeight === cs[2].layerHeight && cs[0].layerHeight === cs[3].layerHeight);
        if (isCliff ? !vis.cliffShores : !vis.rollingShores) continue;

        const cx = offX + (x + 0.5) * 128;
        const cy = offY + (y + 0.5) * 128;
        const level = maxWaterZ + 0.5;
        if (underCount === 2) {
          let dx = 0, dy = 0;
          for (let k = 0; k < 4; k++) if (!under[k]) { dx += CORNERS[k][0]; dy += CORNERS[k][1]; }
          if (dx === 0 && dy === 0) continue;
          placements.straight.push([cx, cy, level, Math.atan2(dy, dx) - Math.PI]);
        } else if (underCount === 3) {
          let lx = 0, ly = 0;
          for (let k = 0; k < 4; k++) if (!under[k]) { lx = CORNERS[k][0]; ly = CORNERS[k][1]; break; }
          placements.outside.push([cx, cy, level, Math.atan2(ly, lx) - Math.atan2(1, -1)]);
        } else {
          let wx = 0, wy = 0;
          for (let k = 0; k < 4; k++) if (under[k]) { wx = CORNERS[k][0]; wy = CORNERS[k][1]; break; }
          placements.inside.push([cx, cy, level, Math.atan2(wy, wx) - Math.atan2(1, -1)]);
        }
      }
    }

    const total = placements.straight.length + placements.outside.length + placements.inside.length;
    if (total === 0) return;

    const specs = [
      { key: "straight", path: `${shoreDir}\\${sFile}\\${sFile}0.mdx` },
      { key: "outside", path: `${shoreDir}\\${ocFile}\\${ocFile}0.mdx` },
      { key: "inside", path: `${shoreDir}\\${icFile}\\${icFile}0.mdx` }
    ];
    map._w3sShoreInstances = map._w3sShoreInstances || [];
    const maxCap = 750;
    const stride = total > maxCap ? Math.ceil(total / maxCap) : 1;

    await Promise.all(specs.map(async ({ key, path }) => {
      const list = placements[key];
      if (!list.length) return;
      const model = await map.load(path);
      if (!model || map._w3sDead) return;
      for (let i = 0; i < list.length; i += stride) {
        const [px, py, pz, angle] = list[i];
        const inst = model.addInstance();
        inst.move([px, py, pz]);
        inst.rotateLocal([0, 0, Math.sin(angle * 0.5), Math.cos(angle * 0.5)]);
        if (typeof inst.setSequenceLoopMode === "function") inst.setSequenceLoopMode(2);
        if (model.sequences && model.sequences.length > 0 && typeof inst.setSequence === "function") inst.setSequence(0);
        inst.setScene(map.worldScene);
        map._w3sShoreInstances.push(inst);
      }
    }));
  }

  // 4c. Border cliffs + safe index clamping
  proto.isCliff = function (x, y) {
    if (x < 0 || x >= this.columns || y < 0 || y >= this.rows) return false;
    const c = this.corners;
    const c00 = c[y][x];
    const c10 = c[y][x + 1];
    const c01 = c[y + 1][x];
    const c11 = c[y + 1][x + 1];
    if (c00.ramp && c10.ramp && c01.ramp && c11.ramp) return false;
    if (this.effectiveLayers && this.effectiveLayers.length > 0) {
      const e00 = this.effectiveLayers[y][x];
      const e10 = this.effectiveLayers[y][x + 1];
      const e01 = this.effectiveLayers[y + 1][x];
      const e11 = this.effectiveLayers[y + 1][x + 1];
      return e00 % 1 === 0 && e10 % 1 === 0 && e01 % 1 === 0 && e11 % 1 === 0 && (e00 !== e10 || e00 !== e01 || e00 !== e11);
    }
    const h00 = c00.layerHeight;
    return h00 !== c10.layerHeight || h00 !== c01.layerHeight || h00 !== c11.layerHeight;
  };

  proto.getVariation = function (tileIndex, variation) {
    const tex = this.tilesetTextures && this.tilesetTextures[tileIndex];
    if (!tex) return 0;
    return tex.width > tex.height ? (variation < 16 ? 16 + variation : variation === 16 ? 15 : 0) : (variation === 0 ? 0 : 15);
  };

  proto.cliffGroundIndex = function (cliffIndex) {
    if (!this.cliffTilesets || this.cliffTilesets.length === 0) return 0;
    const idx = cliffIndex >= 0 && cliffIndex < this.cliffTilesets.length ? cliffIndex : 0;
    const cliffRow = this.cliffTilesets[idx] || this.cliffTilesets[0];
    if (!cliffRow) return 0;
    const groundTile = cliffRow.string("groundTile");
    const tilesets = this.tilesets || [];
    for (let i = 0; i < tilesets.length; i++) {
      if (tilesets[i] && tilesets[i].string("tileID") === groundTile) return i;
    }
    return 0;
  };

  proto.cornerTexture = function (x, y) {
    const c = this.corners;
    const cols = this.columns;
    const rows = this.rows;
    const corner = c[y][x];
    if (!corner.ramp) {
      for (let dy = -1; dy < 1; dy++) {
        for (let dx = -1; dx < 1; dx++) {
          const tx = x + dx;
          const ty = y + dy;
          if (tx >= 0 && tx < cols && ty >= 0 && ty < rows) {
            const isC = this.cliffTileMask && this.cliffTileMask.length > 0 ? this.cliffTileMask[ty * cols + tx] === 1 : this.isCliff(tx, ty);
            if (isC) {
              let ct = c[ty][tx].cliffTexture;
              if (ct === 15 || !this.cliffTilesets || ct >= this.cliffTilesets.length) {
                ct = Math.min(1, Math.max(0, (this.cliffTilesets ? this.cliffTilesets.length : 1) - 1));
              }
              return this.cliffGroundIndex(ct);
            }
          }
        }
      }
    }
    return corner.blight ? this.blightTextureIndex : Math.min(corner.groundTexture, Math.max(0, (this.tilesets ? this.tilesets.length : 1) - 1));
  };

  // 4d. rebuildCliffModels(): fallback to variation 0 on missing cliff variation + clamp texture indices
  const origRebuildCliffs = proto.rebuildCliffModels;
  proto.rebuildCliffModels = async function (cliffModelsMap) {
    if (cliffModelsMap && typeof cliffModelsMap === "object") {
      const maxCliffTex = Math.max(0, (this.cliffTilesets ? this.cliffTilesets.length : 1) - 1);
      for (const entry of Object.values(cliffModelsMap)) {
        if (entry && Array.isArray(entry.textures)) {
          for (let i = 0; i < entry.textures.length; i++) {
            if (entry.textures[i] > maxCliffTex || entry.textures[i] < 0) {
              entry.textures[i] = maxCliffTex > 0 ? Math.min(entry.textures[i] === 15 ? 1 : 0, maxCliffTex) : 0;
            }
          }
        }
      }
    }
    const viewer = this.viewer;
    const origLoadBaseFile = viewer.loadBaseFile.bind(viewer);
    // Intercept missing cliff variation inside rebuildCliffModels -> try 0.mdx before giving up
    viewer.loadBaseFile = async (path, type) => {
      let res = await origLoadBaseFile(path, type);
      if (!res && typeof path === "string" && /^Doodads\\Terrain\\/i.test(path) && /[1-9]\.mdx$/i.test(path)) {
        res = await origLoadBaseFile(path.replace(/[1-9]\.mdx$/i, "0.mdx"), type);
      }
      return res;
    };
    try {
      return await origRebuildCliffs.apply(this, arguments);
    } finally {
      viewer.loadBaseFile = origLoadBaseFile;
    }
  };

  // 4e. Render methods with clean WebGL state resets (no CULL_FACE leaks!)
  proto.renderGround = function () {
    if (!this.terrainReady || !this.heightMap) return;
    const gl = this.viewer.gl;
    const webgl = this.viewer.webgl;
    const ext = webgl.extensions.ANGLE_instanced_arrays;
    const shader = this.viewer.groundShader;
    const u = shader.uniforms;
    const a = shader.attribs;
    const textures = this.tilesetTextures || [];
    const count = textures.length;
    if (count === 0) return;

    gl.disable(gl.CULL_FACE);
    gl.enable(gl.DEPTH_TEST);
    gl.depthMask(true);
    gl.enable(gl.BLEND);
    gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);

    webgl.useShader(shader);
    gl.uniformMatrix4fv(u.u_VP, false, this.worldScene.camera.viewProjectionMatrix);
    gl.uniform2fv(u.u_offset, this.centerOffset);
    gl.uniform2f(u.u_size, this.columns, this.rows);
    gl.uniform1i(u.u_shadowMap, 14);
    gl.uniform1i(u.u_heightMap, 15);
    setFogUniforms(gl, u, this._w3sVisuals && this._w3sVisuals.fog);
    setLightingUniforms(gl, u, this._w3sSceneLight);
    gl.activeTexture(gl.TEXTURE14);
    gl.bindTexture(gl.TEXTURE_2D, this.shadowMap);
    gl.activeTexture(gl.TEXTURE15);
    gl.bindTexture(gl.TEXTURE_2D, this.heightMap);

    gl.bindBuffer(gl.ARRAY_BUFFER, this.vertexBuffer);
    gl.vertexAttribPointer(a.a_position, 2, gl.FLOAT, false, 0, 0);
    gl.bindBuffer(gl.ARRAY_BUFFER, this.instanceBuffer);
    gl.vertexAttribPointer(a.a_InstanceID, 1, gl.FLOAT, false, 0, 0);
    ext.vertexAttribDivisorANGLE(a.a_InstanceID, 1);
    gl.bindBuffer(gl.ARRAY_BUFFER, this.textureBuffer);
    gl.vertexAttribPointer(a.a_textures, 4, gl.UNSIGNED_BYTE, false, 0, 0);
    ext.vertexAttribDivisorANGLE(a.a_textures, 1);
    gl.bindBuffer(gl.ARRAY_BUFFER, this.variationBuffer);
    gl.vertexAttribPointer(a.a_variations, 4, gl.UNSIGNED_BYTE, false, 0, 0);
    ext.vertexAttribDivisorANGLE(a.a_variations, 1);
    gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, this.faceBuffer);

    const fallbackTex = ensureFallbackResource(this);
    gl.uniform1f(u.u_baseTileset, 0);
    for (let i = 0, n = Math.min(count, 14); i < n; i++) {
      const tex = textures[i] || fallbackTex;
      gl.uniform1f(u[`u_extended[${i}]`], tex.width > tex.height ? 1 : 0);
      gl.uniform1i(u[`u_tilesets[${i}]`], i);
      webgl.bindTexture(tex, i);
    }
    ext.drawElementsInstancedANGLE(gl.TRIANGLES, 6, gl.UNSIGNED_BYTE, 0, this.rows * this.columns);

    if (count > 14) {
      gl.uniform1f(u.u_baseTileset, 14);
      for (let i = 0, n = Math.min(count - 14, 14); i < n; i++) {
        const tex = textures[i + 14] || fallbackTex;
        gl.uniform1f(u[`u_extended[${i}]`], tex.width > tex.height ? 1 : 0);
        gl.uniform1i(u[`u_tilesets[${i}]`], i);
        webgl.bindTexture(tex, i);
      }
      ext.drawElementsInstancedANGLE(gl.TRIANGLES, 6, gl.UNSIGNED_BYTE, 0, this.rows * this.columns);
    }

    ext.vertexAttribDivisorANGLE(a.a_textures, 0);
    ext.vertexAttribDivisorANGLE(a.a_variations, 0);
    ext.vertexAttribDivisorANGLE(a.a_InstanceID, 0);
  };

  proto.renderCliffs = function () {
    if (!this.cliffsReady || !this.cliffModels || this.cliffModels.length === 0) return;
    if (!this.cliffTextures || this.cliffTextures.length === 0) return;

    const gl = this.viewer.gl;
    const webgl = this.viewer.webgl;
    const instExt = webgl.extensions.ANGLE_instanced_arrays;
    const vaoExt = webgl.extensions.OES_vertex_array_object;
    const shader = this.viewer.cliffShader;
    const a = shader.attribs;
    const u = shader.uniforms;

    gl.disable(gl.CULL_FACE);
    gl.enable(gl.DEPTH_TEST);
    gl.depthMask(true);
    gl.disable(gl.BLEND);

    shader.use();
    gl.uniformMatrix4fv(u.u_VP, false, this.worldScene.camera.viewProjectionMatrix);
    gl.uniform1i(u.u_heightMap, 0);
    gl.uniform2f(u.u_pixel, 1 / (this.columns + 1), 1 / (this.rows + 1));
    gl.uniform2fv(u.u_centerOffset, this.centerOffset);
    gl.uniform2f(u.u_mapSize, this.columns, this.rows);
    setFogUniforms(gl, u, this._w3sVisuals && this._w3sVisuals.fog);
    setLightingUniforms(gl, u, this._w3sSceneLight);

    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D, this.cliffHeightMap);

    const tex0 = this.cliffTextures[0] && this.cliffTextures[0].webglResource
      ? this.cliffTextures[0].webglResource
      : ensureFallbackResource(this).webglResource;

    for (let i = 0; i < 8; i++) {
      const cTex = this.cliffTextures[i] && this.cliffTextures[i].webglResource
        ? this.cliffTextures[i].webglResource
        : tex0;
      const unit = 1 + i;
      if (u[`u_cliffTextures[${i}]`] !== undefined) {
        gl.uniform1i(u[`u_cliffTextures[${i}]`], unit);
      }
      gl.activeTexture(gl.TEXTURE0 + unit);
      gl.bindTexture(gl.TEXTURE_2D, cTex);
    }

    if (u.u_shadowMap !== undefined) {
      gl.uniform1i(u.u_shadowMap, 9);
      gl.activeTexture(gl.TEXTURE9);
      gl.bindTexture(gl.TEXTURE_2D, this.shadowMap);
    }

    if (!vaoExt) {
      instExt.vertexAttribDivisorANGLE(a.a_instancePosition, 1);
      instExt.vertexAttribDivisorANGLE(a.a_instanceTexture, 1);
    }
    for (const cm of this.cliffModels) {
      cm.render(shader);
    }
    if (!vaoExt) {
      instExt.vertexAttribDivisorANGLE(a.a_instancePosition, 0);
      instExt.vertexAttribDivisorANGLE(a.a_instanceTexture, 0);
    }
  };

  proto.renderWater = function () {
    if (!this.terrainReady || !this.waterTextures || this.waterTextures.length === 0) return;
    const waterTex = this.waterTextures[0 | this.waterIndex] || this.waterTextures[0];
    if (!waterTex) return;

    const gl = this.viewer.gl;
    const webgl = this.viewer.webgl;
    const ext = webgl.extensions.ANGLE_instanced_arrays;
    const shader = this.viewer.waterShader;
    const u = shader.uniforms;
    const a = shader.attribs;

    gl.disable(gl.CULL_FACE);
    gl.enable(gl.DEPTH_TEST);
    gl.depthMask(false);
    gl.enable(gl.BLEND);
    gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);

    webgl.useShader(shader);
    gl.uniformMatrix4fv(u.u_VP, false, this.worldScene.camera.viewProjectionMatrix);
    gl.uniform2fv(u.u_offset, this.centerOffset);
    gl.uniform2f(u.u_size, this.columns, this.rows);
    gl.uniform1i(u.u_heightMap, 0);
    gl.uniform1i(u.u_waterHeightMap, 1);
    gl.uniform1i(u.u_waterTexture, 2);
    gl.uniform1i(u.u_shadowMap, 3);
    gl.uniform1f(u.u_offsetHeight, this.waterHeightOffset);
    gl.uniform4fv(u.u_maxDeepColor, this.maxDeepColor);
    gl.uniform4fv(u.u_minDeepColor, this.minDeepColor);
    gl.uniform4fv(u.u_maxShallowColor, this.maxShallowColor);
    gl.uniform4fv(u.u_minShallowColor, this.minShallowColor);

    if (u.u_minDepth !== undefined) gl.uniform1f(u.u_minDepth, this._waterMinDepth || 10 / 128);
    if (u.u_deepLevel !== undefined) gl.uniform1f(u.u_deepLevel, this._waterDeepLevel || 64 / 128);
    if (u.u_maxDepth !== undefined) gl.uniform1f(u.u_maxDepth, this._waterMaxDepth || 72 / 128);
    if (u.u_waterUvOffset !== undefined) {
      const off = this._waterUvOffset || [0, 0];
      gl.uniform2f(u.u_waterUvOffset, off[0], off[1]);
    }
    if (u.u_waterScale !== undefined) gl.uniform2f(u.u_waterScale, 0.5, 0.5);
    if (u.u_waterTint !== undefined) {
      const wt = (this._w3sVisuals && this._w3sVisuals.waterTint) || [1, 1, 1, 1];
      gl.uniform4f(u.u_waterTint, wt[0], wt[1], wt[2], wt[3]);
    }
    if (u.u_waterLightTint !== undefined) {
      const sl = this._w3sSceneLight;
      if (sl) {
        gl.uniform3f(
          u.u_waterLightTint,
          Math.max(0.15, Math.min(1.05, sl.ambient[0] + sl.diffuse[0] * 0.55)),
          Math.max(0.15, Math.min(1.05, sl.ambient[1] + sl.diffuse[1] * 0.55)),
          Math.max(0.15, Math.min(1.05, sl.ambient[2] + sl.diffuse[2] * 0.55))
        );
      } else {
        gl.uniform3f(u.u_waterLightTint, 1, 1, 1);
      }
    }
    setFogUniforms(gl, u, this._w3sVisuals && this._w3sVisuals.fog);

    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D, this.heightMap);
    gl.activeTexture(gl.TEXTURE1);
    gl.bindTexture(gl.TEXTURE_2D, this.waterHeightMap);
    gl.activeTexture(gl.TEXTURE3);
    gl.bindTexture(gl.TEXTURE_2D, this.shadowMap);

    webgl.bindTexture(waterTex, 2);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.REPEAT);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.REPEAT);

    gl.bindBuffer(gl.ARRAY_BUFFER, this.vertexBuffer);
    gl.vertexAttribPointer(a.a_position, 2, gl.FLOAT, false, 8, 0);
    gl.bindBuffer(gl.ARRAY_BUFFER, this.instanceBuffer);
    gl.vertexAttribPointer(a.a_InstanceID, 1, gl.FLOAT, false, 4, 0);
    ext.vertexAttribDivisorANGLE(a.a_InstanceID, 1);
    gl.bindBuffer(gl.ARRAY_BUFFER, this.waterBuffer);
    gl.vertexAttribPointer(a.a_isWater, 1, gl.UNSIGNED_BYTE, false, 1, 0);
    ext.vertexAttribDivisorANGLE(a.a_isWater, 1);
    gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, this.faceBuffer);
    ext.drawElementsInstancedANGLE(gl.TRIANGLES, 6, gl.UNSIGNED_BYTE, 0, this.rows * this.columns);
    ext.vertexAttribDivisorANGLE(a.a_isWater, 0);
    ext.vertexAttribDivisorANGLE(a.a_InstanceID, 0);

    gl.depthMask(true);
  };

  // =========================================================================
  // 4e2. Live Entity UberSplats, ShadowMap Updates, and WC3 Pathing / Grid Snap
  // =========================================================================
  const PATH_TEX_CACHE = new Map();
  const PATH_TEX_PENDING = new Map();

  function normalizePathTexPath(raw) {
    if (typeof raw !== "string") return "";
    let p = raw.trim();
    if (!p || p === "_" || p === "0" || /^none$/i.test(p) || /^null$/i.test(p)) return "";
    p = p.replace(/\.tga\.blp$/i, ".tga").replace(/\.blp$/i, ".tga");
    if (!/\.[a-z0-9]{2,4}$/i.test(p)) p += ".tga";
    return normalizeAssetPath(p);
  }

  function decodeTgaPathGrid(buf) {
    if (!buf || buf.length < 18) return null;
    const idLen = buf[0];
    const colorMapType = buf[1];
    const imageType = buf[2];
    const dv = new DataView(buf.buffer, buf.byteOffset, buf.byteLength);
    const cmLen = dv.getUint16(5, true);
    const cmBpp = buf[7];
    const w = dv.getUint16(12, true);
    const h = dv.getUint16(14, true);
    const bpp = buf[16];
    const desc = buf[17];
    if (w <= 0 || h <= 0 || w > 512 || h > 512) return null;
    const isRle = imageType === 10 || imageType === 11;
    if (imageType !== 2 && imageType !== 3 && !isRle) return null;

    const bytesPerPx = Math.max(1, bpp >> 3);
    let p = 18 + idLen + (colorMapType ? cmLen * Math.ceil(cmBpp / 8) : 0);
    const total = w * h;
    const pixels = new Uint8Array(total);
    const topDown = (desc & 0x20) !== 0;

    const readFlagAt = (off) => {
      if (off + bytesPerPx > buf.length) return 0;
      let r, g, b;
      if (bytesPerPx >= 3) {
        b = buf[off];
        g = buf[off + 1];
        r = buf[off + 2];
      } else {
        r = g = b = buf[off];
      }
      return (r >= 128 ? 0x02 : 0) | (g >= 128 ? 0x04 : 0) | (b >= 128 ? 0x08 : 0);
    };

    let idx = 0;
    if (!isRle) {
      for (let i = 0; i < total && p + bytesPerPx <= buf.length; i++, p += bytesPerPx) {
        const sy = (i / w) | 0;
        const sx = i % w;
        const dy = topDown ? (h - 1 - sy) : sy;
        pixels[dy * w + sx] = readFlagAt(p);
      }
    } else {
      while (idx < total && p < buf.length) {
        const header = buf[p++];
        const count = (header & 0x7f) + 1;
        if (header & 0x80) {
          const flag = readFlagAt(p);
          p += bytesPerPx;
          for (let k = 0; k < count && idx < total; k++, idx++) {
            const sy = (idx / w) | 0;
            const sx = idx % w;
            const dy = topDown ? (h - 1 - sy) : sy;
            pixels[dy * w + sx] = flag;
          }
        } else {
          for (let k = 0; k < count && idx < total && p + bytesPerPx <= buf.length; k++, idx++, p += bytesPerPx) {
            const sy = (idx / w) | 0;
            const sx = idx % w;
            const dy = topDown ? (h - 1 - sy) : sy;
            pixels[dy * w + sx] = readFlagAt(p);
          }
        }
      }
    }
    return { w, h, cells: pixels };
  }

  function requestPathTexture(map, rawPath) {
    const clean = normalizePathTexPath(rawPath);
    if (!clean) return null;
    const key = clean.toLowerCase();
    if (PATH_TEX_CACHE.has(key)) return PATH_TEX_CACHE.get(key);
    if (!PATH_TEX_PENDING.has(key)) {
      const url = "https://w3studio.local/mpq/" + clean.replace(/\\/g, "/");
      const prom = fetch(url)
        .then((r) => (r.ok ? r.arrayBuffer() : null))
        .then((ab) => {
          const decoded = ab ? decodeTgaPathGrid(new Uint8Array(ab)) : null;
          PATH_TEX_CACHE.set(key, decoded || null);
          return decoded;
        })
        .catch(() => {
          PATH_TEX_CACHE.set(key, null);
          return null;
        });
      PATH_TEX_PENDING.set(key, prom);
    }
    return null;
  }

  function getRowCaseInsensitive(table, rawcode) {
    if (!table || !rawcode) return null;
    let r = table.getRow(rawcode);
    if (r) return r;
    if (table.map instanceof Map) {
      const want = String(rawcode).toLowerCase();
      for (const [k, v] of table.map.entries()) {
        if (String(k).toLowerCase() === want) return v;
      }
    }
    return null;
  }

  function readSlkStr(row, ...cols) {
    if (!row) return "";
    for (const c of cols) {
      try {
        const s = row.string(c);
        if (typeof s === "string" && s !== "" && s !== "_" && s !== "NULL") return s;
      } catch {}
    }
    return "";
  }

  function readSlkNum(row, ...cols) {
    if (!row) return 0;
    for (const c of cols) {
      try {
        const v = row.number(c);
        if (Number.isFinite(v) && v !== 0) return v;
      } catch {}
    }
    return 0;
  }

  function findClientObjectOverride(overrides, code) {
    if (!overrides || !code) return null;
    const lower = String(code).toLowerCase();
    if (Array.isArray(overrides)) {
      if (!overrides._byLowerCode) {
        const m = new Map();
        for (const item of overrides) {
          const rc = item && (item.Rawcode || item.rawcode);
          if (rc) m.set(String(rc).toLowerCase(), item);
        }
        overrides._byLowerCode = m;
      }
      return overrides._byLowerCode.get(lower) || null;
    }
    const dict = overrides.units || overrides.doodads ? (overrides.units?.[code] || overrides.units?.[lower] || overrides.doodads?.[code] || overrides.doodads?.[lower]) : (overrides[code] || overrides[lower]);
    return dict || null;
  }

  proto.getEntityPathingSpec = function (kind, rawcode) {
    const code = String(rawcode || "").trim();
    const lowerCode = code.toLowerCase();
    const overrides = (this.viewer && this.viewer._w3sObjectOverrides) || window._w3sObjectOverrides || null;
    const ov = findClientObjectOverride(overrides, code);

    if (kind === "doodad") {
      const row = getRowCaseInsensitive(this.doodadsData, code);
      const isDestructible = ov ? !!(ov.IsDestructible ?? ov.isDestructible) : !!(row && readSlkStr(row, "destructableid"));
      const walkable = ov && typeof (ov.Walkable ?? ov.walkable) === "boolean"
        ? !!(ov.Walkable ?? ov.walkable)
        : !!(row && readSlkNum(row, "walkable") > 0);
      const pathTex = (ov && (ov.PathTex ?? ov.pathTex) !== undefined ? (ov.PathTex ?? ov.pathTex) : readSlkStr(row, "pathTex", "pathtex")) || "";
      if (pathTex) requestPathTexture(this, pathTex);
      return {
        kind: "doodad",
        rawcode: code,
        isBuilding: false,
        isItem: false,
        isLocust: false,
        isDestructible,
        walkable,
        pathTex,
        collision: 0,
        moveType: "",
        preventPlace: "",
        requirePlace: ""
      };
    }

    const row = getRowCaseInsensitive(this.unitsData, code);
    const itemRow = !row && this.itemsData ? getRowCaseInsensitive(this.itemsData, code) : null;
    const isItem = !!(itemRow || (ov && (ov.IsItem ?? ov.isItem)) || (!row && !ov && lowerCode !== "sloc"));
    const isBuilding = ov && typeof (ov.IsBuilding ?? ov.isBldg ?? ov.isbldg) === "boolean"
      ? !!(ov.IsBuilding ?? ov.isBldg ?? ov.isbldg)
      : (!isItem && !!(row && (readSlkNum(row, "isbldg", "ubdg") > 0)));
    const pathTex = (ov && (ov.PathTex ?? ov.pathTex) !== undefined ? (ov.PathTex ?? ov.pathTex) : readSlkStr(row, "pathTex", "pathtex")) || "";
    const moveType = ((ov && (ov.MoveType ?? ov.moveType) !== undefined ? (ov.MoveType ?? ov.moveType) : readSlkStr(row, "movetp", "moveType")) || "").toLowerCase();
    const preventPlace = ((ov && (ov.PreventPlace ?? ov.preventPlace) !== undefined ? (ov.PreventPlace ?? ov.preventPlace) : readSlkStr(row, "preventPlace", "upap")) || "").toLowerCase();
    const requirePlace = ((ov && (ov.RequirePlace ?? ov.requirePlace) !== undefined ? (ov.RequirePlace ?? ov.requirePlace) : readSlkStr(row, "requirePlace", "upar")) || "").toLowerCase();
    const abilStr = (readSlkStr(row, "abilList", "abils") || "").toLowerCase();
    const isLocust = abilStr.includes("aloc");
    let collision = ov && typeof (ov.Collision ?? ov.collision) === "number"
      ? (ov.Collision ?? ov.collision)
      : readSlkNum(row, "collision", "ucol");
    if (!isBuilding && !isItem && !isLocust && lowerCode !== "sloc" && (!Number.isFinite(collision) || collision <= 0)) {
      collision = 16;
    }
    if (pathTex) requestPathTexture(this, pathTex);
    return {
      kind: "unit",
      rawcode: code,
      isBuilding,
      isItem,
      isLocust,
      isDestructible: false,
      walkable: false,
      pathTex,
      collision: Number.isFinite(collision) ? collision : 0,
      moveType,
      preventPlace,
      requirePlace
    };
  };

  proto.snapEntityPosition = function (spec, wx, wy) {
    const ox = this.centerOffset ? this.centerOffset[0] : 0;
    const oy = this.centerOffset ? this.centerOffset[1] : 0;
    let grid = spec && spec.pathTex ? requestPathTexture(this, spec.pathTex) : null;
    let pw = grid ? grid.w : 0;
    let ph = grid ? grid.h : 0;

    if (spec && spec.isBuilding && (!grid || pw <= 0 || ph <= 0)) {
      pw = 4;
      ph = 4;
    }

    if (spec && spec.isBuilding && pw > 0 && ph > 0) {
      const stepX = (pw % 2 === 0) ? 64 : 32;
      const stepY = (ph % 2 === 0) ? 64 : 32;
      const relLeft = (wx - ox) - pw * 16;
      const relBottom = (wy - oy) - ph * 16;
      const snappedLeft = Math.round(relLeft / stepX) * stepX;
      const snappedBottom = Math.round(relBottom / stepY) * stepY;
      const gx = Math.round(snappedLeft / 32);
      const gy = Math.round(snappedBottom / 32);
      return {
        x: ox + gx * 32 + pw * 16,
        y: oy + gy * 32 + ph * 16,
        gx,
        gy,
        pw,
        ph,
        grid
      };
    }

    if (spec && !spec.walkable && pw > 0 && ph > 0) {
      const gx = Math.round(((wx - ox) - pw * 16) / 32);
      const gy = Math.round(((wy - oy) - ph * 16) / 32);
      return {
        x: ox + gx * 32 + pw * 16,
        y: oy + gy * 32 + ph * 16,
        gx,
        gy,
        pw,
        ph,
        grid
      };
    }

    return {
      x: wx,
      y: wy,
      gx: Math.floor((wx - ox) / 32),
      gy: Math.floor((wy - oy) / 32),
      pw: 0,
      ph: 0,
      grid: null
    };
  };

  proto.computeBaseTerrainCellFlag = function (gx, gy) {
    const cols = this.columns | 0;
    const rows = this.rows | 0;
    const tx = Math.floor(gx / 4);
    const ty = Math.floor(gy / 4);
    if (tx < 0 || ty < 0 || tx >= cols || ty >= rows || !this.corners) return 0x8e;

    const r0 = this.corners[ty];
    const r1 = this.corners[ty + 1];
    if (!r0 || !r1) return 0x8e;
    const c00 = r0[tx], c10 = r0[tx + 1], c01 = r1[tx], c11 = r1[tx + 1];
    if (!c00 || !c10 || !c01 || !c11) return 0x8e;

    const hasBoundary = !!(c00.boundary || c00.mapEdge || c10.boundary || c10.mapEdge || c01.boundary || c01.mapEdge || c11.boundary || c11.mapEdge);
    if (hasBoundary) return 0x8e;

    let flag = 0;
    const hasRamp = !!(c00.ramp || c10.ramp || c01.ramp || c11.ramp);
    const lMin = Math.min(c00.layerHeight | 0, c10.layerHeight | 0, c01.layerHeight | 0, c11.layerHeight | 0);
    const lMax = Math.max(c00.layerHeight | 0, c10.layerHeight | 0, c01.layerHeight | 0, c11.layerHeight | 0);
    if (!hasRamp && lMax > lMin) {
      flag |= 0x0a; // no-walk + no-build cliff edge
    }

    const hMin = Math.min(c00.groundHeight || 0, c10.groundHeight || 0, c01.groundHeight || 0, c11.groundHeight || 0);
    const hMax = Math.max(c00.groundHeight || 0, c10.groundHeight || 0, c01.groundHeight || 0, c11.groundHeight || 0);
    if (!hasRamp && (hMax - hMin) > 105) {
      flag |= 0x0a;
    }

    const anyWater = !!(c00.water || c10.water || c01.water || c11.water);
    if (anyWater) {
      const avgWater = ((c00.waterHeight || 0) + (c10.waterHeight || 0) + (c01.waterHeight || 0) + (c11.waterHeight || 0)) * 0.25;
      const avgGround = ((c00.groundHeight || 0) + (c10.groundHeight || 0) + (c01.groundHeight || 0) + (c11.groundHeight || 0)) * 0.25;
      const depth = avgWater - avgGround;
      if (depth > 48) {
        flag |= 0x0a; // deep water: no-walk + no-build
      } else if (depth > 4) {
        flag |= 0x08; // shallow water: no-build
      }
    }
    return flag;
  };

  proto._collectOccupiedFootprintsInBox = function (minGx, maxGx, minGy, maxGy, excludeKind, excludeCreationNumber) {
    const occupied = new Map();
    const ox = this.centerOffset ? this.centerOffset[0] : 0;
    const oy = this.centerOffset ? this.centerOffset[1] : 0;

    const addEnt = (kind, ent, rawcode, loc) => {
      if (!ent || !rawcode || !loc) return;
      if (rawcode === "sloc") return;
      if (excludeCreationNumber !== null && excludeCreationNumber !== undefined &&
          kind === excludeKind && ent.creationNumber === excludeCreationNumber) {
        return;
      }
      const spec = this.getEntityPathingSpec(kind, rawcode);
      if (spec.isItem || spec.isLocust) return;
      if (kind === "unit" && !spec.isBuilding && !spec.pathTex && spec.moveType === "fly") return;

      // Mobile non-building units (e.g. creeps, heroes, workers): stamp collision footprint into occupied box
      // so buildings/trees cannot be dropped on top of units (symmetric pathing).
      if (kind === "unit" && !spec.isBuilding && !spec.pathTex) {
        const col = Math.max(12, spec.collision || 16);
        const effRad = col * 0.85;
        const uMinGx = Math.max(minGx, Math.floor(((loc[0] - effRad) - ox) / 32));
        const uMaxGx = Math.min(maxGx, Math.floor(((loc[0] + effRad) - ox) / 32));
        const uMinGy = Math.max(minGy, Math.floor(((loc[1] - effRad) - oy) / 32));
        const uMaxGy = Math.min(maxGy, Math.floor(((loc[1] + effRad) - oy) / 32));
        if (uMaxGx < uMinGx || uMaxGy < uMinGy) return;

        for (let cy = uMinGy; cy <= uMaxGy; cy++) {
          const cellBottom = oy + cy * 32;
          const cellTop = cellBottom + 32;
          const nearY = Math.max(cellBottom, Math.min(loc[1], cellTop));
          for (let cx = uMinGx; cx <= uMaxGx; cx++) {
            const cellLeft = ox + cx * 32;
            const cellRight = cellLeft + 32;
            const nearX = Math.max(cellLeft, Math.min(loc[0], cellRight));
            if (Math.hypot(loc[0] - nearX, loc[1] - nearY) <= effRad) {
              const k = cy * 10000 + cx;
              occupied.set(k, (occupied.get(k) || 0) | 0x0a);
            }
          }
        }
        return;
      }

      if (kind === "doodad" && !spec.pathTex) {
        if (!spec.isDestructible || spec.walkable) return;
        const dGx = Math.round(((loc[0] - ox) - 32) / 32);
        const dGy = Math.round(((loc[1] - oy) - 32) / 32);
        for (let py = 0; py < 2; py++) {
          const cy = dGy + py;
          if (cy < minGy || cy > maxGy) continue;
          for (let px = 0; px < 2; px++) {
            const cx = dGx + px;
            if (cx < minGx || cx > maxGx) continue;
            const k = cy * 10000 + cx;
            occupied.set(k, (occupied.get(k) || 0) | 0x0a);
          }
        }
        return;
      }

      let grid = spec.pathTex ? requestPathTexture(this, spec.pathTex) : null;
      const pw = grid ? grid.w : (spec.isBuilding ? 4 : 0);
      const ph = grid ? grid.h : (spec.isBuilding ? 4 : 0);
      if (pw <= 0 || ph <= 0) return;

      const gx = Math.round(((loc[0] - ox) - pw * 16) / 32);
      const gy = Math.round(((loc[1] - oy) - ph * 16) / 32);
      if (gx + pw <= minGx || gx > maxGx || gy + ph <= minGy || gy > maxGy) return;

      for (let py = 0; py < ph; py++) {
        const cy = gy + py;
        if (cy < minGy || cy > maxGy) continue;
        for (let px = 0; px < pw; px++) {
          const cx = gx + px;
          if (cx < minGx || cx > maxGx) continue;
          let m = grid ? (grid.cells[py * pw + px] & 0x0e) : 0x0a;
          if (spec.walkable) m &= 0x08; // walkable bridges/ramps block buildings (0x08), not walking units
          if (m === 0) continue;
          const k = cy * 10000 + cx;
          occupied.set(k, (occupied.get(k) || 0) | m);
        }
      }
    };

    if (Array.isArray(this.units)) {
      for (const u of this.units) {
        if (u && u.dooUnit) addEnt("unit", u, u.dooUnit.id, u.dooUnit.location);
      }
    }
    if (Array.isArray(this.doodads)) {
      for (const d of this.doodads) {
        if (d && d.dooDoodad && d.dooDoodad.life !== 0) addEnt("doodad", d, d.dooDoodad.id, d.dooDoodad.location);
      }
    }
    return occupied;
  };

  proto.evaluateEntityPlacement = function (kind, rawcode, excludeCreationNumber, wx, wy, ignorePathing) {
    const spec = this.getEntityPathingSpec(kind, rawcode);
    const snap = this.snapEntityPosition(spec, wx, wy);
    const cols = this.columns | 0;
    const rows = this.rows | 0;
    const maxGx = cols * 4;
    const maxGy = rows * 4;
    const z = typeof this.heightAt === "function" ? this.heightAt(snap.x, snap.y) : 0;

    const cells = [];
    let valid = true;

    const minGx = snap.pw > 0 ? snap.gx : snap.gx;
    const minGy = snap.ph > 0 ? snap.gy : snap.gy;
    const spanW = snap.pw > 0 ? snap.pw : 1;
    const spanH = snap.ph > 0 ? snap.ph : 1;
    const occupied = this._collectOccupiedFootprintsInBox(
      minGx, minGx + spanW - 1, minGy, minGy + spanH - 1, kind, excludeCreationNumber
    );

    const requiresWater = spec.moveType === "float" || (spec.requirePlace && spec.requirePlace.includes("water"));
    const isFlyer = spec.moveType === "fly";
    const isAmph = spec.moveType === "amph";
    const allowsUnbuildable = spec.requirePlace && spec.requirePlace.includes("unbuildable");

    for (let py = 0; py < spanH; py++) {
      const cy = minGy + py;
      for (let px = 0; px < spanW; px++) {
        const cx = minGx + px;
        let mask = 0x0a;
        if (snap.pw > 0 && snap.grid) {
          mask = snap.grid.cells[py * snap.pw + px] & 0x0e;
        }
        if (snap.pw > 0 && mask === 0) continue;

        let blocked = false;
        if (cx < 0 || cy < 0 || cx >= maxGx || cy >= maxGy) {
          blocked = true;
        } else if (!ignorePathing) {
          const tFlag = this.computeBaseTerrainCellFlag(cx, cy);
          const occFlag = occupied.get(cy * 10000 + cx) || 0;
          if (tFlag & 0x80) {
            blocked = true;
          } else if (spec.isBuilding) {
            if (requiresWater) {
              const tx = Math.floor(cx / 4), ty = Math.floor(cy / 4);
              const c = this.corners && this.corners[ty] && this.corners[ty][tx];
              if (!c || !c.water) blocked = true;
            } else if (!allowsUnbuildable && (tFlag & 0x08)) {
              blocked = true;
            }
            if ((occFlag & 0x0a) !== 0) blocked = true;
          } else if (snap.pw > 0 && !spec.walkable) {
            if ((tFlag & 0x02) || (occFlag & 0x0a)) blocked = true;
          } else if (isFlyer) {
            if ((tFlag & 0x04) || (occFlag & 0x04)) blocked = true;
          } else if (isAmph) {
            if (((tFlag & 0x02) && (occFlag & 0x02)) || (occFlag & 0x02)) blocked = true;
          } else if (spec.isItem || spec.isLocust) {
            if ((tFlag & 0x02) || (occFlag & 0x02)) blocked = true;
          } else {
            if ((tFlag & 0x02) || (occFlag & 0x02)) blocked = true;
          }
        }

        if (blocked) valid = false;
        cells.push({ cx, cy, blocked, mask });
      }
    }

    // Additional symmetric unit-vs-unit / unit-vs-building circle collision check for mobile units (snap.pw === 0)
    if (!ignorePathing && kind === "unit" && !spec.isBuilding && snap.pw === 0 && !spec.isItem && !spec.isLocust && spec.rawcode !== "sloc" && Array.isArray(this.units)) {
      const myCol = Math.max(12, spec.collision || 16);
      for (const u of this.units) {
        if (!u || !u.dooUnit || !u.dooUnit.id || u.dooUnit.id === "sloc") continue;
        if (excludeCreationNumber !== null && excludeCreationNumber !== undefined && u.creationNumber === excludeCreationNumber) continue;
        const uSpec = this.getEntityPathingSpec("unit", u.dooUnit.id);
        if (uSpec.isBuilding || uSpec.isItem || uSpec.isLocust) continue;
        const uIsFlyer = uSpec.moveType === "fly";
        if (isFlyer !== uIsFlyer) continue;
        const uLoc = u.dooUnit.location;
        const otherCol = Math.max(12, uSpec.collision || 16);
        if (Math.hypot(uLoc[0] - snap.x, uLoc[1] - snap.y) < (myCol + otherCol) * 0.78) {
          valid = false;
          if (cells.length > 0) cells[0].blocked = true;
          break;
        }
      }
    }

    return {
      x: snap.x,
      y: snap.y,
      z,
      gx: minGx,
      gy: minGy,
      pw: spanW,
      ph: spanH,
      hasFootprint: snap.pw > 0 && snap.ph > 0,
      valid: ignorePathing ? (minGx >= 0 && minGy >= 0 && minGx + spanW <= maxGx && minGy + spanH <= maxGy) : valid,
      cells
    };
  };

  proto.syncLiveWpmBox = function (boxA, boxB) {
    const wpm = this._w3sPathing;
    if (!wpm || !wpm.cells || wpm.width <= 0 || wpm.height <= 0) return;

    const boxes = [boxA, boxB].filter((b) => b && b.pw > 0 && b.ph > 0);
    if (boxes.length === 0) return;

    let minGx = wpm.width, minGy = wpm.height, maxGx = -1, maxGy = -1;
    for (const b of boxes) {
      if (b.gx < minGx) minGx = b.gx;
      if (b.gy < minGy) minGy = b.gy;
      if (b.gx + b.pw - 1 > maxGx) maxGx = b.gx + b.pw - 1;
      if (b.gy + b.ph - 1 > maxGy) maxGy = b.gy + b.ph - 1;
    }
    minGx = Math.max(0, minGx);
    minGy = Math.max(0, minGy);
    maxGx = Math.min(wpm.width - 1, maxGx);
    maxGy = Math.min(wpm.height - 1, maxGy);
    if (maxGx < minGx || maxGy < minGy) return;

    const occupied = this._collectOccupiedFootprintsInBox(minGx, maxGx, minGy, maxGy, null, null);
    for (let gy = minGy; gy <= maxGy; gy++) {
      const rowOff = gy * wpm.width;
      for (let gx = minGx; gx <= maxGx; gx++) {
        const baseFlag = this.computeBaseTerrainCellFlag(gx, gy) & 0x0e;
        const occ = occupied.get(gy * 10000 + gx) || 0;
        const old = wpm.cells[rowOff + gx];
        wpm.cells[rowOff + gx] = (old & 0xf0) | baseFlag | occ;
      }
    }
  };

  // --- UberSplat entry tracking keyed by creationNumber ---
  function getEntityCreationNumber(ent) {
    if (!ent) return -1;
    if (typeof ent.creationNumber === "number") return ent.creationNumber;
    if (ent.dooUnit && typeof ent.dooUnit.creationNumber === "number") return ent.dooUnit.creationNumber;
    if (ent.dooDoodad && typeof ent.dooDoodad.editorId === "number") return ent.dooDoodad.editorId;
    return -1;
  }

  function rebuildSplatBatchGeometry(batch) {
    batch.vertices.length = 0;
    batch.indices.length = 0;
    if (!batch.entries || batch.entries.size === 0) {
      batch.indexCount = 0;
      return;
    }
    const grid = 4;
    const stride = grid + 1;
    for (const ent of batch.entries.values()) {
      const baseVert = batch.vertices.length / 8;
      if (baseVert + 25 >= 65535) break;
      const ux = ent.x;
      const uy = ent.y;
      const s = ent.scale;
      for (let iy = 0; iy <= grid; iy++) {
        const fy = iy / grid;
        const py = uy + (fy - 0.5) * 2 * s;
        for (let ix = 0; ix <= grid; ix++) {
          const fx = ix / grid;
          const px = ux + (fx - 0.5) * 2 * s;
          batch.vertices.push(px, py, fx, 1 - fy, ent.r, ent.g, ent.b, ent.a);
        }
      }
      for (let iy = 0; iy < grid; iy++) {
        for (let ix = 0; ix < grid; ix++) {
          const v00 = baseVert + iy * stride + ix;
          const v10 = v00 + 1;
          const v01 = v00 + stride;
          const v11 = v01 + 1;
          batch.indices.push(v00, v10, v11, v00, v11, v01);
        }
      }
    }
    batch.indexCount = batch.indices.length;
  }

  async function addUnitUberSplat(map, unit) {
    if (!unit || !unit.dooUnit || map._w3sDead) return;
    const id = unit.dooUnit.id;
    if (!id || id === "sloc") return;
    await ensureExtraBaseFiles(map.viewer);
    if (map._w3sDead) return;
    const splatTable = map.viewer._w3sUberSplatData;
    if (!splatTable) return;
    const overrides = (map.viewer && map.viewer._w3sObjectOverrides) || window._w3sObjectOverrides || null;
    const ov = findClientObjectOverride(overrides, id);
    const uRow = unit.row || getRowCaseInsensitive(map.unitsData, id);
    const splatName = ov
      ? String(ov.UberSplat ?? ov.uberSplat ?? "").trim()
      : (uRow ? uRow.string("uberSplat") : "");
    if (!splatName || splatName === "_" || splatName === "0" || splatName === "NULL" || /^none$/i.test(splatName)) return;

    const sRow = getRowCaseInsensitive(splatTable, splatName);
    if (!sRow) return;

    const texPath = normalizeAssetPath(`${sRow.string("Dir") || "ReplaceableTextures\\Splats"}\\${sRow.string("file")}.blp`);
    if (!texPath) return;

    const scale = sRow.number("Scale") > 0 ? sRow.number("Scale") : 100;
    const blend = (sRow.number("BlendMode") | 0) === 1 ? 1 : 0;
    const numOr = (col, def) => {
      const v = sRow.number(col);
      return Number.isFinite(v) && (v > 0 || sRow.string(col) !== "") ? v : def;
    };
    const r = numOr("MiddleR", 255) / 255;
    const g = numOr("MiddleG", 255) / 255;
    const b = numOr("MiddleB", 255) / 255;
    const a = numOr("MiddleA", 255) / 255;
    if (a <= 0.005) return;

    const batches = map._w3sSplatBatches || (map._w3sSplatBatches = new Map());
    const key = `${blend}:${texPath.toLowerCase()}`;
    let batch = batches.get(key);
    if (!batch) {
      batch = { texturePath: texPath, texture: null, blend, entries: new Map(), vertices: [], indices: [], vb: null, ib: null, indexCount: 0, dirty: true };
      batches.set(key, batch);
      map.load(texPath).then((res) => {
        if (batch && res && !map._w3sDead) {
          batch.texture = res;
          if (typeof window._w3sPulseRender === "function") window._w3sPulseRender(20);
        }
      });
    }

    const cn = getEntityCreationNumber(unit);
    if (cn >= 0) {
      batch.entries.set(cn, { x: unit.dooUnit.location[0], y: unit.dooUnit.location[1], scale, r, g, b, a });
      const unitMap = map._w3sUnitSplatBatchMap || (map._w3sUnitSplatBatchMap = new Map());
      unitMap.set(cn, batch);
      batch.dirty = true;
    }
  }

  function updateUnitUberSplatLocation(map, creationNumber, x, y) {
    const unitMap = map && map._w3sUnitSplatBatchMap;
    if (!unitMap) return;
    const batch = unitMap.get(creationNumber);
    if (!batch || !batch.entries) return;
    const entry = batch.entries.get(creationNumber);
    if (!entry) return;
    entry.x = x;
    entry.y = y;
    batch.dirty = true;
  }

  function removeUnitUberSplat(map, creationNumber) {
    const unitMap = map && map._w3sUnitSplatBatchMap;
    if (!unitMap) return;
    const batch = unitMap.get(creationNumber);
    if (batch && batch.entries && batch.entries.delete(creationNumber)) {
      batch.dirty = true;
    }
    unitMap.delete(creationNumber);
  }

  // --- Authentic Warcraft III Shadow Textures (ReplaceableTextures\Shadows\*.blp) ---
  // Each entry is [widthSubcells, heightSubcells, redPivotX, redPivotY] extracted directly from war3.mpq / War3x.mpq.
  const WC3_SHADOW_SPECS = {
    "buildingshadowlarge.blp": [13, 13, 3, 9],
    "buildingshadowmed.blp": [13, 13, 3, 9],
    "buildingshadowsmall.blp": [9, 9, 3, 6],
    "buildingshadowxlarge.blp": [18, 18, 5, 13],
    "shadow.blp": [64, 64, -1, -1],
    "shadowaltarofdarkness.blp": [13, 13, 2, 10],
    "shadowaltarofdepths.blp": [18, 18, 6, 11],
    "shadowaltarofelders.blp": [13, 13, 2, 10],
    "shadowaltarofkings.blp": [12, 12, 3, 8],
    "shadowaltarofstorms.blp": [13, 13, 3, 9],
    "shadowancientprotector.blp": [13, 13, 2, 10],
    "shadowancientoflore.blp": [18, 18, 5, 13],
    "shadowancientofwar.blp": [18, 18, 5, 13],
    "shadowancientofwind.blp": [18, 18, 5, 13],
    "shadowarcaneobservatory.blp": [18, 18, 2, 16],
    "shadowarcanesanctum.blp": [13, 13, 3, 9],
    "shadowarcanevault.blp": [13, 13, 3, 9],
    "shadowarmory.blp": [13, 13, 3, 9],
    "shadowbarricade.blp": [9, 9, 3, 6],
    "shadowbearden.blp": [13, 13, 1, 11],
    "shadowbeastiary.blp": [13, 13, 3, 9],
    "shadowblackcitidel.blp": [18, 18, 5, 13],
    "shadowblacksmith.blp": [12, 12, 3, 8],
    "shadowboneyard.blp": [13, 13, 2, 10],
    "shadowbuildingnull.blp": [4, 4, 1, 2],
    "shadowcage.blp": [9, 9, 3, 6],
    "shadowcannontower.blp": [9, 9, 3, 6],
    "shadowcastle.blp": [18, 18, 5, 13],
    "shadowchimaeraroost.blp": [15, 15, 1, 13],
    "shadowcitytree.blp": [9, 9, 1, 7],
    "shadowcrates.blp": [9, 9, 3, 6],
    "shadowcrypt.blp": [13, 13, 2, 10],
    "shadowdalaranbuilding.blp": [20, 20, 7, 12],
    "shadowdemongate.blp": [18, 18, 8, 10],
    "shadowflyer.blp": [64, 64, -1, -1],
    "shadowforge.blp": [13, 13, 3, 9],
    "shadowfortress.blp": [18, 18, 6, 11],
    "shadowgargoylespire.blp": [13, 13, 2, 10],
    "shadowgate1.blp": [20, 20, 9, 10],
    "shadowgate2.blp": [20, 20, 7, 12],
    "shadowgate3.blp": [20, 20, 9, 10],
    "shadowgate4.blp": [20, 20, 8, 11],
    "shadowgoblinmerchant.blp": [13, 13, 4, 8],
    "shadowgoblinshipyard.blp": [13, 13, 2, 10],
    "shadowgreathall.blp": [13, 13, 3, 9],
    "shadowgryphonaviary.blp": [13, 13, 2, 10],
    "shadowguardtower.blp": [9, 9, 3, 6],
    "shadowhallsofthedead.blp": [18, 18, 5, 13],
    "shadowhighelvenbarracks.blp": [13, 13, 3, 9],
    "shadowhouse.blp": [9, 9, 4, 6],
    "shadowhumanbarracks.blp": [13, 13, 2, 9],
    "shadowhumanlumbermill.blp": [13, 13, 2, 9],
    "shadowhumanshipyard.blp": [13, 13, 3, 9],
    "shadowhuntershall.blp": [13, 13, 0, 12],
    "shadowhut.blp": [9, 9, 4, 6],
    "shadowkeep.blp": [18, 18, 5, 13],
    "shadowmagicvault.blp": [13, 13, 4, 10],
    "shadowmercenarycamp.blp": [13, 13, 2, 9],
    "shadowmoonwell.blp": [9, 9, 1, 7],
    "shadownecropolis.blp": [18, 18, 5, 13],
    "shadoworcbarracks.blp": [13, 13, 3, 9],
    "shadoworclumbermill.blp": [13, 13, 2, 10],
    "shadowportalse.blp": [18, 18, 2, 15],
    "shadowportalsw.blp": [24, 24, 2, 19],
    "shadowsacrificialpit.blp": [13, 13, 2, 10],
    "shadowshrineofazshara.blp": [18, 18, 6, 11],
    "shadowslaughterhouse.blp": [13, 13, 1, 10],
    "shadowspiritlodge.blp": [13, 13, 3, 9],
    "shadowstonewall1.blp": [10, 10, 4, 5],
    "shadowstonewall2.blp": [10, 10, 3, 6],
    "shadowstonewall3.blp": [10, 10, 5, 5],
    "shadowstonewall4.blp": [10, 10, 4, 7],
    "shadowstronghold.blp": [18, 18, 5, 13],
    "shadowtaurentotem.blp": [13, 13, 2, 10],
    "shadowtempleoftides.blp": [18, 18, 4, 14],
    "shadowtempleofthedamned.blp": [13, 13, 2, 10],
    "shadowtombofrelics.blp": [13, 13, 4, 8],
    "shadowtowerofthesun.blp": [14, 14, 1, 11],
    "shadowtownhall.blp": [13, 13, 5, 8],
    "shadowtrashedcage.blp": [9, 9, 3, 6],
    "shadowtreeoflife.blp": [18, 18, 5, 13],
    "shadowtrollburrow.blp": [9, 9, 4, 6],
    "shadowvoodoolounge.blp": [13, 13, 3, 9],
    "shadowwatchtower.blp": [9, 9, 3, 6],
    "shadowziggurat.blp": [13, 13, 2, 10]
  };

  const BUILDING_SHADOW_DIM_CACHE = new Map();
  const BUILDING_SHADOW_DIM_PENDING = new Set();

  function isDisabledShadowStr(val) {
    if (!val) return true;
    const s = String(val).trim();
    return !s || s === "_" || s === "0" || /^none$/i.test(s);
  }

  function extractRedPivotFromGlTexture(map, tex) {
    const w = tex && tex.width | 0;
    const h = tex && tex.height | 0;
    if (!w || !h || w > 64 || h > 64 || !tex.webglResource || !map || !map.viewer || !map.viewer.gl) {
      return [w || 10, h || 10, -1, -1];
    }
    const gl = map.viewer.gl;
    let redX = -1, redY = -1;
    const prevFb = gl.getParameter(gl.FRAMEBUFFER_BINDING);
    const fb = gl.createFramebuffer();
    try {
      gl.bindFramebuffer(gl.FRAMEBUFFER, fb);
      gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, tex.webglResource, 0);
      if (gl.checkFramebufferStatus(gl.FRAMEBUFFER) === gl.FRAMEBUFFER_COMPLETE) {
        const pixels = new Uint8Array(w * h * 4);
        gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, pixels);
        for (let y = 0; y < h; y++) {
          for (let x = 0; x < w; x++) {
            const off = (y * w + x) * 4;
            if (pixels[off] > 150 && pixels[off + 1] < 60 && pixels[off + 2] < 60) {
              redX = x;
              redY = y;
            }
          }
        }
      }
    } catch {
      // Fallback to centered if readPixels is unavailable
    } finally {
      gl.bindFramebuffer(gl.FRAMEBUFFER, prevFb);
      gl.deleteFramebuffer(fb);
    }
    return [w, h, redX, redY];
  }

  function emitAuthenticShadowDecal(map, texPath, cx, cy, w, h, alpha) {
    if (!map) return;
    map._w3sAllowShadowDecal = true;
    try {
      proto.addShadowDecal.call(map, texPath, cx, cy, w, h, alpha);
    } finally {
      map._w3sAllowShadowDecal = false;
    }
  }

  function emitBuildingOrDestructibleShadow(map, shadowName, bx, by, alpha) {
    const texPath = `ReplaceableTextures\\Shadows\\${shadowName}.blp`;
    const fileKey = `${shadowName}.blp`.toLowerCase();
    let spec = WC3_SHADOW_SPECS[fileKey] || BUILDING_SHADOW_DIM_CACHE.get(fileKey);

    if (!spec) {
      const existingBatch = map.shadowBatches && map.shadowBatches.get(texPath);
      if (existingBatch && existingBatch.texture && existingBatch.texture.width > 0) {
        spec = extractRedPivotFromGlTexture(map, existingBatch.texture);
        BUILDING_SHADOW_DIM_CACHE.set(fileKey, spec);
      }
    }

    if (spec) {
      const [w, h, redX, redY] = spec;
      const worldW = 32 * w;
      const worldH = 32 * h;
      const cx = bx + (redX >= 0 ? (0.5 * w - (redX + 0.5)) * 32 : 0);
      const cy = by + (redY >= 0 ? (redY + 0.5 - 0.5 * h) * 32 : 0);
      emitAuthenticShadowDecal(map, texPath, cx, cy, worldW, worldH, alpha);
    } else if (!BUILDING_SHADOW_DIM_PENDING.has(fileKey) && typeof map.load === "function") {
      BUILDING_SHADOW_DIM_PENDING.add(fileKey);
      map.load(texPath).then((tex) => {
        BUILDING_SHADOW_DIM_PENDING.delete(fileKey);
        if (tex && tex.width > 0 && tex.height > 0) {
          BUILDING_SHADOW_DIM_CACHE.set(fileKey, extractRedPivotFromGlTexture(map, tex));
          scheduleRebuildShadowDecals(map);
        }
      }).catch(() => {
        BUILDING_SHADOW_DIM_PENDING.delete(fileKey);
      });
    }
  }

  function scheduleRebuildShadowDecals(map) {
    if (!map || map._w3sDead || map._w3sShadowRebuildScheduled) return;
    map._w3sShadowRebuildScheduled = true;
    Promise.resolve().then(() => {
      map._w3sShadowRebuildScheduled = false;
      if (!map._w3sDead) {
        rebuildDynamicUnitShadowDecals(map);
      }
    });
  }

  function rebuildDynamicUnitShadowDecals(map) {
    if (!map || !map.shadowBatches) return;
    for (const batch of map.shadowBatches.values()) {
      batch.vertices.length = 0;
      batch.indices.length = 0;
      batch.indexCount = 0;
      batch.dirty = true;
    }

    // If war3map.shd was loaded before units/doodads finished populating, re-check once so any old synthetic 0xFF disks are wiped
    if (!map._w3sShdVerifiedAfterEntities && Array.isArray(map.units) && map.units.length > 0 && map.columns && map.rows) {
      map._w3sShdVerifiedAfterEntities = true;
      const shdFile = map.map && map.map.get("war3map.shd");
      const shdW = (map.columns | 0) * 4;
      const shdH = (map.rows | 0) * 4;
      if (shdFile && shdW > 0 && shdH > 0) {
        try {
          const sb = shdFile.bytes();
          if (sb && isSimulatedW3sShd(map, sb, shdW, shdH)) {
            map._w3sShadowWorkBuf = null;
            ensureLiveShadowWorkBuf(map);
            uploadShadowWorkBuf(map);
          }
        } catch {}
      }
    }

    const overrides = (map.viewer && map.viewer._w3sObjectOverrides) || window._w3sObjectOverrides || null;

    if (Array.isArray(map.units)) {
      for (const u of map.units) {
        if (!u || !u.dooUnit) continue;
        const id = u.dooUnit.id;
        if (!id || id === "sloc") continue;
        const ov = findClientObjectOverride(overrides, id);
        const t = u.row || getRowCaseInsensitive(map.unitsData, id) || (map.itemsData && getRowCaseInsensitive(map.itemsData, id));
        if (!t && !ov) continue;
        const spec = map.getEntityPathingSpec ? map.getEntityPathingSpec("unit", id) : null;
        const isBldg = !!(spec && spec.isBuilding);
        const isItem = !!(spec && spec.isItem);
        if (isItem) continue;

        const ovScale = ov && (ov.ModelScale ?? ov.modelScale);
        const baseModelScale = (typeof ovScale === "number" && ovScale > 0) ? ovScale : (readSlkNum(t, "modelScale") || 1);
        const n = (u.dooUnit.scale[0] || 1) * baseModelScale;
        const a = (u.dooUnit.scale[1] || 1) * baseModelScale;

        const unitSh = !isBldg
          ? (ov ? String(ov.ShadowTex ?? ov.shadowTex ?? "") : readSlkStr(t, "unitshadow"))
          : "";
        const bldgSh = isBldg
          ? (ov ? String(ov.ShadowTex ?? ov.shadowTex ?? "") : readSlkStr(t, "buildingshadow"))
          : "";

        if (!isDisabledShadowStr(bldgSh)) {
          emitBuildingOrDestructibleShadow(map, bldgSh, u.dooUnit.location[0], u.dooUnit.location[1], 0.48);
        } else if (!isDisabledShadowStr(unitSh)) {
          const rawW = (ov && typeof (ov.ShadowW ?? ov.shadowW) === "number" && (ov.ShadowW ?? ov.shadowW) > 0)
            ? (ov.ShadowW ?? ov.shadowW)
            : (readSlkNum(t, "shadoww") || 120);
          const rawH = (ov && typeof (ov.ShadowH ?? ov.shadowH) === "number" && (ov.ShadowH ?? ov.shadowH) > 0)
            ? (ov.ShadowH ?? ov.shadowH)
            : (readSlkNum(t, "shadowh") || 120);
          const rawX = (ov && typeof (ov.ShadowX ?? ov.shadowX) === "number")
            ? (ov.ShadowX ?? ov.shadowX)
            : readSlkNum(t, "shadowx");
          const rawY = (ov && typeof (ov.ShadowY ?? ov.shadowY) === "number")
            ? (ov.ShadowY ?? ov.shadowY)
            : readSlkNum(t, "shadowy");
          const w = rawW * n;
          const h = rawH * a;
          const sx = rawX * n;
          const sy = rawY * a;
          const cx = u.dooUnit.location[0] + 0.5 * w - sx;
          const cy = u.dooUnit.location[1] + 0.5 * h - sy;
          emitAuthenticShadowDecal(map, `ReplaceableTextures\\Shadows\\${unitSh}.blp`, cx, cy, w, h, 0.58);
        }
      }
    }

    if (Array.isArray(map.doodads)) {
      for (const d of map.doodads) {
        if (!d || !d.dooDoodad || d.dooDoodad.life === 0) continue;
        const id = d.dooDoodad.id;
        if (!id) continue;
        const ov = findClientObjectOverride(overrides, id);
        const t = d.row || getRowCaseInsensitive(map.doodadsData, id);
        if (!t && !ov) continue;
        const isDest = !!(ov ? (ov.IsDestructible ?? ov.isDestructible) : readSlkStr(t, "destructableid"));
        if (!isDest) continue;
        const sh = ov ? String(ov.ShadowTex ?? ov.shadowTex ?? "") : readSlkStr(t, "shadow");
        if (isDisabledShadowStr(sh) || sh === "1") continue;
        emitBuildingOrDestructibleShadow(map, sh, d.dooDoodad.location[0], d.dooDoodad.location[1], 0.48);
      }
    }
  }

  function snapshotEntityFootprint(map, kind, rawcode, loc) {
    if (!map || !rawcode || !loc) return null;
    const spec = map.getEntityPathingSpec(kind, rawcode);
    const grid = spec.pathTex ? requestPathTexture(map, spec.pathTex) : null;
    const pw = grid ? grid.w : (spec.isBuilding ? 4 : 0);
    const ph = grid ? grid.h : (spec.isBuilding ? 4 : 0);
    if (pw <= 0 || ph <= 0) return null;
    const ox = map.centerOffset ? map.centerOffset[0] : 0;
    const oy = map.centerOffset ? map.centerOffset[1] : 0;
    return {
      gx: Math.round(((loc[0] - ox) - pw * 16) / 32),
      gy: Math.round(((loc[1] - oy) - ph * 16) / 32),
      pw,
      ph
    };
  }

  const EXTRA_ANIM_MODIFIER_TAGS = new Set([
    "upgrade", "alternate", "swim", "work", "channel", "gold", "lumber",
    "first", "second", "third", "fourth", "fifth", "sixth", "seventh", "eighth", "ninth", "tenth"
  ]);
  const EXCLUDED_STAND_TAGS = new Set(["portrait", "birth", "death", "decay"]);

  function pickRequiredStandSequenceIndex(sequences, requiredProps) {
    if (!Array.isArray(sequences) || sequences.length === 0 || !Array.isArray(requiredProps) || requiredProps.length === 0) {
      return -1;
    }
    const reqSet = new Set(requiredProps);
    const parsed = sequences.map((seq, index) => {
      const toks = String(seq && seq.name || "")
        .toLowerCase()
        .replace(/[^a-z\s]/g, " ")
        .split(/\s+/)
        .filter(Boolean);
      return { seq, index, toks };
    });

    const isAllowed = (item) => !item.toks.some((t) => EXCLUDED_STAND_TAGS.has(t));
    const hasAllRequired = (item) => requiredProps.every((p) => item.toks.includes(p));
    const hasExtraModifiers = (item) => item.toks.some((t) => EXTRA_ANIM_MODIFIER_TAGS.has(t) && !reqSet.has(t));

    // Tier 1: "stand ..." matching all requiredAnimProps with NO unrequested tier/upgrade/form modifier tags
    let candidates = parsed.filter((x) => x.toks[0] === "stand" && isAllowed(x) && hasAllRequired(x) && !hasExtraModifiers(x));
    // Tier 2: any "stand ..." matching all requiredAnimProps
    if (candidates.length === 0) {
      candidates = parsed.filter((x) => x.toks[0] === "stand" && isAllowed(x) && hasAllRequired(x));
    }
    // Tier 3: any non-portrait/birth/death/decay sequence matching all requiredAnimProps
    if (candidates.length === 0) {
      candidates = parsed.filter((x) => isAllowed(x) && hasAllRequired(x));
    }
    if (candidates.length === 0) return -1;

    candidates.sort((a, b) => (a.seq.rarity || 0) - (b.seq.rarity || 0));
    let nonRareCount = 0;
    while (nonRareCount < candidates.length && (candidates[nonRareCount].seq.rarity || 0) === 0) {
      nonRareCount++;
    }
    for (let i = nonRareCount; i < candidates.length; i++) {
      if (10 * Math.random() > (candidates[i].seq.rarity || 0)) {
        return candidates[i].index;
      }
    }
    const pool = nonRareCount > 0 ? nonRareCount : candidates.length;
    return candidates[Math.floor(Math.random() * pool)].index;
  }

  function applyUnitAnimProps(map, unitObj) {
    if (!map || !unitObj || !unitObj.dooUnit) return;
    const rawcode = String(unitObj.dooUnit.id || "").trim();
    const overrides = (map.viewer && map.viewer._w3sObjectOverrides) || window._w3sObjectOverrides || null;
    const ov = findClientObjectOverride(overrides, rawcode);
    const ovAnim = ov && (ov.AnimProps ?? ov.animProps);

    let rawAnimStr = "";
    if (typeof ovAnim === "string" && ovAnim.trim().length > 0 && ovAnim.trim() !== "_") {
      rawAnimStr = ovAnim;
    } else {
      const row = getRowCaseInsensitive(map.unitsData, rawcode);
      const rowAnim = row && typeof row.string === "function" ? row.string("animProps") : "";
      if (rowAnim && rowAnim.trim() !== "_") {
        rawAnimStr = rowAnim;
      }
    }

    const nextProps = rawAnimStr
      ? rawAnimStr.split(",").map((s) => s.trim().toLowerCase()).filter((s) => s.length > 0 && s !== "_")
      : [];

    const prevKey = Array.isArray(unitObj.requiredAnimProps) ? unitObj.requiredAnimProps.join(",") : "";
    const nextKey = nextProps.join(",");
    if (nextKey !== prevKey) {
      unitObj.requiredAnimProps = nextProps;
      if (unitObj.instance && typeof unitObj.instance.setSequence === "function") {
        try { unitObj.instance.setSequence(-1); } catch {}
      }
    }

    if (!unitObj._w3sAnimUpdateHooked && typeof unitObj.update === "function") {
      unitObj._w3sAnimUpdateHooked = true;
      const origUnitUpdate = unitObj.update.bind(unitObj);
      unitObj.update = function () {
        if (
          this.state === 0 &&
          this.instance &&
          (this.instance.sequenceEnded || this.instance.sequence === -1) &&
          Array.isArray(this.requiredAnimProps) &&
          this.requiredAnimProps.length > 0 &&
          this.instance.model &&
          Array.isArray(this.instance.model.sequences)
        ) {
          const seqIdx = pickRequiredStandSequenceIndex(this.instance.model.sequences, this.requiredAnimProps);
          if (seqIdx >= 0) {
            this.instance.setSequence(seqIdx);
            return;
          }
        }
        return origUnitUpdate();
      };
    }
  }

  function resolveEntitySelectionScale(map, kind, rawcode, entObj) {
    if (entObj && typeof entObj.selectionScale === "number" && entObj.selectionScale > 0) {
      return entObj.selectionScale;
    }
    const overrides = (map && map.viewer && map.viewer._w3sObjectOverrides) || window._w3sObjectOverrides || null;
    const ov = findClientObjectOverride(overrides, rawcode);
    const ovSel = ov && (ov.SelectionScale ?? ov.selectionScale);
    if (typeof ovSel === "number" && ovSel > 0) return ovSel;
    if (kind === "unit") {
      const row = (entObj && entObj.row) || (map && getRowCaseInsensitive(map.unitsData, rawcode)) || (map && map.itemsData && getRowCaseInsensitive(map.itemsData, rawcode));
      const s = row ? (readSlkNum(row, "scale", "selSize") || 1) : 1;
      return s > 15 ? s / 72 : (s > 0.05 ? s : 1);
    } else {
      const row = (entObj && entObj.row) || (map && getRowCaseInsensitive(map.doodadsData, rawcode));
      const s = row ? (readSlkNum(row, "selcircsize", "selsize", "selSize") || 1) : 1;
      return s > 15 ? s / 72 : (s > 0.05 ? s : 1);
    }
  }

  function applyUnitVisualOverrides(map, unitObj, ov, row) {
    if (!map || !unitObj || !unitObj.dooUnit) return;
    const ovScale = ov && (ov.ModelScale ?? ov.modelScale);
    const baseScale = (typeof ovScale === "number" && ovScale > 0)
      ? ovScale
      : ((row && (readSlkNum(row, "modelScale", "scale"))) || 1);
    const ovMoveH = ov && (ov.MoveHeight ?? ov.moveHeight);
    const moveH = (typeof ovMoveH === "number" && Number.isFinite(ovMoveH))
      ? ovMoveH
      : ((row && readSlkNum(row, "moveHeight")) || 0);
    const ovSel = ov && (ov.SelectionScale ?? ov.selectionScale);
    const rawSel = (typeof ovSel === "number" && ovSel > 0)
      ? ovSel
      : ((row && (readSlkNum(row, "scale", "selSize"))) || 1);

    unitObj.baseModelScale = baseScale;
    unitObj.moveHeight = moveH;
    unitObj.selectionScale = rawSel > 15 ? rawSel / 72 : (rawSel > 0.05 ? rawSel : 1);

    const loc = unitObj.dooUnit.location;
    const z = typeof map.heightAt === "function" ? map.heightAt(loc[0], loc[1]) : (loc[2] || 0);
    if (typeof unitObj.applyTransform === "function") {
      unitObj.applyTransform(loc[0], loc[1], z, unitObj.dooUnit.angle, unitObj.dooUnit.scale[0] || 1);
    }

    if (unitObj.instance) {
      const r = (ov && typeof (ov.Red ?? ov.red) === "number")
        ? (ov.Red ?? ov.red)
        : (row && row.string("red") !== undefined && row.string("red") !== "" ? row.number("red") : (row && row.string("colorR") !== undefined && row.string("colorR") !== "" ? row.number("colorR") : 255));
      const g = (ov && typeof (ov.Green ?? ov.green) === "number")
        ? (ov.Green ?? ov.green)
        : (row && row.string("green") !== undefined && row.string("green") !== "" ? row.number("green") : (row && row.string("colorG") !== undefined && row.string("colorG") !== "" ? row.number("colorG") : 255));
      const b = (ov && typeof (ov.Blue ?? ov.blue) === "number")
        ? (ov.Blue ?? ov.blue)
        : (row && row.string("blue") !== undefined && row.string("blue") !== "" ? row.number("blue") : (row && row.string("colorB") !== undefined && row.string("colorB") !== "" ? row.number("colorB") : 255));

      if (typeof unitObj.instance.setVertexColor === "function") {
        unitObj.instance.setVertexColor([
          Math.max(0, Math.min(255, r)) / 255,
          Math.max(0, Math.min(255, g)) / 255,
          Math.max(0, Math.min(255, b)) / 255,
          1
        ]);
      }

      const allowCustomTc = ov
        ? !!(ov.CustomTeamColor ?? ov.customTeamColor)
        : (row && row.string("customTeamColor") === "1");
      const customTc = (ov && typeof (ov.TeamColor ?? ov.teamColor) === "number")
        ? (ov.TeamColor ?? ov.teamColor)
        : (row && row.string("teamColor") !== undefined ? row.number("teamColor") : -1);
      const effTc = (allowCustomTc && customTc >= 0 && customTc <= 27)
        ? customTc
        : (unitObj.dooUnit.player ?? 0);
      if (typeof unitObj.instance.setTeamColor === "function") {
        unitObj.instance.setTeamColor(effTc);
      }
    }
  }

  function applyLiveObjectOverrideToUnit(map, unitObj, overrides) {
    if (!map || !unitObj || !unitObj.dooUnit) return;
    const id = String(unitObj.dooUnit.id || "").trim();
    if (!id || id === "sloc") return;
    const ov = findClientObjectOverride(overrides, id);
    const row = unitObj.row || getRowCaseInsensitive(map.unitsData, id) || (map.itemsData && getRowCaseInsensitive(map.itemsData, id));

    let rawModel = (ov && (ov.ModelPath ?? ov.modelPath)) || (row && row.string("file")) || "";
    if (rawModel) {
      if (rawModel.toLowerCase().endsWith(".mdl")) rawModel = rawModel.slice(0, -4) + ".mdx";
      else if (!rawModel.toLowerCase().endsWith(".mdx")) rawModel += ".mdx";
      const mapEntry = map.map && map.map.get(rawModel);
      if (mapEntry) rawModel = mapEntry.name;
    }

    if (!unitObj._w3sLoadedModelPath) {
      const origModel = row && row.string("file") ? row.string("file") : "";
      let normOrig = origModel;
      if (normOrig) {
        if (normOrig.toLowerCase().endsWith(".mdl")) normOrig = normOrig.slice(0, -4) + ".mdx";
        else if (!normOrig.toLowerCase().endsWith(".mdx")) normOrig += ".mdx";
        const me = map.map && map.map.get(normOrig);
        if (me) normOrig = me.name;
      }
      unitObj._w3sLoadedModelPath = normOrig || rawModel;
    }

    if (rawModel && unitObj._w3sLoadedModelPath && rawModel.toLowerCase() !== unitObj._w3sLoadedModelPath.toLowerCase()) {
      unitObj._w3sLoadedModelPath = rawModel;
      unitObj._w3sModelSwapToken = (unitObj._w3sModelSwapToken || 0) + 1;
      const myToken = unitObj._w3sModelSwapToken;
      map.load(rawModel).then((newModel) => {
        if (!newModel || map._w3sDead || unitObj._w3sModelSwapToken !== myToken) return;
        const wasVisible = !unitObj.instance || unitObj.instance.visible !== false;
        if (unitObj.instance) {
          try { unitObj.instance.detach(); } catch {
            try { unitObj.instance.setScene(null); } catch {}
          }
        }
        const nextInst = newModel.addInstance();
        nextInst.setScene(map.worldScene);
        if (!wasVisible && typeof nextInst.hide === "function") nextInst.hide();
        unitObj.model = newModel;
        unitObj.instance = nextInst;
        applyUnitVisualOverrides(map, unitObj, ov, row);
        unitObj.requiredAnimProps = null;
        applyUnitAnimProps(map, unitObj);
        if (nextInst.sequence === -1 && newModel.sequences && newModel.sequences.length > 0) {
          const standIdx = newModel.sequences.findIndex((s) => s && /^stand\b/i.test(s.name || ""));
          nextInst.setSequence(standIdx >= 0 ? standIdx : 0);
        }
        if (typeof window._w3sPulseRender === "function") window._w3sPulseRender(30);
      }).catch(() => {});
    }

    applyUnitVisualOverrides(map, unitObj, ov, row);
    applyUnitAnimProps(map, unitObj);
    removeUnitUberSplat(map, unitObj.creationNumber);
    addUnitUberSplat(map, unitObj);
  }

  function applyDoodadVisualOverrides(map, doodadObj, ov, row) {
    if (!map || !doodadObj || !doodadObj.dooDoodad) return;
    const isDest = !!(ov ? (ov.IsDestructible ?? ov.isDestructible) : (row && readSlkStr(row, "destructableid")));
    const ovScale = ov && (ov.ModelScale ?? ov.modelScale);
    const baseScale = (typeof ovScale === "number" && ovScale > 0) ? ovScale : 1;
    const ovMoveH = ov && (ov.MoveHeight ?? ov.moveHeight);
    const flyH = (typeof ovMoveH === "number" && Number.isFinite(ovMoveH))
      ? ovMoveH
      : ((row && readSlkNum(row, "flyH")) || 0);
    const ovSel = ov && (ov.SelectionScale ?? ov.selectionScale);
    const rawSel = (typeof ovSel === "number" && ovSel > 0)
      ? ovSel
      : ((row && readSlkNum(row, "selcircsize", "selsize", "selSize")) || 1);
    doodadObj.selectionScale = rawSel > 15 ? rawSel / 72 : (rawSel > 0.05 ? rawSel : 1);

    const loc = doodadObj.dooDoodad.location;
    const sx = (doodadObj.dooDoodad.scale[0] || 1) * baseScale;
    const sy = (doodadObj.dooDoodad.scale[1] || 1) * baseScale;
    const sz = (doodadObj.dooDoodad.scale[2] || 1) * baseScale;
    if (doodadObj.instance) {
      const halfA = (doodadObj.dooDoodad.angle || 0) * 0.5;
      if (typeof doodadObj.instance.setLocation === "function") {
        doodadObj.instance.setLocation([loc[0], loc[1], (loc[2] || 0) + flyH]);
      }
      if (typeof doodadObj.instance.setRotation === "function") {
        doodadObj.instance.setRotation([0, 0, Math.sin(halfA), Math.cos(halfA)]);
      }
      if (typeof doodadObj.instance.setScale === "function") {
        doodadObj.instance.setScale([sx, sy, sz]);
      }

      let r = 255, g = 255, b = 255;
      if (ov && typeof (ov.Red ?? ov.red) === "number") {
        r = ov.Red ?? ov.red;
        g = typeof (ov.Green ?? ov.green) === "number" ? (ov.Green ?? ov.green) : 255;
        b = typeof (ov.Blue ?? ov.blue) === "number" ? (ov.Blue ?? ov.blue) : 255;
      } else if (row) {
        if (isDest) {
          r = row.string("colorr") !== undefined && row.string("colorr") !== "" ? row.number("colorr") : 255;
          g = row.string("colorg") !== undefined && row.string("colorg") !== "" ? row.number("colorg") : 255;
          b = row.string("colorb") !== undefined && row.string("colorb") !== "" ? row.number("colorb") : 255;
        } else {
          const v = Math.min(Math.max(1 + (doodadObj.dooDoodad.variation | 0), 1), 10);
          const vs = v < 10 ? `0${v}` : `${v}`;
          r = row.string(`vertr${vs}`) !== undefined && row.string(`vertr${vs}`) !== "" ? row.number(`vertr${vs}`) : 255;
          g = row.string(`vertg${vs}`) !== undefined && row.string(`vertg${vs}`) !== "" ? row.number(`vertg${vs}`) : 255;
          b = row.string(`vertb${vs}`) !== undefined && row.string(`vertb${vs}`) !== "" ? row.number(`vertb${vs}`) : 255;
        }
      }
      if (typeof doodadObj.instance.setVertexColor === "function") {
        doodadObj.instance.setVertexColor([
          Math.max(0, Math.min(255, r)) / 255,
          Math.max(0, Math.min(255, g)) / 255,
          Math.max(0, Math.min(255, b)) / 255,
          1
        ]);
      }

      const texId = (ov && typeof (ov.TexId ?? ov.texId) === "number" && (ov.TexId ?? ov.texId) > 0)
        ? (ov.TexId ?? ov.texId)
        : ((row && row.number("texid")) || 0);
      const texFile = (ov && (ov.TexFile ?? ov.texFile))
        ? (ov.TexFile ?? ov.texFile)
        : ((row && row.string("texfile")) || "");
      if (texId > 0 && texFile && texFile !== "_" && doodadObj.model && Array.isArray(doodadObj.model.textures)) {
        const ext = (map.solverParams && map.solverParams.reforged) ? ".dds" : ".blp";
        const texAsset = /\.(blp|tga|dds)$/i.test(texFile) ? texFile : `${texFile}${ext}`;
        const curInst = doodadObj.instance;
        for (let ti = 0; ti < doodadObj.model.textures.length; ti++) {
          if (doodadObj.model.textures[ti].replaceableId === texId) {
            map.load(texAsset).then((loadedTex) => {
              if (loadedTex && !map._w3sDead && doodadObj.instance === curInst) {
                curInst.setTexture(ti, loadedTex);
                if (typeof window._w3sPulseRender === "function") window._w3sPulseRender(20);
              }
            }).catch(() => {});
          }
        }
      }
    }
  }

  function applyLiveObjectOverrideToDoodad(map, doodadObj, overrides) {
    if (!map || !doodadObj || !doodadObj.dooDoodad) return;
    const id = String(doodadObj.dooDoodad.id || "").trim();
    if (!id) return;
    const ov = findClientObjectOverride(overrides, id);
    const row = doodadObj.row || getRowCaseInsensitive(map.doodadsData, id);

    let baseFile = (ov && (ov.ModelPath ?? ov.modelPath)) || (row && row.string("file")) || "";
    let targetMdx = "";
    if (baseFile) {
      if (baseFile.toLowerCase().endsWith(".mdl") || baseFile.toLowerCase().endsWith(".mdx")) {
        baseFile = baseFile.slice(0, -4);
      }
      const numVar = (ov && typeof (ov.NumVariations ?? ov.numVariations) === "number" && (ov.NumVariations ?? ov.numVariations) > 0)
        ? (ov.NumVariations ?? ov.numVariations)
        : ((row && row.number("numVar")) || 1);
      const vIdx = numVar > 1 ? Math.min(Math.max(0, doodadObj.dooDoodad.variation | 0), numVar - 1) : -1;
      const candVar = vIdx >= 0 ? `${baseFile}${vIdx}.mdx` : `${baseFile}.mdx`;
      const candBase = `${baseFile}.mdx`;
      const mapEntry = map.map && (map.map.get(candVar) || map.map.get(candBase));
      targetMdx = mapEntry ? mapEntry.name : candVar;
    }

    if (!doodadObj._w3sLoadedModelPath && targetMdx) {
      let origFile = row && row.string("file") ? row.string("file") : "";
      if (origFile) {
        if (origFile.toLowerCase().endsWith(".mdl") || origFile.toLowerCase().endsWith(".mdx")) origFile = origFile.slice(0, -4);
        const origNv = (row && row.number("numVar")) || 1;
        const origV = origNv > 1 ? Math.min(Math.max(0, doodadObj.dooDoodad.variation | 0), origNv - 1) : -1;
        const origVar = origV >= 0 ? `${origFile}${origV}.mdx` : `${origFile}.mdx`;
        const origBase = `${origFile}.mdx`;
        const me = map.map && (map.map.get(origVar) || map.map.get(origBase));
        doodadObj._w3sLoadedModelPath = me ? me.name : origVar;
      } else {
        doodadObj._w3sLoadedModelPath = targetMdx;
      }
    }

    if (targetMdx && doodadObj._w3sLoadedModelPath && targetMdx.toLowerCase() !== doodadObj._w3sLoadedModelPath.toLowerCase()) {
      doodadObj._w3sLoadedModelPath = targetMdx;
      doodadObj._w3sModelSwapToken = (doodadObj._w3sModelSwapToken || 0) + 1;
      const myToken = doodadObj._w3sModelSwapToken;
      map.load(targetMdx).then((newModel) => {
        if (!newModel || map._w3sDead || doodadObj._w3sModelSwapToken !== myToken) return;
        const wasVisible = !doodadObj.instance || doodadObj.instance.visible !== false;
        if (doodadObj.instance) {
          try { doodadObj.instance.detach(); } catch {
            try { doodadObj.instance.setScene(null); } catch {}
          }
        }
        const nextInst = newModel.addInstance();
        nextInst.setScene(map.worldScene);
        if (!wasVisible && typeof nextInst.hide === "function") nextInst.hide();
        doodadObj.model = newModel;
        doodadObj.instance = nextInst;
        if (typeof doodadObj.setLifeState === "function") {
          doodadObj.setLifeState(doodadObj.dooDoodad.life);
        } else if (newModel.sequences && newModel.sequences.length > 0) {
          const standIdx = newModel.sequences.findIndex((s) => s && /^stand\b/i.test(s.name || ""));
          nextInst.setSequence(standIdx >= 0 ? standIdx : 0);
        }
        applyDoodadVisualOverrides(map, doodadObj, ov, row);
        if (typeof window._w3sPulseRender === "function") window._w3sPulseRender(30);
      }).catch(() => {});
    }

    applyDoodadVisualOverrides(map, doodadObj, ov, row);
  }

  proto.applyLiveObjectOverrides = function (overrides) {
    this._w3sLastAnimOverridesRef = overrides;
    if (Array.isArray(this.units)) {
      for (const u of this.units) {
        applyLiveObjectOverrideToUnit(this, u, overrides);
      }
    }
    if (Array.isArray(this.doodads)) {
      for (const d of this.doodads) {
        applyLiveObjectOverrideToDoodad(this, d, overrides);
      }
    }
    rebuildDynamicUnitShadowDecals(this);
    if (this._w3sPathing && this._w3sPathing.width > 0 && this._w3sPathing.height > 0) {
      this.syncLiveWpmBox({ gx: 0, gy: 0, pw: this._w3sPathing.width, ph: this._w3sPathing.height }, null);
    }
    if (this._w3sPlacementGhost) {
      this._w3sPlacementGhost.key = "";
    }
    if (typeof window._w3sPulseRender === "function") {
      window._w3sPulseRender(60);
    }
  };

  proto.getEntityTransform = function (kind, creationNumber) {
    if (kind === "unit") {
      const u = Array.isArray(this.units) ? this.units.find((e) => e && e.creationNumber === creationNumber) : null;
      if (!u || !u.dooUnit) return null;
      const n = u.dooUnit;
      return {
        kind: "unit",
        creationNumber,
        id: n.id,
        x: n.location[0],
        y: n.location[1],
        z: n.location[2],
        angle: n.angle,
        scale: n.scale[0] || 1,
        selectionScale: resolveEntitySelectionScale(this, "unit", n.id, u),
        player: n.player
      };
    } else {
      const d = Array.isArray(this.doodads) ? this.doodads.find((e) => e && e.creationNumber === creationNumber) : null;
      if (!d || !d.dooDoodad) return null;
      const n = d.dooDoodad;
      return {
        kind: "doodad",
        creationNumber,
        id: n.id,
        x: n.location[0],
        y: n.location[1],
        z: n.location[2],
        angle: n.angle,
        scale: n.scale[0] || 1,
        selectionScale: resolveEntitySelectionScale(this, "doodad", n.id, d),
        variation: n.variation,
        life: n.life
      };
    }
  };

  proto.pickEntityAtRay = function (rayStart, rayEnd, filterKind) {
    const a = rayStart[0], r = rayStart[1], i = rayStart[2];
    const s = rayEnd[0] - a, o = rayEnd[1] - r, l = rayEnd[2] - i;
    const u = s * s + o * o + l * l;
    if (u < 1e-6) return null;
    let best = null, bestT = Infinity;
    const testSphere = (cx, cy, cz, rad, payload) => {
      const m = cx - a, p = cy - r, b = cz - i;
      const g = Math.max(0, Math.min(1, (m * s + p * o + b * l) / u));
      const dx = a + s * g - cx, dy = r + o * g - cy, dz = i + l * g - cz;
      if (dx * dx + dy * dy + dz * dz <= rad * rad && g < bestT) {
        bestT = g;
        best = payload;
      }
    };
    if (!filterKind || filterKind === "unit") {
      for (const e of this.units) {
        if (!e || !e.dooUnit) continue;
        const t = e.dooUnit;
        const selScale = resolveEntitySelectionScale(this, "unit", t.id, e);
        const effScale = (t.scale[0] || 1) * Math.max(e.baseModelScale || 1, selScale * 0.85);
        const rad = Math.max(42, 72 * effScale);
        testSphere(t.location[0], t.location[1], t.location[2] + (e.moveHeight || 0) + 0.65 * rad, rad, {
          kind: "unit",
          creationNumber: e.creationNumber,
          id: t.id,
          x: t.location[0],
          y: t.location[1],
          z: t.location[2],
          angle: t.angle,
          scale: t.scale[0] || 1,
          selectionScale: selScale,
          player: t.player
        });
      }
    }
    if (!filterKind || filterKind === "doodad") {
      for (const e of this.doodads) {
        if (!e || !e.dooDoodad) continue;
        const t = e.dooDoodad;
        const selScale = resolveEntitySelectionScale(this, "doodad", t.id, e);
        const effScale = (t.scale[0] || 1) * Math.max(1, selScale * 0.85);
        const rad = Math.max(38, 70 * effScale);
        testSphere(t.location[0], t.location[1], t.location[2] + 0.7 * rad, rad, {
          kind: "doodad",
          creationNumber: e.creationNumber,
          id: t.id,
          x: t.location[0],
          y: t.location[1],
          z: t.location[2],
          angle: t.angle,
          scale: t.scale[0] || 1,
          selectionScale: selScale,
          variation: t.variation,
          life: t.life
        });
      }
    }
    return best;
  };

  const origLoadDoodads = proto.loadDoodadsAndDestructibles;
  proto.loadDoodadsAndDestructibles = function () {
    if (!this._w3sDoodadsHooked && Array.isArray(this.doodads)) {
      this._w3sDoodadsHooked = true;
      const self = this;
      const origPushD = this.doodads.push.bind(this.doodads);
      this.doodads.push = function (...items) {
        const curOverrides = (self.viewer && self.viewer._w3sObjectOverrides) || window._w3sObjectOverrides || null;
        for (const item of items) {
          applyLiveObjectOverrideToDoodad(self, item, curOverrides);
        }
        const res = origPushD(...items);
        scheduleRebuildShadowDecals(self);
        return res;
      };
    }
    const r = origLoadDoodads.apply(this, arguments);
    scheduleRebuildShadowDecals(this);
    return r;
  };

  const origLoadUnits = proto.loadUnitsAndItems;
  proto.loadUnitsAndItems = function () {
    if (!this._w3sUnitsHooked && Array.isArray(this.units)) {
      this._w3sUnitsHooked = true;
      const self = this;
      const origPush = this.units.push.bind(this.units);
      this.units.push = function (...items) {
        const curOverrides = (self.viewer && self.viewer._w3sObjectOverrides) || window._w3sObjectOverrides || null;
        for (const item of items) {
          applyLiveObjectOverrideToUnit(self, item, curOverrides);
        }
        const res = origPush(...items);
        scheduleRebuildShadowDecals(self);
        return res;
      };
    }
    const r = origLoadUnits.apply(this, arguments);
    scheduleRebuildShadowDecals(this);
    return r;
  };

  // Wrap live unit & doodad mutations so UberSplats, Shadows, and Pathing update live (including Undo/Redo!)
  const origAddLiveUnit = proto.addLiveUnit;
  proto.addLiveUnit = function (spec) {
    const res = origAddLiveUnit ? origAddLiveUnit.apply(this, arguments) : undefined;
    if (spec) {
      const loc = [spec.x, spec.y, spec.z || 0];
      rebuildDynamicUnitShadowDecals(this);
      const box = snapshotEntityFootprint(this, "unit", spec.id, loc);
      if (box) this.syncLiveWpmBox(box, null);
    }
    return res;
  };

  const origUpdateLiveUnit = proto.updateLiveUnit;
  proto.updateLiveUnit = function (creationNumber, opts) {
    const existing = Array.isArray(this.units) ? this.units.find((u) => u.creationNumber === creationNumber) : null;
    const oldDoo = existing && existing.dooUnit ? {
      id: existing.dooUnit.id,
      x: existing.dooUnit.location[0],
      y: existing.dooUnit.location[1],
      scale: existing.dooUnit.scale[0] || 1
    } : null;

    const res = origUpdateLiveUnit ? origUpdateLiveUnit.apply(this, arguments) : undefined;

    if (existing && existing.dooUnit) {
      const newLoc = existing.dooUnit.location;
      updateUnitUberSplatLocation(this, creationNumber, newLoc[0], newLoc[1]);
      rebuildDynamicUnitShadowDecals(this);
      const oldBox = oldDoo ? snapshotEntityFootprint(this, "unit", oldDoo.id, [oldDoo.x, oldDoo.y, 0]) : null;
      const newBox = snapshotEntityFootprint(this, "unit", existing.dooUnit.id, newLoc);
      this.syncLiveWpmBox(oldBox, newBox);
    }
    return res;
  };

  const origRemoveLiveUnit = proto.removeLiveUnit;
  proto.removeLiveUnit = function (creationNumber) {
    const existing = Array.isArray(this.units) ? this.units.find((u) => u.creationNumber === creationNumber) : null;
    const oldDoo = existing && existing.dooUnit ? {
      id: existing.dooUnit.id,
      x: existing.dooUnit.location[0],
      y: existing.dooUnit.location[1],
      scale: existing.dooUnit.scale[0] || 1
    } : null;

    const res = origRemoveLiveUnit ? origRemoveLiveUnit.apply(this, arguments) : undefined;

    removeUnitUberSplat(this, creationNumber);
    if (oldDoo) {
      rebuildDynamicUnitShadowDecals(this);
      const oldBox = snapshotEntityFootprint(this, "unit", oldDoo.id, [oldDoo.x, oldDoo.y, 0]);
      this.syncLiveWpmBox(oldBox, null);
    }
    return res;
  };

  const origAddLiveDoodad = proto.addLiveDoodad;
  proto.addLiveDoodad = function (spec) {
    const res = origAddLiveDoodad ? origAddLiveDoodad.apply(this, arguments) : undefined;
    if (spec) {
      const loc = [spec.x, spec.y, spec.z || 0];
      rebuildDynamicUnitShadowDecals(this);
      const box = snapshotEntityFootprint(this, "doodad", spec.id, loc);
      if (box) this.syncLiveWpmBox(box, null);
    }
    return res;
  };

  const origUpdateLiveDoodad = proto.updateLiveDoodad;
  proto.updateLiveDoodad = function (creationNumber, opts) {
    const existing = Array.isArray(this.doodads) ? this.doodads.find((d) => d.creationNumber === creationNumber) : null;
    const oldDoo = existing && existing.dooDoodad ? {
      id: existing.dooDoodad.id,
      x: existing.dooDoodad.location[0],
      y: existing.dooDoodad.location[1],
      z: existing.dooDoodad.location[2] || 0,
      angle: existing.dooDoodad.angle || 0,
      scale: existing.dooDoodad.scale[0] || 1,
      life: existing.dooDoodad.life,
      variation: existing.dooDoodad.variation || 0
    } : null;

    // Live variation swap: War3Map's base updateLiveDoodad does not swap MDX files when variation changes
    if (existing && oldDoo && opts && typeof opts.variation === "number" && opts.variation !== oldDoo.variation) {
      const nextSpec = {
        id: oldDoo.id,
        creationNumber,
        x: typeof opts.x === "number" ? opts.x : oldDoo.x,
        y: typeof opts.y === "number" ? opts.y : oldDoo.y,
        z: typeof opts.z === "number" ? opts.z : oldDoo.z,
        angle: typeof opts.angle === "number" ? opts.angle : oldDoo.angle,
        scale: typeof opts.scale === "number" ? opts.scale : oldDoo.scale,
        life: typeof opts.life === "number" ? opts.life : oldDoo.life,
        variation: Math.max(0, opts.variation | 0),
        modelPath: opts.modelPath || ""
      };
      this.removeLiveDoodad(creationNumber);
      this.addLiveDoodad(nextSpec);
      return;
    }

    const res = origUpdateLiveDoodad ? origUpdateLiveDoodad.apply(this, arguments) : undefined;

    if (existing && existing.dooDoodad) {
      const newLoc = existing.dooDoodad.location;
      rebuildDynamicUnitShadowDecals(this);
      const oldBox = oldDoo ? snapshotEntityFootprint(this, "doodad", oldDoo.id, [oldDoo.x, oldDoo.y, 0]) : null;
      const newBox = snapshotEntityFootprint(this, "doodad", existing.dooDoodad.id, newLoc);
      this.syncLiveWpmBox(oldBox, newBox);
    }
    return res;
  };

  // =========================================================================
  // Live 3D Placement Ghost Preview (MDX translucent preview + variation helper)
  // =========================================================================
  proto.getDoodadVariationCount = function (rawcode) {
    try {
      const row = getRowCaseInsensitive(this.doodadsData, rawcode);
      const nv = row ? (row.number("numVar") | 0) : 1;
      return Math.max(1, nv);
    } catch {
      return 1;
    }
  };

  proto.clearPlacementGhost = function () {
    const g = this._w3sPlacementGhost;
    if (g) {
      g.token++;
      if (g.instance) {
        try { g.instance.detach(); } catch {}
        g.instance = null;
      }
      g.key = "";
    }
  };

  proto.updatePlacementGhost = function (spec, x, y, z, angle, scale, isValid, ignorePathing) {
    if (!spec || !spec.rawcode || !this.worldScene) {
      this.clearPlacementGhost();
      return;
    }

    if (!this._w3sPlacementGhost) {
      this._w3sPlacementGhost = { key: "", instance: null, token: 0, baseScale: 1, moveHeight: 0 };
    }
    const g = this._w3sPlacementGhost;
    const isDoodad = spec.kind === "doodad";
    const variation = isDoodad ? Math.max(0, (spec.variation || 0) | 0) : 0;
    const player = isDoodad ? 0 : (typeof spec.player === "number" ? spec.player : 0);
    const key = `${spec.kind}|${spec.rawcode}|${variation}`;

    const applyGhostTransform = (inst) => {
      if (!inst) return;
      const effScale = Math.max(0.05, (scale || 1) * (g.baseScale || 1));
      const halfA = (typeof angle === "number" ? angle : (270 * Math.PI) / 180) * 0.5;
      try {
        inst.setLocation([x, y, (typeof z === "number" ? z : 0) + (g.moveHeight || 0)]);
        inst.setRotation([0, 0, Math.sin(halfA), Math.cos(halfA)]);
        inst.setScale([effScale, effScale, effScale]);
        if (!isDoodad && typeof inst.setTeamColor === "function") {
          inst.setTeamColor(player);
        }
        const ok = isValid !== false || !!ignorePathing;
        if (typeof inst.setVertexColor === "function") {
          inst.setVertexColor(ok ? [0.55, 1.0, 0.78, 0.62] : [1.0, 0.25, 0.25, 0.68]);
        }
        if (typeof inst.show === "function") inst.show();
      } catch {}
    };

    if (g.key === key && g.instance) {
      applyGhostTransform(g.instance);
      return;
    }

    // Need to load a new ghost MDX
    g.token++;
    const myToken = g.token;
    g.key = key;
    if (g.instance) {
      try { g.instance.detach(); } catch {}
      g.instance = null;
    }

    let modelPath = spec.modelPath || "";
    let baseScale = 1;
    let moveHeight = 0;
    let animProps = [];
    const overrides = (this.viewer && this.viewer._w3sObjectOverrides) || window._w3sObjectOverrides || null;
    const ov = findClientObjectOverride(overrides, spec.rawcode);

    if (isDoodad) {
      const row = getRowCaseInsensitive(this.doodadsData, spec.rawcode);
      if (ov && (ov.ModelPath ?? ov.modelPath)) modelPath = ov.ModelPath ?? ov.modelPath;
      if (!modelPath && row) modelPath = row.string("file") || "";
      if (ov && typeof (ov.ModelScale ?? ov.modelScale) === "number" && (ov.ModelScale ?? ov.modelScale) > 0) {
        baseScale = ov.ModelScale ?? ov.modelScale;
      }
      if (ov && typeof (ov.MoveHeight ?? ov.moveHeight) === "number") {
        moveHeight = ov.MoveHeight ?? ov.moveHeight;
      }
      if (modelPath) {
        if (modelPath.toLowerCase().endsWith(".mdl") || modelPath.toLowerCase().endsWith(".mdx")) {
          modelPath = modelPath.slice(0, -4);
        }
        const numVar = (ov && typeof (ov.NumVariations ?? ov.numVariations) === "number" && (ov.NumVariations ?? ov.numVariations) > 0)
          ? (ov.NumVariations ?? ov.numVariations)
          : ((row ? row.number("numVar") : 0) || spec.numVariations || 1);
        const baseMdx = `${modelPath}.mdx`;
        const varMdx = numVar > 1 ? `${modelPath}${Math.min(variation, numVar - 1)}.mdx` : baseMdx;
        const mapEntry = (this.map && (this.map.get(varMdx) || this.map.get(baseMdx))) || null;
        modelPath = mapEntry ? mapEntry.name : varMdx;
      }
    } else if (spec.rawcode === "sloc") {
      modelPath = "Objects\\StartLocation\\StartLocation.mdx";
    } else {
      const row = getRowCaseInsensitive(this.unitsData, spec.rawcode) || (this.itemsData && getRowCaseInsensitive(this.itemsData, spec.rawcode));
      if (ov && (ov.ModelPath ?? ov.modelPath)) modelPath = ov.ModelPath ?? ov.modelPath;
      if (!modelPath && row) modelPath = row.string("file") || "";
      if (row) {
        const ms = row.number("modelScale") || row.number("scale");
        if (ms > 0) baseScale = ms;
        const mh = row.number("moveHeight");
        if (mh > 0) moveHeight = mh;
      }
      if (ov && typeof (ov.ModelScale ?? ov.modelScale) === "number" && (ov.ModelScale ?? ov.modelScale) > 0) {
        baseScale = ov.ModelScale ?? ov.modelScale;
      }
      if (ov && typeof (ov.MoveHeight ?? ov.moveHeight) === "number") {
        moveHeight = ov.MoveHeight ?? ov.moveHeight;
      }
      const ovAnim = (ov && (ov.AnimProps ?? ov.animProps)) || (row && typeof row.string === "function" ? row.string("animProps") : "");
      if (typeof ovAnim === "string" && ovAnim.trim() && ovAnim.trim() !== "_") {
        animProps = ovAnim.split(",").map((s) => s.trim().toLowerCase()).filter((s) => s && s !== "_");
      }
      if (modelPath) {
        if (modelPath.toLowerCase().endsWith(".mdl")) modelPath = modelPath.slice(0, -4) + ".mdx";
        else if (!modelPath.toLowerCase().endsWith(".mdx")) modelPath += ".mdx";
        const mapEntry = this.map && this.map.get(modelPath);
        if (mapEntry) modelPath = mapEntry.name;
      }
    }

    g.baseScale = baseScale;
    g.moveHeight = moveHeight;
    if (!modelPath) return;

    this.load(modelPath).then((model) => {
      if (!model || !this._w3sPlacementGhost || this._w3sPlacementGhost.token !== myToken) return;
      try {
        const inst = model.addInstance();
        inst.setScene(this.worldScene);
        if (typeof inst.setSequenceLoopMode === "function") inst.setSequenceLoopMode(2);
        if (model.sequences && model.sequences.length > 0) {
          let seqIdx = animProps.length > 0 ? pickRequiredStandSequenceIndex(model.sequences, animProps) : -1;
          if (seqIdx < 0) {
            seqIdx = model.sequences.findIndex((s) => s && /^stand\b/i.test(s.name || ""));
          }
          inst.setSequence(seqIdx >= 0 ? seqIdx : 0);
        }
        this._w3sPlacementGhost.instance = inst;
        applyGhostTransform(inst);
      } catch {}
    }).catch(() => {});
  };

  const origRemoveLiveDoodad = proto.removeLiveDoodad;
  proto.removeLiveDoodad = function (creationNumber) {
    const existing = Array.isArray(this.doodads) ? this.doodads.find((d) => d.creationNumber === creationNumber) : null;
    const oldDoo = existing && existing.dooDoodad ? {
      id: existing.dooDoodad.id,
      x: existing.dooDoodad.location[0],
      y: existing.dooDoodad.location[1],
      scale: existing.dooDoodad.scale[0] || 1,
      life: existing.dooDoodad.life
    } : null;

    const res = origRemoveLiveDoodad ? origRemoveLiveDoodad.apply(this, arguments) : undefined;

    if (oldDoo) {
      rebuildDynamicUnitShadowDecals(this);
      const oldBox = snapshotEntityFootprint(this, "doodad", oldDoo.id, [oldDoo.x, oldDoo.y, 0]);
      this.syncLiveWpmBox(oldBox, null);
    }
    return res;
  };

  proto.renderSplats = function () {
    if (!this.terrainReady || !this.heightMap || !this._w3sSplatBatches || this._w3sSplatBatches.size === 0) return;
    const shader = this.viewer.splatShader;
    if (!shader) return;

    const gl = this.viewer.gl;
    const webgl = this.viewer.webgl;
    const u = shader.uniforms;
    const a = shader.attribs;

    gl.disable(gl.CULL_FACE);
    gl.enable(gl.DEPTH_TEST);
    gl.depthMask(false);
    gl.enable(gl.BLEND);
    gl.enable(gl.POLYGON_OFFSET_FILL);
    gl.polygonOffset(-1, -1);

    webgl.useShader(shader);
    gl.uniformMatrix4fv(u.u_VP, false, this.worldScene.camera.viewProjectionMatrix);
    gl.uniform2fv(u.u_offset, this.centerOffset);
    gl.uniform2f(u.u_size, this.columns, this.rows);
    gl.uniform1i(u.u_heightMap, 0);
    gl.uniform1i(u.u_shadowMap, 1);
    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D, this.heightMap);
    gl.activeTexture(gl.TEXTURE1);
    gl.bindTexture(gl.TEXTURE_2D, this.shadowMap);

    const sl = this._w3sSceneLight;
    if (u.u_splatLightTint !== undefined) {
      if (sl) {
        gl.uniform3f(
          u.u_splatLightTint,
          Math.max(0.10, sl.ambient[0] + sl.diffuse[0] * 0.72),
          Math.max(0.10, sl.ambient[1] + sl.diffuse[1] * 0.72),
          Math.max(0.10, sl.ambient[2] + sl.diffuse[2] * 0.72)
        );
      } else {
        gl.uniform3f(u.u_splatLightTint, 1, 1, 1);
      }
    }
    setFogUniforms(gl, u, this._w3sVisuals && this._w3sVisuals.fog);

    for (const batch of this._w3sSplatBatches.values()) {
      if (batch.dirty) {
        batch.dirty = false;
        rebuildSplatBatchGeometry(batch);
        if (!batch.vb) batch.vb = gl.createBuffer();
        if (!batch.ib) batch.ib = gl.createBuffer();
        gl.bindBuffer(gl.ARRAY_BUFFER, batch.vb);
        gl.bufferData(gl.ARRAY_BUFFER, new Float32Array(batch.vertices), gl.STATIC_DRAW);
        gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, batch.ib);
        gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, new Uint16Array(batch.indices), gl.STATIC_DRAW);
      }
      if (!batch.texture || !batch.indexCount) continue;

      gl.blendFunc(gl.SRC_ALPHA, batch.blend === 1 ? gl.ONE : gl.ONE_MINUS_SRC_ALPHA);
      if (u.u_additive !== undefined) gl.uniform1f(u.u_additive, batch.blend === 1 ? 1 : 0);
      gl.uniform1i(u.u_splatTexture, 2);
      webgl.bindTexture(batch.texture, 2);

      gl.bindBuffer(gl.ARRAY_BUFFER, batch.vb);
      gl.vertexAttribPointer(a.a_position, 2, gl.FLOAT, false, 32, 0);
      gl.vertexAttribPointer(a.a_uv, 2, gl.FLOAT, false, 32, 8);
      gl.vertexAttribPointer(a.a_color, 4, gl.FLOAT, false, 32, 16);
      gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, batch.ib);
      gl.drawElements(gl.TRIANGLES, batch.indexCount, gl.UNSIGNED_SHORT, 0);
    }

    gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
    gl.disable(gl.POLYGON_OFFSET_FILL);
    gl.depthMask(true);
  };

  const origRenderShadows = proto.renderShadows;
  proto.renderShadows = function () {
    this.renderSplats();
    const gl = this.viewer.gl;
    gl.disable(gl.CULL_FACE);
    gl.enable(gl.DEPTH_TEST);
    if (this.viewer.shadowShader && this.viewer.shadowShader.uniforms) {
      this.viewer.webgl.useShader(this.viewer.shadowShader);
      setFogUniforms(gl, this.viewer.shadowShader.uniforms, this._w3sVisuals && this._w3sVisuals.fog);
    }
    origRenderShadows.apply(this, arguments);
  };

  const origDie = proto.die;
  proto.die = function () {
    this._w3sDead = true;
    if (Array.isArray(this._w3sShoreInstances)) {
      for (const inst of this._w3sShoreInstances) {
        try { inst.setScene(null); } catch {}
      }
      this._w3sShoreInstances.length = 0;
    }
    if (this._w3sSplatBatches instanceof Map) {
      const gl = this.viewer && this.viewer.gl;
      for (const batch of this._w3sSplatBatches.values()) {
        if (gl) {
          if (batch.vb) gl.deleteBuffer(batch.vb);
          if (batch.ib) gl.deleteBuffer(batch.ib);
        }
      }
      this._w3sSplatBatches.clear();
    }
    if (this._w3sUnitSplatBatchMap instanceof Map) {
      this._w3sUnitSplatBatchMap.clear();
    }
    return origDie.apply(this, arguments);
  };

  const origReloadW3eTerrain = proto.reloadW3eTerrain;
  proto.reloadW3eTerrain = async function (buffer) {
    try {
      const bytes = buffer instanceof ArrayBuffer
        ? new Uint8Array(buffer)
        : (buffer && buffer.buffer ? new Uint8Array(buffer.buffer, buffer.byteOffset, buffer.byteLength) : null);
      if (bytes && bytes.length >= 24 && bytes[0] === 0x57 && bytes[1] === 0x33 && bytes[2] === 0x45 && bytes[3] === 0x21) {
        const dv = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
        const tileset = String.fromCharCode(bytes[8]);
        let p = 13;
        const nGround = dv.getInt32(p, true);
        p += 4;
        const groundIds = [];
        for (let i = 0; i < nGround && p + 4 <= bytes.length; i++, p += 4) {
          groundIds.push(String.fromCharCode(bytes[p], bytes[p + 1], bytes[p + 2], bytes[p + 3]));
        }
        const nCliff = p + 4 <= bytes.length ? dv.getInt32(p, true) : 0;
        p += 4;
        const cliffIds = [];
        for (let i = 0; i < nCliff && p + 4 <= bytes.length; i++, p += 4) {
          cliffIds.push(String.fromCharCode(bytes[p], bytes[p + 1], bytes[p + 2], bytes[p + 3]));
        }

        const curGround = (this.tilesets || []).map((r) => (r && r.string ? r.string("tileID") : "")).join(",");
        const curCliff = (this.cliffTilesets || []).map((r) => (r && r.string ? r.string("cliffID") : "")).join(",");
        if (curGround !== groundIds.join(",") || curCliff !== cliffIds.join(",")) {
          const ext = (this.solverParams && this.solverParams.reforged) ? ".dds" : ".blp";
          const nViewer = this.viewer;
          const nextGroundRows = [];
          const nextGroundLoads = [];
          for (const gid of groundIds) {
            const row = nViewer.terrainData.getRow(gid);
            if (row) {
              nextGroundRows.push(row);
              nextGroundLoads.push(this.load(`${row.string("dir")}\\${row.string("file")}${ext}`));
            }
          }
          const blightMap = {
            A: "Ashen", B: "Barrens", C: "Felwood", D: "Cave", F: "Lordf", G: "Dungeon",
            I: "Ice", J: "DRuins", K: "Citadel", L: "Lords", N: "North", O: "Outland",
            Q: "VillageFall", V: "Village", W: "Lordw", X: "Village", Y: "Village", Z: "Ruins"
          };
          const blightIdx = nextGroundLoads.length;
          nextGroundLoads.push(this.load(`TerrainArt\\Blight\\${blightMap[tileset] || "Lords"}_Blight${ext}`));
          const nextCliffRows = [];
          const nextCliffLoads = [];
          for (const cid of cliffIds) {
            const row = nViewer.cliffTypesData.getRow(cid);
            if (row) {
              nextCliffRows.push(row);
              nextCliffLoads.push(this.load(`${row.string("texDir")}\\${row.string("texFile")}${ext}`));
            }
          }
          const [gTex, cTex] = await Promise.all([Promise.all(nextGroundLoads), Promise.all(nextCliffLoads)]);
          this.tilesets = nextGroundRows;
          this.blightTextureIndex = blightIdx;
          this.tilesetTextures = gTex;
          this.cliffTilesets = nextCliffRows;
          this.cliffTextures = cTex;
        }
      }
    } catch (err) {
      console.warn("[W3Studio Fixes] Tileset live reload warning:", err);
    }
    return origReloadW3eTerrain.apply(this, arguments);
  };

  const origUpdate = proto.update;
  proto.update = function () {
    const curOverrides = (this.viewer && this.viewer._w3sObjectOverrides) || window._w3sObjectOverrides || null;
    if (this._w3sLastAnimOverridesRef !== curOverrides) {
      this.applyLiveObjectOverrides(curOverrides);
    }
    origUpdate.apply(this, arguments);
    if (this.anyReady && this._waterUvOffset && this._waterScrollRate) {
      this._waterUvOffset[0] = (this._waterUvOffset[0] + this._waterScrollRate[0] * (1 / 60)) % 1.0;
      this._waterUvOffset[1] = (this._waterUvOffset[1] + this._waterScrollRate[1] * (1 / 60)) % 1.0;
    }
  };

  // 4f. Block viewer.min.js's internal un-anchored/simulated addShadowDecal calls;
  // only allow authentic WC3 shadow decals emitted by rebuildDynamicUnitShadowDecals.
  const origAddShadowDecal = proto.addShadowDecal;
  proto.addShadowDecal = function (texPath, x, y, w, h, alpha) {
    if (!this._w3sAllowShadowDecal) return;
    const cleaned = normalizeAssetPath(texPath);
    if (!cleaned) return;
    if (/(?:^|[\\/])(?:none|_|0|1)\.blp$/i.test(cleaned)) return;
    const clampedW = Math.min(w, 768);
    const clampedH = Math.min(h, 768);
    return origAddShadowDecal.call(this, cleaned, x, y, clampedW, clampedH, alpha);
  };

  console.info("[W3Studio Fixes] Warcraft III 1.27b faithful viewport patches installed.");
})();

