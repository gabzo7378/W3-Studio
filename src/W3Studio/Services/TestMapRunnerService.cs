using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;
using War3Net.Build.Extensions;
using War3Net.Build.Info;
using War3Net.IO.Mpq;
using W3Studio.Models;

namespace W3Studio.Services;

/// <summary>
/// Clean-room Warcraft III 1.27b Test Map runner (zero DLL injection / zero binary patching):
/// 1. Test as ANY Player (Player 1 Red .. Player 12 Brown) by rewriting only the temporary WorldEditTestMap copy
///    (HM3W header + war3map.w3i + war3map.j InitCustomPlayerSlots/InitCustomTeams/config) so targetPlayerSlot is
///    the sole MAP_CONTROL_USER slot with valid common.j/blizzard.j natives.
/// 2. True Multi-instance windowed launcher (2x..4x LAN): closes ONLY the "Warcraft III Game Application" named
///    Event kernel handle in each spawned war3.exe (identical to Sysinternals Handle) and isolates LAN port &amp;
///    player name in HKCU before restoring original registry values.
/// 3. One-click Close All Warcraft III Windows utility.
/// </summary>
public static class TestMapRunnerService
{
    public const string War3SingleInstanceEventName = "Warcraft III Game Application";
    private static int? _cachedEventObjectTypeIndex;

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
        int instanceCount = 1,
        IProgress<string>? progress = null)
    {
        if (!File.Exists(settings.War3ExePath))
            throw new FileNotFoundException($"No se encontró war3.exe en: {settings.War3ExePath}");
        if (!File.Exists(savedMapPath))
            throw new FileNotFoundException($"No se encontró el mapa guardado: {savedMapPath}");

        targetPlayerSlot = Math.Clamp(targetPlayerSlot, 0, 11);
        instanceCount = Math.Clamp(instanceCount, 1, 4);

        // Close stale test runs before starting a fresh run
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
            progress?.Report($"Preparando copia temporal para Jugador {targetPlayerSlot + 1}...");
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
                UseShellExecute = false
            };
            Process.Start(psi);
        }
        else
        {
            LaunchMultipleWar3Instances(settings, instanceCount, progress);
        }

        return destTestPath;
    }

    private static void LaunchMultipleWar3Instances(
        WorkspaceSettings settings,
        int instanceCount,
        IProgress<string>? progress)
    {
        string baseArgs = settings.TestCommandArgs;
        if (!baseArgs.Contains("-window", StringComparison.OrdinalIgnoreCase))
            baseArgs = ("-window " + baseArgs).Trim();

        // Save user's original WC3 LAN registry settings so we can isolate each instance's port & name cleanly
        var (hadOrigPort, origPort, hadOrigName, origName) = ReadWar3LanRegistry();
        string basePlayerName = string.IsNullOrWhiteSpace(origName) ? "Player" : origName.Trim();
        if (basePlayerName.Length > 12)
            basePlayerName = basePlayerName[..12].TrimEnd();

        try
        {
            for (int i = 0; i < instanceCount; i++)
            {
                progress?.Report($"Abriendo instancia {i + 1}/{instanceCount} de Warcraft III...");

                // Assign distinct LAN port (6112..6115) & distinct LAN nickname so instances can join each other
                WriteWar3LanRegistry(6112 + i, $"{basePlayerName} {i + 1}");

                var psi = new ProcessStartInfo
                {
                    FileName = settings.War3ExePath,
                    Arguments = baseArgs,
                    WorkingDirectory = settings.Warcraft3Dir,
                    UseShellExecute = false
                };

                var proc = Process.Start(psi);
                if (proc == null)
                    throw new InvalidOperationException($"No se pudo iniciar la instancia {i + 1} de war3.exe.");

                // Wait until Game.dll creates its single-instance Event handle and release it before launching the next window
                bool released = WaitAndReleaseNamedEvent(proc, War3SingleInstanceEventName, timeoutMs: 10_000);
                if (!released && i < instanceCount - 1)
                {
                    AppLogger.Warn("TestMapRunner.MultiInstance",
                        $"No se encontró el evento '{War3SingleInstanceEventName}' en PID {proc.Id}; intentando liberar en todos los procesos war3.");
                    ReleaseSingleInstanceEventAcrossAllWar3();
                }

                // Small pause so Game.dll finishes reading HKCU LAN port/name before we update registry for instance i+1
                Thread.Sleep(i < instanceCount - 1 ? 350 : 900);
            }
        }
        finally
        {
            RestoreWar3LanRegistry(hadOrigPort, origPort, hadOrigName, origName);
        }
    }

    private static (bool HadPort, int Port, bool HadName, string Name) ReadWar3LanRegistry()
    {
        bool hadPort = false;
        int port = 6112;
        bool hadName = false;
        string name = string.Empty;
        try
        {
            using var gameplayKey = Registry.CurrentUser.OpenSubKey(@"Software\Blizzard Entertainment\Warcraft III\Gameplay");
            if (gameplayKey?.GetValue("netgameport") is int pVal)
            {
                hadPort = true;
                port = pVal;
            }
            using var stringKey = Registry.CurrentUser.OpenSubKey(@"Software\Blizzard Entertainment\Warcraft III\String");
            if (stringKey?.GetValue("userlocal") is string sVal)
            {
                hadName = true;
                name = sVal;
            }
        }
        catch
        {
            // Ignore registry read issues
        }
        return (hadPort, port, hadName, name);
    }

    private static void WriteWar3LanRegistry(int port, string playerName)
    {
        try
        {
            using var gameplayKey = Registry.CurrentUser.CreateSubKey(@"Software\Blizzard Entertainment\Warcraft III\Gameplay");
            gameplayKey?.SetValue("netgameport", port, RegistryValueKind.DWord);

            using var stringKey = Registry.CurrentUser.CreateSubKey(@"Software\Blizzard Entertainment\Warcraft III\String");
            stringKey?.SetValue("userlocal", playerName, RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("TestMapRunner.Registry", $"No se pudo escribir configuración LAN temporal: {ex.Message}");
        }
    }

    private static void RestoreWar3LanRegistry(bool hadPort, int origPort, bool hadName, string origName)
    {
        try
        {
            if (hadPort)
            {
                using var gameplayKey = Registry.CurrentUser.CreateSubKey(@"Software\Blizzard Entertainment\Warcraft III\Gameplay");
                gameplayKey?.SetValue("netgameport", origPort, RegistryValueKind.DWord);
            }
            if (hadName)
            {
                using var stringKey = Registry.CurrentUser.CreateSubKey(@"Software\Blizzard Entertainment\Warcraft III\String");
                stringKey?.SetValue("userlocal", origName, RegistryValueKind.String);
            }
        }
        catch
        {
            // Ignore restore failure
        }
    }

    private static bool WaitAndReleaseNamedEvent(Process proc, string eventName, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (proc.HasExited)
                return false;

            if (ReleaseNamedEventHandleInProcess(proc.Id, eventName))
                return true;

            Thread.Sleep(120);
        }
        return false;
    }

    public static int ReleaseSingleInstanceEventAcrossAllWar3()
    {
        int releasedCount = 0;
        foreach (var procName in new[] { "war3", "Frozen Throne", "Warcraft III" })
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    if (ReleaseNamedEventHandleInProcess(p.Id, War3SingleInstanceEventName))
                        releasedCount++;
                }
            }
            catch
            {
                // Ignore
            }
        }
        return releasedCount;
    }

    /// <summary>
    /// Cleanly locates and closes a single named kernel Event handle inside <paramref name="targetPid"/>
    /// (filtering strictly by the dynamically discovered Event ObjectTypeIndex so NtQueryObject never touches
    /// blocking Pipe/File handles and never deadlocks).
    /// </summary>
    public static bool ReleaseNamedEventHandleInProcess(int targetPid, string eventNameSuffix)
    {
        if (targetPid <= 0 || string.IsNullOrWhiteSpace(eventNameSuffix))
            return false;

        int? eventTypeIndex = _cachedEventObjectTypeIndex ??= DiscoverEventObjectTypeIndex();
        if (!eventTypeIndex.HasValue)
            return false;

        if (!TryQueryExtendedHandles(out var handles))
            return false;

        IntPtr hTargetProc = OpenProcess(PROCESS_DUP_HANDLE, false, (uint)targetPid);
        if (hTargetProc == IntPtr.Zero)
            return false;

        string suffixBackslash = "\\" + eventNameSuffix.TrimStart('\\');
        IntPtr currentProc = GetCurrentProcess();
        bool closedAny = false;

        try
        {
            foreach (var h in handles)
            {
                if ((int)h.UniqueProcessId != targetPid)
                    continue;
                if (h.ObjectTypeIndex != eventTypeIndex.Value)
                    continue;

                if (!DuplicateHandle(hTargetProc, h.HandleValue, currentProc, out IntPtr hDup, 0, false, DUPLICATE_SAME_ACCESS))
                    continue;

                string? objName = null;
                try
                {
                    objName = QueryKernelObjectName(hDup);
                }
                finally
                {
                    CloseHandle(hDup);
                }

                if (!string.IsNullOrEmpty(objName) &&
                    (objName.EndsWith(suffixBackslash, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(objName, eventNameSuffix, StringComparison.OrdinalIgnoreCase)))
                {
                    // Close ONLY this specific Event handle in the target process
                    if (DuplicateHandle(hTargetProc, h.HandleValue, IntPtr.Zero, out _, 0, false, DUPLICATE_CLOSE_SOURCE))
                    {
                        closedAny = true;
                    }
                }
            }
        }
        finally
        {
            CloseHandle(hTargetProc);
        }

        return closedAny;
    }

    private static int? DiscoverEventObjectTypeIndex()
    {
        using var probe = new EventWaitHandle(false, EventResetMode.ManualReset);
        IntPtr probeHandle = probe.SafeWaitHandle.DangerousGetHandle();
        int myPid = Environment.ProcessId;

        if (!TryQueryExtendedHandles(out var freshHandles))
            return null;

        foreach (var h in freshHandles)
        {
            if ((int)h.UniqueProcessId == myPid && h.HandleValue == probeHandle)
                return h.ObjectTypeIndex;
        }
        return null;
    }

    private static bool TryQueryExtendedHandles(out List<SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX> result)
    {
        result = new List<SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>();
        int bufSize = 1024 * 1024; // 1 MB initial
        IntPtr buffer = IntPtr.Zero;

        try
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                buffer = Marshal.AllocHGlobal(bufSize);
                uint status = NtQuerySystemInformation(SystemExtendedHandleInformation, buffer, bufSize, out int needed);
                if (status == STATUS_INFO_LENGTH_MISMATCH)
                {
                    Marshal.FreeHGlobal(buffer);
                    buffer = IntPtr.Zero;
                    bufSize = Math.Max(bufSize * 2, needed + 65536);
                    continue;
                }
                if (status != 0)
                    return false;

                long count = Marshal.ReadIntPtr(buffer).ToInt64();
                int entrySize = Marshal.SizeOf<SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>();
                IntPtr cursor = IntPtr.Add(buffer, IntPtr.Size * 2);

                result.Capacity = (int)Math.Min(count, 500_000);
                for (long i = 0; i < count; i++)
                {
                    var entry = Marshal.PtrToStructure<SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>(cursor);
                    result.Add(entry);
                    cursor = IntPtr.Add(cursor, entrySize);
                }
                return true;
            }
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                Marshal.FreeHGlobal(buffer);
        }
        return false;
    }

    private static string? QueryKernelObjectName(IntPtr handle)
    {
        int bufSize = 1024;
        IntPtr buffer = Marshal.AllocHGlobal(bufSize);
        try
        {
            uint status = NtQueryObject(handle, ObjectNameInformation, buffer, bufSize, out int needed);
            if (status == STATUS_INFO_LENGTH_MISMATCH && needed > bufSize && needed < 65536)
            {
                Marshal.FreeHGlobal(buffer);
                bufSize = needed + 64;
                buffer = Marshal.AllocHGlobal(bufSize);
                status = NtQueryObject(handle, ObjectNameInformation, buffer, bufSize, out _);
            }
            if (status != 0)
                return null;

            var uni = Marshal.PtrToStructure<UNICODE_STRING>(buffer);
            if (uni.Length == 0 || uni.Buffer == IntPtr.Zero)
                return null;

            return Marshal.PtrToStringUni(uni.Buffer, uni.Length / 2);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // =========================================================================
    // Player 1..12 Remapping for Single-Player Test Mode (-loadfile)
    // =========================================================================

    /// <summary>
    /// Creates a temporary test-only MPQ copy where <paramref name="targetPlayerSlot"/> (0..11) is the sole
    /// human User slot in HM3W header, war3map.w3i, and war3map.j (InitCustomPlayerSlots, InitCustomTeams, config),
    /// while other User slots become Computer so preplaced units, triggers, alliances, and Player(N) references stay intact.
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

        // 1. Remap war3map.w3i Player controllers & MapFlags for single-player -loadfile
        if (fileMap.TryGetValue("war3map.w3i", out var w3iBytes))
        {
            try
            {
                using var br = new BinaryReader(new MemoryStream(w3iBytes));
                var info = br.ReadMapInfo();

                // Clear MeleeMap ONLY in the temporary test copy so WC3 -loadfile respects fixed Custom Forces
                // and assigns the human player to targetPlayerSlot instead of forcing Player 0!
                info.MapFlags &= ~MapFlags.MeleeMap;
                info.MapFlags |= MapFlags.UseCustomForces | MapFlags.FixedPlayerSettingsForCustomForces;

                var existingIds = info.Players.Select(p => p.Id).ToHashSet();
                var baseStartPos = info.Players.FirstOrDefault()?.StartPosition ?? System.Numerics.Vector2.Zero;

                var targetPlayer = info.Players.FirstOrDefault(p => p.Id == targetPlayerSlot);
                if (targetPlayer == null)
                {
                    targetPlayer = new PlayerData
                    {
                        Id = targetPlayerSlot,
                        Name = $"Player {targetPlayerSlot + 1}",
                        Controller = PlayerController.User,
                        Race = PlayerRace.Human,
                        StartPosition = baseStartPos,
                        Flags = PlayerFlags.FixedStartPosition
                    };
                    info.Players.Add(targetPlayer);
                    existingIds.Add(targetPlayerSlot);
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

                // Ensure Forces include targetPlayerSlot (otherwise WC3 ignores the slot in Custom Forces mode)
                if (info.Forces.Count == 0)
                {
                    var f0 = new ForceData
                    {
                        Name = "Force 1",
                        Flags = (ForceFlags)0,
                    };
                    foreach (var p in info.Players)
                        f0.Players[p.Id] = true;
                    info.Forces.Add(f0);
                }
                else
                {
                    bool inAnyForce = info.Forces.Any(f => f.Players[targetPlayerSlot]);
                    if (!inAnyForce)
                        info.Forces[0].Players[targetPlayerSlot] = true;
                }

                using var outW3i = new MemoryStream();
                using (var bw = new BinaryWriter(outW3i, Encoding.UTF8, leaveOpen: true))
                    bw.Write(info);
                fileMap["war3map.w3i"] = outW3i.ToArray();

                // Also sync HM3W 512-byte header flags & max player count
                if (hm3wHeader != null)
                {
                    UpdateHm3wFlagsAndMaxPlayers(hm3wHeader, (int)info.MapFlags, Math.Max(info.Players.Count, targetPlayerSlot + 1));
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("TestMapRunner.RemapW3i", $"Could not remap war3map.w3i: {ex.Message}");
            }
        }

        // 2. Remap InitCustomPlayerSlots(), InitCustomTeams(), and config() inside war3map.j / scripts\war3map.j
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

    private static void UpdateHm3wFlagsAndMaxPlayers(byte[] hm3w, int mapFlags, int minMaxPlayers)
    {
        if (hm3w.Length < 512) return;
        int pos = 8;
        while (pos < 480 && hm3w[pos] != 0)
            pos++;
        if (pos + 9 >= 512) return;

        int flagsOffset = pos + 1;
        int maxPlayersOffset = pos + 5;
        Buffer.BlockCopy(BitConverter.GetBytes(mapFlags), 0, hm3w, flagsOffset, 4);
        int curMax = BitConverter.ToInt32(hm3w, maxPlayersOffset);
        if (curMax < minMaxPlayers)
            Buffer.BlockCopy(BitConverter.GetBytes(minMaxPlayers), 0, hm3w, maxPlayersOffset, 4);
    }

    /// <summary>
    /// Rewrites InitCustomPlayerSlots(), InitCustomTeams(), and config() in war3map.j so
    /// <paramref name="targetPlayerSlot"/> (1..11) is the sole MAP_CONTROL_USER slot using ONLY
    /// authentic Warcraft III common.j / blizzard.j functions.
    /// </summary>
    public static string RemapConfigFunctionForPlayer(string jassScript, int targetPlayerSlot)
    {
        if (string.IsNullOrEmpty(jassScript) || targetPlayerSlot <= 0 || targetPlayerSlot > 11)
            return jassScript;

        string script = jassScript;
        bool sawTargetControllerAnywhere = false;
        bool sawTargetSlotAvailable = false;

        // Helper to rewrite SetPlayerController(Player(N), ...) inside a function body
        string RewriteControllers(string body) => Regex.Replace(
            body,
            @"(call\s+SetPlayerController\s*\(\s*Player\s*\(\s*(\d+)\s*\)\s*,\s*)(MAP_CONTROL_[A-Z_]+)(\s*\))",
            m =>
            {
                int pid = int.Parse(m.Groups[2].Value);
                string ctrl = m.Groups[3].Value;
                if (pid == targetPlayerSlot)
                {
                    sawTargetControllerAnywhere = true;
                    return $"{m.Groups[1].Value}MAP_CONTROL_USER{m.Groups[4].Value}";
                }
                if (ctrl == "MAP_CONTROL_USER")
                {
                    return $"{m.Groups[1].Value}MAP_CONTROL_COMPUTER{m.Groups[4].Value}";
                }
                return m.Value;
            });

        // 1. Rewrite function InitCustomPlayerSlots (where World Editor actually puts SetPlayerController!)
        var initSlotsMatch = Regex.Match(
            script,
            @"(function\s+InitCustomPlayerSlots\s+takes\s+nothing\s+returns\s+nothing\b)([\s\S]*?)(\bendfunction\b)");
        if (initSlotsMatch.Success)
        {
            string body = RewriteControllers(initSlotsMatch.Groups[2].Value);
            if (!sawTargetControllerAnywhere)
            {
                var addSlot = new StringBuilder();
                addSlot.AppendLine();
                addSlot.AppendLine($"    // W3Studio Test Player {targetPlayerSlot + 1}");
                addSlot.AppendLine($"    call SetPlayerStartLocation( Player({targetPlayerSlot}), {targetPlayerSlot} )");
                addSlot.AppendLine($"    call SetPlayerColor( Player({targetPlayerSlot}), ConvertPlayerColor({targetPlayerSlot}) )");
                addSlot.AppendLine($"    call SetPlayerRacePreference( Player({targetPlayerSlot}), RACE_PREF_HUMAN )");
                addSlot.AppendLine($"    call SetPlayerRaceSelectable( Player({targetPlayerSlot}), true )");
                addSlot.AppendLine($"    call SetPlayerController( Player({targetPlayerSlot}), MAP_CONTROL_USER )");
                body = body.TrimEnd() + "\r\n" + addSlot;
                sawTargetControllerAnywhere = true;
            }
            script = script[..initSlotsMatch.Index]
                     + initSlotsMatch.Groups[1].Value + body + initSlotsMatch.Groups[3].Value
                     + script[(initSlotsMatch.Index + initSlotsMatch.Length)..];
        }

        // 2. Ensure targetPlayerSlot has a team in function InitCustomTeams (if present)
        var initTeamsMatch = Regex.Match(
            script,
            @"(function\s+InitCustomTeams\s+takes\s+nothing\s+returns\s+nothing\b)([\s\S]*?)(\bendfunction\b)");
        if (initTeamsMatch.Success)
        {
            string tBody = initTeamsMatch.Groups[2].Value;
            if (!Regex.IsMatch(tBody, $@"SetPlayerTeam\s*\(\s*Player\s*\(\s*{targetPlayerSlot}\s*\)"))
            {
                tBody = tBody.TrimEnd() + $"\r\n    call SetPlayerTeam( Player({targetPlayerSlot}), 0 )\r\n";
                script = script[..initTeamsMatch.Index]
                         + initTeamsMatch.Groups[1].Value + tBody + initTeamsMatch.Groups[3].Value
                         + script[(initTeamsMatch.Index + initTeamsMatch.Length)..];
            }
        }

        // 3. Rewrite function config()
        var configMatch = Regex.Match(
            script,
            @"(function\s+config\s+takes\s+nothing\s+returns\s+nothing\b)([\s\S]*?)(\bendfunction\b)");
        if (!configMatch.Success)
            return script;

        string cfgBody = RewriteControllers(configMatch.Groups[2].Value);

        // 3a. Bump SetPlayers(N) so targetPlayerSlot is in range (0..N-1)
        cfgBody = Regex.Replace(
            cfgBody,
            @"(call\s+SetPlayers\s*\(\s*)(\d+)(\s*\))",
            m =>
            {
                int cur = int.Parse(m.Groups[2].Value);
                int needed = Math.Max(cur, targetPlayerSlot + 1);
                return $"{m.Groups[1].Value}{needed}{m.Groups[3].Value}";
            });

        // 3b. Ensure DefineStartLocation(targetPlayerSlot, x, y) exists if we added a start loc for targetPlayerSlot
        bool hasTargetStartLoc = Regex.IsMatch(cfgBody, $@"DefineStartLocation\s*\(\s*{targetPlayerSlot}\s*,");
        if (!hasTargetStartLoc)
        {
            var loc0 = Regex.Match(cfgBody, @"call\s+DefineStartLocation\s*\(\s*0\s*,\s*([^,]+),\s*([^)]+)\)");
            string xStr = loc0.Success ? loc0.Groups[1].Value.Trim() : "0.0";
            string yStr = loc0.Success ? loc0.Groups[2].Value.Trim() : "0.0";

            var lastLocMatches = Regex.Matches(cfgBody, @"call\s+DefineStartLocation\s*\([^\n]+\)");
            if (lastLocMatches.Count > 0)
            {
                var last = lastLocMatches[^1];
                int insPos = last.Index + last.Length;
                cfgBody = cfgBody.Insert(insPos, $"\r\n    call DefineStartLocation( {targetPlayerSlot}, {xStr}, {yStr} )");
            }
        }

        // 3c. Rewrite SetPlayerSlotAvailable(Player(N), MAP_CONTROL_...) inside config()
        bool hadAnySlotAvailable = false;
        cfgBody = Regex.Replace(
            cfgBody,
            @"(call\s+SetPlayerSlotAvailable\s*\(\s*Player\s*\(\s*(\d+)\s*\)\s*,\s*)(MAP_CONTROL_[A-Z_]+)(\s*\))",
            m =>
            {
                hadAnySlotAvailable = true;
                int pid = int.Parse(m.Groups[2].Value);
                string ctrl = m.Groups[3].Value;
                if (pid == targetPlayerSlot)
                {
                    sawTargetSlotAvailable = true;
                    return $"{m.Groups[1].Value}MAP_CONTROL_USER{m.Groups[4].Value}";
                }
                if (ctrl == "MAP_CONTROL_USER")
                {
                    return $"{m.Groups[1].Value}MAP_CONTROL_COMPUTER{m.Groups[4].Value}";
                }
                return m.Value;
            });

        // 3d. If config() uses SetPlayerSlotAvailable (or needs targetPlayerSlot added), add valid blizzard.j call
        var extra = new StringBuilder();
        if (!sawTargetControllerAnywhere)
        {
            extra.AppendLine($"    call SetPlayerStartLocation( Player({targetPlayerSlot}), {targetPlayerSlot} )");
            extra.AppendLine($"    call SetPlayerColor( Player({targetPlayerSlot}), ConvertPlayerColor({targetPlayerSlot}) )");
            extra.AppendLine($"    call SetPlayerController( Player({targetPlayerSlot}), MAP_CONTROL_USER )");
        }
        if (hadAnySlotAvailable && !sawTargetSlotAvailable)
        {
            extra.AppendLine($"    call SetPlayerSlotAvailable( Player({targetPlayerSlot}), MAP_CONTROL_USER )");
        }

        if (extra.Length > 0)
        {
            var genericMatch = Regex.Match(cfgBody, @"\r?\n?[ \t]*call\s+InitGenericPlayerSlots\s*\(\s*\)");
            if (genericMatch.Success)
            {
                cfgBody = cfgBody.Insert(genericMatch.Index, "\r\n" + extra.ToString().TrimEnd());
            }
            else
            {
                cfgBody = cfgBody.TrimEnd() + "\r\n" + extra;
            }
        }

        return script[..configMatch.Index]
               + configMatch.Groups[1].Value + cfgBody + configMatch.Groups[3].Value
               + script[(configMatch.Index + configMatch.Length)..];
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

    // =========================================================================
    // Win32 / NT P/Invoke for clean Event handle closure (zero DLL injection)
    // =========================================================================
    private const int SystemExtendedHandleInformation = 64;
    private const int ObjectNameInformation = 1;
    private const uint STATUS_INFO_LENGTH_MISMATCH = 0xC0000004;
    private const uint PROCESS_DUP_HANDLE = 0x0040;
    private const uint DUPLICATE_CLOSE_SOURCE = 0x00000001;
    private const uint DUPLICATE_SAME_ACCESS = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX
    {
        public IntPtr Object;
        public IntPtr UniqueProcessId;
        public IntPtr HandleValue;
        public uint GrantedAccess;
        public ushort CreatorBackTraceIndex;
        public ushort ObjectTypeIndex;
        public uint HandleAttributes;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [DllImport("ntdll.dll")]
    private static extern uint NtQuerySystemInformation(
        int SystemInformationClass,
        IntPtr SystemInformation,
        int SystemInformationLength,
        out int ReturnLength);

    [DllImport("ntdll.dll")]
    private static extern uint NtQueryObject(
        IntPtr Handle,
        int ObjectInformationClass,
        IntPtr ObjectInformation,
        int ObjectInformationLength,
        out int ReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(
        IntPtr hSourceProcessHandle,
        IntPtr hSourceHandle,
        IntPtr hTargetProcessHandle,
        out IntPtr lpTargetHandle,
        uint dwDesiredAccess,
        bool bInheritHandle,
        uint dwOptions);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
