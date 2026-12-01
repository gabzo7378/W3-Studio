using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using War3Net.Build.Info;
using War3Net.Build.Object;
using W3Studio.Models;

namespace W3Studio.Services;

public sealed record TooltipCostSummary(
    int GoldCost,
    int LumberCost,
    int FoodUsed,
    int ManaCost,
    double CooldownSeconds);

public sealed record TooltipFormulaEvaluationResult(
    string ResolvedText,
    int ResolvedCount,
    IReadOnlyList<string> UnresolvedTokens);

public sealed record CustomKeysImportResult(
    int ParsedSections,
    int UpdatedEntries,
    int UpdatedFields,
    int SkippedSections);

public enum LoadingScreenMode
{
    DefaultRaceMultiplayer = 0,
    CustomModel = 1,
    CustomQuadOverride = 2,
    CampaignPreset = 3
}

public sealed record LoadingScreenResolution(
    LoadingScreenMode Mode,
    string ModeLabel,
    string Title,
    string Subtitle,
    string BodyText,
    string MapName,
    string MapAuthor,
    string SuggestedPlayers,
    string? SingleBackdropPath,
    string? TopLeftPath,
    string? TopRightPath,
    string? BottomLeftPath,
    string? BottomRightPath,
    string? PreviewImagePath,
    bool ShowsPlayerPanel,
    IReadOnlyList<string> SeatedPlayers);

/// <summary>
/// Block O5: Authentic Warcraft III Tooltip formula evaluator (&lt;Raw,Field[,%|.]&gt;),
/// CustomKeys.txt 11-key exporter/importer (adapted from OpenWar3 src/data/customKeys.ts, MIT),
/// and Loading Screen layout/asset resolver (adapted from OpenWar3 docs/loading-screens.md, MIT).
/// </summary>
public static class Wc3TooltipAndCustomKeysService
{
    // Matches <AHtb,DataA1>, <A001,DataB2,%>, <hfoo,dmgplus1,.>
    private static readonly Regex TooltipRefRegex = new(
        @"<([A-Za-z0-9_]{4}),\s*([A-Za-z0-9_]+)(?:\s*,\s*(%|\.))?\s*>",
        RegexOptions.Compiled);

    private static readonly Regex TrailingLevelRegex = new(
        @"^([A-Za-z]+?)(\d+)$",
        RegexOptions.Compiled);

    // Closed list of the exact 11 keys Blizzard's CustomKeyInfo.txt allows CustomKeys.txt to override
    public static readonly IReadOnlyList<string> OfficialCustomKeysWhitelist =
    [
        "Hotkey", "Unhotkey", "Researchhotkey",
        "Buttonpos", "Unbuttonpos", "Researchbuttonpos",
        "Tip", "Untip", "Researchtip", "Revivetip", "Awakentip"
    ];

    private static readonly HashSet<string> AllowedCustomKeysLower = new(
        OfficialCustomKeysWhitelist.Select(k => k.ToLowerInvariant()),
        StringComparer.Ordinal);

    private static readonly Dictionary<string, string> FriendlyFieldAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cool"] = "acdn",
        ["cost"] = "amcs",
        ["dur"] = "adur",
        ["herodur"] = "ahdu",
        ["rng"] = "aran",
        ["area"] = "aare",
        ["cast"] = "acas",
        ["targs"] = "atar",
        ["hp"] = "uhpm",
        ["realhp"] = "uhpm",
        ["mana0"] = "umpm",
        ["realmana"] = "umpm",
        ["goldcost"] = "ugol",
        ["lumbercost"] = "ulum",
        ["fused"] = "ufoo",
        ["fmade"] = "ufma",
        ["def"] = "udef",
        ["realdef"] = "udef",
        ["dmgplus1"] = "ua1b",
        ["dice1"] = "ua1d",
        ["sides1"] = "ua1s",
        ["cool1"] = "ua1c",
        ["range1"] = "ua1r",
        ["spd"] = "umvs",
        ["str"] = "ustr",
        ["agi"] = "uagi",
        ["int"] = "uint",
        ["goldbase"] = "gglb",
        ["lumberbase"] = "glmb",
        ["timebase"] = "gtib"
    };

    private static readonly Dictionary<string, int> DataPointerMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dataa"] = 1,
        ["datab"] = 2,
        ["datac"] = 3,
        ["datad"] = 4,
        ["datae"] = 5,
        ["dataf"] = 6,
        ["datag"] = 7,
        ["datah"] = 8,
        ["datai"] = 9
    };

    private static readonly string[] CampaignScreenNames =
    [
        "Tutorial — Thrall's Vision",
        "Human Campaign — Lordaeron",
        "Undead Campaign — Scourge",
        "Orc Campaign — Kalimdor",
        "Night Elf Campaign — Ashenvale",
        "TFT Sentinels Campaign",
        "TFT Alliance Campaign",
        "TFT Scourge Campaign",
        "TFT Bonus Campaign — Rexxar"
    ];

    // =========================================================================
    // 1. Authentic Warcraft III Tooltip Formula Evaluator (<raw,field[,%|.]>)
    // =========================================================================

    public static TooltipFormulaEvaluationResult EvaluateTooltipFormulas(
        string? template,
        MapProject? project,
        WarcraftBaseDataService? baseData,
        W3ObjectEntry? contextEntry = null)
    {
        if (string.IsNullOrEmpty(template))
            return new TooltipFormulaEvaluationResult(string.Empty, 0, Array.Empty<string>());

        int resolvedCount = 0;
        var unresolved = new List<string>();

        string result = TooltipRefRegex.Replace(template, match =>
        {
            string rawcode = match.Groups[1].Value;
            string fieldToken = match.Groups[2].Value;
            string modifier = match.Groups[3].Success ? match.Groups[3].Value : string.Empty;

            if (TryResolveObjectFieldValue(rawcode, fieldToken, project, baseData, contextEntry, out string rawVal))
            {
                resolvedCount++;
                return FormatWc3FormulaValue(rawVal, modifier);
            }

            unresolved.Add(match.Value);
            return match.Value;
        });

        return new TooltipFormulaEvaluationResult(result, resolvedCount, unresolved);
    }

    public static TooltipCostSummary ExtractTooltipCostSummary(
        W3ObjectEntry? entry,
        WarcraftBaseDataService? baseData,
        int level = 1)
    {
        if (entry == null)
            return new TooltipCostSummary(0, 0, 0, 0, 0);

        int lv = Math.Max(1, level);
        int gold = entry.Category switch
        {
            W3ObjectCategory.Units => ReadIntField(entry, baseData, "ugol", "goldcost", 0),
            W3ObjectCategory.Items => ReadIntField(entry, baseData, "igol", "goldcost", 0),
            W3ObjectCategory.Upgrades => ReadIntField(entry, baseData, "gglb", "goldbase", 0),
            _ => 0
        };

        int lumber = entry.Category switch
        {
            W3ObjectCategory.Units => ReadIntField(entry, baseData, "ulum", "lumbercost", 0),
            W3ObjectCategory.Items => ReadIntField(entry, baseData, "ilum", "lumbercost", 0),
            W3ObjectCategory.Upgrades => ReadIntField(entry, baseData, "glmb", "lumberbase", 0),
            _ => 0
        };

        int food = entry.Category == W3ObjectCategory.Units
            ? ReadIntField(entry, baseData, "ufoo", "fused", 0)
            : 0;

        int mana = entry.Category == W3ObjectCategory.Abilities
            ? ReadIntField(entry, baseData, "amcs", $"Cost{lv}", lv)
            : 0;

        double cd = entry.Category == W3ObjectCategory.Abilities
            ? ReadDoubleField(entry, baseData, "acdn", $"Cool{lv}", lv)
            : 0;

        return new TooltipCostSummary(
            Math.Max(0, gold),
            Math.Max(0, lumber),
            Math.Max(0, food),
            Math.Max(0, mana),
            Math.Max(0, cd));
    }

    private static bool TryResolveObjectFieldValue(
        string rawcode,
        string fieldToken,
        MapProject? project,
        WarcraftBaseDataService? baseData,
        W3ObjectEntry? contextEntry,
        out string value)
    {
        value = string.Empty;

        W3ObjectEntry? entry = null;
        if (contextEntry != null && contextEntry.Rawcode.Equals(rawcode, StringComparison.OrdinalIgnoreCase))
        {
            entry = contextEntry;
        }
        else if (project != null)
        {
            entry = project.Objects.FirstOrDefault(o =>
                o.Rawcode.Equals(rawcode, StringComparison.OrdinalIgnoreCase));
        }

        // Parse optional trailing level suffix (e.g. DataA1 -> prefix=DataA, level=1; Cool2 -> prefix=Cool, level=2)
        string prefix = fieldToken;
        int parsedLevel = 0;
        var lvMatch = TrailingLevelRegex.Match(fieldToken);
        if (lvMatch.Success && int.TryParse(lvMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lv))
        {
            prefix = lvMatch.Groups[1].Value;
            parsedLevel = lv;
        }

        // 1. Search modified/custom fields on the map entry first
        if (entry != null)
        {
            if (TryFindFieldOnEntry(entry, fieldToken, prefix, parsedLevel, baseData, out value))
                return true;
        }

        // 2. Fallback to Warcraft III stock SLK/TXT metadata (either base rawcode of custom entry or rawcode directly)
        if (baseData != null)
        {
            string lookupCode = entry != null && !string.IsNullOrWhiteSpace(entry.BaseRawcode)
                ? entry.BaseRawcode
                : rawcode;
            var meta = baseData.GetBaseObject(lookupCode);
            if (meta != null && TryFindFieldOnBaseMetadata(meta, fieldToken, prefix, parsedLevel, baseData, out value))
                return true;
        }

        return false;
    }

    private static bool TryFindFieldOnEntry(
        W3ObjectEntry entry,
        string fullToken,
        string prefix,
        int parsedLevel,
        WarcraftBaseDataService? baseData,
        out string value)
    {
        value = string.Empty;

        // Direct 4-char fieldId match (e.g. <A000,amcs> or <hfoo,ugol> or <AHtb,Htb1>)
        var direct = entry.Fields.FirstOrDefault(f =>
            f.FieldId.Equals(fullToken, StringComparison.OrdinalIgnoreCase) &&
            (parsedLevel <= 0 || f.Level == 0 || f.Level == parsedLevel));
        if (direct != null)
        {
            value = direct.ResolvedValue;
            return true;
        }

        // Friendly alias -> 4-char fieldId (e.g. Cool1 -> acdn lvl 1, Cost2 -> amcs lvl 2, HP -> uhpm)
        if (FriendlyFieldAliases.TryGetValue(fullToken, out var exactAliasId))
        {
            var f = entry.Fields.FirstOrDefault(x => x.FieldId.Equals(exactAliasId, StringComparison.OrdinalIgnoreCase));
            if (f != null) { value = f.ResolvedValue; return true; }
        }
        if (parsedLevel > 0 && FriendlyFieldAliases.TryGetValue(prefix, out var levelAliasId))
        {
            var f = entry.Fields.FirstOrDefault(x =>
                x.FieldId.Equals(levelAliasId, StringComparison.OrdinalIgnoreCase) &&
                (x.Level == parsedLevel || (parsedLevel == 1 && x.Level <= 1)));
            if (f != null) { value = f.ResolvedValue; return true; }
        }

        // DataA1..DataI4 -> match by DataPointer + Level (or FieldCatalog SlkColumn == DataA)
        if (DataPointerMap.TryGetValue(prefix, out int targetPtr))
        {
            int targetLv = parsedLevel > 0 ? parsedLevel : 1;
            var byPtr = entry.Fields.FirstOrDefault(f =>
                f.DataPointer == targetPtr &&
                (f.Level == targetLv || (targetLv == 1 && f.Level <= 1)));
            if (byPtr != null)
            {
                value = byPtr.ResolvedValue;
                return true;
            }

            if (baseData != null)
            {
                var byMeta = entry.Fields.FirstOrDefault(f =>
                    baseData.FieldCatalog.TryGetValue(f.FieldId, out var def) &&
                    (def.DataPointer == targetPtr || def.SlkColumn.Equals(prefix, StringComparison.OrdinalIgnoreCase)) &&
                    (f.Level == targetLv || (targetLv == 1 && f.Level <= 1)));
                if (byMeta != null)
                {
                    value = byMeta.ResolvedValue;
                    return true;
                }
            }
        }

        // Match via FieldCatalog SlkColumn (for any other SLK column name)
        if (baseData != null)
        {
            foreach (var f in entry.Fields)
            {
                if (!baseData.FieldCatalog.TryGetValue(f.FieldId, out var def))
                    continue;
                if (def.SlkColumn.Equals(fullToken, StringComparison.OrdinalIgnoreCase) ||
                    (parsedLevel > 0 && def.SlkColumn.Equals(prefix, StringComparison.OrdinalIgnoreCase) &&
                     (f.Level == parsedLevel || (parsedLevel == 1 && f.Level <= 1))))
                {
                    value = f.ResolvedValue;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryFindFieldOnBaseMetadata(
        BaseObjectMetadata meta,
        string fullToken,
        string prefix,
        int parsedLevel,
        WarcraftBaseDataService baseData,
        out string value)
    {
        value = string.Empty;
        if (meta.DefaultFields.TryGetValue(fullToken, out var exact))
        {
            value = exact;
            return true;
        }
        if (parsedLevel > 0 && meta.DefaultFields.TryGetValue(prefix + parsedLevel, out var leveled))
        {
            value = leveled;
            return true;
        }
        if (FriendlyFieldAliases.TryGetValue(fullToken, out var exactId) &&
            baseData.FieldCatalog.TryGetValue(exactId, out var exactDef) &&
            meta.DefaultFields.TryGetValue(exactDef.SlkColumn, out var exactSlk))
        {
            value = exactSlk;
            return true;
        }
        if (parsedLevel > 0 && FriendlyFieldAliases.TryGetValue(prefix, out var lvId) &&
            baseData.FieldCatalog.TryGetValue(lvId, out var lvDef))
        {
            if (meta.DefaultFields.TryGetValue(lvDef.SlkColumn + parsedLevel, out var slkLv))
            {
                value = slkLv;
                return true;
            }
            if (meta.DefaultFields.TryGetValue(lvDef.SlkColumn, out var slkSingle))
            {
                value = slkSingle;
                return true;
            }
        }
        if (baseData.FieldCatalog.TryGetValue(fullToken, out var directDef) &&
            meta.DefaultFields.TryGetValue(directDef.SlkColumn, out var directSlk))
        {
            value = directSlk;
            return true;
        }
        return false;
    }

    private static string FormatWc3FormulaValue(string rawVal, string modifier)
    {
        string trimmed = rawVal.Trim();
        if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
            return trimmed;

        if (modifier == "%")
        {
            return Math.Round(num * 100.0, MidpointRounding.AwayFromZero)
                .ToString("0", CultureInfo.InvariantCulture);
        }

        if (modifier == ".")
        {
            return num.ToString("0.0", CultureInfo.InvariantCulture);
        }

        // Standard WC3 tooltip integer rounding (e.g. <AHtb,DataA1> prints 100, not 100.00)
        return Math.Round(num, MidpointRounding.AwayFromZero)
            .ToString("0", CultureInfo.InvariantCulture);
    }

    private static int ReadIntField(W3ObjectEntry entry, WarcraftBaseDataService? baseData, string fieldId, string slkCol, int level)
    {
        double d = ReadDoubleField(entry, baseData, fieldId, slkCol, level);
        return (int)Math.Round(d);
    }

    private static double ReadDoubleField(W3ObjectEntry entry, WarcraftBaseDataService? baseData, string fieldId, string slkCol, int level)
    {
        var f = entry.Fields.FirstOrDefault(x =>
            x.FieldId.Equals(fieldId, StringComparison.OrdinalIgnoreCase) &&
            (level <= 0 || x.Level == level || (level == 1 && x.Level <= 1)));
        if (f != null && double.TryParse(f.ResolvedValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            return v;

        if (baseData != null)
        {
            var meta = baseData.GetBaseObject(string.IsNullOrWhiteSpace(entry.BaseRawcode) ? entry.Rawcode : entry.BaseRawcode);
            if (meta != null && meta.DefaultFields.TryGetValue(slkCol, out var sv) &&
                double.TryParse(sv, NumberStyles.Float, CultureInfo.InvariantCulture, out double mv))
            {
                return mv;
            }
        }
        return 0;
    }

    // =========================================================================
    // 2. Authentic Warcraft III CustomKeys.txt Exporter & Importer
    //    (adapted from OpenWar3 src/data/customKeys.ts, MIT)
    // =========================================================================

    public static Dictionary<string, Dictionary<string, string>> ParseCustomKeys(string? text)
    {
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text))
            return sections;

        // Strip UTF-8 BOM and normalize both LF and CRLF (OpenWar3 customKeys.ts fix)
        string normalized = text.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        Dictionary<string, string>? current = null;

        foreach (string rawLine in normalized.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith(';'))
                continue;

            if (line.StartsWith('[') && line.EndsWith(']') && line.Length > 2)
            {
                string secName = line.Substring(1, line.Length - 2).Trim();
                if (secName.Length == 0)
                {
                    current = null;
                    continue;
                }
                if (!sections.TryGetValue(secName, out current))
                {
                    current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    sections[secName] = current;
                }
                continue;
            }

            if (current == null)
                continue;

            int eq = line.IndexOf('=');
            if (eq <= 0)
                continue;

            string key = line.Substring(0, eq).Trim();
            if (!AllowedCustomKeysLower.Contains(key.ToLowerInvariant()))
                continue;

            string val = line.Substring(eq + 1).Trim();
            if (val.Length >= 2 && val.StartsWith('"') && val.EndsWith('"'))
                val = val.Substring(1, val.Length - 2);

            if (val.Length > 0)
                current[key] = val;
        }

        // Remove empty sections that contained no whitelisted keys
        foreach (var emptyKey in sections.Where(kv => kv.Value.Count == 0).Select(kv => kv.Key).ToList())
            sections.Remove(emptyKey);

        return sections;
    }

    public static string ExportCustomKeys(
        MapProject project,
        WarcraftBaseDataService? baseData,
        bool includeUnmodifiedStock = false)
    {
        var sb = new StringBuilder();
        sb.Append("// CustomKeys.txt generated by W3 Studio (Warcraft III 1.27b / Classic)\r\n");
        sb.Append("// Place in your Warcraft III root directory and enable Custom Keyboard Shortcuts in Options -> Gameplay.\r\n\r\n");

        var entries = project.Objects
            .Where(o => o.Category is W3ObjectCategory.Abilities or W3ObjectCategory.Units or W3ObjectCategory.Items or W3ObjectCategory.Upgrades)
            .Where(o => includeUnmodifiedStock || o.IsCustom || o.IsModified)
            .OrderBy(o => o.Category)
            .ThenBy(o => o.Rawcode, StringComparer.OrdinalIgnoreCase);

        int written = 0;
        foreach (var entry in entries)
        {
            string cleanName = Wc3ColorizerAndHotkeyService.StripColorTags(entry.Name);
            string hk = ResolveEntryString(entry, entry.Category switch
            {
                W3ObjectCategory.Abilities => "ahky",
                W3ObjectCategory.Items => "ihot",
                W3ObjectCategory.Upgrades => "ghk1",
                _ => "uhot"
            }, entry.Hotkey);

            string tip = ResolveEntryString(entry, entry.Category switch
            {
                W3ObjectCategory.Abilities => "atp1",
                W3ObjectCategory.Items => "itip",
                W3ObjectCategory.Upgrades => "gtp1",
                _ => "utip"
            }, entry.TooltipBasic);

            var (bx, by) = Wc3ColorizerAndHotkeyService.ResolveEffectiveButtonPos(entry, baseData);

            string unhk = entry.Category == W3ObjectCategory.Abilities ? ResolveEntryString(entry, "auhk", "") : "";
            string untip = entry.Category == W3ObjectCategory.Abilities ? ResolveEntryString(entry, "aut1", "") : "";
            string rhk = entry.Category == W3ObjectCategory.Abilities ? ResolveEntryString(entry, "arhk", "") : "";
            string rtip = entry.Category == W3ObjectCategory.Abilities ? ResolveEntryString(entry, "aret", "") : "";
            string revTip = entry.Category == W3ObjectCategory.Units ? ResolveEntryString(entry, "urev", "") : "";
            string awkTip = entry.Category == W3ObjectCategory.Units ? ResolveEntryString(entry, "uawt", "") : "";

            bool hasButtonPos = bx >= 0 && bx <= 3 && by >= 0 && by <= 2;
            if (string.IsNullOrWhiteSpace(hk) && string.IsNullOrWhiteSpace(tip) && string.IsNullOrWhiteSpace(rhk) && !hasButtonPos)
                continue;

            sb.Append($"// {cleanName} ({entry.Category})\r\n");
            sb.Append($"[{entry.Rawcode}]\r\n");
            if (!string.IsNullOrWhiteSpace(tip))
                sb.Append($"Tip={FormatCustomKeyValue(tip)}\r\n");
            if (!string.IsNullOrWhiteSpace(hk))
                sb.Append($"Hotkey={hk.Trim().ToUpperInvariant()}\r\n");
            if (hasButtonPos)
                sb.Append($"Buttonpos={bx},{by}\r\n");
            if (!string.IsNullOrWhiteSpace(untip))
                sb.Append($"Untip={FormatCustomKeyValue(untip)}\r\n");
            if (!string.IsNullOrWhiteSpace(unhk))
                sb.Append($"Unhotkey={unhk.Trim().ToUpperInvariant()}\r\n");
            if (!string.IsNullOrWhiteSpace(rtip))
                sb.Append($"Researchtip={FormatCustomKeyValue(rtip)}\r\n");
            if (!string.IsNullOrWhiteSpace(rhk))
                sb.Append($"Researchhotkey={rhk.Trim().ToUpperInvariant()}\r\n");
            if (!string.IsNullOrWhiteSpace(revTip))
                sb.Append($"Revivetip={FormatCustomKeyValue(revTip)}\r\n");
            if (!string.IsNullOrWhiteSpace(awkTip))
                sb.Append($"Awakentip={FormatCustomKeyValue(awkTip)}\r\n");
            sb.Append("\r\n");
            written++;
        }

        if (written == 0)
            sb.Append("// (No custom/modified objects with hotkeys found in this map.)\r\n");

        return sb.ToString();
    }

    public static CustomKeysImportResult ImportCustomKeysIntoProject(
        string customKeysText,
        MapProject project,
        WarcraftBaseDataService? baseData)
    {
        var parsed = ParseCustomKeys(customKeysText);
        if (parsed.Count == 0)
            return new CustomKeysImportResult(0, 0, 0, 0);

        var byRawcode = new Dictionary<string, W3ObjectEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in project.Objects)
        {
            if (!string.IsNullOrWhiteSpace(o.Rawcode) && !byRawcode.ContainsKey(o.Rawcode))
                byRawcode[o.Rawcode] = o;
        }

        int updatedEntries = 0;
        int updatedFields = 0;
        int skipped = 0;

        foreach (var (rawcode, fields) in parsed)
        {
            if (!byRawcode.TryGetValue(rawcode, out var entry))
            {
                skipped++;
                continue;
            }

            int changedHere = 0;
            if (fields.TryGetValue("Hotkey", out var hk) && !string.IsNullOrWhiteSpace(hk))
            {
                string firstKey = hk.Split(',')[0].Trim().ToUpperInvariant();
                string fieldId = entry.Category switch
                {
                    W3ObjectCategory.Abilities => "ahky",
                    W3ObjectCategory.Items => "ihot",
                    W3ObjectCategory.Upgrades => "ghk1",
                    _ => "uhot"
                };
                UpsertString(entry, fieldId, 0, firstKey);
                entry.Hotkey = firstKey;
                changedHere++;
            }

            if (fields.TryGetValue("Tip", out var tip) && !string.IsNullOrWhiteSpace(tip))
            {
                string fieldId = entry.Category switch
                {
                    W3ObjectCategory.Abilities => "atp1",
                    W3ObjectCategory.Items => "itip",
                    W3ObjectCategory.Upgrades => "gtp1",
                    _ => "utip"
                };
                UpsertString(entry, fieldId, entry.Category is W3ObjectCategory.Abilities or W3ObjectCategory.Upgrades ? 1 : 0, tip);
                entry.TooltipBasic = tip;
                changedHere++;
            }

            if (fields.TryGetValue("Buttonpos", out var bpos) && TryParseButtonPos(bpos, out int bx, out int by))
            {
                var (xId, yId) = entry.Category switch
                {
                    W3ObjectCategory.Abilities => ("abpx", "abpy"),
                    W3ObjectCategory.Items => ("ubpx", "ubpy"),
                    W3ObjectCategory.Upgrades => ("gbpx", "gbpy"),
                    _ => ("ubpx", "ubpy")
                };
                UpsertInt(entry, xId, bx);
                UpsertInt(entry, yId, by);
                entry.ButtonPosX = bx;
                entry.ButtonPosY = by;
                changedHere += 2;
            }

            if (entry.Category == W3ObjectCategory.Abilities)
            {
                if (fields.TryGetValue("Unhotkey", out var uhk) && !string.IsNullOrWhiteSpace(uhk))
                {
                    UpsertString(entry, "auhk", 0, uhk.Split(',')[0].Trim().ToUpperInvariant());
                    changedHere++;
                }
                if (fields.TryGetValue("Untip", out var utip) && !string.IsNullOrWhiteSpace(utip))
                {
                    UpsertString(entry, "aut1", 1, utip);
                    changedHere++;
                }
                if (fields.TryGetValue("Unbuttonpos", out var ubpos) && TryParseButtonPos(ubpos, out int ubx, out int uby))
                {
                    UpsertInt(entry, "aubx", ubx);
                    UpsertInt(entry, "auby", uby);
                    changedHere += 2;
                }
                if (fields.TryGetValue("Researchhotkey", out var rhk) && !string.IsNullOrWhiteSpace(rhk))
                {
                    UpsertString(entry, "arhk", 0, rhk.Split(',')[0].Trim().ToUpperInvariant());
                    changedHere++;
                }
                if (fields.TryGetValue("Researchtip", out var rtip) && !string.IsNullOrWhiteSpace(rtip))
                {
                    UpsertString(entry, "aret", 0, rtip);
                    changedHere++;
                }
                if (fields.TryGetValue("Researchbuttonpos", out var rbpos) && TryParseButtonPos(rbpos, out int rbx, out int rby))
                {
                    UpsertInt(entry, "arpx", rbx);
                    UpsertInt(entry, "arpy", rby);
                    changedHere += 2;
                }
            }
            else if (entry.Category == W3ObjectCategory.Units)
            {
                if (fields.TryGetValue("Revivetip", out var rev) && !string.IsNullOrWhiteSpace(rev))
                {
                    UpsertString(entry, "urev", 0, rev);
                    changedHere++;
                }
                if (fields.TryGetValue("Awakentip", out var awk) && !string.IsNullOrWhiteSpace(awk))
                {
                    UpsertString(entry, "uawt", 0, awk);
                    changedHere++;
                }
            }

            if (changedHere > 0)
            {
                entry.IsModified = true;
                updatedEntries++;
                updatedFields += changedHere;
            }
        }

        if (updatedEntries > 0)
            project.HasObjectEdits = true;

        return new CustomKeysImportResult(parsed.Count, updatedEntries, updatedFields, skipped);
    }

    // =========================================================================
    // 3. Authentic Warcraft III Loading Screen Resolver
    //    (adapted from OpenWar3 docs/loading-screens.md, MIT)
    // =========================================================================

    public static LoadingScreenResolution ResolveLoadingScreen(
        MapProject project,
        string? overridePath = null,
        string? overrideTitle = null,
        string? overrideSubtitle = null,
        string? overrideBody = null)
    {
        var info = project.MapInfo;
        string path = (overridePath ?? info?.LoadingScreenPath ?? string.Empty).Trim();
        string title = project.ResolveTrigStr(overrideTitle ?? info?.LoadingScreenTitle ?? string.Empty);
        string subtitle = project.ResolveTrigStr(overrideSubtitle ?? info?.LoadingScreenSubtitle ?? string.Empty);
        string body = project.ResolveTrigStr(overrideBody ?? info?.LoadingScreenText ?? string.Empty);
        string mapName = project.ResolveTrigStr(info?.MapName ?? project.MapName);
        string mapAuthor = project.ResolveTrigStr(info?.MapAuthor ?? project.MapAuthor);
        string suggested = project.ResolveTrigStr(info?.RecommendedPlayers ?? project.SuggestedPlayers);

        var activeImports = project.Imports
            .Where(i => !i.IsDeleted && !string.IsNullOrWhiteSpace(i.MpqPath))
            .Select(i => i.MpqPath.Replace('/', '\\'))
            .ToList();

        string? FindImport(params string[] names)
        {
            foreach (string target in names)
            {
                string norm = target.Replace('/', '\\');
                var exact = activeImports.FirstOrDefault(p => p.Equals(norm, StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact;
                var ends = activeImports.FirstOrDefault(p => p.EndsWith("\\" + norm, StringComparison.OrdinalIgnoreCase));
                if (ends != null) return ends;
            }
            return null;
        }

        string? previewImg = FindImport("war3mapPreview.tga", "war3mapPreview.blp", "war3mapMap.blp", "war3mapMap.tga");
        var seatedPlayers = new List<string>();
        if (info != null)
        {
            foreach (var p in info.Players.Where(pl => pl.Controller != PlayerController.None))
            {
                string pName = project.ResolveTrigStr(p.Name);
                seatedPlayers.Add($"P{p.Id + 1}: {(string.IsNullOrWhiteSpace(pName) ? $"Player {p.Id + 1}" : pName)} ({p.Race})");
            }
        }
        if (seatedPlayers.Count == 0)
            seatedPlayers.Add("P1: Player 1 (Human)");

        // Rule 1: Custom imported model / FullScreen.blp / LoadingScreenTL..BR.blp
        if (!string.IsNullOrWhiteSpace(path))
        {
            string? fullScreen = FindImport("FullScreen.blp", "FullScreen.tga");
            string? tl = FindImport("LoadingScreenTL.blp", "LoadingScreenTL.tga");
            string? tr = FindImport("LoadingScreenTR.blp", "LoadingScreenTR.tga");
            string? bl = FindImport("LoadingScreenBL.blp", "LoadingScreenBL.tga");
            string? br = FindImport("LoadingScreenBR.blp", "LoadingScreenBR.tga");
            bool hasQuads = tl != null && tr != null && bl != null && br != null;

            return new LoadingScreenResolution(
                LoadingScreenMode.CustomModel,
                hasQuads ? $"Personalizada 4-Tiles ({path})" : $"Personalizada ({path})",
                title,
                subtitle,
                body,
                mapName,
                mapAuthor,
                suggested,
                hasQuads ? null : (fullScreen ?? (path.EndsWith(".blp", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".tga", StringComparison.OrdinalIgnoreCase) ? path : null)),
                tl, tr, bl, br,
                previewImg,
                ShowsPlayerPanel: false,
                seatedPlayers);
        }

        // Rule 2: Map imports overrides over WC3's multiplayer 4-quadrant race textures (Bleach vs One Piece style)
        string? mpTl = FindImport("UI\\Glues\\Loading\\Multiplayer\\Loading-Human-TopLeft.blp", "UI\\Glues\\Loading\\Multiplayer\\Loading-TopLeft.blp");
        string? mpTr = FindImport("UI\\Glues\\Loading\\Multiplayer\\Loading-Human-TopRight.blp", "UI\\Glues\\Loading\\Multiplayer\\Loading-TopRight.blp");
        string? mpBl = FindImport("UI\\Glues\\Loading\\Multiplayer\\Loading-Human-BotLeft.blp", "UI\\Glues\\Loading\\Multiplayer\\Loading-BotLeft.blp");
        string? mpBr = FindImport("UI\\Glues\\Loading\\Multiplayer\\Loading-Human-BotRight.blp", "UI\\Glues\\Loading\\Multiplayer\\Loading-BotRight.blp");
        if (mpTl != null || mpTr != null || mpBl != null || mpBr != null)
        {
            return new LoadingScreenResolution(
                LoadingScreenMode.CustomQuadOverride,
                "Override Multijugador (4 Cuadrantes en MPQ)",
                title,
                subtitle,
                body,
                mapName,
                mapAuthor,
                suggested,
                null,
                mpTl, mpTr, mpBl, mpBr,
                previewImg,
                ShowsPlayerPanel: true,
                seatedPlayers);
        }

        // Rule 3: Built-in Campaign Screen preset
        int bgNum = info?.LoadingScreenBackgroundNumber ?? -1;
        if (bgNum >= 0)
        {
            string label = bgNum < CampaignScreenNames.Length
                ? $"Campaña #{bgNum}: {CampaignScreenNames[bgNum]}"
                : $"Campaña #{bgNum}";
            return new LoadingScreenResolution(
                LoadingScreenMode.CampaignPreset,
                label,
                title,
                subtitle,
                body,
                mapName,
                mapAuthor,
                suggested,
                null, null, null, null, null,
                previewImg,
                ShowsPlayerPanel: false,
                seatedPlayers);
        }

        // Rule 4: Default WC3 Race Multiplayer Loading Screen (with player panel & preview image)
        return new LoadingScreenResolution(
            LoadingScreenMode.DefaultRaceMultiplayer,
            "Predeterminada de Raza (Panel de Jugadores + Vista Previa)",
            string.IsNullOrWhiteSpace(title) ? mapName : title,
            string.IsNullOrWhiteSpace(subtitle) ? mapAuthor : subtitle,
            body,
            mapName,
            mapAuthor,
            suggested,
            null, null, null, null, null,
            previewImg,
            ShowsPlayerPanel: true,
            seatedPlayers);
    }

    // ==================== INTERNAL HELPERS ====================

    private static string ResolveEntryString(W3ObjectEntry entry, string fieldId, string? fallback)
    {
        var f = entry.Fields.FirstOrDefault(x => x.FieldId.Equals(fieldId, StringComparison.OrdinalIgnoreCase));
        if (f != null && !string.IsNullOrWhiteSpace(f.ResolvedValue))
            return f.ResolvedValue;
        return fallback ?? string.Empty;
    }

    private static string FormatCustomKeyValue(string val)
    {
        if (val.Contains(',') || val.Contains(' ') || val.Contains('"'))
            return $"\"{val.Replace("\"", string.Empty)}\"";
        return val;
    }

    private static bool TryParseButtonPos(string text, out int x, out int y)
    {
        x = 0; y = 0;
        var parts = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return false;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out x)) return false;
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out y)) return false;
        return x >= 0 && x <= 3 && y >= 0 && y <= 2;
    }

    private static void UpsertString(W3ObjectEntry entry, string fieldId, int level, string value)
    {
        var existing = entry.Fields.FirstOrDefault(f =>
            f.FieldId.Equals(fieldId, StringComparison.OrdinalIgnoreCase) &&
            (level == 0 ? f.Level <= 1 : f.Level == level));
        if (existing != null)
        {
            existing.RawValue = value;
            existing.ResolvedValue = value;
            existing.IsModified = true;
        }
        else
        {
            entry.Fields.Add(new W3ObjectField
            {
                FieldId = fieldId,
                FieldIntId = WarcraftBaseDataService.RawcodeToInt(fieldId),
                FieldName = fieldId,
                Level = level,
                DataType = ObjectDataType.String,
                RawValue = value,
                ResolvedValue = value,
                IsModified = true
            });
        }
    }

    private static void UpsertInt(W3ObjectEntry entry, string fieldId, int value)
    {
        string str = value.ToString(CultureInfo.InvariantCulture);
        var existing = entry.Fields.FirstOrDefault(f => f.FieldId.Equals(fieldId, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            existing.RawValue = str;
            existing.ResolvedValue = str;
            existing.IsModified = true;
        }
        else
        {
            entry.Fields.Add(new W3ObjectField
            {
                FieldId = fieldId,
                FieldIntId = WarcraftBaseDataService.RawcodeToInt(fieldId),
                FieldName = fieldId,
                Level = 0,
                DataType = ObjectDataType.Int,
                RawValue = str,
                ResolvedValue = str,
                IsModified = true
            });
        }
    }
}
