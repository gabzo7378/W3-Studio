using System;
using System.Collections.Generic;
using W3Studio.Models;

namespace W3Studio.Services
{
    public enum TerrainCliffTool
    {
        None = 0,
        DecreaseOne,
        SameLevel,
        IncreaseOne,
        Water,
        Ramp
    }

    public enum TerrainWaterDepthMode
    {
        Auto = 0,
        Shallow = 1,
        Deep = 2
    }

    public enum TerrainHeightTool
    {
        None = 0,
        Raise,
        Lower,
        Plateau,
        Noise,
        Smooth,
        Slope,
        SetExactHeight,
        Terrace,
        ThermalErosion
    }

    public enum TerrainBrushShape
    {
        Circle = 0,
        Square = 1,
        Diamond = 2
    }

    public enum TerrainBoundaryTool
    {
        None = 0,
        Add = 1,
        Remove = 2
    }

    public enum TerrainPathingTool
    {
        None = 0,
        BlockWalk = 1,
        BlockBuild = 2,
        BlockFly = 3,
        BlockWalkAndBuild = 4,
        BlockAll = 5,
        Erase = 6
    }

    public sealed record TerrainCornerInspection(
        int GridX,
        int GridY,
        int TextureIndex,
        bool HasBlight,
        int CliffTileIndex,
        int CliffLayer,
        float WorldZ,
        bool IsWater,
        bool IsRamp,
        bool IsBoundary);

    public sealed class TerrainBrushOptions
    {
        public bool ApplyTexture { get; set; }
        public int TextureIndex { get; set; }
        public bool ApplyBlight { get; set; }

        public bool ApplyCliff { get; set; }
        public TerrainCliffTool CliffTool { get; set; } = TerrainCliffTool.None;
        public TerrainWaterDepthMode WaterDepthMode { get; set; } = TerrainWaterDepthMode.Auto;
        public int CliffTileIndex { get; set; } = -1; // -1 = mantener cliff tileset existente

        public bool ApplyHeight { get; set; }
        public TerrainHeightTool HeightTool { get; set; } = TerrainHeightTool.None;
        public float HeightStrength { get; set; } = 1.0f;
        public float TargetExactZ { get; set; } = 0f;
        public float TerraceStepZ { get; set; } = 64f;
        public bool NoLimitsMode { get; set; }

        public TerrainBoundaryTool BoundaryTool { get; set; } = TerrainBoundaryTool.None;
        public TerrainPathingTool PathingTool { get; set; } = TerrainPathingTool.None;

        public int BrushSize { get; set; } = 2; // 1..32 (estándar 1..16 + No-Limits hasta 32)
        public TerrainBrushShape Shape { get; set; } = TerrainBrushShape.Circle;
    }

    public sealed class TerrainStrokeState
    {
        public int AnchorLayer { get; set; } = 2;
        public ushort AnchorWaterRaw { get; set; } = 8448;
        public int AnchorWaterSurfaceLayer { get; set; } = 2;
        public bool AnchorIsWater { get; set; }
        public float AnchorWorldZ { get; set; }
        public bool HasAnchor { get; set; }

        public bool HasSlopeOrigin { get; set; }
        public float SlopeOriginX { get; set; }
        public float SlopeOriginY { get; set; }
        public float SlopeOriginZ { get; set; }
    }

    public sealed class TerrainCornerPatch
    {
        public int X { get; set; }
        public int Y { get; set; }
        public ushort GroundHeightRaw { get; set; }
        public ushort WaterRaw { get; set; }
        public byte FlagsAndTex { get; set; }
        public byte Variations { get; set; }
        public byte CliffAndLayer { get; set; }
    }

    public sealed class TerrainDabResult
    {
        public bool Modified { get; set; }
        public bool CliffsChanged { get; set; }
        public int MinX { get; set; }
        public int MaxX { get; set; }
        public int MinY { get; set; }
        public int MaxY { get; set; }
        public List<TerrainCornerPatch> Patches { get; } = new List<TerrainCornerPatch>();
    }

    public static class TerrainBrushService
    {
        private static readonly Random Rng = new Random();

        public static bool ApplyDab(
            MapProject project,
            float worldX,
            float worldY,
            TerrainBrushOptions opts,
            bool isStrokeStart,
            TerrainStrokeState state)
        {
            return ApplyDabDetailed(project, worldX, worldY, opts, isStrokeStart, state).Modified;
        }

        public static TerrainDabResult ApplyDabDetailed(
            MapProject project,
            float worldX,
            float worldY,
            TerrainBrushOptions opts,
            bool isStrokeStart,
            TerrainStrokeState state)
        {
            var result = new TerrainDabResult();
            if (project?.Terrain?.RawW3eBytes == null || project.Terrain.RawW3eBytes.Length < 44)
                return result;

            var t = project.Terrain;
            int w = t.GridWidth;
            int h = t.GridHeight;
            if (w <= 1 || h <= 1)
                return result;

            int headerLen = 37 + 4 * t.GroundTiles.Count + 4 * t.CliffTiles.Count;
            if (t.RawW3eBytes.Length < headerLen + w * h * 7)
                return result;

            bool anyTool =
                opts.ApplyTexture ||
                opts.ApplyBlight ||
                opts.BoundaryTool != TerrainBoundaryTool.None ||
                (opts.ApplyCliff && opts.CliffTool != TerrainCliffTool.None) ||
                (opts.ApplyHeight && opts.HeightTool != TerrainHeightTool.None);

            if (!anyTool)
                return result;

            byte[] raw = t.RawW3eBytes;
            float fcx = (worldX - t.OffsetX) / 128f;
            float fcy = (worldY - t.OffsetY) / 128f;
            int centerCx = Math.Clamp((int)MathF.Round(fcx), 0, w - 1);
            int centerCy = Math.Clamp((int)MathF.Round(fcy), 0, h - 1);
            int centerOff = headerLen + (centerCy * w + centerCx) * 7;

            if (isStrokeStart || !state.HasAnchor)
            {
                state.AnchorLayer = raw[centerOff + 6] & 0x0F;
                state.AnchorWaterRaw = BitConverter.ToUInt16(raw, centerOff + 2);
                state.AnchorIsWater = (raw[centerOff + 4] & 0x40) != 0;
                state.AnchorWorldZ = GetCornerWorldZ(raw, centerOff);

                // Detectar plano de agua continuo si el ancla o sus vecinos cercanos ya tienen agua
                if (TryFindNearbyWaterPlane(raw, w, h, headerLen, centerCx, centerCy, out ushort nearbyWaterRaw, out int nearbySurfaceLayer))
                {
                    state.AnchorWaterRaw = nearbyWaterRaw;
                    state.AnchorWaterSurfaceLayer = nearbySurfaceLayer;
                }
                else
                {
                    int surfLayer = Math.Clamp(state.AnchorLayer, 1, 14);
                    state.AnchorWaterSurfaceLayer = surfLayer;
                    state.AnchorWaterRaw = ComputeWaterRawForLayer(surfLayer, state.AnchorWaterRaw);
                }

                state.HasAnchor = true;
            }

            // Radio en celdas: WC3 Size 1 -> ~0.75 celdas, Size 2 -> 1.5, Size 3 -> 2.5, Size 5 -> 4.0, Size 8 -> 6.5
            float radius = opts.BrushSize switch
            {
                <= 1 => 0.75f,
                2 => 1.55f,
                3 => 2.55f,
                <= 5 => 4.05f,
                _ => Math.Max(5.5f, opts.BrushSize * 0.8f)
            };

            int minX = Math.Max(0, (int)MathF.Floor(fcx - radius - 1));
            int maxX = Math.Min(w - 1, (int)MathF.Ceiling(fcx + radius + 1));
            int minY = Math.Max(0, (int)MathF.Floor(fcy - radius - 1));
            int maxY = Math.Min(h - 1, (int)MathF.Ceiling(fcy + radius + 1));

            // Snapshot previo para comparar cambios reales (altura/capa/flags) y calcular Smooth
            int capMinX = Math.Max(0, minX - 3);
            int capMaxX = Math.Min(w - 1, maxX + 3);
            int capMinY = Math.Max(0, minY - 3);
            int capMaxY = Math.Min(h - 1, maxY + 3);
            int capW = capMaxX - capMinX + 1;
            int capH = capMaxY - capMinY + 1;

            byte[] beforeBytes = new byte[capW * capH * 7];
            float[,]? snapshotZ = (opts.ApplyHeight && (opts.HeightTool == TerrainHeightTool.Smooth || opts.HeightTool == TerrainHeightTool.ThermalErosion))
                ? new float[capW, capH]
                : null;

            for (int sy = capMinY; sy <= capMaxY; sy++)
            {
                for (int sx = capMinX; sx <= capMaxX; sx++)
                {
                    int sOff = headerLen + (sy * w + sx) * 7;
                    int localOff = ((sy - capMinY) * capW + (sx - capMinX)) * 7;
                    Buffer.BlockCopy(raw, sOff, beforeBytes, localOff, 7);
                    if (snapshotZ != null)
                        snapshotZ[sx - capMinX, sy - capMinY] = GetCornerWorldZ(raw, sOff);
                }
            }

            // Si es herramienta Agua y tocamos un cuerpo de agua existente durante el trazo, sincronizar plano de agua
            if (opts.ApplyCliff && opts.CliffTool == TerrainCliffTool.Water &&
                TryFindWaterPlaneInBrush(raw, w, h, headerLen, minX, maxX, minY, maxY, fcx, fcy, radius, opts.Shape, out ushort brushWaterRaw, out int brushWaterSurface))
            {
                state.AnchorWaterRaw = brushWaterRaw;
                state.AnchorWaterSurfaceLayer = brushWaterSurface;
            }

            bool applyCliffTool = opts.ApplyCliff && opts.CliffTool != TerrainCliffTool.None;
            bool needLayerTopologyPass = applyCliffTool &&
                (opts.CliffTool == TerrainCliffTool.IncreaseOne ||
                 opts.CliffTool == TerrainCliffTool.DecreaseOne ||
                 opts.CliffTool == TerrainCliffTool.SameLevel ||
                 opts.CliffTool == TerrainCliffTool.Water);

            for (int cy = minY; cy <= maxY; cy++)
            {
                for (int cx = minX; cx <= maxX; cx++)
                {
                    float dist = GetBrushDistance(cx - fcx, cy - fcy, opts.Shape);
                    if (dist > radius)
                        continue;

                    float falloff = Math.Clamp(1.0f - (dist / Math.Max(radius, 0.5f)), 0.05f, 1.0f);
                    float smoothFalloff = falloff * falloff * (3f - 2f * falloff);

                    int idx = cy * w + cx;
                    int off = headerLen + idx * 7;

                    ushort gHeightRaw = BitConverter.ToUInt16(raw, off);
                    ushort waterRaw = BitConverter.ToUInt16(raw, off + 2);
                    byte flagsAndTex = raw[off + 4];
                    byte cliffAndLayer = raw[off + 6];

                    int groundTex = flagsAndTex & 0x0F;
                    byte flags = (byte)(flagsAndTex & 0xF0);
                    int cliffTex = (cliffAndLayer >> 4) & 0x0F;
                    int layer = cliffAndLayer & 0x0F;

                    // 1. Apply Texture / Blight
                    if (opts.ApplyTexture)
                    {
                        groundTex = Math.Clamp(opts.TextureIndex, 0, Math.Max(0, t.GroundTiles.Count - 1));
                        if (opts.ApplyBlight)
                            flags |= 0x20;
                        else
                            flags &= unchecked((byte)~0x20);
                    }
                    else if (opts.ApplyBlight)
                    {
                        flags |= 0x20;
                    }

                    // 1b. Apply Boundary (0x80)
                    if (opts.BoundaryTool == TerrainBoundaryTool.Add)
                    {
                        flags |= 0x80;
                    }
                    else if (opts.BoundaryTool == TerrainBoundaryTool.Remove)
                    {
                        flags &= unchecked((byte)~0x80);
                    }

                    // 2. Apply Cliff / Water (Ramp se procesa en pase dedicado tras estabilizar capas)
                    if (applyCliffTool && opts.CliffTool != TerrainCliffTool.Ramp)
                    {
                        if (opts.CliffTileIndex >= 0 && opts.CliffTileIndex < t.CliffTiles.Count)
                            cliffTex = opts.CliffTileIndex;

                        switch (opts.CliffTool)
                        {
                            case TerrainCliffTool.SameLevel:
                                layer = Math.Clamp(state.AnchorLayer, 0, opts.NoLimitsMode ? 15 : 14);
                                flags &= unchecked((byte)~0x10);
                                if (!state.AnchorIsWater)
                                    flags &= unchecked((byte)~0x40);
                                else
                                {
                                    waterRaw = MergeWaterHeightPreservingEdge(waterRaw, state.AnchorWaterRaw);
                                    flags |= 0x40;
                                }
                                break;

                            case TerrainCliffTool.IncreaseOne:
                                int maxCliffLvl = opts.NoLimitsMode ? 15 : 14;
                                layer = isStrokeStart || !state.HasAnchor
                                    ? Math.Clamp(state.AnchorLayer + 1, 0, maxCliffLvl)
                                    : Math.Clamp(Math.Max(layer, state.AnchorLayer + 1), 0, maxCliffLvl);
                                flags &= unchecked((byte)~0x10);
                                float raisedZ = ((gHeightRaw - 8192f) / 4f) + ((layer - 2) * 128f);
                                float existingWaterZ = (((waterRaw & 0x3FFF) - 8192f) / 4f) - 89.6f;
                                if ((flags & 0x40) != 0 && raisedZ >= existingWaterZ)
                                    flags &= unchecked((byte)~0x40);
                                break;

                            case TerrainCliffTool.DecreaseOne:
                                int decTarget = Math.Clamp(state.AnchorLayer - 1, 0, opts.NoLimitsMode ? 15 : 14);
                                layer = Math.Min(layer, decTarget);
                                flags &= unchecked((byte)~0x10);
                                break;

                            case TerrainCliffTool.Water:
                                int surfLayer = Math.Clamp(state.AnchorWaterSurfaceLayer, 1, 14);
                                int shallowBed = Math.Max(0, surfLayer - 1);
                                int deepBed = Math.Max(0, surfLayer - 2);
                                // WE 1.27b: Agua poco profunda = surfaceLayer - 1; Agua profunda = surfaceLayer - 2
                                int targetWaterLayer = opts.WaterDepthMode switch
                                {
                                    TerrainWaterDepthMode.Shallow => shallowBed,
                                    TerrainWaterDepthMode.Deep => deepBed,
                                    _ => state.AnchorIsWater ? deepBed : shallowBed
                                };
                                if (layer > targetWaterLayer || opts.WaterDepthMode == TerrainWaterDepthMode.Shallow)
                                    layer = targetWaterLayer;
                                waterRaw = MergeWaterHeightPreservingEdge(waterRaw, state.AnchorWaterRaw);
                                flags |= 0x40;
                                flags &= unchecked((byte)~0x10);
                                break;
                        }
                    }

                    // 3. Apply Height (Raise, Lower, Plateau, Noise, Smooth)
                    if (opts.ApplyHeight && opts.HeightTool != TerrainHeightTool.None)
                    {
                        float currentZ = ((gHeightRaw - 8192) / 4f) + ((layer - 2) * 128f);
                        float newZ = currentZ;
                        float strength = Math.Clamp(opts.HeightStrength, 0.2f, 2.5f);
                        float stepAmplitude = 26f * strength;

                        switch (opts.HeightTool)
                        {
                            case TerrainHeightTool.Raise:
                                newZ = currentZ + stepAmplitude * Math.Max(0.25f, smoothFalloff);
                                break;

                            case TerrainHeightTool.Lower:
                                newZ = currentZ - stepAmplitude * Math.Max(0.25f, smoothFalloff);
                                break;

                            case TerrainHeightTool.Plateau:
                                newZ = currentZ + (state.AnchorWorldZ - currentZ) * Math.Clamp((0.45f + 0.55f * smoothFalloff) * strength, 0.25f, 1.0f);
                                break;

                            case TerrainHeightTool.Noise:
                                float rnd = (float)(Rng.NextDouble() * 2.0 - 1.0);
                                newZ = currentZ + rnd * (22f * strength) * Math.Max(0.3f, smoothFalloff);
                                break;

                            case TerrainHeightTool.Smooth:
                                if (snapshotZ != null)
                                {
                                    float sum = 0f;
                                    int count = 0;
                                    for (int ny = Math.Max(capMinY, cy - 1); ny <= Math.Min(capMaxY, cy + 1); ny++)
                                    {
                                        for (int nx = Math.Max(capMinX, cx - 1); nx <= Math.Min(capMaxX, cx + 1); nx++)
                                        {
                                            sum += snapshotZ[nx - capMinX, ny - capMinY];
                                            count++;
                                        }
                                    }
                                    if (count > 0)
                                    {
                                        float avgZ = sum / count;
                                        newZ = currentZ + (avgZ - currentZ) * Math.Clamp((0.55f * smoothFalloff + 0.2f) * strength, 0.15f, 0.92f);
                                    }
                                }
                                break;

                            case TerrainHeightTool.SetExactHeight:
                                newZ = currentZ + (opts.TargetExactZ - currentZ) * Math.Clamp((0.55f + 0.45f * smoothFalloff) * strength, 0.30f, 1.0f);
                                break;

                            case TerrainHeightTool.Terrace:
                                float stepZ = Math.Clamp(opts.TerraceStepZ, 16f, 512f);
                                float quantizedZ = MathF.Round(currentZ / stepZ) * stepZ;
                                newZ = currentZ + (quantizedZ - currentZ) * Math.Clamp((0.50f + 0.50f * smoothFalloff) * strength, 0.25f, 1.0f);
                                break;

                            case TerrainHeightTool.ThermalErosion:
                                if (snapshotZ != null)
                                {
                                    float curSnap = snapshotZ[cx - capMinX, cy - capMinY];
                                    float talusThreshold = 42f; // ~18° natural talus per 128-unit cell
                                    float maxDrop = 0f;
                                    float lowestNeighbor = curSnap;
                                    for (int ny = Math.Max(capMinY, cy - 1); ny <= Math.Min(capMaxY, cy + 1); ny++)
                                    {
                                        for (int nx = Math.Max(capMinX, cx - 1); nx <= Math.Min(capMaxX, cx + 1); nx++)
                                        {
                                            if (nx == cx && ny == cy) continue;
                                            float nz = snapshotZ[nx - capMinX, ny - capMinY];
                                            float diagScale = (nx != cx && ny != cy) ? 1.4142f : 1.0f;
                                            float diff = curSnap - nz;
                                            if (diff > talusThreshold * diagScale && diff > maxDrop)
                                            {
                                                maxDrop = diff - talusThreshold * diagScale;
                                                lowestNeighbor = nz + talusThreshold * diagScale;
                                            }
                                        }
                                    }
                                    if (maxDrop > 0.01f)
                                    {
                                        newZ = currentZ + (lowestNeighbor - currentZ) * Math.Clamp(0.45f * smoothFalloff * strength, 0.10f, 0.85f);
                                    }
                                }
                                break;
                        }

                        float relZ = newZ - ((layer - 2) * 128f);
                        int newRawH = (int)MathF.Round(relZ * 4f + 8192f);
                        gHeightRaw = (ushort)Math.Clamp(newRawH, 0, 16383);
                    }

                    raw[off] = (byte)(gHeightRaw & 0xFF);
                    raw[off + 1] = (byte)((gHeightRaw >> 8) & 0xFF);
                    raw[off + 2] = (byte)(waterRaw & 0xFF);
                    raw[off + 3] = (byte)((waterRaw >> 8) & 0xFF);
                    raw[off + 4] = (byte)((flags & 0xF0) | (groundTex & 0x0F));
                    raw[off + 6] = (byte)(((cliffTex & 0x0F) << 4) | (layer & 0x0F));
                }
            }

            // 4. Restricciones de bordes de acantilado WE 1.27b (delta <= 2 niveles entre vecinos) — omitidas si No-Limits JNGP está activo
            if (needLayerTopologyPass && !opts.NoLimitsMode)
            {
                bool pullingUp = opts.CliffTool == TerrainCliffTool.IncreaseOne ||
                                 (opts.CliffTool == TerrainCliffTool.SameLevel && state.AnchorLayer >= 2);
                EnforceCliffConstraints(raw, w, h, headerLen, capMinX, capMaxX, capMinY, capMaxY, opts.CliffTileIndex, t.CliffTiles.Count, pullingUp);
                if (opts.CliffTool == TerrainCliffTool.Water)
                    PropagateShorelineWaterHeights(raw, w, h, headerLen, capMinX, capMaxX, capMinY, capMaxY, state.AnchorWaterRaw);
                CleanupOrphanRamps(raw, w, h, headerLen, capMinX, capMaxX, capMinY, capMaxY);
            }
            else if (applyCliffTool && opts.CliffTool == TerrainCliffTool.Water)
            {
                PropagateShorelineWaterHeights(raw, w, h, headerLen, capMinX, capMaxX, capMinY, capMaxY, state.AnchorWaterRaw);
            }

            // 5. Cálculo exacto de Rampas (0x10 únicamente en transiciones válidas de exactamente 1 capa)
            if (applyCliffTool && opts.CliffTool == TerrainCliffTool.Ramp)
            {
                ApplyExactRamps(raw, w, h, headerLen, minX, maxX, minY, maxY, fcx, fcy, radius, opts.Shape, opts.CliffTileIndex, t.CliffTiles.Count);
            }

            // 6. Detectar deltas exactos respecto al snapshot y sincronizar arrays en memoria + Patches para el visor 3D
            int dirtyMinX = int.MaxValue;
            int dirtyMaxX = int.MinValue;
            int dirtyMinY = int.MaxValue;
            int dirtyMaxY = int.MinValue;

            for (int sy = capMinY; sy <= capMaxY; sy++)
            {
                for (int sx = capMinX; sx <= capMaxX; sx++)
                {
                    int off = headerLen + (sy * w + sx) * 7;
                    int localOff = ((sy - capMinY) * capW + (sx - capMinX)) * 7;

                    bool cornerChanged = false;
                    for (int b = 0; b < 7; b++)
                    {
                        if (raw[off + b] != beforeBytes[localOff + b])
                        {
                            cornerChanged = true;
                            break;
                        }
                    }

                    if (!cornerChanged)
                        continue;

                    result.Modified = true;
                    dirtyMinX = Math.Min(dirtyMinX, sx);
                    dirtyMaxX = Math.Max(dirtyMaxX, sx);
                    dirtyMinY = Math.Min(dirtyMinY, sy);
                    dirtyMaxY = Math.Max(dirtyMaxY, sy);

                    byte oldFlags = (byte)(beforeBytes[localOff + 4] & 0xF0);
                    byte oldCliffLayer = beforeBytes[localOff + 6];
                    byte newFlags = (byte)(raw[off + 4] & 0xF0);
                    byte newCliffLayer = raw[off + 6];
                    ushort oldWaterRaw = BitConverter.ToUInt16(beforeBytes, localOff + 2);
                    ushort newWaterRaw = BitConverter.ToUInt16(raw, off + 2);

                    // Solo es necesario reconstruir geometría de acantilados/agua si cambió layer, cliffTex, ramp, water o nivel de agua
                    if ((oldCliffLayer != newCliffLayer) ||
                        ((oldFlags & 0x50) != (newFlags & 0x50)) ||
                        (oldWaterRaw != newWaterRaw && (newFlags & 0x40) != 0))
                    {
                        result.CliffsChanged = true;
                    }

                    result.Patches.Add(SyncCornerArraysFromRaw(t, raw, sx, sy, off));
                }
            }

            if (result.Modified)
            {
                result.MinX = dirtyMinX;
                result.MaxX = dirtyMaxX;
                result.MinY = dirtyMinY;
                result.MaxY = dirtyMaxY;
                project.HasTerrainEdits = true;
                if (project.RawMpqFiles != null)
                    project.RawMpqFiles["war3map.w3e"] = raw;
            }

            return result;
        }

        /// <summary>
        /// Decodes a single 7-byte corner entry in <paramref name="raw"/> into <see cref="W3TerrainData"/> arrays
        /// and returns its <see cref="TerrainCornerPatch"/> representation.
        /// </summary>
        public static TerrainCornerPatch SyncCornerArraysFromRaw(W3TerrainData t, byte[] raw, int sx, int sy, int off)
        {
            ushort gHeightRaw = BitConverter.ToUInt16(raw, off);
            ushort waterRaw = BitConverter.ToUInt16(raw, off + 2);
            byte flagsAndTex = raw[off + 4];
            byte variations = raw[off + 5];
            byte cliffAndLayer = raw[off + 6];

            int groundTex = flagsAndTex & 0x0F;
            byte flags = (byte)(flagsAndTex & 0xF0);
            int layer = cliffAndLayer & 0x0F;
            float realHeight = ((gHeightRaw - 8192f) / 4f) + ((layer - 2) * 128f);
            float parsedWaterHeight = (((waterRaw & 0x3FFF) - 8192f) / 4f) - 89.6f;
            bool hasWater = (flags & 0x40) != 0;
            float waterDepth = hasWater ? (parsedWaterHeight - realHeight) : -64f;

            if (t.TextureIndices != null && sx < t.TextureIndices.GetLength(0) && sy < t.TextureIndices.GetLength(1))
                t.TextureIndices[sx, sy] = (byte)groundTex;
            if (t.CliffLevels != null && sx < t.CliffLevels.GetLength(0) && sy < t.CliffLevels.GetLength(1))
                t.CliffLevels[sx, sy] = (byte)layer;
            if (t.WaterFlags != null && sx < t.WaterFlags.GetLength(0) && sy < t.WaterFlags.GetLength(1))
                t.WaterFlags[sx, sy] = hasWater && waterDepth > 0f;
            if (t.WaterDepths != null && sx < t.WaterDepths.GetLength(0) && sy < t.WaterDepths.GetLength(1))
                t.WaterDepths[sx, sy] = waterDepth;
            if (t.RampFlags != null && sx < t.RampFlags.GetLength(0) && sy < t.RampFlags.GetLength(1))
                t.RampFlags[sx, sy] = (flags & 0x10) != 0;
            t.BoundaryFlags ??= new bool[t.GridWidth, t.GridHeight];
            if (sx < t.BoundaryFlags.GetLength(0) && sy < t.BoundaryFlags.GetLength(1))
                t.BoundaryFlags[sx, sy] = (flags & 0x80) != 0 || (waterRaw & 0x4000) != 0;
            if (t.GroundHeights != null && sx < t.GroundHeights.GetLength(0) && sy < t.GroundHeights.GetLength(1))
                t.GroundHeights[sx, sy] = realHeight;

            return new TerrainCornerPatch
            {
                X = sx,
                Y = sy,
                GroundHeightRaw = gHeightRaw,
                WaterRaw = waterRaw,
                FlagsAndTex = flagsAndTex,
                Variations = variations,
                CliffAndLayer = cliffAndLayer
            };
        }

        /// <summary>
        /// Computes the exact header byte offset where the 7-byte terrain corners start inside war3map.w3e.
        /// </summary>
        public static int GetW3eCornerDataOffset(byte[] raw)
        {
            // Layout: "W3E!" (4) + version (4) + tileset (1) + customFlag (4) = 13 bytes before groundCount
            if (raw.Length < 37) return -1;
            int groundCount = BitConverter.ToInt32(raw, 13);
            if (groundCount < 0 || groundCount > 64) return -1;
            int off = 17 + groundCount * 4;
            if (off + 4 > raw.Length) return -1;
            int cliffCount = BitConverter.ToInt32(raw, off);
            if (cliffCount < 0 || cliffCount > 64) return -1;
            off += 4 + cliffCount * 4 + 16;
            return off;
        }

        /// <summary>
        /// Applies a sparse list of corner byte tuples to <paramref name="project"/>'s W3E buffer and returns a <see cref="TerrainDabResult"/>
        /// for incremental 3D patching (used by Undo/Redo).
        /// </summary>
        public static TerrainDabResult ApplyCornerBytePatches(
            MapProject project,
            IReadOnlyList<(int CornerIndex, byte[] Bytes7)> patches)
        {
            var result = new TerrainDabResult();
            var t = project.Terrain;
            var raw = t.RawW3eBytes;
            if (raw == null || patches.Count == 0)
                return result;

            int headerLen = GetW3eCornerDataOffset(raw);
            int w = t.GridWidth;
            int h = t.GridHeight;
            if (headerLen < 0 || w <= 1 || h <= 1)
                return result;

            int minX = int.MaxValue, maxX = int.MinValue;
            int minY = int.MaxValue, maxY = int.MinValue;

            foreach (var (cornerIdx, bytes7) in patches)
            {
                if (cornerIdx < 0 || cornerIdx >= w * h || bytes7.Length < 7)
                    continue;

                int off = headerLen + cornerIdx * 7;
                if (off + 7 > raw.Length)
                    continue;

                byte oldFlags = (byte)(raw[off + 4] & 0xF0);
                ushort oldWater = BitConverter.ToUInt16(raw, off + 2);
                byte oldCliff = raw[off + 6];

                Buffer.BlockCopy(bytes7, 0, raw, off, 7);

                byte newFlags = (byte)(bytes7[4] & 0xF0);
                ushort newWater = BitConverter.ToUInt16(bytes7, 2);
                byte newCliff = bytes7[6];

                if (oldCliff != newCliff ||
                    ((oldFlags & 0x50) != (newFlags & 0x50)) ||
                    (oldWater != newWater && (newFlags & 0x40) != 0))
                {
                    result.CliffsChanged = true;
                }

                int sy = cornerIdx / w;
                int sx = cornerIdx % w;
                minX = Math.Min(minX, sx);
                maxX = Math.Max(maxX, sx);
                minY = Math.Min(minY, sy);
                maxY = Math.Max(maxY, sy);

                result.Patches.Add(SyncCornerArraysFromRaw(t, raw, sx, sy, off));
                result.Modified = true;
            }

            if (result.Modified)
            {
                result.MinX = minX;
                result.MaxX = maxX;
                result.MinY = minY;
                result.MaxY = maxY;
                project.HasTerrainEdits = true;
                project.RawMpqFiles["war3map.w3e"] = raw;
            }

            return result;
        }

        public static TerrainCornerInspection? InspectCorner(MapProject? project, float worldX, float worldY)
        {
            var t = project?.Terrain;
            var raw = t?.RawW3eBytes;
            if (t == null || raw == null || t.GridWidth <= 1 || t.GridHeight <= 1)
                return null;

            int headerLen = GetW3eCornerDataOffset(raw);
            if (headerLen < 0 || raw.Length < headerLen + t.GridWidth * t.GridHeight * 7)
                return null;

            int cx = Math.Clamp((int)MathF.Round((worldX - t.OffsetX) / 128f), 0, t.GridWidth - 1);
            int cy = Math.Clamp((int)MathF.Round((worldY - t.OffsetY) / 128f), 0, t.GridHeight - 1);
            int off = headerLen + (cy * t.GridWidth + cx) * 7;

            byte flagsAndTex = raw[off + 4];
            byte cliffAndLayer = raw[off + 6];
            return new TerrainCornerInspection(
                cx,
                cy,
                flagsAndTex & 0x0F,
                (flagsAndTex & 0x20) != 0,
                (cliffAndLayer >> 4) & 0x0F,
                cliffAndLayer & 0x0F,
                GetCornerWorldZ(raw, off),
                (flagsAndTex & 0x40) != 0,
                (flagsAndTex & 0x10) != 0,
                (flagsAndTex & 0x80) != 0);
        }

        /// <summary>
        /// Carves a smooth linear slope corridor of width <see cref="TerrainBrushOptions.BrushSize"/>
        /// connecting world point A (<paramref name="x0"/>, <paramref name="y0"/>, <paramref name="z0"/>)
        /// to world point B (<paramref name="x1"/>, <paramref name="y1"/>, <paramref name="z1"/>).
        /// </summary>
        public static TerrainDabResult ApplySlopeBetweenPoints(
            MapProject project,
            float x0,
            float y0,
            float z0,
            float x1,
            float y1,
            float z1,
            TerrainBrushOptions opts)
        {
            var result = new TerrainDabResult();
            var t = project?.Terrain;
            var raw = t?.RawW3eBytes;
            if (t == null || raw == null || t.GridWidth <= 1 || t.GridHeight <= 1)
                return result;

            int w = t.GridWidth;
            int h = t.GridHeight;
            int headerLen = GetW3eCornerDataOffset(raw);
            if (headerLen < 0 || raw.Length < headerLen + w * h * 7)
                return result;

            float ax = (x0 - t.OffsetX) / 128f;
            float ay = (y0 - t.OffsetY) / 128f;
            float bx = (x1 - t.OffsetX) / 128f;
            float by = (y1 - t.OffsetY) / 128f;

            float abx = bx - ax;
            float aby = by - ay;
            float lenSq = abx * abx + aby * aby;
            float radius = GetBrushRadiusInCells(opts.BrushSize) + 0.5f;
            float blendStrength = Math.Clamp(opts.HeightStrength, 0.25f, 1.0f);

            int minX = Math.Max(0, (int)MathF.Floor(MathF.Min(ax, bx) - radius - 1f));
            int maxX = Math.Min(w - 1, (int)MathF.Ceiling(MathF.Max(ax, bx) + radius + 1f));
            int minY = Math.Max(0, (int)MathF.Floor(MathF.Min(ay, by) - radius - 1f));
            int maxY = Math.Min(h - 1, (int)MathF.Ceiling(MathF.Max(ay, by) + radius + 1f));

            int dirtyMinX = int.MaxValue, dirtyMaxX = int.MinValue;
            int dirtyMinY = int.MaxValue, dirtyMaxY = int.MinValue;

            for (int cy = minY; cy <= maxY; cy++)
            {
                for (int cx = minX; cx <= maxX; cx++)
                {
                    float uParam = lenSq > 1e-4f
                        ? Math.Clamp(((cx - ax) * abx + (cy - ay) * aby) / lenSq, 0f, 1f)
                        : 1f;
                    float projX = ax + abx * uParam;
                    float projY = ay + aby * uParam;
                    float dist = GetBrushDistance(cx - projX, cy - projY, opts.Shape);
                    if (dist > radius)
                        continue;

                    float edgeRatio = Math.Clamp(1f - (dist / Math.Max(radius, 0.5f)), 0f, 1f);
                    // Flat inner core (inner 55% gets 100% ramp height) + smooth cosine shoulder
                    float weight = edgeRatio >= 0.45f
                        ? 1.0f
                        : (0.5f - 0.5f * MathF.Cos(MathF.PI * (edgeRatio / 0.45f)));
                    weight *= blendStrength;

                    int off = headerLen + (cy * w + cx) * 7;
                    ushort oldRawH = BitConverter.ToUInt16(raw, off);
                    int layer = raw[off + 6] & 0x0F;
                    float currentZ = ((oldRawH - 8192f) / 4f) + ((layer - 2) * 128f);
                    float rampZ = z0 + (z1 - z0) * uParam;
                    float newZ = currentZ + (rampZ - currentZ) * weight;

                    float relZ = newZ - ((layer - 2) * 128f);
                    ushort newRawH = (ushort)Math.Clamp((int)MathF.Round(relZ * 4f + 8192f), 0, 16383);
                    if (newRawH == oldRawH)
                        continue;

                    raw[off] = (byte)(newRawH & 0xFF);
                    raw[off + 1] = (byte)((newRawH >> 8) & 0xFF);

                    result.Modified = true;
                    dirtyMinX = Math.Min(dirtyMinX, cx);
                    dirtyMaxX = Math.Max(dirtyMaxX, cx);
                    dirtyMinY = Math.Min(dirtyMinY, cy);
                    dirtyMaxY = Math.Max(dirtyMaxY, cy);
                    result.Patches.Add(SyncCornerArraysFromRaw(t, raw, cx, cy, off));
                }
            }

            if (result.Modified)
            {
                result.MinX = dirtyMinX;
                result.MaxX = dirtyMaxX;
                result.MinY = dirtyMinY;
                result.MaxY = dirtyMaxY;
                project!.HasTerrainEdits = true;
                project.RawMpqFiles["war3map.w3e"] = raw;
            }

            return result;
        }

        public static float GetBrushRadiusInCells(int brushSize)
        {
            return brushSize switch
            {
                <= 1 => 0.75f,
                2 => 1.55f,
                3 => 2.55f,
                <= 5 => 4.05f,
                _ => Math.Max(5.5f, brushSize * 0.8f)
            };
        }

        public static float GetBrushDistance(float dx, float dy, TerrainBrushShape shape)
        {
            return shape switch
            {
                TerrainBrushShape.Square => MathF.Max(MathF.Abs(dx), MathF.Abs(dy)),
                TerrainBrushShape.Diamond => MathF.Abs(dx) + MathF.Abs(dy),
                _ => MathF.Sqrt(dx * dx + dy * dy)
            };
        }

        private static ushort ComputeWaterRawForLayer(int surfaceLayer, ushort existingWaterRaw)
        {
            float waterHeightZ = ((surfaceLayer - 2) * 128f) - 25.6f;
            int newWaterRaw = (int)MathF.Round((waterHeightZ + 89.6f) * 4f + 8192f);
            ushort edgeFlag = (ushort)(existingWaterRaw & 0xC000);
            return (ushort)(Math.Clamp(newWaterRaw, 0, 16383) | edgeFlag);
        }

        private static ushort MergeWaterHeightPreservingEdge(ushort existingWaterRaw, ushort targetWaterRaw)
        {
            ushort edgeFlag = (ushort)(existingWaterRaw & 0xC000);
            return (ushort)((targetWaterRaw & 0x3FFF) | edgeFlag);
        }

        private static bool TryFindNearbyWaterPlane(
            byte[] raw, int w, int h, int headerLen, int cx, int cy,
            out ushort waterRaw, out int surfaceLayer)
        {
            for (int r = 0; r <= 1; r++)
            {
                for (int ny = Math.Max(0, cy - r); ny <= Math.Min(h - 1, cy + r); ny++)
                {
                    for (int nx = Math.Max(0, cx - r); nx <= Math.Min(w - 1, cx + r); nx++)
                    {
                        int nOff = headerLen + (ny * w + nx) * 7;
                        if ((raw[nOff + 4] & 0x40) != 0)
                        {
                            waterRaw = BitConverter.ToUInt16(raw, nOff + 2);
                            float waterZ = (((waterRaw & 0x3FFF) - 8192f) / 4f) - 89.6f;
                            surfaceLayer = Math.Clamp((int)MathF.Round((waterZ + 25.6f) / 128f) + 2, 1, 14);
                            return true;
                        }
                    }
                }
            }

            waterRaw = 8448;
            surfaceLayer = 2;
            return false;
        }

        private static bool TryFindWaterPlaneInBrush(
            byte[] raw, int w, int h, int headerLen,
            int minX, int maxX, int minY, int maxY,
            float fcx, float fcy, float radius, TerrainBrushShape shape,
            out ushort waterRaw, out int surfaceLayer)
        {
            for (int cy = minY; cy <= maxY; cy++)
            {
                for (int cx = minX; cx <= maxX; cx++)
                {
                    if (GetBrushDistance(cx - fcx, cy - fcy, shape) > radius + 1.0f)
                        continue;

                    int off = headerLen + (cy * w + cx) * 7;
                    if ((raw[off + 4] & 0x40) != 0)
                    {
                        waterRaw = BitConverter.ToUInt16(raw, off + 2);
                        float waterZ = (((waterRaw & 0x3FFF) - 8192f) / 4f) - 89.6f;
                        surfaceLayer = Math.Clamp((int)MathF.Round((waterZ + 25.6f) / 128f) + 2, 1, 14);
                        return true;
                    }
                }
            }

            waterRaw = 8448;
            surfaceLayer = 2;
            return false;
        }

        private static void EnforceCliffConstraints(
            byte[] raw, int w, int h, int headerLen,
            int minX, int maxX, int minY, int maxY,
            int requestedCliffTex, int cliffTileCount, bool pullingUp)
        {
            // World Editor solo dispone de modelos A/B/C (desnivel máx. 2 capas entre esquinas adyacentes).
            for (int pass = 0; pass < 3; pass++)
            {
                bool changed = false;
                for (int cy = minY; cy <= maxY; cy++)
                {
                    for (int cx = minX; cx <= maxX; cx++)
                    {
                        int off = headerLen + (cy * w + cx) * 7;
                        int curLayer = raw[off + 6] & 0x0F;

                        for (int dy = -1; dy <= 1; dy++)
                        {
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                if (dx == 0 && dy == 0) continue;
                                int nx = cx + dx;
                                int ny = cy + dy;
                                if (nx < 0 || nx >= w || ny < 0 || ny >= h) continue;

                                int nOff = headerLen + (ny * w + nx) * 7;
                                int nLayer = raw[nOff + 6] & 0x0F;

                                if (curLayer - nLayer > 2)
                                {
                                    int adjusted = pullingUp ? Math.Clamp(curLayer - 2, 0, 14) : nLayer;
                                    if (!pullingUp)
                                    {
                                        raw[off + 6] = (byte)((raw[off + 6] & 0xF0) | Math.Clamp(nLayer + 2, 0, 14));
                                        curLayer = raw[off + 6] & 0x0F;
                                    }
                                    else if (adjusted != nLayer)
                                    {
                                        int cTex = (requestedCliffTex >= 0 && requestedCliffTex < cliffTileCount)
                                            ? requestedCliffTex
                                            : ((raw[nOff + 6] >> 4) & 0x0F);
                                        raw[nOff + 6] = (byte)(((cTex & 0x0F) << 4) | (adjusted & 0x0F));
                                        raw[nOff + 4] &= unchecked((byte)~0x10);
                                        float nRealZ = GetCornerWorldZ(raw, nOff);
                                        ushort nWaterRaw = BitConverter.ToUInt16(raw, nOff + 2);
                                        float nWaterZ = (((nWaterRaw & 0x3FFF) - 8192f) / 4f) - 89.6f;
                                        if ((raw[nOff + 4] & 0x40) != 0 && nRealZ >= nWaterZ)
                                            raw[nOff + 4] &= unchecked((byte)~0x40);
                                    }
                                    changed = true;
                                }
                                else if (nLayer - curLayer > 2 && !pullingUp)
                                {
                                    int adjusted = Math.Clamp(curLayer + 2, 0, 14);
                                    if (adjusted != nLayer)
                                    {
                                        int cTex = (requestedCliffTex >= 0 && requestedCliffTex < cliffTileCount)
                                            ? requestedCliffTex
                                            : ((raw[nOff + 6] >> 4) & 0x0F);
                                        raw[nOff + 6] = (byte)(((cTex & 0x0F) << 4) | (adjusted & 0x0F));
                                        raw[nOff + 4] &= unchecked((byte)~0x10);
                                        changed = true;
                                    }
                                }
                            }
                        }
                    }
                }
                if (!changed) break;
            }
        }

        private static void CleanupOrphanRamps(
            byte[] raw, int w, int h, int headerLen,
            int minX, int maxX, int minY, int maxY)
        {
            for (int cy = minY; cy <= maxY; cy++)
            {
                for (int cx = minX; cx <= maxX; cx++)
                {
                    int off = headerLen + (cy * w + cx) * 7;
                    if ((raw[off + 4] & 0x10) == 0)
                        continue;

                    if (!HasAdjacentSingleLayerStep(raw, w, h, headerLen, cx, cy))
                        raw[off + 4] &= unchecked((byte)~0x10);
                }
            }
        }

        private static void ApplyExactRamps(
            byte[] raw, int w, int h, int headerLen,
            int minX, int maxX, int minY, int maxY,
            float fcx, float fcy, float radius, TerrainBrushShape shape,
            int requestedCliffTex, int cliffTileCount)
        {
            var rampBridgeTargets = new List<(int x, int y)>();

            for (int cy = minY; cy <= maxY; cy++)
            {
                for (int cx = minX; cx <= maxX; cx++)
                {
                    if (GetBrushDistance(cx - fcx, cy - fcy, shape) > radius)
                        continue;

                    if (!HasAdjacentSingleLayerStep(raw, w, h, headerLen, cx, cy))
                        continue;

                    rampBridgeTargets.Add((cx, cy));

                    int off = headerLen + (cy * w + cx) * 7;
                    int curLayer = raw[off + 6] & 0x0F;

                    // Completar el puente de rampa en ambos lados del escalón de 1 capa
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            int nx = cx + dx;
                            int ny = cy + dy;
                            if (nx < 0 || nx >= w || ny < 0 || ny >= h) continue;
                            if (GetBrushDistance(nx - fcx, ny - fcy, shape) > radius + 0.85f) continue;

                            int nOff = headerLen + (ny * w + nx) * 7;
                            int nLayer = raw[nOff + 6] & 0x0F;
                            if (Math.Abs(curLayer - nLayer) == 1)
                                rampBridgeTargets.Add((nx, ny));
                        }
                    }
                }
            }

            foreach (var (rx, ry) in rampBridgeTargets)
            {
                int rOff = headerLen + (ry * w + rx) * 7;
                raw[rOff + 4] |= 0x10;
                if (requestedCliffTex >= 0 && requestedCliffTex < cliffTileCount)
                {
                    int layer = raw[rOff + 6] & 0x0F;
                    raw[rOff + 6] = (byte)(((requestedCliffTex & 0x0F) << 4) | layer);
                }
            }
        }

        /// <summary>
        /// World Editor 1.27b rule: dry shoreline corners adjacent to a water corner (0x40) inherit the
        /// neighboring water plane's waterRaw (without setting 0x40) so water quads remain completely flat
        /// instead of sloping downward into dry cliffs.
        /// </summary>
        private static void PropagateShorelineWaterHeights(
            byte[] raw, int w, int h, int headerLen,
            int minX, int maxX, int minY, int maxY,
            ushort waterPlaneRaw)
        {
            for (int cy = minY; cy <= maxY; cy++)
            {
                for (int cx = minX; cx <= maxX; cx++)
                {
                    int off = headerLen + (cy * w + cx) * 7;
                    if ((raw[off + 4] & 0x40) != 0)
                        continue;

                    bool touchesWater = false;
                    for (int dy = -1; dy <= 1 && !touchesWater; dy++)
                    {
                        int ny = cy + dy;
                        if (ny < 0 || ny >= h) continue;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            int nx = cx + dx;
                            if (nx < 0 || nx >= w) continue;
                            if ((raw[headerLen + (ny * w + nx) * 7 + 4] & 0x40) != 0)
                            {
                                touchesWater = true;
                                break;
                            }
                        }
                    }

                    if (touchesWater)
                    {
                        ushort curWater = BitConverter.ToUInt16(raw, off + 2);
                        ushort leveled = MergeWaterHeightPreservingEdge(curWater, waterPlaneRaw);
                        raw[off + 2] = (byte)(leveled & 0xFF);
                        raw[off + 3] = (byte)((leveled >> 8) & 0xFF);
                    }
                }
            }
        }

        private static bool HasAdjacentSingleLayerStep(byte[] raw, int w, int h, int headerLen, int cx, int cy)
        {
            int off = headerLen + (cy * w + cx) * 7;
            int curLayer = raw[off + 6] & 0x0F;

            // WE 1.27b: deep-water submerged corners cannot carry a ramp flag
            if ((raw[off + 4] & 0x40) != 0)
            {
                ushort waterRaw = BitConverter.ToUInt16(raw, off + 2);
                float waterZ = (((waterRaw & 0x3FFF) - 8192f) / 4f) - 89.6f;
                float groundZ = GetCornerWorldZ(raw, off);
                if (waterZ - groundZ > 115f)
                    return false;
            }

            bool hasOrthogonalStepOne = false;

            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    int nx = cx + dx;
                    int ny = cy + dy;
                    if (nx < 0 || nx >= w || ny < 0 || ny >= h) continue;

                    int nLayer = raw[headerLen + (ny * w + nx) * 7 + 6] & 0x0F;
                    int delta = Math.Abs(curLayer - nLayer);
                    // WE 1.27b strictly forbids ramps on 2+ level cliffs (only 1-level cliff transitions can ramp)
                    if (delta >= 2)
                        return false;
                    if (delta == 1 && (dx == 0 || dy == 0))
                        hasOrthogonalStepOne = true;
                }
            }

            return hasOrthogonalStepOne;
        }

        private static float GetCornerWorldZ(byte[] raw, int off)
        {
            ushort gHeightRaw = BitConverter.ToUInt16(raw, off);
            int layer = raw[off + 6] & 0x0F;
            return ((gHeightRaw - 8192) / 4f) + ((layer - 2) * 128f);
        }

        public static string GetTilesetDisplayName(string tileCode)
        {
            return tileCode switch
            {
                "Ldrt" => LocalizationService.L("Tierra", "Dirt"),
                "Ldro" => LocalizationService.L("Tierra Áspera", "Rough Dirt"),
                "Ldrg" => LocalizationService.L("Tierra con Hierba", "Grassy Dirt"),
                "Lrok" => LocalizationService.L("Roca", "Rock"),
                "Lgrs" => LocalizationService.L("Césped", "Grass"),
                "Lgrd" => LocalizationService.L("Césped Oscuro", "Dark Grass"),
                "Adrt" => LocalizationService.L("Tierra de Vallefresno", "Ashenvale Dirt"),
                "Adrd" => LocalizationService.L("Tierra Áspera de Vallefresno", "Ashenvale Rough Dirt"),
                "Agrs" => LocalizationService.L("Césped de Vallefresno", "Ashenvale Grass"),
                "Alvd" => LocalizationService.L("Hojas", "Leaves"),
                "Bdrt" => LocalizationService.L("Tierra de Los Baldíos", "Barrens Dirt"),
                "Bdsr" => LocalizationService.L("Desierto", "Desert"),
                "Bgrs" => LocalizationService.L("Césped de Los Baldíos", "Barrens Grass"),
                "Fdrt" => LocalizationService.L("Tierra de Frondavil", "Felwood Dirt"),
                "Fgrs" => LocalizationService.L("Césped de Frondavil", "Felwood Grass"),
                "Ndrt" => LocalizationService.L("Tierra de Rasganorte", "Northrend Dirt"),
                "Nsnw" => LocalizationService.L("Nieve", "Snow"),
                "Ngrs" => LocalizationService.L("Césped de Rasganorte", "Northrend Grass"),
                "Vdrt" => LocalizationService.L("Tierra de Aldea", "Village Dirt"),
                "Vgrs" => LocalizationService.L("Césped de Aldea", "Village Grass"),
                "Vcbb" => LocalizationService.L("Camino Empedrado", "Cobble Path"),
                "Ydrt" => LocalizationService.L("Tierra de Ciudad", "City Dirt"),
                "Ysqd" => LocalizationService.L("Baldosas Cuadradas", "Square Tiles"),
                "Ygsb" => LocalizationService.L("Mármol Negro", "Black Marble"),
                "Idrt" => LocalizationService.L("Tierra de Corona de Hielo", "Icecrown Dirt"),
                "Isnw" => LocalizationService.L("Nieve de Corona de Hielo", "Icecrown Snow"),
                "Iice" => LocalizationService.L("Hielo Oscuro", "Dark Ice"),
                _ => tileCode
            };
        }

        public static string GetTilesetSwatchHex(string tileCode)
        {
            if (string.IsNullOrEmpty(tileCode))
                return "#6B7B4A";
            char k = tileCode[0];
            string lower = tileCode.ToLowerInvariant();
            if (lower.Contains("snw") || lower.Contains("ice")) return "#DCEAF4";
            if (lower.Contains("grs") || lower.Contains("grd") || lower.Contains("vin")) return "#4C7D36";
            if (lower.Contains("rok") || lower.Contains("st") || lower.Contains("sq") || lower.Contains("cb") || lower.Contains("mb")) return "#7B7D82";
            if (lower.Contains("snd") || lower.Contains("dsr")) return "#C7AA6E";
            if (lower.Contains("lav") || lower.Contains("flm")) return "#A63A1F";
            return k switch
            {
                'N' or 'I' => "#94A8B3",
                'B' => "#9E7D54",
                'F' or 'O' => "#5D6E48",
                'D' => "#4A4954",
                _ => "#7D5E3C"
            };
        }
    }
}
