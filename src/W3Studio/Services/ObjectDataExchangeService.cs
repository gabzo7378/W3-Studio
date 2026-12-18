using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using War3Net.Build.Extensions;
using War3Net.Build.Object;
using W3Studio.Models;

namespace W3Studio.Services;

/// <summary>
/// Authentic World Editor 1.27b Object Data binary import/export service:
/// Supports per-tab files (.w3u, .w3t, .w3b, .w3d, .w3a, .w3h, .w3q) and full bundles (.w3o)
/// using exact War3Net v2 binary codecs.
/// </summary>
public static class ObjectDataExchangeService
{
    public static string GetExtensionForCategory(W3ObjectCategory category) => category switch
    {
        W3ObjectCategory.Units => ".w3u",
        W3ObjectCategory.Items => ".w3t",
        W3ObjectCategory.Destructables => ".w3b",
        W3ObjectCategory.Doodads => ".w3d",
        W3ObjectCategory.Abilities => ".w3a",
        W3ObjectCategory.Buffs => ".w3h",
        W3ObjectCategory.Upgrades => ".w3q",
        _ => ".w3u"
    };

    public static string GetMpqFileNameForCategory(W3ObjectCategory category) =>
        "war3map" + GetExtensionForCategory(category);

    public static string GetCategoryFilter(W3ObjectCategory category)
    {
        string ext = GetExtensionForCategory(category);
        return $"Datos de {category} WC3 (*{ext})|*{ext}|Todos los objetos WC3 (*.w3o)|*.w3o|Todos los archivos (*.*)|*.*";
    }

    public static byte[] ExportCategoryBytes(MapProject project, W3ObjectCategory category)
    {
        if (project == null) throw new ArgumentNullException(nameof(project));
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        switch (category)
        {
            case W3ObjectCategory.Units:
                bw.Write(BuildUnitData(project));
                break;
            case W3ObjectCategory.Items:
                bw.Write(BuildItemData(project));
                break;
            case W3ObjectCategory.Destructables:
                bw.Write(BuildDestructableData(project));
                break;
            case W3ObjectCategory.Doodads:
                bw.Write(BuildDoodadData(project));
                break;
            case W3ObjectCategory.Abilities:
                bw.Write(BuildAbilityData(project));
                break;
            case W3ObjectCategory.Buffs:
                bw.Write(BuildBuffData(project));
                break;
            case W3ObjectCategory.Upgrades:
                bw.Write(BuildUpgradeData(project));
                break;
        }

        bw.Flush();
        return ms.ToArray();
    }

    public static byte[] ExportAllObjectDataW3o(MapProject project)
    {
        if (project == null) throw new ArgumentNullException(nameof(project));

        var bundle = new ObjectData(ObjectDataFormatVersion.v2)
        {
            UnitData = HasCategoryObjects(project, W3ObjectCategory.Units) ? BuildUnitData(project) : null,
            ItemData = HasCategoryObjects(project, W3ObjectCategory.Items) ? BuildItemData(project) : null,
            DestructableData = HasCategoryObjects(project, W3ObjectCategory.Destructables) ? BuildDestructableData(project) : null,
            DoodadData = HasCategoryObjects(project, W3ObjectCategory.Doodads) ? BuildDoodadData(project) : null,
            AbilityData = HasCategoryObjects(project, W3ObjectCategory.Abilities) ? BuildAbilityData(project) : null,
            BuffData = HasCategoryObjects(project, W3ObjectCategory.Buffs) ? BuildBuffData(project) : null,
            UpgradeData = HasCategoryObjects(project, W3ObjectCategory.Upgrades) ? BuildUpgradeData(project) : null
        };

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(bundle);
        bw.Flush();
        return ms.ToArray();
    }

    public static int ImportCategoryBytes(
        MapProject project,
        W3ObjectCategory category,
        byte[] bytes,
        WarcraftBaseDataService? baseData,
        bool replaceExisting = true)
    {
        if (project == null) throw new ArgumentNullException(nameof(project));
        if (bytes == null || bytes.Length < 4)
            throw new InvalidDataException("El archivo de datos de objeto está vacío o corrupto.");

        using var ms = new MemoryStream(bytes, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8);

        int count = 0;
        switch (category)
        {
            case W3ObjectCategory.Units:
                var ud = br.ReadUnitObjectData();
                project.UnitData = ud;
                count = ApplySimpleCategory(project, category, ud.BaseUnits, ud.NewUnits, baseData, replaceExisting);
                break;
            case W3ObjectCategory.Items:
                var id = br.ReadItemObjectData();
                project.ItemData = id;
                count = ApplySimpleCategory(project, category, id.BaseItems, id.NewItems, baseData, replaceExisting);
                break;
            case W3ObjectCategory.Destructables:
                var bd = br.ReadDestructableObjectData();
                project.DestructableData = bd;
                count = ApplySimpleCategory(project, category, bd.BaseDestructables, bd.NewDestructables, baseData, replaceExisting);
                break;
            case W3ObjectCategory.Doodads:
                var dd = br.ReadDoodadObjectData();
                project.DoodadData = dd;
                count = ApplyVariationCategory(project, category, dd.BaseDoodads, dd.NewDoodads, baseData, replaceExisting);
                break;
            case W3ObjectCategory.Abilities:
                var ad = br.ReadAbilityObjectData();
                project.AbilityData = ad;
                count = ApplyLevelCategory(project, category, ad.BaseAbilities, ad.NewAbilities, baseData, replaceExisting);
                break;
            case W3ObjectCategory.Buffs:
                var hd = br.ReadBuffObjectData();
                project.BuffData = hd;
                count = ApplySimpleCategory(project, category, hd.BaseBuffs, hd.NewBuffs, baseData, replaceExisting);
                break;
            case W3ObjectCategory.Upgrades:
                var qd = br.ReadUpgradeObjectData();
                project.UpgradeData = qd;
                count = ApplyLevelCategory(project, category, qd.BaseUpgrades, qd.NewUpgrades, baseData, replaceExisting);
                break;
        }

        project.RawMpqFiles[GetMpqFileNameForCategory(category)] = bytes;
        project.HasObjectEdits = true;
        return count;
    }

    public static int ImportAllObjectDataW3o(
        MapProject project,
        byte[] bytes,
        WarcraftBaseDataService? baseData,
        bool replaceExisting = true)
    {
        if (project == null) throw new ArgumentNullException(nameof(project));
        if (bytes == null || bytes.Length < 4)
            throw new InvalidDataException("El archivo .w3o está vacío o corrupto.");

        using var ms = new MemoryStream(bytes, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8);
        var bundle = br.ReadObjectData();

        int total = 0;
        if (bundle.UnitData != null)
        {
            project.UnitData = bundle.UnitData;
            total += ApplySimpleCategory(project, W3ObjectCategory.Units, bundle.UnitData.BaseUnits, bundle.UnitData.NewUnits, baseData, replaceExisting);
        }
        if (bundle.ItemData != null)
        {
            project.ItemData = bundle.ItemData;
            total += ApplySimpleCategory(project, W3ObjectCategory.Items, bundle.ItemData.BaseItems, bundle.ItemData.NewItems, baseData, replaceExisting);
        }
        if (bundle.DestructableData != null)
        {
            project.DestructableData = bundle.DestructableData;
            total += ApplySimpleCategory(project, W3ObjectCategory.Destructables, bundle.DestructableData.BaseDestructables, bundle.DestructableData.NewDestructables, baseData, replaceExisting);
        }
        if (bundle.DoodadData != null)
        {
            project.DoodadData = bundle.DoodadData;
            total += ApplyVariationCategory(project, W3ObjectCategory.Doodads, bundle.DoodadData.BaseDoodads, bundle.DoodadData.NewDoodads, baseData, replaceExisting);
        }
        if (bundle.AbilityData != null)
        {
            project.AbilityData = bundle.AbilityData;
            total += ApplyLevelCategory(project, W3ObjectCategory.Abilities, bundle.AbilityData.BaseAbilities, bundle.AbilityData.NewAbilities, baseData, replaceExisting);
        }
        if (bundle.BuffData != null)
        {
            project.BuffData = bundle.BuffData;
            total += ApplySimpleCategory(project, W3ObjectCategory.Buffs, bundle.BuffData.BaseBuffs, bundle.BuffData.NewBuffs, baseData, replaceExisting);
        }
        if (bundle.UpgradeData != null)
        {
            project.UpgradeData = bundle.UpgradeData;
            total += ApplyLevelCategory(project, W3ObjectCategory.Upgrades, bundle.UpgradeData.BaseUpgrades, bundle.UpgradeData.NewUpgrades, baseData, replaceExisting);
        }

        project.HasObjectEdits = true;
        return total;
    }

    private static bool HasCategoryObjects(MapProject project, W3ObjectCategory category) =>
        project.Objects.Any(o => o.Category == category && (o.IsCustom || o.Fields.Count > 0));

    private static UnitObjectData BuildUnitData(MapProject project)
    {
        var data = new UnitObjectData(ObjectDataFormatVersion.v2);
        FillSimple(project, W3ObjectCategory.Units, data.BaseUnits, data.NewUnits);
        return data;
    }

    private static ItemObjectData BuildItemData(MapProject project)
    {
        var data = new ItemObjectData(ObjectDataFormatVersion.v2);
        FillSimple(project, W3ObjectCategory.Items, data.BaseItems, data.NewItems);
        return data;
    }

    private static DestructableObjectData BuildDestructableData(MapProject project)
    {
        var data = new DestructableObjectData(ObjectDataFormatVersion.v2);
        FillSimple(project, W3ObjectCategory.Destructables, data.BaseDestructables, data.NewDestructables);
        return data;
    }

    private static BuffObjectData BuildBuffData(MapProject project)
    {
        var data = new BuffObjectData(ObjectDataFormatVersion.v2);
        FillSimple(project, W3ObjectCategory.Buffs, data.BaseBuffs, data.NewBuffs);
        return data;
    }

    private static DoodadObjectData BuildDoodadData(MapProject project)
    {
        var data = new DoodadObjectData(ObjectDataFormatVersion.v2);
        foreach (var entry in project.Objects.Where(o => o.Category == W3ObjectCategory.Doodads))
        {
            if (!entry.IsCustom && entry.Fields.Count == 0) continue;
            var mod = new VariationObjectModification { OldId = entry.OldId, NewId = entry.NewId };
            foreach (var f in entry.Fields)
            {
                mod.Modifications.Add(new VariationObjectDataModification
                {
                    Id = f.FieldIntId != 0 ? f.FieldIntId : WarcraftBaseDataService.RawcodeToInt(f.FieldId),
                    Variation = f.Variation,
                    Pointer = f.DataPointer,
                    Type = f.DataType,
                    Value = ParseFieldValue(f)
                });
            }
            (entry.IsCustom ? data.NewDoodads : data.BaseDoodads).Add(mod);
        }
        return data;
    }

    private static AbilityObjectData BuildAbilityData(MapProject project)
    {
        var data = new AbilityObjectData(ObjectDataFormatVersion.v2);
        FillLevel(project, W3ObjectCategory.Abilities, data.BaseAbilities, data.NewAbilities);
        return data;
    }

    private static UpgradeObjectData BuildUpgradeData(MapProject project)
    {
        var data = new UpgradeObjectData(ObjectDataFormatVersion.v2);
        FillLevel(project, W3ObjectCategory.Upgrades, data.BaseUpgrades, data.NewUpgrades);
        return data;
    }

    private static void FillSimple(
        MapProject project,
        W3ObjectCategory category,
        List<SimpleObjectModification> baseList,
        List<SimpleObjectModification> customList)
    {
        foreach (var entry in project.Objects.Where(o => o.Category == category))
        {
            if (!entry.IsCustom && entry.Fields.Count == 0) continue;
            var mod = new SimpleObjectModification { OldId = entry.OldId, NewId = entry.NewId };
            foreach (var f in entry.Fields)
            {
                mod.Modifications.Add(new SimpleObjectDataModification
                {
                    Id = f.FieldIntId != 0 ? f.FieldIntId : WarcraftBaseDataService.RawcodeToInt(f.FieldId),
                    Type = f.DataType,
                    Value = ParseFieldValue(f)
                });
            }
            (entry.IsCustom ? customList : baseList).Add(mod);
        }
    }

    private static void FillLevel(
        MapProject project,
        W3ObjectCategory category,
        List<LevelObjectModification> baseList,
        List<LevelObjectModification> customList)
    {
        foreach (var entry in project.Objects.Where(o => o.Category == category))
        {
            if (!entry.IsCustom && entry.Fields.Count == 0) continue;
            var mod = new LevelObjectModification { OldId = entry.OldId, NewId = entry.NewId };
            foreach (var f in entry.Fields)
            {
                mod.Modifications.Add(new LevelObjectDataModification
                {
                    Id = f.FieldIntId != 0 ? f.FieldIntId : WarcraftBaseDataService.RawcodeToInt(f.FieldId),
                    Level = f.Level,
                    Pointer = f.DataPointer,
                    Type = f.DataType,
                    Value = ParseFieldValue(f)
                });
            }
            (entry.IsCustom ? customList : baseList).Add(mod);
        }
    }

    private static int ApplySimpleCategory(
        MapProject project,
        W3ObjectCategory category,
        List<SimpleObjectModification> baseList,
        List<SimpleObjectModification> customList,
        WarcraftBaseDataService? baseData,
        bool replaceExisting)
    {
        if (replaceExisting)
            RemoveCategoryEntries(project, category);

        int imported = 0;
        foreach (var mod in baseList.Concat(customList))
        {
            var entry = CreateOrReplaceEntry(project, category, mod.OldId, mod.NewId, baseData);
            foreach (var m in mod.Modifications)
            {
                var field = CreateField(project, m.Id, m.Type, m.Value, level: 0, variation: 0, pointer: 0, baseData);
                UpsertField(entry, field);
            }
            RefreshEntryHeaderFields(entry, baseData);
            imported++;
        }
        return imported;
    }

    private static int ApplyLevelCategory(
        MapProject project,
        W3ObjectCategory category,
        List<LevelObjectModification> baseList,
        List<LevelObjectModification> customList,
        WarcraftBaseDataService? baseData,
        bool replaceExisting)
    {
        if (replaceExisting)
            RemoveCategoryEntries(project, category);

        int imported = 0;
        foreach (var mod in baseList.Concat(customList))
        {
            var entry = CreateOrReplaceEntry(project, category, mod.OldId, mod.NewId, baseData);
            foreach (var m in mod.Modifications)
            {
                var field = CreateField(project, m.Id, m.Type, m.Value, level: m.Level, variation: 0, pointer: m.Pointer, baseData);
                UpsertField(entry, field);
            }
            RefreshEntryHeaderFields(entry, baseData);
            imported++;
        }
        return imported;
    }

    private static int ApplyVariationCategory(
        MapProject project,
        W3ObjectCategory category,
        List<VariationObjectModification> baseList,
        List<VariationObjectModification> customList,
        WarcraftBaseDataService? baseData,
        bool replaceExisting)
    {
        if (replaceExisting)
            RemoveCategoryEntries(project, category);

        int imported = 0;
        foreach (var mod in baseList.Concat(customList))
        {
            var entry = CreateOrReplaceEntry(project, category, mod.OldId, mod.NewId, baseData);
            foreach (var m in mod.Modifications)
            {
                var field = CreateField(project, m.Id, m.Type, m.Value, level: 0, variation: m.Variation, pointer: m.Pointer, baseData);
                UpsertField(entry, field);
            }
            RefreshEntryHeaderFields(entry, baseData);
            imported++;
        }
        return imported;
    }

    private static void RemoveCategoryEntries(MapProject project, W3ObjectCategory category)
    {
        for (int i = project.Objects.Count - 1; i >= 0; i--)
        {
            if (project.Objects[i].Category == category)
                project.Objects.RemoveAt(i);
        }
    }

    private static W3ObjectEntry CreateOrReplaceEntry(
        MapProject project,
        W3ObjectCategory category,
        int oldId,
        int newId,
        WarcraftBaseDataService? baseData)
    {
        string baseRaw = WarcraftBaseDataService.IntToRawcode(oldId);
        string rawcode = newId != 0 ? WarcraftBaseDataService.IntToRawcode(newId) : baseRaw;

        var existing = project.Objects.FirstOrDefault(o =>
            o.Category == category && string.Equals(o.Rawcode, rawcode, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            existing.Fields.Clear();
            existing.IsModified = true;
            return existing;
        }

        var baseMeta = baseData?.GetBaseObject(baseRaw);
        var entry = new W3ObjectEntry
        {
            Category = category,
            OldId = oldId,
            NewId = newId,
            BaseRawcode = baseRaw,
            Rawcode = rawcode,
            Name = baseMeta?.Name ?? rawcode,
            IconPath = baseMeta?.IconPath ?? string.Empty,
            IsModified = true
        };
        project.Objects.Add(entry);
        return entry;
    }

    private static W3ObjectField CreateField(
        MapProject project,
        int fieldIntId,
        ObjectDataType type,
        object? value,
        int level,
        int variation,
        int pointer,
        WarcraftBaseDataService? baseData)
    {
        string fieldId = WarcraftBaseDataService.IntToRawcode(fieldIntId);
        string rawStr = value switch
        {
            float fl => fl.ToString("0.####", CultureInfo.InvariantCulture),
            double db => db.ToString("0.####", CultureInfo.InvariantCulture),
            int iv => iv.ToString(CultureInfo.InvariantCulture),
            string s => s,
            null => string.Empty,
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
        };
        string resolved = type == ObjectDataType.String ? project.ResolveTrigStr(rawStr) : rawStr;
        var meta = baseData?.GetFieldMeta(fieldId);

        return new W3ObjectField
        {
            FieldIntId = fieldIntId,
            FieldId = fieldId,
            FieldName = meta?.DisplayName ?? fieldId,
            DataType = type,
            RawValue = rawStr,
            ResolvedValue = resolved,
            Level = level,
            Variation = variation,
            DataPointer = pointer,
            MinInt = meta?.MinInt,
            MaxInt = meta?.MaxInt,
            MinReal = meta?.MinReal,
            MaxReal = meta?.MaxReal,
            Choices = meta?.Choices,
            IsModified = true
        };
    }

    private static void UpsertField(W3ObjectEntry entry, W3ObjectField field)
    {
        var prev = entry.Fields.FirstOrDefault(f =>
            f.FieldIntId == field.FieldIntId && f.Level == field.Level && f.Variation == field.Variation && f.DataPointer == field.DataPointer);
        if (prev != null)
            entry.Fields.Remove(prev);
        entry.Fields.Add(field);
    }

    private static void RefreshEntryHeaderFields(W3ObjectEntry entry, WarcraftBaseDataService? baseData)
    {
        var nameField = entry.Fields.FirstOrDefault(f =>
            f.FieldId.Equals("unam", StringComparison.OrdinalIgnoreCase) ||
            f.FieldId.Equals("anam", StringComparison.OrdinalIgnoreCase) ||
            f.FieldId.Equals("fnam", StringComparison.OrdinalIgnoreCase) ||
            f.FieldId.Equals("bnam", StringComparison.OrdinalIgnoreCase) ||
            f.FieldId.Equals("dnam", StringComparison.OrdinalIgnoreCase) ||
            f.FieldId.Equals("gnam", StringComparison.OrdinalIgnoreCase));
        if (nameField != null && !string.IsNullOrWhiteSpace(nameField.ResolvedValue))
            entry.Name = nameField.ResolvedValue;

        var iconField = entry.Fields.FirstOrDefault(f =>
            f.FieldId.Equals("uico", StringComparison.OrdinalIgnoreCase) ||
            f.FieldId.Equals("iico", StringComparison.OrdinalIgnoreCase) ||
            f.FieldId.Equals("aart", StringComparison.OrdinalIgnoreCase) ||
            f.FieldId.Equals("fart", StringComparison.OrdinalIgnoreCase) ||
            f.FieldId.Equals("gar1", StringComparison.OrdinalIgnoreCase));
        if (iconField != null && !string.IsNullOrWhiteSpace(iconField.ResolvedValue))
            entry.IconPath = iconField.ResolvedValue;
    }

    private static object ParseFieldValue(W3ObjectField f)
    {
        var val = (f.ResolvedValue ?? f.RawValue ?? string.Empty).Trim();
        return f.DataType switch
        {
            ObjectDataType.Int => int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var iv) ? iv : 0,
            ObjectDataType.Real or ObjectDataType.Unreal =>
                float.TryParse(val.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var fv) ? fv : 0f,
            _ => f.ResolvedValue ?? f.RawValue ?? string.Empty
        };
    }
}
