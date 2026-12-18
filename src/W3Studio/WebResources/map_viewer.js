// W3 Studio 3D World Map Engine (Powered by GhostWolf's War3MapViewer & WebGL)
(function () {
  'use strict';

  const MV = window.ModelViewer;
  if (!MV || !MV.viewer || !MV.viewer.handlers || !MV.viewer.handlers.War3MapViewer) {
    console.error('War3MapViewer handler is not available.');
    return;
  }

  const canvas = document.getElementById('map-canvas');
  const loadingOverlay = document.getElementById('loading-overlay');
  const loadingDetails = document.getElementById('loading-details');
  const loadingSpinner = document.getElementById('loading-spinner');
  const loadingBarFill = document.getElementById('loading-bar-fill');
  const noMapHint = document.getElementById('no-map-hint');

  function pathSolver(src, params) {
    if (!src) return '';
    let clean = src.replace(/\\/g, '/').replace(/^\/+/, '');
    let url = 'https://w3studio.local/mpq/' + clean;
    if (params && params.tileset) {
      url += '?tileset=' + encodeURIComponent(params.tileset);
    }
    return url;
  }

  // Create the full 3D Map Viewer instance
  const War3MapViewer = MV.viewer.handlers.War3MapViewer;
  let viewer = null;
  try {
    viewer = new War3MapViewer(canvas, pathSolver, false);
  } catch (err) {
    console.error('Failed to initialize War3MapViewer:', err);
    if (loadingOverlay) loadingOverlay.style.display = 'block';
    if (loadingDetails) loadingDetails.textContent = 'Error WebGL: ' + err.message;
    return;
  }

  const cameraState = {
    horizontalAngle: 0,
    verticalAngle: Math.PI / 4,
    distance: 3200,
    target: [0, 0, 0],
    isRotating: false,
    isPanning: false,
    isPainting: false,
    downX: 0,
    downY: 0,
    lastX: 0,
    lastY: 0,
    rightDownX: 0,
    rightDownY: 0
  };
  window.__w3sCameraState = cameraState;

  const brushState = {
    active: false,
    size: 2,
    isSquare: false,
    shape: 'circle', // 'circle' | 'square' | 'diamond'
    mode: 'terrain', // 'terrain' | 'pathing' | 'eyedropper'
    hoverWx: null,
    hoverWy: null,
    lastDabTime: 0,
    lastDabWx: 0,
    lastDabWy: 0,
    pendingDab: null,
    dabRafId: 0,
    inFlightCount: 0,
    reloadQueue: Promise.resolve()
  };

  const editorState = {
    mode: 'select', // 'select' | 'terrain' | 'place_unit' | 'place_doodad' | 'select_region' | 'place_region'
    placeSpec: null, // { kind, rawcode, player, angle, scale, variation, life, modelPath, pathTex, isBuilding, ... }
    selectedEntity: null, // { kind, creationNumber, id, x, y, z, angle, scale, player, variation, life }
    selectedEntities: [], // multi-selection array synced with selectedEntity = selectedEntities[0] || null
    isDraggingEntity: false,
    dragMoved: false,
    dragOrigPos: null,
    dragLastValidPos: null,
    groupDrag: null,
    rotateDrag: null,
    marquee: null,
    placementEval: null,
    ignorePathing: false,
    hoverWx: null,
    hoverWy: null,
    lastClientX: null,
    lastClientY: null
  };

  const layerState = {
    showUnits: true,
    showDoodads: true,
    showRegions: false,
    showCameras: false,
    showGrid: false,
    gridLevel: 0, // WE 1.27b G cycle: 0=Off, 1=Small (128), 2=Medium (512), 3=Large (2048)
    showPathing: false,
    showBounds: false,
    showWeather: true,
    weatherOverride: '',
    showFog: true,
    showLighting: true,
    showShadows: true,
    showWater: true,
    showSky: true,
    terrainMode: 0, // WE 1.27b T cycle: 0=Textured, 1=Wireframe, 2=Hidden
    lockGameView: false
  };

  const regionState = {
    regions: [],
    selectedNumber: null,
    dragMode: null, // 'move' | 'nw' | 'n' | 'ne' | 'e' | 'se' | 's' | 'sw' | 'w' | 'create'
    dragStartWx: 0,
    dragStartWy: 0,
    origRect: null,
    createDraft: null
  };

  const cameraPreviewState = {
    cameras: [],
    selectedIndex: -1,
    dragIndex: -1,
    dragOrigTarget: null,
    dragMoved: false
  };

  const hudCursorState = {
    wx: null,
    wy: null,
    wz: null
  };

  function applyLayerVisibility() {
    if (!viewer || !viewer.map) return;
    if (Array.isArray(viewer.map.units)) {
      for (let u of viewer.map.units) {
        if (u && u.instance) {
          if (layerState.showUnits) u.instance.show();
          else u.instance.hide();
        }
      }
    }
    if (Array.isArray(viewer.map.doodads)) {
      for (let d of viewer.map.doodads) {
        if (d && d.instance) {
          if (layerState.showDoodads) d.instance.show();
          else d.instance.hide();
        }
      }
    }
    if (Array.isArray(viewer.map.terrainDoodads)) {
      for (let td of viewer.map.terrainDoodads) {
        if (td && td.instance) {
          if (layerState.showDoodads) td.instance.show();
          else td.instance.hide();
        }
      }
    }
  }

  // Overlay 2D canvas for terrain brush & selection rings (pointer-events: none)
  let overlayCanvas = document.getElementById('brush-overlay');
  if (!overlayCanvas && canvas && canvas.parentElement) {
    overlayCanvas = document.createElement('canvas');
    overlayCanvas.id = 'brush-overlay';
    overlayCanvas.style.position = 'absolute';
    overlayCanvas.style.inset = '0';
    overlayCanvas.style.width = '100%';
    overlayCanvas.style.height = '100%';
    overlayCanvas.style.pointerEvents = 'none';
    overlayCanvas.style.zIndex = '5';
    canvas.parentElement.appendChild(overlayCanvas);
  }
  const overlayCtx = overlayCanvas ? overlayCanvas.getContext('2d') : null;

  function postMsg(obj) {
    if (window.chrome && window.chrome.webview) {
      window.chrome.webview.postMessage(obj);
    }
  }

  function computeMinimapFrustumCorners() {
    if (!viewer || !viewer.map || !viewer.map.worldScene || !canvas) return null;
    let cam = viewer.map.worldScene.camera;
    if (!cam) return null;
    if (typeof cam.update === 'function') {
      cam.update();
    }
    if (!cam.viewProjectionMatrix) return null;
    let invVP = invertMat4(cam.viewProjectionMatrix);
    if (!invVP) return null;

    let w = Math.max(100, canvas.clientWidth || canvas.width || 800);
    let h = Math.max(100, canvas.clientHeight || canvas.height || 600);
    let planeZ = cameraState.target[2] || 0;
    let maxReach = Math.max(2500, Math.min(28000, cameraState.distance * 4.5));

    let screenCorners = [
      [0, 0],
      [w, 0],
      [w, h],
      [0, h]
    ];

    let result = [];
    for (let i = 0; i < 4; i++) {
      let sx = screenCorners[i][0];
      let sy = screenCorners[i][1];
      let ndcX = (sx / w) * 2 - 1;
      let ndcY = 1 - (sy / h) * 2;
      let p0 = unprojectNdc(ndcX, ndcY, -1, invVP);
      let p1 = unprojectNdc(ndcX, ndcY, 1, invVP);
      let dx = p1[0] - p0[0];
      let dy = p1[1] - p0[1];
      let dz = p1[2] - p0[2];
      let len = Math.hypot(dx, dy, dz) || 1;
      dx /= len; dy /= len; dz /= len;

      let wx, wy;
      if (dz < -0.02) {
        let t = Math.min(maxReach, Math.max(20, (planeZ - p0[2]) / dz));
        wx = p0[0] + dx * t;
        wy = p0[1] + dy * t;
      } else {
        wx = p0[0] + dx * maxReach;
        wy = p0[1] + dy * maxReach;
      }
      if (!Number.isFinite(wx) || !Number.isFinite(wy)) return null;
      result.push(wx, wy);
    }
    return result;
  }

  function notifyCameraViewChanged() {
    let corners = computeMinimapFrustumCorners();
    let deg = Math.round((((cameraState.horizontalAngle * 180) / Math.PI) + 90 + 360) % 360);
    let aoa = Math.round(270 + ((cameraState.verticalAngle * 180) / Math.PI));
    postMsg({
      type: 'camera_view_changed',
      targetX: cameraState.target[0],
      targetY: cameraState.target[1],
      distance: Math.round(cameraState.distance),
      angleDeg: deg,
      aoaDeg: aoa,
      corners: corners || []
    });
  }

  function sampleCameraTargetHeight(x, y) {
    if (!viewer || !viewer.map) return 0;
    if (typeof viewer.map.cameraHeightAt === 'function') {
      return viewer.map.cameraHeightAt(x, y);
    }
    if (typeof viewer.map.heightAt === 'function') {
      return viewer.map.heightAt(x, y);
    }
    return 0;
  }

  function updateCamera() {
    if (!viewer || !viewer.map || !viewer.map.worldScene) return;

    let scene = viewer.map.worldScene;
    let phi = Math.min(Math.max(0.015, cameraState.verticalAngle), Math.PI / 2 - 0.04);
    cameraState.verticalAngle = phi;
    let theta = cameraState.horizontalAngle;
    let d = cameraState.distance;

    let x = d * Math.sin(phi) * Math.sin(theta) + cameraState.target[0];
    let y = -d * Math.sin(phi) * Math.cos(theta) + cameraState.target[1];
    let z = d * Math.cos(phi) + cameraState.target[2];

    scene.camera.moveToAndFace([x, y, z], cameraState.target, [0, 0, 1]);
    if (typeof scene.camera.update === 'function') {
      scene.camera.update();
    }
    notifyCameraViewChanged();
  }

  function resizeCanvas() {
    let w = Math.max(canvas.parentElement.clientWidth || 400, 50);
    let h = Math.max(canvas.parentElement.clientHeight || 400, 50);
    if (canvas.width !== w || canvas.height !== h) {
      canvas.width = w;
      canvas.height = h;
    }
    if (overlayCanvas && (overlayCanvas.width !== w || overlayCanvas.height !== h)) {
      overlayCanvas.width = w;
      overlayCanvas.height = h;
    }
    if (viewer && viewer.map && viewer.map.worldScene) {
      viewer.map.worldScene.viewport = [0, 0, w, h];
      viewer.map.worldScene.camera.perspective(Math.PI / 4, w / h, 100, 35000);
      if (typeof viewer.map.worldScene.camera.update === 'function') {
        viewer.map.worldScene.camera.update();
      }
      notifyCameraViewChanged();
    }
  }

  window.addEventListener('resize', resizeCanvas);
  resizeCanvas();

  function invertMat4(m) {
    let out = new Float32Array(16);
    let a00 = m[0], a01 = m[1], a02 = m[2], a03 = m[3];
    let a10 = m[4], a11 = m[5], a12 = m[6], a13 = m[7];
    let a20 = m[8], a21 = m[9], a22 = m[10], a23 = m[11];
    let a30 = m[12], a31 = m[13], a32 = m[14], a33 = m[15];

    let b00 = a00 * a11 - a01 * a10;
    let b01 = a00 * a12 - a02 * a10;
    let b02 = a00 * a13 - a03 * a10;
    let b03 = a01 * a12 - a02 * a11;
    let b04 = a01 * a13 - a03 * a11;
    let b05 = a02 * a13 - a03 * a12;
    let b06 = a20 * a31 - a21 * a30;
    let b07 = a20 * a32 - a22 * a30;
    let b08 = a20 * a33 - a23 * a30;
    let b09 = a21 * a32 - a22 * a31;
    let b10 = a21 * a33 - a23 * a31;
    let b11 = a22 * a33 - a23 * a32;

    let det = b00 * b11 - b01 * b10 + b02 * b09 + b03 * b08 - b04 * b07 + b05 * b06;
    if (!det) return null;
    det = 1.0 / det;

    out[0] = (a11 * b11 - a12 * b10 + a13 * b09) * det;
    out[1] = (a02 * b10 - a01 * b11 - a03 * b09) * det;
    out[2] = (a31 * b05 - a32 * b04 + a33 * b03) * det;
    out[3] = (a22 * b04 - a21 * b05 - a23 * b03) * det;
    out[4] = (a12 * b08 - a10 * b11 - a13 * b07) * det;
    out[5] = (a00 * b11 - a02 * b08 + a03 * b07) * det;
    out[6] = (a32 * b02 - a30 * b05 - a33 * b01) * det;
    out[7] = (a20 * b05 - a22 * b02 + a23 * b01) * det;
    out[8] = (a10 * b10 - a11 * b08 + a13 * b06) * det;
    out[9] = (a01 * b08 - a00 * b10 - a03 * b06) * det;
    out[10] = (a30 * b04 - a31 * b02 + a33 * b00) * det;
    out[11] = (a21 * b02 - a20 * b04 - a23 * b00) * det;
    out[12] = (a11 * b07 - a10 * b09 - a12 * b06) * det;
    out[13] = (a00 * b09 - a01 * b07 + a02 * b06) * det;
    out[14] = (a31 * b01 - a30 * b03 - a32 * b00) * det;
    out[15] = (a20 * b03 - a21 * b01 + a22 * b00) * det;
    return out;
  }

  function unprojectNdc(ndcX, ndcY, ndcZ, invVP) {
    let x = ndcX * invVP[0] + ndcY * invVP[4] + ndcZ * invVP[8] + invVP[12];
    let y = ndcX * invVP[1] + ndcY * invVP[5] + ndcZ * invVP[9] + invVP[13];
    let z = ndcX * invVP[2] + ndcY * invVP[6] + ndcZ * invVP[10] + invVP[14];
    let w = ndcX * invVP[3] + ndcY * invVP[7] + ndcZ * invVP[11] + invVP[15];
    if (Math.abs(w) < 1e-8) return null;
    return [x / w, y / w, z / w];
  }

  function projectWorld(wx, wy, wz, vp) {
    let x = wx * vp[0] + wy * vp[4] + wz * vp[8] + vp[12];
    let y = wx * vp[1] + wy * vp[5] + wz * vp[9] + vp[13];
    let w = wx * vp[3] + wy * vp[7] + wz * vp[11] + vp[15];
    if (w <= 0.001) return null;
    let ndcX = x / w;
    let ndcY = y / w;
    return [
      (ndcX + 1) * 0.5 * overlayCanvas.width,
      (1 - ndcY) * 0.5 * overlayCanvas.height
    ];
  }

  function raycastRay(clientX, clientY) {
    if (!viewer || !viewer.map || !viewer.map.worldScene) return null;
    let cam = viewer.map.worldScene.camera;
    if (!cam || !cam.viewProjectionMatrix) return null;

    let invVP = invertMat4(cam.viewProjectionMatrix);
    if (!invVP) return null;

    let rect = canvas.getBoundingClientRect();
    let w = Math.max(rect.width, 1);
    let h = Math.max(rect.height, 1);
    let ndcX = ((clientX - rect.left) / w) * 2 - 1;
    let ndcY = 1 - ((clientY - rect.top) / h) * 2;

    let p0 = unprojectNdc(ndcX, ndcY, -1, invVP);
    let p1 = unprojectNdc(ndcX, ndcY, 1, invVP);
    if (!p0 || !p1) return null;
    return [p0, p1];
  }

  function raycastTerrain(clientX, clientY) {
    let ray = raycastRay(clientX, clientY);
    if (!ray) return null;
    let p0 = ray[0], p1 = ray[1];

    let dx = p1[0] - p0[0];
    let dy = p1[1] - p0[1];
    let dz = p1[2] - p0[2];
    let len = Math.hypot(dx, dy, dz);
    if (len < 1e-6) return null;
    dx /= len; dy /= len; dz /= len;

    let useRawTerrain = brushState && brushState.active && typeof viewer.map.terrainHeightAt === 'function';
    let sampleHeight = useRawTerrain
      ? (x, y) => viewer.map.terrainHeightAt(x, y)
      : (typeof viewer.map.heightAt === 'function' ? (x, y) => viewer.map.heightAt(x, y) : () => 0);
    let hasWalkables = !useRawTerrain && !!(viewer.map._w3sWalkableSurfaces && viewer.map._w3sWalkableSurfaces.count > 0);
    let step = hasWalkables ? 32 : 64;
    let maxDist = Math.max(cameraState.distance * 4, 16000);
    let prevT = 20;

    for (let t = 20; t <= maxDist; t += step) {
      let px = p0[0] + dx * t;
      let py = p0[1] + dy * t;
      let pz = p0[2] + dz * t;
      let th = sampleHeight(px, py);
      if (pz <= th) {
        let lo = prevT;
        let hi = t;
        for (let i = 0; i < 12; i++) {
          let mid = 0.5 * (lo + hi);
          let mx = p0[0] + dx * mid;
          let my = p0[1] + dy * mid;
          let mz = p0[2] + dz * mid;
          let mh = sampleHeight(mx, my);
          if (mz <= mh) hi = mid;
          else lo = mid;
        }
        let ft = 0.5 * (lo + hi);
        let hx = p0[0] + dx * ft;
        let hy = p0[1] + dy * ft;
        let hz = sampleHeight(hx, hy);
        return [hx, hy, hz];
      }
      prevT = t;
    }

    if (Math.abs(dz) > 1e-4) {
      let tPlane = ((cameraState.target[2] || 0) - p0[2]) / dz;
      if (tPlane > 0) {
        let hx = p0[0] + dx * tPlane;
        let hy = p0[1] + dy * tPlane;
        let hz = typeof viewer.map.heightAt === 'function' ? sampleHeight(hx, hy) : (cameraState.target[2] || 0);
        return [hx, hy, hz];
      }
    }
    return null;
  }

  function getBrushWorldRadius() {
    let cells = 1.55;
    if (brushState.size <= 1) cells = 0.75;
    else if (brushState.size === 2) cells = 1.55;
    else if (brushState.size === 3) cells = 2.55;
    else if (brushState.size <= 5) cells = 4.05;
    else cells = Math.max(5.5, brushState.size * 0.8);
    return cells * 128;
  }

  function drawWorldRing(wx0, wy0, wzBase, radius, color, lineWidth, facingAngle, vp) {
    let hasHeight = typeof viewer.map.heightAt === 'function';
    overlayCtx.save();
    overlayCtx.strokeStyle = color;
    overlayCtx.lineWidth = lineWidth;
    overlayCtx.beginPath();

    let segs = 28;
    let started = false;
    for (let i = 0; i <= segs; i++) {
      let a = (i / segs) * Math.PI * 2;
      let px = wx0 + Math.cos(a) * radius;
      let py = wy0 + Math.sin(a) * radius;
      let pz = (hasHeight ? viewer.map.heightAt(px, py) : wzBase) + 8;
      let sp = projectWorld(px, py, pz, vp);
      if (!sp) continue;
      if (!started) {
        overlayCtx.moveTo(sp[0], sp[1]);
        started = true;
      } else {
        overlayCtx.lineTo(sp[0], sp[1]);
      }
    }
    if (started) overlayCtx.stroke();

    if (typeof facingAngle === 'number') {
      let c0 = projectWorld(wx0, wy0, wzBase + 10, vp);
      let tx = wx0 + Math.cos(facingAngle) * (radius * 1.45);
      let ty = wy0 + Math.sin(facingAngle) * (radius * 1.45);
      let tz = (hasHeight ? viewer.map.heightAt(tx, ty) : wzBase) + 10;
      let c1 = projectWorld(tx, ty, tz, vp);
      if (c0 && c1) {
        overlayCtx.strokeStyle = '#FFE044';
        overlayCtx.lineWidth = 2.5;
        overlayCtx.beginPath();
        overlayCtx.moveTo(c0[0], c0[1]);
        overlayCtx.lineTo(c1[0], c1[1]);
        overlayCtx.stroke();

        overlayCtx.fillStyle = '#FFE044';
        overlayCtx.beginPath();
        overlayCtx.arc(c1[0], c1[1], 4, 0, Math.PI * 2);
        overlayCtx.fill();
      }
    }
    overlayCtx.restore();
  }

  function drawProjectedSegment(ax, ay, bx, by, subSegs, hasHeight, vp) {
    let started = false;
    for (let s = 0; s <= subSegs; s++) {
      let t = s / subSegs;
      let px = ax + (bx - ax) * t;
      let py = ay + (by - ay) * t;
      let pz = (hasHeight ? viewer.map.heightAt(px, py) : 0) + 6;
      let sp = projectWorld(px, py, pz, vp);
      if (!sp) {
        started = false;
        continue;
      }
      if (!started) {
        overlayCtx.moveTo(sp[0], sp[1]);
        started = true;
      } else {
        overlayCtx.lineTo(sp[0], sp[1]);
      }
    }
  }

  function drawTerrainGridOverlay(vp, hasHeight) {
    if (!viewer || !viewer.map || !viewer.map.centerOffset || !viewer.map.mapSize) return;
    const level = layerState.terrainMode === 1
      ? 1
      : (layerState.gridLevel > 0 ? layerState.gridLevel : (layerState.showGrid ? 1 : 0));
    if (level <= 0) return;

    let ox = viewer.map.centerOffset[0];
    let oy = viewer.map.centerOffset[1];
    let maxWx = ox + (viewer.map.mapSize[0] - 1) * 128;
    let maxWy = oy + (viewer.map.mapSize[1] - 1) * 128;

    let span = Math.min(6144, Math.max(2048, cameraState.distance * 1.25));
    let sub = Math.max(4, Math.round((span * 2) / 512));

    overlayCtx.save();

    // Level 1: Small 128-unit tile grid (soft gray, or bright cyan-green in Wireframe mode)
    if (level === 1 && cameraState.distance <= 5600) {
      let minX = Math.max(ox, Math.floor((cameraState.target[0] - span - ox) / 128) * 128 + ox);
      let maxX = Math.min(maxWx, Math.ceil((cameraState.target[0] + span - ox) / 128) * 128 + ox);
      let minY = Math.max(oy, Math.floor((cameraState.target[1] - span - oy) / 128) * 128 + oy);
      let maxY = Math.min(maxWy, Math.ceil((cameraState.target[1] + span - oy) / 128) * 128 + oy);
      overlayCtx.lineWidth = layerState.terrainMode === 1 ? 1.15 : 1;
      overlayCtx.strokeStyle = layerState.terrainMode === 1
        ? 'rgba(120, 240, 180, 0.55)'
        : 'rgba(220, 225, 235, 0.22)';
      overlayCtx.beginPath();
      for (let x = minX; x <= maxX; x += 128) {
        if (Math.round(x - ox) % 512 === 0) continue;
        drawProjectedSegment(x, minY, x, maxY, sub, hasHeight, vp);
      }
      for (let y = minY; y <= maxY; y += 128) {
        if (Math.round(y - oy) % 512 === 0) continue;
        drawProjectedSegment(minX, y, maxX, y, sub, hasHeight, vp);
      }
      overlayCtx.stroke();
    }

    // Level 1 & 2: Medium 512-unit (4x4 cell) grid — classic WE white lines
    if (level <= 2) {
      let minX = Math.max(ox, Math.floor((cameraState.target[0] - span - ox) / 512) * 512 + ox);
      let maxX = Math.min(maxWx, Math.ceil((cameraState.target[0] + span - ox) / 512) * 512 + ox);
      let minY = Math.max(oy, Math.floor((cameraState.target[1] - span - oy) / 512) * 512 + oy);
      let maxY = Math.min(maxWy, Math.ceil((cameraState.target[1] + span - oy) / 512) * 512 + oy);
      overlayCtx.strokeStyle = 'rgba(255, 255, 255, 0.42)';
      overlayCtx.lineWidth = 1.15;
      overlayCtx.beginPath();
      for (let x = minX; x <= maxX; x += 512) {
        if (Math.round(x - ox) % 2048 === 0) continue;
        drawProjectedSegment(x, minY, x, maxY, sub, hasHeight, vp);
      }
      for (let y = minY; y <= maxY; y += 512) {
        if (Math.round(y - oy) % 2048 === 0) continue;
        drawProjectedSegment(minX, y, maxX, y, sub, hasHeight, vp);
      }
      overlayCtx.stroke();
    }

    // Level 1, 2 & 3: Large 2048-unit (16x16 cell) grid — classic WE yellow major lines
    {
      let largeSpan = Math.min(12288, Math.max(4096, cameraState.distance * 1.6));
      let minX = Math.max(ox, Math.floor((cameraState.target[0] - largeSpan - ox) / 2048) * 2048 + ox);
      let maxX = Math.min(maxWx, Math.ceil((cameraState.target[0] + largeSpan - ox) / 2048) * 2048 + ox);
      let minY = Math.max(oy, Math.floor((cameraState.target[1] - largeSpan - oy) / 2048) * 2048 + oy);
      let maxY = Math.min(maxWy, Math.ceil((cameraState.target[1] + largeSpan - oy) / 2048) * 2048 + oy);
      overlayCtx.strokeStyle = 'rgba(255, 232, 85, 0.62)';
      overlayCtx.lineWidth = 1.45;
      overlayCtx.beginPath();
      for (let x = minX; x <= maxX; x += 2048) {
        drawProjectedSegment(x, minY, x, maxY, sub, hasHeight, vp);
      }
      for (let y = minY; y <= maxY; y += 2048) {
        drawProjectedSegment(minX, y, maxX, y, sub, hasHeight, vp);
      }
      overlayCtx.stroke();
    }

    overlayCtx.restore();
  }

  function buildRectPerimeterPoints(l, b, r, t) {
    let minX = Math.min(l, r), maxX = Math.max(l, r);
    let minY = Math.min(b, t), maxY = Math.max(b, t);
    let corners = [[minX, minY], [maxX, minY], [maxX, maxY], [minX, maxY]];
    let pts = [];
    for (let e = 0; e < 4; e++) {
      let cA = corners[e], cB = corners[(e + 1) % 4];
      for (let s = 0; s < 4; s++) {
        let f = s / 4;
        pts.push([cA[0] + (cB[0] - cA[0]) * f, cA[1] + (cB[1] - cA[1]) * f]);
      }
    }
    return pts;
  }

  function drawRegionsOverlay(vp, hasHeight) {
    let showAll = layerState.showRegions || editorState.mode === 'select_region' || editorState.mode === 'place_region';
    if (!showAll && regionState.selectedNumber === null && !regionState.createDraft) return;

    const renderRect = (reg, isSelected, isDraft) => {
      let pts = buildRectPerimeterPoints(reg.left, reg.bottom, reg.right, reg.top);
      let screenPts = [];
      for (let p of pts) {
        let pz = (hasHeight ? viewer.map.heightAt(p[0], p[1]) : 0) + 12;
        let sp = projectWorld(p[0], p[1], pz, vp);
        if (sp) screenPts.push(sp);
      }
      if (screenPts.length < 3) return;

      let r = typeof reg.colorR === 'number' ? reg.colorR : 96;
      let g = typeof reg.colorG === 'number' ? reg.colorG : 185;
      let b = typeof reg.colorB === 'number' ? reg.colorB : 255;

      overlayCtx.save();
      overlayCtx.beginPath();
      overlayCtx.moveTo(screenPts[0][0], screenPts[0][1]);
      for (let i = 1; i < screenPts.length; i++) {
        overlayCtx.lineTo(screenPts[i][0], screenPts[i][1]);
      }
      overlayCtx.closePath();

      overlayCtx.fillStyle = isDraft
        ? 'rgba(0, 255, 200, 0.22)'
        : `rgba(${r}, ${g}, ${b}, ${isSelected ? 0.34 : 0.18})`;
      overlayCtx.fill();

      if (isDraft) overlayCtx.setLineDash([6, 4]);
      overlayCtx.strokeStyle = isDraft
        ? '#00FFE5'
        : isSelected
          ? '#FFE44D'
          : `rgb(${r}, ${g}, ${b})`;
      overlayCtx.lineWidth = isSelected ? 2.6 : 1.6;
      overlayCtx.stroke();
      overlayCtx.setLineDash([]);

      let cx = (reg.left + reg.right) * 0.5;
      let cy = (reg.bottom + reg.top) * 0.5;
      let cz = (hasHeight ? viewer.map.heightAt(cx, cy) : 0) + 14;
      let labelPt = projectWorld(cx, cy, cz, vp);
      if (labelPt && reg.name) {
        overlayCtx.font = 'bold 11px Segoe UI, sans-serif';
        let tw = overlayCtx.measureText(reg.name).width;
        overlayCtx.fillStyle = 'rgba(14, 18, 24, 0.78)';
        overlayCtx.fillRect(labelPt[0] - tw * 0.5 - 5, labelPt[1] - 9, tw + 10, 17);
        overlayCtx.fillStyle = isSelected ? '#FFE44D' : '#F2F6FA';
        overlayCtx.textAlign = 'center';
        overlayCtx.textBaseline = 'middle';
        overlayCtx.fillText(reg.name, labelPt[0], labelPt[1]);
      }

      if (isSelected && !isDraft) {
        let minX = Math.min(reg.left, reg.right), maxX = Math.max(reg.left, reg.right);
        let minY = Math.min(reg.bottom, reg.top), maxY = Math.max(reg.bottom, reg.top);
        let midX = (minX + maxX) * 0.5, midY = (minY + maxY) * 0.5;
        let handles = [
          [minX, maxY, true],
          [midX, maxY, false],
          [maxX, maxY, true],
          [maxX, midY, false],
          [maxX, minY, true],
          [midX, minY, false],
          [minX, minY, true],
          [minX, midY, false]
        ];
        for (let h of handles) {
          let hz = (hasHeight ? viewer.map.heightAt(h[0], h[1]) : 0) + 12;
          let hp = projectWorld(h[0], h[1], hz, vp);
          if (!hp) continue;
          let sz = h[2] ? 4.5 : 3.5;
          overlayCtx.fillStyle = h[2] ? '#FFFFFF' : '#FFE44D';
          overlayCtx.strokeStyle = '#111111';
          overlayCtx.lineWidth = 1.5;
          overlayCtx.fillRect(hp[0] - sz, hp[1] - sz, sz * 2, sz * 2);
          overlayCtx.strokeRect(hp[0] - sz, hp[1] - sz, sz * 2, sz * 2);
        }
      }

      if ((isDraft || (isSelected && regionState.dragMode)) && labelPt) {
        let rw = Math.round(Math.abs(reg.right - reg.left));
        let rh = Math.round(Math.abs(reg.top - reg.bottom));
        let dimTxt = `${rw} × ${rh}`;
        overlayCtx.font = '600 10.5px Segoe UI, sans-serif';
        let dw = overlayCtx.measureText(dimTxt).width + 10;
        overlayCtx.fillStyle = 'rgba(14, 18, 24, 0.86)';
        overlayCtx.fillRect(labelPt[0] - dw * 0.5, labelPt[1] + 11, dw, 16);
        overlayCtx.fillStyle = '#7CEEFF';
        overlayCtx.textAlign = 'center';
        overlayCtx.textBaseline = 'middle';
        overlayCtx.fillText(dimTxt, labelPt[0], labelPt[1] + 19);
      }
      overlayCtx.restore();
    };

    for (let reg of regionState.regions) {
      let isSel = reg.creationNumber === regionState.selectedNumber;
      if (!showAll && !isSel) continue;
      renderRect(reg, isSel, false);
    }
    if (regionState.createDraft) {
      renderRect(regionState.createDraft, true, true);
    }
  }

  function findRegionHandleOrHit(wx, wy) {
    let tol = Math.max(96, cameraState.distance * 0.045);
    let selected = regionState.regions.find(r => r.creationNumber === regionState.selectedNumber);
    if (selected) {
      let minX = Math.min(selected.left, selected.right), maxX = Math.max(selected.left, selected.right);
      let minY = Math.min(selected.bottom, selected.top), maxY = Math.max(selected.bottom, selected.top);
      let midX = (minX + maxX) * 0.5, midY = (minY + maxY) * 0.5;
      let handles = [
        ['nw', minX, maxY],
        ['ne', maxX, maxY],
        ['sw', minX, minY],
        ['se', maxX, minY],
        ['n', midX, maxY],
        ['s', midX, minY],
        ['w', minX, midY],
        ['e', maxX, midY]
      ];
      for (let h of handles) {
        if (Math.hypot(wx - h[1], wy - h[2]) <= tol) {
          return { region: selected, mode: h[0] };
        }
      }
    }

    let best = null;
    let bestArea = Infinity;
    for (let reg of regionState.regions) {
      let minX = Math.min(reg.left, reg.right), maxX = Math.max(reg.left, reg.right);
      let minY = Math.min(reg.bottom, reg.top), maxY = Math.max(reg.bottom, reg.top);
      if (wx >= minX && wx <= maxX && wy >= minY && wy <= maxY) {
        let area = Math.max(1, (maxX - minX) * (maxY - minY));
        if (area < bestArea) {
          bestArea = area;
          best = reg;
        }
      }
    }
    return best ? { region: best, mode: 'move' } : null;
  }

  function computeCameraEyeAndBasis(cam, hasHeight) {
    let tx = cam.targetX || 0;
    let ty = cam.targetY || 0;
    let gz = hasHeight ? viewer.map.heightAt(tx, ty) : 0;
    let tz = gz + (cam.zOffset || 0);
    let dist = Math.max(100, Math.min(20000, cam.distance || 1650));
    let rot = typeof cam.rotation === 'number' ? cam.rotation : 90;
    let theta = ((rot - 90) * Math.PI) / 180;
    let aoa = typeof cam.angleOfAttack === 'number' ? cam.angleOfAttack : 304;
    if (aoa < 180) aoa += 360;
    let phi = Math.min(Math.max(0.08, ((aoa - 270) * Math.PI) / 180), Math.PI / 2 - 0.04);

    let ex = tx + dist * Math.sin(phi) * Math.sin(theta);
    let ey = ty - dist * Math.sin(phi) * Math.cos(theta);
    let ez = tz + dist * Math.cos(phi);

    // Forward, right, up basis vectors for frustum cone
    let fx = tx - ex, fy = ty - ey, fz = tz - ez;
    let fl = Math.hypot(fx, fy, fz) || 1;
    fx /= fl; fy /= fl; fz /= fl;
    // right = normalize(forward x [0,0,1])
    let rx = fy, ry = -fx, rz = 0;
    let rl = Math.hypot(rx, ry, rz) || 1;
    rx /= rl; ry /= rl;
    // up = right x forward
    let ux = ry * fz - rz * fy;
    let uy = rz * fx - rx * fz;
    let uz = rx * fy - ry * fx;

    return {
      eye: [ex, ey, ez],
      target: [tx, ty, tz],
      fwd: [fx, fy, fz],
      right: [rx, ry, rz],
      up: [ux, uy, uz],
      dist,
      fovDeg: cam.fieldOfView > 10 ? cam.fieldOfView : 70
    };
  }

  function drawCamerasOverlay(vp, hasHeight) {
    let showAll = layerState.showCameras || editorState.mode === 'camera';
    if (!showAll || !cameraPreviewState.cameras || cameraPreviewState.cameras.length === 0) return;

    overlayCtx.save();
    for (let i = 0; i < cameraPreviewState.cameras.length; i++) {
      let cam = cameraPreviewState.cameras[i];
      let isSel = i === cameraPreviewState.selectedIndex;
      let info = computeCameraEyeAndBasis(cam, hasHeight);

      let coneLen = Math.min(Math.max(260, info.dist * 0.42), 900);
      let halfV = Math.tan(((info.fovDeg * 0.5) * Math.PI) / 180) * coneLen * 0.55;
      let halfH = halfV * 1.45;
      let bcx = info.eye[0] + info.fwd[0] * coneLen;
      let bcy = info.eye[1] + info.fwd[1] * coneLen;
      let bcz = info.eye[2] + info.fwd[2] * coneLen;

      let corners3d = [
        [bcx - info.right[0] * halfH + info.up[0] * halfV, bcy - info.right[1] * halfH + info.up[1] * halfV, bcz - info.right[2] * halfH + info.up[2] * halfV],
        [bcx + info.right[0] * halfH + info.up[0] * halfV, bcy + info.right[1] * halfH + info.up[1] * halfV, bcz + info.right[2] * halfH + info.up[2] * halfV],
        [bcx + info.right[0] * halfH - info.up[0] * halfV, bcy + info.right[1] * halfH - info.up[1] * halfV, bcz + info.right[2] * halfH - info.up[2] * halfV],
        [bcx - info.right[0] * halfH - info.up[0] * halfV, bcy - info.right[1] * halfH - info.up[1] * halfV, bcz - info.right[2] * halfH - info.up[2] * halfV]
      ];

      let pEye = projectWorld(info.eye[0], info.eye[1], info.eye[2], vp);
      let pTarget = projectWorld(info.target[0], info.target[1], info.target[2] + 10, vp);
      let pCorners = corners3d.map(c => projectWorld(c[0], c[1], c[2], vp));

      let strokeColor = isSel ? '#FFE44D' : '#58D5FF';
      let fillColor = isSel ? 'rgba(255, 228, 77, 0.14)' : 'rgba(88, 213, 255, 0.10)';

      // Sightline from eye to target
      if (pEye && pTarget) {
        overlayCtx.strokeStyle = isSel ? 'rgba(255, 228, 77, 0.72)' : 'rgba(88, 213, 255, 0.45)';
        overlayCtx.lineWidth = isSel ? 1.8 : 1.2;
        overlayCtx.setLineDash([5, 4]);
        overlayCtx.beginPath();
        overlayCtx.moveTo(pEye[0], pEye[1]);
        overlayCtx.lineTo(pTarget[0], pTarget[1]);
        overlayCtx.stroke();
        overlayCtx.setLineDash([]);
      }

      // Frustum pyramid wireframe & subtle fill
      if (pEye && pCorners.every(Boolean)) {
        overlayCtx.fillStyle = fillColor;
        overlayCtx.strokeStyle = strokeColor;
        overlayCtx.lineWidth = isSel ? 2.0 : 1.3;

        overlayCtx.beginPath();
        overlayCtx.moveTo(pCorners[0][0], pCorners[0][1]);
        for (let k = 1; k < 4; k++) overlayCtx.lineTo(pCorners[k][0], pCorners[k][1]);
        overlayCtx.closePath();
        overlayCtx.fill();
        overlayCtx.stroke();

        overlayCtx.beginPath();
        for (let k = 0; k < 4; k++) {
          overlayCtx.moveTo(pEye[0], pEye[1]);
          overlayCtx.lineTo(pCorners[k][0], pCorners[k][1]);
        }
        overlayCtx.stroke();

        // Eye marker
        overlayCtx.fillStyle = strokeColor;
        overlayCtx.beginPath();
        overlayCtx.arc(pEye[0], pEye[1], isSel ? 5.5 : 4, 0, Math.PI * 2);
        overlayCtx.fill();
        overlayCtx.strokeStyle = '#111111';
        overlayCtx.lineWidth = 1.2;
        overlayCtx.stroke();
      }

      // Target crosshair & label
      if (pTarget) {
        overlayCtx.strokeStyle = strokeColor;
        overlayCtx.lineWidth = isSel ? 2.2 : 1.5;
        let s = isSel ? 8 : 6;
        overlayCtx.beginPath();
        overlayCtx.moveTo(pTarget[0] - s, pTarget[1]);
        overlayCtx.lineTo(pTarget[0] + s, pTarget[1]);
        overlayCtx.moveTo(pTarget[0], pTarget[1] - s);
        overlayCtx.lineTo(pTarget[0], pTarget[1] + s);
        overlayCtx.stroke();

        let label = cam.name || `Camera ${i + 1}`;
        overlayCtx.font = 'bold 11px Segoe UI, sans-serif';
        let tw = overlayCtx.measureText(label).width + 10;
        let lx = (pEye ? pEye[0] : pTarget[0]);
        let ly = (pEye ? pEye[1] - 16 : pTarget[1] - 16);
        overlayCtx.fillStyle = 'rgba(14, 18, 24, 0.82)';
        overlayCtx.fillRect(lx - tw * 0.5, ly - 8, tw, 16);
        overlayCtx.fillStyle = strokeColor;
        overlayCtx.textAlign = 'center';
        overlayCtx.textBaseline = 'middle';
        overlayCtx.fillText(label, lx, ly);
      }
    }
    overlayCtx.restore();
  }

  function findCameraHit(clientX, clientY) {
    if (!viewer || !viewer.map || !viewer.map.worldScene || !viewer.map.worldScene.camera) return -1;
    let showAll = layerState.showCameras || editorState.mode === 'camera';
    if (!showAll || !cameraPreviewState.cameras || cameraPreviewState.cameras.length === 0) return -1;
    let vp = viewer.map.worldScene.camera.viewProjectionMatrix;
    let hasHeight = typeof viewer.map.heightAt === 'function';
    let rect = canvas.getBoundingClientRect();
    let sx = clientX - rect.left;
    let sy = clientY - rect.top;

    let bestIdx = -1;
    let bestDist = 20;
    for (let i = 0; i < cameraPreviewState.cameras.length; i++) {
      let info = computeCameraEyeAndBasis(cameraPreviewState.cameras[i], hasHeight);
      let pTarget = projectWorld(info.target[0], info.target[1], info.target[2] + 10, vp);
      let pEye = projectWorld(info.eye[0], info.eye[1], info.eye[2], vp);
      if (pTarget) {
        let d = Math.hypot(sx - pTarget[0], sy - pTarget[1]);
        if (d < bestDist) { bestDist = d; bestIdx = i; }
      }
      if (pEye) {
        let d = Math.hypot(sx - pEye[0], sy - pEye[1]);
        if (d < bestDist) { bestDist = d; bestIdx = i; }
      }
    }
    return bestIdx;
  }

  function hitTestSelectedFacingHandle(clientX, clientY) {
    if (!viewer || !viewer.map || !viewer.map.worldScene || !viewer.map.worldScene.camera) return false;
    if (editorState.mode !== 'select' || !editorState.selectedEntities || editorState.selectedEntities.length === 0) return false;
    let first = editorState.selectedEntities[0];
    let live = typeof viewer.map.getEntityTransform === 'function'
      ? viewer.map.getEntityTransform(first.kind, first.creationNumber)
      : first;
    if (!live) return false;
    let vp = viewer.map.worldScene.camera.viewProjectionMatrix;
    let hasHeight = typeof viewer.map.heightAt === 'function';
    let rad = Math.max(52, 68 * (live.scale || 1));
    let ang = typeof live.angle === 'number' ? live.angle : 0;
    let tx = live.x + Math.cos(ang) * (rad * 1.45);
    let ty = live.y + Math.sin(ang) * (rad * 1.45);
    let tz = (hasHeight ? viewer.map.heightAt(tx, ty) : (live.z || 0)) + 10;
    let tip = projectWorld(tx, ty, tz, vp);
    if (!tip) return false;
    let rect = canvas.getBoundingClientRect();
    let sx = clientX - rect.left;
    let sy = clientY - rect.top;
    return Math.hypot(sx - tip[0], sy - tip[1]) <= 14;
  }

  function drawBoundsOverlay(vp, hasHeight) {
    if (!viewer || !viewer.map || !viewer.map.centerOffset || !viewer.map.mapSize) return;
    const vis = viewer.map._w3sVisuals;
    const ox = viewer.map.centerOffset[0];
    const oy = viewer.map.centerOffset[1];
    const fullMaxX = ox + (viewer.map.mapSize[0] - 1) * 128;
    const fullMaxY = oy + (viewer.map.mapSize[1] - 1) * 128;

    const strokeWorldBox = (minX, minY, maxX, maxY, color, width, dashed, label) => {
      const pts = buildRectPerimeterPoints(minX, minY, maxX, maxY);
      const spList = [];
      for (const p of pts) {
        const pz = (hasHeight ? viewer.map.heightAt(p[0], p[1]) : 0) + 18;
        spList.push(projectWorld(p[0], p[1], pz, vp));
      }
      if (spList.some(s => !s)) return;
      overlayCtx.save();
      overlayCtx.strokeStyle = color;
      overlayCtx.lineWidth = width;
      if (dashed) overlayCtx.setLineDash([8, 5]);
      overlayCtx.beginPath();
      overlayCtx.moveTo(spList[0][0], spList[0][1]);
      for (let i = 1; i < spList.length; i++) overlayCtx.lineTo(spList[i][0], spList[i][1]);
      overlayCtx.closePath();
      overlayCtx.stroke();
      if (label) {
        const cx = (minX + maxX) * 0.5;
        const cz = (hasHeight ? viewer.map.heightAt(cx, maxY) : 0) + 28;
        const lp = projectWorld(cx, maxY, cz, vp);
        if (lp) {
          overlayCtx.setLineDash([]);
          overlayCtx.font = 'bold 11px Segoe UI, sans-serif';
          overlayCtx.fillStyle = color;
          overlayCtx.textAlign = 'center';
          overlayCtx.fillText(label, lp[0], lp[1] - 4);
        }
      }
      overlayCtx.restore();
    };

    if (vis && Array.isArray(vis.complements)) {
      const [cL, cR, cB, cT] = vis.complements;
      const pMinX = ox + Math.max(0, cL) * 128;
      const pMaxX = fullMaxX - Math.max(0, cR) * 128;
      const pMinY = oy + Math.max(0, cB) * 128;
      const pMaxY = fullMaxY - Math.max(0, cT) * 128;
      if (pMaxX > pMinX && pMaxY > pMinY) {
        strokeWorldBox(pMinX, pMinY, pMaxX, pMaxY, 'rgba(255, 212, 70, 0.88)', 1.8, true, 'Playable Map Area');
      }
    }

    if (vis && vis.cameraBounds) {
      const cb = vis.cameraBounds;
      strokeWorldBox(cb.minX, cb.minY, cb.maxX, cb.maxY, 'rgba(64, 215, 255, 0.95)', 2.2, false, 'Camera Bounds');
    }
  }

  function syncMapWeather3D() {
    if (viewer && viewer.map && typeof viewer.map.syncWeatherEffects === 'function') {
      viewer.map.syncWeatherEffects(layerState.showWeather, layerState.weatherOverride, regionState.regions);
    }
  }

  function syncMapViewOptions() {
    if (viewer && viewer.map && typeof viewer.map.setViewOptions === 'function') {
      viewer.map.setViewOptions({
        showFog: layerState.showFog,
        showLighting: layerState.showLighting,
        showShadows: layerState.showShadows,
        showWater: layerState.showWater,
        showSky: layerState.showSky,
        showPathing: layerState.showPathing,
        terrainMode: layerState.terrainMode
      });
    }
  }

  function applyGameViewSettings(enableLock) {
    // Authentic Warcraft III 1.27b gameplay camera: distance=1650, AoA=304 deg (34 deg from zenith), rotation=90 deg
    cameraState.distance = 1650;
    cameraState.horizontalAngle = 0;
    cameraState.verticalAngle = (34 * Math.PI) / 180;
    if (typeof enableLock === 'boolean') {
      layerState.lockGameView = enableLock;
    }
    layerState.showFog = true;
    layerState.showLighting = true;
    layerState.showShadows = true;
    layerState.showSky = true;
    layerState.showWeather = true;
    syncMapViewOptions();
    syncMapWeather3D();
    updateCamera();
  }

  function drawPlacementCellsOverlay(evalRes, vp, hasHeight) {
    if (!evalRes || !Array.isArray(evalRes.cells) || evalRes.cells.length === 0 || !viewer || !viewer.map || !viewer.map.centerOffset) return;
    const ox = viewer.map.centerOffset[0];
    const oy = viewer.map.centerOffset[1];
    const inset = 1.5;

    overlayCtx.save();
    overlayCtx.lineWidth = 1;
    for (let i = 0; i < evalRes.cells.length; i++) {
      const c = evalRes.cells[i];
      const wx0 = ox + c.cx * 32 + inset;
      const wy0 = oy + c.cy * 32 + inset;
      const wx1 = ox + (c.cx + 1) * 32 - inset;
      const wy1 = oy + (c.cy + 1) * 32 - inset;
      const z00 = (hasHeight ? viewer.map.heightAt(wx0, wy0) : 0) + 7;
      const z10 = (hasHeight ? viewer.map.heightAt(wx1, wy0) : 0) + 7;
      const z11 = (hasHeight ? viewer.map.heightAt(wx1, wy1) : 0) + 7;
      const z01 = (hasHeight ? viewer.map.heightAt(wx0, wy1) : 0) + 7;

      const p0 = projectWorld(wx0, wy0, z00, vp);
      const p1 = projectWorld(wx1, wy0, z10, vp);
      const p2 = projectWorld(wx1, wy1, z11, vp);
      const p3 = projectWorld(wx0, wy1, z01, vp);
      if (!p0 || !p1 || !p2 || !p3) continue;

      overlayCtx.beginPath();
      overlayCtx.moveTo(p0[0], p0[1]);
      overlayCtx.lineTo(p1[0], p1[1]);
      overlayCtx.lineTo(p2[0], p2[1]);
      overlayCtx.lineTo(p3[0], p3[1]);
      overlayCtx.closePath();

      if (c.blocked) {
        overlayCtx.fillStyle = 'rgba(245, 45, 45, 0.54)';
        overlayCtx.strokeStyle = 'rgba(255, 95, 95, 0.85)';
      } else {
        overlayCtx.fillStyle = 'rgba(40, 225, 75, 0.34)';
        overlayCtx.strokeStyle = 'rgba(90, 255, 130, 0.72)';
      }
      overlayCtx.fill();
      overlayCtx.stroke();
    }
    overlayCtx.restore();
  }

  function drawViewportOverlays(nowMs) {
    if (!overlayCtx || !overlayCanvas) return;
    overlayCtx.clearRect(0, 0, overlayCanvas.width, overlayCanvas.height);

    if (!viewer || !viewer.map || !viewer.map.worldScene || !viewer.map.worldScene.camera) return;
    let vp = viewer.map.worldScene.camera.viewProjectionMatrix;
    let hasHeight = typeof viewer.map.heightAt === 'function';

    // 0. Terrain Grid (G: 3 levels + Wireframe T), Camera Bounds (B) & Regions (war3map.w3r)
    // Note: Pathing (P) is now rendered as a coplanar WebGL 3D overlay (PathingOverlay3D).
    if (layerState.showGrid || layerState.gridLevel > 0 || layerState.terrainMode === 1) {
      drawTerrainGridOverlay(vp, hasHeight);
    }
    if (layerState.showBounds) {
      drawBoundsOverlay(vp, hasHeight);
    }
    drawRegionsOverlay(vp, hasHeight);
    drawCamerasOverlay(vp, hasHeight);

    // 0b. Placement / Dragging WC3 32x32 Pathing Grid Footprint
    if ((editorState.isDraggingEntity && editorState.dragMoved && editorState.placementEval) ||
        ((editorState.mode === 'place_unit' || editorState.mode === 'place_doodad') && editorState.placementEval)) {
      drawPlacementCellsOverlay(editorState.placementEval, vp, hasHeight);
    }

    // 1. Selected Entity / Multi-Selection circles + facing vectors
    let selList = (editorState.selectedEntities && editorState.selectedEntities.length > 0)
      ? editorState.selectedEntities
      : (editorState.selectedEntity ? [editorState.selectedEntity] : []);
    for (let si = 0; si < selList.length; si++) {
      let selItem = selList[si];
      let live = typeof viewer.map.getEntityTransform === 'function'
        ? viewer.map.getEntityTransform(selItem.kind, selItem.creationNumber)
        : null;
      let ent = live || selItem;
      let selScale = (ent && typeof ent.selectionScale === 'number' && ent.selectionScale > 0) ? ent.selectionScale : 1;
      let rad = Math.max(28, 68 * (ent.scale || 1) * selScale);
      let ringColor = (si === 0 && editorState.isDraggingEntity && editorState.placementEval && !editorState.placementEval.valid && !editorState.ignorePathing)
        ? '#FF3B3B'
        : (ent.kind === 'unit' ? (si === 0 ? '#33FF55' : '#99FF77') : (si === 0 ? '#40D8FF' : '#8CE8FF'));
      drawWorldRing(ent.x, ent.y, ent.z || 0, rad, ringColor, si === 0 ? 2.5 : 1.8, ent.angle, vp);
    }

    // 1a. Live Rotation Degree Badge when dragging facing handle or Ctrl+Drag rotating
    if (editorState.rotateDrag && editorState.rotateDrag.items.length > 0) {
      let anchor = editorState.rotateDrag.items[0];
      let deg = Math.round((((anchor.angle * 180) / Math.PI) % 360 + 360) % 360);
      let az = (hasHeight ? viewer.map.heightAt(anchor.x, anchor.y) : 0) + 42;
      let sp = projectWorld(anchor.x, anchor.y, az, vp);
      if (sp) {
        let txt = `${deg}°`;
        overlayCtx.save();
        overlayCtx.font = 'bold 12px Segoe UI, sans-serif';
        let tw = overlayCtx.measureText(txt).width + 14;
        overlayCtx.fillStyle = 'rgba(14, 18, 24, 0.88)';
        overlayCtx.fillRect(sp[0] - tw * 0.5, sp[1] - 11, tw, 22);
        overlayCtx.strokeStyle = '#FFE044';
        overlayCtx.lineWidth = 1.4;
        overlayCtx.strokeRect(sp[0] - tw * 0.5, sp[1] - 11, tw, 22);
        overlayCtx.fillStyle = '#FFE044';
        overlayCtx.textAlign = 'center';
        overlayCtx.textBaseline = 'middle';
        overlayCtx.fillText(txt, sp[0], sp[1]);
        overlayCtx.restore();
      }
    }

    // 1b. Marquee Selection Box (Shift+Drag)
    if (editorState.marquee) {
      let mx = Math.min(editorState.marquee.startX, editorState.marquee.currX);
      let my = Math.min(editorState.marquee.startY, editorState.marquee.currY);
      let mw = Math.abs(editorState.marquee.currX - editorState.marquee.startX);
      let mh = Math.abs(editorState.marquee.currY - editorState.marquee.startY);
      if (mw >= 2 && mh >= 2) {
        overlayCtx.save();
        overlayCtx.fillStyle = 'rgba(51, 255, 85, 0.14)';
        overlayCtx.strokeStyle = '#33FF55';
        overlayCtx.lineWidth = 1.5;
        overlayCtx.fillRect(mx, my, mw, mh);
        overlayCtx.strokeRect(mx, my, mw, mh);
        overlayCtx.restore();
      }
    }

    // 2. Placement ghost circle + live angle/scale/variation badge
    if ((editorState.mode === 'place_unit' || editorState.mode === 'place_doodad') &&
        editorState.hoverWx !== null && editorState.hoverWy !== null) {
      let hz = hasHeight ? viewer.map.heightAt(editorState.hoverWx, editorState.hoverWy) : 0;
      let pAngle = editorState.placeSpec ? editorState.placeSpec.angle : (270 * Math.PI) / 180;
      let pScale = editorState.placeSpec ? (editorState.placeSpec.scale || 1) : 1;
      let ghostColor = (editorState.placementEval && !editorState.placementEval.valid && !editorState.ignorePathing)
        ? '#FF3B3B'
        : '#00FFE5';
      drawWorldRing(editorState.hoverWx, editorState.hoverWy, hz, 64 * pScale, ghostColor, 2, pAngle, vp);
    }

    // 2b. Compact Bottom-Left 3D World Coordinates & Transform HUD
    if (hudCursorState.wx !== null && hudCursorState.wy !== null && overlayCanvas.height > 80) {
      let parts = [`X: ${Math.round(hudCursorState.wx)}  Y: ${Math.round(hudCursorState.wy)}  Z: ${Math.round(hudCursorState.wz || 0)}`];
      if ((editorState.mode === 'place_unit' || editorState.mode === 'place_doodad') && editorState.placeSpec) {
        let p = editorState.placeSpec;
        let deg = Math.round((((p.angle || 0) * 180 / Math.PI) % 360 + 360) % 360);
        let sc = (p.scale || 1).toFixed(2);
        let vInfo = p.kind === 'doodad' ? `  Var:${p.variation || 0}` : '';
        parts.push(`[${p.rawcode}] ${deg}°  Esc:${sc}x${vInfo}  (R:Rotar  +/-:Escala${p.kind === 'doodad' ? '  V:Var' : ''})`);
      } else if (editorState.selectedEntities && editorState.selectedEntities.length > 0) {
        let first = editorState.selectedEntities[0];
        let live = typeof viewer.map.getEntityTransform === 'function'
          ? viewer.map.getEntityTransform(first.kind, first.creationNumber)
          : first;
        let deg = Math.round(((((live ? live.angle : first.angle) || 0) * 180 / Math.PI) % 360 + 360) % 360);
        let sc = ((live ? live.scale : first.scale) || 1).toFixed(2);
        let cnt = editorState.selectedEntities.length > 1 ? `${editorState.selectedEntities.length} sel. | ` : '';
        parts.push(`${cnt}${deg}°  Esc:${sc}x  (R/Flecha:Rotar  +/-:Escala  Ctrl+RePág/AvPág:Z${first.kind === 'doodad' ? '  V:Var' : ''})`);
      }
      let hudStr = parts.join('   |   ');
      overlayCtx.save();
      overlayCtx.font = '500 11px Segoe UI, sans-serif';
      let tw = overlayCtx.measureText(hudStr).width + 16;
      let bx = 10;
      let by = overlayCanvas.height - 28;
      overlayCtx.fillStyle = 'rgba(14, 18, 26, 0.78)';
      overlayCtx.fillRect(bx, by, tw, 20);
      overlayCtx.strokeStyle = 'rgba(255, 255, 255, 0.18)';
      overlayCtx.lineWidth = 1;
      overlayCtx.strokeRect(bx, by, tw, 20);
      overlayCtx.fillStyle = '#E6EDF3';
      overlayCtx.textAlign = 'left';
      overlayCtx.textBaseline = 'middle';
      overlayCtx.fillText(hudStr, bx + 8, by + 10);
      overlayCtx.restore();
    }

    // 3. Terrain / Pathing Brush (circle / square / diamond) + Affected Vertices + Cursor HUD
    if (!brushState.active || brushState.hoverWx === null || brushState.hoverWy === null) return;

    let r = getBrushWorldRadius();
    let wx0 = brushState.hoverWx;
    let wy0 = brushState.hoverWy;
    let brushShape = brushState.shape || (brushState.isSquare ? 'square' : 'circle');
    let isPathingBrush = brushState.mode === 'pathing';
    let isEyedropper = brushState.mode === 'eyedropper';

    overlayCtx.save();
    overlayCtx.strokeStyle = isEyedropper
      ? '#FFD84D'
      : (isPathingBrush
        ? (cameraState.isPainting ? '#FF944D' : '#FFB03B')
        : (cameraState.isPainting ? '#44FF66' : '#00E54C'));
    overlayCtx.lineWidth = 2;
    overlayCtx.beginPath();

    let pts = [];
    if (brushShape === 'square' || brushShape === 'diamond') {
      let corners = brushShape === 'diamond'
        ? [
            [wx0, wy0 - r],
            [wx0 + r, wy0],
            [wx0, wy0 + r],
            [wx0 - r, wy0]
          ]
        : [
            [wx0 - r, wy0 - r],
            [wx0 + r, wy0 - r],
            [wx0 + r, wy0 + r],
            [wx0 - r, wy0 + r]
          ];
      let sub = 6;
      for (let e = 0; e < 4; e++) {
        let cA = corners[e];
        let cB = corners[(e + 1) % 4];
        for (let s = 0; s < sub; s++) {
          let t = s / sub;
          pts.push([cA[0] + (cB[0] - cA[0]) * t, cA[1] + (cB[1] - cA[1]) * t]);
        }
      }
    } else {
      let segs = 32;
      for (let i = 0; i < segs; i++) {
        let a = (i / segs) * Math.PI * 2;
        pts.push([wx0 + Math.cos(a) * r, wy0 + Math.sin(a) * r]);
      }
    }

    let started = false;
    for (let i = 0; i < pts.length; i++) {
      let px = pts[i][0];
      let py = pts[i][1];
      let pz = (hasHeight ? viewer.map.heightAt(px, py) : 0) + 6;
      let sp = projectWorld(px, py, pz, vp);
      if (!sp) continue;
      if (!started) {
        overlayCtx.moveTo(sp[0], sp[1]);
        started = true;
      } else {
        overlayCtx.lineTo(sp[0], sp[1]);
      }
    }
    if (started) {
      overlayCtx.closePath();
      overlayCtx.stroke();
    }

    // Draw affected terrain vertex dots (or center dot if large) like HiveWE vk_brush_overlay
    if (viewer && viewer.map && viewer.map.centerOffset && viewer.map.mapSize) {
      let ox = viewer.map.centerOffset[0];
      let oy = viewer.map.centerOffset[1];
      let mapCols = viewer.map.mapSize[0];
      let mapRows = viewer.map.mapSize[1];
      let radiusCells = r / 128;
      let fcx = (wx0 - ox) / 128;
      let fcy = (wy0 - oy) / 128;
      let step = radiusCells > 6 ? 2 : 1;
      let minGx = Math.max(0, Math.floor(fcx - radiusCells));
      let maxGx = Math.min(mapCols - 1, Math.ceil(fcx + radiusCells));
      let minGy = Math.max(0, Math.floor(fcy - radiusCells));
      let maxGy = Math.min(mapRows - 1, Math.ceil(fcy + radiusCells));

      overlayCtx.fillStyle = isPathingBrush ? 'rgba(255, 176, 59, 0.72)' : 'rgba(68, 255, 130, 0.72)';
      for (let gy = minGy; gy <= maxGy; gy += step) {
        for (let gx = minGx; gx <= maxGx; gx += step) {
          let dx = gx - fcx;
          let dy = gy - fcy;
          let d = brushShape === 'square'
            ? Math.max(Math.abs(dx), Math.abs(dy))
            : (brushShape === 'diamond' ? Math.abs(dx) + Math.abs(dy) : Math.hypot(dx, dy));
          if (d > radiusCells) continue;
          let vx = ox + gx * 128;
          let vy = oy + gy * 128;
          let vz = (hasHeight ? viewer.map.heightAt(vx, vy) : 0) + 8;
          let vsp = projectWorld(vx, vy, vz, vp);
          if (vsp) {
            overlayCtx.fillRect(vsp[0] - 2, vsp[1] - 2, 4, 4);
          }
        }
      }

      // Compact terrain HUD badge near cursor
      let cGx = Math.max(0, Math.min(mapCols - 1, Math.round(fcx)));
      let cGy = Math.max(0, Math.min(mapRows - 1, Math.round(fcy)));
      let corner = viewer.map.corners && viewer.map.corners[cGy] && viewer.map.corners[cGy][cGx];
      let centerZ = hasHeight ? viewer.map.heightAt(wx0, wy0) : 0;
      let centerSp = projectWorld(wx0, wy0, centerZ + 18, vp);
      if (corner && centerSp) {
        let tags = [];
        if (corner.water) tags.push('Agua');
        if (corner.blight) tags.push('Plaga');
        if (corner.ramp) tags.push('Rampa');
        if (corner.boundary) tags.push('Borde');
        let tagStr = tags.length > 0 ? ' [' + tags.join(',') + ']' : '';
        let hudText = `Z:${Math.round(centerZ)}  Nvl:${corner.layerHeight ?? 2}${tagStr}`;
        overlayCtx.font = '600 11px Segoe UI, sans-serif';
        let tw = overlayCtx.measureText(hudText).width + 12;
        let bx = Math.round(centerSp[0] + 14);
        let by = Math.round(centerSp[1] - 24);
        overlayCtx.fillStyle = 'rgba(14, 18, 26, 0.80)';
        overlayCtx.fillRect(bx, by, tw, 19);
        overlayCtx.strokeStyle = 'rgba(255, 255, 255, 0.25)';
        overlayCtx.lineWidth = 1;
        overlayCtx.strokeRect(bx, by, tw, 19);
        overlayCtx.fillStyle = '#F0F6FC';
        overlayCtx.fillText(hudText, bx + 6, by + 13);
      }
    }
    overlayCtx.restore();
  }

  function flushPendingDab() {
    brushState.dabRafId = 0;
    if (!cameraState.isPainting || !brushState.pendingDab) return;

    let { wx, wy } = brushState.pendingDab;
    let now = performance.now();
    let dt = now - brushState.lastDabTime;
    let dist = Math.hypot(wx - brushState.lastDabWx, wy - brushState.lastDabWy);
    let minStepDist = Math.max(24, Math.min(96, (brushState.size || 2) * 28));

    // Backpressure adaptativo si hay repintados pendientes en WebGL
    if (brushState.inFlightCount > 1 && dt < 45) {
      brushState.dabRafId = requestAnimationFrame(flushPendingDab);
      return;
    }

    if (dist < minStepDist && dt < 28) {
      return;
    }

    brushState.pendingDab = null;
    brushState.lastDabTime = now;
    brushState.lastDabWx = wx;
    brushState.lastDabWy = wy;
    postMsg({
      type: 'terrain_brush_dab',
      wx: wx,
      wy: wy,
      isStrokeStart: false
    });
  }

  function sendBrushDab(wx, wy, isStrokeStart) {
    if (isStrokeStart) {
      if (brushState.dabRafId) {
        cancelAnimationFrame(brushState.dabRafId);
        brushState.dabRafId = 0;
      }
      brushState.pendingDab = null;
      brushState.lastDabTime = performance.now();
      brushState.lastDabWx = wx;
      brushState.lastDabWy = wy;
      postMsg({
        type: 'terrain_brush_dab',
        wx: wx,
        wy: wy,
        isStrokeStart: true
      });
      return;
    }

    brushState.pendingDab = { wx, wy };
    if (!brushState.dabRafId) {
      brushState.dabRafId = requestAnimationFrame(flushPendingDab);
    }
  }

  function isEntitySelected(kind, creationNumber) {
    return editorState.selectedEntities.some(
      (it) => it && it.kind === kind && it.creationNumber === creationNumber
    );
  }

  function setSelectedEntitiesList(list) {
    editorState.selectedEntities = Array.isArray(list) ? list.filter(Boolean) : [];
    editorState.selectedEntity = editorState.selectedEntities[0] || null;
  }

  function applyLiveEntityTransform(kind, creationNumber, opts) {
    if (!viewer || !viewer.map) return;
    if (kind === 'unit' && typeof viewer.map.updateLiveUnit === 'function') {
      viewer.map.updateLiveUnit(creationNumber, opts);
    } else if (kind === 'doodad' && typeof viewer.map.updateLiveDoodad === 'function') {
      viewer.map.updateLiveDoodad(creationNumber, opts);
    }
  }

  function collectEntitiesInMarquee(minSx, minSy, maxSx, maxSy) {
    if (!viewer || !viewer.map || !viewer.map.worldScene) return [];
    let vp = viewer.map.worldScene.camera.viewProjectionMatrix;
    let out = [];
    if (layerState.showUnits && Array.isArray(viewer.map.units)) {
      for (let i = 0; i < viewer.map.units.length; i++) {
        let u = viewer.map.units[i];
        if (!u || !u.dooUnit || (u.instance && u.instance.visible === false)) continue;
        let loc = u.dooUnit.location;
        let sp = projectWorld(loc[0], loc[1], (loc[2] || 0) + 16, vp);
        if (sp && sp[0] >= minSx && sp[0] <= maxSx && sp[1] >= minSy && sp[1] <= maxSy) {
          out.push({
            kind: 'unit',
            creationNumber: u.creationNumber,
            id: u.dooUnit.id,
            x: loc[0],
            y: loc[1],
            z: loc[2] || 0,
            angle: u.dooUnit.angle || 0,
            scale: (u.dooUnit.scale && u.dooUnit.scale[0]) || 1,
            player: u.dooUnit.player || 0
          });
          if (out.length >= 400) return out;
        }
      }
    }
    if (layerState.showDoodads && Array.isArray(viewer.map.doodads)) {
      for (let i = 0; i < viewer.map.doodads.length; i++) {
        let d = viewer.map.doodads[i];
        if (!d || !d.dooDoodad || (d.instance && d.instance.visible === false)) continue;
        let loc = d.dooDoodad.location;
        let sp = projectWorld(loc[0], loc[1], (loc[2] || 0) + 16, vp);
        if (sp && sp[0] >= minSx && sp[0] <= maxSx && sp[1] >= minSy && sp[1] <= maxSy) {
          out.push({
            kind: 'doodad',
            creationNumber: d.creationNumber,
            id: d.dooDoodad.id,
            x: loc[0],
            y: loc[1],
            z: loc[2] || 0,
            angle: d.dooDoodad.angle || 0,
            scale: (d.dooDoodad.scale && d.dooDoodad.scale[0]) || 1,
            variation: d.dooDoodad.variation || 0,
            life: typeof d.dooDoodad.life === 'number' ? d.dooDoodad.life : 100
          });
          if (out.length >= 400) return out;
        }
      }
    }
    return out;
  }

  function postSelectionSync() {
    if (editorState.selectedEntities.length === 0) {
      postMsg({ type: 'entity_selected', entity: null });
    } else if (editorState.selectedEntities.length === 1) {
      postMsg({ type: 'entity_selected', entity: editorState.selectedEntities[0] });
    } else {
      postMsg({
        type: 'entities_selected',
        entities: editorState.selectedEntities.map(e => ({ kind: e.kind, creationNumber: e.creationNumber }))
      });
    }
  }

  function syncPlacementGhostNow() {
    if (!viewer || !viewer.map || typeof viewer.map.updatePlacementGhost !== 'function') return;
    if ((editorState.mode === 'place_unit' || editorState.mode === 'place_doodad') &&
        editorState.placeSpec && editorState.hoverWx !== null && editorState.hoverWy !== null) {
      let hz = typeof viewer.map.heightAt === 'function' ? viewer.map.heightAt(editorState.hoverWx, editorState.hoverWy) : 0;
      let valid = !editorState.placementEval || editorState.placementEval.valid !== false;
      viewer.map.updatePlacementGhost(
        editorState.placeSpec,
        editorState.hoverWx,
        editorState.hoverWy,
        hz,
        editorState.placeSpec.angle ?? (270 * Math.PI) / 180,
        editorState.placeSpec.scale ?? 1,
        valid,
        editorState.ignorePathing
      );
    } else if (typeof viewer.map.clearPlacementGhost === 'function') {
      viewer.map.clearPlacementGhost();
    }
  }

  function rollNextPlacementSpec() {
    let p = editorState.placeSpec;
    if (!p) return;
    if (!p.isBuilding && p.randomAngle) {
      p.angle = Math.random() * Math.PI * 2;
    }
    if (p.kind === 'doodad' && p.randomScale) {
      let lo = Math.max(0.1, Math.min(p.minScale || 0.85, p.maxScale || 1.15));
      let hi = Math.max(lo, Math.max(p.minScale || 0.85, p.maxScale || 1.15));
      p.scale = +(lo + Math.random() * (hi - lo)).toFixed(2);
    }
    if (p.kind === 'doodad' && p.randomVariation) {
      let nv = (viewer && viewer.map && typeof viewer.map.getDoodadVariationCount === 'function')
        ? viewer.map.getDoodadVariationCount(p.rawcode)
        : (p.numVariations || 1);
      p.variation = nv > 1 ? Math.floor(Math.random() * nv) : 0;
    }
    syncPlacementGhostNow();
  }

  function beginRotateDragForSelection() {
    if (!viewer || !viewer.map || editorState.selectedEntities.length === 0) return false;
    let items = [];
    for (let se of editorState.selectedEntities) {
      let live = typeof viewer.map.getEntityTransform === 'function'
        ? viewer.map.getEntityTransform(se.kind, se.creationNumber)
        : se;
      if (!live) continue;
      items.push({
        kind: se.kind,
        creationNumber: se.creationNumber,
        x: live.x,
        y: live.y,
        origAngle: live.angle || 0,
        angle: live.angle || 0
      });
    }
    if (items.length > 0) {
      editorState.rotateDrag = { items };
      return true;
    }
    return false;
  }

  // Mouse camera interactions + Terrain Brush + Unit/Doodad Editing
  canvas.addEventListener('contextmenu', (e) => e.preventDefault());

  canvas.addEventListener('dblclick', (e) => {
    if (editorState.mode !== 'select' || e.button !== 0 || !viewer || !viewer.map) return;
    let target = null;
    if (typeof viewer.map.pickEntityAtRay === 'function') {
      let ray = raycastRay(e.clientX, e.clientY);
      if (ray) target = viewer.map.pickEntityAtRay(ray[0], ray[1]);
    }
    if (!target) target = editorState.selectedEntity;
    if (target) {
      setSelectedEntitiesList([target]);
      postSelectionSync();
      postMsg({ type: 'entity_properties_request', kind: target.kind, creationNumber: target.creationNumber });
    }
  });

  canvas.addEventListener('mousedown', (e) => {
    e.preventDefault();
    canvas.focus();
    cameraState.lastX = e.clientX;
    cameraState.lastY = e.clientY;
    cameraState.downX = e.clientX;
    cameraState.downY = e.clientY;

    if (e.button === 1 || e.button === 2) {
      cameraState.isPanning = true;
      cameraState.rightDownX = e.clientX;
      cameraState.rightDownY = e.clientY;
      return;
    }

    if (e.button !== 0) return;

    // Terrain Eyedropper (Alt+Click or Eyedropper mode)
    if (brushState.active && !e.ctrlKey && (e.altKey || brushState.mode === 'eyedropper')) {
      let hit = raycastTerrain(e.clientX, e.clientY);
      if (hit) {
        postMsg({ type: 'terrain_eyedropper_pick', wx: hit[0], wy: hit[1] });
      }
      return;
    }

    // Terrain Paint Mode (hold Ctrl to rotate/orbit freely)
    if (brushState.active && !e.ctrlKey && !e.altKey) {
      let hit = raycastTerrain(e.clientX, e.clientY);
      if (hit) {
        brushState.hoverWx = hit[0];
        brushState.hoverWy = hit[1];
        cameraState.isPainting = true;
        sendBrushDab(hit[0], hit[1], true);
      }
      return;
    }

    // Placement Mode (Unit / Doodad)
    if ((editorState.mode === 'place_unit' || editorState.mode === 'place_doodad') && !e.ctrlKey && !e.altKey) {
      let hit = raycastTerrain(e.clientX, e.clientY);
      if (hit && editorState.placeSpec) {
        let px = hit[0], py = hit[1], pz = hit[2];
        if (viewer && viewer.map && typeof viewer.map.evaluateEntityPlacement === 'function') {
          let evalRes = viewer.map.evaluateEntityPlacement(
            editorState.placeSpec.kind,
            editorState.placeSpec.rawcode,
            null,
            hit[0],
            hit[1],
            editorState.ignorePathing
          );
          editorState.placementEval = evalRes;
          if (!evalRes.valid && !editorState.ignorePathing) {
            return;
          }
          px = evalRes.x;
          py = evalRes.y;
          pz = evalRes.z;
        }
        postMsg({
          type: 'entity_place_request',
          kind: editorState.placeSpec.kind,
          rawcode: editorState.placeSpec.rawcode,
          x: px,
          y: py,
          z: pz,
          angle: editorState.placeSpec.angle ?? (270 * Math.PI) / 180,
          scale: editorState.placeSpec.scale ?? 1,
          player: editorState.placeSpec.player ?? 0,
          variation: editorState.placeSpec.variation ?? 0
        });
        rollNextPlacementSpec();
      }
      return;
    }

    // Camera Select / Drag Target in Camera Mode or when Show Cameras is active
    if ((editorState.mode === 'camera' || layerState.showCameras) && !e.ctrlKey && !e.altKey) {
      let camHit = findCameraHit(e.clientX, e.clientY);
      if (camHit >= 0) {
        cameraPreviewState.selectedIndex = camHit;
        cameraPreviewState.dragIndex = camHit;
        cameraPreviewState.dragOrigTarget = {
          x: cameraPreviewState.cameras[camHit].targetX,
          y: cameraPreviewState.cameras[camHit].targetY
        };
        cameraPreviewState.dragMoved = false;
        postMsg({ type: 'camera_selected', index: camHit });
        return;
      }
    }

    // Region Create Mode (click-drag on terrain)
    if (editorState.mode === 'place_region' && !e.ctrlKey && !e.altKey) {
      let hit = raycastTerrain(e.clientX, e.clientY);
      if (hit) {
        regionState.dragMode = 'create';
        regionState.dragStartWx = hit[0];
        regionState.dragStartWy = hit[1];
        regionState.createDraft = {
          name: 'Nueva Región',
          left: hit[0] - 64,
          bottom: hit[1] - 64,
          right: hit[0] + 64,
          top: hit[1] + 64
        };
      }
      return;
    }

    // Region Select / Move / Resize when in Region Mode
    if (editorState.mode === 'select_region' && !e.ctrlKey && !e.altKey) {
      let hit = raycastTerrain(e.clientX, e.clientY);
      if (hit) {
        let rHit = findRegionHandleOrHit(hit[0], hit[1]);
        if (rHit) {
          let reg = rHit.region;
          regionState.selectedNumber = reg.creationNumber;
          regionState.dragMode = rHit.mode;
          regionState.dragStartWx = hit[0];
          regionState.dragStartWy = hit[1];
          regionState.origRect = {
            left: Math.min(reg.left, reg.right),
            right: Math.max(reg.left, reg.right),
            bottom: Math.min(reg.bottom, reg.top),
            top: Math.max(reg.bottom, reg.top)
          };
          editorState.dragMoved = false;
          postMsg({ type: 'region_selected', creationNumber: reg.creationNumber });
          return;
        } else if (regionState.selectedNumber !== null) {
          regionState.selectedNumber = null;
          postMsg({ type: 'region_selected', creationNumber: -1 });
        }
      }
    }

    // Direct Drag on Facing Arrow Knob (no Ctrl required) to rotate selected entity smoothly
    if (!e.ctrlKey && !e.altKey && !e.shiftKey && hitTestSelectedFacingHandle(e.clientX, e.clientY)) {
      if (beginRotateDragForSelection()) return;
    }

    // Ctrl + Left-Click: Interactive Rotate facing cursor for selected or picked entities
    if (e.ctrlKey && !e.altKey && editorState.mode === 'select' && viewer && viewer.map) {
      let picked = null;
      if (typeof viewer.map.pickEntityAtRay === 'function') {
        let ray = raycastRay(e.clientX, e.clientY);
        if (ray) picked = viewer.map.pickEntityAtRay(ray[0], ray[1]);
      }
      if (picked && !isEntitySelected(picked.kind, picked.creationNumber)) {
        setSelectedEntitiesList([picked]);
        postSelectionSync();
      }
      if (beginRotateDragForSelection()) return;
    }

    // Select / Shift+Click Toggle / Drag Move Mode (Units / Doodads)
    if (!e.ctrlKey && !e.altKey && viewer && viewer.map && typeof viewer.map.pickEntityAtRay === 'function') {
      let ray = raycastRay(e.clientX, e.clientY);
      if (ray) {
        let picked = viewer.map.pickEntityAtRay(ray[0], ray[1]);
        if (picked) {
          if (e.shiftKey) {
            let nextList = editorState.selectedEntities.slice();
            let existingIdx = nextList.findIndex(it => it.kind === picked.kind && it.creationNumber === picked.creationNumber);
            if (existingIdx >= 0) nextList.splice(existingIdx, 1);
            else nextList.push(picked);
            setSelectedEntitiesList(nextList);
            postSelectionSync();
            return;
          }

          if (!isEntitySelected(picked.kind, picked.creationNumber)) {
            setSelectedEntitiesList([picked]);
            postSelectionSync();
          }

          let groupItems = [];
          let leadIdx = 0;
          for (let i = 0; i < editorState.selectedEntities.length; i++) {
            let se = editorState.selectedEntities[i];
            let live = typeof viewer.map.getEntityTransform === 'function'
              ? viewer.map.getEntityTransform(se.kind, se.creationNumber)
              : se;
            if (!live) continue;
            if (se.kind === picked.kind && se.creationNumber === picked.creationNumber) {
              leadIdx = groupItems.length;
            }
            groupItems.push({
              ref: se,
              kind: se.kind,
              creationNumber: se.creationNumber,
              id: se.id,
              origX: live.x,
              origY: live.y,
              origZ: live.z || 0,
              x: live.x,
              y: live.y,
              z: live.z || 0
            });
          }

          let lead = groupItems[leadIdx] || groupItems[0];
          editorState.selectedEntity = editorState.selectedEntities[0] || picked;
          editorState.isDraggingEntity = true;
          editorState.dragMoved = false;
          editorState.dragOrigPos = lead ? { x: lead.origX, y: lead.origY, z: lead.origZ } : { x: picked.x, y: picked.y, z: picked.z || 0 };
          editorState.dragLastValidPos = { x: editorState.dragOrigPos.x, y: editorState.dragOrigPos.y, z: editorState.dragOrigPos.z };
          editorState.groupDrag = {
            leadIndex: leadIdx < groupItems.length ? leadIdx : 0,
            items: groupItems,
            lastValidDx: 0,
            lastValidDy: 0
          };
          editorState.placementEval = null;
          return;
        }
      }
    }

    // Shift + Left-Drag on empty terrain: Marquee Box Selection
    if (e.shiftKey && !e.ctrlKey && !e.altKey && editorState.mode === 'select') {
      let rect = canvas.getBoundingClientRect();
      let sx = e.clientX - rect.left;
      let sy = e.clientY - rect.top;
      editorState.marquee = { startX: sx, startY: sy, currX: sx, currY: sy };
      return;
    }

    // Fallback: if Show Regions (R) is visible in normal Select mode, allow selecting/dragging a region on click
    if (layerState.showRegions && !e.ctrlKey && !e.altKey) {
      let hit = raycastTerrain(e.clientX, e.clientY);
      if (hit) {
        let rHit = findRegionHandleOrHit(hit[0], hit[1]);
        if (rHit) {
          let reg = rHit.region;
          regionState.selectedNumber = reg.creationNumber;
          regionState.dragMode = rHit.mode;
          regionState.dragStartWx = hit[0];
          regionState.dragStartWy = hit[1];
          regionState.origRect = {
            left: Math.min(reg.left, reg.right),
            right: Math.max(reg.left, reg.right),
            bottom: Math.min(reg.bottom, reg.top),
            top: Math.max(reg.bottom, reg.top)
          };
          editorState.dragMoved = false;
          postMsg({ type: 'region_selected', creationNumber: reg.creationNumber });
          return;
        }
      }
    }

    cameraState.isRotating = true;
  });

  window.addEventListener('mouseup', (e) => {
    if (e.button === 2 &&
        (editorState.mode === 'place_unit' || editorState.mode === 'place_doodad' || editorState.mode === 'place_region') &&
        Math.hypot(e.clientX - cameraState.rightDownX, e.clientY - cameraState.rightDownY) < 5) {
      editorState.mode = 'select';
      editorState.placeSpec = null;
      if (viewer && viewer.map && typeof viewer.map.clearPlacementGhost === 'function') viewer.map.clearPlacementGhost();
      canvas.style.cursor = 'default';
      postMsg({ type: 'placement_cancelled' });
    }

    if (e.button === 0 && cameraPreviewState.dragIndex >= 0) {
      let idx = cameraPreviewState.dragIndex;
      let cam = cameraPreviewState.cameras[idx];
      if (cam && cameraPreviewState.dragMoved) {
        postMsg({ type: 'camera_moved', index: idx, targetX: cam.targetX, targetY: cam.targetY });
      }
      cameraPreviewState.dragIndex = -1;
      cameraPreviewState.dragOrigTarget = null;
      cameraPreviewState.dragMoved = false;
    }

    if (e.button === 0 && editorState.marquee) {
      let m = editorState.marquee;
      editorState.marquee = null;
      let minX = Math.min(m.startX, m.currX);
      let maxX = Math.max(m.startX, m.currX);
      let minY = Math.min(m.startY, m.currY);
      let maxY = Math.max(m.startY, m.currY);
      if (maxX - minX >= 6 && maxY - minY >= 6) {
        let found = collectEntitiesInMarquee(minX, minY, maxX, maxY);
        setSelectedEntitiesList(found);
        postSelectionSync();
      }
    }

    if (e.button === 0 && editorState.rotateDrag) {
      let rot = editorState.rotateDrag;
      editorState.rotateDrag = null;
      let changed = rot.items
        .filter(it => Math.abs(it.angle - it.origAngle) > 0.005)
        .map(it => ({ kind: it.kind, creationNumber: it.creationNumber, angle: it.angle }));
      if (changed.length > 0) {
        for (let ch of changed) {
          let sel = editorState.selectedEntities.find(s => s.kind === ch.kind && s.creationNumber === ch.creationNumber);
          if (sel) sel.angle = ch.angle;
        }
        postMsg({ type: 'entities_rotated', entities: changed });
      }
    }

    if (e.button === 0 && cameraState.isRotating &&
        Math.hypot(e.clientX - cameraState.downX, e.clientY - cameraState.downY) < 4 &&
        !e.ctrlKey && !e.altKey && !e.shiftKey &&
        (editorState.selectedEntity || editorState.selectedEntities.length > 0)) {
      setSelectedEntitiesList([]);
      postSelectionSync();
    }

    if (regionState.dragMode === 'create' && regionState.createDraft) {
      let d = regionState.createDraft;
      let minX = Math.min(d.left, d.right), maxX = Math.max(d.left, d.right);
      let minY = Math.min(d.bottom, d.top), maxY = Math.max(d.bottom, d.top);
      if (maxX - minX < 128) { minX -= 128; maxX += 128; }
      if (maxY - minY < 128) { minY -= 128; maxY += 128; }
      regionState.createDraft = null;
      regionState.dragMode = null;
      postMsg({
        type: 'region_create_request',
        left: minX,
        bottom: minY,
        right: maxX,
        top: maxY
      });
    } else if (regionState.dragMode && regionState.selectedNumber !== null && editorState.dragMoved) {
      let reg = regionState.regions.find(r => r.creationNumber === regionState.selectedNumber);
      if (reg) {
        postMsg({
          type: 'region_updated',
          creationNumber: reg.creationNumber,
          left: Math.min(reg.left, reg.right),
          bottom: Math.min(reg.bottom, reg.top),
          right: Math.max(reg.left, reg.right),
          top: Math.max(reg.bottom, reg.top)
        });
      }
    }
    regionState.dragMode = null;
    regionState.origRect = null;
    regionState.createDraft = null;

    if (editorState.isDraggingEntity && editorState.dragMoved && editorState.groupDrag && editorState.groupDrag.items.length > 0) {
      let gd = editorState.groupDrag;
      if (editorState.placementEval && !editorState.placementEval.valid && !editorState.ignorePathing && viewer && viewer.map) {
        let rdx = gd.lastValidDx || 0;
        let rdy = gd.lastValidDy || 0;
        for (let it of gd.items) {
          it.x = it.origX + rdx;
          it.y = it.origY + rdy;
          it.z = typeof viewer.map.heightAt === 'function' ? viewer.map.heightAt(it.x, it.y) : it.origZ;
          if (it.ref) { it.ref.x = it.x; it.ref.y = it.y; it.ref.z = it.z; }
          applyLiveEntityTransform(it.kind, it.creationNumber, { x: it.x, y: it.y, z: it.z });
        }
      }
      let movedItems = gd.items
        .filter(it => Math.abs(it.x - it.origX) > 0.5 || Math.abs(it.y - it.origY) > 0.5)
        .map(it => ({ kind: it.kind, creationNumber: it.creationNumber, x: it.x, y: it.y, z: it.z }));
      if (movedItems.length === 1) {
        let m0 = movedItems[0];
        postMsg({ type: 'entity_moved', kind: m0.kind, creationNumber: m0.creationNumber, x: m0.x, y: m0.y, z: m0.z });
      } else if (movedItems.length > 1) {
        postMsg({ type: 'entities_moved', entities: movedItems });
      }
    }
    editorState.groupDrag = null;
    editorState.dragOrigPos = null;
    editorState.dragLastValidPos = null;
    if (editorState.isDraggingEntity) editorState.placementEval = null;

    let wasPainting = cameraState.isPainting;
    cameraState.isRotating = false;
    cameraState.isPanning = false;
    cameraState.isPainting = false;
    if (brushState.dabRafId) {
      cancelAnimationFrame(brushState.dabRafId);
      brushState.dabRafId = 0;
    }
    brushState.pendingDab = null;
    if (wasPainting) {
      postMsg({ type: 'terrain_brush_end' });
    }
    editorState.isDraggingEntity = false;
    editorState.dragMoved = false;
  });

  window.addEventListener('mouseleave', () => {
    brushState.hoverWx = null;
    brushState.hoverWy = null;
    editorState.hoverWx = null;
    editorState.hoverWy = null;
    hudCursorState.wx = null;
    hudCursorState.wy = null;
    hudCursorState.wz = null;
    if (viewer && viewer.map && typeof viewer.map.clearPlacementGhost === 'function') {
      viewer.map.clearPlacementGhost();
    }
  });

  function rotateActiveSelectionOrGhost(deltaDeg) {
    let stepRad = deltaDeg * (Math.PI / 180);
    if ((editorState.mode === 'place_unit' || editorState.mode === 'place_doodad') && editorState.placeSpec) {
      editorState.placeSpec.angle = (editorState.placeSpec.angle || 0) + stepRad;
      syncPlacementGhostNow();
      return true;
    }
    if (editorState.mode === 'select' && editorState.selectedEntities.length > 0 && viewer && viewer.map) {
      let changed = [];
      for (let se of editorState.selectedEntities) {
        let live = typeof viewer.map.getEntityTransform === 'function'
          ? viewer.map.getEntityTransform(se.kind, se.creationNumber)
          : se;
        let nextAngle = ((live ? live.angle : se.angle) || 0) + stepRad;
        se.angle = nextAngle;
        applyLiveEntityTransform(se.kind, se.creationNumber, { angle: nextAngle });
        changed.push({ kind: se.kind, creationNumber: se.creationNumber, angle: nextAngle });
      }
      if (changed.length > 0) postMsg({ type: 'entities_rotated', entities: changed });
      return true;
    }
    return false;
  }

  function scaleActiveSelectionOrGhost(factor) {
    if ((editorState.mode === 'place_unit' || editorState.mode === 'place_doodad') && editorState.placeSpec) {
      let nextScale = Math.max(0.1, Math.min(20, +(Math.max(0.1, editorState.placeSpec.scale || 1) * factor).toFixed(2)));
      editorState.placeSpec.scale = nextScale;
      syncPlacementGhostNow();
      return true;
    }
    if (editorState.mode === 'select' && editorState.selectedEntities.length > 0 && viewer && viewer.map) {
      let changed = [];
      for (let se of editorState.selectedEntities) {
        let live = typeof viewer.map.getEntityTransform === 'function'
          ? viewer.map.getEntityTransform(se.kind, se.creationNumber)
          : se;
        let curScale = (live ? live.scale : se.scale) || 1;
        let nextScale = Math.max(0.1, Math.min(20, +(curScale * factor).toFixed(2)));
        se.scale = nextScale;
        applyLiveEntityTransform(se.kind, se.creationNumber, { scale: nextScale });
        changed.push({ kind: se.kind, creationNumber: se.creationNumber, scale: nextScale });
      }
      if (changed.length > 0) postMsg({ type: 'entities_scaled', entities: changed });
      return true;
    }
    return false;
  }

  function cycleDoodadVariation() {
    if (editorState.mode === 'place_doodad' && editorState.placeSpec) {
      let nv = (viewer && viewer.map && typeof viewer.map.getDoodadVariationCount === 'function')
        ? viewer.map.getDoodadVariationCount(editorState.placeSpec.rawcode)
        : (editorState.placeSpec.numVariations || 1);
      editorState.placeSpec.variation = nv > 1 ? (((editorState.placeSpec.variation || 0) + 1) % nv) : 0;
      syncPlacementGhostNow();
      return true;
    }
    if (editorState.mode === 'select' && editorState.selectedEntities.length > 0 && viewer && viewer.map) {
      let changed = [];
      for (let se of editorState.selectedEntities) {
        if (se.kind !== 'doodad') continue;
        let live = typeof viewer.map.getEntityTransform === 'function'
          ? viewer.map.getEntityTransform('doodad', se.creationNumber)
          : se;
        let nv = typeof viewer.map.getDoodadVariationCount === 'function'
          ? viewer.map.getDoodadVariationCount((live && live.id) || se.id)
          : 1;
        let nextVar = nv > 1 ? ((((live ? live.variation : se.variation) || 0) + 1) % nv) : 0;
        se.variation = nextVar;
        applyLiveEntityTransform('doodad', se.creationNumber, { variation: nextVar });
        changed.push({ creationNumber: se.creationNumber, variation: nextVar });
      }
      if (changed.length > 0) postMsg({ type: 'doodads_variation_changed', doodads: changed });
      return true;
    }
    return false;
  }

  function nudgeSelectedDoodadsHeight(deltaZ) {
    if (editorState.mode !== 'select' || !viewer || !viewer.map || editorState.selectedEntities.length === 0) return false;
    let moved = [];
    for (let se of editorState.selectedEntities) {
      if (se.kind !== 'doodad') continue;
      let live = typeof viewer.map.getEntityTransform === 'function'
        ? viewer.map.getEntityTransform('doodad', se.creationNumber)
        : se;
      let curX = live ? live.x : se.x;
      let curY = live ? live.y : se.y;
      let curZ = (live ? live.z : se.z) || 0;
      let nextZ = Math.max(-2048, Math.min(4096, curZ + deltaZ));
      se.z = nextZ;
      applyLiveEntityTransform('doodad', se.creationNumber, { x: curX, y: curY, z: nextZ });
      moved.push({ kind: 'doodad', creationNumber: se.creationNumber, x: curX, y: curY, z: nextZ });
    }
    if (moved.length === 1) {
      let m = moved[0];
      postMsg({ type: 'entity_moved', kind: m.kind, creationNumber: m.creationNumber, x: m.x, y: m.y, z: m.z });
      return true;
    } else if (moved.length > 1) {
      postMsg({ type: 'entities_moved', entities: moved });
      return true;
    }
    return false;
  }

  let lastCursorPostTs = 0;
  function emitCursorMovedThrottled(wx, wy, wz) {
    let now = performance.now();
    if (now - lastCursorPostTs < 80) return;
    lastCursorPostTs = now;
    postMsg({ type: 'cursor_moved', wx, wy, wz });
  }

  window.addEventListener('keydown', (e) => {
    let lowerKey = (e.key || '').toLowerCase();

    // Ctrl + Shift + X (or Ctrl + Shift + Alt + X to include height Z): Copy world coordinates to clipboard
    if ((e.ctrlKey || e.metaKey) && e.shiftKey && lowerKey === 'x') {
      e.preventDefault();
      let wx = hudCursorState.wx;
      let wy = hudCursorState.wy;
      let wz = hudCursorState.wz || 0;
      if (editorState.lastClientX !== null && editorState.lastClientY !== null) {
        let hit = raycastTerrain(editorState.lastClientX, editorState.lastClientY);
        if (hit) {
          wx = hit[0];
          wy = hit[1];
          wz = hit[2] || 0;
        }
      }
      if (wx !== null && wy !== null) {
        postMsg({ type: 'copy_coords_request', wx, wy, wz, includeZ: !!e.altKey });
      }
      return;
    }

    if ((e.ctrlKey || e.metaKey) && !e.shiftKey && editorState.mode === 'select') {
      if (lowerKey === 'c' || lowerKey === 'x' || lowerKey === 'v' || lowerKey === 'd') {
        e.preventDefault();
        let wx = null, wy = null;
        if (editorState.lastClientX !== null && editorState.lastClientY !== null) {
          let hit = raycastTerrain(editorState.lastClientX, editorState.lastClientY);
          if (hit) { wx = hit[0]; wy = hit[1]; }
        }
        postMsg({
          type: 'entity_clipboard_request',
          action: lowerKey === 'c' ? 'copy' : (lowerKey === 'x' ? 'cut' : (lowerKey === 'v' ? 'paste' : 'duplicate')),
          wx,
          wy
        });
        return;
      }
      if (e.key === 'PageUp' || e.key === 'PageDown') {
        if (nudgeSelectedDoodadsHeight(e.key === 'PageUp' ? 16 : -16)) {
          e.preventDefault();
          return;
        }
      }
    }

    if (e.key === 'Enter' && editorState.selectedEntity && editorState.mode === 'select') {
      e.preventDefault();
      postMsg({
        type: 'entity_properties_request',
        kind: editorState.selectedEntity.kind,
        creationNumber: editorState.selectedEntity.creationNumber
      });
    } else if (e.key === '[' || e.key === ']' || (!e.ctrlKey && !e.altKey && lowerKey === 'r')) {
      let delta = (e.key === '[' || (lowerKey === 'r' && e.shiftKey)) ? -15 : 15;
      if (rotateActiveSelectionOrGhost(delta)) e.preventDefault();
    } else if (!e.ctrlKey && !e.altKey && (e.key === '+' || e.key === '=' || e.key === '-' || e.key === '_')) {
      let factor = (e.key === '+' || e.key === '=') ? 1.1 : 0.9;
      if (scaleActiveSelectionOrGhost(factor)) e.preventDefault();
    } else if (!e.ctrlKey && !e.altKey && lowerKey === 'v') {
      if (cycleDoodadVariation()) e.preventDefault();
    } else if (e.key === 'Delete' && editorState.selectedEntities.length > 0 && editorState.mode === 'select') {
      if (editorState.selectedEntities.length === 1) {
        postMsg({
          type: 'entity_delete_request',
          kind: editorState.selectedEntities[0].kind,
          creationNumber: editorState.selectedEntities[0].creationNumber
        });
      } else {
        postMsg({
          type: 'entities_delete_request',
          entities: editorState.selectedEntities.map(s => ({ kind: s.kind, creationNumber: s.creationNumber }))
        });
      }
    } else if (e.key === 'Delete' && regionState.selectedNumber !== null &&
               (editorState.mode === 'select_region' || (editorState.mode === 'select' && !editorState.selectedEntity && layerState.showRegions))) {
      postMsg({
        type: 'region_delete_request',
        creationNumber: regionState.selectedNumber
      });
    } else if (e.key === 'Escape' && (editorState.mode === 'place_unit' || editorState.mode === 'place_doodad' || editorState.mode === 'place_region')) {
      editorState.mode = 'select';
      editorState.placeSpec = null;
      regionState.dragMode = null;
      regionState.createDraft = null;
      if (viewer && viewer.map && typeof viewer.map.clearPlacementGhost === 'function') viewer.map.clearPlacementGhost();
      canvas.style.cursor = 'default';
      postMsg({ type: 'placement_cancelled' });
    }
  });

  window.addEventListener('mousemove', (e) => {
    editorState.lastClientX = e.clientX;
    editorState.lastClientY = e.clientY;

    if (editorState.marquee) {
      let rect = canvas.getBoundingClientRect();
      editorState.marquee.currX = e.clientX - rect.left;
      editorState.marquee.currY = e.clientY - rect.top;
      return;
    }

    if (editorState.rotateDrag && editorState.rotateDrag.items.length > 0) {
      let hit = raycastTerrain(e.clientX, e.clientY);
      if (hit) {
        let anchor = editorState.rotateDrag.items[0];
        let dx = hit[0] - anchor.x;
        let dy = hit[1] - anchor.y;
        if (Math.hypot(dx, dy) > 8) {
          let newAngle = Math.atan2(dy, dx);
          for (let it of editorState.rotateDrag.items) {
            it.angle = newAngle;
            applyLiveEntityTransform(it.kind, it.creationNumber, { angle: newAngle });
          }
        }
      }
      return;
    }
    if (cameraPreviewState.dragIndex >= 0 && !cameraState.isRotating && !cameraState.isPanning) {
      let hit = raycastTerrain(e.clientX, e.clientY);
      if (hit) {
        let cam = cameraPreviewState.cameras[cameraPreviewState.dragIndex];
        if (cam) {
          cam.targetX = hit[0];
          cam.targetY = hit[1];
          cameraPreviewState.dragMoved = true;
          hudCursorState.wx = hit[0];
          hudCursorState.wy = hit[1];
          hudCursorState.wz = hit[2];
        }
      }
      return;
    }

    if (regionState.dragMode && !cameraState.isRotating && !cameraState.isPanning) {
      let hit = raycastTerrain(e.clientX, e.clientY);
      if (hit) {
        if (regionState.dragMode === 'create' && regionState.createDraft) {
          regionState.createDraft.left = Math.min(regionState.dragStartWx, hit[0]);
          regionState.createDraft.right = Math.max(regionState.dragStartWx, hit[0]);
          regionState.createDraft.bottom = Math.min(regionState.dragStartWy, hit[1]);
          regionState.createDraft.top = Math.max(regionState.dragStartWy, hit[1]);
        } else if (regionState.origRect && regionState.selectedNumber !== null) {
          let reg = regionState.regions.find(r => r.creationNumber === regionState.selectedNumber);
          if (reg) {
            editorState.dragMoved = true;
            let o = regionState.origRect;
            let dx = hit[0] - regionState.dragStartWx;
            let dy = hit[1] - regionState.dragStartWy;
            if (regionState.dragMode === 'move') {
              reg.left = o.left + dx;
              reg.right = o.right + dx;
              reg.bottom = o.bottom + dy;
              reg.top = o.top + dy;
            } else {
              let l = o.left, r = o.right, b = o.bottom, t = o.top;
              if (regionState.dragMode.includes('w')) l = Math.min(o.right - 32, hit[0]);
              if (regionState.dragMode.includes('e')) r = Math.max(o.left + 32, hit[0]);
              if (regionState.dragMode.includes('s')) b = Math.min(o.top - 32, hit[1]);
              if (regionState.dragMode.includes('n')) t = Math.max(o.bottom + 32, hit[1]);
              reg.left = l; reg.right = r; reg.bottom = b; reg.top = t;
            }
          }
        }
      }
      return;
    }

    if (brushState.active && !cameraState.isRotating && !cameraState.isPanning) {
      let hit = raycastTerrain(e.clientX, e.clientY);
      if (hit) {
        brushState.hoverWx = hit[0];
        brushState.hoverWy = hit[1];
        hudCursorState.wx = hit[0];
        hudCursorState.wy = hit[1];
        hudCursorState.wz = hit[2];
        emitCursorMovedThrottled(hit[0], hit[1], hit[2] || 0);
        if (cameraState.isPainting) {
          sendBrushDab(hit[0], hit[1], false);
        }
      }
    } else if ((editorState.mode === 'place_unit' || editorState.mode === 'place_doodad') &&
               !cameraState.isRotating && !cameraState.isPanning) {
      let hit = raycastTerrain(e.clientX, e.clientY);
      if (hit) {
        if (editorState.placeSpec && viewer && viewer.map && typeof viewer.map.evaluateEntityPlacement === 'function') {
          let evalRes = viewer.map.evaluateEntityPlacement(
            editorState.placeSpec.kind,
            editorState.placeSpec.rawcode,
            null,
            hit[0],
            hit[1],
            editorState.ignorePathing
          );
          editorState.placementEval = evalRes;
          editorState.hoverWx = evalRes.x;
          editorState.hoverWy = evalRes.y;
          hudCursorState.wx = evalRes.x;
          hudCursorState.wy = evalRes.y;
          hudCursorState.wz = evalRes.z;
        } else {
          editorState.placementEval = null;
          editorState.hoverWx = hit[0];
          editorState.hoverWy = hit[1];
          hudCursorState.wx = hit[0];
          hudCursorState.wy = hit[1];
          hudCursorState.wz = hit[2];
        }
        syncPlacementGhostNow();
      }
    } else if (editorState.isDraggingEntity && editorState.groupDrag && editorState.groupDrag.items.length > 0) {
      if (Math.hypot(e.clientX - cameraState.downX, e.clientY - cameraState.downY) >= 4) {
        let hit = raycastTerrain(e.clientX, e.clientY);
        if (hit && viewer && viewer.map) {
          editorState.dragMoved = true;
          let gd = editorState.groupDrag;
          let lead = gd.items[gd.leadIndex] || gd.items[0];
          let tx = hit[0], ty = hit[1], tz = hit[2];
          if (typeof viewer.map.evaluateEntityPlacement === 'function') {
            let evalRes = viewer.map.evaluateEntityPlacement(
              lead.kind,
              lead.id,
              lead.creationNumber,
              hit[0],
              hit[1],
              editorState.ignorePathing
            );
            editorState.placementEval = evalRes;
            tx = evalRes.x;
            ty = evalRes.y;
            tz = evalRes.z;
          }
          let dx = tx - lead.origX;
          let dy = ty - lead.origY;
          if (!editorState.placementEval || editorState.placementEval.valid || editorState.ignorePathing) {
            gd.lastValidDx = dx;
            gd.lastValidDy = dy;
            editorState.dragLastValidPos = { x: tx, y: ty, z: tz };
          }
          let hasHeight = typeof viewer.map.heightAt === 'function';
          for (let it of gd.items) {
            it.x = it.origX + dx;
            it.y = it.origY + dy;
            it.z = hasHeight ? viewer.map.heightAt(it.x, it.y) : it.origZ;
            if (it.ref) { it.ref.x = it.x; it.ref.y = it.y; it.ref.z = it.z; }
            applyLiveEntityTransform(it.kind, it.creationNumber, { x: it.x, y: it.y, z: it.z });
          }
        }
      }
      return;
    }

    if (!cameraState.isRotating && !cameraState.isPanning) {
      let hit = raycastTerrain(e.clientX, e.clientY);
      if (hit) {
        hudCursorState.wx = hit[0];
        hudCursorState.wy = hit[1];
        hudCursorState.wz = hit[2];
        emitCursorMovedThrottled(hit[0], hit[1], hit[2] || 0);
      }
      if (editorState.mode === 'select' && hitTestSelectedFacingHandle(e.clientX, e.clientY)) {
        canvas.style.cursor = 'grab';
      } else if (editorState.mode === 'select') {
        canvas.style.cursor = 'default';
      }
      return;
    }

    let dx = e.clientX - cameraState.lastX;
    let dy = e.clientY - cameraState.lastY;
    cameraState.lastX = e.clientX;
    cameraState.lastY = e.clientY;

    if (cameraState.isRotating) {
      if (!layerState.lockGameView) {
        cameraState.horizontalAngle -= dx * 0.008;
        cameraState.verticalAngle -= dy * 0.008;
        updateCamera();
      }
    } else if (cameraState.isPanning) {
      if (!viewer || !viewer.map || !viewer.map.worldScene) return;
      let scene = viewer.map.worldScene;
      let dirX = scene.camera.directionX;
      let dirY = scene.camera.directionY;
      let lenX = Math.hypot(dirX[0], dirX[1]) || 1;
      let lenY = Math.hypot(dirY[0], dirY[1]) || 1;
      let w = Math.max(canvas.width, 1);
      let h = Math.max(canvas.height, 1);
      let aspect = w / h;
      let sw = (-dx / w) * cameraState.distance * aspect * 1.1;
      let sh = (dy / h) * cameraState.distance * 1.1;

      cameraState.target[0] += (dirX[0] / lenX) * sw + (dirY[0] / lenY) * sh;
      cameraState.target[1] += (dirX[1] / lenX) * sw + (dirY[1] / lenY) * sh;
      cameraState.target[2] = sampleCameraTargetHeight(cameraState.target[0], cameraState.target[1]);
      updateCamera();
    }
  });

  canvas.addEventListener('wheel', (e) => {
    e.preventDefault();
    let delta = e.deltaY > 0 ? 1 : -1;
    if (e.shiftKey && rotateActiveSelectionOrGhost(delta > 0 ? -15 : 15)) {
      return;
    }
    if (e.altKey && scaleActiveSelectionOrGhost(delta > 0 ? 0.92 : 1.08)) {
      return;
    }
    if (!layerState.lockGameView) {
      cameraState.distance = Math.max(300, Math.min(18000, cameraState.distance * (1 + delta * 0.12)));
      updateCamera();
    }
  });

  function centerTargetOnMap() {
    if (viewer && viewer.map && viewer.map.centerOffset && viewer.map.mapSize) {
      let cx = viewer.map.centerOffset[0] + (viewer.map.mapSize[0] - 1) * 64;
      let cy = viewer.map.centerOffset[1] + (viewer.map.mapSize[1] - 1) * 64;
      let cz = sampleCameraTargetHeight(cx, cy);
      cameraState.target = [cx, cy, cz];
    }
  }

  function resetCamera() {
    cameraState.horizontalAngle = 0;
    cameraState.verticalAngle = Math.PI / 4;
    cameraState.distance = 3200;
    centerTargetOnMap();
    updateCamera();
  }

  function clearMap() {
    editorState.selectedEntity = null;
    if (viewer && viewer.map) {
      try { viewer.map.die(); } catch (e) {}
      viewer.map = null;
    }
    if (noMapHint) noMapHint.style.display = 'flex';
    if (loadingOverlay) loadingOverlay.style.display = 'none';
  }

  function loadMapFromUrl(url, title) {
    editorState.selectedEntity = null;
    if (noMapHint) noMapHint.style.display = 'none';
    if (loadingOverlay) loadingOverlay.style.display = 'none';
    if (loadingSpinner) loadingSpinner.textContent = 'Cargando Terreno y Modelos 3D...';
    if (loadingBarFill) loadingBarFill.style.width = '30%';
    if (loadingDetails) loadingDetails.textContent = 'Descargando datos del mapa...';
    postMsg({ type: 'map_load_progress', percent: 82, text: 'Cargando datos MPQ en el motor 3D...' });

    fetch(url)
      .then((res) => {
        if (!res.ok) throw new Error('HTTP ' + res.status);
        return res.arrayBuffer();
      })
      .then((buffer) => {
        if (!buffer || buffer.byteLength === 0) {
          clearMap();
          postMsg({ type: 'map_loaded_success' });
          return;
        }

        if (loadingBarFill) loadingBarFill.style.width = '68%';
        if (loadingDetails) loadingDetails.textContent = 'Procesando terreno, acantilados y doodads...';
        postMsg({ type: 'map_load_progress', percent: 90, text: 'Construyendo mallas de terreno, acantilados, árboles y unidades...' });

        // Ceder un frame para que el diálogo de progreso se pinte antes del parseo síncrono
        requestAnimationFrame(() => {
          try {
            viewer.loadMap(buffer);
            applyLayerVisibility();
            centerTargetOnMap();
            resizeCanvas();
            updateCamera();
            if (loadingBarFill) loadingBarFill.style.width = '100%';
            if (loadingOverlay) loadingOverlay.style.display = 'none';
            if (noMapHint) noMapHint.style.display = 'none';

            postMsg({ type: 'map_load_progress', percent: 100, text: 'Mapa listo.' });
            postMsg({ type: 'map_loaded_success' });
          } catch (innerErr) {
            console.error('Error al procesar mapa 3D:', innerErr);
            postMsg({ type: 'map_load_error', error: innerErr && innerErr.message ? innerErr.message : String(innerErr) });
          }
        });
      })
      .catch((err) => {
        console.error('Error al cargar mapa:', err);
        if (loadingDetails) loadingDetails.textContent = 'Error cargando mapa: ' + err.message;
        postMsg({ type: 'map_load_error', error: err && err.message ? err.message : String(err) });
      });
  }

  // Base files listener
  viewer.on('loadedbasefiles', () => {
    postMsg({ type: 'map_engine_ready' });
  });

  // Listen to C# messages
  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', (event) => {
      let data = event.data;
      if (!data) return;

      if (data.action === 'load_map') {
        loadMapFromUrl(data.url || 'https://w3studio.local/currentmap.w3x', data.title);
      } else if (data.action === 'clear_map') {
        clearMap();
      } else if (data.action === 'reset_camera') {
        resetCamera();
      } else if (data.action === 'pan_camera_to') {
        if (typeof data.x === 'number' && typeof data.y === 'number') {
          cameraState.target[0] = data.x;
          cameraState.target[1] = data.y;
          cameraState.target[2] = sampleCameraTargetHeight(data.x, data.y);
          updateCamera();
        }
      } else if (data.action === 'set_camera_params') {
        if (typeof data.distance === 'number') {
          cameraState.distance = Math.max(300, Math.min(18000, data.distance));
        }
        if (typeof data.angleDeg === 'number') {
          cameraState.horizontalAngle = ((data.angleDeg - 90) * Math.PI) / 180;
        }
        updateCamera();
      } else if (data.action === 'set_lighting') {
        if (typeof window.setW3LightingPreset === 'function') {
          window.setW3LightingPreset(data.preset);
        }
      } else if (data.action === 'set_sky') {
        if (typeof window.setW3SkyModel === 'function') {
          window.setW3SkyModel(data.sky);
        }
      } else if (data.action === 'set_terrain_brush') {
        brushState.active = !!data.active;
        brushState.size = typeof data.size === 'number' ? data.size : 2;
        brushState.isSquare = !!data.isSquare;
        brushState.shape = typeof data.shape === 'string' && data.shape
          ? data.shape
          : (brushState.isSquare ? 'square' : 'circle');
        brushState.mode = typeof data.brushMode === 'string' && data.brushMode ? data.brushMode : 'terrain';
        if (brushState.active) {
          editorState.mode = 'terrain';
          editorState.placeSpec = null;
          canvas.style.cursor = 'crosshair';
        } else {
          if (editorState.mode === 'terrain') editorState.mode = 'select';
          brushState.hoverWx = null;
          brushState.hoverWy = null;
          canvas.style.cursor = (editorState.mode === 'place_unit' || editorState.mode === 'place_doodad') ? 'crosshair' : 'default';
        }
      } else if (data.action === 'set_editor_mode') {
        editorState.mode = data.mode || 'select';
        editorState.placeSpec = data.placeSpec || null;
        editorState.placementEval = null;
        brushState.active = editorState.mode === 'terrain';
        canvas.style.cursor = (editorState.mode === 'select' || editorState.mode === 'camera') ? 'default' : 'crosshair';
        if (editorState.mode !== 'place_unit' && editorState.mode !== 'place_doodad') {
          editorState.hoverWx = null;
          editorState.hoverWy = null;
          if (viewer && viewer.map && typeof viewer.map.clearPlacementGhost === 'function') {
            viewer.map.clearPlacementGhost();
          }
        } else if (editorState.placeSpec) {
          if (viewer && viewer.map && typeof viewer.map.getEntityPathingSpec === 'function') {
            viewer.map.getEntityPathingSpec(editorState.placeSpec.kind, editorState.placeSpec.rawcode);
          }
          rollNextPlacementSpec();
        }
      } else if (data.action === 'set_pathing_options') {
        editorState.ignorePathing = !!data.ignorePathing;
      } else if (data.action === 'set_object_overrides') {
        window._w3sObjectOverrides = data.overrides || null;
        if (viewer) {
          viewer._w3sObjectOverrides = window._w3sObjectOverrides;
          if (viewer.map && typeof viewer.map.applyLiveObjectOverrides === 'function') {
            viewer.map.applyLiveObjectOverrides(window._w3sObjectOverrides);
          }
        }
        if (typeof window._w3sPulseRender === 'function') {
          window._w3sPulseRender(60);
        }
      } else if (data.action === 'select_entity') {
        if (viewer && viewer.map && typeof viewer.map.getEntityTransform === 'function') {
          let ent = viewer.map.getEntityTransform(data.kind, data.creationNumber);
          setSelectedEntitiesList(ent ? [ent] : []);
          if (ent && data.focus) {
            cameraState.target = [ent.x, ent.y, ent.z || 0];
            if (typeof data.distance === 'number') cameraState.distance = data.distance;
            updateCamera();
          }
        }
      } else if (data.action === 'select_entities' && Array.isArray(data.entities)) {
        if (viewer && viewer.map && typeof viewer.map.getEntityTransform === 'function') {
          let resolved = [];
          for (let k of data.entities) {
            let ent = viewer.map.getEntityTransform(k.kind, k.creationNumber);
            if (ent) resolved.push(ent);
          }
          setSelectedEntitiesList(resolved);
          if (resolved.length > 0 && data.focus) {
            let first = resolved[0];
            cameraState.target = [first.x, first.y, first.z || 0];
            if (typeof data.distance === 'number') cameraState.distance = data.distance;
            updateCamera();
          }
        }
      } else if (data.action === 'focus_world_point') {
        let hz = sampleCameraTargetHeight(data.x, data.y);
        cameraState.target = [data.x, data.y, hz];
        if (typeof data.distance === 'number') cameraState.distance = data.distance;
        updateCamera();
      } else if (data.action === 'spawn_entity') {
        if (viewer && viewer.map) {
          if (data.kind === 'unit' && typeof viewer.map.addLiveUnit === 'function') {
            viewer.map.addLiveUnit(data.opts);
          } else if (data.kind === 'doodad' && typeof viewer.map.addLiveDoodad === 'function') {
            viewer.map.addLiveDoodad(data.opts);
          }
          setSelectedEntitiesList([{
            kind: data.kind,
            creationNumber: data.opts.creationNumber,
            id: data.opts.id,
            x: data.opts.x,
            y: data.opts.y,
            z: data.opts.z || 0,
            angle: data.opts.angle || 0,
            scale: data.opts.scale || 1,
            player: data.opts.player || 0
          }]);
          applyLayerVisibility();
        }
      } else if (data.action === 'set_layer_visibility') {
        if (typeof data.showUnits === 'boolean') layerState.showUnits = data.showUnits;
        if (typeof data.showDoodads === 'boolean') layerState.showDoodads = data.showDoodads;
        if (typeof data.showRegions === 'boolean') layerState.showRegions = data.showRegions;
        if (typeof data.showCameras === 'boolean') layerState.showCameras = data.showCameras;
        if (typeof data.showGrid === 'boolean') {
          layerState.showGrid = data.showGrid;
          if (!data.showGrid) layerState.gridLevel = 0;
          else if (layerState.gridLevel === 0) layerState.gridLevel = 1;
        }
        if (typeof data.gridLevel === 'number') {
          layerState.gridLevel = Math.max(0, Math.min(3, data.gridLevel | 0));
          layerState.showGrid = layerState.gridLevel > 0;
        }
        if (typeof data.showPathing === 'boolean') layerState.showPathing = data.showPathing;
        if (typeof data.showBounds === 'boolean') layerState.showBounds = data.showBounds;
        if (typeof data.showWeather === 'boolean') layerState.showWeather = data.showWeather;
        if (typeof data.weatherOverride === 'string') layerState.weatherOverride = data.weatherOverride;
        applyLayerVisibility();
        syncMapViewOptions();
        syncMapWeather3D();
      } else if (data.action === 'set_view_options') {
        if (typeof data.showFog === 'boolean') layerState.showFog = data.showFog;
        if (typeof data.showLighting === 'boolean') layerState.showLighting = data.showLighting;
        if (typeof data.showShadows === 'boolean') layerState.showShadows = data.showShadows;
        if (typeof data.showWater === 'boolean') layerState.showWater = data.showWater;
        if (typeof data.showSky === 'boolean') layerState.showSky = data.showSky;
        if (typeof data.showPathing === 'boolean') layerState.showPathing = data.showPathing;
        if (typeof data.terrainMode === 'number') layerState.terrainMode = Math.max(0, Math.min(2, data.terrainMode | 0));
        if (typeof data.gridLevel === 'number') {
          layerState.gridLevel = Math.max(0, Math.min(3, data.gridLevel | 0));
          layerState.showGrid = layerState.gridLevel > 0;
        }
        if (typeof data.lockGameView === 'boolean') {
          layerState.lockGameView = data.lockGameView;
          if (data.lockGameView) {
            cameraState.distance = 1650;
            cameraState.horizontalAngle = 0;
            cameraState.verticalAngle = (34 * Math.PI) / 180;
            updateCamera();
          }
        }
        syncMapViewOptions();
      } else if (data.action === 'game_view_settings') {
        applyGameViewSettings(typeof data.lockGameView === 'boolean' ? data.lockGameView : undefined);
      } else if (data.action === 'reload_shadow_map' && typeof data.shdBase64 === 'string') {
        if (viewer && viewer.map && typeof viewer.map.reloadShadowMapBytes === 'function') {
          const bin = atob(data.shdBase64);
          const bytes = new Uint8Array(bin.length);
          for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
          viewer.map.reloadShadowMapBytes(bytes);
        }
      } else if (data.action === 'set_regions' && Array.isArray(data.regions)) {
        regionState.regions = data.regions;
        syncMapWeather3D();
      } else if (data.action === 'set_cameras' && Array.isArray(data.cameras)) {
        cameraPreviewState.cameras = data.cameras;
        if (cameraPreviewState.selectedIndex >= cameraPreviewState.cameras.length) {
          cameraPreviewState.selectedIndex = -1;
        }
      } else if (data.action === 'select_camera') {
        cameraPreviewState.selectedIndex = typeof data.index === 'number' ? data.index : -1;
        if (data.focus && cameraPreviewState.selectedIndex >= 0 && cameraPreviewState.selectedIndex < cameraPreviewState.cameras.length) {
          let c = cameraPreviewState.cameras[cameraPreviewState.selectedIndex];
          let hz = sampleCameraTargetHeight(c.targetX, c.targetY);
          cameraState.target = [c.targetX, c.targetY, hz + (c.zOffset || 0)];
          cameraState.distance = Math.max(300, Math.min(18000, c.distance || 1650));
          let rot = typeof c.rotation === 'number' ? c.rotation : 90;
          cameraState.horizontalAngle = ((rot - 90) * Math.PI) / 180;
          let aoa = typeof c.angleOfAttack === 'number' ? c.angleOfAttack : 304;
          if (aoa < 180) aoa += 360;
          cameraState.verticalAngle = Math.min(Math.max(0.08, ((aoa - 270) * Math.PI) / 180), Math.PI / 2 - 0.04);
          updateCamera();
        }
      } else if (data.action === 'select_region') {
        regionState.selectedNumber = typeof data.creationNumber === 'number' && data.creationNumber >= 0
          ? data.creationNumber
          : null;
        if (data.focus && regionState.selectedNumber !== null) {
          let reg = regionState.regions.find(r => r.creationNumber === regionState.selectedNumber);
          if (reg) {
            let cx = (reg.left + reg.right) * 0.5;
            let cy = (reg.bottom + reg.top) * 0.5;
            let hz = sampleCameraTargetHeight(cx, cy);
            cameraState.target = [cx, cy, hz];
            if (typeof data.distance === 'number') cameraState.distance = data.distance;
            updateCamera();
          }
        }
      } else if (data.action === 'focus_camera_preset' && data.camera) {
        let c = data.camera;
        let hz = sampleCameraTargetHeight(c.targetX, c.targetY);
        cameraState.target = [c.targetX, c.targetY, hz + (c.zOffset || 0)];
        cameraState.distance = Math.max(300, Math.min(18000, c.distance || 1650));
        let rot = typeof c.rotation === 'number' ? c.rotation : 90;
        cameraState.horizontalAngle = ((rot - 90) * Math.PI) / 180;
        let aoa = typeof c.angleOfAttack === 'number' ? c.angleOfAttack : 304;
        if (aoa < 180) aoa += 360;
        cameraState.verticalAngle = Math.min(Math.max(0.08, ((aoa - 270) * Math.PI) / 180), Math.PI / 2 - 0.04);
        updateCamera();
      } else if (data.action === 'request_camera_state') {
        let hz = sampleCameraTargetHeight(cameraState.target[0], cameraState.target[1]);
        let rot = 90 + (cameraState.horizontalAngle * 180) / Math.PI;
        rot = ((rot % 360) + 360) % 360;
        let aoa = 270 + (cameraState.verticalAngle * 180) / Math.PI;
        postMsg({
          type: 'camera_state_captured',
          requestId: data.requestId || '',
          targetX: cameraState.target[0],
          targetY: cameraState.target[1],
          zOffset: cameraState.target[2] - hz,
          rotation: rot,
          angleOfAttack: aoa,
          distance: cameraState.distance
        });
      } else if (data.action === 'update_entity') {
        if (viewer && viewer.map) {
          if (data.kind === 'unit' && typeof viewer.map.updateLiveUnit === 'function') {
            viewer.map.updateLiveUnit(data.creationNumber, data.opts);
          } else if (data.kind === 'doodad' && typeof viewer.map.updateLiveDoodad === 'function') {
            viewer.map.updateLiveDoodad(data.creationNumber, data.opts);
          }
          if (editorState.selectedEntity && editorState.selectedEntity.creationNumber === data.creationNumber) {
            Object.assign(editorState.selectedEntity, data.opts);
          }
        }
      } else if (data.action === 'delete_entity') {
        if (viewer && viewer.map) {
          if (data.kind === 'unit' && typeof viewer.map.removeLiveUnit === 'function') {
            viewer.map.removeLiveUnit(data.creationNumber);
          } else if (data.kind === 'doodad' && typeof viewer.map.removeLiveDoodad === 'function') {
            viewer.map.removeLiveDoodad(data.creationNumber);
          }
          if (editorState.selectedEntities.some(s => s.kind === data.kind && s.creationNumber === data.creationNumber)) {
            setSelectedEntitiesList(editorState.selectedEntities.filter(s => !(s.kind === data.kind && s.creationNumber === data.creationNumber)));
          }
        }
      } else if (data.action === 'patch_w3e_corners' && Array.isArray(data.patches)) {
        if (viewer && viewer.map && typeof viewer.map.patchW3eCorners === 'function') {
          brushState.inFlightCount++;
          brushState.reloadQueue = brushState.reloadQueue
            .then(() => viewer.map && viewer.map.patchW3eCorners(
              data.patches,
              data.minX,
              data.maxX,
              data.minY,
              data.maxY,
              !!data.cliffsChanged
            ))
            .catch((err) => console.error('Error parcheando w3e:', err))
            .finally(() => {
              brushState.inFlightCount = Math.max(0, brushState.inFlightCount - 1);
            });
        }
      } else if (data.action === 'reload_w3e' && data.base64) {
        if (viewer && viewer.map && typeof viewer.map.reloadW3eTerrain === 'function') {
          let binStr = atob(data.base64);
          let bytes = new Uint8Array(binStr.length);
          for (let i = 0; i < binStr.length; i++) {
            bytes[i] = binStr.charCodeAt(i);
          }
          brushState.reloadQueue = brushState.reloadQueue
            .then(() => viewer.map && viewer.map.reloadW3eTerrain(bytes.buffer))
            .catch((err) => console.error('Error recargando w3e:', err));
        }
      } else if (data.action === 'patch_wpm_subcells' && data.base64) {
        if (viewer && viewer.map && viewer.map._w3sPathing && viewer.map._w3sPathing.cells) {
          const wpm = viewer.map._w3sPathing;
          const binStr = atob(data.base64);
          const minSx = data.minSx | 0;
          const minSy = data.minSy | 0;
          const subW = data.subW | 0;
          const subH = data.subH | 0;
          for (let row = 0; row < subH; row++) {
            const sy = minSy + row;
            if (sy < 0 || sy >= wpm.height) continue;
            for (let col = 0; col < subW; col++) {
              const sx = minSx + col;
              if (sx < 0 || sx >= wpm.width) continue;
              const srcIdx = row * subW + col;
              if (srcIdx < binStr.length) {
                wpm.cells[sy * wpm.width + sx] = binStr.charCodeAt(srcIdx);
              }
            }
          }
          if (viewer.map._w3sPathingOverlay3D) {
            viewer.map._w3sPathingOverlay3D.markDirty();
          }
        }
      }
    });

    postMsg({ type: 'map_engine_script_loaded' });
  }

  // Block O1: Adaptive Idle/Interactive Frame Pacing + Live Performance Telemetry
  // Full 60 FPS during any camera/brush/selection/keyboard/host interaction; smoothly steps down
  // to 20 FPS after 2.5 s of idle time to save GPU/CPU while keeping water/animations alive.
  let renderRafId = 0;
  let idleTimerId = 0;
  let hostRenderPaused = false;
  let pulseRenderFrames = 0;
  let lastInteractionMs = performance.now();
  let lastRenderFrameMs = 0;
  let idleFpsCap = 20;
  let idleThresholdMs = 2500;
  let fpsFrameCount = 0;
  let fpsWindowStart = performance.now();
  let measuredFps = 60;

  function markViewportInteractive() {
    lastInteractionMs = performance.now();
    if (idleTimerId) {
      clearTimeout(idleTimerId);
      idleTimerId = 0;
      ensureRenderLoop();
    }
  }

  function isViewportIdle(nowMs) {
    if (idleFpsCap <= 0) return false;
    if (pulseRenderFrames > 0) return false;
    if (cameraState && (cameraState.dragging || cameraState.orbiting || cameraState.keysPressed)) {
      if (cameraState.dragging || cameraState.orbiting) return false;
      if (cameraState.keysPressed && cameraState.keysPressed.size > 0) return false;
    }
    if (brushState && (brushState.isPainting || brushState.inFlightCount > 0)) return false;
    return (nowMs - lastInteractionMs) >= idleThresholdMs;
  }

  function scheduleNextFrame(nowMs) {
    if (document.hidden || (hostRenderPaused && pulseRenderFrames <= 0)) return;
    if (isViewportIdle(nowMs)) {
      const targetInterval = 1000 / idleFpsCap;
      const elapsed = lastRenderFrameMs > 0 ? (nowMs - lastRenderFrameMs) : targetInterval;
      const waitMs = Math.max(4, targetInterval - elapsed);
      idleTimerId = window.setTimeout(() => {
        idleTimerId = 0;
        if (!document.hidden && (!hostRenderPaused || pulseRenderFrames > 0) && !renderRafId) {
          renderRafId = requestAnimationFrame(step);
        }
      }, waitMs);
    } else {
      renderRafId = requestAnimationFrame(step);
    }
  }

  function step(nowMs) {
    renderRafId = 0;
    if (document.hidden || (hostRenderPaused && pulseRenderFrames <= 0)) return;
    if (pulseRenderFrames > 0) pulseRenderFrames--;

    const prevFrameMs = lastRenderFrameMs;
    lastRenderFrameMs = nowMs;
    const dtMs = prevFrameMs > 0 ? Math.min(100, Math.max(4, nowMs - prevFrameMs)) : (1000 / 60);
    fpsFrameCount++;
    const fpsDt = nowMs - fpsWindowStart;
    if (fpsDt >= 1000) {
      measuredFps = Math.round((fpsFrameCount * 1000) / fpsDt);
      fpsFrameCount = 0;
      fpsWindowStart = nowMs;
    }

    viewer._w3sLastDtSec = dtMs / 1000;
    viewer.updateAndRender(dtMs);
    drawViewportOverlays(nowMs);
    scheduleNextFrame(performance.now());
  }

  function ensureRenderLoop() {
    if (!document.hidden && (!hostRenderPaused || pulseRenderFrames > 0) && !renderRafId && !idleTimerId) {
      renderRafId = requestAnimationFrame(step);
    }
  }

  window._w3sPulseRender = function (frames) {
    pulseRenderFrames = Math.max(pulseRenderFrames, typeof frames === 'number' ? frames : 45);
    markViewportInteractive();
    ensureRenderLoop();
  };

  window.__w3sPerf = {
    getStats() {
      const culler = viewer && viewer.map ? viewer.map._w3sTerrainCull : null;
      const glTracker = viewer && viewer.gl ? viewer.gl._w3sPipelineTracker : null;
      return {
        fps: measuredFps,
        idleMode: isViewportIdle(performance.now()),
        idleFpsCap,
        terrainCulling: culler ? culler.getStats() : null,
        glRedundantCallsSkipped: glTracker ? glTracker.redundantSkipped : 0
      };
    },
    setTerrainCulling(enabled) {
      const culler = viewer && viewer.map ? viewer.map._w3sTerrainCull : null;
      if (culler) {
        culler.enabled = !!enabled;
        culler._dirtyRuns = true;
        markViewportInteractive();
      }
    },
    setHoldRuns(hold) {
      const culler = viewer && viewer.map ? viewer.map._w3sTerrainCull : null;
      if (culler) {
        culler.holdRuns = !!hold;
        markViewportInteractive();
      }
    },
    setIdleFpsCap(cap) {
      idleFpsCap = Math.max(0, Number(cap) || 0);
      markViewportInteractive();
    }
  };

  window.__w3sGetVisualState = () => {
    const map = viewer && viewer.map ? viewer.map : null;
    const sky = map && map._w3sSkyDome ? map._w3sSkyDome : null;
    const shoreTotal = map && Array.isArray(map._w3sShoreRecords) ? map._w3sShoreRecords.length : 0;
    const shoreVisible = map && typeof map._w3sShoreVisibleCount === 'number' ? map._w3sShoreVisibleCount : shoreTotal;
    return {
      layerState: Object.assign({}, layerState),
      hasPathing: !!(map && map._w3sPathing),
      pathingSize: map && map._w3sPathing
        ? [map._w3sPathing.width, map._w3sPathing.height]
        : null,
      visuals: map ? map._w3sVisuals : null,
      sky: {
        active: !!(sky && sky.active),
        modelPath: sky ? (sky.modelPath || '') : '',
        detectedPath: map ? (map._w3sDetectedSkyPath || '') : ''
      },
      shorelines: {
        total: shoreTotal,
        visible: shoreVisible
      },
      walkables: map && map._w3sWalkableSurfaces
        ? map._w3sWalkableSurfaces.getStats()
        : { count: 0, triangles: 0 },
      perf: window.__w3sPerf.getStats()
    };
  };

  ['pointerdown', 'pointermove', 'wheel', 'keydown', 'keyup'].forEach((evt) => {
    window.addEventListener(evt, markViewportInteractive, { passive: true });
  });

  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', (ev) => {
      markViewportInteractive();
      if (ev.data && ev.data.action === 'set_render_paused') {
        hostRenderPaused = !!ev.data.paused;
        ensureRenderLoop();
      }
    });
  }
  document.addEventListener('visibilitychange', () => {
    markViewportInteractive();
    ensureRenderLoop();
  });
  window.addEventListener('focus', () => {
    markViewportInteractive();
    ensureRenderLoop();
  });
  ensureRenderLoop();

})();
