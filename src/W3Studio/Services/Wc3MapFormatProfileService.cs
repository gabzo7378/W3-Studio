using System;
using System.Collections.Generic;
using System.Linq;
using War3Net.Build.Info;
using W3Studio.Models;

namespace W3Studio.Services;

public sealed record Wc3MapFormatProfile(
    int W3iVersion,
    int W3eVersion,
    int MaxObjectDataVersion,
    string ScriptLanguage,
    bool IsMeleeMap,
    bool HasBareCrLineEndings,
    bool HasUtf8BomScript,
    bool HasRocW3uWithoutW3t,
    bool IsReforgedEra,
    IReadOnlyList<string> CompatibilityNotes);

/// <summary>
/// Block O6: Single-pass Warcraft III map format &amp; compatibility inspector
/// (adapted from OpenWar3 docs/map-compatibility.md &amp; docs/wc3-data-formats.md, MIT).
/// Diagnoses RoC .w3m quirks, bare-CR protector scripts, UTF-8 BOM, Melee flag (0x0004),
/// and Reforged-era v31/v33 w3i, v12 w3e, v3 object tables, or war3map.lua scripts.
/// </summary>
public static class Wc3MapFormatProfileService
{
    public static Wc3MapFormatProfile AnalyzeProject(MapProject project)
    {
        var notes = new List<string>();

        int w3iVersion = project.MapInfo != null ? (int)project.MapInfo.FormatVersion : ReadLeInt32(project.RawMpqFiles, "war3map.w3i", 0);
        int w3eVersion = ReadW3eVersion(project);
        int maxObjVersion = 0;

        foreach (string objFile in new[] { "war3map.w3u", "war3map.w3t", "war3map.w3a", "war3map.w3b", "war3map.w3d", "war3map.w3h", "war3map.w3q" })
        {
            int v = ReadLeInt32(project.RawMpqFiles, objFile, 0);
            if (v > maxObjVersion)
                maxObjVersion = v;
        }

        bool hasLua = HasRawFile(project.RawMpqFiles, "war3map.lua") || HasRawFile(project.RawMpqFiles, @"scripts\war3map.lua");
        string scriptLang = hasLua ? "Lua" : "JASS";

        // Authoritative Melee bit (0x0004 in war3map.w3i MapFlags — verified by OpenWar3 across all 161 stock maps)
        bool isMelee = project.MapInfo != null && project.MapInfo.MapFlags.HasFlag(MapFlags.MeleeMap);

        string script = project.RawMapScript ?? string.Empty;
        bool hasBom = script.Length > 0 && script[0] == '\uFEFF';
        bool hasBareCr = false;
        for (int i = 0; i < script.Length; i++)
        {
            if (script[i] == '\r' && (i + 1 >= script.Length || script[i + 1] != '\n'))
            {
                hasBareCr = true;
                break;
            }
        }

        int w3uVer = ReadLeInt32(project.RawMpqFiles, "war3map.w3u", 0);
        bool hasW3t = HasRawFile(project.RawMpqFiles, "war3map.w3t");
        bool hasRocW3u = w3uVer == 1 && !hasW3t;

        bool isReforgedEra = w3iVersion >= 31 || w3eVersion >= 12 || maxObjVersion >= 3 || hasLua;

        if (hasLua)
            notes.Add("Script en Lua (war3map.lua): incompatible con Warcraft III 1.27b (solo Reforged 1.31+).");
        if (w3iVersion >= 31)
            notes.Add($"war3map.w3i v{w3iVersion} (Reforged 1.31+): clásico 1.27b usa v25 (TFT) o v18 (RoC).");
        if (w3eVersion >= 12)
            notes.Add($"war3map.w3e v{w3eVersion} (Reforged 2.0+): clásico 1.27b usa v11.");
        if (maxObjVersion >= 3)
            notes.Add($"Tablas de objetos v{maxObjVersion} (Reforged 1.33+): clásico 1.27b usa v2 (TFT) o v1 (RoC).");
        if (hasRocW3u)
            notes.Add("Formato Reign of Chaos detectado (war3map.w3u v1 sin war3map.w3t): los ítems personalizados pueden vivir dentro de war3map.w3u.");
        if (hasBareCr)
            notes.Add("El script usa saltos de línea CR puros ('\\r', típico de protectores clásicos / DotA): W3 Studio los normaliza automáticamente al compilar.");
        if (hasBom)
            notes.Add("El script contiene BOM UTF-8 (\\uFEFF): W3 Studio lo limpia antes de invocar PJass 1.27b.");
        if (!HasRawFile(project.RawMpqFiles, "(listfile)") && project.RawMpqFiles.Count > 0)
            notes.Add("Archivo MPQ sin (listfile) interno (común en mapas optimizados/protegidos).");

        return new Wc3MapFormatProfile(
            w3iVersion,
            w3eVersion,
            maxObjVersion,
            scriptLang,
            isMelee,
            hasBareCr,
            hasBom,
            hasRocW3u,
            isReforgedEra,
            notes);
    }

    private static bool HasRawFile(Dictionary<string, byte[]> rawFiles, string path)
    {
        return rawFiles.Keys.Any(k => k.Equals(path, StringComparison.OrdinalIgnoreCase));
    }

    private static int ReadLeInt32(Dictionary<string, byte[]> rawFiles, string path, int offset)
    {
        var kv = rawFiles.FirstOrDefault(k => k.Key.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (kv.Value == null || kv.Value.Length < offset + 4)
            return 0;
        return BitConverter.ToInt32(kv.Value, offset);
    }

    private static int ReadW3eVersion(MapProject project)
    {
        byte[]? bytes = project.Terrain.RawW3eBytes;
        if (bytes == null)
        {
            var kv = project.RawMpqFiles.FirstOrDefault(k => k.Key.Equals("war3map.w3e", StringComparison.OrdinalIgnoreCase));
            bytes = kv.Value;
        }
        if (bytes == null || bytes.Length < 8)
            return 0;
        if (bytes[0] == (byte)'W' && bytes[1] == (byte)'3' && bytes[2] == (byte)'E' && bytes[3] == (byte)'!')
            return BitConverter.ToInt32(bytes, 4);
        return 0;
    }
}
