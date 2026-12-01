using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using War3Net.Build.Extensions;
using War3Net.Build.Info;
using War3Net.IO.Mpq;
using W3Studio.Models;

namespace W3Studio.Services;

/// <summary>
/// Clean-room Warcraft III 1.27b Test Map runner (zero DLL injection / zero memory patching):
/// 1. Test as ANY Player (Player 1 Red .. Player 12 Brown) by rewriting only the temporary WorldEditTestMap copy
///    so targetPlayerId is the sole MAP_CONTROL_USER slot in war3map.w3i and war3map.j config().
/// 2. Multi-instance windowed launcher (1..4 instances) for local LAN multiplayer testing.
/// 3. One-click Close All Warcraft III Windows utility.
/// </summary>
public static class TestMapRunnerService
{
    public static int CloseAllWarcraft3Processes()
    {
        int closed = 0;
        var names = new[] { "war3", "Frozen Throne", "Warcraft III" };
        foreach (var procName in names)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    try
                    {
                        p.Kill();
                        p.WaitForExit(1500);
                        closed++;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("TestMapRunner.CloseAll", $"Could not terminate {procName} (PID {p.Id}).", ex);
                    }
                }
            }
            catch
            {
                // Ignore enumeration error
            }
        }
        return closed;
    }

    public static string LaunchTestMap(
        string savedMapPath,
        WorkspaceSettings settings,
        int targetPlayerSlot = 0,
        int instanceCount = 1)
    {
        if (!File.Exists(settings.War3ExePath))
            throw new FileNotFoundException($"No se encontró war3.exe en: {settings.War3ExePath}");
        if (!File.Exists(savedMapPath))
            throw new FileNotFoundException($"No se encontró el mapa guardado: {savedMapPath}");

        targetPlayerSlot = Math.Clamp(targetPlayerSlot, 0, 11);
        instanceCount = Math.Clamp(instanceCount, 1, 4);

        // Close stale single-instance test runs before starting a fresh run
        CloseAllWarcraft3Processes();

        var ext = Path.GetExtension(savedMapPath);
        if (string.IsNullOrEmpty(ext))
            ext = ".w3x";

        var testMapDir = Path.Combine(settings.Warcraft3Dir, "Maps", "Test");
        Directory.CreateDirectory(testMapDir);
        var testFileName = $"WorldEditTestMap{ext}";
        var destTestPath = Path.Combine(testMapDir, testFileName);

        if (targetPlayerSlot > 0 && instanceCount == 1)
        {
            BuildPlayerRemappedTestCopy(savedMapPath, destTestPath, targetPlayerSlot);
        }
        else
        {
            File.Copy(savedMapPath, destTestPath, overwrite: true);
        }

        var relLoadPath = Path.Combine("Maps", "Test", testFileName);

        if (instanceCount == 1)
        {
            var psi = new ProcessStartInfo
            {
                FileName = settings.War3ExePath,
                Arguments = $"-loadfile \"{relLoadPath}\" {settings.TestCommandArgs}".Trim(),
                WorkingDirectory = settings.Warcraft3Dir,
                UseShellExecute = true
            };
            Process.Start(psi);
        }
        else
        {
            // Multi-instance LAN test: always force -window so multiple WC3 instances coexist smoothly on desktop
            string baseArgs = settings.TestCommandArgs;
            if (!baseArgs.Contains("-window", StringComparison.OrdinalIgnoreCase))
                baseArgs = ("-window " + baseArgs).Trim();

            for (int i = 0; i < instanceCount; i++)
            {
                var psi = new ProcessStartInfo
                {
                    FileName = settings.War3ExePath,
                    Arguments = baseArgs,
                    WorkingDirectory = settings.Warcraft3Dir,
                    UseShellExecute = true
                };
                Process.Start(psi);
            }
        }

        return destTestPath;
    }

    /// <summary>
    /// Creates a temporary test-only MPQ copy where <paramref name="targetPlayerSlot"/> (0..11) is the sole
    /// human User slot in war3map.w3i and war3map.j's config() function, while other User slots become Computer
    /// so preplaced units, triggers, alliances, and Player(N) references remain 100% intact.
    /// </summary>
    public static void BuildPlayerRemappedTestCopy(string sourceMapPath, string destTestPath, int targetPlayerSlot)
    {
        if (targetPlayerSlot <= 0 || targetPlayerSlot > 11)
        {
            File.Copy(sourceMapPath, destTestPath, overwrite: true);
            return;
        }

        byte[]? hm3wHeader = null;
        var fileMap = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        using (var fs = new FileStream(sourceMapPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            if (fs.Length >= 512)
            {
                var hdr = new byte[512];
                if (fs.Read(hdr, 0, 512) == 512 && hdr[0] == 'H' && hdr[1] == 'M' && hdr[2] == '3' && hdr[3] == 'W')
                    hm3wHeader = hdr;
            }

            long mpqOffset = FindMpqHeaderOffset(fs);
            fs.Position = mpqOffset;
            using var archive = MpqArchive.Open(fs, false);
            var names = DiscoverMpqFiles(archive);
            archive.AddFileNames(names);

            foreach (var name in names)
            {
                if (name.StartsWith("(", StringComparison.Ordinal) || !archive.FileExists(name))
                    continue;
                try
                {
                    using var s = archive.OpenFile(name);
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    fileMap[name] = ms.ToArray();
                }
                catch
                {
                    // Skip unreadable entry
                }
            }
        }

        // 1. Remap war3map.w3i Player controllers for single-player -loadfile
        if (fileMap.TryGetValue("war3map.w3i", out var w3iBytes))
        {
            try
            {
                using var br = new BinaryReader(new MemoryStream(w3iBytes));
                var info = br.ReadMapInfo();
                info.MapFlags |= MapFlags.UseCustomForces | MapFlags.FixedPlayerSettingsForCustomForces;

                var targetPlayer = info.Players.FirstOrDefault(p => p.Id == targetPlayerSlot);
                if (targetPlayer == null)
                {
                    targetPlayer = new PlayerData
                    {
                        Id = targetPlayerSlot,
                        Name = $"Player {targetPlayerSlot + 1}",
                        Controller = PlayerController.User,
                        Race = PlayerRace.Human
                    };
                    info.Players.Add(targetPlayer);
                    if (info.Forces.Count > 0)
                        info.Forces[0].Players[targetPlayerSlot] = true;
                }

                foreach (var p in info.Players)
                {
                    if (p.Id == targetPlayerSlot)
                    {
                        p.Controller = PlayerController.User;
                    }
                    else if (p.Controller == PlayerController.User)
                    {
                        p.Controller = PlayerController.Computer;
                    }
                }

                using var outW3i = new MemoryStream();
                using (var bw = new BinaryWriter(outW3i, Encoding.UTF8, leaveOpen: true))
                    bw.Write(info);
                fileMap["war3map.w3i"] = outW3i.ToArray();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("TestMapRunner.RemapW3i", $"Could not remap war3map.w3i: {ex.Message}");
            }
        }

        // 2. Remap config() inside war3map.j / scripts\war3map.j
        foreach (var scriptKey in new[] { "war3map.j", @"scripts\war3map.j" })
        {
            if (fileMap.TryGetValue(scriptKey, out var scriptBytes))
            {
                var scriptText = Encoding.UTF8.GetString(scriptBytes);
                var updatedScript = RemapConfigFunctionForPlayer(scriptText, targetPlayerSlot);
                fileMap[scriptKey] = new UTF8Encoding(false).GetBytes(updatedScript);
            }
        }

        // 3. Repack temporary test MPQ
        var mpqFiles = fileMap
            .OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv =>
            {
                var f = MpqFile.New(new MemoryStream(kv.Value), kv.Key);
                f.CompressionType = MpqCompressionType.ZLib;
                f.TargetFlags = MpqFileFlags.Exists | MpqFileFlags.CompressedMulti;
                return f;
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

        using var outFs = new FileStream(destTestPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        if (hm3wHeader != null)
            outFs.Write(hm3wHeader, 0, hm3wHeader.Length);
        using var _ = MpqArchive.Create(outFs, mpqFiles, createOpts, leaveOpen: true);
    }

    public static string RemapConfigFunctionForPlayer(string jassScript, int targetPlayerSlot)
    {
        if (string.IsNullOrEmpty(jassScript) || targetPlayerSlot <= 0 || targetPlayerSlot > 11)
            return jassScript;

        var configMatch = Regex.Match(
            jassScript,
            @"(function\s+config\s+takes\s+nothing\s+returns\s+nothing\b)([\s\S]*?)(\bendfunction\b)");
        if (!configMatch.Success)
            return jassScript;

        string body = configMatch.Groups[2].Value;
        bool sawTargetController = false;
        bool sawTargetSlotState = false;

        // Rewrite SetPlayerController(Player(N), ...) inside config()
        body = Regex.Replace(
            body,
            @"(call\s+SetPlayerController\s*\(\s*Player\s*\(\s*(\d+)\s*\)\s*,\s*)(MAP_CONTROL_[A-Z_]+)(\s*\))",
            m =>
            {
                int pid = int.Parse(m.Groups[2].Value);
                string ctrl = m.Groups[3].Value;
                if (pid == targetPlayerSlot)
                {
                    sawTargetController = true;
                    return $"{m.Groups[1].Value}MAP_CONTROL_USER{m.Groups[4].Value}";
                }
                if (ctrl == "MAP_CONTROL_USER")
                {
                    return $"{m.Groups[1].Value}MAP_CONTROL_COMPUTER{m.Groups[4].Value}";
                }
                return m.Value;
            });

        // Ensure target slot state is PLAYING if present
        body = Regex.Replace(
            body,
            @"(call\s+SetPlayerSlotState\s*\(\s*Player\s*\(\s*(\d+)\s*\)\s*,\s*)(PLAYER_SLOT_STATE_[A-Z_]+)(\s*\))",
            m =>
            {
                int pid = int.Parse(m.Groups[2].Value);
                if (pid == targetPlayerSlot)
                {
                    sawTargetSlotState = true;
                    return $"{m.Groups[1].Value}PLAYER_SLOT_STATE_PLAYING{m.Groups[4].Value}";
                }
                return m.Value;
            });

        var extra = new StringBuilder();
        if (!sawTargetController)
            extra.AppendLine($"    call SetPlayerController(Player({targetPlayerSlot}), MAP_CONTROL_USER)");
        if (!sawTargetSlotState)
            extra.AppendLine($"    call SetPlayerSlotState(Player({targetPlayerSlot}), PLAYER_SLOT_STATE_PLAYING)");

        if (extra.Length > 0)
            body = body.TrimEnd() + "\r\n" + extra;

        return jassScript.Substring(0, configMatch.Index)
               + configMatch.Groups[1].Value
               + body
               + configMatch.Groups[3].Value
               + jassScript.Substring(configMatch.Index + configMatch.Length);
    }

    private static long FindMpqHeaderOffset(FileStream fs)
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

    private static List<string> DiscoverMpqFiles(MpqArchive archive)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "war3map.j", @"scripts\war3map.j", "war3map.w3i", "war3map.w3e",
            "war3map.wpm", "war3map.shd", "war3map.mmp", "war3map.doo",
            "war3mapUnits.doo", "war3map.w3r", "war3map.w3c", "war3map.w3s",
            "war3map.wtg", "war3map.wct", "war3map.wts", "war3map.imp",
            "war3map.w3u", "war3map.w3t", "war3map.w3b", "war3map.w3d",
            "war3map.w3a", "war3map.w3h", "war3map.w3q", "war3mapMap.blp",
            "war3mapPreview.tga", "war3mapMisc.txt", "war3mapSkin.txt", "war3mapExtra.txt"
        };

        if (archive.FileExists("(listfile)"))
        {
            using var s = archive.OpenFile("(listfile)");
            using var sr = new StreamReader(s);
            while (sr.ReadLine() is { } line)
            {
                var t = line.Trim();
                if (!string.IsNullOrEmpty(t))
                    set.Add(t);
            }
        }
        return set.ToList();
    }
}
