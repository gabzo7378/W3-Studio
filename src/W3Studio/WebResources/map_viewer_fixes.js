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

  // Authentic WC3 1.27b animation clock fix:
  // viewer.min.js's War3MapViewer.prototype.update() drops the dtMs argument and calls super.update()
  // with its default 1000/60ms, causing animations to run 2x-4x too fast on 120/144/165/240Hz monitors.
  // Forward the real elapsed dtMs to ModelViewer.prototype.update so 1000 MDX ticks == 1 real second.
  const BaseModelViewer = MV.viewer.ModelViewer;
  if (BaseModelViewer && BaseModelViewer.prototype && typeof BaseModelViewer.prototype.update === "function") {
    War3MapViewer.prototype.update = function (dtMs) {
      if (!this.map) return;
      const safeDtMs = (typeof dtMs === "number" && Number.isFinite(dtMs) && dtMs > 0)
        ? Math.min(100, dtMs)
        : (1000 / 60);
      BaseModelViewer.prototype.update.call(this, safeDtMs);
      this.map.update(safeDtMs);
    };
  }

  const GL_PREC =
    "\n#ifdef GL_FRAGMENT_PRECISION_HIGH\nprecision highp float;\n#else\nprecision mediump float;\n#endif\n";

  // =========================================================================
  // Block F1: Authentic WC3 1.27b MDX Unit DNC Lighting + Z-Fog Shader Hook
  // Upgrades viewer.min.js MDX SD shaders at compile time (zero simulation) so
  // units/buildings/doodads receive [UnitLights] DNC*Unit.mdx + war3map.w3i fog,
  // honoring Unfogged (flag 32) and Additive/AddAlpha (filterMode 3/4) layers.
  // =========================================================================
  function patchMdxSdShaderSource(source) {
    if (typeof source !== "string" || source.indexOf("/*W3S_F1_MDX*/") >= 0) {
      return source;
    }

    // 1. MDX SD Vertex Shader (VertexGroups / ExtendedVertexGroups / Skin)
    if (
      source.indexOf("v_lightDir = normalize(u_lightPos - position);") >= 0 &&
      source.indexOf("gl_Position = u_VP * vec4(position, 1.0);") >= 0
    ) {
      let out = source.replace(
        "varying vec3 v_lightDir;",
        "varying vec3 v_lightDir;\nvarying float v_fogDepth; /*W3S_F1_MDX*/"
      );
      out = out.replace(
        "gl_Position = u_VP * vec4(position, 1.0);",
        "gl_Position = u_VP * vec4(position, 1.0);\n  v_fogDepth = gl_Position.w;"
      );
      return out;
    }

    // 2. MDX SD Fragment Shader (lambert)
    if (
      source.indexOf("void lambert()") >= 0 &&
      source.indexOf("uniform bool u_unshaded;") >= 0
    ) {
      const mdxF1Uniforms = `uniform bool u_unshaded;
/*W3S_F1_MDX*/
uniform float u_w3sHasUnitLight;
uniform vec3 u_w3sUnitLightDir;
uniform vec3 u_w3sUnitLightDiffuse;
uniform vec3 u_w3sUnitLightAmbient;
uniform float u_unfogged;
varying float v_fogDepth;
uniform vec4 u_fogColor;
uniform vec3 u_fogRange;
uniform float u_fogStyle;

vec3 applyW3MdxFog(vec3 rgb) {
  if (u_fogColor.a < 0.5 || u_unfogged > 0.5) return rgb;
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
}`;

      const lambertRe = /void\s+lambert\s*\(\s*\)\s*\{[\s\S]*?gl_FragColor\s*=\s*color;\s*\}/;
      if (lambertRe.test(source)) {
        let out = source.replace("uniform bool u_unshaded;", mdxF1Uniforms);
        out = out.replace(
          lambertRe,
          `void lambert() {
  vec4 color = getDiffuseColor();

  if (!u_unshaded) {
    if (u_w3sHasUnitLight > 0.5) {
      float ndl = max(dot(normalize(v_normal), normalize(u_w3sUnitLightDir)), 0.0);
      vec3 unitLit = max(u_w3sUnitLightAmbient + u_w3sUnitLightDiffuse * ndl, vec3(0.05));
      color.rgb *= unitLit;
    } else {
      float lambertFactor = clamp(dot(normalize(v_normal), normalize(v_lightDir)), 0.0, 1.0);
      lambertFactor = clamp(0.46 + 0.62 * lambertFactor, 0.36, 1.05);
      color.rgb *= lambertFactor;
    }
  }

  color.rgb = applyW3MdxFog(color.rgb);
  gl_FragColor = color;
}`
        );
        return out;
      }
    }

    return source;
  }

  if (typeof WebGLRenderingContext !== "undefined" && WebGLRenderingContext.prototype && !WebGLRenderingContext.prototype._w3sF1ShaderHooked) {
    WebGLRenderingContext.prototype._w3sF1ShaderHooked = true;
    const origShaderSource = WebGLRenderingContext.prototype.shaderSource;
    WebGLRenderingContext.prototype.shaderSource = function (shader, source) {
      return origShaderSource.call(this, shader, patchMdxSdShaderSource(source));
    };
  }
  if (typeof WebGL2RenderingContext !== "undefined" && WebGL2RenderingContext.prototype && !WebGL2RenderingContext.prototype._w3sF1ShaderHooked) {
    WebGL2RenderingContext.prototype._w3sF1ShaderHooked = true;
    const origShaderSource2 = WebGL2RenderingContext.prototype.shaderSource;
    WebGL2RenderingContext.prototype.shaderSource = function (shader, source) {
      return origShaderSource2.call(this, shader, patchMdxSdShaderSource(source));
    };
  }
  if (typeof window !== "undefined") {
    window.W3StudioPatchMdxSdShaderSource = patchMdxSdShaderSource;
  }

  function installMdxLayerBindHook(model) {
    if (!model || !Array.isArray(model.layers) || model.layers.length === 0) return;
    const layerProto = Object.getPrototypeOf(model.layers[0]);
    if (!layerProto || layerProto._w3sF1BindHooked || typeof layerProto.bind !== "function") return;
    layerProto._w3sF1BindHooked = true;
    const origLayerBind = layerProto.bind;
    layerProto.bind = function (shader) {
      origLayerBind.call(this, shader);
      const u = shader && shader.uniforms;
      if (!u || u.u_w3sHasUnitLight === undefined) return;
      const viewer = this.model && this.model.viewer;
      const gl = viewer && viewer.gl;
      if (!gl) return;
      const map = viewer.map;
      const vo = map && map._w3sViewOpts;
      const lightingOn = !vo || vo.showLighting !== false;
      const fogOn = !vo || vo.showFog !== false;
      const ul = map && map._w3sUnitLight;
      if (!lightingOn) {
        gl.uniform1f(u.u_w3sHasUnitLight, 1);
        if (u.u_w3sUnitLightDir !== undefined) gl.uniform3f(u.u_w3sUnitLightDir, 0, 0, 1);
        if (u.u_w3sUnitLightDiffuse !== undefined) gl.uniform3f(u.u_w3sUnitLightDiffuse, 0, 0, 0);
        if (u.u_w3sUnitLightAmbient !== undefined) gl.uniform3f(u.u_w3sUnitLightAmbient, 1, 1, 1);
      } else if (ul) {
        gl.uniform1f(u.u_w3sHasUnitLight, 1);
        if (u.u_w3sUnitLightDir !== undefined) gl.uniform3fv(u.u_w3sUnitLightDir, ul.dir);
        if (u.u_w3sUnitLightDiffuse !== undefined) gl.uniform3fv(u.u_w3sUnitLightDiffuse, ul.diffuse);
        if (u.u_w3sUnitLightAmbient !== undefined) gl.uniform3fv(u.u_w3sUnitLightAmbient, ul.ambient);
      } else {
        gl.uniform1f(u.u_w3sHasUnitLight, 0);
      }
      const isSky = !!(map && map._w3sRenderingSky);
      const isUnfogged = isSky || !fogOn || !!(this.unfogged || this.filterMode === 3 || this.filterMode === 4);
      if (u.u_unfogged !== undefined) gl.uniform1f(u.u_unfogged, isUnfogged ? 1 : 0);
      const fog = isUnfogged ? null : (map && map._w3sVisuals && map._w3sVisuals.fog);
      setFogUniforms(gl, u, fog);
    };
  }

  // =========================================================================
  // 0. Helpers: War3MapViewer.w3i, DNC MDX parser, TerrainLights INI, UberSplats
  //    + Block O1: Terrain Frustum Culling & WebGL Pipeline State Mirror
  //      (adapted from OpenWar3, MIT License — github.com/elevchyt/openwar3)
  // =========================================================================

  const CULL_BLOCK_SIZE = 8;
  const CULL_CELL_SIZE = 128;
  const CULL_Z_PAD = 2 * CULL_CELL_SIZE;

  class TerrainFrustumCuller {
    constructor(columns, rows, centerOffset, corners, waterHeightOffset) {
      this.cellCols = Math.max(0, columns | 0);
      this.cellRows = Math.max(0, rows | 0);
      this.blockCols = Math.ceil(this.cellCols / CULL_BLOCK_SIZE) || 1;
      this.blockRows = Math.ceil(this.cellRows / CULL_BLOCK_SIZE) || 1;
      this.boxes = new Float32Array(this.blockCols * this.blockRows * 6);
      this.runBuf = new Int32Array(Math.max(1, this.cellRows) * 2);
      this.bandFirst = new Int32Array(this.blockRows).fill(-1);
      this.bandLast = new Int32Array(this.blockRows).fill(-1);
      this.originX = (centerOffset && centerOffset[0]) || 0;
      this.originY = (centerOffset && centerOffset[1]) || 0;
      this.waterHeightOffset = Number.isFinite(waterHeightOffset) ? waterHeightOffset : 0;
      this.runCount = 0;
      this.visibleCells = 0;
      this.enabled = true;
      this.holdRuns = false;
      this._dirtyRuns = true;
      this._lastVp = new Float32Array(16);
      this._hasLastVp = false;
      this._cornersRef = corners || null;

      if (corners && this.cellCols > 0 && this.cellRows > 0) {
        this.rebuildAllBoxes(corners, this.waterHeightOffset);
      }
    }

    get totalCells() {
      return this.cellCols * this.cellRows;
    }

    _computeBlockBox(bx, by, corners, waterOff) {
      const x0 = bx * CULL_BLOCK_SIZE;
      const y0 = by * CULL_BLOCK_SIZE;
      const x1 = Math.min(this.cellCols, x0 + CULL_BLOCK_SIZE);
      const y1 = Math.min(this.cellRows, y0 + CULL_BLOCK_SIZE);
      const maxCornerY = corners.length - 1;
      let minZ = Infinity;
      let maxZ = -Infinity;

      for (let y = y0; y <= y1; y++) {
        const row = corners[y <= maxCornerY ? y : maxCornerY];
        if (!row) continue;
        const maxCornerX = row.length - 1;
        for (let x = x0; x <= x1; x++) {
          const c = row[x <= maxCornerX ? x : maxCornerX];
          if (!c) continue;
          const gz = ((c.groundHeight || 0) + ((c.layerHeight !== undefined ? c.layerHeight : 2) - 2)) * CULL_CELL_SIZE;
          if (gz < minZ) minZ = gz;
          if (gz > maxZ) maxZ = gz;
          if (c.waterHeight !== undefined && Number.isFinite(c.waterHeight)) {
            const wz = (c.waterHeight + waterOff) * CULL_CELL_SIZE;
            if (wz < minZ) minZ = wz;
            if (wz > maxZ) maxZ = wz;
          }
        }
      }

      if (!Number.isFinite(minZ) || !Number.isFinite(maxZ)) {
        minZ = -512;
        maxZ = 512;
      }

      const idx = (by * this.blockCols + bx) * 6;
      this.boxes[idx] = this.originX + x0 * CULL_CELL_SIZE;
      this.boxes[idx + 1] = this.originY + y0 * CULL_CELL_SIZE;
      this.boxes[idx + 2] = minZ - CULL_Z_PAD;
      this.boxes[idx + 3] = this.originX + x1 * CULL_CELL_SIZE;
      this.boxes[idx + 4] = this.originY + y1 * CULL_CELL_SIZE;
      this.boxes[idx + 5] = maxZ + CULL_Z_PAD;
    }

    rebuildAllBoxes(corners, waterHeightOffset) {
      this._cornersRef = corners;
      if (Number.isFinite(waterHeightOffset)) this.waterHeightOffset = waterHeightOffset;
      if (!corners || corners.length === 0) return;
      for (let by = 0; by < this.blockRows; by++) {
        for (let bx = 0; bx < this.blockCols; bx++) {
          this._computeBlockBox(bx, by, corners, this.waterHeightOffset);
        }
      }
      this._dirtyRuns = true;
    }

    updateRegion(minCornerX, maxCornerX, minCornerY, maxCornerY, corners) {
      const c = corners || this._cornersRef;
      if (!c || c.length === 0) return;
      const bx0 = Math.max(0, Math.floor(Math.max(0, (minCornerX | 0) - 1) / CULL_BLOCK_SIZE));
      const bx1 = Math.min(this.blockCols - 1, Math.floor(Math.max(0, maxCornerX | 0) / CULL_BLOCK_SIZE));
      const by0 = Math.max(0, Math.floor(Math.max(0, (minCornerY | 0) - 1) / CULL_BLOCK_SIZE));
      const by1 = Math.min(this.blockRows - 1, Math.floor(Math.max(0, maxCornerY | 0) / CULL_BLOCK_SIZE));
      for (let by = by0; by <= by1; by++) {
        for (let bx = bx0; bx <= bx1; bx++) {
          this._computeBlockBox(bx, by, c, this.waterHeightOffset);
        }
      }
      this._dirtyRuns = true;
    }

    _blockVisible(planes, i) {
      const b = this.boxes;
      for (let p = 0; p < 6; p++) {
        const plane = planes[p];
        if (!plane) continue;
        const a = plane[0];
        const c = plane[1];
        const d = plane[2];
        const x = a >= 0 ? b[i + 3] : b[i];
        const y = c >= 0 ? b[i + 4] : b[i + 1];
        const z = d >= 0 ? b[i + 5] : b[i + 2];
        if (a * x + c * y + d * z + plane[3] < 0) return false;
      }
      return true;
    }

    updateIfNeeded(camera) {
      if (!this.enabled || this.holdRuns || !camera || !camera.planes || camera.planes.length < 6) return;
      const vp = camera.viewProjectionMatrix;
      if (vp && vp.length >= 16 && !this._dirtyRuns && this._hasLastVp) {
        let same = true;
        for (let i = 0; i < 16; i++) {
          if (Math.abs(vp[i] - this._lastVp[i]) > 1e-6) {
            same = false;
            break;
          }
        }
        if (same) return;
      }
      this.update(camera);
      if (vp && vp.length >= 16) {
        for (let i = 0; i < 16; i++) this._lastVp[i] = vp[i];
        this._hasLastVp = true;
      }
      this._dirtyRuns = false;
    }

    update(camera) {
      if (this.holdRuns || !camera || !camera.planes) return;
      const planes = camera.planes;
      const runs = this.runBuf;
      let n = 0;
      let cells = 0;

      for (let by = 0; by < this.blockRows; by++) {
        let first = -1;
        let last = -1;
        for (let bx = 0; bx < this.blockCols; bx++) {
          if (!this._blockVisible(planes, (by * this.blockCols + bx) * 6)) continue;
          if (first < 0) first = bx;
          last = bx;
        }
        this.bandFirst[by] = first;
        this.bandLast[by] = last;
        if (first < 0) continue;

        const x0 = first * CULL_BLOCK_SIZE;
        const x1 = Math.min(this.cellCols, (last + 1) * CULL_BLOCK_SIZE);
        const count = x1 - x0;
        const yEnd = Math.min(this.cellRows, (by + 1) * CULL_BLOCK_SIZE);
        for (let y = by * CULL_BLOCK_SIZE; y < yEnd; y++) {
          runs[n++] = y * this.cellCols + x0;
          runs[n++] = count;
          cells += count;
        }
      }

      this.runCount = n;
      this.visibleCells = cells;
    }

    overlaps(minX, minY, maxX, maxY) {
      if (!this.enabled || this.holdRuns) return true;
      const span = CULL_BLOCK_SIZE * CULL_CELL_SIZE;
      const b0 = Math.max(0, Math.floor((minY - this.originY) / span));
      const b1 = Math.min(this.blockRows - 1, Math.floor((maxY - this.originY) / span));
      const c0 = Math.floor((minX - this.originX) / span);
      const c1 = Math.floor((maxX - this.originX) / span);
      for (let by = b0; by <= b1; by++) {
        const first = this.bandFirst[by];
        if (first >= 0 && c1 >= first && c0 <= this.bandLast[by]) return true;
      }
      return false;
    }

    runs() {
      return this.runBuf.subarray(0, this.enabled ? this.runCount : 0);
    }

    getStats() {
      const total = this.totalCells;
      const vis = this.enabled ? this.visibleCells : total;
      const savedPct = total > 0 ? Math.max(0, ((total - vis) / total) * 100) : 0;
      return {
        enabled: this.enabled,
        holdRuns: this.holdRuns,
        visibleCells: vis,
        totalCells: total,
        runs: this.enabled ? (this.runCount >> 1) : 1,
        savedPercent: Math.round(savedPct * 10) / 10
      };
    }
  }

  function installGlPipelineStateTracker(gl) {
    if (!gl) return null;
    if (gl._w3sPipelineTracker) return gl._w3sPipelineTracker;

    const origEnable = gl.enable.bind(gl);
    const origDisable = gl.disable.bind(gl);
    const origDepthFunc = gl.depthFunc.bind(gl);
    const origDepthMask = gl.depthMask.bind(gl);
    const origBlendFunc = gl.blendFunc.bind(gl);
    const origBlendFuncSeparate = gl.blendFuncSeparate.bind(gl);
    const origPolygonOffset = gl.polygonOffset.bind(gl);

    const state = {
      cullFace: !!gl.isEnabled(gl.CULL_FACE),
      depthTest: !!gl.isEnabled(gl.DEPTH_TEST),
      blend: !!gl.isEnabled(gl.BLEND),
      polygonOffsetFill: !!gl.isEnabled(gl.POLYGON_OFFSET_FILL),
      depthFunc: gl.getParameter(gl.DEPTH_FUNC),
      depthMask: !!gl.getParameter(gl.DEPTH_WRITEMASK),
      blendSrcRGB: gl.getParameter(gl.BLEND_SRC_RGB),
      blendDstRGB: gl.getParameter(gl.BLEND_DST_RGB),
      blendSrcAlpha: gl.getParameter(gl.BLEND_SRC_ALPHA),
      blendDstAlpha: gl.getParameter(gl.BLEND_DST_ALPHA),
      polygonOffsetFactor: gl.getParameter(gl.POLYGON_OFFSET_FACTOR),
      polygonOffsetUnits: gl.getParameter(gl.POLYGON_OFFSET_UNITS)
    };

    const tracker = {
      redundantSkipped: 0,
      save() {
        return {
          cullFace: state.cullFace,
          depthTest: state.depthTest,
          blend: state.blend,
          polygonOffsetFill: state.polygonOffsetFill,
          depthFunc: state.depthFunc,
          depthMask: state.depthMask,
          blendSrcRGB: state.blendSrcRGB,
          blendDstRGB: state.blendDstRGB,
          blendSrcAlpha: state.blendSrcAlpha,
          blendDstAlpha: state.blendDstAlpha,
          polygonOffsetFactor: state.polygonOffsetFactor,
          polygonOffsetUnits: state.polygonOffsetUnits
        };
      },
      restore(prev) {
        if (!prev) return;
        if (prev.cullFace !== state.cullFace) (prev.cullFace ? gl.enable(gl.CULL_FACE) : gl.disable(gl.CULL_FACE));
        if (prev.depthTest !== state.depthTest) (prev.depthTest ? gl.enable(gl.DEPTH_TEST) : gl.disable(gl.DEPTH_TEST));
        if (prev.blend !== state.blend) (prev.blend ? gl.enable(gl.BLEND) : gl.disable(gl.BLEND));
        if (prev.polygonOffsetFill !== state.polygonOffsetFill) {
          prev.polygonOffsetFill ? gl.enable(gl.POLYGON_OFFSET_FILL) : gl.disable(gl.POLYGON_OFFSET_FILL);
        }
        if (prev.depthFunc !== state.depthFunc) gl.depthFunc(prev.depthFunc);
        if (prev.depthMask !== state.depthMask) gl.depthMask(prev.depthMask);
        if (
          prev.blendSrcRGB !== state.blendSrcRGB ||
          prev.blendDstRGB !== state.blendDstRGB ||
          prev.blendSrcAlpha !== state.blendSrcAlpha ||
          prev.blendDstAlpha !== state.blendDstAlpha
        ) {
          gl.blendFuncSeparate(prev.blendSrcRGB, prev.blendDstRGB, prev.blendSrcAlpha, prev.blendDstAlpha);
        }
        if (
          prev.polygonOffsetFactor !== state.polygonOffsetFactor ||
          prev.polygonOffsetUnits !== state.polygonOffsetUnits
        ) {
          gl.polygonOffset(prev.polygonOffsetFactor, prev.polygonOffsetUnits);
        }
      }
    };

    gl.enable = function (cap) {
      if (cap === gl.CULL_FACE) { if (state.cullFace) { tracker.redundantSkipped++; return; } state.cullFace = true; }
      else if (cap === gl.DEPTH_TEST) { if (state.depthTest) { tracker.redundantSkipped++; return; } state.depthTest = true; }
      else if (cap === gl.BLEND) { if (state.blend) { tracker.redundantSkipped++; return; } state.blend = true; }
      else if (cap === gl.POLYGON_OFFSET_FILL) { if (state.polygonOffsetFill) { tracker.redundantSkipped++; return; } state.polygonOffsetFill = true; }
      origEnable(cap);
    };

    gl.disable = function (cap) {
      if (cap === gl.CULL_FACE) { if (!state.cullFace) { tracker.redundantSkipped++; return; } state.cullFace = false; }
      else if (cap === gl.DEPTH_TEST) { if (!state.depthTest) { tracker.redundantSkipped++; return; } state.depthTest = false; }
      else if (cap === gl.BLEND) { if (!state.blend) { tracker.redundantSkipped++; return; } state.blend = false; }
      else if (cap === gl.POLYGON_OFFSET_FILL) { if (!state.polygonOffsetFill) { tracker.redundantSkipped++; return; } state.polygonOffsetFill = false; }
      origDisable(cap);
    };

    gl.depthFunc = function (func) {
      if (state.depthFunc === func) { tracker.redundantSkipped++; return; }
      state.depthFunc = func;
      origDepthFunc(func);
    };

    gl.depthMask = function (flag) {
      const b = !!flag;
      if (state.depthMask === b) { tracker.redundantSkipped++; return; }
      state.depthMask = b;
      origDepthMask(b);
    };

    gl.blendFunc = function (sfactor, dfactor) {
      if (
        state.blendSrcRGB === sfactor && state.blendDstRGB === dfactor &&
        state.blendSrcAlpha === sfactor && state.blendDstAlpha === dfactor
      ) {
        tracker.redundantSkipped++;
        return;
      }
      state.blendSrcRGB = sfactor;
      state.blendDstRGB = dfactor;
      state.blendSrcAlpha = sfactor;
      state.blendDstAlpha = dfactor;
      origBlendFunc(sfactor, dfactor);
    };

    gl.blendFuncSeparate = function (srcRGB, dstRGB, srcAlpha, dstAlpha) {
      if (
        state.blendSrcRGB === srcRGB && state.blendDstRGB === dstRGB &&
        state.blendSrcAlpha === srcAlpha && state.blendDstAlpha === dstAlpha
      ) {
        tracker.redundantSkipped++;
        return;
      }
      state.blendSrcRGB = srcRGB;
      state.blendDstRGB = dstRGB;
      state.blendSrcAlpha = srcAlpha;
      state.blendDstAlpha = dstAlpha;
      origBlendFuncSeparate(srcRGB, dstRGB, srcAlpha, dstAlpha);
    };

    gl.polygonOffset = function (factor, units) {
      if (state.polygonOffsetFactor === factor && state.polygonOffsetUnits === units) {
        tracker.redundantSkipped++;
        return;
      }
      state.polygonOffsetFactor = factor;
      state.polygonOffsetUnits = units;
      origPolygonOffset(factor, units);
    };

    gl._w3sPipelineTracker = tracker;
    return tracker;
  }

  function initTerrainCullerForMap(map) {
    if (!map || !map.corners || !map.columns || !map.rows) return null;
    const prev = map._w3sTerrainCull;
    const culler = new TerrainFrustumCuller(
      map.columns,
      map.rows,
      map.centerOffset,
      map.corners,
      map.waterHeightOffset || 0
    );
    if (prev) {
      culler.enabled = prev.enabled;
      culler.holdRuns = prev.holdRuns;
    }
    map._w3sTerrainCull = culler;
    return culler;
  }

  if (typeof window !== "undefined") {
    window.W3StudioTerrainCuller = TerrainFrustumCuller;
    window.W3StudioInstallGlPipelineStateTracker = installGlPipelineStateTracker;
  }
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
    if (map._w3sShadowWorkBuf && map._w3sShadowWorkBuf.length === shdW * shdH * 2) {
      return map._w3sShadowWorkBuf;
    }

    let shdBuf = null;
    let hasAuthenticShd = false;
    const shdFile = map.map && map.map.get("war3map.shd");
    if (shdFile) {
      try {
        const sb = shdFile.bytes();
        if (sb && sb.length >= shdW * shdH) {
          if (isSimulatedW3sShd(map, sb, shdW, shdH)) {
            shdBuf = new Uint8Array(shdW * shdH);
          } else {
            const totalCells = shdW * shdH;
            for (let k = 0; k < totalCells; k++) {
              if (sb[k] > 0) { hasAuthenticShd = true; break; }
            }
            // Authentic WC3 1.27b: upload raw 4x4 war3map.shd (0x00/0xFF) directly and let GPU GL_LINEAR
            // hardware filter soften edges without double 5x5 blur shifting tree/cliff shadows.
            shdBuf = new Uint8Array(sb.subarray(0, totalCells));
          }
        }
      } catch {
        shdBuf = null;
      }
    }
    if (!shdBuf) {
      shdBuf = new Uint8Array(shdW * shdH);
    }
    map._w3sHasAuthenticShd = hasAuthenticShd;
    map._w3sShadowBaseBuf = new Uint8Array(shdBuf);

    // Pack LUMINANCE_ALPHA (2 bytes/subcell):
    //   [2*i + 0] = pure Boundary / mapEdge mask (0..255 -> rendered pure black 0.0 like WE 1.27b)
    //   [2*i + 1] = pure war3map.shd shadow value (0..255 -> rendered ~50% shadow darkening)
    const packed = new Uint8Array(shdW * shdH * 2);
    for (let i = 0, n = shdW * shdH; i < n; i++) {
      packed[i * 2 + 1] = shdBuf[i];
    }
    map._w3sShadowWorkBuf = packed;
    refreshBoundaryOnShadowWorkBuf(map, 0, (map.columns | 0) - 1, 0, (map.rows | 0) - 1);
    return packed;
  }

  function uploadShadowWorkBuf(map) {
    if (!map || !map.viewer || !map.viewer.gl || !map._w3sShadowWorkBuf) return;
    const gl = map.viewer.gl;
    const shdW = (map.columns | 0) * 4;
    const shdH = (map.rows | 0) * 4;
    if (shdW <= 0 || shdH <= 0) return;
    if (map._w3sShadowWorkBuf.length !== shdW * shdH * 2) return;
    if (!map.shadowMap) {
      map.shadowMap = gl.createTexture();
    }
    gl.bindTexture(gl.TEXTURE_2D, map.shadowMap);
    gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
    gl.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, false);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.LUMINANCE_ALPHA, shdW, shdH, 0, gl.LUMINANCE_ALPHA, gl.UNSIGNED_BYTE, map._w3sShadowWorkBuf);
    map.hasStaticShadowMap = true;
  }

  function refreshBoundaryOnShadowWorkBuf(map, minX, maxX, minY, maxY) {
    if (!map || !map.corners || !map.columns || !map.rows) return false;
    const cols = map.columns | 0;
    const rows = map.rows | 0;
    const shdW = cols * 4;
    const shdH = rows * 4;
    if (!map._w3sShadowWorkBuf || map._w3sShadowWorkBuf.length !== shdW * shdH * 2) {
      ensureLiveShadowWorkBuf(map);
      return true;
    }
    const packed = map._w3sShadowWorkBuf;
    const x0 = Math.max(0, Number.isFinite(minX) ? (Math.floor(minX) - 1) : 0);
    const x1 = Math.min(cols - 1, Number.isFinite(maxX) ? Math.ceil(maxX) : (cols - 1));
    const y0 = Math.max(0, Number.isFinite(minY) ? (Math.floor(minY) - 1) : 0);
    const y1 = Math.min(rows - 1, Number.isFinite(maxY) ? Math.ceil(maxY) : (rows - 1));

    for (let y = y0; y <= y1; y++) {
      const row0 = map.corners[y];
      const row1 = map.corners[y + 1];
      if (!row0 || !row1) continue;
      for (let x = x0; x <= x1; x++) {
        const c00 = row0[x], c10 = row0[x + 1], c01 = row1[x], c11 = row1[x + 1];
        const b00 = (c00 && (c00.boundary || c00.mapEdge)) ? 1 : 0;
        const b10 = (c10 && (c10.boundary || c10.mapEdge)) ? 1 : 0;
        const b01 = (c01 && (c01.boundary || c01.mapEdge)) ? 1 : 0;
        const b11 = (c11 && (c11.boundary || c11.mapEdge)) ? 1 : 0;
        for (let sy = 0; sy < 4; sy++) {
          const ty = (sy + 0.5) * 0.25;
          for (let sx = 0; sx < 4; sx++) {
            const tx = (sx + 0.5) * 0.25;
            const idx = (y * 4 + sy) * shdW + (x * 4 + sx);
            // Smooth bilinear vertex-like boundary weight matching WC3 per-corner black boundary fade
            const bBottom = b00 * (1 - tx) + b10 * tx;
            const bTop = b01 * (1 - tx) + b11 * tx;
            const bVal = bBottom * (1 - ty) + bTop * ty;
            packed[idx * 2] = Math.round(bVal * 255);
          }
        }
      }
    }
    return true;
  }

  function applyBoundaryToShadowMap(map, minX, maxX, minY, maxY) {
    try {
      if (!map || !map.viewer || !map.viewer.gl || !map.corners || !map.columns || !map.rows) return;
      const cols = map.columns | 0;
      const rows = map.rows | 0;
      if (cols <= 0 || rows <= 0) return;

      ensureLiveShadowWorkBuf(map);
      if (Number.isFinite(minX) || Number.isFinite(maxX) || Number.isFinite(minY) || Number.isFinite(maxY)) {
        refreshBoundaryOnShadowWorkBuf(map, minX, maxX, minY, maxY);
      }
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

  function setLightingUniforms(gl, u, sceneLight, lightingOn) {
    if (lightingOn === false) {
      if (u.u_hasDncLight !== undefined) gl.uniform1f(u.u_hasDncLight, 1);
      if (u.u_lightDir !== undefined) gl.uniform3f(u.u_lightDir, 0, 0, 1);
      if (u.u_lightDiffuse !== undefined) gl.uniform3f(u.u_lightDiffuse, 0, 0, 0);
      if (u.u_lightAmbient !== undefined) gl.uniform3f(u.u_lightAmbient, 1, 1, 1);
      return;
    }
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
      if (v.map && v.map._w3sUnitDncModel) {
        v.map._w3sUnitLight = evaluateDncLight(v.map._w3sUnitDncModel, hour);
      }
      if (typeof window._w3sPulseRender === "function") {
        window._w3sPulseRender(12);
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
  vec2 pixelSize = vec2(extended ? (0.5 / 512.0) : (0.5 / 256.0), 0.5 / 256.0);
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
    // Block F1: u_heightMap is LUMINANCE_ALPHA FLOAT (.a = final height with cliff/ramp layer,
    // .r = raw ground height without cliff layer). WC3 lights ground from RAW heights so cliffs/ramps
    // never cast artificial dark shading bands onto adjacent flat tiles.
    float height = texture2D(u_heightMap, (base + vec2(0.5)) / heightSize).a;

    float hL = texture2D(u_heightMap, (base + vec2(-0.5, 0.5)) / heightSize).r;
    float hR = texture2D(u_heightMap, (base + vec2(1.5, 0.5)) / heightSize).r;
    float hD = texture2D(u_heightMap, (base + vec2(0.5, -0.5)) / heightSize).r;
    float hU = texture2D(u_heightMap, (base + vec2(0.5, 1.5)) / heightSize).r;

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
uniform float u_shadowStrength;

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
  vec4 shSample = texture2D(u_shadowMap, clamp(v_mapUv, 0.0, 1.0));
  float boundaryMask = shSample.r;
  float shadow = shSample.a * u_shadowStrength;
  vec3 lit = colorRgb * lighting * mix(vec3(1.0), vec3(0.50), shadow) * (1.0 - boundaryMask);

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
  vec4 shSample = texture2D(u_shadowMap, clamp(v_mapUv, 0.0, 1.0));
  float boundaryMask = shSample.r;
  float shadow = shSample.a;
  float alpha = clamp(wColor.a * mix(0.65, 1.0, tex.a) * shoreFade, 0.0, 0.92);

  if (alpha < 0.01) {
    discard;
  }

  vec3 shaded = finalRgb * u_waterLightTint * mix(vec3(1.0), vec3(0.58, 0.62, 0.68), shadow * 0.75) * (1.0 - boundaryMask);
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

  // Block F1: Stitch natural cliff & ramp top/border normals (nz > 0.6) to raw ground normal
  // so grass-to-cliff and ramp borders share identical lighting while City cliff walls keep creases.
  vec3 outNormal = normalize(a_normal);
  if (outNormal.z > 0.6) {
    vec2 gBase = clamp(gridPos, vec2(0.0), u_mapSize);
    float ghL = texture2D(u_heightMap, (gBase + vec2(-1.0, 0.0)) * u_pixel + halfPixel).a;
    float ghR = texture2D(u_heightMap, (gBase + vec2(1.0, 0.0)) * u_pixel + halfPixel).a;
    float ghD = texture2D(u_heightMap, (gBase + vec2(0.0, -1.0)) * u_pixel + halfPixel).a;
    float ghU = texture2D(u_heightMap, (gBase + vec2(0.0, 1.0)) * u_pixel + halfPixel).a;
    vec3 gNormal = normalize(vec3(ghL - ghR, ghD - ghU, 2.0));
    outNormal = normalize(mix(outNormal, gNormal, smoothstep(0.60, 0.85, outNormal.z)));
  }

  v_normal = outNormal;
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
uniform float u_shadowStrength;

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

vec3 computeW3CliffLighting(vec3 normal) {
  vec3 n = normalize(normal);
  if (u_hasDncLight > 0.5) {
    vec3 dir = normalize(u_lightDir);
    float ndl = max(dot(n, dir), 0.0);
    float softWrap = clamp(dot(n, dir) * 0.5 + 0.5, 0.0, 1.0);
    float topLit = mix(ndl, softWrap, 0.22);
    // Authentic WC3 cliff-wall shading response: steep rock faces stay evenly shaded instead
    // of flashing harsh bright/dark seams across neighboring cliff tiles, while lips/ramps match ground.
    float wallLit = 0.16 + 0.07 * ndl;
    float lit = mix(wallLit, topLit, smoothstep(0.30, 0.75, n.z));
    return max(u_lightAmbient + u_lightDiffuse * lit, vec3(0.05));
  }
  return computeW3Lighting(n);
}

void main() {
  vec4 color = sampleCliff(v_texture, v_uv);

  vec3 lighting = computeW3CliffLighting(v_normal);
  vec4 shSample = texture2D(u_shadowMap, clamp(v_mapUv, 0.0, 1.0));
  float boundaryMask = shSample.r;
  float shadow = shSample.a * u_shadowStrength;
  vec3 lit = color.rgb * lighting * mix(vec3(1.0), vec3(0.50), shadow) * (1.0 - boundaryMask);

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
    vec4 shSample = texture2D(u_shadowMap, clamp(v_mapUv, 0.0, 1.0));
    float boundaryMask = shSample.r;
    float shadow = shSample.a;
    vec3 lit = tex.rgb * u_splatLightTint * mix(vec3(1.0), vec3(0.50), shadow) * (1.0 - boundaryMask);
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
  vec2 corner = clamp(floor(tile), vec2(0.0), u_size - vec2(1.0));
  vec2 frac = clamp(tile - corner, vec2(0.0), vec2(1.0));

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
  // Block O2 (adapted from OpenWar3 shadowOverlay.ts, MIT): soft UV border feather
  // prevents BLP shadows whose alpha reaches texture edges from clipping into hard rectangles.
  float edge = min(min(v_uv.x, 1.0 - v_uv.x), min(v_uv.y, 1.0 - v_uv.y));
  float a = clamp(mask * v_alpha * smoothstep(0.0, 0.04, edge), 0.0, 0.65);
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
        const [splatText, wedText, weatherText] = await Promise.all([
          fetchText("Splats/UberSplatData.slk"),
          fetchText("UI/WorldEditData.txt"),
          fetchText("TerrainArt/Weather.slk")
        ]);
        if (splatText && viewer.waterData && viewer.waterData.constructor) {
          const tbl = new viewer.waterData.constructor();
          tbl.load(splatText);
          viewer._w3sUberSplatData = tbl;
        }
        if (wedText) {
          viewer._w3sTerrainLights = parseIniSection(wedText, "TerrainLights");
          viewer._w3sUnitLights = parseIniSection(wedText, "UnitLights");
        }
        if (weatherText) {
          viewer._w3sWeatherDefs = parseWeatherSlkTable(weatherText, viewer.waterData && viewer.waterData.constructor);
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
    const p = origMapLoad.call(this, cleaned);
    if (p && typeof p.then === "function") {
      return p.then((res) => {
        if (res && Array.isArray(res.layers) && res.layers.length > 0) {
          installMdxLayerBindHook(res);
        }
        return res;
      });
    }
    return p;
  };

  const DEFAULT_TERRAIN_DNC_PATH = "Environment/DNC/DNCLordaeron/DNCLordaeronTerrain/DNCLordaeronTerrain.mdx";
  const DEFAULT_UNIT_DNC_PATH = "Environment/DNC/DNCLordaeron/DNCLordaeronUnit/DNCLordaeronUnit.mdx";

  async function fetchDncModel(relPath, map) {
    if (!relPath) return null;
    const mdxPath = relPath.replace(/\.mdl$/i, ".mdx").replace(/\\/g, "/");
    const resp = await fetch("https://w3studio.local/mpq/" + mdxPath);
    if (!resp.ok || (map && map._w3sDead)) return null;
    const buf = await resp.arrayBuffer();
    if (!buf || (map && map._w3sDead)) return null;
    return readLightMdx(new Uint8Array(buf));
  }

  async function loadMapDncLight(map) {
    try {
      const viewer = map.viewer;
      await ensureExtraBaseFiles(viewer);
      const env = (map._w3sVisuals && map._w3sVisuals.lightEnv) || (map.solverParams && map.solverParams.tileset || "L").toUpperCase();
      const terrainEntry = (viewer._w3sTerrainLights && viewer._w3sTerrainLights.get(env)) || DEFAULT_TERRAIN_DNC_PATH;
      const unitEntry = (viewer._w3sUnitLights && viewer._w3sUnitLights.get(env)) || DEFAULT_UNIT_DNC_PATH;
      const [terrainDnc, unitDnc] = await Promise.all([
        fetchDncModel(terrainEntry, map),
        fetchDncModel(unitEntry, map)
      ]);
      if (map._w3sDead) return;
      const hour = Number.isFinite(viewer._w3sLightingHour) ? viewer._w3sLightingHour : 12;
      if (terrainDnc) {
        map._w3sDncModel = terrainDnc;
        map._w3sSceneLight = evaluateDncLight(terrainDnc, hour);
      }
      if (unitDnc) {
        map._w3sUnitDncModel = unitDnc;
        map._w3sUnitLight = evaluateDncLight(unitDnc, hour);
      } else if (terrainDnc) {
        map._w3sUnitDncModel = terrainDnc;
        map._w3sUnitLight = evaluateDncLight(terrainDnc, hour);
      }
      if (typeof window._w3sPulseRender === "function") {
        window._w3sPulseRender(10);
      }
    } catch (err) {
      console.debug("[W3Studio Fixes] DNC lighting load skipped:", err);
    }
  }

  function parseW3rRegions(bytes) {
    const out = [];
    if (!bytes || bytes.length < 8) return out;
    try {
      const dv = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
      let p = 0;
      const version = dv.getInt32(p, true); p += 4;
      if (version !== 5) return out;
      const count = dv.getInt32(p, true); p += 4;
      if (count <= 0 || count > 20000) return out;
      const decoder = typeof TextDecoder === "function" ? new TextDecoder("utf-8", { fatal: false }) : null;
      const readCString = () => {
        const start = p;
        while (p < bytes.length && bytes[p] !== 0) p++;
        const slice = bytes.subarray(start, p);
        if (p < bytes.length) p++;
        if (decoder) return decoder.decode(slice);
        let s = "";
        for (let i = 0; i < slice.length; i++) s += String.fromCharCode(slice[i]);
        return s;
      };
      for (let i = 0; i < count; i++) {
        if (p + 16 > bytes.length) break;
        const left = dv.getFloat32(p, true); p += 4;
        const bottom = dv.getFloat32(p, true); p += 4;
        const right = dv.getFloat32(p, true); p += 4;
        const top = dv.getFloat32(p, true); p += 4;
        const name = readCString();
        if (p + 8 > bytes.length) break;
        const creationNumber = dv.getInt32(p, true); p += 4;
        const w0 = bytes[p], w1 = bytes[p + 1], w2 = bytes[p + 2], w3 = bytes[p + 3];
        p += 4;
        let weatherCode = "";
        if ((w0 | w1 | w2 | w3) !== 0 && w0 >= 32 && w0 <= 126 && w1 >= 32 && w1 <= 126 && w2 >= 32 && w2 <= 126 && w3 >= 32 && w3 <= 126) {
          weatherCode = String.fromCharCode(w0, w1, w2, w3);
        }
        const ambientSound = readCString();
        if (p + 4 > bytes.length) break;
        const colorB = bytes[p++], colorG = bytes[p++], colorR = bytes[p++];
        p++; // alpha
        out.push({
          creationNumber,
          name,
          left: Math.min(left, right),
          bottom: Math.min(bottom, top),
          right: Math.max(left, right),
          top: Math.max(bottom, top),
          weatherCode,
          ambientSound,
          colorR,
          colorG,
          colorB
        });
      }
    } catch (err) {
      console.debug("[W3Studio Fixes] war3map.w3r parse skipped:", err);
    }
    return out;
  }

  if (typeof window !== "undefined") {
    window.W3StudioParseW3rRegions = parseW3rRegions;
  }

  const origLoadMapInfo = proto.loadMapInformation;
  proto.loadMapInformation = function () {
    origLoadMapInfo.apply(this, arguments);
    const wpmFile = this.map && this.map.get("war3map.wpm");
    this._w3sPathing = wpmFile ? parseWpmPathing(wpmFile.bytes()) : null;
    const w3rFile = this.map && this.map.get("war3map.w3r");
    this._w3sW3rRegions = w3rFile ? parseW3rRegions(w3rFile.bytes()) : [];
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

    // Block O1: Build 8x8 terrain frustum culling grid & install GL state shadow mirror
    if (this.viewer && this.viewer.gl) {
      installGlPipelineStateTracker(this.viewer.gl);
    }
    initTerrainCullerForMap(this);
    // Block F1: Pack raw (cliff-free) + final heights into LUMINANCE_ALPHA FLOAT ground heightMap
    syncGroundHeightMapWithRaw(this);

    // Block O4: Build Gaussian-smoothed camera height field (sigma = 4 cells = 512 world units)
    initCameraHeightFieldForMap(this);

    // Block O2: Initialize 3D Sky Dome (auto-detected from war3map.j SetSkyModel or user override)
    try {
      initSkyDomeForMap(this);
    } catch (err) {
      console.debug("[W3Studio Fixes] Sky dome setup skipped:", err);
    }

    // Spawn classic WC3 shoreline foam emitters after terrain & water corners are ready
    try {
      refreshShorelineInstances(this);
    } catch (err) {
      console.debug("[W3Studio Fixes] Shoreline setup skipped:", err);
    }

    // Block F1: Initialize real data-driven 3D Weather.slk emitter (global w3i + per-region w3r)
    try {
      if (typeof this.syncWeatherEffects === "function") {
        this.syncWeatherEffects(this._w3sShowWeather !== false, this._w3sWeatherOverride || "", this._w3sW3rRegions || []);
      }
    } catch (err) {
      console.debug("[W3Studio Fixes] 3D weather setup skipped:", err);
    }
  };

  // =========================================================================
  // 4b2. Block O2: 3D Sky Dome (adapted from OpenWar3 src/render/sky.ts, MIT)
  // =========================================================================
  const W3_SKY_PRESETS = Object.freeze({
    auto: "auto",
    none: "",
    blizzard: "Environment\\Sky\\BlizzardSky\\BlizzardSky.mdx",
    dalaran: "Environment\\Sky\\DalaranSky\\DalaranSky.mdx",
    felwood: "Environment\\Sky\\FelwoodSky\\FelwoodSky.mdx",
    fogged: "Environment\\Sky\\FoggedSky\\FoggedSky.mdx",
    generic: "Environment\\Sky\\Sky\\SkyLight.mdx",
    sky: "Environment\\Sky\\Sky\\SkyLight.mdx",
    lordaeron_fall: "Environment\\Sky\\LordaeronFallSky\\LordaeronFallSky.mdx",
    lordaeron_summer: "Environment\\Sky\\LordaeronSummerSky\\LordaeronSummerSky.mdx",
    lordaeron_winter: "Environment\\Sky\\LordaeronWinterSky\\LordaeronWinterSky.mdx",
    lordaeron_winter_red: "Environment\\Sky\\LordaeronWinterSky\\LordaeronWinterSky.mdx",
    lordaeron_winter_green: "Environment\\Sky\\LordaeronWinterSkyGreen\\LordaeronWinterSkyGreen.mdx",
    lordaeron_winter_light_blue: "Environment\\Sky\\LordaeronWinterSkyLightBlue\\LordaeronWinterSkyLightBlue.mdx",
    lordaeron_winter_pink: "Environment\\Sky\\LordaeronWinterSkyPink\\LordaeronWinterSkyPink.mdx",
    lordaeron_winter_purple: "Environment\\Sky\\LordaeronWinterSkyPurple\\LordaeronWinterSkyPurple.mdx",
    lordaeron_winter_yellow: "Environment\\Sky\\LordaeronWinterSkyYellow\\LordaeronWinterSkyYellow.mdx",
    outland: "Environment\\Sky\\Outland_Sky\\Outland_Sky.mdx"
  });

  function normalizeSkyModelPath(raw) {
    if (raw === null || raw === undefined) return "";
    const trimmed = String(raw).trim();
    if (!trimmed) return "";
    const low = trimmed.toLowerCase();
    if (low === "none" || low === "off" || low === "null" || low === "0") return "";
    if (Object.prototype.hasOwnProperty.call(W3_SKY_PRESETS, low)) {
      return W3_SKY_PRESETS[low];
    }
    let p = trimmed.replace(/\//g, "\\").replace(/\\+/g, "\\");
    if (/\.mdl$/i.test(p)) {
      p = p.slice(0, -4) + ".mdx";
    } else if (!/\.[a-z0-9]{2,4}$/i.test(p)) {
      p += ".mdx";
    }
    return p;
  }

  function decodeMapTextBytes(bytes) {
    if (!bytes || !bytes.length) return "";
    try {
      if (typeof TextDecoder === "function") {
        return new TextDecoder("utf-8", { fatal: false }).decode(bytes);
      }
    } catch {}
    let out = "";
    const step = 8192;
    for (let i = 0; i < bytes.length; i += step) {
      out += String.fromCharCode.apply(null, bytes.subarray(i, Math.min(bytes.length, i + step)));
    }
    return out;
  }

  function detectSkyModelFromScriptText(jassText) {
    if (!jassText || typeof jassText !== "string") return "";
    const lines = jassText.split(/\r?\n/);
    for (let i = 0; i < lines.length; i++) {
      const line = lines[i].replace(/\/\/.*$/, "");
      const m = line.match(/\bSetSkyModel\s*\(\s*"([^"]+)"\s*\)/);
      if (m && m[1]) {
        const norm = normalizeSkyModelPath(m[1]);
        if (norm) return norm;
      }
    }
    return "";
  }

  function detectSkyModelFromMap(map) {
    try {
      const archive = map && map.map;
      if (!archive || typeof archive.get !== "function") return "";
      const candidates = ["war3map.j", "scripts\\war3map.j", "scripts/war3map.j"];
      for (const key of candidates) {
        const file = archive.get(key);
        if (!file) continue;
        const bytes = typeof file.bytes === "function" ? file.bytes() : null;
        if (bytes && bytes.length > 0) {
          const detected = detectSkyModelFromScriptText(decodeMapTextBytes(bytes));
          if (detected) return detected;
        }
      }
    } catch (err) {
      console.debug("[W3Studio Fixes] war3map.j SetSkyModel scan skipped:", err);
    }
    return "";
  }

  class SkyDome {
    constructor(viewer, worldScene) {
      this.viewer = viewer;
      this.worldScene = worldScene;
      this.scene = null;
      this.instance = null;
      this.modelPath = "";
      this.disposed = false;
      this._loadToken = 0;

      if (viewer && typeof viewer.addScene === "function") {
        const scene = viewer.addScene();
        if (Array.isArray(viewer.scenes)) {
          const idx = viewer.scenes.indexOf(scene);
          if (idx > 0) {
            viewer.scenes.splice(idx, 1);
            viewer.scenes.unshift(scene);
          }
        }
        scene.alpha = true;
        if (worldScene) {
          scene.camera = worldScene.camera;
          scene.viewport = worldScene.viewport;
        }
        this.scene = scene;
      }
    }

    get active() {
      return !this.disposed && this.instance !== null && this.scene !== null;
    }

    async setModel(pathOrPreset, loader) {
      const token = ++this._loadToken;
      if (this.instance) {
        try { this.instance.setScene(null); } catch {}
        this.instance = null;
      }
      const norm = normalizeSkyModelPath(pathOrPreset);
      this.modelPath = norm;
      if (!norm || this.disposed || !this.scene) return false;

      let model = null;
      try {
        if (typeof loader === "function") {
          model = await loader(norm);
        } else if (this.viewer && typeof this.viewer.load === "function") {
          model = await this.viewer.load(norm);
        }
      } catch (err) {
        console.debug("[W3Studio Fixes] Sky model load failed:", norm, err);
        return false;
      }

      if (this.disposed || token !== this._loadToken || !model || typeof model.addInstance !== "function") {
        return false;
      }

      const inst = model.addInstance();
      if (Array.isArray(model.sequences) && model.sequences.length > 0 && typeof inst.setSequence === "function") {
        let standIdx = 0;
        for (let i = 0; i < model.sequences.length; i++) {
          const seqName = String((model.sequences[i] && model.sequences[i].name) || "").toLowerCase();
          if (seqName.startsWith("stand")) {
            standIdx = i;
            break;
          }
        }
        inst.setSequence(standIdx);
      }
      if (typeof inst.setSequenceLoopMode === "function") {
        inst.setSequenceLoopMode(2);
      }
      if (this.worldScene && this.worldScene.camera && this.worldScene.camera.location && typeof inst.setLocation === "function") {
        inst.setLocation(this.worldScene.camera.location);
      }
      inst.setScene(this.scene);
      this.instance = inst;
      return true;
    }

    follow(camera) {
      if (this.disposed || !this.instance || !this.scene || !camera) return;
      this.scene.camera = camera;
      if (this.worldScene && this.worldScene.viewport) {
        this.scene.viewport = this.worldScene.viewport;
      }
      if (camera.location && typeof this.instance.setLocation === "function") {
        this.instance.setLocation(camera.location);
      }
    }

    renderBehind() {
      if (this.disposed || !this.instance || !this.scene) return false;
      if (this.worldScene && this.worldScene.camera) {
        this.follow(this.worldScene.camera);
      }
      const gl = this.viewer && this.viewer.gl;
      const map = this.viewer && this.viewer.map;
      const hadDepthTest = gl && typeof gl.isEnabled === "function" ? !!gl.isEnabled(gl.DEPTH_TEST) : true;

      if (map) map._w3sRenderingSky = true;
      try {
        if (typeof this.scene.renderOpaque === "function") this.scene.renderOpaque();
        if (typeof this.scene.renderTranslucent === "function") this.scene.renderTranslucent();
      } finally {
        if (map) map._w3sRenderingSky = false;
      }

      // Critical (OpenWar3 sky.ts): BlizzardSky disables DEPTH_TEST while SkyLight writes depth;
      // restore DEPTH_TEST and wipe DEPTH_BUFFER_BIT so world terrain & units never get occluded by the dome.
      if (gl) {
        if (hadDepthTest) gl.enable(gl.DEPTH_TEST);
        gl.depthMask(true);
        gl.clear(gl.DEPTH_BUFFER_BIT);
      }
      return true;
    }

    dispose() {
      this.disposed = true;
      this._loadToken++;
      if (this.instance) {
        try { this.instance.setScene(null); } catch {}
        this.instance = null;
      }
      if (this.scene && this.viewer && Array.isArray(this.viewer.scenes)) {
        const idx = this.viewer.scenes.indexOf(this.scene);
        if (idx >= 0) this.viewer.scenes.splice(idx, 1);
      }
      this.scene = null;
      this.modelPath = "";
    }
  }

  function initSkyDomeForMap(map) {
    if (!map || !map.viewer || !map.worldScene || map._w3sDead) return;
    if (map._w3sSkyDome) {
      map._w3sSkyDome.dispose();
    }
    const dome = new SkyDome(map.viewer, map.worldScene);
    map._w3sSkyDome = dome;
    const detected = detectSkyModelFromMap(map);
    map._w3sDetectedSkyPath = detected;
    const override = map.viewer._w3sSkyOverride;
    const target = (override !== undefined && override !== null && String(override).toLowerCase() !== "auto")
      ? override
      : detected;
    if (target) {
      dome.setModel(target, (p) => map.load(p));
    }
  }

  window.W3StudioSkyPresets = W3_SKY_PRESETS;
  window.W3StudioSkyDome = SkyDome;
  window.W3StudioNormalizeSkyModelPath = normalizeSkyModelPath;
  window.W3StudioDetectSkyModel = detectSkyModelFromScriptText;
  window.setW3SkyModel = function (pathOrPreset) {
    const viewer = window.__w3sViewer;
    const raw = (pathOrPreset === undefined || pathOrPreset === null) ? "auto" : String(pathOrPreset).trim();
    const isAuto = !raw || raw.toLowerCase() === "auto";
    if (viewer) {
      viewer._w3sSkyOverride = isAuto ? null : raw;
    }
    const map = viewer && viewer.map;
    if (map && !map._w3sDead) {
      if (!map._w3sSkyDome && map.worldScene) {
        map._w3sSkyDome = new SkyDome(viewer, map.worldScene);
      }
      if (map._w3sSkyDome) {
        const target = isAuto ? (map._w3sDetectedSkyPath || detectSkyModelFromMap(map)) : raw;
        map._w3sSkyDome.setModel(target, (p) => map.load(p));
      }
    }
    if (typeof window._w3sPulseRender === "function") {
      window._w3sPulseRender(45);
    }
  };

  // =========================================================================
  // 4b3. Block O2: Authentic Shoreline Foam (adapted from OpenWar3 src/render/shoreline.ts, MIT)
  // Fixes the legacy !under[2] bug that dropped ~50% of South/West coastlines,
  // loads all numbered Water.slk variants, randomizes wave cycles, and frustum-culls emitters.
  // =========================================================================
  const SHORE_BL = 1;
  const SHORE_BR = 2;
  const SHORE_TL = 4;
  const SHORE_TR = 8;

  const SHORE_QUARTER_TURNS = [
    [0, 0, 0, 1],
    [0, 0, Math.SQRT1_2, Math.SQRT1_2],
    [0, 0, 1, 0],
    [0, 0, Math.SQRT1_2, -Math.SQRT1_2]
  ];

  const SHORE_STRAIGHT_TURN = {
    [SHORE_BR | SHORE_TR]: 0,
    [SHORE_TL | SHORE_TR]: 1,
    [SHORE_BL | SHORE_TL]: 2,
    [SHORE_BL | SHORE_BR]: 3
  };

  const SHORE_CORNER_TURN = {
    [SHORE_TL]: 0,
    [SHORE_BL]: 1,
    [SHORE_BR]: 2,
    [SHORE_TR]: 3
  };

  function computeShorelinePlacements(corners, columns, rows, centerOffset, waterHeightOffset, effectiveLayers, visuals) {
    const placements = { straight: [], outside: [], inside: [] };
    if (!corners || corners.length < 2 || columns <= 0 || rows <= 0) return placements;
    const vis = visuals || { cliffShores: true, rollingShores: true };
    const allowCliff = vis.cliffShores !== false;
    const allowRolling = vis.rollingShores !== false;
    if (!allowCliff && !allowRolling) return placements;

    const offX = (centerOffset && centerOffset[0]) || 0;
    const offY = (centerOffset && centerOffset[1]) || 0;
    const wOff = Number.isFinite(waterHeightOffset) ? waterHeightOffset : 0;

    const cornerAt = (cxIdx, cyIdx, corner) => {
      if (!corner || !corner.water) return null;
      const effL = (effectiveLayers && effectiveLayers[cyIdx] && effectiveLayers[cyIdx][cxIdx] !== undefined)
        ? effectiveLayers[cyIdx][cxIdx]
        : corner.layerHeight;
      const groundZ = (corner.groundHeight + effL - 2) * 128;
      const waterZ = (corner.waterHeight + wOff) * 128;
      return { wet: (waterZ - groundZ) > SHORE_DEPTH, waterZ };
    };

    for (let y = 0; y < rows; y++) {
      const row0 = corners[y];
      const row1 = corners[y + 1];
      if (!row0 || !row1) continue;
      for (let x = 0; x < columns; x++) {
        const cBL = row0[x];
        const cBR = row0[x + 1];
        const cTL = row1[x];
        const cTR = row1[x + 1];
        if (!cBL || !cBR || !cTL || !cTR) continue;
        if (!cBL.water && !cBR.water && !cTL.water && !cTR.water) continue;

        const rBL = cornerAt(x, y, cBL);
        const rBR = cornerAt(x + 1, y, cBR);
        const rTL = cornerAt(x, y + 1, cTL);
        const rTR = cornerAt(x + 1, y + 1, cTR);

        let mask = 0;
        let wetCount = 0;
        let maxWaterZ = -1e9;
        if (rBL) { if (rBL.waterZ > maxWaterZ) maxWaterZ = rBL.waterZ; if (rBL.wet) { mask |= SHORE_BL; wetCount++; } }
        if (rBR) { if (rBR.waterZ > maxWaterZ) maxWaterZ = rBR.waterZ; if (rBR.wet) { mask |= SHORE_BR; wetCount++; } }
        if (rTL) { if (rTL.waterZ > maxWaterZ) maxWaterZ = rTL.waterZ; if (rTL.wet) { mask |= SHORE_TL; wetCount++; } }
        if (rTR) { if (rTR.waterZ > maxWaterZ) maxWaterZ = rTR.waterZ; if (rTR.wet) { mask |= SHORE_TR; wetCount++; } }

        if (wetCount === 0 || wetCount === 4) continue;

        const isCliff = !(cBL.layerHeight === cBR.layerHeight && cBL.layerHeight === cTL.layerHeight && cBL.layerHeight === cTR.layerHeight);
        if (isCliff ? !allowCliff : !allowRolling) continue;

        const cx = offX + (x + 0.5) * 128;
        const cy = offY + (y + 0.5) * 128;
        const pz = maxWaterZ + 0.5;

        if (wetCount === 2) {
          const turn = SHORE_STRAIGHT_TURN[mask];
          if (turn !== undefined) {
            placements.straight.push({ x: cx, y: cy, z: pz, turn, tileX: x, tileY: y });
          }
        } else if (wetCount === 3) {
          const dryBit = 15 ^ mask;
          const turn = SHORE_CORNER_TURN[dryBit];
          if (turn !== undefined) {
            placements.outside.push({ x: cx, y: cy, z: pz, turn, tileX: x, tileY: y });
          }
        } else if (wetCount === 1) {
          const turn = SHORE_CORNER_TURN[mask];
          if (turn !== undefined) {
            placements.inside.push({ x: cx, y: cy, z: pz, turn, tileX: x, tileY: y });
          }
        }
      }
    }

    return placements;
  }

  window.W3StudioComputeShorelinePlacements = computeShorelinePlacements;

  function clearShorelineInstances(map) {
    if (!map) return;
    map._w3sShoreGen = (map._w3sShoreGen || 0) + 1;
    if (map._w3sShoreRebuildTimer) {
      clearTimeout(map._w3sShoreRebuildTimer);
      map._w3sShoreRebuildTimer = 0;
    }
    if (Array.isArray(map._w3sShoreInstances)) {
      for (const inst of map._w3sShoreInstances) {
        try { inst.setScene(null); } catch {}
      }
      map._w3sShoreInstances.length = 0;
    }
    if (Array.isArray(map._w3sShoreRecords)) {
      map._w3sShoreRecords.length = 0;
    }
  }

  function refreshShorelineInstances(map) {
    if (!map || map._w3sDead || !map.viewer || !map.viewer.waterData) return;
    clearShorelineInstances(map);
    const w3eFile = map.map && map.map.get("war3map.w3e");
    const tsChar = w3eFile && w3eFile.bytes().length > 8
      ? String.fromCharCode(w3eFile.bytes()[8])
      : ((map.solverParams && map.solverParams.tileset) || "L").toUpperCase();
    spawnShorelineInstances(map, map.viewer.waterData.getRow(tsChar + "Sha"));
  }

  function scheduleShorelineRebuild(map) {
    if (!map || map._w3sDead) return;
    if (map._w3sShoreRebuildTimer) clearTimeout(map._w3sShoreRebuildTimer);
    map._w3sShoreRebuildTimer = setTimeout(() => {
      map._w3sShoreRebuildTimer = 0;
      if (!map._w3sDead) refreshShorelineInstances(map);
    }, 180);
  }

  function updateShorelineVisibility(map) {
    const records = map && map._w3sShoreRecords;
    if (!records || records.length === 0) return;
    const culler = map._w3sTerrainCull;
    const useCull = !!(culler && culler.enabled && !culler.holdRuns && map.worldScene && map.worldScene.camera);
    if (useCull) {
      culler.updateIfNeeded(map.worldScene.camera);
    }
    const canTest = useCull && culler._hasLastVp;
    let visibleCount = 0;

    for (let i = 0; i < records.length; i++) {
      const rec = records[i];
      const vis = canTest ? culler.overlaps(rec.x - 128, rec.y - 128, rec.x + 128, rec.y + 128) : true;
      if (vis !== rec.visible) {
        rec.visible = vis;
        if (vis) {
          if (typeof rec.inst.show === "function") rec.inst.show();
        } else {
          if (typeof rec.inst.hide === "function") rec.inst.hide();
        }
      }
      if (vis) {
        visibleCount++;
        if (rec.seqCount > 1 && rec.inst.sequenceEnded && typeof rec.inst.setSequence === "function") {
          rec.inst.setSequence(Math.floor(Math.random() * rec.seqCount));
        }
      }
    }
    map._w3sShoreVisibleCount = visibleCount;
  }

  async function spawnShorelineInstances(map, waterRow) {
    if (!waterRow || !map.corners || map.corners.length < 2 || map._w3sDead) return;
    const gen = (map._w3sShoreGen || 0);
    const vis = map._w3sVisuals || { cliffShores: true, rollingShores: true };
    if (!vis.cliffShores && !vis.rollingShores) return;

    const shoreDir = (waterRow.string("shoreDir") || "").replace(/[\\/]+$/, "");
    const sFile = waterRow.string("shoreSFile");
    const ocFile = waterRow.string("shoreOCFile");
    const icFile = waterRow.string("shoreICFile");
    if (!shoreDir || !sFile || !ocFile || !icFile) return;

    const placements = computeShorelinePlacements(
      map.corners,
      map.columns,
      map.rows,
      map.centerOffset,
      map.waterHeightOffset || 0,
      map.effectiveLayers,
      vis
    );
    const total = placements.straight.length + placements.outside.length + placements.inside.length;
    if (total === 0) return;

    const readVarCount = (col) => {
      const n = typeof waterRow.number === "function" ? waterRow.number(col) : 1;
      return Math.max(1, Math.min(8, Math.round(n) || 1));
    };

    const specs = [
      { key: "straight", file: sFile, variants: readVarCount("shoreSVar") },
      { key: "outside", file: ocFile, variants: readVarCount("shoreOCVar") },
      { key: "inside", file: icFile, variants: readVarCount("shoreICVar") }
    ];
    map._w3sShoreInstances = map._w3sShoreInstances || [];
    map._w3sShoreRecords = map._w3sShoreRecords || [];

    const maxCap = 1400;
    const stride = total > maxCap ? Math.ceil(total / maxCap) : 1;

    await Promise.all(specs.map(async ({ key, file, variants }) => {
      const list = placements[key];
      if (!list.length) return;
      const modelPaths = [];
      for (let v = 0; v < variants; v++) {
        modelPaths.push(`${shoreDir}\\${file}\\${file}${v}.mdx`);
      }
      const loaded = (await Promise.all(modelPaths.map((p) => map.load(p).catch(() => null)))).filter(Boolean);
      if (loaded.length === 0 || map._w3sDead || (map._w3sShoreGen || 0) !== gen) return;

      for (let i = 0; i < list.length; i += stride) {
        const item = list[i];
        const variantIdx = ((item.tileX * 73 + item.tileY * 137) & 0x7fffffff) % loaded.length;
        const model = loaded[variantIdx];
        const inst = model.addInstance();
        inst.move([item.x, item.y, item.z]);
        inst.rotateLocal(SHORE_QUARTER_TURNS[item.turn] || SHORE_QUARTER_TURNS[0]);
        const seqCount = Array.isArray(model.sequences) ? model.sequences.length : 0;
        if (seqCount > 1 && typeof inst.setSequence === "function") {
          if (typeof inst.setSequenceLoopMode === "function") inst.setSequenceLoopMode(1);
          inst.setSequence(((item.tileX * 31 + item.tileY * 17) & 0x7fffffff) % seqCount);
        } else {
          if (typeof inst.setSequenceLoopMode === "function") inst.setSequenceLoopMode(2);
          if (seqCount > 0 && typeof inst.setSequence === "function") inst.setSequence(0);
        }
        inst.setScene(map.worldScene);
        map._w3sShoreInstances.push(inst);
        map._w3sShoreRecords.push({ inst, x: item.x, y: item.y, seqCount, visible: true });
      }
    }));

    if (!map._w3sDead && (map._w3sShoreGen || 0) === gen) {
      updateShorelineVisibility(map);
    }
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

  proto.cliffUpperIndex = function (cliffIndex) {
    if (!this.cliffTilesets || this.cliffTilesets.length === 0) return 0;
    const idx = cliffIndex >= 0 && cliffIndex < this.cliffTilesets.length ? cliffIndex : 0;
    const cliffRow = this.cliffTilesets[idx] || this.cliffTilesets[0];
    if (!cliffRow) return 0;
    const upperTile = cliffRow.string("upperTile");
    if (upperTile && upperTile !== "_" && upperTile !== "0") {
      const tilesets = this.tilesets || [];
      for (let i = 0; i < tilesets.length; i++) {
        if (tilesets[i] && tilesets[i].string("tileID") === upperTile) return i;
      }
    }
    return this.cliffGroundIndex(idx);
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
              // Authentic WC3 1.27b CliffTypes.slk rule: upper rim corners use upperTile when defined
              // (e.g. Outland COrd: groundTile=Oaby for the abyss floor, upperTile=Osmb for the upper rim).
              const minLayer = Math.min(
                c[ty][tx].layerHeight,
                c[ty][tx + 1].layerHeight,
                c[ty + 1][tx].layerHeight,
                c[ty + 1][tx + 1].layerHeight
              );
              return corner.layerHeight > minLayer ? this.cliffUpperIndex(ct) : this.cliffGroundIndex(ct);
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

  // 4e. Render methods with clean WebGL state resets + Block O1 Terrain Frustum Culling
  proto._w3sDrawCulledCells = function (rebindFn) {
    const gl = this.viewer.gl;
    const ext = this.viewer.webgl.extensions.ANGLE_instanced_arrays;
    const culler = this._w3sTerrainCull;
    if (!culler || !culler.enabled) {
      ext.drawElementsInstancedANGLE(gl.TRIANGLES, 6, gl.UNSIGNED_BYTE, 0, this.rows * this.columns);
      return;
    }
    culler.updateIfNeeded(this.worldScene && this.worldScene.camera);
    const runs = culler.runs();
    if (!runs || runs.length === 0) {
      // If camera is completely outside the terrain frustum (visibleCells === 0), skip draw cleanly
      return;
    }
    for (let i = 0; i < runs.length; i += 2) {
      const count = runs[i + 1];
      if (count <= 0) continue;
      rebindFn(runs[i]);
      ext.drawElementsInstancedANGLE(gl.TRIANGLES, 6, gl.UNSIGNED_BYTE, 0, count);
    }
  };

  proto.renderGround = function () {
    if (!this.terrainReady || !this.heightMap) return;
    const vo = this._w3sViewOpts;
    if (vo && vo.terrainMode === 2) return; // WE 1.27b View -> Terrain -> Hidden (T)
    const gl = this.viewer.gl;
    installGlPipelineStateTracker(gl);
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
    if (u.u_shadowStrength !== undefined) {
      gl.uniform1f(u.u_shadowStrength, (!vo || vo.showShadows !== false) ? 1.0 : 0.0);
    }
    const activeFog = (!vo || vo.showFog !== false) ? (this._w3sVisuals && this._w3sVisuals.fog) : null;
    setFogUniforms(gl, u, activeFog);
    setLightingUniforms(gl, u, this._w3sSceneLight, !vo || vo.showLighting !== false);
    gl.activeTexture(gl.TEXTURE14);
    gl.bindTexture(gl.TEXTURE_2D, this.shadowMap);
    gl.activeTexture(gl.TEXTURE15);
    gl.bindTexture(gl.TEXTURE_2D, this._w3sGroundHeightMap || this.heightMap);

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

    const rebindGround = (first) => {
      const byteOffset = first * 4;
      gl.bindBuffer(gl.ARRAY_BUFFER, this.instanceBuffer);
      gl.vertexAttribPointer(a.a_InstanceID, 1, gl.FLOAT, false, 0, byteOffset);
      gl.bindBuffer(gl.ARRAY_BUFFER, this.textureBuffer);
      gl.vertexAttribPointer(a.a_textures, 4, gl.UNSIGNED_BYTE, false, 0, byteOffset);
      gl.bindBuffer(gl.ARRAY_BUFFER, this.variationBuffer);
      gl.vertexAttribPointer(a.a_variations, 4, gl.UNSIGNED_BYTE, false, 0, byteOffset);
    };

    const anisoExt = gl._w3sAnisoExt !== undefined
      ? gl._w3sAnisoExt
      : (gl._w3sAnisoExt = gl.getExtension("EXT_texture_filter_anisotropic") || gl.getExtension("WEBKIT_EXT_texture_filter_anisotropic") || null);
    const maxAniso = anisoExt ? Math.min(4, gl.getParameter(anisoExt.MAX_TEXTURE_MAX_ANISOTROPY_EXT) || 1) : 1;
    const configureTerrainTex = (tex) => {
      if (!tex || !tex.webglResource || tex._w3sTerrainTexConfigured) return;
      tex._w3sTerrainTexConfigured = true;
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
      if (anisoExt && maxAniso > 1) {
        gl.texParameterf(gl.TEXTURE_2D, anisoExt.TEXTURE_MAX_ANISOTROPY_EXT, maxAniso);
      }
    };

    const fallbackTex = ensureFallbackResource(this);
    gl.uniform1f(u.u_baseTileset, 0);
    for (let i = 0, n = Math.min(count, 14); i < n; i++) {
      const tex = textures[i] || fallbackTex;
      gl.uniform1f(u[`u_extended[${i}]`], tex.width > tex.height ? 1 : 0);
      gl.uniform1i(u[`u_tilesets[${i}]`], i);
      webgl.bindTexture(tex, i);
      configureTerrainTex(tex);
    }
    this._w3sDrawCulledCells(rebindGround);

    if (count > 14) {
      // Pass 2 (tilesets 15..16 & Blight): use LEQUAL so coplanar terrain overlays never fail gl.LESS depth test
      gl.depthFunc(gl.LEQUAL);
      gl.depthMask(false);
      gl.uniform1f(u.u_baseTileset, 14);
      for (let i = 0, n = Math.min(count - 14, 14); i < n; i++) {
        const tex = textures[i + 14] || fallbackTex;
        gl.uniform1f(u[`u_extended[${i}]`], tex.width > tex.height ? 1 : 0);
        gl.uniform1i(u[`u_tilesets[${i}]`], i);
        webgl.bindTexture(tex, i);
        configureTerrainTex(tex);
      }
      this._w3sDrawCulledCells(rebindGround);
      gl.depthMask(true);
      gl.depthFunc(gl.LESS);
    }

    ext.vertexAttribDivisorANGLE(a.a_textures, 0);
    ext.vertexAttribDivisorANGLE(a.a_variations, 0);
    ext.vertexAttribDivisorANGLE(a.a_InstanceID, 0);
  };

  proto.renderCliffs = function () {
    if (!this.cliffsReady || !this.cliffModels || this.cliffModels.length === 0) return;
    if (!this.cliffTextures || this.cliffTextures.length === 0) return;
    const vo = this._w3sViewOpts;
    if (vo && vo.terrainMode === 2) return; // WE 1.27b View -> Terrain -> Hidden (T)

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
    if (u.u_shadowStrength !== undefined) {
      gl.uniform1f(u.u_shadowStrength, (!vo || vo.showShadows !== false) ? 1.0 : 0.0);
    }
    const activeFog = (!vo || vo.showFog !== false) ? (this._w3sVisuals && this._w3sVisuals.fog) : null;
    setFogUniforms(gl, u, activeFog);
    setLightingUniforms(gl, u, this._w3sSceneLight, !vo || vo.showLighting !== false);

    gl.activeTexture(gl.TEXTURE0);
    gl.bindTexture(gl.TEXTURE_2D, this.cliffHeightMap);

    const tex0 = this.cliffTextures[0] && this.cliffTextures[0].webglResource
      ? this.cliffTextures[0].webglResource
      : ensureFallbackResource(this).webglResource;

    const cliffAnisoExt = gl._w3sAnisoExt !== undefined
      ? gl._w3sAnisoExt
      : (gl._w3sAnisoExt = gl.getExtension("EXT_texture_filter_anisotropic") || gl.getExtension("WEBKIT_EXT_texture_filter_anisotropic") || null);
    const cliffMaxAniso = cliffAnisoExt ? Math.min(4, gl.getParameter(cliffAnisoExt.MAX_TEXTURE_MAX_ANISOTROPY_EXT) || 1) : 1;

    for (let i = 0; i < 8; i++) {
      const cObj = this.cliffTextures[i];
      const cTex = cObj && cObj.webglResource
        ? cObj.webglResource
        : tex0;
      const unit = 1 + i;
      if (u[`u_cliffTextures[${i}]`] !== undefined) {
        gl.uniform1i(u[`u_cliffTextures[${i}]`], unit);
      }
      gl.activeTexture(gl.TEXTURE0 + unit);
      gl.bindTexture(gl.TEXTURE_2D, cTex);
      if (cObj && cObj.webglResource && !cObj._w3sCliffTexConfigured) {
        cObj._w3sCliffTexConfigured = true;
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.REPEAT);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.REPEAT);
        if (cliffAnisoExt && cliffMaxAniso > 1) {
          gl.texParameterf(gl.TEXTURE_2D, cliffAnisoExt.TEXTURE_MAX_ANISOTROPY_EXT, cliffMaxAniso);
        }
      }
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
    const vo = this._w3sViewOpts;
    if (vo && vo.showWater === false) return;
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
    const voWater = this._w3sViewOpts;
    if (u.u_waterLightTint !== undefined) {
      const sl = this._w3sSceneLight;
      if (voWater && voWater.showLighting === false) {
        gl.uniform3f(u.u_waterLightTint, 1, 1, 1);
      } else if (sl) {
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
    const activeWaterFog = (!voWater || voWater.showFog !== false) ? (this._w3sVisuals && this._w3sVisuals.fog) : null;
    setFogUniforms(gl, u, activeWaterFog);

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
    this._w3sDrawCulledCells((first) => {
      gl.bindBuffer(gl.ARRAY_BUFFER, this.instanceBuffer);
      gl.vertexAttribPointer(a.a_InstanceID, 1, gl.FLOAT, false, 4, first * 4);
      gl.bindBuffer(gl.ARRAY_BUFFER, this.waterBuffer);
      gl.vertexAttribPointer(a.a_isWater, 1, gl.UNSIGNED_BYTE, false, 1, first);
    });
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
    if (this._w3sPathingOverlay3D) {
      this._w3sPathingOverlay3D.markDirty();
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

  const BUILDING_SHADOW_MASK_CACHE = new Map();
  const BUILDING_SHADOW_DIM_PENDING = new Set();

  function isDisabledShadowStr(val) {
    if (!val) return true;
    const s = String(val).trim();
    return !s || s === "_" || s === "0" || /^none$/i.test(s);
  }

  function extractShadowMaskFromGlTexture(map, tex, fileKey) {
    const w = tex && tex.width | 0;
    const h = tex && tex.height | 0;
    const fallbackSpec = fileKey ? WC3_SHADOW_SPECS[fileKey] : null;
    if (!w || !h || w > 128 || h > 128 || !tex.webglResource || !map || !map.viewer || !map.viewer.gl) {
      return null;
    }
    const gl = map.viewer.gl;
    let redX = -1, redY = -1;
    const mask = new Uint8Array(w * h);
    let anyMask = false;
    const prevFb = gl.getParameter(gl.FRAMEBUFFER_BINDING);
    const prevTex = gl.getParameter(gl.TEXTURE_BINDING_2D);
    const fb = gl.createFramebuffer();
    try {
      // WebGL1 requires CLAMP_TO_EDGE + non-mipmapped filter on NPOT textures (e.g. 9x9, 13x13, 18x18)
      // before attaching them to a framebuffer.
      gl.bindTexture(gl.TEXTURE_2D, tex.webglResource);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
      tex._w3sShadowTexConfigured = true;

      gl.bindFramebuffer(gl.FRAMEBUFFER, fb);
      gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, tex.webglResource, 0);
      if (gl.checkFramebufferStatus(gl.FRAMEBUFFER) === gl.FRAMEBUFFER_COMPLETE) {
        const pixels = new Uint8Array(w * h * 4);
        gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, pixels);
        for (let y = 0; y < h; y++) {
          for (let x = 0; x < w; x++) {
            const off = (y * w + x) * 4;
            const r = pixels[off];
            const g = pixels[off + 1];
            const b = pixels[off + 2];
            const a = pixels[off + 3];
            if (r > 150 && g < 60 && b < 60) {
              redX = x;
              redY = y;
            }
            // Authentic WC3 shadow BLP mask: black (0,0,0,255) and red pivot (255,0,0,255) are shadowed;
            // transparent (a=0) or white pixels are lit.
            const m = Math.round(a * (1 - Math.max(g, b) / 255));
            if (m > 0) {
              mask[y * w + x] = m;
              anyMask = true;
            }
          }
        }
      }
    } catch {
      return null;
    } finally {
      gl.bindFramebuffer(gl.FRAMEBUFFER, prevFb);
      gl.bindTexture(gl.TEXTURE_2D, prevTex);
      gl.deleteFramebuffer(fb);
    }
    if (redX < 0 || redY < 0) {
      if (fallbackSpec && fallbackSpec[2] >= 0 && fallbackSpec[3] >= 0) {
        redX = fallbackSpec[2];
        redY = fallbackSpec[3];
      } else {
        redX = w >> 1;
        redY = h >> 1;
      }
    }
    return anyMask ? { w, h, redX, redY, mask } : null;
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

  function stampBuildingOrDestructibleShadow(map, shadowName, bx, by) {
    if (!map || !map._w3sShadowWorkBuf || !map.centerOffset || !map.columns || !map.rows) return false;
    const texPath = `ReplaceableTextures\\Shadows\\${shadowName}.blp`;
    const fileKey = `${shadowName}.blp`.toLowerCase();
    let entry = BUILDING_SHADOW_MASK_CACHE.get(fileKey);

    if (entry === undefined && !BUILDING_SHADOW_DIM_PENDING.has(fileKey) && typeof map.load === "function") {
      BUILDING_SHADOW_DIM_PENDING.add(fileKey);
      map.load(texPath).then((tex) => {
        BUILDING_SHADOW_DIM_PENDING.delete(fileKey);
        const extracted = (tex && tex.width > 0 && tex.height > 0)
          ? extractShadowMaskFromGlTexture(map, tex, fileKey)
          : null;
        BUILDING_SHADOW_MASK_CACHE.set(fileKey, extracted || null);
        if (extracted) {
          scheduleRebuildShadowDecals(map);
        }
      }).catch(() => {
        BUILDING_SHADOW_DIM_PENDING.delete(fileKey);
        BUILDING_SHADOW_MASK_CACHE.set(fileKey, null);
      });
      return false;
    }

    if (!entry || !entry.mask) return false;

    // Authentic Warcraft III 1.27b: building & destructible shadow BLPs are 1-pixel-per-32-unit subcell
    // masks stamped directly into the live 4x4 war3map.shd grid via MAX (never double-darkening overlaps).
    // BLP row 0 is North (+Y) and red pivot (redX, redY) aligns to the entity's subcell.
    const shdW = (map.columns | 0) * 4;
    const shdH = (map.rows | 0) * 4;
    const packed = map._w3sShadowWorkBuf;
    const baseSx = Math.floor((bx - map.centerOffset[0]) / 32);
    const baseSy = Math.floor((by - map.centerOffset[1]) / 32);
    const { w, h, redX, redY, mask } = entry;
    let changed = false;

    for (let py = 0; py < h; py++) {
      const sy = baseSy + (redY - py);
      if (sy < 0 || sy >= shdH) continue;
      const rowDst = sy * shdW;
      const rowSrc = py * w;
      for (let px = 0; px < w; px++) {
        const mv = mask[rowSrc + px];
        if (mv === 0) continue;
        const sx = baseSx + (px - redX);
        if (sx < 0 || sx >= shdW) continue;
        const off = (rowDst + sx) * 2 + 1;
        if (mv > packed[off]) {
          packed[off] = mv;
          changed = true;
        }
      }
    }
    return changed;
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
          }
        } catch {}
      }
    }

    // Reset live shadow channel from pure static war3map.shd base (cliffs + static doodads) before
    // stamping authentic runtime building & destructible shadow BLP masks onto the same 32x32 subcell grid.
    const packed = ensureLiveShadowWorkBuf(map);
    if (packed && map._w3sShadowBaseBuf) {
      const base = map._w3sShadowBaseBuf;
      for (let i = 0, n = base.length; i < n; i++) {
        packed[i * 2 + 1] = base[i];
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
          // Authentic WC3 1.27b: war3map.shd never bakes buildings; always stamp their official
          // buildingShadow BLP directly onto the live 32x32 shadow map (idempotent via MAX).
          stampBuildingOrDestructibleShadow(map, bldgSh, u.dooUnit.location[0], u.dooUnit.location[1]);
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
          emitAuthenticShadowDecal(map, `ReplaceableTextures\\Shadows\\${unitSh}.blp`, cx, cy, w, h, 0.50);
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
        // Authentic WC3 1.27b: war3map.shd never bakes destructibles/trees; always stamp their official
        // DestructableData.slk shadow BLP (e.g. BuildingShadowSmall.blp) onto the live 32x32 shadow map.
        stampBuildingOrDestructibleShadow(map, sh, d.dooDoodad.location[0], d.dooDoodad.location[1]);
      }
    }

    if (packed) {
      uploadShadowWorkBuf(map);
      if (typeof window._w3sPulseRender === "function") {
        window._w3sPulseRender(10);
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

  // =========================================================================
  // 4e3. Block O4: Authentic WC3 Animation Selection (adapted from OpenWar3 unitAnims.ts, MIT)
  // Handles tiered buildings (Scout/Guard/Cannon/Arcane Towers, Town Hall/Keep/Castle),
  // alternate/alternateex forms (Bear/Crow/Avatar/Planted Ancients/Troll Berserker),
  // base-tier exclusion of other tiers & swim/carry clips, and weighted rarity rolls.
  // =========================================================================
  const ANIM_TIER_PROPS = new Set(["upgrade", "first", "second", "third", "fourth", "fifth", "alternate", "alternateex"]);
  const ANIM_STATE_PROPS = new Set(["alternate", "alternateex"]);
  const EXTRA_ANIM_MODIFIER_TAGS = new Set([
    "upgrade", "alternate", "alternateex", "swim", "work", "channel", "gold", "lumber",
    "first", "second", "third", "fourth", "fifth", "sixth", "seventh", "eighth", "ninth", "tenth"
  ]);
  const EXCLUDED_STAND_TAGS = new Set(["portrait", "birth", "death", "decay", "swim"]);

  function applyWc3AnimProps(seqs, animProps) {
    if (!Array.isArray(seqs) || seqs.length === 0) return [];
    const BLANK = "(none)";
    const rawProps = Array.isArray(animProps) ? animProps : [];
    const tokens = (n) => String(n || "").toLowerCase().split(/[\s\-_]+/).filter(Boolean);
    const propsOf = (n) => tokens(n).filter((t) => ANIM_TIER_PROPS.has(t));

    // World models often author "Stand Alternate" while UnitFunc specifies "alternateex"
    const spellsEx = seqs.some((s) => propsOf(s && s.name).includes("alternateex"));
    const tierSet = new Set();
    for (let i = 0; i < rawProps.length; i++) {
      const p = String(rawProps[i] || "").trim().toLowerCase();
      if (!ANIM_TIER_PROPS.has(p)) continue;
      tierSet.add(p === "alternateex" && !spellsEx ? "alternate" : p);
    }
    const tier = Array.from(tierSet);

    const baseOf = (n) => {
      const b = tokens(n).filter((t) => !ANIM_TIER_PROPS.has(t));
      return b.length && b.every((t) => t === "ready" || /^\d+$/.test(t)) ? ["stand", ...b] : b;
    };
    const baseKey = (n) => baseOf(n).filter((t) => !/^\d+$/.test(t)).sort().join(" ");

    const wantState = tier.filter((t) => ANIM_STATE_PROPS.has(t));
    const foreignState = (n) => propsOf(n).some((t) => ANIM_STATE_PROPS.has(t) && !wantState.includes(t));
    const isMine = (n) => {
      const p = propsOf(n);
      if (foreignState(n)) return false;
      return tier.length > 0 && p.length > 0 && tier.every((t) => p.includes(t));
    };

    // Base tier (no tier/state props): blank foreign state clips and any propped clip whose
    // unordered base action already has an untokened clip of its own.
    if (tier.length === 0) {
      const ownActions = new Set();
      for (let i = 0; i < seqs.length; i++) {
        const nm = seqs[i] && seqs[i].name;
        if (!propsOf(nm).length) ownActions.add(baseKey(nm));
      }
      return seqs.map((s) => {
        const nm = String((s && s.name) || "");
        if (!propsOf(nm).length) return { name: nm, mine: false };
        if (foreignState(nm)) return { name: BLANK, mine: false };
        return ownActions.has(baseKey(nm)) ? { name: BLANK, mine: false } : { name: nm, mine: false };
      });
    }

    const wantTier = tier.filter((t) => !ANIM_STATE_PROPS.has(t));
    const stateShared = (n) => {
      if (!wantState.length || !wantTier.length || foreignState(n)) return false;
      const p = propsOf(n);
      return wantState.every((t) => p.includes(t)) && p.every((t) => ANIM_STATE_PROPS.has(t));
    };
    const rank = (n) => (isMine(n) ? 2 : stateShared(n) ? 1 : propsOf(n).length ? -1 : 0);
    const ranks = seqs.map((s) => rank(s && s.name));
    const keys = seqs.map((s) => baseKey(s && s.name));

    const outranked = (idx, r) => {
      const k = keys[idx];
      for (let j = 0; j < seqs.length; j++) {
        if (ranks[j] > r && keys[j] === k) return true;
      }
      return false;
    };

    return seqs.map((s, idx) => {
      const nm = String((s && s.name) || "");
      const r = ranks[idx];
      if (r === 2) return { name: baseOf(nm).join(" "), mine: true };
      if (r < 0) return { name: BLANK, mine: false };
      if (outranked(idx, r)) return { name: BLANK, mine: false };
      return r === 1 ? { name: baseOf(nm).join(" "), mine: true } : { name: nm, mine: false };
    });
  }

  function buildWc3AnimSet(rawSeqs, animProps) {
    const seqs = applyWc3AnimProps(rawSeqs, animProps);
    const rawProps = Array.isArray(animProps) ? animProps : [];
    const inState = rawProps.some((p) => ANIM_STATE_PROPS.has(String(p || "").trim().toLowerCase()));
    const PLAIN_STAND = /^stand(\s*-?\s*\d+)?\s*$/i;
    const PLAIN_ATTACK = /^attack(\s*-?\s*\d+)?\s*$/i;
    const find = (re) => seqs.findIndex((s) => re.test(s.name));
    const indices = (re) => {
      const out = [];
      for (let i = 0; i < seqs.length; i++) if (re.test(seqs[i].name)) out.push(i);
      return out;
    };

    let standVariants = indices(PLAIN_STAND);
    if (inState) {
      const minePlain = standVariants.filter((i) => seqs[i].mine);
      if (minePlain.length > 0) {
        standVariants = minePlain;
      } else {
        const mineAnyStand = [];
        for (let i = 0; i < seqs.length; i++) {
          const nm = seqs[i].name;
          if (seqs[i].mine && /^stand\b/i.test(nm) && !/\b(swim|portrait|birth|death|decay)\b/i.test(nm)) {
            mineAnyStand.push(i);
          }
        }
        if (mineAnyStand.length > 0) standVariants = mineAnyStand;
      }
    }
    if (standVariants.length === 0) {
      // Fallback: stand clips without excluded tags (e.g. HumanTower "Stand Ready Attack" or "Attack Stand Ready")
      for (let i = 0; i < seqs.length; i++) {
        const nm = seqs[i].name;
        if (nm === "(none)") continue;
        if (/\bstand\b/i.test(nm) && !/\b(swim|portrait|birth|death|decay|gold|lumber|work|victory|defend)\b/i.test(nm)) {
          standVariants.push(i);
        }
      }
    }
    if (standVariants.length === 0) {
      for (let i = 0; i < seqs.length; i++) {
        const nm = seqs[i].name;
        if (nm !== "(none)" && /\bstand\b/i.test(nm) && !/\b(portrait|birth|death|decay)\b/i.test(nm)) {
          standVariants.push(i);
        }
      }
    }

    const attackVariants = indices(PLAIN_ATTACK);
    return {
      stand: standVariants.length > 0 ? standVariants[0] : -1,
      standVariants,
      walk: find(/^walk(\s*-?\s*\d+)?\s*$/i),
      attack: attackVariants.length > 0 ? attackVariants[0] : find(/^attack\b/i),
      attackVariants,
      death: find(/^death\b/i),
      birth: find(/^birth\b/i),
      standWork: find(/^stand\s+work(\s*-?\s*\d+)?\s*$/i),
      standReady: find(/^stand\s+ready(\s*-?\s*\d+)?\s*$/i),
      filteredNames: seqs.map((s) => s.name)
    };
  }

  function pickWeightedSequenceIndex(rawSeqs, candidateIndices) {
    if (!Array.isArray(candidateIndices) || candidateIndices.length === 0) return -1;
    if (candidateIndices.length === 1) return candidateIndices[0];
    const items = candidateIndices.map((index) => ({
      index,
      rarity: (rawSeqs[index] && rawSeqs[index].rarity) || 0
    }));
    items.sort((a, b) => a.rarity - b.rarity);
    let nonRareCount = 0;
    while (nonRareCount < items.length && items[nonRareCount].rarity === 0) nonRareCount++;
    for (let i = nonRareCount; i < items.length; i++) {
      if (10 * Math.random() > items[i].rarity) {
        return items[i].index;
      }
    }
    const pool = nonRareCount > 0 ? nonRareCount : items.length;
    return items[Math.floor(Math.random() * pool)].index;
  }

  function pickRequiredStandSequenceIndex(sequences, requiredProps) {
    if (!Array.isArray(sequences) || sequences.length === 0) {
      return -1;
    }
    const props = Array.isArray(requiredProps)
      ? requiredProps.map((p) => String(p || "").trim().toLowerCase()).filter((p) => p.length > 0 && p !== "_")
      : [];

    // Separate non-tier pose props (e.g. "work", "gold", "lumber", "defend", "flesh") from tier/state props
    const poseProps = props.filter((p) => !ANIM_TIER_PROPS.has(p));
    const filtered = applyWc3AnimProps(sequences, props);

    if (poseProps.length > 0) {
      const reqSet = new Set(poseProps);
      const parsed = filtered.map((f, index) => {
        const toks = f.name === "(none)"
          ? []
          : f.name.toLowerCase().replace(/[^a-z\s]/g, " ").split(/\s+/).filter(Boolean);
        return { index, toks, mine: !!f.mine };
      });
      const isAllowed = (item) => item.toks.length > 0 && !item.toks.some((t) => EXCLUDED_STAND_TAGS.has(t));
      const hasPose = (item) => poseProps.every((p) => item.toks.includes(p));
      const hasExtra = (item) => item.toks.some((t) => EXTRA_ANIM_MODIFIER_TAGS.has(t) && !reqSet.has(t));

      let cand = parsed.filter((x) => x.toks[0] === "stand" && isAllowed(x) && hasPose(x) && !hasExtra(x));
      if (cand.length === 0) cand = parsed.filter((x) => x.toks[0] === "stand" && isAllowed(x) && hasPose(x));
      if (cand.length === 0) cand = parsed.filter((x) => isAllowed(x) && hasPose(x));
      if (cand.length > 0) {
        return pickWeightedSequenceIndex(sequences, cand.map((c) => c.index));
      }
    }

    const animSet = buildWc3AnimSet(sequences, props);
    if (animSet.standVariants.length > 0) {
      return pickWeightedSequenceIndex(sequences, animSet.standVariants);
    }
    return animSet.stand;
  }

  const PLANTED_ANCIENT_IDS = new Set([
    "etol", "etoa", "etoe", "eaom", "eaoe", "eaow", "eden", "etrp"
  ]);
  const ROOT_ABILITY_RE = /\b(?:aro1|aro2|aroo)\b/i;

  function isRootedAncientBuilding(rawcode, isBuilding, abilList, sequences) {
    const code = String(rawcode || "").trim().toLowerCase();
    if (PLANTED_ANCIENT_IDS.has(code)) return true;
    if (abilList && ROOT_ABILITY_RE.test(String(abilList))) return true;
    if (!isBuilding || !Array.isArray(sequences) || sequences.length === 0) return false;

    // Detect any custom building using an Ancient model (plain Walk + Stand...Alternate + Morph Alternate)
    let hasPlainWalk = false;
    let hasStandAlternate = false;
    let hasMorphAlternate = false;
    for (let i = 0; i < sequences.length; i++) {
      const nm = String((sequences[i] && sequences[i].name) || "").toLowerCase();
      if (!nm) continue;
      if (/^walk\b/.test(nm) && !/\balternate\b/.test(nm)) hasPlainWalk = true;
      if (/\bstand\b/.test(nm) && /\balternate\b/.test(nm) && !/\b(work|birth|death|decay|portrait)\b/.test(nm)) {
        hasStandAlternate = true;
      }
      if (/\bmorph\b/.test(nm) && /\balternate\b/.test(nm)) hasMorphAlternate = true;
    }
    return hasPlainWalk && hasStandAlternate && hasMorphAlternate;
  }

  function resolveEffectiveUnitAnimProps(rawcode, baseProps, isBuilding, abilList, sequences) {
    const props = Array.isArray(baseProps)
      ? baseProps.map((p) => String(p || "").trim().toLowerCase()).filter((p) => p.length > 0 && p !== "_")
      : [];
    const hasState = props.some((p) => ANIM_STATE_PROPS.has(p));
    if (!hasState && isRootedAncientBuilding(rawcode, isBuilding, abilList, sequences)) {
      props.push("alternate");
    }
    return props;
  }

  window.W3StudioApplyAnimProps = applyWc3AnimProps;
  window.W3StudioBuildAnimSet = buildWc3AnimSet;
  window.W3StudioPickStandSequence = pickRequiredStandSequenceIndex;
  window.W3StudioResolveUnitAnimProps = resolveEffectiveUnitAnimProps;

  function selectUnitStandSequence(inst, sequences, animProps, phaseSeed) {
    if (!inst || !Array.isArray(sequences) || sequences.length === 0) return -1;
    const animSet = buildWc3AnimSet(sequences, animProps || []);
    const seqIdx = pickRequiredStandSequenceIndex(sequences, animProps || []);
    if (seqIdx < 0) return -1;

    // Force continuous loop when there is a single stand clip (e.g. MoonWell/GoldMine with nonLooping=1,
    // Night Elf Ancients, Necropolis, Ziggurat, Arcane Vault) so animations & particles never freeze at frame end.
    if (typeof inst.setSequenceLoopMode === "function") {
      inst.setSequenceLoopMode(animSet.standVariants.length <= 1 ? 2 : 0);
    }
    inst.setSequence(seqIdx);

    if (typeof phaseSeed === "number" && phaseSeed > 0) {
      const seq = sequences[seqIdx];
      const iv = seq && seq.interval;
      if (iv && iv[1] > iv[0] + 120) {
        const dur = iv[1] - iv[0];
        inst.frame = iv[0] + ((Math.abs(phaseSeed) * 317) % Math.max(1, dur - 32));
      }
    }
    return seqIdx;
  }

  function applyUnitAnimProps(map, unitObj) {
    if (!map || !unitObj || !unitObj.dooUnit) return;
    const rawcode = String(unitObj.dooUnit.id || "").trim();
    const overrides = (map.viewer && map.viewer._w3sObjectOverrides) || window._w3sObjectOverrides || null;
    const ov = findClientObjectOverride(overrides, rawcode);
    const ovAnim = ov && (ov.AnimProps ?? ov.animProps);
    const row = unitObj.row || getRowCaseInsensitive(map.unitsData, rawcode);

    let rawAnimStr = "";
    if (typeof ovAnim === "string" && ovAnim.trim().length > 0 && ovAnim.trim() !== "_") {
      rawAnimStr = ovAnim;
    } else {
      const rowAnim = row && typeof row.string === "function" ? row.string("animProps") : "";
      if (rowAnim && rowAnim.trim() !== "_") {
        rawAnimStr = rowAnim;
      }
    }

    const baseProps = rawAnimStr
      ? rawAnimStr.split(",").map((s) => s.trim().toLowerCase()).filter((s) => s.length > 0 && s !== "_")
      : [];

    const isBuilding = ov && typeof (ov.IsBuilding ?? ov.isBldg ?? ov.isbldg) === "boolean"
      ? !!(ov.IsBuilding ?? ov.isBldg ?? ov.isbldg)
      : !!(row && typeof row.string === "function" && row.string("isbldg") === "1");
    const abilList = (ov && (ov.AbilList ?? ov.abilList)) || (row && typeof row.string === "function" ? row.string("abilList") : "");
    const modelSeqs = unitObj.instance && unitObj.instance.model && Array.isArray(unitObj.instance.model.sequences)
      ? unitObj.instance.model.sequences
      : null;

    const nextProps = resolveEffectiveUnitAnimProps(rawcode, baseProps, isBuilding, abilList, modelSeqs);

    const prevKey = Array.isArray(unitObj.requiredAnimProps) ? unitObj.requiredAnimProps.join(",") : "";
    const nextKey = nextProps.join(",");
    if (nextKey !== prevKey || !unitObj._w3sAnimPropsInitialized) {
      unitObj._w3sAnimPropsInitialized = true;
      unitObj.requiredAnimProps = nextProps;
      unitObj._w3sIsBuilding = isBuilding;
      unitObj._w3sAbilList = abilList;
      if (unitObj.instance && typeof unitObj.instance.setSequence === "function") {
        if (modelSeqs && modelSeqs.length > 0) {
          try { selectUnitStandSequence(unitObj.instance, modelSeqs, nextProps, unitObj.creationNumber || 1); } catch {}
        } else {
          try { unitObj.instance.setSequence(-1); } catch {}
        }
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
          this.instance.model &&
          Array.isArray(this.instance.model.sequences) &&
          this.instance.model.sequences.length > 0
        ) {
          const effProps = resolveEffectiveUnitAnimProps(
            this.dooUnit && this.dooUnit.id,
            this.requiredAnimProps || [],
            !!this._w3sIsBuilding,
            this._w3sAbilList || "",
            this.instance.model.sequences
          );
          const seqIdx = selectUnitStandSequence(this.instance, this.instance.model.sequences, effProps, 0);
          if (seqIdx >= 0) {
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
        unitObj._w3sAnimPropsInitialized = false;
        applyUnitAnimProps(map, unitObj);
        if (nextInst.sequence === -1 && newModel.sequences && newModel.sequences.length > 0) {
          const picked = selectUnitStandSequence(nextInst, newModel.sequences, unitObj.requiredAnimProps || [], unitObj.creationNumber || 1);
          if (picked < 0) nextInst.setSequence(0);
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
    // Authentic WC3 1.27b: DestructableData.slk "flyH" (e.g. OTtw/LTlt/ATtr = 100) is the
    // flying-unit fly-over clearance height, NOT a Z elevation for the tree/destructible model.
    // Doodads & destructibles always sit at exact war3map.doo location[2].
    const ovSel = ov && (ov.SelectionScale ?? ov.selectionScale);
    const rawSel = (typeof ovSel === "number" && ovSel > 0)
      ? ovSel
      : ((row && readSlkNum(row, "selcircsize", "selsize", "selSize")) || 1);
    doodadObj.selectionScale = rawSel > 15 ? rawSel / 72 : (rawSel > 0.05 ? rawSel : 1);

    const loc = doodadObj.dooDoodad.location;
    const angle = doodadObj.dooDoodad.angle || 0;
    const sx = (doodadObj.dooDoodad.scale[0] || 1) * baseScale;
    const sy = (doodadObj.dooDoodad.scale[1] || 1) * baseScale;
    const sz = (doodadObj.dooDoodad.scale[2] || 1) * baseScale;
    if (doodadObj.instance) {
      if (typeof doodadObj.instance.setLocation === "function") {
        doodadObj.instance.setLocation([loc[0], loc[1], loc[2] || 0]);
      }
      const maxPitch = readDoodadTiltParam(ov, row, "maxPitch");
      const maxRoll = readDoodadTiltParam(ov, row, "maxRoll");
      const [nx, ny, nz] = (maxPitch > 0 || maxRoll > 0)
        ? sampleTerrainRawNormal(map, loc[0], loc[1])
        : [0, 0, 1];
      const rotQuat = computeDoodadRotationQuat(nx, ny, nz, angle, maxPitch, maxRoll);
      if (typeof doodadObj.instance.setRotation === "function") {
        doodadObj.instance.setRotation(rotQuat);
      }
      // Block F1: WC3 applies non-uniform XY scale for doodads (doodid) along WORLD axes
      // after Z rotation, not local model axes (OpenWar3 doodadScale.ts).
      const effScale = isDest ? [sx, sy, sz] : computeWorldAxisScale(sx, sy, sz, angle);
      if (typeof doodadObj.instance.setScale === "function") {
        doodadObj.instance.setScale(effScale);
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

  // =========================================================================
  // 4e4. Block O4: 3D Model Collision-Shape Picking (adapted from OpenWar3 modelCollision.ts, MIT)
  // Casts click rays against each MDX model's real COLLISIONSHAPE nodes (spheres, oriented boxes,
  // cylinders/capsules) transformed by skeletal node worldMatrix, falling back to selection-scale
  // spheres for structures/doodads whose MDX omits collision shapes.
  // =========================================================================
  const CLID_SHAPE_BOX = 0;
  const CLID_SHAPE_SPHERE = 2;
  const CLID_SHAPE_CYLINDER = 3;
  const _CLID_P0 = [0, 0, 0];
  const _CLID_P1 = [0, 0, 0];

  function clidXform(m, x, y, z, out) {
    out[0] = m[0] * x + m[4] * y + m[8] * z + m[12];
    out[1] = m[1] * x + m[5] * y + m[9] * z + m[13];
    out[2] = m[2] * x + m[6] * y + m[10] * z + m[14];
    return out;
  }

  function clidAxisLen(m, col) {
    const o = col * 4;
    return Math.hypot(m[o], m[o + 1], m[o + 2]);
  }

  function modelPickVolumes(inst, out) {
    if (!inst || !inst.model) return 0;
    const shapes = inst.model.collisionShapes;
    const nodes = inst.nodes;
    if (!shapes || !shapes.length || !nodes) return 0;
    let count = 0;
    for (let i = 0; i < shapes.length; i++) {
      const s = shapes[i];
      if (!s || !s.vertices || !s.vertices.length) continue;
      const node = nodes[s.index];
      const m = (node && node.worldMatrix) || inst.worldMatrix;
      if (!m || m.length < 16) continue;
      const v0 = s.vertices[0];
      if (!v0) continue;

      if (s.type === CLID_SHAPE_SPHERE) {
        clidXform(m, v0[0], v0[1], v0[2], _CLID_P0);
        const r = (s.boundsRadius || 0) * Math.max(clidAxisLen(m, 0), clidAxisLen(m, 1), clidAxisLen(m, 2));
        if (r > 1e-4) {
          out.push({ kind: "sphere", x: _CLID_P0[0], y: _CLID_P0[1], z: _CLID_P0[2], r });
          count++;
        }
      } else if (s.type === CLID_SHAPE_BOX && s.vertices.length >= 2) {
        const v1 = s.vertices[1];
        if (!v1) continue;
        clidXform(m, (v0[0] + v1[0]) * 0.5, (v0[1] + v1[1]) * 0.5, (v0[2] + v1[2]) * 0.5, _CLID_P0);
        const lx = clidAxisLen(m, 0), ly = clidAxisLen(m, 1), lz = clidAxisLen(m, 2);
        if (lx < 1e-6 || ly < 1e-6 || lz < 1e-6) continue;
        const hx = Math.abs(v1[0] - v0[0]) * 0.5 * lx;
        const hy = Math.abs(v1[1] - v0[1]) * 0.5 * ly;
        const hz = Math.abs(v1[2] - v0[2]) * 0.5 * lz;
        if (hx <= 1e-4 && hy <= 1e-4 && hz <= 1e-4) continue;
        out.push({
          kind: "box",
          x: _CLID_P0[0], y: _CLID_P0[1], z: _CLID_P0[2],
          ax: [m[0] / lx, m[1] / lx, m[2] / lx],
          ay: [m[4] / ly, m[5] / ly, m[6] / ly],
          az: [m[8] / lz, m[9] / lz, m[10] / lz],
          hx, hy, hz
        });
        count++;
      } else if (s.type === CLID_SHAPE_CYLINDER && s.vertices.length >= 2) {
        const v1 = s.vertices[1];
        if (!v1) continue;
        clidXform(m, v0[0], v0[1], v0[2], _CLID_P0);
        clidXform(m, v1[0], v1[1], v1[2], _CLID_P1);
        const r = (s.boundsRadius || 0) * Math.max(clidAxisLen(m, 0), clidAxisLen(m, 1), clidAxisLen(m, 2));
        if (r > 1e-4) {
          out.push({
            kind: "capsule",
            x0: _CLID_P0[0], y0: _CLID_P0[1], z0: _CLID_P0[2],
            x1: _CLID_P1[0], y1: _CLID_P1[1], z1: _CLID_P1[2],
            r
          });
          count++;
        }
      }
    }
    return count;
  }

  function rayHitSphere(mx, my, mz, dx, dy, dz, r) {
    const a = dx * dx + dy * dy + dz * dz;
    if (a < 1e-12) return -1;
    const b = 2 * (mx * dx + my * dy + mz * dz);
    const c = mx * mx + my * my + mz * mz - r * r;
    const disc = b * b - 4 * a * c;
    if (disc < 0) return -1;
    const sq = Math.sqrt(disc);
    const t0 = (-b - sq) / (2 * a);
    if (t0 >= 0 && t0 <= 1) return t0;
    const t1 = (-b + sq) / (2 * a);
    return t1 >= 0 ? 0 : -1;
  }

  function rayHitBox(v, ox, oy, oz, dx, dy, dz, pad) {
    const rx = ox - v.x, ry = oy - v.y, rz = oz - v.z;
    const h0 = v.hx + pad, h1 = v.hy + pad, h2 = v.hz + pad;
    const axes = [v.ax, v.ay, v.az];
    const hs = [h0, h1, h2];
    let tMin = -Infinity;
    let tMax = Infinity;
    for (let i = 0; i < 3; i++) {
      const ax = axes[i];
      const o = rx * ax[0] + ry * ax[1] + rz * ax[2];
      const d = dx * ax[0] + dy * ax[1] + dz * ax[2];
      if (Math.abs(d) < 1e-9) {
        if (o < -hs[i] || o > hs[i]) return -1;
        continue;
      }
      let t0 = (-hs[i] - o) / d;
      let t1 = (hs[i] - o) / d;
      if (t0 > t1) { const tmp = t0; t0 = t1; t1 = tmp; }
      if (t0 > tMin) tMin = t0;
      if (t1 < tMax) tMax = t1;
      if (tMin > tMax) return -1;
    }
    if (tMax < 0 || tMin > 1) return -1;
    return tMin >= 0 ? tMin : 0;
  }

  function rayHitCapsule(v, ox, oy, oz, dx, dy, dz, pad) {
    const r = v.r + pad;
    const ax = v.x1 - v.x0, ay = v.y1 - v.y0, az = v.z1 - v.z0;
    const aa = ax * ax + ay * ay + az * az;
    const capA = rayHitSphere(ox - v.x0, oy - v.y0, oz - v.z0, dx, dy, dz, r);
    const capB = rayHitSphere(ox - v.x1, oy - v.y1, oz - v.z1, dx, dy, dz, r);
    let best = capA >= 0 && capB >= 0 ? Math.min(capA, capB) : Math.max(capA, capB);
    if (aa < 1e-9) return best;
    const mx = ox - v.x0, my = oy - v.y0, mz = oz - v.z0;
    const md = mx * ax + my * ay + mz * az;
    const dd = dx * ax + dy * ay + dz * az;
    const A = (dx * dx + dy * dy + dz * dz) - (dd * dd) / aa;
    const B = 2 * ((mx * dx + my * dy + mz * dz) - (md * dd) / aa);
    const C = (mx * mx + my * my + mz * mz) - (md * md) / aa - r * r;
    if (Math.abs(A) > 1e-12) {
      const disc = B * B - 4 * A * C;
      if (disc >= 0) {
        const sq = Math.sqrt(disc);
        const roots = [(-B - sq) / (2 * A), (-B + sq) / (2 * A)];
        for (let k = 0; k < 2; k++) {
          const t = roots[k];
          if (t < 0 || t > 1) continue;
          const s = (md + t * dd) / aa;
          if (s < 0 || s > 1) continue;
          if (best < 0 || t < best) best = t;
          break;
        }
      }
    } else if (C <= 0 && best < 0) {
      best = 0;
    }
    return best;
  }

  function rayPickVolume(v, ox, oy, oz, dx, dy, dz, pad) {
    if (v.kind === "sphere") return rayHitSphere(ox - v.x, oy - v.y, oz - v.z, dx, dy, dz, v.r + pad);
    if (v.kind === "box") return rayHitBox(v, ox, oy, oz, dx, dy, dz, pad);
    return rayHitCapsule(v, ox, oy, oz, dx, dy, dz, pad);
  }

  window.W3StudioModelPickVolumes = modelPickVolumes;
  window.W3StudioRayPickVolume = rayPickVolume;

  proto.pickEntityAtRay = function (rayStart, rayEnd, filterKind) {
    const ox = rayStart[0], oy = rayStart[1], oz = rayStart[2];
    const dx = rayEnd[0] - ox, dy = rayEnd[1] - oy, dz = rayEnd[2] - oz;
    const lenSq = dx * dx + dy * dy + dz * dz;
    if (lenSq < 1e-6) return null;

    let best = null;
    let bestT = Infinity;
    const scratchVols = [];
    const PAD = 10;

    const testEntity = (inst, fallbackCx, fallbackCy, fallbackCz, fallbackRad, payload) => {
      scratchVols.length = 0;
      const nVols = inst ? modelPickVolumes(inst, scratchVols) : 0;
      if (nVols > 0) {
        for (let i = 0; i < nVols; i++) {
          const t = rayPickVolume(scratchVols[i], ox, oy, oz, dx, dy, dz, PAD);
          if (t >= 0 && t < bestT) {
            bestT = t;
            best = payload;
          }
        }
      } else {
        const t = rayHitSphere(ox - fallbackCx, oy - fallbackCy, oz - fallbackCz, dx, dy, dz, fallbackRad);
        if (t >= 0 && t < bestT) {
          bestT = t;
          best = payload;
        }
      }
    };

    if ((!filterKind || filterKind === "unit") && Array.isArray(this.units)) {
      for (let i = 0; i < this.units.length; i++) {
        const e = this.units[i];
        if (!e || !e.dooUnit) continue;
        const t = e.dooUnit;
        const selScale = resolveEntitySelectionScale(this, "unit", t.id, e);
        const effScale = (t.scale[0] || 1) * Math.max(e.baseModelScale || 1, selScale * 0.85);
        const rad = Math.max(42, 72 * effScale);
        testEntity(e.instance, t.location[0], t.location[1], t.location[2] + (e.moveHeight || 0) + 0.65 * rad, rad, {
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

    if ((!filterKind || filterKind === "doodad") && Array.isArray(this.doodads)) {
      for (let i = 0; i < this.doodads.length; i++) {
        const e = this.doodads[i];
        if (!e || !e.dooDoodad) continue;
        const t = e.dooDoodad;
        const selScale = resolveEntitySelectionScale(this, "doodad", t.id, e);
        const effScale = (t.scale[0] || 1) * Math.max(1, selScale * 0.85);
        const rad = Math.max(38, 70 * effScale);
        testEntity(e.instance, t.location[0], t.location[1], t.location[2] + 0.7 * rad, rad, {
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

  // =========================================================================
  // 4e5. Block O3: Walkable Destructibles (adapted from OpenWar3 walkableHeight.ts, MIT)
  // Bridges, ramps, Dalaran thrones, and invisible platforms (DestructableData.slk walkable=1)
  // provide triangle-exact vertical deck height so units, selection rings, drag-and-drop,
  // placement ghosts, and 3D click rays land on top of bridge planks instead of the riverbed.
  // =========================================================================
  const WALKABLE_BUCKET = 128;
  const WALKABLE_CLIFF_LEVEL = 128;
  const WALKABLE_LANDING_STEP = 32;
  const WALKABLE_LANDING_REACH = 40;

  function parseMdxWalkableGeosets(input) {
    if (!input) return [];
    const bytes = input instanceof Uint8Array
      ? input
      : (input instanceof ArrayBuffer
        ? new Uint8Array(input)
        : (input.buffer ? new Uint8Array(input.buffer, input.byteOffset || 0, input.byteLength || input.length || 0) : null));
    if (!bytes || bytes.length < 12) return [];
    const tagAt = (off) => String.fromCharCode(bytes[off], bytes[off + 1], bytes[off + 2], bytes[off + 3]);
    if (tagAt(0) !== "MDLX") return [];

    const dv = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
    let version = 800;
    const geosets = [];
    let p = 4;

    while (p + 8 <= bytes.length) {
      const tag = tagAt(p);
      const chunkSize = dv.getUint32(p + 4, true);
      p += 8;
      const chunkEnd = Math.min(bytes.length, p + chunkSize);

      if (tag === "VERS" && p + 4 <= chunkEnd) {
        version = dv.getUint32(p, true);
      } else if (tag === "GEOS") {
        let gp = p;
        while (gp + 8 <= chunkEnd) {
          const geoSize = dv.getUint32(gp, true);
          if (geoSize < 8) break;
          const geoEnd = Math.min(chunkEnd, gp + geoSize);
          let cur = gp + 4;

          let vertices = null;
          let faces = null;
          let lod = -1;

          // VRTX
          if (cur + 8 <= geoEnd && tagAt(cur) === "VRTX") {
            const vCount = dv.getUint32(cur + 4, true);
            cur += 8;
            const vBytes = vCount * 12;
            if (cur + vBytes <= geoEnd) {
              const arr = new Float32Array(vCount * 3);
              for (let i = 0; i < vCount * 3; i++) {
                arr[i] = dv.getFloat32(cur + i * 4, true);
              }
              vertices = arr;
            }
            cur += vBytes;
          }
          // NRMS
          if (cur + 8 <= geoEnd && tagAt(cur) === "NRMS") {
            const nCount = dv.getUint32(cur + 4, true);
            cur += 8 + nCount * 12;
          }
          // PTYP
          if (cur + 8 <= geoEnd && tagAt(cur) === "PTYP") {
            const ptCount = dv.getUint32(cur + 4, true);
            cur += 8 + ptCount * 4;
          }
          // PCNT
          if (cur + 8 <= geoEnd && tagAt(cur) === "PCNT") {
            const pcCount = dv.getUint32(cur + 4, true);
            cur += 8 + pcCount * 4;
          }
          // PVTX
          if (cur + 8 <= geoEnd && tagAt(cur) === "PVTX") {
            const fCount = dv.getUint32(cur + 4, true);
            cur += 8;
            const fBytes = fCount * 2;
            if (cur + fBytes <= geoEnd) {
              const arr = new Uint16Array(fCount);
              for (let i = 0; i < fCount; i++) {
                arr[i] = dv.getUint16(cur + i * 2, true);
              }
              faces = arr;
            }
            cur += fBytes;
          }
          // GNDX
          if (cur + 8 <= geoEnd && tagAt(cur) === "GNDX") {
            const gCount = dv.getUint32(cur + 4, true);
            cur += 8 + gCount;
          }
          // MTGC
          if (cur + 8 <= geoEnd && tagAt(cur) === "MTGC") {
            const mgCount = dv.getUint32(cur + 4, true);
            cur += 8 + mgCount * 4;
          }
          // MATS
          if (cur + 8 <= geoEnd && tagAt(cur) === "MATS") {
            const miCount = dv.getUint32(cur + 4, true);
            cur += 8 + miCount * 4;
          }
          // materialId, selectionGroup, selectionFlags
          cur += 12;
          if (version > 800 && cur + 4 <= geoEnd) {
            lod = dv.getInt32(cur, true);
          }

          if (vertices && faces && vertices.length >= 9 && faces.length >= 3 && (lod === 0 || lod === -1)) {
            geosets.push({ vertices, faces });
          }

          gp = geoEnd;
        }
      }

      p = chunkEnd;
    }

    return geosets;
  }

  class WalkableSurface {
    constructor(geosets, at) {
      const angle = Number.isFinite(at.angle) ? at.angle : 0;
      const cos = Math.cos(angle);
      const sin = Math.sin(angle);
      const sc = at.scale || [1, 1, 1];
      const sx = Number.isFinite(sc[0]) ? sc[0] : 1;
      const sy = Number.isFinite(sc[1]) ? sc[1] : sx;
      const sz = Number.isFinite(sc[2]) ? sc[2] : sx;
      const ox = Number.isFinite(at.x) ? at.x : 0;
      const oy = Number.isFinite(at.y) ? at.y : 0;
      const oz = Number.isFinite(at.z) ? at.z : 0;

      const pts = [];
      let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;

      if (Array.isArray(geosets)) {
        for (let gIdx = 0; gIdx < geosets.length; gIdx++) {
          const g = geosets[gIdx];
          if (!g || !g.vertices || !g.faces) continue;
          const v = g.vertices;
          const f = g.faces;
          const vLen = v.length;
          for (let i = 0; i + 2 < f.length; i += 3) {
            const o0 = f[i] * 3;
            const o1 = f[i + 1] * 3;
            const o2 = f[i + 2] * 3;
            if (o0 + 2 >= vLen || o1 + 2 >= vLen || o2 + 2 >= vLen) continue;

            const m0x = v[o0] * sx, m0y = v[o0 + 1] * sy, m0z = v[o0 + 2] * sz;
            const m1x = v[o1] * sx, m1y = v[o1 + 1] * sy, m1z = v[o1 + 2] * sz;
            const m2x = v[o2] * sx, m2y = v[o2 + 1] * sy, m2z = v[o2 + 2] * sz;

            const w0x = ox + m0x * cos - m0y * sin;
            const w0y = oy + m0x * sin + m0y * cos;
            const w0z = oz + m0z;
            const w1x = ox + m1x * cos - m1y * sin;
            const w1y = oy + m1x * sin + m1y * cos;
            const w1z = oz + m1z;
            const w2x = ox + m2x * cos - m2y * sin;
            const w2y = oy + m2x * sin + m2y * cos;
            const w2z = oz + m2z;

            // Skip vertical / edge-on triangles whose XY projection area is zero
            const d = (w1y - w2y) * (w0x - w2x) + (w2x - w1x) * (w0y - w2y);
            if (d > -1e-6 && d < 1e-6) continue;

            pts.push(w0x, w0y, w0z, w1x, w1y, w1z, w2x, w2y, w2z);
            if (w0x < minX) minX = w0x; if (w0x > maxX) maxX = w0x;
            if (w1x < minX) minX = w1x; if (w1x > maxX) maxX = w1x;
            if (w2x < minX) minX = w2x; if (w2x > maxX) maxX = w2x;
            if (w0y < minY) minY = w0y; if (w0y > maxY) maxY = w0y;
            if (w1y < minY) minY = w1y; if (w1y > maxY) maxY = w1y;
            if (w2y < minY) minY = w2y; if (w2y > maxY) maxY = w2y;
          }
        }
      }

      this.tri = new Float64Array(pts);
      this.triangleCount = pts.length / 9;
      this.minX = minX;
      this.minY = minY;
      this.maxX = maxX;
      this.maxY = maxY;
      this._level = undefined;

      if (!Number.isFinite(minX) || this.triangleCount === 0) {
        this.cols = 0;
        this.rows = 0;
        this.buckets = [];
        return;
      }

      this.cols = Math.max(1, Math.ceil((maxX - minX) / WALKABLE_BUCKET));
      this.rows = Math.max(1, Math.ceil((maxY - minY) / WALKABLE_BUCKET));
      this.buckets = Array.from({ length: this.cols * this.rows }, () => []);

      for (let t = 0; t < this.tri.length; t += 9) {
        const tminX = Math.min(this.tri[t], this.tri[t + 3], this.tri[t + 6]);
        const tmaxX = Math.max(this.tri[t], this.tri[t + 3], this.tri[t + 6]);
        const tminY = Math.min(this.tri[t + 1], this.tri[t + 4], this.tri[t + 7]);
        const tmaxY = Math.max(this.tri[t + 1], this.tri[t + 4], this.tri[t + 7]);
        const c0 = this._col(tminX), c1 = this._col(tmaxX);
        const r0 = this._row(tminY), r1 = this._row(tmaxY);
        for (let r = r0; r <= r1; r++) {
          const rowOff = r * this.cols;
          for (let c = c0; c <= c1; c++) {
            this.buckets[rowOff + c].push(t);
          }
        }
      }
    }

    _col(x) {
      const c = Math.floor((x - this.minX) / WALKABLE_BUCKET);
      return c < 0 ? 0 : (c >= this.cols ? this.cols - 1 : c);
    }

    _row(y) {
      const r = Math.floor((y - this.minY) / WALKABLE_BUCKET);
      return r < 0 ? 0 : (r >= this.rows ? this.rows - 1 : r);
    }

    heightAt(x, y) {
      if (this.triangleCount === 0 || x < this.minX || x > this.maxX || y < this.minY || y > this.maxY) {
        return -Infinity;
      }
      const bucket = this.buckets[this._row(y) * this.cols + this._col(x)];
      if (!bucket || bucket.length === 0) return -Infinity;
      const tri = this.tri;
      let best = -Infinity;

      for (let i = 0; i < bucket.length; i++) {
        const t = bucket[i];
        const ax = tri[t], ay = tri[t + 1], az = tri[t + 2];
        const bx = tri[t + 3], by = tri[t + 4], bz = tri[t + 5];
        const cx = tri[t + 6], cy = tri[t + 7], cz = tri[t + 8];
        const d = (by - cy) * (ax - cx) + (cx - bx) * (ay - cy);
        if (d > -1e-6 && d < 1e-6) continue;
        const l1 = ((by - cy) * (x - cx) + (cx - bx) * (y - cy)) / d;
        if (l1 < -1e-6 || l1 > 1 + 1e-6) continue;
        const l2 = ((cy - ay) * (x - cx) + (ax - cx) * (y - cy)) / d;
        if (l2 < -1e-6 || l2 > 1 + 1e-6) continue;
        const l3 = 1 - l1 - l2;
        if (l3 < -1e-6 || l3 > 1 + 1e-6) continue;
        const z = l1 * az + l2 * bz + l3 * cz;
        if (z > best) best = z;
      }
      return best;
    }

    levelOn(ground, cliff) {
      if (this._level !== undefined) return this._level;
      let best = -Infinity;
      for (let y = this.minY; y <= this.maxY; y += WALKABLE_LANDING_STEP) {
        for (let x = this.minX; x <= this.maxX; x += WALKABLE_LANDING_STEP) {
          const z = this.heightAt(x, y);
          if (z === -Infinity) continue;
          if (Math.abs(z - ground(x, y)) <= WALKABLE_LANDING_REACH) {
            const c = cliff(x, y);
            if (c > best) best = c;
          }
        }
      }
      if (best === -Infinity) {
        const cx = (this.minX + this.maxX) * 0.5;
        const cy = (this.minY + this.maxY) * 0.5;
        const z = this.heightAt(cx, cy);
        const up = z === -Infinity ? 0 : Math.max(0, Math.round((z - ground(cx, cy)) / WALKABLE_CLIFF_LEVEL));
        best = Math.round(cliff(cx, cy) / WALKABLE_CLIFF_LEVEL) * WALKABLE_CLIFF_LEVEL + up * WALKABLE_CLIFF_LEVEL;
      }
      this._level = best;
      return best;
    }
  }

  class WalkableSurfaces {
    constructor() {
      this._byId = new Map();
      this._list = [];
      this.minX = Infinity;
      this.minY = Infinity;
      this.maxX = -Infinity;
      this.maxY = -Infinity;
      this.totalTriangles = 0;
    }

    get count() {
      return this._list.length;
    }

    has(destId) {
      return this._byId.has(destId);
    }

    get(destId) {
      return this._byId.get(destId) || null;
    }

    _rebuildIndex() {
      this._list = Array.from(this._byId.values());
      let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
      let tris = 0;
      for (let i = 0; i < this._list.length; i++) {
        const s = this._list[i];
        if (s.minX < minX) minX = s.minX;
        if (s.minY < minY) minY = s.minY;
        if (s.maxX > maxX) maxX = s.maxX;
        if (s.maxY > maxY) maxY = s.maxY;
        tris += s.triangleCount;
      }
      this.minX = minX;
      this.minY = minY;
      this.maxX = maxX;
      this.maxY = maxY;
      this.totalTriangles = tris;
    }

    add(destId, geosets, at) {
      if (this._byId.has(destId)) return this._byId.get(destId);
      return this.set(destId, geosets, at);
    }

    set(destId, geosets, at) {
      const surface = new WalkableSurface(geosets, at);
      if (surface.triangleCount > 0 && Number.isFinite(surface.minX)) {
        this._byId.set(destId, surface);
        this._rebuildIndex();
        return surface;
      }
      if (this._byId.delete(destId)) {
        this._rebuildIndex();
      }
      return null;
    }

    remove(destId) {
      const prev = this._byId.get(destId) || null;
      if (prev) {
        this._byId.delete(destId);
        this._rebuildIndex();
      }
      return prev;
    }

    clear() {
      this._byId.clear();
      this._list.length = 0;
      this.minX = Infinity;
      this.minY = Infinity;
      this.maxX = -Infinity;
      this.maxY = -Infinity;
      this.totalTriangles = 0;
    }

    heightAt(x, y) {
      const list = this._list;
      if (list.length === 0 || x < this.minX || x > this.maxX || y < this.minY || y > this.maxY) {
        return -Infinity;
      }
      let best = -Infinity;
      for (let i = 0; i < list.length; i++) {
        const z = list[i].heightAt(x, y);
        if (z > best) best = z;
      }
      return best;
    }

    levelAt(x, y, ground, cliff) {
      let level = cliff(x, y);
      const list = this._list;
      if (list.length === 0 || x < this.minX || x > this.maxX || y < this.minY || y > this.maxY) {
        return level;
      }
      let floor;
      for (let i = 0; i < list.length; i++) {
        const s = list[i];
        const z = s.heightAt(x, y);
        if (z === -Infinity) continue;
        if (floor === undefined) floor = ground(x, y);
        if (z <= floor) continue;
        const on = s.levelOn(ground, cliff);
        if (on > level) level = on;
      }
      return level;
    }

    getStats() {
      return {
        count: this._list.length,
        triangles: this.totalTriangles
      };
    }
  }

  window.W3StudioParseMdxWalkableGeosets = parseMdxWalkableGeosets;
  window.W3StudioWalkableSurfaces = WalkableSurfaces;

  function ensureWalkableSurfaces(map) {
    if (!map._w3sWalkableSurfaces) {
      map._w3sWalkableSurfaces = new WalkableSurfaces();
    }
    if (!map._w3sWalkableMeshCache) {
      map._w3sWalkableMeshCache = new Map();
    }
    return map._w3sWalkableSurfaces;
  }

  function resolveDoodadWalkableModelPath(map, doodadObj) {
    if (!map || !doodadObj || !doodadObj.dooDoodad) return "";
    const doo = doodadObj.dooDoodad;
    const overrides = (map.viewer && map.viewer._w3sObjectOverrides) || window._w3sObjectOverrides || null;
    const ov = findClientObjectOverride(overrides, doo.id);
    const row = doodadObj.row || (map.doodadsData && getRowCaseInsensitive(map.doodadsData, doo.id));
    let rawFile = (ov && (ov.ModelPath || ov.modelPath)) || (row && readSlkStr(row, "file")) || "";
    rawFile = normalizeAssetPath(rawFile);
    if (!rawFile) return "";
    if (/\.mdl$/i.test(rawFile)) rawFile = rawFile.slice(0, -4);
    if (/\.mdx$/i.test(rawFile)) rawFile = rawFile.slice(0, -4);

    const numVar = (ov && typeof (ov.NumVar ?? ov.numVar) === "number")
      ? (ov.NumVar ?? ov.numVar)
      : (row ? (readSlkNum(row, "numVar") || 1) : 1);
    const baseMdx = rawFile + ".mdx";
    const varMdx = numVar > 1
      ? (rawFile + Math.max(0, Math.min((doo.variation || 0) | 0, Math.max(0, (numVar | 0) - 1))) + ".mdx")
      : baseMdx;

    if (map.map && typeof map.map.get === "function") {
      const mVar = map.map.get(varMdx);
      if (mVar) return mVar.name || varMdx;
      const mBase = map.map.get(baseMdx);
      if (mBase) return mBase.name || baseMdx;
    }
    return varMdx;
  }

  function isDoodadWalkableActive(map, doodadObj) {
    if (!map || !doodadObj || !doodadObj.dooDoodad) return false;
    const doo = doodadObj.dooDoodad;
    if (doo.flags === 0 || doo.life === 0) return false;
    const spec = typeof map.getEntityPathingSpec === "function"
      ? map.getEntityPathingSpec("doodad", doo.id)
      : null;
    return !!(spec && spec.walkable);
  }

  function loadWalkableGeosetsForPath(map, modelPath) {
    ensureWalkableSurfaces(map);
    const key = normalizeAssetPath(modelPath).toLowerCase();
    if (!key) return Promise.resolve([]);
    if (map._w3sWalkableMeshCache.has(key)) {
      return map._w3sWalkableMeshCache.get(key);
    }

    const promise = (async () => {
      try {
        let bytes = null;
        if (map.map && typeof map.map.get === "function") {
          const entry = map.map.get(modelPath) || map.map.get(modelPath.replace(/\//g, "\\"));
          if (entry && typeof entry.bytes === "function") {
            bytes = entry.bytes();
          }
        }
        if (!bytes && typeof fetch === "function") {
          const url = "https://w3studio.local/mpq/" + modelPath.replace(/\\/g, "/");
          const resp = await fetch(url);
          if (resp && resp.ok) {
            bytes = new Uint8Array(await resp.arrayBuffer());
          }
        }
        if (!bytes || bytes.length < 12) return [];
        const geosets = parseMdxWalkableGeosets(bytes);
        if (geosets.length > 0) return geosets;
        // Fallback for text MDL walkable models if ModelViewer.parsers.mdlx.Model is present
        if (window.ModelViewer && window.ModelViewer.parsers && window.ModelViewer.parsers.mdlx && window.ModelViewer.parsers.mdlx.Model) {
          try {
            const parsed = new window.ModelViewer.parsers.mdlx.Model();
            parsed.load(bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength));
            return (parsed.geosets || [])
              .filter((g) => g && g.vertices && g.faces && (g.lod === 0 || g.lod === -1 || g.lod === undefined))
              .map((g) => ({ vertices: g.vertices, faces: g.faces }));
          } catch {}
        }
        return [];
      } catch (err) {
        console.debug("[W3Studio Fixes] Walkable MDX geometry load skipped:", modelPath, err);
        return [];
      }
    })();

    map._w3sWalkableMeshCache.set(key, promise);
    return promise;
  }

  function regroundUnitsOverBox(map, box) {
    if (!map || !box || !Array.isArray(map.units) || map.units.length === 0 || typeof map.heightAt !== "function") {
      return;
    }
    const minX = box.minX - 64;
    const maxX = box.maxX + 64;
    const minY = box.minY - 64;
    const maxY = box.maxY + 64;
    let moved = false;

    for (let i = 0; i < map.units.length; i++) {
      const u = map.units[i];
      if (!u || !u.dooUnit || !u.dooUnit.location) continue;
      const loc = u.dooUnit.location;
      const ux = loc[0], uy = loc[1];
      if (ux < minX || ux > maxX || uy < minY || uy > maxY) continue;
      const newZ = map.heightAt(ux, uy);
      if (Math.abs((loc[2] || 0) - newZ) > 0.25) {
        loc[2] = newZ;
        if (typeof u.applyTransform === "function") {
          u.applyTransform(ux, uy, newZ, u.dooUnit.angle, u.dooUnit.scale[0] || 1);
        } else if (u.instance && typeof u.instance.setLocation === "function") {
          u.instance.setLocation([ux, uy, newZ + (u.moveHeight || 0)]);
        }
        moved = true;
      }
    }

    if (moved && typeof window._w3sPulseRender === "function") {
      window._w3sPulseRender(30);
    }
  }

  function syncWalkableSurfaceForDoodad(map, doodadObj) {
    if (!map || map._w3sDead || !doodadObj || !doodadObj.dooDoodad) return;
    const surfaces = ensureWalkableSurfaces(map);
    const doo = doodadObj.dooDoodad;
    const destId = doodadObj.creationNumber !== undefined
      ? doodadObj.creationNumber
      : (doo.editorId !== undefined ? doo.editorId : doodadObj);

    if (!isDoodadWalkableActive(map, doodadObj)) {
      const removed = surfaces.remove(destId);
      if (removed) regroundUnitsOverBox(map, removed);
      return;
    }

    const modelPath = resolveDoodadWalkableModelPath(map, doodadObj);
    if (!modelPath) return;

    const placement = {
      x: doo.location[0] || 0,
      y: doo.location[1] || 0,
      z: doo.location[2] || 0,
      angle: doo.angle || 0,
      scale: [
        (doo.scale && doo.scale[0]) || 1,
        (doo.scale && doo.scale[1]) || (doo.scale && doo.scale[0]) || 1,
        (doo.scale && doo.scale[2]) || (doo.scale && doo.scale[0]) || 1
      ]
    };
    const token = (doodadObj._w3sWalkToken || 0) + 1;
    doodadObj._w3sWalkToken = token;

    loadWalkableGeosetsForPath(map, modelPath).then((geosets) => {
      if (map._w3sDead || doodadObj._w3sWalkToken !== token) return;
      if (!isDoodadWalkableActive(map, doodadObj)) {
        const removed = surfaces.remove(destId);
        if (removed) regroundUnitsOverBox(map, removed);
        return;
      }
      const prev = surfaces.get(destId);
      const next = surfaces.set(destId, geosets, placement);
      if (prev) regroundUnitsOverBox(map, prev);
      if (next) regroundUnitsOverBox(map, next);
    });
  }

  const origHeightAt = proto.heightAt;
  if (typeof origHeightAt === "function") {
    proto.terrainHeightAt = origHeightAt;
    proto.walkableHeightAt = function (x, y) {
      const ws = this._w3sWalkableSurfaces;
      return ws && ws.count > 0 ? ws.heightAt(x, y) : -Infinity;
    };
    proto.heightAt = function (x, y) {
      const groundZ = origHeightAt.call(this, x, y);
      const ws = this._w3sWalkableSurfaces;
      if (!ws || ws.count === 0) return groundZ;
      const deckZ = ws.heightAt(x, y);
      return deckZ > groundZ ? deckZ : groundZ;
    };
  }

  const origLoadDoodads = proto.loadDoodadsAndDestructibles;
  proto.loadDoodadsAndDestructibles = function () {
    ensureWalkableSurfaces(this);
    if (!this._w3sDoodadsHooked && Array.isArray(this.doodads)) {
      this._w3sDoodadsHooked = true;
      const self = this;
      const origPushD = this.doodads.push.bind(this.doodads);
      this.doodads.push = function (...items) {
        const curOverrides = (self.viewer && self.viewer._w3sObjectOverrides) || window._w3sObjectOverrides || null;
        for (const item of items) {
          if (item && self._w3sPendingLiveDoodads && self._w3sPendingLiveDoodads.has(item.creationNumber)) {
            item._w3sLiveShadowDirty = true;
            self._w3sPendingLiveDoodads.delete(item.creationNumber);
          }
          applyLiveObjectOverrideToDoodad(self, item, curOverrides);
        }
        const res = origPushD(...items);
        for (const item of items) {
          syncWalkableSurfaceForDoodad(self, item);
        }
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
          if (item && self._w3sPendingLiveUnits && self._w3sPendingLiveUnits.has(item.creationNumber)) {
            item._w3sLiveShadowDirty = true;
            self._w3sPendingLiveUnits.delete(item.creationNumber);
          }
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
    if (spec && typeof spec.creationNumber === "number") {
      if (!this._w3sPendingLiveUnits) this._w3sPendingLiveUnits = new Set();
      this._w3sPendingLiveUnits.add(spec.creationNumber);
    }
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
      existing._w3sLiveShadowDirty = true;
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
    if (spec && typeof spec.creationNumber === "number") {
      if (!this._w3sPendingLiveDoodads) this._w3sPendingLiveDoodads = new Set();
      this._w3sPendingLiveDoodads.add(spec.creationNumber);
    }
    const res = origAddLiveDoodad ? origAddLiveDoodad.apply(this, arguments) : undefined;
    if (spec) {
      const loc = [spec.x, spec.y, spec.z || 0];
      rebuildDynamicUnitShadowDecals(this);
      const box = snapshotEntityFootprint(this, "doodad", spec.id, loc);
      if (box) this.syncLiveWpmBox(box, null);
      if (Array.isArray(this.doodads) && spec.creationNumber !== undefined) {
        const added = this.doodads.find((d) => d && d.creationNumber === spec.creationNumber);
        if (added) syncWalkableSurfaceForDoodad(this, added);
      }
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
      existing._w3sLiveShadowDirty = true;
      const curOverrides = (this.viewer && this.viewer._w3sObjectOverrides) || window._w3sObjectOverrides || null;
      const ov = findClientObjectOverride(curOverrides, existing.dooDoodad.id);
      const row = existing.row || getRowCaseInsensitive(this.doodadsData, existing.dooDoodad.id);
      applyDoodadVisualOverrides(this, existing, ov, row);
      const newLoc = existing.dooDoodad.location;
      rebuildDynamicUnitShadowDecals(this);
      const oldBox = oldDoo ? snapshotEntityFootprint(this, "doodad", oldDoo.id, [oldDoo.x, oldDoo.y, 0]) : null;
      const newBox = snapshotEntityFootprint(this, "doodad", existing.dooDoodad.id, newLoc);
      this.syncLiveWpmBox(oldBox, newBox);
      syncWalkableSurfaceForDoodad(this, existing);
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
          const ghostIsBldg = !!(spec && spec.isBuilding);
          const ghostEffProps = resolveEffectiveUnitAnimProps(spec && spec.rawcode, animProps, ghostIsBldg, "", model.sequences);
          let seqIdx = pickRequiredStandSequenceIndex(model.sequences, ghostEffProps);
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
      if (this._w3sWalkableSurfaces) {
        const removed = this._w3sWalkableSurfaces.remove(creationNumber);
        if (removed) regroundUnitsOverBox(this, removed);
      }
    }
    return res;
  };

  proto.renderSplats = function () {
    if (!this.terrainReady || !this.heightMap || !this._w3sSplatBatches || this._w3sSplatBatches.size === 0) return;
    const shader = this.viewer.splatShader;
    if (!shader) return;

    const gl = this.viewer.gl;
    const tracker = installGlPipelineStateTracker(gl);
    const savedState = tracker ? tracker.save() : null;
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

    if (tracker && savedState) {
      tracker.restore(savedState);
    } else {
      gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
      gl.disable(gl.POLYGON_OFFSET_FILL);
      gl.depthMask(true);
    }
  };

  const origRenderShadows = proto.renderShadows;
  proto.renderShadows = function () {
    this.renderSplats();
    const vo = this._w3sViewOpts;
    if (vo && vo.showShadows === false) {
      return;
    }
    const gl = this.viewer.gl;
    gl.disable(gl.CULL_FACE);
    gl.enable(gl.DEPTH_TEST);
    gl.enable(gl.POLYGON_OFFSET_FILL);
    gl.polygonOffset(-2, -2);
    // Ensure NPOT building/unit shadow BLPs (e.g. 9x9, 13x13, 18x18) use CLAMP_TO_EDGE + LINEAR in WebGL 1
    if (this.shadowBatches) {
      for (const batch of this.shadowBatches.values()) {
        const tex = batch && batch.texture;
        if (tex && tex.webglResource && !tex._w3sShadowTexConfigured) {
          tex._w3sShadowTexConfigured = true;
          gl.activeTexture(gl.TEXTURE1);
          gl.bindTexture(gl.TEXTURE_2D, tex.webglResource);
          gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
          gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
          gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
          gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
        }
      }
    }
    if (this.viewer.shadowShader && this.viewer.shadowShader.uniforms) {
      this.viewer.webgl.useShader(this.viewer.shadowShader);
      setFogUniforms(gl, this.viewer.shadowShader.uniforms, this._w3sVisuals && this._w3sVisuals.fog);
    }
    origRenderShadows.apply(this, arguments);
    gl.disable(gl.POLYGON_OFFSET_FILL);
  };

  const origRender = proto.render;
  proto.render = function () {
    if (!this.anyReady) return;
    const ws = this.worldScene;
    const sky = this._w3sSkyDome;
    const vo = this._w3sViewOpts;
    const showSky = !vo || vo.showSky !== false;
    const showFog = !vo || vo.showFog !== false;
    if (ws && ws.color && ws.color.length >= 4) {
      const fog = showFog ? (this._w3sVisuals && this._w3sVisuals.fog) : null;
      if (showSky && sky && sky.active) {
        ws.color[0] = 0.05; ws.color[1] = 0.05; ws.color[2] = 0.07; ws.color[3] = 1;
      } else if (fog && Array.isArray(fog.color) && fog.color.length >= 3) {
        ws.color[0] = fog.color[0]; ws.color[1] = fog.color[1]; ws.color[2] = fog.color[2]; ws.color[3] = 1;
      } else {
        ws.color[0] = 0.07; ws.color[1] = 0.08; ws.color[2] = 0.10; ws.color[3] = 1;
      }
    }
    if (showSky && sky && sky.active && ws) {
      ws.startFrame();
      sky.renderBehind();
      this.renderGround();
      this.renderCliffs();
      this.renderShadows();
      this.renderPathingOverlay3D();
      ws.renderOpaque();
      this.renderWater();
      ws.renderTranslucent();
      this.renderWeather3D();
      return;
    }
    if (typeof origRender === "function") {
      const r = origRender.apply(this, arguments);
      this.renderPathingOverlay3D();
      this.renderWeather3D();
      return r;
    }
  };

  const origDie = proto.die;
  proto.die = function () {
    this._w3sDead = true;
    if (this._w3sPathingOverlay3D) {
      try { this._w3sPathingOverlay3D.dispose(); } catch {}
      this._w3sPathingOverlay3D = null;
    }
    if (this._w3sWeather3D) {
      try { this._w3sWeather3D.dispose(); } catch {}
      this._w3sWeather3D = null;
    }
    if (this._w3sGroundHeightMap && this.viewer && this.viewer.gl) {
      try { this.viewer.gl.deleteTexture(this._w3sGroundHeightMap); } catch {}
      this._w3sGroundHeightMap = null;
    }
    if (this._w3sSkyDome) {
      try { this._w3sSkyDome.dispose(); } catch {}
      this._w3sSkyDome = null;
    }
    if (this._w3sWalkableSurfaces) {
      this._w3sWalkableSurfaces.clear();
    }
    if (this._w3sWalkableMeshCache instanceof Map) {
      this._w3sWalkableMeshCache.clear();
    }
    if (this._w3sCamHeightTimer) {
      clearTimeout(this._w3sCamHeightTimer);
      this._w3sCamHeightTimer = 0;
    }
    this._w3sCameraHeightField = null;
    clearShorelineInstances(this);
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

  // =========================================================================
  // 4e6. Block O4: Terrain-Aware Camera Height Field (adapted from OpenWar3 cameraHeight.ts, MIT)
  // WC3's camera focus rides a separable Gaussian blur (sigma = 4 cells = 512 world units) of
  // terrain corner heights so panning smoothly glides over cliffs, ponds, and riverbeds.
  // =========================================================================
  const CAMERA_HEIGHT_SIGMA = 4;

  class CameraHeightField {
    constructor(corners, cols, rows, centerOffset, effectiveLayers, sigma) {
      this.w = Math.max(0, (cols | 0) + 1);
      this.h = Math.max(0, (rows | 0) + 1);
      this.ox = (centerOffset && centerOffset[0]) || 0;
      this.oy = (centerOffset && centerOffset[1]) || 0;
      this.sigma = Number.isFinite(sigma) && sigma > 0 ? sigma : CAMERA_HEIGHT_SIGMA;
      this.z = new Float32Array(this.w * this.h);
      if (this.w < 2 || this.h < 2 || !corners) return;

      const raw = new Float32Array(this.w * this.h);
      for (let y = 0; y < this.h; y++) {
        const row = corners[y];
        const eRow = effectiveLayers && effectiveLayers[y];
        if (!row) continue;
        const base = y * this.w;
        for (let x = 0; x < this.w; x++) {
          const c = row[x];
          if (!c) continue;
          const effL = (eRow && eRow[x] !== undefined) ? eRow[x] : c.layerHeight;
          raw[base + x] = (c.groundHeight + effL - 2) * 128;
        }
      }

      const r = Math.ceil(this.sigma * 3);
      const k = new Float32Array(2 * r + 1);
      const twoSigSq = 2 * this.sigma * this.sigma;
      for (let i = -r; i <= r; i++) {
        k[i + r] = Math.exp(-(i * i) / twoSigSq);
      }

      const w = this.w, h = this.h;
      const horiz = new Float32Array(w * h);
      for (let y = 0; y < h; y++) {
        const rowOff = y * w;
        for (let x = 0; x < w; x++) {
          let sum = 0, norm = 0;
          const x0 = Math.max(0, x - r);
          const x1 = Math.min(w - 1, x + r);
          for (let sx = x0; sx <= x1; sx++) {
            const wt = k[sx - x + r];
            sum += raw[rowOff + sx] * wt;
            norm += wt;
          }
          horiz[rowOff + x] = norm > 0 ? sum / norm : raw[rowOff + x];
        }
      }

      const out = this.z;
      for (let y = 0; y < h; y++) {
        const y0 = Math.max(0, y - r);
        const y1 = Math.min(h - 1, y + r);
        const rowOff = y * w;
        for (let x = 0; x < w; x++) {
          let sum = 0, norm = 0;
          for (let sy = y0; sy <= y1; sy++) {
            const wt = k[sy - y + r];
            sum += horiz[sy * w + x] * wt;
            norm += wt;
          }
          out[rowOff + x] = norm > 0 ? sum / norm : horiz[rowOff + x];
        }
      }
    }

    heightAt(x, y) {
      if (this.w < 2 || this.h < 2) return 0;
      const fx = Math.min(Math.max((x - this.ox) / 128, 0), this.w - 1);
      const fy = Math.min(Math.max((y - this.oy) / 128, 0), this.h - 1);
      const x0 = Math.min(Math.floor(fx), this.w - 2);
      const y0 = Math.min(Math.floor(fy), this.h - 2);
      const tx = fx - x0;
      const ty = fy - y0;
      const z = this.z;
      const w = this.w;
      const r0 = y0 * w + x0;
      const r1 = (y0 + 1) * w + x0;
      const a = z[r0] * (1 - tx) + z[r0 + 1] * tx;
      const b = z[r1] * (1 - tx) + z[r1 + 1] * tx;
      return a * (1 - ty) + b * ty;
    }
  }

  window.W3StudioCameraHeightField = CameraHeightField;

  function initCameraHeightFieldForMap(map) {
    if (!map || !map.corners || !map.columns || !map.rows) return;
    map._w3sCameraHeightField = new CameraHeightField(
      map.corners,
      map.columns,
      map.rows,
      map.centerOffset,
      map.effectiveLayers,
      CAMERA_HEIGHT_SIGMA
    );
  }

  function scheduleCameraHeightFieldRebuild(map) {
    if (!map || map._w3sDead) return;
    if (map._w3sCamHeightTimer) clearTimeout(map._w3sCamHeightTimer);
    map._w3sCamHeightTimer = setTimeout(() => {
      map._w3sCamHeightTimer = 0;
      if (!map._w3sDead) initCameraHeightFieldForMap(map);
    }, 160);
  }

  proto.cameraHeightAt = function (x, y) {
    const field = this._w3sCameraHeightField;
    const smoothZ = field
      ? field.heightAt(x, y)
      : (typeof this.terrainHeightAt === "function"
        ? this.terrainHeightAt(x, y)
        : (typeof this.heightAt === "function" ? this.heightAt(x, y) : 0));
    const ws = this._w3sWalkableSurfaces;
    if (ws && ws.count > 0) {
      const deckZ = ws.heightAt(x, y);
      if (deckZ > smoothZ) return deckZ;
    }
    return smoothZ;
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
    const res = await origReloadW3eTerrain.apply(this, arguments);
    initTerrainCullerForMap(this);
    syncGroundHeightMapWithRaw(this);
    initCameraHeightFieldForMap(this);
    // Block O2: refresh live Boundary/Unplayable Area mask, stamped building/tree shadows & shoreline waves after W3E reload
    this._w3sShadowWorkBuf = null;
    applyBoundaryToShadowMap(this);
    scheduleRebuildShadowDecals(this);
    refreshShorelineInstances(this);
    return res;
  };

  // Block O1 + O2 + O4 + F1: Keep culling bounds, RAW heightMap, Boundary shadow mask, shorelines, doodad slopes & camera height field in sync
  if (typeof proto.patchW3eCorners === "function") {
    const origPatchW3eCorners = proto.patchW3eCorners;
    proto.patchW3eCorners = function (patches, minX, maxX, minY, maxY, cliffsChanged) {
      const res = origPatchW3eCorners.apply(this, arguments);
      if (this._w3sTerrainCull) {
        if (Number.isFinite(minX) && Number.isFinite(maxX) && Number.isFinite(minY) && Number.isFinite(maxY)) {
          this._w3sTerrainCull.updateRegion(minX, maxX, minY, maxY, this.corners);
        } else {
          this._w3sTerrainCull.rebuildAllBoxes(this.corners, this.waterHeightOffset || 0);
        }
      }
      let touchedBoundary = false;
      let touchedWater = !!cliffsChanged;
      let touchedHeight = !!cliffsChanged;
      if (Array.isArray(patches)) {
        for (let i = 0; i < patches.length; i++) {
          const p = patches[i];
          if (!p) continue;
          if (p.boundary !== undefined || p.mapEdge !== undefined || p.flags !== undefined) touchedBoundary = true;
          if (p.water !== undefined || p.waterHeight !== undefined || p.layerHeight !== undefined) touchedWater = true;
          if (p.groundHeight !== undefined || p.layerHeight !== undefined) touchedHeight = true;
        }
      }
      if (touchedBoundary) {
        applyBoundaryToShadowMap(this, minX, maxX, minY, maxY);
      }
      if (touchedWater) {
        scheduleShorelineRebuild(this);
      }
      if (touchedHeight) {
        syncGroundHeightMapWithRaw(this);
        scheduleCameraHeightFieldRebuild(this);
        refreshDoodadSlopesInCellBox(this, minX, maxX, minY, maxY);
      }
      return res;
    };
  }

  const origUpdate = proto.update;
  proto.update = function (dtMs) {
    const curOverrides = (this.viewer && this.viewer._w3sObjectOverrides) || window._w3sObjectOverrides || null;
    if (this._w3sLastAnimOverridesRef !== curOverrides) {
      this.applyLiveObjectOverrides(curOverrides);
    }
    const safeDtMs = (typeof dtMs === "number" && Number.isFinite(dtMs) && dtMs > 0)
      ? Math.min(100, dtMs)
      : ((this.viewer && Number.isFinite(this.viewer._w3sLastDtSec)) ? (this.viewer._w3sLastDtSec * 1000) : (1000 / 60));
    const dtSec = safeDtMs / 1000;
    const prevWaterIdx = this.waterIndex;
    origUpdate.apply(this, arguments);
    if (this.anyReady && this.waterTextures && this.waterTextures.length > 0 && typeof prevWaterIdx === "number") {
      const dtRatio = safeDtMs / (1000 / 60);
      const nextIdx = (prevWaterIdx + (this.waterIncreasePerFrame || 0) * dtRatio) % this.waterTextures.length;
      this.waterIndex = nextIdx < 0 ? nextIdx + this.waterTextures.length : nextIdx;
    }
    if (this.anyReady) {
      if (this._w3sSkyDome && this._w3sSkyDome.active && this.worldScene && this.worldScene.camera) {
        this._w3sSkyDome.follow(this.worldScene.camera);
      }
      if (this._w3sShoreRecords && this._w3sShoreRecords.length > 0) {
        updateShorelineVisibility(this);
      }
      if (this._w3sWeather3D && this._w3sShowWeather !== false) {
        this.updateWeather3D(dtSec);
      }
    }
    if (this.anyReady && this._waterUvOffset && this._waterScrollRate) {
      this._waterUvOffset[0] = (this._waterUvOffset[0] + this._waterScrollRate[0] * dtSec) % 1.0;
      this._waterUvOffset[1] = (this._waterUvOffset[1] + this._waterScrollRate[1] * dtSec) % 1.0;
    }
  };

  // =========================================================================
  // Block F1 Helpers:
  //  - RAW + FINAL ground height texture (LUMINANCE_ALPHA FLOAT)
  //  - Doodad world-axis scaling & authentic maxPitch/maxRoll slope alignment
  //  - Authentic 3D GPU Weather Emitter driven by TerrainArt\Weather.slk
  // =========================================================================
  function syncGroundHeightMapWithRaw(map) {
    if (!map || !map.viewer || !map.viewer.gl || !map.mapSize) return;
    const w = map.mapSize[0] | 0;
    const h = map.mapSize[1] | 0;
    const rawArr = map.cachedCliffHeights;
    const finArr = map.cachedCornerHeights;
    if (w <= 0 || h <= 0 || !rawArr || !finArr || rawArr.length < w * h || finArr.length < w * h) return;

    const count = w * h;
    if (!map._w3sGroundHeightPacked || map._w3sGroundHeightPacked.length !== count * 2) {
      map._w3sGroundHeightPacked = new Float32Array(count * 2);
    }
    const packed = map._w3sGroundHeightPacked;
    for (let i = 0; i < count; i++) {
      packed[i * 2] = rawArr[i];
      packed[i * 2 + 1] = finArr[i];
    }

    const gl = map.viewer.gl;
    if (!map._w3sGroundHeightMap) {
      map._w3sGroundHeightMap = gl.createTexture();
    }
    gl.bindTexture(gl.TEXTURE_2D, map._w3sGroundHeightMap);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.NEAREST);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.NEAREST);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.LUMINANCE_ALPHA, w, h, 0, gl.LUMINANCE_ALPHA, gl.FLOAT, packed);
  }

  function computeWorldAxisScale(sx, sy, sz, angleRad) {
    const x = Number.isFinite(sx) ? sx : 1;
    const y = Number.isFinite(sy) ? sy : 1;
    const z = Number.isFinite(sz) ? sz : 1;
    if (Math.abs(x - y) < 1e-6) return [x, y, z];
    const theta = Number.isFinite(angleRad) ? angleRad : 0;
    const c = Math.cos(theta);
    const s = Math.sin(theta);
    return [Math.hypot(x * c, y * s), Math.hypot(x * s, y * c), z];
  }

  function readDoodadTiltParam(ov, row, fieldName) {
    const pascal = fieldName[0].toUpperCase() + fieldName.slice(1);
    if (ov && typeof (ov[pascal] ?? ov[fieldName]) === "number" && Number.isFinite(ov[pascal] ?? ov[fieldName])) {
      return ov[pascal] ?? ov[fieldName];
    }
    if (row) {
      const s = readSlkStr(row, fieldName);
      if (s !== "" && s !== "-" && s !== "_") {
        const n = Number(s);
        if (Number.isFinite(n)) return n;
      }
    }
    return 0;
  }

  function sampleTerrainRawNormal(map, wx, wy) {
    if (!map || !map.mapSize || !map.centerOffset || !map.cachedCliffHeights) {
      return [0, 0, 1];
    }
    const w = map.mapSize[0] | 0;
    const h = map.mapSize[1] | 0;
    if (w < 2 || h < 2) return [0, 0, 1];
    const gx = Math.round((wx - map.centerOffset[0]) / 128);
    const gy = Math.round((wy - map.centerOffset[1]) / 128);
    const cx = Math.max(0, Math.min(w - 1, gx));
    const cy = Math.max(0, Math.min(h - 1, gy));
    const at = (x, y) => {
      const rx = Math.max(0, Math.min(w - 1, x));
      const ry = Math.max(0, Math.min(h - 1, y));
      return map.cachedCliffHeights[ry * w + rx];
    };
    const hL = at(cx - 1, cy);
    const hR = at(cx + 1, cy);
    const hD = at(cx, cy - 1);
    const hU = at(cx, cy + 1);
    const nx = hL - hR;
    const ny = hD - hU;
    const nz = 2.0;
    const len = Math.hypot(nx, ny, nz) || 1;
    return [nx / len, ny / len, nz / len];
  }

  function mulQuat(a, b) {
    const ax = a[0], ay = a[1], az = a[2], aw = a[3];
    const bx = b[0], by = b[1], bz = b[2], bw = b[3];
    return [
      aw * bx + ax * bw + ay * bz - az * by,
      aw * by - ax * bz + ay * bw + az * bx,
      aw * bz + ax * by - ay * bx + az * bw,
      aw * bw - ax * bx - ay * by - az * bz
    ];
  }

  function computeDoodadRotationQuat(nx, ny, nz, yawRad, maxPitch, maxRoll) {
    const yaw = Number.isFinite(yawRad) ? yawRad : 0;
    const halfYaw = yaw * 0.5;
    const qYaw = [0, 0, Math.sin(halfYaw), Math.cos(halfYaw)];
    const mp = Number.isFinite(maxPitch) ? maxPitch : 0;
    const mr = Number.isFinite(maxRoll) ? maxRoll : 0;
    if (mp === 0 && mr === 0) return qYaw;

    const c = Math.cos(yaw);
    const s = Math.sin(yaw);
    const lx = nx * c + ny * s;
    const ly = -nx * s + ny * c;
    const lz = Math.max(0.001, Number.isFinite(nz) ? nz : 1);
    const terrainPitch = Math.atan2(lx, lz);
    const terrainRoll = Math.atan2(-ly, lz);

    let pitch = 0;
    if (mp < 0) pitch = mp;
    else if (mp > 0) pitch = Math.max(-mp, Math.min(mp, terrainPitch));

    let roll = 0;
    if (mr < 0) roll = mr;
    else if (mr > 0) roll = Math.max(-mr, Math.min(mr, terrainRoll));

    if (Math.abs(pitch) < 1e-6 && Math.abs(roll) < 1e-6) return qYaw;

    const hp = pitch * 0.5;
    const hr = roll * 0.5;
    const qPitch = [0, Math.sin(hp), 0, Math.cos(hp)];
    const qRoll = [Math.sin(hr), 0, 0, Math.cos(hr)];
    return mulQuat(mulQuat(qYaw, qPitch), qRoll);
  }

  function refreshDoodadSlopesInCellBox(map, minX, maxX, minY, maxY) {
    if (!map || !Array.isArray(map.doodads) || map.doodads.length === 0 || !map.centerOffset) return;
    const hasBounds = Number.isFinite(minX) && Number.isFinite(maxX) && Number.isFinite(minY) && Number.isFinite(maxY);
    const wx0 = hasBounds ? map.centerOffset[0] + (minX - 2) * 128 : -Infinity;
    const wx1 = hasBounds ? map.centerOffset[0] + (maxX + 2) * 128 : Infinity;
    const wy0 = hasBounds ? map.centerOffset[1] + (minY - 2) * 128 : -Infinity;
    const wy1 = hasBounds ? map.centerOffset[1] + (maxY + 2) * 128 : Infinity;
    const curOverrides = (map.viewer && map.viewer._w3sObjectOverrides) || window._w3sObjectOverrides || null;
    for (let i = 0; i < map.doodads.length; i++) {
      const d = map.doodads[i];
      if (!d || !d.dooDoodad || !d.dooDoodad.location) continue;
      const loc = d.dooDoodad.location;
      if (loc[0] < wx0 || loc[0] > wx1 || loc[1] < wy0 || loc[1] > wy1) continue;
      const ov = findClientObjectOverride(curOverrides, d.dooDoodad.id);
      const row = d.row || getRowCaseInsensitive(map.doodadsData, d.dooDoodad.id);
      const mp = readDoodadTiltParam(ov, row, "maxPitch");
      const mr = readDoodadTiltParam(ov, row, "maxRoll");
      if (mp > 0 || mr > 0) {
        applyDoodadVisualOverrides(map, d, ov, row);
      }
    }
  }

  if (typeof window !== "undefined") {
    window.W3StudioDoodadMath = {
      computeWorldAxisScale,
      computeDoodadRotationQuat,
      sampleTerrainRawNormal
    };
  }

  // --- Data-Driven Weather.slk Parser & GPU Particle Emitter (Zero Simulation) ---
  function parseSlkRawText(slkText) {
    // Pure SYLK parser fallback when MappedData constructor is not passed (e.g. Node.js unit tests)
    const grid = new Map();
    let curY = 1;
    let curX = 1;
    const lines = String(slkText || "").split(/\r?\n/);
    for (let i = 0; i < lines.length; i++) {
      const line = lines[i];
      if (!line || line[0] !== "C") continue;
      const parts = line.split(";");
      let val;
      for (let j = 1; j < parts.length; j++) {
        const tok = parts[j];
        if (!tok) continue;
        const ch = tok[0];
        if (ch === "Y") curY = parseInt(tok.slice(1), 10) || curY;
        else if (ch === "X") curX = parseInt(tok.slice(1), 10) || curX;
        else if (ch === "K") {
          let raw = tok.slice(1);
          if (raw.length >= 2 && raw[0] === "\"" && raw[raw.length - 1] === "\"") {
            raw = raw.slice(1, -1);
          }
          val = raw;
        }
      }
      if (val !== undefined) {
        let row = grid.get(curY);
        if (!row) { row = new Map(); grid.set(curY, row); }
        row.set(curX, val);
      }
    }
    const headerRow = grid.get(1);
    const rows = [];
    if (!headerRow) return rows;
    const headers = new Map();
    for (const [colIdx, name] of headerRow.entries()) {
      headers.set(colIdx, String(name).trim().toLowerCase());
    }
    for (const [y, rowMap] of grid.entries()) {
      if (y === 1) continue;
      const obj = {};
      for (const [colIdx, cellVal] of rowMap.entries()) {
        const key = headers.get(colIdx);
        if (key) obj[key] = cellVal;
      }
      rows.push(obj);
    }
    return rows;
  }

  function parseWeatherSlkTable(slkText, MappedDataCtor) {
    const defs = new Map();
    const defsLower = new Map();
    if (!slkText) return { exact: defs, lower: defsLower };

    const rawRows = [];
    if (typeof MappedDataCtor === "function") {
      try {
        const tbl = new MappedDataCtor();
        tbl.load(slkText);
        for (const key of Object.keys(tbl.map || {})) {
          const r = tbl.getRow(key);
          if (!r || !r.map) continue;
          rawRows.push(r.map);
        }
      } catch {}
    }
    if (rawRows.length === 0) {
      rawRows.push(...parseSlkRawText(slkText));
    }

    const strVal = (m, k) => {
      const v = m[k] !== undefined ? m[k] : m[k.toLowerCase()];
      if (v === undefined || v === null) return "";
      const s = String(v).trim();
      return (s === "" || s === "-") ? "" : s;
    };
    const numVal = (m, k, fb) => {
      const s = strVal(m, k);
      if (!s) return fb;
      const n = Number(s);
      return Number.isFinite(n) ? n : fb;
    };
    const clamp01 = (v) => (v < 0 ? 0 : v > 1 ? 1 : v);

    for (let i = 0; i < rawRows.length; i++) {
      const m = rawRows[i];
      const id = strVal(m, "effectid");
      const dir = strVal(m, "texdir");
      const file = strVal(m, "texfile");
      if (!id || !dir || !file || id.toLowerCase() === "effectid") continue;
      const amb = strVal(m, "ambientsound");
      const def = {
        id,
        texture: `${dir.replace(/\//g, "\\")}\\${file}.blp`,
        additive: numVal(m, "alphamode", 0) === 1,
        useFog: numVal(m, "usefog", 0) === 1,
        height: numVal(m, "height", 0),
        angx: numVal(m, "angx", 0),
        angy: numVal(m, "angy", 0),
        lifespan: Math.max(0.01, numVal(m, "lifespan", 1)),
        particles: Math.max(0, numVal(m, "particles", 0)),
        veloc: numVal(m, "veloc", 0),
        accel: numVal(m, "accel", 0),
        variance: numVal(m, "var", 0),
        lati: numVal(m, "lati", 0),
        head: numVal(m, "head", 0) === 1,
        tail: numVal(m, "tail", 0) === 1,
        taillen: numVal(m, "taillen", 0),
        texRows: Math.max(1, numVal(m, "texr", 1)),
        texCols: Math.max(1, numVal(m, "texc", 1)),
        uvStart: numVal(m, "huvstart", 0),
        uvMid: numVal(m, "huvmid", 0),
        uvEnd: numVal(m, "huvend", 0),
        midTime: clamp01(numVal(m, "midtime", 0.5)),
        colorStart: [numVal(m, "redstart", 255), numVal(m, "greenstart", 255), numVal(m, "bluestart", 255)],
        colorMid: [numVal(m, "redmid", 255), numVal(m, "greenmid", 255), numVal(m, "bluemid", 255)],
        colorEnd: [numVal(m, "redend", 255), numVal(m, "greenend", 255), numVal(m, "blueend", 255)],
        alphaStart: numVal(m, "alphastart", 255),
        alphaMid: numVal(m, "alphamid", 255),
        alphaEnd: numVal(m, "alphaend", 255),
        scaleStart: numVal(m, "scalestart", 1),
        scaleMid: numVal(m, "scalemid", 1),
        scaleEnd: numVal(m, "scaleend", 1),
        ambientSound: (!amb || amb === "_") ? null : amb
      };
      defs.set(id, def);
      defsLower.set(id.toLowerCase(), def);
    }
    return { exact: defs, lower: defsLower };
  }

  if (typeof window !== "undefined") {
    window.W3StudioParseWeatherSlk = parseWeatherSlkTable;
  }

  const WEATHER_VS = `
attribute vec3 aBirth;
attribute vec3 aVel;
attribute vec2 aTime;
attribute vec2 aCorner;
uniform mat4 uViewProj;
uniform float uNow;
uniform float uAccel;
uniform float uMid;
uniform vec3 uColor0;
uniform vec3 uColor1;
uniform vec3 uColor2;
uniform vec3 uAlpha;
uniform vec3 uScale;
uniform vec3 uFrame;
uniform vec2 uAtlas;
uniform float uTail;
uniform float uTailLen;
uniform vec3 uCamPos;
uniform vec3 uCamRight;
uniform vec3 uCamUp;
varying vec2 vUv;
varying vec4 vColor;
varying float v_fogDepth;

float ramp(vec3 k, float t) {
  if (t <= uMid) return k.x + (k.y - k.x) * (uMid > 0.0 ? t / uMid : 1.0);
  return k.y + (k.z - k.y) * (uMid < 1.0 ? (t - uMid) / (1.0 - uMid) : 1.0);
}

void main() {
  float age = uNow - aTime.x;
  float t = age / aTime.y;
  float alpha = ramp(uAlpha, t);
  float scale = ramp(uScale, t);
  if (age < 0.0 || age >= aTime.y || alpha <= 0.002 || scale <= 0.0) {
    gl_Position = vec4(2.0, 2.0, 2.0, 1.0);
    vUv = vec2(0.0);
    vColor = vec4(0.0);
    v_fogDepth = 0.0;
    return;
  }
  vec3 vel = aVel + vec3(0.0, 0.0, uAccel * age);
  vec3 c = aBirth + aVel * age + vec3(0.0, 0.0, 0.5 * uAccel * age * age);
  vec3 along;
  vec3 side;
  if (uTail > 0.5) {
    float sp = length(vel);
    vec3 dir = sp > 0.0 ? vel / sp : vec3(0.0);
    along = dir * (uTailLen * 0.5);
    c -= along;
    vec3 n = cross(dir, c - uCamPos);
    float nl = length(n);
    side = (nl > 0.0 ? n / nl : n) * scale;
  } else {
    along = uCamUp * scale;
    side = uCamRight * scale;
  }
  vec2 cell = vec2(1.0) / uAtlas;
  float frames = uAtlas.x * uAtlas.y;
  float f = frames > 1.0 ? clamp(floor(ramp(uFrame, t) + 0.5), 0.0, frames - 1.0) : 0.0;
  vec2 origin = vec2(mod(f, uAtlas.x), floor(f / uAtlas.x)) * cell;
  vUv = origin + cell * vec2(aCorner.x * 0.5 + 0.5, 0.5 - aCorner.y * 0.5);
  vColor = vec4(
    ramp(vec3(uColor0.r, uColor1.r, uColor2.r), t),
    ramp(vec3(uColor0.g, uColor1.g, uColor2.g), t),
    ramp(vec3(uColor0.b, uColor1.b, uColor2.b), t),
    alpha
  );
  gl_Position = uViewProj * vec4(c + side * aCorner.x + along * aCorner.y, 1.0);
  v_fogDepth = gl_Position.w;
}
`;

  const WEATHER_FS = `${GL_PREC}
uniform sampler2D uTex;
uniform float uUseFog;
varying vec2 vUv;
varying vec4 vColor;
${FOG_FS_BLOCK}
void main() {
  vec4 tex = texture2D(uTex, vUv);
  vec4 c = tex * vColor;
  if (c.a < 0.004) discard;
  if (uUseFog > 0.5) {
    c.rgb = applyW3Fog(c.rgb);
  }
  gl_FragColor = c;
}
`;

  const WEATHER_STRIDE = 8;
  const WEATHER_VERTS = 6;
  const WEATHER_CORNERS = [-1, -1, 1, -1, 1, 1, -1, -1, 1, 1, -1, 1];
  const WEATHER_MAX_PARTICLES = 18000;
  const WEATHER_CLOCK_WRAP = 2048;

  class WeatherOverlay3D {
    constructor(map) {
      this.map = map;
      this.gl = map.viewer.gl;
      const gl = this.gl;
      this.maxAttribs = gl.getParameter(gl.MAX_VERTEX_ATTRIBS) || 8;
      this.program = this._compile(WEATHER_VS, WEATHER_FS);
      this.aBirth = gl.getAttribLocation(this.program, "aBirth");
      this.aVel = gl.getAttribLocation(this.program, "aVel");
      this.aTime = gl.getAttribLocation(this.program, "aTime");
      this.aCorner = gl.getAttribLocation(this.program, "aCorner");
      this.u = {};
      for (const name of [
        "uViewProj", "uTex", "uNow", "uAccel", "uMid",
        "uColor0", "uColor1", "uColor2", "uAlpha", "uScale",
        "uFrame", "uAtlas", "uTail", "uTailLen",
        "uCamPos", "uCamRight", "uCamUp",
        "uUseFog", "u_fogColor", "u_fogRange", "u_fogStyle"
      ]) {
        this.u[name] = gl.getUniformLocation(this.program, name);
      }
      this.cornerBuf = gl.createBuffer();
      this.cornerCap = 0;
      this.effects = [];
      this.textures = new Map();
      this.clock = 0;
      this.live = 0;
      this.disposed = false;
    }

    _compile(vsSrc, fsSrc) {
      const gl = this.gl;
      const compile = (type, src) => {
        const sh = gl.createShader(type);
        gl.shaderSource(sh, src);
        gl.compileShader(sh);
        if (!gl.getShaderParameter(sh, gl.COMPILE_STATUS)) {
          const log = gl.getShaderInfoLog(sh);
          gl.deleteShader(sh);
          throw new Error("Weather3D shader compile error: " + log);
        }
        return sh;
      };
      const prog = gl.createProgram();
      const vs = compile(gl.VERTEX_SHADER, vsSrc);
      const fs = compile(gl.FRAGMENT_SHADER, fsSrc);
      gl.attachShader(prog, vs);
      gl.attachShader(prog, fs);
      gl.linkProgram(prog);
      gl.deleteShader(vs);
      gl.deleteShader(fs);
      if (!gl.getProgramParameter(prog, gl.LINK_STATUS)) {
        const log = gl.getProgramInfoLog(prog);
        gl.deleteProgram(prog);
        throw new Error("Weather3D program link error: " + log);
      }
      return prog;
    }

    clearEffects() {
      const gl = this.gl;
      for (let i = 0; i < this.effects.length; i++) {
        if (this.effects[i].buf) gl.deleteBuffer(this.effects[i].buf);
      }
      this.effects.length = 0;
      this.live = 0;
    }

    setEffects(entries) {
      this.clearEffects();
      const gl = this.gl;
      for (let i = 0; i < entries.length; i++) {
        const item = entries[i];
        if (!item || !item.def || !item.area) continue;
        const cap = Math.max(64, Math.min(2048, item.def.particles || 256));
        const eff = {
          def: item.def,
          area: item.area,
          count: 0,
          cap,
          birth: new Float64Array(cap),
          life: new Float32Array(cap),
          data: new Float32Array(cap * WEATHER_VERTS * WEATHER_STRIDE),
          buf: gl.createBuffer(),
          glCap: 0,
          dirtyLo: cap,
          dirtyHi: -1
        };
        this.effects.push(eff);
        this._requestTexture(item.def.texture);
      }
    }

    _requestTexture(texPath) {
      if (!texPath || this.textures.has(texPath)) return;
      const entry = { texObj: null, configured: false };
      this.textures.set(texPath, entry);
      if (this.map && typeof this.map.load === "function") {
        this.map.load(texPath).then((loaded) => {
          if (this.disposed) return;
          if (loaded) entry.texObj = loaded;
        }).catch(() => {});
      }
    }

    _grow(e) {
      const cap = e.cap * 2;
      const birth = new Float64Array(cap);
      const life = new Float32Array(cap);
      const data = new Float32Array(cap * WEATHER_VERTS * WEATHER_STRIDE);
      birth.set(e.birth);
      life.set(e.life);
      data.set(e.data);
      e.birth = birth;
      e.life = life;
      e.data = data;
      e.cap = cap;
    }

    _touch(e, i) {
      if (i < e.dirtyLo) e.dirtyLo = i;
      if (i > e.dirtyHi) e.dirtyHi = i;
    }

    _spawn(e, i, birth, minX, maxX, minY, maxY) {
      const def = e.def;
      const x = minX + Math.random() * (maxX - minX);
      const y = minY + Math.random() * (maxY - minY);
      const groundZ = typeof this.map.heightAt === "function" ? this.map.heightAt(x, y) : 0;
      const z = groundZ + def.height;

      const speed = Math.abs(def.veloc) * (1 + (Math.random() * 2 - 1) * def.variance);
      const sign = def.veloc < 0 ? -1 : 1;
      let vx = speed * Math.tan((def.angx * Math.PI) / 180);
      let vy = speed * Math.tan((def.angy * Math.PI) / 180);
      if (def.lati > 0) {
        const t = Math.random() * ((def.lati * Math.PI) / 180);
        const a = Math.random() * Math.PI * 2;
        vx += speed * Math.tan(t) * Math.cos(a);
        vy += speed * Math.tan(t) * Math.sin(a);
      }
      const vz = sign * speed;

      e.birth[i] = birth;
      e.life[i] = def.lifespan;
      const d = e.data;
      for (let v = 0, o = i * WEATHER_VERTS * WEATHER_STRIDE; v < WEATHER_VERTS; v++, o += WEATHER_STRIDE) {
        d[o] = x; d[o + 1] = y; d[o + 2] = z;
        d[o + 3] = vx; d[o + 4] = vy; d[o + 5] = vz;
        d[o + 6] = birth; d[o + 7] = def.lifespan;
      }
      this._touch(e, i);
    }

    _rebase() {
      const by = this.clock - 16;
      this.clock -= by;
      for (let k = 0; k < this.effects.length; k++) {
        const e = this.effects[k];
        for (let i = 0; i < e.count; i++) {
          const b = (e.birth[i] -= by);
          for (let v = 0, o = i * WEATHER_VERTS * WEATHER_STRIDE + 6; v < WEATHER_VERTS; v++, o += WEATHER_STRIDE) {
            e.data[o] = b;
          }
        }
        if (e.count > 0) {
          e.dirtyLo = 0;
          e.dirtyHi = e.count - 1;
        }
      }
    }

    update(dtSec, targetX, targetY, distance) {
      if (this.disposed || this.effects.length === 0 || dtSec <= 0) return;
      const dt = Math.min(0.1, dtSec);
      this.clock += dt;
      if (this.clock > WEATHER_CLOCK_WRAP) this._rebase();
      const now = this.clock;
      const span = Math.max(2500, (distance || 1650) * 2.6);
      const halfSpan = span * 0.5;

      for (let k = 0; k < this.effects.length; k++) {
        const e = this.effects[k];
        const def = e.def;
        const minX = Math.max(e.area.minX, targetX - halfSpan);
        const maxX = Math.min(e.area.maxX, targetX + halfSpan);
        const minY = Math.max(e.area.minY, targetY - halfSpan);
        const maxY = Math.min(e.area.maxY, targetY + halfSpan);
        const canSpawn = maxX > minX && maxY > minY;

        for (let i = e.count - 1; i >= 0; i--) {
          if (now - e.birth[i] < e.life[i]) continue;
          if (canSpawn) {
            this._spawn(e, i, now, minX, maxX, minY, maxY);
            continue;
          }
          const last = --e.count;
          this.live--;
          if (i !== last) {
            e.birth[i] = e.birth[last];
            e.life[i] = e.life[last];
            const n = WEATHER_VERTS * WEATHER_STRIDE;
            e.data.copyWithin(i * n, last * n, last * n + n);
            this._touch(e, i);
          }
        }

        if (!canSpawn || def.particles <= 0) continue;
        const want = Math.min(def.particles, WEATHER_MAX_PARTICLES - (this.live - e.count));
        const perSec = def.particles / def.lifespan;
        const budget = Math.min(want - e.count, Math.ceil(perSec * dt) + 2);
        for (let b = 0; b < budget; b++) {
          if (e.count === e.cap) this._grow(e);
          this._spawn(e, e.count, now - Math.random() * def.lifespan, minX, maxX, minY, maxY);
          e.count++;
          this.live++;
        }
      }
    }

    _upload(e) {
      const gl = this.gl;
      const n = WEATHER_VERTS * WEATHER_STRIDE;
      gl.bindBuffer(gl.ARRAY_BUFFER, e.buf);
      if (e.glCap < e.cap) {
        gl.bufferData(gl.ARRAY_BUFFER, e.data, gl.DYNAMIC_DRAW);
        e.glCap = e.cap;
      } else if (e.dirtyHi >= e.dirtyLo) {
        gl.bufferSubData(gl.ARRAY_BUFFER, e.dirtyLo * n * 4, e.data.subarray(e.dirtyLo * n, (e.dirtyHi + 1) * n));
      }
      e.dirtyLo = e.cap;
      e.dirtyHi = -1;
    }

    render(camera, fog) {
      if (this.disposed || this.effects.length === 0 || !camera) return;
      let most = 0;
      for (let i = 0; i < this.effects.length; i++) {
        if (this.effects[i].count > most) most = this.effects[i].count;
      }
      if (most === 0) return;

      const gl = this.gl;
      const tracker = installGlPipelineStateTracker(gl);
      const savedPipeline = tracker ? tracker.save() : null;
      const prevProgram = gl.getParameter(gl.CURRENT_PROGRAM);
      const prevArrayBuf = gl.getParameter(gl.ARRAY_BUFFER_BINDING);
      const prevActiveTex = gl.getParameter(gl.ACTIVE_TEXTURE);
      gl.activeTexture(gl.TEXTURE0);
      const prevTex0 = gl.getParameter(gl.TEXTURE_BINDING_2D);
      const prevAttribEnabled = new Array(this.maxAttribs);
      for (let i = 0; i < this.maxAttribs; i++) {
        prevAttribEnabled[i] = gl.getVertexAttrib(i, gl.VERTEX_ATTRIB_ARRAY_ENABLED);
      }

      gl.useProgram(this.program);
      gl.enable(gl.BLEND);
      gl.enable(gl.DEPTH_TEST);
      gl.depthFunc(gl.LEQUAL);
      gl.depthMask(false);
      gl.disable(gl.CULL_FACE);

      const mine = [this.aBirth, this.aVel, this.aTime, this.aCorner];
      for (let i = 0; i < this.maxAttribs; i++) {
        if (mine.indexOf(i) < 0) gl.disableVertexAttribArray(i);
      }
      for (let i = 0; i < mine.length; i++) {
        if (mine[i] >= 0) gl.enableVertexAttribArray(mine[i]);
      }

      const V = camera.viewMatrix;
      const camPos = camera.location || [0, 0, 1000];
      const camRight = V ? [V[0], V[4], V[8]] : [1, 0, 0];
      const camUp = V ? [V[1], V[5], V[9]] : [0, 1, 0];
      const u = this.u;
      gl.uniformMatrix4fv(u.uViewProj, false, camera.viewProjectionMatrix);
      gl.uniform1i(u.uTex, 0);
      gl.uniform1f(u.uNow, this.clock);
      gl.uniform3f(u.uCamPos, camPos[0], camPos[1], camPos[2]);
      gl.uniform3f(u.uCamRight, camRight[0], camRight[1], camRight[2]);
      gl.uniform3f(u.uCamUp, camUp[0], camUp[1], camUp[2]);
      setFogUniforms(gl, u, fog);

      gl.bindBuffer(gl.ARRAY_BUFFER, this.cornerBuf);
      if (most > this.cornerCap) {
        let cap = Math.max(256, this.cornerCap);
        while (cap < most) cap *= 2;
        const corners = new Float32Array(cap * WEATHER_CORNERS.length);
        for (let i = 0; i < cap; i++) corners.set(WEATHER_CORNERS, i * WEATHER_CORNERS.length);
        gl.bufferData(gl.ARRAY_BUFFER, corners, gl.STATIC_DRAW);
        this.cornerCap = cap;
      }
      gl.vertexAttribPointer(this.aCorner, 2, gl.FLOAT, false, 0, 0);

      const strideBytes = WEATHER_STRIDE * 4;
      for (let k = 0; k < this.effects.length; k++) {
        const e = this.effects[k];
        if (!e.count) continue;
        const def = e.def;
        const tEntry = this.textures.get(def.texture);
        const glTex = tEntry && tEntry.texObj && tEntry.texObj.webglResource;
        if (!glTex) continue;

        gl.bindTexture(gl.TEXTURE_2D, glTex);
        if (!tEntry.configured) {
          tEntry.configured = true;
          // No mipmaps + CLAMP_TO_EDGE: preserves crisp 2px snow/rain sprites and atlas cell borders
          gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
          gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
          gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
          gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
        }

        if (def.additive) gl.blendFunc(gl.SRC_ALPHA, gl.ONE);
        else gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);

        gl.uniform1f(u.uAccel, def.accel);
        gl.uniform1f(u.uMid, def.midTime);
        gl.uniform3f(u.uColor0, def.colorStart[0] / 255, def.colorStart[1] / 255, def.colorStart[2] / 255);
        gl.uniform3f(u.uColor1, def.colorMid[0] / 255, def.colorMid[1] / 255, def.colorMid[2] / 255);
        gl.uniform3f(u.uColor2, def.colorEnd[0] / 255, def.colorEnd[1] / 255, def.colorEnd[2] / 255);
        gl.uniform3f(u.uAlpha, def.alphaStart / 255, def.alphaMid / 255, def.alphaEnd / 255);
        gl.uniform3f(u.uScale, def.scaleStart, def.scaleMid, def.scaleEnd);
        gl.uniform3f(u.uFrame, def.uvStart, def.uvMid, def.uvEnd);
        gl.uniform2f(u.uAtlas, def.texCols, def.texRows);
        gl.uniform1f(u.uTail, def.tail ? 1 : 0);
        gl.uniform1f(u.uTailLen, Math.abs(def.veloc) * def.taillen);
        gl.uniform1f(u.uUseFog, (def.useFog && !def.additive) ? 1 : 0);

        this._upload(e);
        gl.vertexAttribPointer(this.aBirth, 3, gl.FLOAT, false, strideBytes, 0);
        gl.vertexAttribPointer(this.aVel, 3, gl.FLOAT, false, strideBytes, 12);
        gl.vertexAttribPointer(this.aTime, 2, gl.FLOAT, false, strideBytes, 24);
        gl.drawArrays(gl.TRIANGLES, 0, e.count * WEATHER_VERTS);
      }

      gl.bindTexture(gl.TEXTURE_2D, prevTex0);
      gl.activeTexture(prevActiveTex);
      gl.useProgram(prevProgram);
      gl.bindBuffer(gl.ARRAY_BUFFER, prevArrayBuf);
      if (tracker && savedPipeline) {
        tracker.restore(savedPipeline);
      } else {
        gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
        gl.depthMask(true);
      }
      for (let i = 0; i < this.maxAttribs; i++) {
        if (prevAttribEnabled[i]) gl.enableVertexAttribArray(i);
        else gl.disableVertexAttribArray(i);
      }
      if (this.map && this.map.viewer && this.map.viewer.webgl) {
        this.map.viewer.webgl.currentShader = null;
      }
    }

    dispose() {
      if (this.disposed) return;
      this.disposed = true;
      this.clearEffects();
      const gl = this.gl;
      if (this.cornerBuf) gl.deleteBuffer(this.cornerBuf);
      if (this.program) gl.deleteProgram(this.program);
      this.textures.clear();
    }
  }

  proto.syncWeatherEffects = function (showWeather, weatherOverride, regionsList) {
    this._w3sShowWeather = showWeather !== false;
    this._w3sWeatherOverride = typeof weatherOverride === "string" ? weatherOverride.trim() : "";
    if (Array.isArray(regionsList)) {
      this._w3sW3rRegions = regionsList;
    }
    const viewer = this.viewer;
    if (!viewer || !viewer.gl || !this.centerOffset || !this.mapSize) return;

    const applyNow = () => {
      if (this._w3sDead) return;
      const registry = viewer._w3sWeatherDefs;
      if (!registry || !registry.exact || registry.exact.size === 0) return;
      if (!this._w3sWeather3D) {
        try {
          this._w3sWeather3D = new WeatherOverlay3D(this);
        } catch (err) {
          console.warn("[W3Studio Fixes] WeatherOverlay3D init failed:", err);
          return;
        }
      }
      if (!this._w3sShowWeather) {
        this._w3sWeather3D.clearEffects();
        return;
      }

      const lookupDef = (code) => {
        const clean = String(code || "").trim();
        if (!clean) return null;
        return registry.exact.get(clean) || registry.lower.get(clean.toLowerCase()) || null;
      };

      const ox = this.centerOffset[0];
      const oy = this.centerOffset[1];
      const fullArea = {
        minX: ox,
        minY: oy,
        maxX: ox + (this.mapSize[0] - 1) * 128,
        maxY: oy + (this.mapSize[1] - 1) * 128
      };

      const active = [];
      const globalCode = this._w3sWeatherOverride || (this._w3sVisuals && this._w3sVisuals.globalWeather) || "";
      const globalDef = lookupDef(globalCode);
      if (globalDef) {
        active.push({ def: globalDef, area: fullArea });
      }

      const regs = Array.isArray(this._w3sW3rRegions) ? this._w3sW3rRegions : [];
      for (let i = 0; i < regs.length; i++) {
        const r = regs[i];
        if (!r) continue;
        let code = r.weatherCode || "";
        if (!code && typeof r.weatherId === "number" && r.weatherId !== 0) {
          const w0 = r.weatherId & 0xff;
          const w1 = (r.weatherId >> 8) & 0xff;
          const w2 = (r.weatherId >> 16) & 0xff;
          const w3 = (r.weatherId >> 24) & 0xff;
          if (w0 >= 32 && w0 <= 126 && w1 >= 32 && w1 <= 126 && w2 >= 32 && w2 <= 126 && w3 >= 32 && w3 <= 126) {
            code = String.fromCharCode(w0, w1, w2, w3);
          }
        }
        const rDef = lookupDef(code);
        if (!rDef) continue;
        const minX = Math.min(r.left, r.right);
        const maxX = Math.max(r.left, r.right);
        const minY = Math.min(r.bottom, r.top);
        const maxY = Math.max(r.bottom, r.top);
        if (maxX > minX && maxY > minY) {
          active.push({ def: rDef, area: { minX, minY, maxX, maxY } });
        }
      }

      this._w3sWeather3D.setEffects(active);
      if (active.length > 0 && typeof window._w3sPulseRender === "function") {
        window._w3sPulseRender(20);
      }
    };

    if (viewer._w3sWeatherDefs) {
      applyNow();
    } else {
      ensureExtraBaseFiles(viewer).then(applyNow).catch(() => {});
    }
  };

  proto.updateWeather3D = function (dtSec) {
    if (!this._w3sWeather3D || !this._w3sShowWeather || this._w3sWeather3D.effects.length === 0) return;
    const cs = window.__w3sCameraState;
    let tx = 0, ty = 0, dist = 1650;
    if (cs && Array.isArray(cs.target)) {
      tx = cs.target[0] || 0;
      ty = cs.target[1] || 0;
      dist = cs.distance || 1650;
    } else if (this.worldScene && this.worldScene.camera && this.worldScene.camera.location) {
      tx = this.worldScene.camera.location[0] || 0;
      ty = this.worldScene.camera.location[1] || 0;
    }
    this._w3sWeather3D.update(dtSec, tx, ty, dist);
  };

  proto.renderWeather3D = function () {
    if (!this._w3sWeather3D || !this._w3sShowWeather || !this.worldScene || !this.worldScene.camera) return;
    const vo = this._w3sViewOpts;
    const fog = (!vo || vo.showFog !== false) ? (this._w3sVisuals && this._w3sVisuals.fog) : null;
    this._w3sWeather3D.render(this.worldScene.camera, fog);
  };

  // =========================================================================
  // Block F2: Authentic WE 1.27b Coplanar 3D Pathing Overlay (P), View Options,
  //           and Live Reload of Baked war3map.shd
  // =========================================================================
  const PATHING_3D_VS = `
uniform mat4 u_VP;
uniform sampler2D u_heightMap;
uniform vec2 u_offset;
uniform vec2 u_size;
attribute vec2 a_cellCorner;
varying vec2 v_mapUv;
void main() {
  vec2 heightUv = (a_cellCorner + vec2(0.5)) / (u_size + vec2(1.0));
  float height = texture2D(u_heightMap, heightUv).a * 128.0;
  vec2 worldXY = a_cellCorner * 128.0 + u_offset;
  v_mapUv = a_cellCorner / u_size;
  gl_Position = u_VP * vec4(worldXY, height + 2.2, 1.0);
}
`;

  const PATHING_3D_FS = `${GL_PREC}
uniform sampler2D u_wpmTex;
uniform vec2 u_wpmSize;
varying vec2 v_mapUv;

void main() {
  if (v_mapUv.x < 0.0 || v_mapUv.x > 1.0 || v_mapUv.y < 0.0 || v_mapUv.y > 1.0) discard;
  float raw = floor(texture2D(u_wpmTex, v_mapUv).a * 255.0 + 0.5);
  // Decode war3map.wpm authentic WC3 bitmask (exact World Editor 1.27b P-overlay colors):
  // 0x02 = No Walk, 0x04 = No Fly, 0x08 = No Build, 0x20 = Blight
  float noWalk  = mod(floor(raw / 2.0), 2.0);
  float noFly   = mod(floor(raw / 4.0), 2.0);
  float noBuild = mod(floor(raw / 8.0), 2.0);
  float blight  = mod(floor(raw / 32.0), 2.0);

  vec3 col = vec3(0.0);
  float alpha = 0.0;
  if (noWalk > 0.5 && noFly > 0.5 && noBuild > 0.5) {
    col = vec3(0.95, 0.25, 0.90); // Magenta: unwalkable + unflyable + unbuildable
    alpha = 0.54;
  } else if (noWalk > 0.5 && noBuild > 0.5) {
    col = vec3(0.95, 0.22, 0.35); // Pink/Red: unwalkable + unbuildable (cliffs, trees, buildings)
    alpha = 0.50;
  } else if (noWalk > 0.5) {
    col = vec3(0.20, 0.48, 0.98); // Blue: unwalkable water
    alpha = 0.48;
  } else if (noFly > 0.5) {
    col = vec3(0.15, 0.85, 0.92); // Cyan: unflyable
    alpha = 0.46;
  } else if (noBuild > 0.5) {
    col = vec3(0.95, 0.95, 0.95); // White: walkable but unbuildable
    alpha = 0.42;
  } else if (blight > 0.5) {
    col = vec3(0.25, 0.85, 0.35); // Green: blight
    alpha = 0.34;
  } else {
    discard;
  }

  // Subtle 32-unit subcell gridline matching World Editor pathing cells
  vec2 subFrac = fract(v_mapUv * u_wpmSize);
  float border = step(subFrac.x, 0.06) + step(0.94, subFrac.x) + step(subFrac.y, 0.06) + step(0.94, subFrac.y);
  col = mix(col, col * 0.72, clamp(border, 0.0, 1.0) * 0.45);
  gl_FragColor = vec4(col, alpha);
}
`;

  class PathingOverlay3D {
    constructor(map) {
      this.map = map;
      this.gl = map.viewer.gl;
      const gl = this.gl;
      this.maxAttribs = gl.getParameter(gl.MAX_VERTEX_ATTRIBS) || 8;
      this.program = this._compile(PATHING_3D_VS, PATHING_3D_FS);
      this.aCellCorner = gl.getAttribLocation(this.program, "a_cellCorner");
      this.uVP = gl.getUniformLocation(this.program, "u_VP");
      this.uHeightMap = gl.getUniformLocation(this.program, "u_heightMap");
      this.uOffset = gl.getUniformLocation(this.program, "u_offset");
      this.uSize = gl.getUniformLocation(this.program, "u_size");
      this.uWpmTex = gl.getUniformLocation(this.program, "u_wpmTex");
      this.uWpmSize = gl.getUniformLocation(this.program, "u_wpmSize");
      this.vbo = null;
      this.vertCount = 0;
      this.wpmTex = null;
      this.dirty = true;
      this.builtCols = 0;
      this.builtRows = 0;
      this.disposed = false;
    }

    _compile(vsSrc, fsSrc) {
      const gl = this.gl;
      const compile = (type, src) => {
        const sh = gl.createShader(type);
        gl.shaderSource(sh, src);
        gl.compileShader(sh);
        if (!gl.getShaderParameter(sh, gl.COMPILE_STATUS)) {
          const log = gl.getShaderInfoLog(sh);
          gl.deleteShader(sh);
          throw new Error("Pathing3D shader compile error: " + log);
        }
        return sh;
      };
      const prog = gl.createProgram();
      const vs = compile(gl.VERTEX_SHADER, vsSrc);
      const fs = compile(gl.FRAGMENT_SHADER, fsSrc);
      gl.attachShader(prog, vs);
      gl.attachShader(prog, fs);
      gl.linkProgram(prog);
      gl.deleteShader(vs);
      gl.deleteShader(fs);
      if (!gl.getProgramParameter(prog, gl.LINK_STATUS)) {
        const log = gl.getProgramInfoLog(prog);
        gl.deleteProgram(prog);
        throw new Error("Pathing3D program link error: " + log);
      }
      return prog;
    }

    markDirty() {
      this.dirty = true;
    }

    _ensureMesh(cols, rows) {
      if (this.vbo && this.builtCols === cols && this.builtRows === rows) return;
      const gl = this.gl;
      if (this.vbo) gl.deleteBuffer(this.vbo);
      const verts = new Float32Array(cols * rows * 6 * 2);
      let p = 0;
      for (let y = 0; y < rows; y++) {
        for (let x = 0; x < cols; x++) {
          // Two triangles matching WC3 terrain diagonal (BL-BR-TL, BR-TR-TL)
          verts[p++] = x;     verts[p++] = y;
          verts[p++] = x + 1; verts[p++] = y;
          verts[p++] = x;     verts[p++] = y + 1;
          verts[p++] = x + 1; verts[p++] = y;
          verts[p++] = x + 1; verts[p++] = y + 1;
          verts[p++] = x;     verts[p++] = y + 1;
        }
      }
      this.vbo = gl.createBuffer();
      gl.bindBuffer(gl.ARRAY_BUFFER, this.vbo);
      gl.bufferData(gl.ARRAY_BUFFER, verts, gl.STATIC_DRAW);
      this.vertCount = cols * rows * 6;
      this.builtCols = cols;
      this.builtRows = rows;
    }

    _ensureWpmTexture(wpm) {
      const gl = this.gl;
      if (!this.wpmTex) {
        this.wpmTex = gl.createTexture();
        this.dirty = true;
      }
      if (!this.dirty) return;
      this.dirty = false;
      const prevAlign = gl.getParameter(gl.UNPACK_ALIGNMENT);
      gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
      gl.bindTexture(gl.TEXTURE_2D, this.wpmTex);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.NEAREST);
      gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.NEAREST);
      gl.texImage2D(gl.TEXTURE_2D, 0, gl.ALPHA, wpm.width, wpm.height, 0, gl.ALPHA, gl.UNSIGNED_BYTE, wpm.cells);
      gl.pixelStorei(gl.UNPACK_ALIGNMENT, prevAlign);
    }

    render() {
      const map = this.map;
      if (this.disposed || !map || !map.terrainReady || !map.heightMap || !map._w3sPathing) return;
      const wpm = map._w3sPathing;
      if (!wpm.cells || wpm.width <= 0 || wpm.height <= 0) return;

      const gl = this.gl;
      const tracker = installGlPipelineStateTracker(gl);
      const savedPipeline = tracker ? tracker.save() : null;
      const prevProgram = gl.getParameter(gl.CURRENT_PROGRAM);
      const prevArrayBuf = gl.getParameter(gl.ARRAY_BUFFER_BINDING);
      const prevActiveTex = gl.getParameter(gl.ACTIVE_TEXTURE);
      gl.activeTexture(gl.TEXTURE0);
      const prevTex0 = gl.getParameter(gl.TEXTURE_BINDING_2D);
      gl.activeTexture(gl.TEXTURE1);
      const prevTex1 = gl.getParameter(gl.TEXTURE_BINDING_2D);
      const prevAttribEnabled = new Array(this.maxAttribs);
      for (let i = 0; i < this.maxAttribs; i++) {
        prevAttribEnabled[i] = gl.getVertexAttrib(i, gl.VERTEX_ATTRIB_ARRAY_ENABLED);
      }

      this._ensureMesh(map.columns | 0, map.rows | 0);
      gl.activeTexture(gl.TEXTURE1);
      this._ensureWpmTexture(wpm);

      gl.useProgram(this.program);
      gl.disable(gl.CULL_FACE);
      gl.enable(gl.DEPTH_TEST);
      gl.depthFunc(gl.LEQUAL);
      gl.depthMask(false);
      gl.enable(gl.BLEND);
      gl.blendFunc(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA);
      gl.enable(gl.POLYGON_OFFSET_FILL);
      gl.polygonOffset(-2, -3);

      for (let i = 0; i < this.maxAttribs; i++) {
        if (i !== this.aCellCorner) gl.disableVertexAttribArray(i);
      }
      gl.enableVertexAttribArray(this.aCellCorner);

      gl.uniformMatrix4fv(this.uVP, false, map.worldScene.camera.viewProjectionMatrix);
      gl.uniform2fv(this.uOffset, map.centerOffset);
      gl.uniform2f(this.uSize, map.columns, map.rows);
      gl.uniform2f(this.uWpmSize, wpm.width, wpm.height);
      gl.uniform1i(this.uHeightMap, 0);
      gl.uniform1i(this.uWpmTex, 1);

      gl.activeTexture(gl.TEXTURE0);
      gl.bindTexture(gl.TEXTURE_2D, map.heightMap);
      gl.activeTexture(gl.TEXTURE1);
      gl.bindTexture(gl.TEXTURE_2D, this.wpmTex);

      gl.bindBuffer(gl.ARRAY_BUFFER, this.vbo);
      gl.vertexAttribPointer(this.aCellCorner, 2, gl.FLOAT, false, 0, 0);
      gl.drawArrays(gl.TRIANGLES, 0, this.vertCount);

      gl.activeTexture(gl.TEXTURE0);
      gl.bindTexture(gl.TEXTURE_2D, prevTex0);
      gl.activeTexture(gl.TEXTURE1);
      gl.bindTexture(gl.TEXTURE_2D, prevTex1);
      gl.activeTexture(prevActiveTex);
      gl.useProgram(prevProgram);
      gl.bindBuffer(gl.ARRAY_BUFFER, prevArrayBuf);
      if (tracker && savedPipeline) {
        tracker.restore(savedPipeline);
      } else {
        gl.disable(gl.POLYGON_OFFSET_FILL);
        gl.depthMask(true);
      }
      for (let i = 0; i < this.maxAttribs; i++) {
        if (prevAttribEnabled[i]) gl.enableVertexAttribArray(i);
        else gl.disableVertexAttribArray(i);
      }
      if (map.viewer && map.viewer.webgl) {
        map.viewer.webgl.currentShader = null;
      }
    }

    dispose() {
      if (this.disposed) return;
      this.disposed = true;
      const gl = this.gl;
      if (this.vbo) gl.deleteBuffer(this.vbo);
      if (this.wpmTex) gl.deleteTexture(this.wpmTex);
      if (this.program) gl.deleteProgram(this.program);
    }
  }

  proto.renderPathingOverlay3D = function () {
    const vo = this._w3sViewOpts;
    if (!vo || !vo.showPathing || !this._w3sPathing) return;
    if (!this._w3sPathingOverlay3D) {
      try {
        this._w3sPathingOverlay3D = new PathingOverlay3D(this);
      } catch (err) {
        console.warn("[W3Studio Fixes] PathingOverlay3D init failed:", err);
        return;
      }
    }
    this._w3sPathingOverlay3D.render();
  };

  proto.setViewOptions = function (opts) {
    if (!this._w3sViewOpts) {
      this._w3sViewOpts = {
        showFog: true,
        showLighting: true,
        showShadows: true,
        showWater: true,
        showSky: true,
        showPathing: false,
        terrainMode: 0
      };
    }
    if (opts && typeof opts === "object") {
      if (typeof opts.showFog === "boolean") this._w3sViewOpts.showFog = opts.showFog;
      if (typeof opts.showLighting === "boolean") this._w3sViewOpts.showLighting = opts.showLighting;
      if (typeof opts.showShadows === "boolean") this._w3sViewOpts.showShadows = opts.showShadows;
      if (typeof opts.showWater === "boolean") this._w3sViewOpts.showWater = opts.showWater;
      if (typeof opts.showSky === "boolean") this._w3sViewOpts.showSky = opts.showSky;
      if (typeof opts.showPathing === "boolean") this._w3sViewOpts.showPathing = opts.showPathing;
      if (typeof opts.terrainMode === "number") this._w3sViewOpts.terrainMode = Math.max(0, Math.min(2, opts.terrainMode | 0));
    }
    if (typeof window._w3sPulseRender === "function") {
      window._w3sPulseRender(15);
    }
  };

  proto.reloadShadowMapBytes = function (shdBytes) {
    if (!shdBytes || !this.columns || !this.rows || !this.viewer || !this.viewer.gl) return false;
    const shdW = (this.columns | 0) * 4;
    const shdH = (this.rows | 0) * 4;
    const expected = shdW * shdH;
    if (shdBytes.length < expected) return false;

    let anyShadow = false;
    for (let i = 0; i < expected; i++) {
      if (shdBytes[i] > 0) { anyShadow = true; break; }
    }
    const rawShd = new Uint8Array(shdBytes.subarray(0, expected));
    this._w3sHasAuthenticShd = anyShadow;
    this.hasStaticShadowMap = anyShadow;
    this._w3sShadowBaseBuf = new Uint8Array(rawShd);
    const packed = new Uint8Array(expected * 2);
    for (let i = 0; i < expected; i++) {
      packed[i * 2 + 1] = rawShd[i];
    }
    this._w3sShadowWorkBuf = packed;
    applyBoundaryToShadowMap(this, 0, (this.columns | 0) - 1, 0, (this.rows | 0) - 1);
    rebuildDynamicUnitShadowDecals(this);
    if (typeof window._w3sPulseRender === "function") {
      window._w3sPulseRender(20);
    }
    return true;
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

