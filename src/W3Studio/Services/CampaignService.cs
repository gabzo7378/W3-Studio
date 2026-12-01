using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using War3Net.Build.Common;
using War3Net.Build.Extensions;
using War3Net.Build.Import;
using War3Net.Build.Info;
using War3Net.IO.Mpq;
using W3Studio.Models;

namespace W3Studio.Services;

public sealed class W3CampaignChapterEntry : ObservableObject
{
    private string _chapterTitle = "Capítulo Uno";
    private string _mapTitle = "Misión 1";
    private string _mapFileName = "Mission01.w3x";
    private bool _visibleInitially = true;
    private byte[]? _mapBytes;

    public string ChapterTitle
    {
        get => _chapterTitle;
        set { _chapterTitle = value; OnPropertyChanged(); }
    }

    public string MapTitle
    {
        get => _mapTitle;
        set { _mapTitle = value; OnPropertyChanged(); }
    }

    public string MapFileName
    {
        get => _mapFileName;
        set { _mapFileName = value; OnPropertyChanged(); }
    }

    public bool VisibleInitially
    {
        get => _visibleInitially;
        set { _visibleInitially = value; OnPropertyChanged(); }
    }

    public byte[]? MapBytes
    {
        get => _mapBytes;
        set { _mapBytes = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusBadge)); }
    }

    public string StatusBadge => MapBytes != null
        ? $"✔ Incrustado ({MapBytes.Length / 1024.0:F0} KB)"
        : "⚠ Sin archivo .w3x/.w3m";
}

public sealed class W3CampaignProject
{
    public string FilePath { get; set; } = string.Empty;
    public string CampaignName { get; set; } = "Nueva Campaña Personalizada";
    public string Difficulty { get; set; } = "Normal";
    public string Author { get; set; } = "W3 Studio";
    public string Description { get; set; } = "Campaña personalizada para Warcraft III: The Frozen Throne (1.27b).";
    public CampaignRace Race { get; set; } = CampaignRace.Human;
    public bool VariableDifficulty { get; set; } = true;
    public bool RequiresExpansion { get; set; } = true;
    public int BackgroundScreenNumber { get; set; } = 0;
    public string CustomBackgroundPath { get; set; } = string.Empty;
    public string CustomMinimapPath { get; set; } = string.Empty;
    public int AmbientSoundNumber { get; set; } = -1;
    public string CustomAmbientSoundPath { get; set; } = string.Empty;

    public ObservableCollection<W3CampaignChapterEntry> Chapters { get; } = new();
    public Dictionary<string, byte[]> ExtraMpqFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Clean-room Warcraft III 1.27b Campaign (.w3n / war3campaign.w3f v1) reader, writer, and multi-map workflow manager.
/// </summary>
public static class CampaignService
{
    private static readonly string[] KnownCampaignInternalFiles =
    {
        "(listfile)",
        "war3campaign.w3f",
        "war3campaign.wts",
        "war3campaign.imp",
        "war3campaign.w3u",
        "war3campaign.w3t",
        "war3campaign.w3a",
        "war3campaign.w3b",
        "war3campaign.w3d",
        "war3campaign.w3h",
        "war3campaign.w3q",
        "war3campaignMisc.txt",
        "war3campaignSkin.txt"
    };

    public static W3CampaignProject CreateBlankCampaign(string name = "Nueva Campaña", string author = "W3 Studio")
    {
        return new W3CampaignProject
        {
            CampaignName = name,
            Author = author,
            Difficulty = "Dificultad Variable",
            Description = "Campaña multi-mapa compatible con Warcraft III 1.27b."
        };
    }

    public static W3CampaignProject LoadCampaign(string w3nPath)
    {
        if (!File.Exists(w3nPath))
            throw new FileNotFoundException($"No se encontró la campaña: {w3nPath}");

        var project = new W3CampaignProject { FilePath = w3nPath };
        var triggerStrings = new Dictionary<int, string>();

        using var fs = new FileStream(w3nPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long mpqOffset = FindMpqOffset(fs);
        fs.Position = mpqOffset;

        using var archive = MpqArchive.Open(fs, false);
        var discovered = new HashSet<string>(KnownCampaignInternalFiles, StringComparer.OrdinalIgnoreCase);

        if (archive.FileExists("(listfile)"))
        {
            using var lf = archive.OpenFile("(listfile)");
            using var sr = new StreamReader(lf, Encoding.UTF8);
            while (sr.ReadLine() is { } line)
            {
                var trimmed = line.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                    discovered.Add(trimmed);
            }
        }

        archive.AddFileNames(discovered);

        if (archive.FileExists("war3campaign.wts"))
        {
            using var wtsStream = archive.OpenFile("war3campaign.wts");
            using var sr = new StreamReader(wtsStream, Encoding.UTF8);
            ParseWts(sr.ReadToEnd(), triggerStrings);
        }

        string ResolveStr(string? s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var t = s.Trim();
            if (t.StartsWith("TRIGSTR_", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(t.AsSpan(8), out int id) &&
                triggerStrings.TryGetValue(id, out var val))
            {
                return val;
            }
            return s;
        }

        CampaignInfo? info = null;
        if (archive.FileExists("war3campaign.w3f"))
        {
            using var w3f = archive.OpenFile("war3campaign.w3f");
            using var ms = new MemoryStream();
            w3f.CopyTo(ms);
            ms.Position = 0;
            using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            info = br.ReadCampaignInfo();

            project.CampaignName = ResolveStr(info.CampaignName);
            project.Difficulty = ResolveStr(info.CampaignDifficulty);
            project.Author = ResolveStr(info.CampaignAuthor);
            project.Description = ResolveStr(info.CampaignDescription);
            project.Race = info.Race;
            project.VariableDifficulty = info.CampaignFlags.HasFlag(CampaignFlags.VariableDifficultyLevels);
            project.RequiresExpansion = info.CampaignFlags.HasFlag(CampaignFlags.RequiresExpansion);
            project.BackgroundScreenNumber = info.CampaignBackgroundNumber;
            project.CustomBackgroundPath = info.BackgroundScreenPath ?? string.Empty;
            project.CustomMinimapPath = info.MinimapPath ?? string.Empty;
            project.AmbientSoundNumber = info.AmbientSoundNumber;
            project.CustomAmbientSoundPath = info.AmbientSoundPath ?? string.Empty;

            foreach (var m in info.Maps)
            {
                if (!string.IsNullOrWhiteSpace(m.MapFilePath))
                    discovered.Add(m.MapFilePath);
            }
            foreach (var b in info.MapButtons)
            {
                if (!string.IsNullOrWhiteSpace(b.MapFilePath))
                    discovered.Add(b.MapFilePath);
            }
        }

        archive.AddFileNames(discovered);

        var allFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in discovered)
        {
            if (name.StartsWith("(", StringComparison.Ordinal) || !archive.FileExists(name))
                continue;
            try
            {
                using var s = archive.OpenFile(name);
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                allFiles[name] = ms.ToArray();
            }
            catch
            {
                // Ignore unreadable entry
            }
        }

        var claimedMapFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (info != null)
        {
            foreach (var btn in info.MapButtons)
            {
                string mapFile = btn.MapFilePath ?? string.Empty;
                allFiles.TryGetValue(mapFile, out var mapBytes);
                if (!string.IsNullOrEmpty(mapFile))
                    claimedMapFiles.Add(mapFile);

                project.Chapters.Add(new W3CampaignChapterEntry
                {
                    ChapterTitle = ResolveStr(btn.Chapter),
                    MapTitle = ResolveStr(btn.Title),
                    MapFileName = mapFile,
                    VisibleInitially = btn.IsVisibleInitially != 0,
                    MapBytes = mapBytes
                });
            }

            foreach (var mapRef in info.Maps)
            {
                if (string.IsNullOrWhiteSpace(mapRef.MapFilePath) || !claimedMapFiles.Add(mapRef.MapFilePath))
                    continue;
                allFiles.TryGetValue(mapRef.MapFilePath, out var mapBytes);
                project.Chapters.Add(new W3CampaignChapterEntry
                {
                    ChapterTitle = "Mapa Auxiliar / Cinemática",
                    MapTitle = Path.GetFileNameWithoutExtension(mapRef.MapFilePath),
                    MapFileName = mapRef.MapFilePath,
                    VisibleInitially = false,
                    MapBytes = mapBytes
                });
            }
        }

        foreach (var kv in allFiles)
        {
            if (kv.Key.Equals("war3campaign.w3f", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Equals("war3campaign.imp", StringComparison.OrdinalIgnoreCase) ||
                claimedMapFiles.Contains(kv.Key))
            {
                continue;
            }
            project.ExtraMpqFiles[kv.Key] = kv.Value;
        }

        return project;
    }

    public static void SaveCampaign(W3CampaignProject project, string targetW3nPath)
    {
        var flags = (CampaignFlags)0;
        if (project.VariableDifficulty) flags |= CampaignFlags.VariableDifficultyLevels;
        if (project.RequiresExpansion) flags |= CampaignFlags.RequiresExpansion;

        var info = new CampaignInfo(CampaignInfoFormatVersion.v1)
        {
            CampaignVersion = 1,
            EditorVersion = 6059,
            CampaignName = project.CampaignName ?? "Campaña",
            CampaignDifficulty = project.Difficulty ?? "Normal",
            CampaignAuthor = project.Author ?? "W3 Studio",
            CampaignDescription = project.Description ?? string.Empty,
            CampaignFlags = flags,
            CampaignBackgroundNumber = project.BackgroundScreenNumber,
            BackgroundScreenPath = project.CustomBackgroundPath ?? string.Empty,
            MinimapPath = project.CustomMinimapPath ?? string.Empty,
            AmbientSoundNumber = project.AmbientSoundNumber,
            AmbientSoundPath = project.CustomAmbientSoundPath ?? string.Empty,
            FogStyle = FogStyle.Linear,
            FogStartZ = 3000f,
            FogEndZ = 5000f,
            FogDensity = 0.5f,
            FogColor = System.Drawing.Color.FromArgb(255, 0, 0, 0),
            Race = project.Race
        };

        var fileDict = new Dictionary<string, byte[]>(project.ExtraMpqFiles, StringComparer.OrdinalIgnoreCase);
        // Strings are inlined directly into war3campaign.w3f, so remove stale war3campaign.wts if we rewrote strings cleanly
        fileDict.Remove("war3campaign.wts");

        var seenMaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ch in project.Chapters)
        {
            string mapName = string.IsNullOrWhiteSpace(ch.MapFileName) ? "Map01.w3x" : Path.GetFileName(ch.MapFileName);
            ch.MapFileName = mapName;

            info.MapButtons.Add(new CampaignMapButton
            {
                IsVisibleInitially = ch.VisibleInitially ? 1 : 0,
                Chapter = ch.ChapterTitle ?? string.Empty,
                Title = ch.MapTitle ?? mapName,
                MapFilePath = mapName
            });

            if (seenMaps.Add(mapName))
            {
                info.Maps.Add(new CampaignMap
                {
                    Unk = string.Empty,
                    MapFilePath = mapName
                });
            }

            if (ch.MapBytes != null)
                fileDict[mapName] = ch.MapBytes;
        }

        using (var msW3f = new MemoryStream())
        {
            using (var bw = new BinaryWriter(msW3f, Encoding.UTF8, leaveOpen: true))
                bw.Write(info);
            fileDict["war3campaign.w3f"] = msW3f.ToArray();
        }

        // Build war3campaign.imp for non-internal custom files
        var imported = new ImportedFiles(ImportedFilesFormatVersion.v1);
        foreach (var key in fileDict.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            if (KnownCampaignInternalFiles.Contains(key, StringComparer.OrdinalIgnoreCase) ||
                seenMaps.Contains(key))
            {
                continue;
            }
            imported.Files.Add(new ImportedFile
            {
                Flags = (ImportedFileFlags)13,
                FullPath = key
            });
        }

        if (imported.Files.Count > 0)
        {
            using var msImp = new MemoryStream();
            using (var bwImp = new BinaryWriter(msImp, Encoding.UTF8, leaveOpen: true))
                bwImp.Write(imported);
            fileDict["war3campaign.imp"] = msImp.ToArray();
        }

        var mpqFiles = fileDict
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv =>
            {
                var mf = MpqFile.New(new MemoryStream(kv.Value), kv.Key);
                mf.CompressionType = MpqCompressionType.ZLib;
                mf.TargetFlags = MpqFileFlags.Exists | MpqFileFlags.CompressedMulti;
                return mf;
            })
            .ToList();

        ushort hashSize = 256;
        while (hashSize < mpqFiles.Count * 2 && hashSize < 32768)
            hashSize <<= 1;

        var createOpts = new MpqArchiveCreateOptions
        {
            ListFileCreateMode = MpqFileCreateMode.Overwrite,
            AttributesCreateMode = MpqFileCreateMode.None,
            BlockSize = 3,
            HashTableSize = hashSize
        };

        // Official Warcraft III .w3n campaigns also carry a 512-byte HM3W header before the MPQ archive
        var hm3w = new byte[512];
        hm3w[0] = (byte)'H'; hm3w[1] = (byte)'M'; hm3w[2] = (byte)'3'; hm3w[3] = (byte)'W';
        byte[] titleBytes = Encoding.UTF8.GetBytes(project.CampaignName ?? "Campaign");
        Buffer.BlockCopy(titleBytes, 0, hm3w, 8, Math.Min(titleBytes.Length, 240));

        AtomicFileHelper.WriteAtomically(targetW3nPath, outFs =>
        {
            outFs.Write(hm3w, 0, hm3w.Length);
            using var _ = MpqArchive.Create(outFs, mpqFiles, createOpts, leaveOpen: true);
        }, createBackup: true);

        project.FilePath = targetW3nPath;
    }

    public static string ExtractChapterMapToTempWorkspace(W3CampaignProject campaign, W3CampaignChapterEntry chapter)
    {
        if (chapter.MapBytes == null || chapter.MapBytes.Length == 0)
            throw new InvalidOperationException($"El capítulo '{chapter.MapTitle}' no tiene datos binarios incrustados.");

        string safeCamp = Regex.Replace(Path.GetFileNameWithoutExtension(campaign.FilePath), @"[^A-Za-z0-9_]", "_");
        if (string.IsNullOrWhiteSpace(safeCamp)) safeCamp = "ActiveCampaign";

        string workDir = Path.Combine(Path.GetTempPath(), "W3Studio_CampaignMaps", safeCamp);
        Directory.CreateDirectory(workDir);
        string outPath = Path.Combine(workDir, Path.GetFileName(chapter.MapFileName));
        File.WriteAllBytes(outPath, chapter.MapBytes);
        return outPath;
    }

    private static long FindMpqOffset(FileStream fs)
    {
        fs.Position = 0;
        var buf = new byte[Math.Min(4096, (int)fs.Length)];
        int n = fs.Read(buf, 0, buf.Length);
        for (int off = 0; off + 4 <= n; off += 512)
        {
            if (buf[off] == 'M' && buf[off + 1] == 'P' && buf[off + 2] == 'Q' && buf[off + 3] == 0x1A)
                return off;
        }
        return 0;
    }

    private static void ParseWts(string text, Dictionary<int, string> dict)
    {
        foreach (Match m in Regex.Matches(text, @"STRING\s+(\d+)[\s\S]*?\{\r?\n([\s\S]*?)\r?\n\}"))
        {
            if (int.TryParse(m.Groups[1].Value, out int id))
                dict[id] = m.Groups[2].Value;
        }
    }
}
