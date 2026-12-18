using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using War3Net.Build.Audio;
using War3Net.Build.Extensions;
using War3Net.IO.Mpq;
using W3Studio.Models;

namespace W3Studio.Services;

public sealed record AudioCatalogItem(string MpqPath, bool IsMusic, bool IsFromMapImport)
{
    public string FileName => Path.GetFileName(MpqPath);
    public string Badge => IsFromMapImport ? "📦 Importado" : (IsMusic ? "🎵 Música" : "🔊 Efecto");
}

/// <summary>
/// Clean-room Warcraft III 1.27b Sound &amp; Music Editor engine:
/// 1. Binary war3map.w3s (v1) reader &amp; writer via War3Net.Build.Audio.
/// 2. Full war3map.j synchronization (globals gg_snd_* + InitSounds() + call InitSounds() in main).
/// 3. MPQ + Map Import audio catalog discovery &amp; stream extraction for instant playback.
/// </summary>
public static class SoundEditorService
{
    public static readonly (int Id, string Name)[] SoundChannels =
    {
        (0, "0 - General"),
        (1, "1 - Selección de Unidad"),
        (2, "2 - Confirmación de Unidad"),
        (3, "3 - Movimiento de Unidad"),
        (4, "4 - Unidad Lista"),
        (5, "5 - Combate"),
        (6, "6 - Error / Interfaz"),
        (7, "7 - Música"),
        (8, "8 - Interfaz de Usuario"),
        (9, "9 - Movimiento en Bucle"),
        (10, "10 - Ambiente en Bucle"),
        (11, "11 - Animaciones"),
        (12, "12 - Construcción"),
        (13, "13 - Nacimiento"),
        (14, "14 - Fuego")
    };

    public static readonly string[] EaxPresets =
    {
        "DefaultEAXON",
        "CombatSoundsEAX",
        "KotoDrumsEAX",
        "SpellsEAX",
        "MissilesEAX",
        "HeroAcksEAX",
        "DoodadsEAX"
    };

    private static readonly string[] BuiltinFallbackAudioPaths =
    {
        @"Sound\Interface\BattleNetTick.wav",
        @"Sound\Interface\GoodJob.wav",
        @"Sound\Interface\QuestNew.wav",
        @"Sound\Interface\QuestCompleted.wav",
        @"Sound\Interface\QuestFailed.wav",
        @"Sound\Interface\Hint.wav",
        @"Sound\Interface\Warning.wav",
        @"Sound\Interface\Error.wav",
        @"Sound\Interface\HeroDropItem1.wav",
        @"Sound\Interface\PickUpItem.wav",
        @"Sound\Interface\Rescue.wav",
        @"Units\Human\Footman\FootmanWhat1.wav",
        @"Units\Human\HeroArchMage\HeroArchMageWhat1.wav",
        @"Units\Orc\Grunt\GruntWhat1.wav",
        @"Units\Orc\HeroBladeMaster\HeroBladeMasterWhat1.wav",
        @"Units\Undead\Ghoul\GhoulWhat1.wav",
        @"Units\NightElf\Archer\ArcherWhat1.wav",
        @"Abilities\Spells\Human\Thunderclap\ThunderClapCaster.wav",
        @"Abilities\Spells\Orc\WarStomp\WarStompBirth1.wav",
        @"Sound\Music\mp3Music\Human1.mp3",
        @"Sound\Music\mp3Music\Human2.mp3",
        @"Sound\Music\mp3Music\Orc1.mp3",
        @"Sound\Music\mp3Music\Undead1.mp3",
        @"Sound\Music\mp3Music\NightElf1.mp3",
        @"Sound\Music\mp3Music\ArthasTheme.mp3",
        @"Sound\Music\mp3Music\Mainscreen.mp3",
        @"Sound\Music\mp3Music\Tension.mp3",
        @"Sound\Music\mp3Music\TragicConfrontation.mp3"
    };

    public static List<W3SoundEntry> ParseW3s(Stream stream, MapProject? project = null)
    {
        var result = new List<W3SoundEntry>();
        using var br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var mapSounds = br.ReadMapSounds();
        foreach (var s in mapSounds.Sounds)
        {
            string resolvedName = project != null ? project.ResolveTrigStr(s.Name) : s.Name;
            if (string.IsNullOrWhiteSpace(resolvedName))
                resolvedName = GenerateVariableNameFromPath(s.FilePath, Array.Empty<string>());

            result.Add(new W3SoundEntry
            {
                Name = NormalizeSoundVariableName(resolvedName),
                FilePath = s.FilePath ?? string.Empty,
                EaxSetting = string.IsNullOrWhiteSpace(s.EaxSetting) ? "DefaultEAXON" : s.EaxSetting,
                Looping = s.Flags.HasFlag(SoundFlags.Looping),
                Is3DSound = s.Flags.HasFlag(SoundFlags.Is3DSound),
                StopWhenOutOfRange = s.Flags.HasFlag(SoundFlags.StopWhenOutOfRange),
                IsMusic = s.Flags.HasFlag(SoundFlags.Music) || (s.Channel == SoundChannel.Music && (s.FilePath?.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ?? false) && string.IsNullOrEmpty(s.EaxSetting)),
                FadeInRate = s.FadeInRate,
                FadeOutRate = s.FadeOutRate,
                Volume = s.Volume < 0 ? 127 : Math.Clamp(s.Volume, 0, 127),
                Pitch = s.Pitch <= 0.01f || s.Pitch > 10f ? 1.0f : s.Pitch,
                Priority = s.Priority,
                Channel = Math.Clamp((int)s.Channel, 0, 23),
                MinDistance = s.MinDistance <= 0 || float.IsNaN(s.MinDistance) || s.MinDistance > 100000f ? 600f : s.MinDistance,
                MaxDistance = s.MaxDistance <= 0 || float.IsNaN(s.MaxDistance) || s.MaxDistance > 100000f ? 3500f : s.MaxDistance,
                DistanceCutoff = s.DistanceCutoff <= 0 || float.IsNaN(s.DistanceCutoff) || s.DistanceCutoff > 100000f ? 3000f : s.DistanceCutoff,
                PitchVariance = float.IsFinite(s.PitchVariance) ? s.PitchVariance : 0f,
                ConeAngleInside = float.IsFinite(s.ConeAngleInside) ? s.ConeAngleInside : 0f,
                ConeAngleOutside = float.IsFinite(s.ConeAngleOutside) ? s.ConeAngleOutside : 0f,
                ConeOutsideVolume = s.ConeOutsideVolume < 0 ? 127 : Math.Clamp(s.ConeOutsideVolume, 0, 127),
                ConeOrientationX = float.IsFinite(s.ConeOrientation.X) ? s.ConeOrientation.X : 0f,
                ConeOrientationY = float.IsFinite(s.ConeOrientation.Y) ? s.ConeOrientation.Y : 0f,
                ConeOrientationZ = float.IsFinite(s.ConeOrientation.Z) ? s.ConeOrientation.Z : 0f
            });
        }
        return result;
    }

    public static byte[] WriteW3s(IEnumerable<W3SoundEntry> entries)
    {
        var mapSounds = new MapSounds(MapSoundsFormatVersion.v1);
        foreach (var e in entries)
        {
            var flags = (SoundFlags)0;
            if (e.Looping) flags |= SoundFlags.Looping;
            if (e.Is3DSound && !e.IsMusic) flags |= SoundFlags.Is3DSound;
            if (e.StopWhenOutOfRange && !e.IsMusic) flags |= SoundFlags.StopWhenOutOfRange;
            if (e.IsMusic) flags |= SoundFlags.Music;

            var snd = new Sound
            {
                Name = NormalizeSoundVariableName(e.Name),
                FilePath = (e.FilePath ?? string.Empty).Replace('/', '\\'),
                EaxSetting = e.IsMusic ? string.Empty : (string.IsNullOrWhiteSpace(e.EaxSetting) ? "DefaultEAXON" : e.EaxSetting),
                Flags = flags,
                FadeInRate = Math.Max(0, e.FadeInRate),
                FadeOutRate = Math.Max(0, e.FadeOutRate),
                Volume = Math.Clamp(e.Volume, 0, 127),
                Pitch = Math.Clamp(e.Pitch, 0.1f, 4.0f),
                PitchVariance = Math.Clamp(e.PitchVariance, 0f, 4f),
                Priority = e.Priority,
                Channel = e.IsMusic ? SoundChannel.Music : (SoundChannel)Math.Clamp(e.Channel, 0, 14),
                MinDistance = e.Is3DSound ? Math.Max(0f, e.MinDistance) : 0f,
                MaxDistance = e.Is3DSound ? Math.Max(100f, e.MaxDistance) : 10000f,
                DistanceCutoff = e.Is3DSound ? Math.Max(100f, e.DistanceCutoff) : 3000f,
                ConeAngleInside = e.Is3DSound ? Math.Clamp(e.ConeAngleInside, 0f, 360f) : 0f,
                ConeAngleOutside = e.Is3DSound ? Math.Clamp(e.ConeAngleOutside, 0f, 360f) : 0f,
                ConeOutsideVolume = e.Is3DSound ? Math.Clamp(e.ConeOutsideVolume, 0, 127) : 127,
                ConeOrientation = e.Is3DSound
                    ? new Vector3(e.ConeOrientationX, e.ConeOrientationY, e.ConeOrientationZ)
                    : Vector3.Zero
            };
            mapSounds.Sounds.Add(snd);
        }

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            bw.Write(mapSounds);
        return ms.ToArray();
    }

    public static void SyncSoundsToW3sAndJass(MapProject project)
    {
        if (project.Sounds.Count > 0)
        {
            project.RawMpqFiles["war3map.w3s"] = WriteW3s(project.Sounds);
        }
        else
        {
            project.RawMpqFiles.Remove("war3map.w3s");
        }

        if (string.IsNullOrWhiteSpace(project.RawMapScript))
            return;

        string script = project.RawMapScript;

        // 1. Sync globals block (replace all gg_snd_* lines with exact current list)
        var mGlobals = Regex.Match(script, @"(?ms)(^globals\b\r?\n)([\s\S]*?)(^endglobals\b)");
        if (mGlobals.Success)
        {
            var bodyLines = mGlobals.Groups[2].Value
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.None)
                .Where(line => !Regex.IsMatch(line, @"^\s*(?:sound|string)\s+gg_snd_[A-Za-z0-9_]+\b"))
                .ToList();

            foreach (var s in project.Sounds)
            {
                string vName = NormalizeSoundVariableName(s.Name);
                string jType = s.IsMusic ? "string" : "sound";
                bodyLines.Add($"    {jType,-23} {vName,-28} = null");
            }

            string newGlobals = mGlobals.Groups[1].Value + string.Join("\r\n", bodyLines).TrimEnd() + "\r\n" + mGlobals.Groups[3].Value;
            script = script.Substring(0, mGlobals.Index) + newGlobals + script.Substring(mGlobals.Index + mGlobals.Length);
        }

        // 2. Build InitSounds() function
        var sb = new StringBuilder();
        sb.AppendLine("function InitSounds takes nothing returns nothing");
        foreach (var s in project.Sounds)
        {
            string vName = NormalizeSoundVariableName(s.Name);
            string escapedPath = (s.FilePath ?? string.Empty).Replace('/', '\\').Replace("\\", "\\\\");
            if (s.IsMusic)
            {
                sb.AppendLine($"    set {vName} = \"{escapedPath}\"");
            }
            else
            {
                string eax = string.IsNullOrWhiteSpace(s.EaxSetting) ? "DefaultEAXON" : s.EaxSetting;
                int vol = Math.Clamp(s.Volume, 0, 127);
                string pitchStr = Math.Clamp(s.Pitch, 0.1f, 4.0f).ToString("0.0#", CultureInfo.InvariantCulture);
                sb.AppendLine($"    set {vName} = CreateSound( \"{escapedPath}\", {(s.Looping ? "true" : "false")}, {(s.Is3DSound ? "true" : "false")}, {(s.StopWhenOutOfRange ? "true" : "false")}, {Math.Max(0, s.FadeInRate)}, {Math.Max(0, s.FadeOutRate)}, \"{eax}\" )");
                sb.AppendLine($"    call SetSoundChannel( {vName}, {Math.Clamp(s.Channel, 0, 14)} )");
                sb.AppendLine($"    call SetSoundVolume( {vName}, {vol} )");
                sb.AppendLine($"    call SetSoundPitch( {vName}, {pitchStr} )");
                if (s.Is3DSound)
                {
                    sb.AppendLine($"    call SetSoundDistances( {vName}, {s.MinDistance.ToString("0.0", CultureInfo.InvariantCulture)}, {s.MaxDistance.ToString("0.0", CultureInfo.InvariantCulture)} )");
                    sb.AppendLine($"    call SetSoundDistanceCutoff( {vName}, {s.DistanceCutoff.ToString("0.0", CultureInfo.InvariantCulture)} )");
                    sb.AppendLine($"    call SetSoundConeAngles( {vName}, {s.ConeAngleInside.ToString("0.0", CultureInfo.InvariantCulture)}, {s.ConeAngleOutside.ToString("0.0", CultureInfo.InvariantCulture)}, {Math.Clamp(s.ConeOutsideVolume, 0, 127)} )");
                    sb.AppendLine($"    call SetSoundConeOrientation( {vName}, {s.ConeOrientationX.ToString("0.0", CultureInfo.InvariantCulture)}, {s.ConeOrientationY.ToString("0.0", CultureInfo.InvariantCulture)}, {s.ConeOrientationZ.ToString("0.0", CultureInfo.InvariantCulture)} )");
                }
            }
        }
        sb.Append("endfunction");
        string initSoundsFunc = sb.ToString();

        var mExistingInit = Regex.Match(script, @"(?ms)^function\s+InitSounds\s+takes\s+nothing\s+returns\s+nothing\b[\s\S]*?^endfunction\b");
        if (mExistingInit.Success)
        {
            script = script.Substring(0, mExistingInit.Index) + initSoundsFunc + script.Substring(mExistingInit.Index + mExistingInit.Length);
        }
        else if (project.Sounds.Count > 0)
        {
            var mMain = Regex.Match(script, @"(?m)^function\s+main\s+takes\s+nothing\s+returns\s+nothing\b");
            if (mMain.Success)
                script = script.Insert(mMain.Index, initSoundsFunc + "\r\n\r\n");
            else
                script += "\r\n\r\n" + initSoundsFunc + "\r\n";
        }

        // 3. Ensure call InitSounds() is invoked inside main() if sounds exist
        if (project.Sounds.Count > 0)
        {
            var mMainBlock = Regex.Match(script, @"(?ms)(^function\s+main\s+takes\s+nothing\s+returns\s+nothing\b)([\s\S]*?)(^endfunction\b)");
            if (mMainBlock.Success && !Regex.IsMatch(mMainBlock.Groups[2].Value, @"\bcall\s+InitSounds\s*\(\s*\)"))
            {
                string body = mMainBlock.Groups[2].Value;
                var mBlizz = Regex.Match(body, @"(?m)^\s*call\s+InitBlizzard\s*\(\s*\)\s*$");
                if (mBlizz.Success)
                {
                    int insertPos = mBlizz.Index + mBlizz.Length;
                    body = body.Insert(insertPos, "\r\n    call InitSounds()");
                }
                else
                {
                    body = "\r\n    call InitSounds()" + body;
                }
                script = script.Substring(0, mMainBlock.Index) + mMainBlock.Groups[1].Value + body + mMainBlock.Groups[3].Value + script.Substring(mMainBlock.Index + mMainBlock.Length);
            }
        }

        project.RawMapScript = script;
        var root = project.AllTriggerNodes.FirstOrDefault(n => n.Kind == TriggerNodeKind.RootScript);
        if (root != null)
            root.Code = script;
    }

    public static string NormalizeSoundVariableName(string? rawName)
    {
        string clean = Regex.Replace((rawName ?? string.Empty).Trim(), @"[^A-Za-z0-9_]", "_");
        if (clean.StartsWith("gg_snd_", StringComparison.OrdinalIgnoreCase))
            clean = "gg_snd_" + clean.Substring(7);
        else
            clean = "gg_snd_" + clean;

        if (clean.Length <= 7)
            clean = "gg_snd_Sound";
        return clean;
    }

    public static string GenerateVariableNameFromPath(string? mpqPath, IEnumerable<string> existingNames)
    {
        string stem = Path.GetFileNameWithoutExtension(mpqPath ?? "Sound");
        stem = Regex.Replace(stem, @"[^A-Za-z0-9_]", "_");
        if (string.IsNullOrWhiteSpace(stem))
            stem = "Sound";
        if (char.IsDigit(stem[0]))
            stem = "S_" + stem;

        var used = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);
        string candidate = $"gg_snd_{stem}";
        if (!used.Contains(candidate))
            return candidate;

        for (int i = 2; i < 1000; i++)
        {
            string next = $"gg_snd_{stem}_{i:D2}";
            if (!used.Contains(next))
                return next;
        }
        return $"gg_snd_{stem}_{Guid.NewGuid().ToString("N")[..4]}";
    }

    public static List<AudioCatalogItem> DiscoverAudioCatalog(WorkspaceSettings settings, MapProject? project)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<AudioCatalogItem>();

        if (project != null)
        {
            foreach (var imp in project.Imports.Where(i => !i.IsDeleted))
            {
                if (IsAudioPath(imp.MpqPath) && seen.Add(imp.MpqPath))
                    items.Add(new AudioCatalogItem(imp.MpqPath, imp.MpqPath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase), IsFromMapImport: true));
            }
            foreach (var kv in project.RawMpqFiles)
            {
                if (IsAudioPath(kv.Key) && seen.Add(kv.Key))
                    items.Add(new AudioCatalogItem(kv.Key, kv.Key.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase), IsFromMapImport: true));
            }
        }

        if (!string.IsNullOrWhiteSpace(settings.Warcraft3Dir) && Directory.Exists(settings.Warcraft3Dir))
        {
            using var mount = Wc3AssetMountService.OpenMount(settings.Warcraft3Dir);
            foreach (var p in mount.EnumerateFiles())
            {
                if (IsAudioPath(p) && seen.Add(p))
                    items.Add(new AudioCatalogItem(p, p.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase), IsFromMapImport: false));
            }
        }

        foreach (var fb in BuiltinFallbackAudioPaths)
        {
            if (seen.Add(fb))
                items.Add(new AudioCatalogItem(fb, fb.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase), IsFromMapImport: false));
        }

        return items
            .OrderBy(i => i.IsFromMapImport ? 0 : 1)
            .ThenBy(i => i.MpqPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static byte[]? TryExtractAudioBytes(string mpqPath, WorkspaceSettings settings, MapProject? project)
    {
        if (string.IsNullOrWhiteSpace(mpqPath))
            return null;

        string normalized = mpqPath.Trim().Replace('/', '\\');

        if (project != null)
        {
            var imp = project.Imports.FirstOrDefault(i => !i.IsDeleted && i.MpqPath.Equals(normalized, StringComparison.OrdinalIgnoreCase));
            if (imp?.Data != null)
                return imp.Data;
            if (project.RawMpqFiles.TryGetValue(normalized, out var rawBytes))
                return rawBytes;
        }

        if (!string.IsNullOrWhiteSpace(settings.Warcraft3Dir) && Directory.Exists(settings.Warcraft3Dir))
        {
            using var mount = Wc3AssetMountService.OpenMount(settings.Warcraft3Dir);
            return mount.ReadAllBytes(normalized);
        }

        return null;
    }

    /// <summary>
    /// Resolves real Warcraft III 1.27b ambient audio MPQ paths from TerrainArt\Weather.slk (AmbientSound)
    /// and Sound\AmbienceSounds.slk / Sound\EnvironmentSounds.slk using IWc3AssetMount.
    /// </summary>
    public static List<string> ResolveAmbientSoundPaths(string keyOrWeatherRawcode, IWc3AssetMount mount, MapProject? project = null)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(keyOrWeatherRawcode) || mount == null)
            return results;

        string key = keyOrWeatherRawcode.Trim();

        // 1. Direct match against map Sound variable (gg_snd_* or sound name from war3map.w3r AmbientSound)
        if (project != null)
        {
            var mapSound = project.Sounds.FirstOrDefault(s =>
                s.Name.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                s.Name.Equals("gg_snd_" + key, StringComparison.OrdinalIgnoreCase));
            if (mapSound != null && !string.IsNullOrWhiteSpace(mapSound.FilePath))
            {
                results.Add(mapSound.FilePath.Replace('/', '\\'));
                return results;
            }
        }

        // 2. Look up Weather.slk AmbientSound column if key is a 4-char weather rawcode (e.g. RAlr, SNhs, RLhr)
        string soundLabel = key;
        if (key.Length == 4)
        {
            var weatherSlk = mount.ReadAllText(@"TerrainArt\Weather.slk");
            if (!string.IsNullOrEmpty(weatherSlk))
            {
                var mapped = LookupSlkColumnValue(weatherSlk, key, "AmbientSound");
                if (!string.IsNullOrWhiteSpace(mapped) && mapped != "-")
                    soundLabel = mapped;
            }
        }

        // 3. Look up soundLabel in official 1.27b UI\SoundInfo\AmbienceSounds.slk (and fallback paths)
        foreach (var slkPath in new[] { @"UI\SoundInfo\AmbienceSounds.slk", @"UI\SoundInfo\AbilitySounds.slk", @"UI\SoundInfo\UISounds.slk" })
        {
            var slkText = mount.ReadAllText(slkPath);
            if (string.IsNullOrEmpty(slkText))
                continue;

            var fileNames = LookupSlkColumnValue(slkText, soundLabel, "FileNames");
            var dir = LookupSlkColumnValue(slkText, soundLabel, "DirectoryBase") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(fileNames))
                continue;

            foreach (var fn in fileNames.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string combined = string.IsNullOrWhiteSpace(dir)
                    ? fn.Replace('/', '\\')
                    : Path.Combine(dir.Replace('/', '\\'), fn.Replace('/', '\\'));
                if (!results.Contains(combined, StringComparer.OrdinalIgnoreCase))
                    results.Add(combined);
            }
            if (results.Count > 0)
                return results;
        }

        return results;
    }

    private static string? LookupSlkColumnValue(string slkText, string rowKey, string targetColumn)
    {
        var grid = new Dictionary<int, Dictionary<int, string>>();
        int curY = 0, curX = 0;

        using var sr = new StringReader(slkText);
        while (sr.ReadLine() is { } rawLine)
        {
            if (rawLine.Length < 2 || rawLine[0] != 'C' || rawLine[1] != ';')
                continue;

            string? val = null;
            foreach (var part in rawLine.Split(';').Skip(1))
            {
                if (part.Length < 2) continue;
                if (part[0] == 'Y' && int.TryParse(part.AsSpan(1), out int y)) curY = y;
                else if (part[0] == 'X' && int.TryParse(part.AsSpan(1), out int x)) curX = x;
                else if (part[0] == 'K') val = part.Substring(1).Trim().Trim('"');
            }
            if (val != null && curY > 0 && curX > 0)
            {
                if (!grid.TryGetValue(curY, out var row))
                    grid[curY] = row = new Dictionary<int, string>();
                row[curX] = val;
            }
        }

        if (!grid.TryGetValue(1, out var headerRow))
            return null;

        int targetCol = -1;
        foreach (var kv in headerRow)
        {
            if (kv.Value.Equals(targetColumn, StringComparison.OrdinalIgnoreCase))
            {
                targetCol = kv.Key;
                break;
            }
        }
        if (targetCol < 0)
            return null;

        foreach (var rowKvp in grid)
        {
            if (rowKvp.Key == 1) continue;
            if (rowKvp.Value.TryGetValue(1, out var id) && id.Equals(rowKey, StringComparison.OrdinalIgnoreCase))
            {
                return rowKvp.Value.TryGetValue(targetCol, out var cell) ? cell : null;
            }
        }

        return null;
    }

    private static bool IsAudioPath(string path) =>
        path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase);
}
