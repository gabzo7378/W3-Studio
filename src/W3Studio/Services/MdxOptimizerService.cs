using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace W3Studio.Services;

/// <summary>
/// Binary-safe Warcraft III MDX (v800) model optimizer:
/// 1. Extracts texture paths from TEXS chunks so texture optimization distinguishes 3D model skins from 2D UI icons.
/// 2. Zeroes uninitialized exporter garbage bytes after the first '\0' inside fixed-length MDX string fields (100% lossless, improves MPQ/ZLib ratio).
/// 3. Prunes redundant interior static animation keyframes (A == B == C on linear/dont-interp tracks, preserving all sequence boundaries).
/// </summary>
public static class MdxOptimizerService
{
    private const uint TagMdlx = 0x584C444D; // "MDLX"
    private const uint TagModl = 0x4C444F4D; // "MODL"
    private const uint TagSeqs = 0x53514553; // "SEQS"
    private const uint TagTexs = 0x53584554; // "TEXS"
    private const uint TagBone = 0x454E4F42; // "BONE"
    private const uint TagHelp = 0x504C4548; // "HELP"
    private const uint TagAtch = 0x48435441; // "ATCH"
    private const uint TagLite = 0x4554494C; // "LITE"
    private const uint TagPrem = 0x4D455250; // "PREM"
    private const uint TagPre2 = 0x32455250; // "PRE2"
    private const uint TagRibb = 0x42424952; // "RIBB"
    private const uint TagEvts = 0x53545645; // "EVTS"
    private const uint TagClid = 0x44494C43; // "CLID"
    private const uint TagCams = 0x534D4143; // "CAMS"
    private const uint TagGeoa = 0x414F4547; // "GEOA"

    private const uint TagKgtr = 0x5254474B; // "KGTR" (3 floats)
    private const uint TagKgrt = 0x5452474B; // "KGRT" (4 floats)
    private const uint TagKgsc = 0x4353474B; // "KGSC" (3 floats)
    private const uint TagKgao = 0x4F41474B; // "KGAO" (1 float)

    public static HashSet<string> ExtractReferencedTextures(byte[] mdx)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (mdx.Length < 12 || ReadU32(mdx, 0) != TagMdlx)
            return result;

        int pos = 4;
        while (pos + 8 <= mdx.Length)
        {
            uint tag = ReadU32(mdx, pos);
            uint size = ReadU32(mdx, pos + 4);
            pos += 8;
            if (size > (uint)(mdx.Length - pos))
                break;

            if (tag == TagTexs)
            {
                const int recSize = 268; // 4 replaceableId + 260 filename + 4 flags
                int end = pos + (int)size;
                for (int r = pos; r + recSize <= end; r += recSize)
                {
                    int nameStart = r + 4;
                    int nameLen = 0;
                    while (nameLen < 260 && mdx[nameStart + nameLen] != 0)
                        nameLen++;
                    if (nameLen > 0)
                    {
                        var texPath = Encoding.ASCII.GetString(mdx, nameStart, nameLen).Trim().Replace('/', '\\');
                        if (!string.IsNullOrEmpty(texPath))
                            result.Add(texPath);
                    }
                }
            }

            pos += (int)size;
        }

        return result;
    }

    public static bool CleanStringGarbage(byte[] mdx, out int bytesZeroed)
    {
        bytesZeroed = 0;
        if (mdx.Length < 12 || ReadU32(mdx, 0) != TagMdlx)
            return false;

        int pos = 4;
        while (pos + 8 <= mdx.Length)
        {
            uint tag = ReadU32(mdx, pos);
            uint size = ReadU32(mdx, pos + 4);
            pos += 8;
            if (size > (uint)(mdx.Length - pos))
                break;

            int end = pos + (int)size;
            switch (tag)
            {
                case TagModl:
                    // Name[80] + AnimationFileName[260]
                    if (size >= 340)
                    {
                        bytesZeroed += ZeroAfterNull(mdx, pos, 80);
                        bytesZeroed += ZeroAfterNull(mdx, pos + 80, 260);
                    }
                    break;

                case TagSeqs:
                    // Each sequence record is 132 bytes, starts with Name[80]
                    for (int r = pos; r + 132 <= end; r += 132)
                        bytesZeroed += ZeroAfterNull(mdx, r, 80);
                    break;

                case TagTexs:
                    // Each texture record is 268 bytes: replaceableId(4) + FileName[260] + flags(4)
                    for (int r = pos; r + 268 <= end; r += 268)
                        bytesZeroed += ZeroAfterNull(mdx, r + 4, 260);
                    break;

                case TagCams:
                    // Each camera starts with inclusiveSize(4) + Name[80]
                    for (int r = pos; r + 84 <= end;)
                    {
                        uint inc = ReadU32(mdx, r);
                        if (inc < 84 || r + inc > end) break;
                        bytesZeroed += ZeroAfterNull(mdx, r + 4, 80);
                        r += (int)inc;
                    }
                    break;

                case TagBone:
                    // Each bone is Node(inclusiveSize) + geosetId(4) + geosetAnimationId(4)
                    for (int r = pos; r + 96 <= end;)
                    {
                        uint nodeInc = ReadU32(mdx, r);
                        if (nodeInc < 96 || r + nodeInc + 8 > end) break;
                        bytesZeroed += ZeroAfterNull(mdx, r + 4, 80);
                        r += (int)nodeInc + 8;
                    }
                    break;

                case TagHelp:
                    // Each helper is just Node(inclusiveSize)
                    for (int r = pos; r + 96 <= end;)
                    {
                        uint nodeInc = ReadU32(mdx, r);
                        if (nodeInc < 96 || r + nodeInc > end) break;
                        bytesZeroed += ZeroAfterNull(mdx, r + 4, 80);
                        r += (int)nodeInc;
                    }
                    break;

                case TagAtch:
                    // inclusiveSize(4) + Node(nodeInc) + Path[260] + reserved(4) + attachmentId(4)
                    for (int r = pos; r + 100 <= end;)
                    {
                        uint inc = ReadU32(mdx, r);
                        if (inc < 100 || r + inc > end) break;
                        uint nodeInc = ReadU32(mdx, r + 4);
                        if (nodeInc >= 96 && 4 + nodeInc <= inc)
                        {
                            bytesZeroed += ZeroAfterNull(mdx, r + 8, 80);
                            if (4 + nodeInc + 260 <= inc)
                                bytesZeroed += ZeroAfterNull(mdx, r + 4 + (int)nodeInc, 260);
                        }
                        r += (int)inc;
                    }
                    break;

                case TagLite:
                case TagPrem:
                case TagPre2:
                case TagRibb:
                    // inclusiveSize(4) + Node(nodeInc) ...
                    for (int r = pos; r + 100 <= end;)
                    {
                        uint inc = ReadU32(mdx, r);
                        if (inc < 100 || r + inc > end) break;
                        uint nodeInc = ReadU32(mdx, r + 4);
                        if (nodeInc >= 96 && 4 + nodeInc <= inc)
                            bytesZeroed += ZeroAfterNull(mdx, r + 8, 80);
                        r += (int)inc;
                    }
                    break;

                case TagEvts:
                case TagClid:
                    // Node(nodeInc) + trailing payload — only clean first record safely if exact walk isn't trivial
                    // For EVTS: Node(nodeInc) + 'KEVT' + count(4) + globalSeqId(4) + times[count*4]
                    if (tag == TagEvts)
                    {
                        for (int r = pos; r + 96 <= end;)
                        {
                            uint nodeInc = ReadU32(mdx, r);
                            if (nodeInc < 96 || r + nodeInc > end) break;
                            bytesZeroed += ZeroAfterNull(mdx, r + 4, 80);
                            int p = r + (int)nodeInc;
                            if (p + 12 <= end && ReadU32(mdx, p) == 0x5456454B) // "KEVT"
                            {
                                uint cnt = ReadU32(mdx, p + 4);
                                long next = (long)p + 12 + (long)cnt * 4;
                                if (next > end) break;
                                r = (int)next;
                            }
                            else break;
                        }
                    }
                    break;
            }

            pos = end;
        }

        return bytesZeroed > 0;
    }

    public static byte[]? ReduceRedundantKeyframes(byte[] mdx, out int keysBefore, out int keysAfter)
    {
        keysBefore = 0;
        keysAfter = 0;
        if (mdx.Length < 12 || ReadU32(mdx, 0) != TagMdlx)
            return null;

        // First collect sequence start/end times so we NEVER drop boundary keyframes
        var boundaryFrames = new HashSet<int>();
        int scanPos = 4;
        while (scanPos + 8 <= mdx.Length)
        {
            uint tag = ReadU32(mdx, scanPos);
            uint size = ReadU32(mdx, scanPos + 4);
            scanPos += 8;
            if (size > (uint)(mdx.Length - scanPos))
                return null;
            if (tag == TagSeqs)
            {
                int end = scanPos + (int)size;
                for (int r = scanPos; r + 132 <= end; r += 132)
                {
                    boundaryFrames.Add(BitConverter.ToInt32(mdx, r + 80)); // intervalStart
                    boundaryFrames.Add(BitConverter.ToInt32(mdx, r + 84)); // intervalEnd
                }
            }
            scanPos += (int)size;
        }

        using var outMs = new MemoryStream(mdx.Length);
        using var bw = new BinaryWriter(outMs);
        bw.Write(TagMdlx);

        bool anyChunkChanged = false;
        int pos = 4;
        while (pos + 8 <= mdx.Length)
        {
            uint tag = ReadU32(mdx, pos);
            uint size = ReadU32(mdx, pos + 4);
            pos += 8;
            if (size > (uint)(mdx.Length - pos))
                return null;

            byte[]? newPayload = null;
            if (tag == TagBone || tag == TagHelp)
            {
                newPayload = ReduceBoneOrHelperChunk(mdx, pos, (int)size, isBone: tag == TagBone, boundaryFrames, ref keysBefore, ref keysAfter);
            }
            else if (tag == TagGeoa)
            {
                newPayload = ReduceGeoaChunk(mdx, pos, (int)size, boundaryFrames, ref keysBefore, ref keysAfter);
            }

            bw.Write(tag);
            if (newPayload != null)
            {
                bw.Write((uint)newPayload.Length);
                bw.Write(newPayload);
                anyChunkChanged = true;
            }
            else
            {
                bw.Write(size);
                bw.Write(mdx, pos, (int)size);
            }

            pos += (int)size;
        }

        if (!anyChunkChanged)
            return null;

        var res = outMs.ToArray();
        return res.Length < mdx.Length ? res : null;
    }

    private static byte[]? ReduceBoneOrHelperChunk(
        byte[] mdx,
        int start,
        int length,
        bool isBone,
        HashSet<int> boundaryFrames,
        ref int keysBefore,
        ref int keysAfter)
    {
        int end = start + length;
        int trailerBytes = isBone ? 8 : 0;
        using var ms = new MemoryStream(length);
        using var bw = new BinaryWriter(ms);
        bool changed = false;

        int r = start;
        while (r < end)
        {
            if (r + 96 + trailerBytes > end)
                return null;
            uint nodeInc = ReadU32(mdx, r);
            if (nodeInc < 96 || r + nodeInc + trailerBytes > end)
                return null;

            var reducedNode = ReduceNodeTracks(mdx, r, (int)nodeInc, boundaryFrames, ref keysBefore, ref keysAfter, out bool nodeChanged);
            if (reducedNode == null)
                return null;

            if (nodeChanged)
                changed = true;

            bw.Write(reducedNode);
            if (trailerBytes > 0)
                bw.Write(mdx, r + (int)nodeInc, trailerBytes);

            r += (int)nodeInc + trailerBytes;
        }

        return changed ? ms.ToArray() : null;
    }

    private static byte[]? ReduceNodeTracks(
        byte[] mdx,
        int nodeStart,
        int nodeLen,
        HashSet<int> boundaryFrames,
        ref int keysBefore,
        ref int keysAfter,
        out bool changed)
    {
        changed = false;
        const int fixedHeader = 96; // inclusiveSize(4) + name(80) + objectId(4) + parentId(4) + flags(4)
        if (nodeLen < fixedHeader)
            return null;
        if (nodeLen == fixedHeader)
        {
            var copy = new byte[nodeLen];
            Buffer.BlockCopy(mdx, nodeStart, copy, 0, nodeLen);
            return copy;
        }

        using var ms = new MemoryStream(nodeLen);
        using var bw = new BinaryWriter(ms);
        bw.Write((uint)0); // placeholder for inclusiveSize
        bw.Write(mdx, nodeStart + 4, fixedHeader - 4);

        int p = nodeStart + fixedHeader;
        int end = nodeStart + nodeLen;
        while (p < end)
        {
            if (p + 16 > end)
                return null;

            uint trackTag = ReadU32(mdx, p);
            int compCount = trackTag switch
            {
                TagKgtr => 3,
                TagKgrt => 4,
                TagKgsc => 3,
                _ => -1
            };
            if (compCount < 0)
                return null;

            if (!TryReduceTrack(mdx, p, end, trackTag, compCount, boundaryFrames, bw, out int consumed, ref keysBefore, ref keysAfter, out bool trackChanged))
                return null;

            if (trackChanged)
                changed = true;
            p += consumed;
        }

        var result = ms.ToArray();
        WriteU32(result, 0, (uint)result.Length);
        return result;
    }

    private static byte[]? ReduceGeoaChunk(
        byte[] mdx,
        int start,
        int length,
        HashSet<int> boundaryFrames,
        ref int keysBefore,
        ref int keysAfter)
    {
        int end = start + length;
        using var ms = new MemoryStream(length);
        using var bw = new BinaryWriter(ms);
        bool changed = false;

        int r = start;
        while (r < end)
        {
            if (r + 28 > end)
                return null;
            uint inc = ReadU32(mdx, r);
            if (inc < 28 || r + inc > end)
                return null;

            int recEnd = r + (int)inc;
            // GEOA fixed header: inclusiveSize(4) + alpha(4) + flags(4) + color(12) + geosetId(4) = 28 bytes
            if (inc == 28)
            {
                bw.Write(mdx, r, 28);
                r = recEnd;
                continue;
            }

            using var recMs = new MemoryStream((int)inc);
            using var recBw = new BinaryWriter(recMs);
            recBw.Write((uint)0);
            recBw.Write(mdx, r + 4, 24);

            int p = r + 28;
            bool recChanged = false;
            bool ok = true;
            while (p < recEnd)
            {
                if (p + 16 > recEnd) { ok = false; break; }
                uint trackTag = ReadU32(mdx, p);
                if (trackTag == TagKgao)
                {
                    if (!TryReduceTrack(mdx, p, recEnd, trackTag, 1, boundaryFrames, recBw, out int consumed, ref keysBefore, ref keysAfter, out bool tc))
                    {
                        ok = false;
                        break;
                    }
                    if (tc) recChanged = true;
                    p += consumed;
                }
                else
                {
                    // Copy remaining unknown track (e.g. KGAC) verbatim
                    recBw.Write(mdx, p, recEnd - p);
                    p = recEnd;
                }
            }

            if (ok && recChanged)
            {
                var recBytes = recMs.ToArray();
                WriteU32(recBytes, 0, (uint)recBytes.Length);
                bw.Write(recBytes);
                changed = true;
            }
            else
            {
                bw.Write(mdx, r, (int)inc);
            }

            r = recEnd;
        }

        return changed ? ms.ToArray() : null;
    }

    private static bool TryReduceTrack(
        byte[] mdx,
        int pos,
        int limit,
        uint tag,
        int floatCount,
        HashSet<int> boundaryFrames,
        BinaryWriter bw,
        out int consumed,
        ref int keysBefore,
        ref int keysAfter,
        out bool changed)
    {
        consumed = 0;
        changed = false;
        if (pos + 16 > limit)
            return false;

        int count = BitConverter.ToInt32(mdx, pos + 4);
        int interpType = BitConverter.ToInt32(mdx, pos + 8);
        int globalSeqId = BitConverter.ToInt32(mdx, pos + 12);

        if (count < 0 || interpType < 0 || interpType > 3)
            return false;

        int floatsPerKey = interpType >= 2 ? floatCount * 3 : floatCount; // Hermite/Bezier have inTan + outTan
        int keyStride = 4 + floatsPerKey * 4;
        long payloadBytes = (long)count * keyStride;
        if (pos + 16 + payloadBytes > limit)
            return false;

        consumed = 16 + (int)payloadBytes;
        keysBefore += count;

        // Only collapse redundant interior keys for DontInterp (0) or Linear (1) with >= 3 keys
        if (interpType > 1 || count < 3)
        {
            keysAfter += count;
            bw.Write(mdx, pos, consumed);
            return true;
        }

        var keptIndices = new List<int>(count) { 0 };
        int dataStart = pos + 16;

        for (int i = 1; i < count - 1; i++)
        {
            int curOff = dataStart + i * keyStride;
            int curTime = BitConverter.ToInt32(mdx, curOff);

            if (globalSeqId < 0 && boundaryFrames.Contains(curTime))
            {
                keptIndices.Add(i);
                continue;
            }

            int prevOff = dataStart + keptIndices[^1] * keyStride;
            int nextOff = dataStart + (i + 1) * keyStride;

            bool sameAsPrev = ValuesAlmostEqual(mdx, prevOff + 4, curOff + 4, floatCount);
            bool sameAsNext = ValuesAlmostEqual(mdx, curOff + 4, nextOff + 4, floatCount);

            if (sameAsPrev && sameAsNext)
            {
                changed = true;
                continue;
            }

            keptIndices.Add(i);
        }

        keptIndices.Add(count - 1);
        keysAfter += keptIndices.Count;

        if (!changed)
        {
            bw.Write(mdx, pos, consumed);
            return true;
        }

        bw.Write(tag);
        bw.Write(keptIndices.Count);
        bw.Write(interpType);
        bw.Write(globalSeqId);
        foreach (int ki in keptIndices)
        {
            bw.Write(mdx, dataStart + ki * keyStride, keyStride);
        }
        return true;
    }

    private static bool ValuesAlmostEqual(byte[] buf, int offA, int offB, int floatCount)
    {
        for (int i = 0; i < floatCount; i++)
        {
            float a = BitConverter.ToSingle(buf, offA + i * 4);
            float b = BitConverter.ToSingle(buf, offB + i * 4);
            if (MathF.Abs(a - b) > 1e-5f)
                return false;
        }
        return true;
    }

    private static int ZeroAfterNull(byte[] buf, int offset, int maxLen)
    {
        int nul = -1;
        int end = Math.Min(buf.Length, offset + maxLen);
        for (int i = offset; i < end; i++)
        {
            if (buf[i] == 0)
            {
                nul = i;
                break;
            }
        }
        if (nul < 0)
            return 0;

        int zeroed = 0;
        for (int i = nul + 1; i < end; i++)
        {
            if (buf[i] != 0)
            {
                buf[i] = 0;
                zeroed++;
            }
        }
        return zeroed;
    }

    private static uint ReadU32(byte[] b, int off) => BitConverter.ToUInt32(b, off);

    private static void WriteU32(byte[] b, int off, uint val)
    {
        b[off] = (byte)(val & 0xFF);
        b[off + 1] = (byte)((val >> 8) & 0xFF);
        b[off + 2] = (byte)((val >> 16) & 0xFF);
        b[off + 3] = (byte)((val >> 24) & 0xFF);
    }
}
