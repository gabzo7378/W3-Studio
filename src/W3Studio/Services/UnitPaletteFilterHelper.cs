using System;
using System.Collections.Generic;
using System.Linq;
using W3Studio.Models;

namespace W3Studio.Services;

/// <summary>
/// Race, object-type, and hidden/special unit classification helpers (including uloc Locust & dummies)
/// for the World Editor-style unit placement palette.
/// </summary>
public static class UnitPaletteFilterHelper
{
    private static readonly Dictionary<string, (string DisplayName, string FallbackModel, string FallbackIcon)> KnownHiddenUnits =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["uloc"] = ("Locust (Enjambre / Dummy Inselecionable)", @"Abilities\Spells\Undead\CarrionSwarm\CarrionSwarmMissile.mdl", @"ReplaceableTextures\CommandButtons\BTNLocustSwarm.blp"),
            ["nspc"] = ("Support Column (Columna de Soporte)", @"Doodads\Dungeon\Props\DungeonPillar\DungeonPillar0.mdl", @"ReplaceableTextures\CommandButtons\BTNSelectHeroOn.blp"),
            ["ntor"] = ("Tornado (Dummy / Invocación)", @"Abilities\Spells\Other\Tornado\Tornado.mdl", @"ReplaceableTextures\CommandButtons\BTNTornado.blp"),
            ["nglm"] = ("Goblin Land Mine (Mina Terrestre)", @"Units\Creeps\GoblinLandMine\GoblinLandMine.mdl", @"ReplaceableTextures\CommandButtons\BTNGoblinLandMine.blp"),
            ["ewsp"] = ("Wisp", @"Units\NightElf\Wisp\Wisp.mdl", @"ReplaceableTextures\CommandButtons\BTNWisp.blp")
        };

    public static bool IsHiddenEditorUnit(BaseObjectMetadata? baseMeta)
    {
        if (baseMeta == null || baseMeta.Category != W3ObjectCategory.Units)
            return false;

        if (string.Equals(baseMeta.Rawcode, "uloc", StringComparison.OrdinalIgnoreCase))
            return true;

        if (baseMeta.DefaultFields.TryGetValue("inEditor", out var inEd) && inEd.Trim() == "0")
            return true;

        return string.IsNullOrWhiteSpace(baseMeta.ModelFile) || baseMeta.ModelFile.Trim() == "_";
    }

    public static (string Name, string ModelPath, string IconPath) ResolveHiddenUnitFallbacks(BaseObjectMetadata meta)
    {
        if (KnownHiddenUnits.TryGetValue(meta.Rawcode, out var known))
        {
            string name = !string.IsNullOrWhiteSpace(meta.Name) && !meta.Name.Equals(meta.Rawcode, StringComparison.OrdinalIgnoreCase)
                ? meta.Name
                : known.DisplayName;
            string model = !string.IsNullOrWhiteSpace(meta.ModelFile) && meta.ModelFile != "_"
                ? meta.ModelFile
                : known.FallbackModel;
            string icon = !string.IsNullOrWhiteSpace(meta.IconPath) && meta.IconPath != "_"
                ? meta.IconPath
                : known.FallbackIcon;
            return (name, model, icon);
        }

        string defName = !string.IsNullOrWhiteSpace(meta.Name) ? meta.Name : $"Unidad Oculta ({meta.Rawcode})";
        string defModel = !string.IsNullOrWhiteSpace(meta.ModelFile) && meta.ModelFile != "_"
            ? meta.ModelFile
            : @"Objects\Invalidmodel\Invalidmodel.mdx";
        string defIcon = !string.IsNullOrWhiteSpace(meta.IconPath) && meta.IconPath != "_"
            ? meta.IconPath
            : @"ReplaceableTextures\CommandButtons\BTNTemp.blp";
        return (defName, defModel, defIcon);
    }
    public static string ResolveUnitRace(W3ObjectEntry? customObj, BaseObjectMetadata? baseMeta, bool isItem)
    {
        if (isItem)
            return "other";

        string? rawRace = null;
        if (customObj != null)
        {
            var raceField = customObj.Fields.FirstOrDefault(f => f.FieldId.Equals("urac", StringComparison.OrdinalIgnoreCase));
            if (raceField != null)
            {
                var candidate = !string.IsNullOrWhiteSpace(raceField.RawValue) ? raceField.RawValue : raceField.ResolvedValue;
                if (!string.IsNullOrWhiteSpace(candidate) && candidate != "_" && candidate != "-")
                    rawRace = candidate;
            }
        }

        if (string.IsNullOrWhiteSpace(rawRace))
            rawRace = baseMeta?.Race;

        return string.IsNullOrWhiteSpace(rawRace) ? "other" : rawRace.Trim().ToLowerInvariant();
    }

    public static bool IsHeroUnit(W3ObjectCategory category, string? rawcode, string? baseRawcode)
    {
        if (category != W3ObjectCategory.Units)
            return false;

        string? effective = !string.IsNullOrWhiteSpace(baseRawcode) ? baseRawcode.Trim() : rawcode?.Trim();
        return !string.IsNullOrEmpty(effective) && char.IsUpper(effective[0]);
    }

    public static bool MatchesRaceFilter(string? raceFilter, string? unitRace, bool isCustom, bool isItem, string? typeFilter = null)
    {
        string filter = (raceFilter ?? "all").Trim().ToLowerInvariant();
        if (filter is "" or "all")
            return true;

        if (filter == "custom")
            return isCustom;

        if (isItem)
        {
            // When user explicitly switches Type = Items, only restrict if Race = Custom; otherwise treat items as Neutral.
            if (string.Equals(typeFilter?.Trim(), "items", StringComparison.OrdinalIgnoreCase))
                return filter == "neutral_passive";
            return filter == "neutral_passive";
        }

        string race = (unitRace ?? "other").Trim().ToLowerInvariant();
        return filter switch
        {
            "human" => race == "human",
            "orc" => race == "orc",
            "undead" => race == "undead",
            "nightelf" => race == "nightelf",
            "creeps" => race is "creeps" or "demon",
            "neutral_passive" => race is "naga" or "commoner" or "other" or "critters" or "unknown" or "",
            _ => race == filter
        };
    }

    public static bool MatchesTypeFilter(string? typeFilter, bool isHero, bool isBuilding, bool isItem, string? rawcode = null, bool isHidden = false)
    {
        string filter = (typeFilter ?? "all").Trim().ToLowerInvariant();
        if (filter is "" or "all")
            return true;

        if (string.Equals(rawcode, "sloc", StringComparison.OrdinalIgnoreCase))
            return false;

        return filter switch
        {
            "units" => !isHero && !isBuilding && !isItem,
            "heroes" => isHero && !isItem,
            "buildings" => isBuilding && !isItem,
            "items" => isItem,
            "hidden" => isHidden,
            _ => true
        };
    }
}

