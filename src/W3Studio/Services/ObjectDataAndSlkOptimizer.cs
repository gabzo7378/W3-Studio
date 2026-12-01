using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using War3Net.Build.Extensions;
using War3Net.Build.Object;
using War3Net.IO.Mpq;
using W3Studio.Models;

namespace W3Studio.Services;

public sealed record ObjectDataOptStats(
    int InlinedStrings,
    int EmptyObjectsRemoved,
    int FilesUpdated);

public sealed record SlkCompileStats(
    int FieldsMigrated,
    int CustomRowsCreated,
    int SlkTablesWritten,
    string? SkipReason = null);

/// <summary>
/// Optimizes Warcraft III binary Object Data (.w3u/.w3t/.w3b/.w3d/.w3a/.w3h/.w3q):
/// 1. Inlines TRIGSTR_xxx values from war3map.wts directly into binary object string fields & prunes empty base-object records.
/// 2. Optionally compiles eligible Unit & Item fields into native WC3 SLK tables (Units\UnitData.slk, UnitBalance.slk,
///    UnitWeapons.slk, UnitUI.slk, UnitAbilities.slk, ItemData.slk) for significantly faster in-game map loading,
///    preserving all base rows and skipping unsafe text formats (leading digit/minus/dot/quotes/newlines) for 100% 1.27b safety.
/// </summary>
public static class ObjectDataAndSlkOptimizer
{
    private static readonly Regex TrigStrExactRegex = new(@"^TRIGSTR_(\d+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] UnitSlkNames =
    {
        "UnitData", "UnitBalance", "UnitWeapons", "UnitUI", "UnitAbilities"
    };

    private static readonly Dictionary<string, string> SlkNameToMpqPath = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UnitData"] = @"Units\UnitData.slk",
        ["UnitBalance"] = @"Units\UnitBalance.slk",
        ["UnitWeapons"] = @"Units\UnitWeapons.slk",
        ["UnitUI"] = @"Units\UnitUI.slk",
        ["UnitAbilities"] = @"Units\UnitAbilities.slk",
        ["ItemData"] = @"Units\ItemData.slk"
    };

    public static ObjectDataOptStats InlineWtsAndCleanObjectData(
        Dictionary<string, byte[]> fileMap,
        Dictionary<int, string> wtsDict)
    {
        int inlined = 0;
        int emptyRemoved = 0;
        int filesUpdated = 0;

        ProcessSimpleFile<UnitObjectData>(fileMap, "war3map.w3u",
            br => br.ReadUnitObjectData(),
            (bw, d) => bw.Write(d),
            d => d.BaseUnits,
            d => d.NewUnits,
            wtsDict, ref inlined, ref emptyRemoved, ref filesUpdated);

        ProcessSimpleFile<ItemObjectData>(fileMap, "war3map.w3t",
            br => br.ReadItemObjectData(),
            (bw, d) => bw.Write(d),
            d => d.BaseItems,
            d => d.NewItems,
            wtsDict, ref inlined, ref emptyRemoved, ref filesUpdated);

        ProcessSimpleFile<DestructableObjectData>(fileMap, "war3map.w3b",
            br => br.ReadDestructableObjectData(),
            (bw, d) => bw.Write(d),
            d => d.BaseDestructables,
            d => d.NewDestructables,
            wtsDict, ref inlined, ref emptyRemoved, ref filesUpdated);

        ProcessSimpleFile<BuffObjectData>(fileMap, "war3map.w3h",
            br => br.ReadBuffObjectData(),
            (bw, d) => bw.Write(d),
            d => d.BaseBuffs,
            d => d.NewBuffs,
            wtsDict, ref inlined, ref emptyRemoved, ref filesUpdated);

        ProcessVariationFile<DoodadObjectData>(fileMap, "war3map.w3d",
            br => br.ReadDoodadObjectData(),
            (bw, d) => bw.Write(d),
            d => d.BaseDoodads,
            d => d.NewDoodads,
            wtsDict, ref inlined, ref emptyRemoved, ref filesUpdated);

        ProcessLevelFile<AbilityObjectData>(fileMap, "war3map.w3a",
            br => br.ReadAbilityObjectData(),
            (bw, d) => bw.Write(d),
            d => d.BaseAbilities,
            d => d.NewAbilities,
            wtsDict, ref inlined, ref emptyRemoved, ref filesUpdated);

        ProcessLevelFile<UpgradeObjectData>(fileMap, "war3map.w3q",
            br => br.ReadUpgradeObjectData(),
            (bw, d) => bw.Write(d),
            d => d.BaseUpgrades,
            d => d.NewUpgrades,
            wtsDict, ref inlined, ref emptyRemoved, ref filesUpdated);

        return new ObjectDataOptStats(inlined, emptyRemoved, filesUpdated);
    }

    private static void ProcessSimpleFile<T>(
        Dictionary<string, byte[]> fileMap,
        string fileName,
        Func<BinaryReader, T> reader,
        Action<BinaryWriter, T> writer,
        Func<T, List<SimpleObjectModification>> getBase,
        Func<T, List<SimpleObjectModification>> getNew,
        Dictionary<int, string> wtsDict,
        ref int inlined,
        ref int emptyRemoved,
        ref int filesUpdated)
    {
        if (!fileMap.TryGetValue(fileName, out var raw))
            return;

        try
        {
            using var br = new BinaryReader(new MemoryStream(raw));
            var data = reader(br);
            var baseList = getBase(data);
            var newList = getNew(data);
            bool modified = false;

            if (wtsDict.Count > 0)
            {
                foreach (var obj in baseList.Concat(newList))
                {
                    foreach (var mod in obj.Modifications)
                    {
                        if (mod.Type == ObjectDataType.String && mod.Value is string s)
                        {
                            var m = TrigStrExactRegex.Match(s.Trim());
                            if (m.Success && int.TryParse(m.Groups[1].Value, out int id) &&
                                wtsDict.TryGetValue(id, out var resolved) &&
                                resolved.Length <= 1024 && !resolved.Contains('\0'))
                            {
                                mod.Value = resolved;
                                inlined++;
                                modified = true;
                            }
                        }
                    }
                }
            }

            int removedHere = baseList.RemoveAll(o => o.Modifications.Count == 0);
            if (removedHere > 0)
            {
                emptyRemoved += removedHere;
                modified = true;
            }

            if (modified)
            {
                using var ms = new MemoryStream();
                using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                    writer(bw, data);
                fileMap[fileName] = ms.ToArray();
                filesUpdated++;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ObjectDataOptimizer", $"Skipped '{fileName}': {ex.Message}");
        }
    }

    private static void ProcessLevelFile<T>(
        Dictionary<string, byte[]> fileMap,
        string fileName,
        Func<BinaryReader, T> reader,
        Action<BinaryWriter, T> writer,
        Func<T, List<LevelObjectModification>> getBase,
        Func<T, List<LevelObjectModification>> getNew,
        Dictionary<int, string> wtsDict,
        ref int inlined,
        ref int emptyRemoved,
        ref int filesUpdated)
    {
        if (!fileMap.TryGetValue(fileName, out var raw))
            return;

        try
        {
            using var br = new BinaryReader(new MemoryStream(raw));
            var data = reader(br);
            var baseList = getBase(data);
            var newList = getNew(data);
            bool modified = false;

            if (wtsDict.Count > 0)
            {
                foreach (var obj in baseList.Concat(newList))
                {
                    foreach (var mod in obj.Modifications)
                    {
                        if (mod.Type == ObjectDataType.String && mod.Value is string s)
                        {
                            var m = TrigStrExactRegex.Match(s.Trim());
                            if (m.Success && int.TryParse(m.Groups[1].Value, out int id) &&
                                wtsDict.TryGetValue(id, out var resolved) &&
                                resolved.Length <= 1024 && !resolved.Contains('\0'))
                            {
                                mod.Value = resolved;
                                inlined++;
                                modified = true;
                            }
                        }
                    }
                }
            }

            int removedHere = baseList.RemoveAll(o => o.Modifications.Count == 0);
            if (removedHere > 0)
            {
                emptyRemoved += removedHere;
                modified = true;
            }

            if (modified)
            {
                using var ms = new MemoryStream();
                using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                    writer(bw, data);
                fileMap[fileName] = ms.ToArray();
                filesUpdated++;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ObjectDataOptimizer", $"Skipped '{fileName}': {ex.Message}");
        }
    }

    private static void ProcessVariationFile<T>(
        Dictionary<string, byte[]> fileMap,
        string fileName,
        Func<BinaryReader, T> reader,
        Action<BinaryWriter, T> writer,
        Func<T, List<VariationObjectModification>> getBase,
        Func<T, List<VariationObjectModification>> getNew,
        Dictionary<int, string> wtsDict,
        ref int inlined,
        ref int emptyRemoved,
        ref int filesUpdated)
    {
        if (!fileMap.TryGetValue(fileName, out var raw))
            return;

        try
        {
            using var br = new BinaryReader(new MemoryStream(raw));
            var data = reader(br);
            var baseList = getBase(data);
            var newList = getNew(data);
            bool modified = false;

            if (wtsDict.Count > 0)
            {
                foreach (var obj in baseList.Concat(newList))
                {
                    foreach (var mod in obj.Modifications)
                    {
                        if (mod.Type == ObjectDataType.String && mod.Value is string s)
                        {
                            var m = TrigStrExactRegex.Match(s.Trim());
                            if (m.Success && int.TryParse(m.Groups[1].Value, out int id) &&
                                wtsDict.TryGetValue(id, out var resolved) &&
                                resolved.Length <= 1024 && !resolved.Contains('\0'))
                            {
                                mod.Value = resolved;
                                inlined++;
                                modified = true;
                            }
                        }
                    }
                }
            }

            int removedHere = baseList.RemoveAll(o => o.Modifications.Count == 0);
            if (removedHere > 0)
            {
                emptyRemoved += removedHere;
                modified = true;
            }

            if (modified)
            {
                using var ms = new MemoryStream();
                using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                    writer(bw, data);
                fileMap[fileName] = ms.ToArray();
                filesUpdated++;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ObjectDataOptimizer", $"Skipped '{fileName}': {ex.Message}");
        }
    }

    public static SlkCompileStats CompileUnitsAndItemsToSlk(
        Dictionary<string, byte[]> fileMap,
        WorkspaceSettings settings)
    {
        bool hasW3u = fileMap.ContainsKey("war3map.w3u");
        bool hasW3t = fileMap.ContainsKey("war3map.w3t");
        if (!hasW3u && !hasW3t)
            return new SlkCompileStats(0, 0, 0, "El mapa no tiene modificaciones de unidades (.w3u) ni objetos (.w3t).");

        // Avoid clobbering maps that already bundle custom SLK tables
        foreach (var slkPath in SlkNameToMpqPath.Values)
        {
            if (fileMap.ContainsKey(slkPath))
                return new SlkCompileStats(0, 0, 0, $"El mapa ya incluye '{slkPath}' personalizado; SLK omitido para no sobrescribirlo.");
        }

        // Load UnitMetaData.slk from user's WC3 1.27b MPQs
        var metaBytes = ReadFromWc3Mpqs(settings, @"Units\UnitMetaData.slk");
        if (metaBytes == null)
            return new SlkCompileStats(0, 0, 0, "No se encontraron los MPQ base de Warcraft III (Units\\UnitMetaData.slk) para compilación SLK.");

        var metaMap = ParseFieldMetaMap(metaBytes);
        if (metaMap.Count == 0)
            return new SlkCompileStats(0, 0, 0, "UnitMetaData.slk vacío o no reconocido.");

        int fieldsMigrated = 0;
        int customRowsCreated = 0;
        var loadedTables = new Dictionary<string, SimpleSlkTable>(StringComparer.OrdinalIgnoreCase);
        var dirtyTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        SimpleSlkTable? GetTable(string slkName)
        {
            if (loadedTables.TryGetValue(slkName, out var cached))
                return cached;
            if (!SlkNameToMpqPath.TryGetValue(slkName, out var mpqPath))
                return null;
            var raw = ReadFromWc3Mpqs(settings, mpqPath);
            if (raw == null)
                return null;
            var parsed = SimpleSlkTable.Parse(raw);
            if (parsed != null)
                loadedTables[slkName] = parsed;
            return parsed;
        }

        // 1. Migrate Units (war3map.w3u) -> UnitData / UnitBalance / UnitWeapons / UnitUI / UnitAbilities
        if (hasW3u)
        {
            try
            {
                using var br = new BinaryReader(new MemoryStream(fileMap["war3map.w3u"]));
                var unitData = br.ReadUnitObjectData();
                bool w3uChanged = false;

                // Ensure all 5 unit SLK tables are loadable before migrating custom units
                bool allUnitSlksAvailable = UnitSlkNames.All(n => GetTable(n) != null);

                // Base units (already have rows in SLK)
                foreach (var obj in unitData.BaseUnits)
                {
                    string idStr = IntToRawcode(obj.OldId);
                    var kept = new List<SimpleObjectDataModification>(obj.Modifications.Count);
                    foreach (var mod in obj.Modifications)
                    {
                        if (TryMigrateModification(idStr, null, mod, metaMap, GetTable, dirtyTables, isItem: false))
                        {
                            fieldsMigrated++;
                            w3uChanged = true;
                        }
                        else
                        {
                            kept.Add(mod);
                        }
                    }
                    obj.Modifications.Clear();
                    obj.Modifications.AddRange(kept);
                }

                // Custom units: clone base row across all 5 Unit SLKs so WC3 recognizes the custom ID natively
                if (allUnitSlksAvailable)
                {
                    foreach (var obj in unitData.NewUnits)
                    {
                        string baseIdStr = IntToRawcode(obj.OldId);
                        string newIdStr = IntToRawcode(obj.NewId);
                        if (!CanCloneUnitAcrossAllTables(baseIdStr, newIdStr, GetTable))
                            continue;

                        bool anyEligible = obj.Modifications.Any(m => IsEligibleForSlk(m, metaMap, isItem: false));
                        if (!anyEligible)
                            continue;

                        // Clone row into all 5 Unit SLKs
                        foreach (var tblName in UnitSlkNames)
                        {
                            var tbl = GetTable(tblName)!;
                            if (!tbl.HasRow(newIdStr))
                            {
                                tbl.CloneRow(baseIdStr, newIdStr);
                                dirtyTables.Add(tblName);
                            }
                        }
                        customRowsCreated++;

                        var kept = new List<SimpleObjectDataModification>(obj.Modifications.Count);
                        foreach (var mod in obj.Modifications)
                        {
                            if (TryMigrateModification(newIdStr, baseIdStr, mod, metaMap, GetTable, dirtyTables, isItem: false))
                            {
                                fieldsMigrated++;
                                w3uChanged = true;
                            }
                            else
                            {
                                kept.Add(mod);
                            }
                        }
                        obj.Modifications.Clear();
                        obj.Modifications.AddRange(kept);
                    }
                }

                if (w3uChanged)
                {
                    unitData.BaseUnits.RemoveAll(u => u.Modifications.Count == 0);
                    using var ms = new MemoryStream();
                    using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                        bw.Write(unitData);
                    fileMap["war3map.w3u"] = ms.ToArray();
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("SlkOptimizer.Units", $"Unit SLK optimization skipped: {ex.Message}");
            }
        }

        // 2. Migrate Items (war3map.w3t) -> ItemData.slk
        if (hasW3t && GetTable("ItemData") is { } itemSlk)
        {
            try
            {
                using var br = new BinaryReader(new MemoryStream(fileMap["war3map.w3t"]));
                var itemData = br.ReadItemObjectData();
                bool w3tChanged = false;

                foreach (var obj in itemData.BaseItems)
                {
                    string idStr = IntToRawcode(obj.OldId);
                    var kept = new List<SimpleObjectDataModification>(obj.Modifications.Count);
                    foreach (var mod in obj.Modifications)
                    {
                        if (TryMigrateModification(idStr, null, mod, metaMap, GetTable, dirtyTables, isItem: true))
                        {
                            fieldsMigrated++;
                            w3tChanged = true;
                        }
                        else
                        {
                            kept.Add(mod);
                        }
                    }
                    obj.Modifications.Clear();
                    obj.Modifications.AddRange(kept);
                }

                foreach (var obj in itemData.NewItems)
                {
                    string baseIdStr = IntToRawcode(obj.OldId);
                    string newIdStr = IntToRawcode(obj.NewId);
                    if (!itemSlk.HasRow(baseIdStr))
                        continue;

                    if (!obj.Modifications.Any(m => IsEligibleForSlk(m, metaMap, isItem: true)))
                        continue;

                    if (!itemSlk.HasRow(newIdStr))
                    {
                        itemSlk.CloneRow(baseIdStr, newIdStr);
                        dirtyTables.Add("ItemData");
                        customRowsCreated++;
                    }

                    var kept = new List<SimpleObjectDataModification>(obj.Modifications.Count);
                    foreach (var mod in obj.Modifications)
                    {
                        if (TryMigrateModification(newIdStr, baseIdStr, mod, metaMap, GetTable, dirtyTables, isItem: true))
                        {
                            fieldsMigrated++;
                            w3tChanged = true;
                        }
                        else
                        {
                            kept.Add(mod);
                        }
                    }
                    obj.Modifications.Clear();
                    obj.Modifications.AddRange(kept);
                }

                if (w3tChanged)
                {
                    itemData.BaseItems.RemoveAll(it => it.Modifications.Count == 0);
                    using var ms = new MemoryStream();
                    using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                        bw.Write(itemData);
                    fileMap["war3map.w3t"] = ms.ToArray();
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("SlkOptimizer.Items", $"Item SLK optimization skipped: {ex.Message}");
            }
        }

        // Write modified SLK tables back into map MPQ dictionary
        foreach (var tblName in dirtyTables)
        {
            if (loadedTables.TryGetValue(tblName, out var tbl) && SlkNameToMpqPath.TryGetValue(tblName, out var mpqPath))
            {
                fileMap[mpqPath] = tbl.SerializeToUtf8Bytes();
            }
        }

        return new SlkCompileStats(fieldsMigrated, customRowsCreated, dirtyTables.Count);
    }

    private static bool CanCloneUnitAcrossAllTables(string baseId, string newId, Func<string, SimpleSlkTable?> getTable)
    {
        if (string.IsNullOrEmpty(baseId) || string.IsNullOrEmpty(newId) || baseId.Length != 4 || newId.Length != 4)
            return false;
        foreach (var tblName in UnitSlkNames)
        {
            var tbl = getTable(tblName);
            if (tbl == null || !tbl.HasRow(baseId))
                return false;
        }
        return true;
    }

    private static bool IsEligibleForSlk(
        SimpleObjectDataModification mod,
        Dictionary<string, (string SlkName, string FieldName, int Index)> metaMap,
        bool isItem)
    {
        string code = IntToRawcode(mod.Id);
        if (!metaMap.TryGetValue(code, out var meta))
            return false;

        if (isItem && !meta.SlkName.Equals("ItemData", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!isItem && !UnitSlkNames.Contains(meta.SlkName, StringComparer.OrdinalIgnoreCase))
            return false;
        if (meta.Index > 0)
            return false; // Multi-index comma-list fields stay safest in binary .w3u/.w3t

        if (mod.Type == ObjectDataType.String)
        {
            if (mod.Value is not string s)
                return false;
            return IsSafeSlkString(s);
        }

        return mod.Type is ObjectDataType.Int or ObjectDataType.Real or ObjectDataType.Unreal;
    }

    private static bool TryMigrateModification(
        string rowId,
        string? _,
        SimpleObjectDataModification mod,
        Dictionary<string, (string SlkName, string FieldName, int Index)> metaMap,
        Func<string, SimpleSlkTable?> getTable,
        HashSet<string> dirtyTables,
        bool isItem)
    {
        if (!IsEligibleForSlk(mod, metaMap, isItem))
            return false;

        string code = IntToRawcode(mod.Id);
        var meta = metaMap[code];
        var tbl = getTable(meta.SlkName);
        if (tbl == null || !tbl.HasRow(rowId) || !tbl.HasColumn(meta.FieldName))
            return false;

        string formattedValue;
        bool isNumeric;
        switch (mod.Type)
        {
            case ObjectDataType.Int:
                formattedValue = Convert.ToInt32(mod.Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
                isNumeric = true;
                break;
            case ObjectDataType.Real:
            case ObjectDataType.Unreal:
                float fv = Convert.ToSingle(mod.Value, CultureInfo.InvariantCulture);
                if (!float.IsFinite(fv))
                    return false;
                formattedValue = fv.ToString("0.####", CultureInfo.InvariantCulture);
                isNumeric = true;
                break;
            case ObjectDataType.String:
                formattedValue = (string)mod.Value;
                isNumeric = false;
                break;
            default:
                return false;
        }

        if (!tbl.SetCell(rowId, meta.FieldName, formattedValue, isNumeric))
            return false;

        dirtyTables.Add(meta.SlkName);
        return true;
    }

    /// <summary>
    /// WC3's SLK parser misparses text values starting with digits, '-', '.', or containing quotes/newlines/semicolons/TRIGSTR.
    /// Keep any such text in binary object data (.w3u/.w3t) to guarantee zero corruption in WC3 1.27b.
    /// </summary>
    public static bool IsSafeSlkString(string? s)
    {
        if (string.IsNullOrEmpty(s))
            return true;
        if (s.Length > 200)
            return false;
        if (s.StartsWith("TRIGSTR_", StringComparison.OrdinalIgnoreCase))
            return false;
        char first = s[0];
        if (char.IsDigit(first) || first == '-' || first == '.' || first == '+')
            return false;
        foreach (char c in s)
        {
            if (c == '"' || c == ';' || c == '\r' || c == '\n' || c == '\t' || c == '\0')
                return false;
        }
        return true;
    }

    private static Dictionary<string, (string SlkName, string FieldName, int Index)> ParseFieldMetaMap(byte[] metaBytes)
    {
        var map = new Dictionary<string, (string, string, int)>(StringComparer.Ordinal);
        var tbl = SimpleSlkTable.Parse(metaBytes);
        if (tbl == null)
            return map;

        foreach (var rowId in tbl.RowIds)
        {
            if (rowId.Length != 4)
                continue;
            var slk = tbl.GetCellRaw(rowId, "slk");
            var field = tbl.GetCellRaw(rowId, "field");
            var indexStr = tbl.GetCellRaw(rowId, "index");
            if (string.IsNullOrWhiteSpace(slk) || string.IsNullOrWhiteSpace(field))
                continue;
            if (!SlkNameToMpqPath.ContainsKey(slk))
                continue;

            int idx = 0;
            if (!string.IsNullOrWhiteSpace(indexStr))
                int.TryParse(indexStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out idx);

            map[rowId] = (slk, field, idx);
        }

        return map;
    }

    private static byte[]? ReadFromWc3Mpqs(WorkspaceSettings settings, string mpqPath)
    {
        var archives = new[]
        {
            settings.War3PatchMpqPath,
            settings.War3xMpqPath,
            settings.War3MpqPath
        };

        foreach (var path in archives)
        {
            if (!File.Exists(path))
                continue;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var archive = MpqArchive.Open(fs, false);
                if (archive.FileExists(mpqPath))
                {
                    using var s = archive.OpenFile(mpqPath);
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    return ms.ToArray();
                }
            }
            catch
            {
                // Try next archive
            }
        }
        return null;
    }

    private static string IntToRawcode(int id)
    {
        Span<char> chars = stackalloc char[4];
        chars[0] = (char)(id & 0xFF);
        chars[1] = (char)((id >> 8) & 0xFF);
        chars[2] = (char)((id >> 16) & 0xFF);
        chars[3] = (char)((id >> 24) & 0xFF);
        return new string(chars);
    }

    /// <summary>
    /// Compact, WC3-1.27b-safe SYLK (.slk) table reader, row cloner, cell mutator, and serializer.
    /// </summary>
    private sealed class SimpleSlkTable
    {
        private readonly List<string> _columns = new();
        private readonly Dictionary<string, int> _colIndex = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _rowOrder = new();
        private readonly Dictionary<string, (string Raw, bool IsQuoted)[]> _rows = new(StringComparer.Ordinal);

        public IReadOnlyList<string> RowIds => _rowOrder;
        public bool HasRow(string rowId) => _rows.ContainsKey(rowId);
        public bool HasColumn(string colName) => _colIndex.ContainsKey(colName);

        public string GetCellRaw(string rowId, string colName)
        {
            if (!_rows.TryGetValue(rowId, out var cells) || !_colIndex.TryGetValue(colName, out int c) || c >= cells.Length)
                return string.Empty;
            return cells[c].Raw;
        }

        public void CloneRow(string srcRowId, string dstRowId)
        {
            if (!_rows.TryGetValue(srcRowId, out var src))
                return;
            var clone = new (string Raw, bool IsQuoted)[src.Length];
            Array.Copy(src, clone, src.Length);
            clone[0] = (dstRowId, true);
            _rows[dstRowId] = clone;
            _rowOrder.Add(dstRowId);
        }

        public bool SetCell(string rowId, string colName, string value, bool isNumeric)
        {
            if (!_rows.TryGetValue(rowId, out var cells) || !_colIndex.TryGetValue(colName, out int c) || c <= 0 || c >= cells.Length)
                return false;
            cells[c] = (value, !isNumeric);
            return true;
        }

        public static SimpleSlkTable? Parse(byte[] bytes)
        {
            var text = Encoding.UTF8.GetString(bytes);
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            if (lines.Length < 2 || !lines[0].StartsWith("ID;", StringComparison.Ordinal))
                return null;

            var grid = new Dictionary<int, Dictionary<int, (string Raw, bool IsQuoted)>>();
            int curY = 1, curX = 1, maxCol = 0;

            foreach (var rawLine in lines)
            {
                if (!rawLine.StartsWith("C;", StringComparison.Ordinal))
                    continue;

                string? val = null;
                bool isQuoted = false;
                int i = 2;
                while (i < rawLine.Length)
                {
                    int semi = FindNextUnquotedSemicolon(rawLine, i);
                    string tok = semi < 0 ? rawLine.Substring(i) : rawLine.Substring(i, semi - i);
                    if (tok.Length >= 2)
                    {
                        if (tok[0] == 'Y' && int.TryParse(tok.Substring(1), out int y)) curY = y;
                        else if (tok[0] == 'X' && int.TryParse(tok.Substring(1), out int x)) curX = x;
                        else if (tok[0] == 'K')
                        {
                            var kVal = tok.Substring(1);
                            if (kVal.Length >= 2 && kVal[0] == '"' && kVal[^1] == '"')
                            {
                                val = kVal.Substring(1, kVal.Length - 2);
                                isQuoted = true;
                            }
                            else
                            {
                                val = kVal;
                                isQuoted = false;
                            }
                        }
                    }
                    if (semi < 0) break;
                    i = semi + 1;
                }

                if (val != null && curY >= 1 && curX >= 1)
                {
                    if (!grid.TryGetValue(curY, out var rowDict))
                    {
                        rowDict = new Dictionary<int, (string, bool)>();
                        grid[curY] = rowDict;
                    }
                    rowDict[curX] = (val, isQuoted);
                    if (curX > maxCol) maxCol = curX;
                }
            }

            if (!grid.TryGetValue(1, out var headerRow) || maxCol == 0)
                return null;

            var tbl = new SimpleSlkTable();
            for (int x = 1; x <= maxCol; x++)
            {
                string colName = headerRow.TryGetValue(x, out var hc) ? hc.Raw : $"Col{x}";
                tbl._columns.Add(colName);
                if (!tbl._colIndex.ContainsKey(colName))
                    tbl._colIndex[colName] = x - 1;
            }

            foreach (var kv in grid.Where(k => k.Key > 1).OrderBy(k => k.Key))
            {
                if (!kv.Value.TryGetValue(1, out var idCell) || string.IsNullOrWhiteSpace(idCell.Raw))
                    continue;
                string rowId = idCell.Raw;
                if (tbl._rows.ContainsKey(rowId))
                    continue;

                var arr = new (string Raw, bool IsQuoted)[maxCol];
                for (int x = 1; x <= maxCol; x++)
                {
                    arr[x - 1] = kv.Value.TryGetValue(x, out var c) ? c : (string.Empty, false);
                }
                tbl._rows[rowId] = arr;
                tbl._rowOrder.Add(rowId);
            }

            return tbl;
        }

        public byte[] SerializeToUtf8Bytes()
        {
            var sb = new StringBuilder(_rowOrder.Count * _columns.Count * 8);
            sb.Append("ID;PWXL;N;E\r\n");
            sb.Append($"B;Y{_rowOrder.Count + 1};X{_columns.Count};D0\r\n");

            // Header row (Y=1)
            for (int c = 0; c < _columns.Count; c++)
            {
                sb.Append(c == 0 ? $"C;Y1;X1;K\"{_columns[c]}\"\r\n" : $"C;X{c + 1};K\"{_columns[c]}\"\r\n");
            }

            // Data rows (Y=2..)
            for (int r = 0; r < _rowOrder.Count; r++)
            {
                int y = r + 2;
                var cells = _rows[_rowOrder[r]];
                bool wroteY = false;
                for (int c = 0; c < cells.Length; c++)
                {
                    var (raw, isQuoted) = cells[c];
                    if (string.IsNullOrEmpty(raw) && !isQuoted)
                        continue;

                    sb.Append(wroteY ? $"C;X{c + 1};K" : $"C;Y{y};X{c + 1};K");
                    wroteY = true;
                    if (isQuoted)
                    {
                        sb.Append('"').Append(raw).Append("\"\r\n");
                    }
                    else
                    {
                        sb.Append(raw).Append("\r\n");
                    }
                }
            }

            sb.Append("E\r\n");
            return new UTF8Encoding(false).GetBytes(sb.ToString());
        }

        private static int FindNextUnquotedSemicolon(string s, int start)
        {
            bool inQuotes = false;
            for (int i = start; i < s.Length; i++)
            {
                if (s[i] == '"') inQuotes = !inQuotes;
                else if (!inQuotes && s[i] == ';') return i;
            }
            return -1;
        }
    }
}
