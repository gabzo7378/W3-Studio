using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using War3Net.IO.Mpq;

namespace W3Studio.Services;

/// <summary>
/// Clean, version-agnostic asset mount abstraction for Warcraft III base installations.
/// Encapsulates exact archive resolution so a future Version Switcher (e.g. 1.26a / 1.27b / 1.31 CASC / Reforged)
/// can plug in cleanly without changing map loading, SLK parsing, audio, or 3D rendering callers.
/// </summary>
public interface IWc3AssetMount : IDisposable
{
    string VersionId { get; }
    string RootDirectory { get; }
    IReadOnlyList<string> MountedArchives { get; }

    /// <summary>
    /// Checks whether a virtual path exists using direct archive hash lookup (never relies on (listfile)).
    /// </summary>
    bool FileExists(string virtualPath);

    /// <summary>
    /// Reads all bytes of a virtual asset honoring the version's exact archive override precedence.
    /// </summary>
    byte[]? ReadAllBytes(string virtualPath);

    /// <summary>
    /// Reads UTF-8/ANSI text of a virtual asset honoring the version's exact archive override precedence.
    /// </summary>
    string? ReadAllText(string virtualPath);

    /// <summary>
    /// Opens a read-only stream for a virtual asset. Caller owns disposal.
    /// </summary>
    Stream? OpenRead(string virtualPath);

    /// <summary>
    /// Reads an asset from a tileset sub-archive (&lt;letter&gt;.mpq inside war3.mpq / War3x.mpq) or direct virtual path.
    /// </summary>
    byte[]? ReadTilesetAsset(char tilesetCode, string relativePath);

    /// <summary>
    /// Enumerates known file paths from archive listfiles (for discovery UIs such as Sound/Model/Icon browsers).
    /// </summary>
    IEnumerable<string> EnumerateFiles(string? extensionFilter = null);
}

/// <summary>
/// Authentic Warcraft III: The Frozen Throne 1.27b MPQ mount chain:
/// war3.mpq &lt; War3Local.mpq &lt; War3x.mpq &lt; War3xlocal.mpq &lt; War3Patch.mpq.
/// Supports direct hash-table lookup without relying on (listfile), shadow copies when files are locked,
/// and nested tileset sub-archives (&lt;letter&gt;.mpq) in both war3.mpq and War3x.mpq.
/// </summary>
public sealed class Wc3Classic127bAssetMount : IWc3AssetMount
{
    /// <summary>
    /// Highest-precedence-first lookup order matching Warcraft III 1.27b's exact Blizzard VFS mount chain:
    /// war3.mpq &lt; War3Local.mpq &lt; War3x.mpq &lt; War3xlocal.mpq &lt; War3Patch.mpq.
    /// </summary>
    public static readonly string[] Official127bPriorityOrder =
    {
        "War3Patch.mpq",
        "War3xlocal.mpq",
        "War3x.mpq",
        "War3Local.mpq",
        "war3.mpq"
    };

    private readonly object _sync = new();
    private readonly List<(string Name, MpqArchive Archive)> _archives = new();
    private readonly Dictionary<char, List<MpqArchive>> _tilesetSubArchives = new();
    private readonly List<Stream> _ownedStreams = new();
    private bool _disposed;

    public string VersionId => "1.27b";
    public string RootDirectory { get; }
    public IReadOnlyList<string> MountedArchives { get; }

    public Wc3Classic127bAssetMount(string rootDirectory)
    {
        RootDirectory = rootDirectory ?? string.Empty;
        var mountedNames = new List<string>();

        if (!string.IsNullOrWhiteSpace(RootDirectory) && Directory.Exists(RootDirectory))
        {
            foreach (var mpqName in Official127bPriorityOrder)
            {
                string? fullPath = ResolveCaseInsensitiveFile(RootDirectory, mpqName);
                if (fullPath == null)
                    continue;

                var archive = TryOpenArchiveWithShadowFallback(fullPath, mpqName);
                if (archive != null)
                {
                    _archives.Add((Path.GetFileName(fullPath), archive));
                    mountedNames.Add(Path.GetFileName(fullPath));
                }
            }
        }

        MountedArchives = mountedNames;
    }

    public bool FileExists(string virtualPath)
    {
        string normalized = NormalizePath(virtualPath);
        if (string.IsNullOrEmpty(normalized))
            return false;

        lock (_sync)
        {
            ThrowIfDisposed();
            foreach (var (_, archive) in _archives)
            {
                if (ArchiveContainsDirect(archive, normalized))
                    return true;
            }
        }
        return false;
    }

    public byte[]? ReadAllBytes(string virtualPath)
    {
        string normalized = NormalizePath(virtualPath);
        if (string.IsNullOrEmpty(normalized))
            return null;

        lock (_sync)
        {
            ThrowIfDisposed();
            foreach (var (_, archive) in _archives)
            {
                var data = TryReadFromArchive(archive, normalized);
                if (data != null)
                    return data;
            }
        }
        return null;
    }

    public string? ReadAllText(string virtualPath)
    {
        var bytes = ReadAllBytes(virtualPath);
        if (bytes == null)
            return null;
        return DecodeWc3Text(bytes);
    }

    public Stream? OpenRead(string virtualPath)
    {
        var bytes = ReadAllBytes(virtualPath);
        return bytes != null ? new MemoryStream(bytes, writable: false) : null;
    }

    public byte[]? ReadTilesetAsset(char tilesetCode, string relativePath)
    {
        string normalized = NormalizePath(relativePath);
        if (string.IsNullOrEmpty(normalized))
            return null;

        char key = char.ToLowerInvariant(tilesetCode);

        lock (_sync)
        {
            ThrowIfDisposed();

            // 1. Direct override in top-level archives (War3Patch.mpq / War3x.mpq / war3.mpq)
            foreach (var (_, archive) in _archives)
            {
                var direct = TryReadFromArchive(archive, normalized);
                if (direct != null)
                    return direct;
            }

            // 2. Nested <letter>.mpq tileset sub-archive inside War3Patch/War3x/war3
            var subArchives = GetOrLoadTilesetSubArchivesLocked(key);
            foreach (var sub in subArchives)
            {
                var nested = TryReadFromArchive(sub, normalized);
                if (nested != null)
                    return nested;
            }
        }

        return null;
    }

    public IEnumerable<string> EnumerateFiles(string? extensionFilter = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<string>();
        string? ext = string.IsNullOrWhiteSpace(extensionFilter)
            ? null
            : (extensionFilter.StartsWith('.') ? extensionFilter : "." + extensionFilter);

        lock (_sync)
        {
            ThrowIfDisposed();
            foreach (var (_, archive) in _archives)
            {
                try
                {
                    if (!ArchiveContainsDirect(archive, "(listfile)"))
                        continue;

                    using var s = archive.OpenFile("(listfile)");
                    using var sr = new StreamReader(s);
                    while (sr.ReadLine() is { } line)
                    {
                        string p = line.Trim();
                        if (string.IsNullOrEmpty(p))
                            continue;
                        if (ext != null && !p.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (seen.Add(p))
                            results.Add(p);
                    }
                }
                catch
                {
                    // Archive has no readable listfile; direct lookup still works via hash table
                }
            }
        }

        return results;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;

            foreach (var list in _tilesetSubArchives.Values)
            {
                foreach (var sub in list)
                {
                    try { sub.Dispose(); } catch { }
                }
            }
            _tilesetSubArchives.Clear();

            foreach (var (_, archive) in _archives)
            {
                try { archive.Dispose(); } catch { }
            }
            _archives.Clear();

            foreach (var st in _ownedStreams)
            {
                try { st.Dispose(); } catch { }
            }
            _ownedStreams.Clear();
        }
    }

    private List<MpqArchive> GetOrLoadTilesetSubArchivesLocked(char lowerTileset)
    {
        if (_tilesetSubArchives.TryGetValue(lowerTileset, out var cached))
            return cached;

        var list = new List<MpqArchive>();
        string subName = $"{lowerTileset}.mpq";
        foreach (var (_, archive) in _archives)
        {
            var subBytes = TryReadFromArchive(archive, subName);
            if (subBytes == null || subBytes.Length < 32)
                continue;
            try
            {
                var ms = new MemoryStream(subBytes, writable: false);
                var subArchive = MpqArchive.Open(ms, false);
                _ownedStreams.Add(ms);
                list.Add(subArchive);
            }
            catch
            {
                // Ignore non-MPQ or unreadable sub-archive
            }
        }

        _tilesetSubArchives[lowerTileset] = list;
        return list;
    }

    private static bool ArchiveContainsDirect(MpqArchive archive, string normalizedPath)
    {
        try
        {
            // Register name directly into the archive's known-name lookup without requiring (listfile)
            archive.AddFileNames(normalizedPath);
            return archive.FileExists(normalizedPath);
        }
        catch
        {
            return false;
        }
    }

    private static byte[]? TryReadFromArchive(MpqArchive archive, string normalizedPath)
    {
        try
        {
            archive.AddFileNames(normalizedPath);
            if (!archive.FileExists(normalizedPath))
                return null;

            using var stream = archive.OpenFile(normalizedPath);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private MpqArchive? TryOpenArchiveWithShadowFallback(string fullPath, string mpqName)
    {
        try
        {
            var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            _ownedStreams.Add(fs);
            return MpqArchive.Open(fs, false);
        }
        catch
        {
            try
            {
                var shadowPath = Path.Combine(Path.GetTempPath(), $"w3studio_mount_{mpqName}");
                File.Copy(fullPath, shadowPath, overwrite: true);
                var fs = new FileStream(shadowPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                _ownedStreams.Add(fs);
                return MpqArchive.Open(fs, false);
            }
            catch
            {
                return null;
            }
        }
    }

    private static string? ResolveCaseInsensitiveFile(string dir, string fileName)
    {
        string direct = Path.Combine(dir, fileName);
        if (File.Exists(direct))
            return direct;

        try
        {
            return Directory.EnumerateFiles(dir)
                .FirstOrDefault(f => Path.GetFileName(f).Equals(fileName, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        return path.Trim().Replace('/', '\\').TrimStart('\\');
    }

    private static string DecodeWc3Text(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        return Encoding.UTF8.GetString(bytes);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(Wc3Classic127bAssetMount));
    }
}

/// <summary>
/// Central mount factory for Warcraft III installations.
/// </summary>
public static class Wc3AssetMountService
{
    public static IWc3AssetMount OpenMount(string warcraftDir, string versionProfile = "1.27b")
    {
        // Currently mounts classic 1.27b MPQs; future Version Switcher branches here by versionProfile
        return new Wc3Classic127bAssetMount(warcraftDir);
    }
}
