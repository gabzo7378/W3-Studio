using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using War3Net.Build.Object;
using W3Studio.Models;

namespace W3Studio.Services;

public enum HotkeyTooltipStyle
{
    BracketPrefix = 0,   // [|cffffcc00Q|r] Storm Bolt
    ParenSuffix = 1,     // Storm Bolt (|cffffcc00Q|r)
    InlineHighlight = 2  // S|cffffcc00t|rorm Bolt (or ParenSuffix fallback)
}

public sealed record HotkeyConflictReport(
    string OwnerUnitRawcode,
    string OwnerUnitName,
    string AbilityA,
    string AbilityB,
    string Reason);

/// <summary>
/// Pure WC3 1.27b Colorizer, Gradient Generator, Dynamic Tooltip Formatter, and QWER 4x3 Grid Hotkey Engine.
/// Replaces external tools (YDColorizer, AucT Hotkey Tool, Tooltip Designers) natively inside W3 Studio.
/// </summary>
public static class Wc3ColorizerAndHotkeyService
{
    private static readonly Regex ColorTagRegex = new(@"\|c[0-9a-fA-F]{8}|\|r", RegexOptions.Compiled);
    private static readonly Regex ExistingHotkeyBracketRegex = new(
        @"^\s*\[(?:\|c[0-9a-fA-F]{8})?[A-Za-z0-9](?:\|r)?\]\s*",
        RegexOptions.Compiled);
    private static readonly Regex ExistingHotkeySuffixRegex = new(
        @"\s*\((?:\|c[0-9a-fA-F]{8})?[A-Za-z0-9](?:\|r)?\)\s*$",
        RegexOptions.Compiled);

    /// <summary>
    /// Standard 4x3 QWER / ASDF / ZXCV grid layout mapped by [ButtonPosY, ButtonPosX].
    /// </summary>
    public static readonly char[,] StandardQwerGrid =
    {
        { 'Q', 'W', 'E', 'R' },
        { 'A', 'S', 'D', 'F' },
        { 'Z', 'X', 'C', 'V' }
    };

    public static readonly (string Name, string Hex, Color Color)[] OfficialWc3Palette =
    {
        ("Dorado WC3 (Hotkey)", "ffcc00", Color.FromRgb(0xFF, 0xCC, 0x00)),
        ("Verde Bonus", "32cd32", Color.FromRgb(0x32, 0xCD, 0x32)),
        ("Rojo Daño / Peligro", "ff3b30", Color.FromRgb(0xFF, 0x3B, 0x30)),
        ("Azul Maná / Magia", "00bfff", Color.FromRgb(0x00, 0xBF, 0xFF)),
        ("Cian / Hielo", "40e0d0", Color.FromRgb(0x40, 0xE0, 0xD0)),
        ("Púrpura Épico", "a335ee", Color.FromRgb(0xA3, 0x35, 0xEE)),
        ("Naranja Legendario", "ff8000", Color.FromRgb(0xFF, 0x80, 0x00)),
        ("Gris Lore / Pasiva", "9098a0", Color.FromRgb(0x90, 0x98, 0xA0)),
        ("Blanco Puro", "ffffff", Color.FromRgb(0xFF, 0xFF, 0xFF))
    };

    public static string StripColorTags(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;
        return ColorTagRegex.Replace(input, string.Empty);
    }

    public static string WrapWithColor(string text, Color color)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        return $"|cff{color.R:x2}{color.G:x2}{color.B:x2}{text}|r";
    }

    /// <summary>
    /// Applies a smooth 2-stop or 3-stop RGB gradient across visible characters, merging adjacent identical hex tags
    /// and leaving whitespace untagged so output stays well within WC3's string buffer limits.
    /// </summary>
    public static string ApplyGradient(string? input, Color startColor, Color endColor, Color? middleColor = null)
    {
        var clean = StripColorTags(input);
        if (string.IsNullOrEmpty(clean))
            return string.Empty;

        int visibleCount = 0;
        for (int i = 0; i < clean.Length; i++)
        {
            if (clean[i] == '|' && i + 1 < clean.Length && (clean[i + 1] == 'n' || clean[i + 1] == 'N'))
            {
                i++;
                continue;
            }
            if (!char.IsWhiteSpace(clean[i]))
                visibleCount++;
        }

        if (visibleCount == 0)
            return clean;

        var sb = new StringBuilder(clean.Length * 6);
        string? activeHex = null;
        int visIdx = 0;

        for (int i = 0; i < clean.Length; i++)
        {
            if (clean[i] == '|' && i + 1 < clean.Length && (clean[i + 1] == 'n' || clean[i + 1] == 'N'))
            {
                if (activeHex != null)
                {
                    sb.Append("|r");
                    activeHex = null;
                }
                sb.Append("|n");
                i++;
                continue;
            }

            char c = clean[i];
            if (c == '\r' || c == '\n')
            {
                if (activeHex != null)
                {
                    sb.Append("|r");
                    activeHex = null;
                }
                sb.Append(c);
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                sb.Append(c);
                continue;
            }

            double t = visibleCount <= 1 ? 0.0 : (double)visIdx / (visibleCount - 1);
            visIdx++;

            Color interpolated = middleColor.HasValue
                ? (t <= 0.5
                    ? LerpColor(startColor, middleColor.Value, t * 2.0)
                    : LerpColor(middleColor.Value, endColor, (t - 0.5) * 2.0))
                : LerpColor(startColor, endColor, t);

            string hex = $"{interpolated.R:x2}{interpolated.G:x2}{interpolated.B:x2}";
            if (!string.Equals(activeHex, hex, StringComparison.Ordinal))
            {
                sb.Append("|cff").Append(hex);
                activeHex = hex;
            }
            sb.Append(c);
        }

        if (activeHex != null)
            sb.Append("|r");

        return sb.ToString();
    }

    public static char? ResolveGridHotkey(int buttonPosX, int buttonPosY)
    {
        if (buttonPosX < 0 || buttonPosX > 3 || buttonPosY < 0 || buttonPosY > 2)
            return null;
        return StandardQwerGrid[buttonPosY, buttonPosX];
    }

    public static string FormatBasicTooltipWithHotkey(
        string? currentTooltip,
        string fallbackName,
        char hotkey,
        HotkeyTooltipStyle style,
        int levelSuffix = 0)
    {
        char upperKey = char.ToUpperInvariant(hotkey);
        string baseTitle = !string.IsNullOrWhiteSpace(currentTooltip) ? currentTooltip : fallbackName;
        // Strip previous hotkey wrappers so re-running never duplicates [Q] or (Q)
        string stripped = StripColorTags(baseTitle).Trim();
        stripped = ExistingHotkeyBracketRegex.Replace(stripped, string.Empty);
        stripped = ExistingHotkeySuffixRegex.Replace(stripped, string.Empty);

        // Remove existing "- Level N" / "[Level N]" only if we are keeping existing level text intact
        if (string.IsNullOrWhiteSpace(stripped))
            stripped = StripColorTags(fallbackName).Trim();
        if (string.IsNullOrWhiteSpace(stripped) && levelSuffix > 0)
            stripped = $"Ability - Level {levelSuffix}";

        return style switch
        {
            HotkeyTooltipStyle.BracketPrefix => $"[|cffffcc00{upperKey}|r] {stripped}",
            HotkeyTooltipStyle.ParenSuffix => $"{stripped} (|cffffcc00{upperKey}|r)",
            HotkeyTooltipStyle.InlineHighlight => HighlightInlineOrSuffix(stripped, upperKey),
            _ => $"[|cffffcc00{upperKey}|r] {stripped}"
        };
    }

    private static string HighlightInlineOrSuffix(string cleanTitle, char upperKey)
    {
        int idx = cleanTitle.IndexOf(upperKey.ToString(), StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            char origChar = cleanTitle[idx];
            return cleanTitle.Substring(0, idx) + $"|cffffcc00{origChar}|r" + cleanTitle.Substring(idx + 1);
        }
        return $"{cleanTitle} (|cffffcc00{upperKey}|r)";
    }

    /// <summary>
    /// Assigns the QWER grid hotkey corresponding to the entry's (ButtonPosX, ButtonPosY) and updates
    /// its Hotkey field(s) + Basic Tooltip field(s) across all levels.
    /// </summary>
    public static bool ApplyQwerHotkeyToEntry(
        W3ObjectEntry entry,
        WarcraftBaseDataService? baseData,
        HotkeyTooltipStyle tooltipStyle,
        bool alsoFormatTooltip = true)
    {
        if (entry.Category is not (W3ObjectCategory.Abilities or W3ObjectCategory.Units or W3ObjectCategory.Items or W3ObjectCategory.Upgrades))
            return false;

        var (posX, posY) = ResolveEffectiveButtonPos(entry, baseData);
        var key = ResolveGridHotkey(posX, posY);
        if (!key.HasValue)
            return false;

        char hk = key.Value;
        string hkStr = hk.ToString();

        string hotkeyFieldId = entry.Category switch
        {
            W3ObjectCategory.Abilities => "ahky",
            W3ObjectCategory.Items => "ihot",
            W3ObjectCategory.Upgrades => "ghk1",
            _ => "uhot"
        };

        string basicTipFieldId = entry.Category switch
        {
            W3ObjectCategory.Abilities => "atp1",
            W3ObjectCategory.Items => "itip",
            W3ObjectCategory.Upgrades => "gtp1",
            _ => "utip"
        };

        UpsertStringField(entry, hotkeyFieldId, 0, hkStr);
        entry.Hotkey = hkStr;

        // If Hero Ability, also assign Research Hotkey (arhk) using Research Button Pos (arpx, arpy)
        if (entry.Category == W3ObjectCategory.Abilities)
        {
            var (rPosX, rPosY, isHeroAbil) = ResolveHeroLearnPos(entry, baseData);
            if (isHeroAbil)
            {
                var rKey = ResolveGridHotkey(rPosX, rPosY) ?? hk;
                UpsertStringField(entry, "arhk", 0, rKey.ToString());
                if (alsoFormatTooltip)
                {
                    string curLearn = GetFieldString(entry, baseData, "aret", 0, $"Learn {StripColorTags(entry.Name)} - [|cffffcc00Level %d|r]");
                    UpsertStringField(entry, "aret", 0, FormatBasicTooltipWithHotkey(curLearn, $"Learn {entry.Name}", rKey, tooltipStyle));
                }
            }
        }

        if (alsoFormatTooltip)
        {
            int levels = ResolveLevelCount(entry, baseData);
            if (entry.Category is W3ObjectCategory.Abilities or W3ObjectCategory.Upgrades && levels > 1)
            {
                for (int lv = 1; lv <= levels; lv++)
                {
                    string cur = GetFieldString(entry, baseData, basicTipFieldId, lv, $"{StripColorTags(entry.Name)} - [|cffffcc00Level {lv}|r]");
                    string formatted = FormatBasicTooltipWithHotkey(cur, entry.Name, hk, tooltipStyle, lv);
                    UpsertStringField(entry, basicTipFieldId, lv, formatted);
                    if (lv == 1)
                        entry.TooltipBasic = formatted;
                }
            }
            else
            {
                int lv = entry.Category is W3ObjectCategory.Abilities or W3ObjectCategory.Upgrades ? 1 : 0;
                string cur = !string.IsNullOrWhiteSpace(entry.TooltipBasic)
                    ? entry.TooltipBasic
                    : GetFieldString(entry, baseData, basicTipFieldId, lv, entry.Name);
                string formatted = FormatBasicTooltipWithHotkey(cur, entry.Name, hk, tooltipStyle);
                UpsertStringField(entry, basicTipFieldId, lv, formatted);
                entry.TooltipBasic = formatted;
            }
        }

        entry.IsModified = true;
        entry.IsStandardUnmodified = false;
        return true;
    }

    /// <summary>
    /// Scans all Units & Heroes in the project and reports any two abilities on the same unit
    /// that collide on the same 4x3 Command Card cell (X,Y) or share the same Hotkey.
    /// </summary>
    public static List<HotkeyConflictReport> DetectUnitAbilityConflicts(
        MapProject? project,
        WarcraftBaseDataService? baseData)
    {
        var conflicts = new List<HotkeyConflictReport>();
        if (project == null)
            return conflicts;

        var customByRaw = project.Objects.ToDictionary(o => o.Rawcode, StringComparer.Ordinal);

        foreach (var unitEntry in project.Objects.Where(o => o.Category == W3ObjectCategory.Units))
        {
            string normalAbils = GetFieldString(unitEntry, baseData, "uabi", 0, string.Empty);
            string heroAbils = GetFieldString(unitEntry, baseData, "uhab", 0, string.Empty);
            var abilCodes = (normalAbils + "," + heroAbils)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(c => c.Length == 4 && c != "_")
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (abilCodes.Count < 2)
                continue;

            var seenPos = new Dictionary<(int x, int y), string>();
            var seenKeys = new Dictionary<char, string>();

            foreach (var code in abilCodes)
            {
                customByRaw.TryGetValue(code, out var customAbil);
                var baseAbil = baseData?.GetBaseObject(code);
                if (customAbil == null && baseAbil == null)
                    continue;

                string abilLabel = customAbil != null
                    ? $"[{code}] {StripColorTags(customAbil.Name)}"
                    : $"[{code}] {StripColorTags(baseAbil!.Name)}";

                int bx = ParseIntField(customAbil, baseAbil, "abpx", "Buttonpos1", -1);
                int by = ParseIntField(customAbil, baseAbil, "abpy", "Buttonpos2", -1);
                string hk = GetAbilHotkey(customAbil, baseAbil);

                // Passive/hidden icons at (0,-11) or negative coords don't collide
                if (bx >= 0 && bx <= 3 && by >= 0 && by <= 2)
                {
                    if (seenPos.TryGetValue((bx, by), out var otherLabel))
                    {
                        conflicts.Add(new HotkeyConflictReport(
                            unitEntry.Rawcode,
                            StripColorTags(unitEntry.Name),
                            otherLabel,
                            abilLabel,
                            $"Misma casilla Command Card ({bx}, {by})"));
                    }
                    else
                    {
                        seenPos[(bx, by)] = abilLabel;
                    }
                }

                if (!string.IsNullOrWhiteSpace(hk) && char.IsLetterOrDigit(hk[0]))
                {
                    char cKey = char.ToUpperInvariant(hk[0]);
                    if (seenKeys.TryGetValue(cKey, out var otherKeyAbil))
                    {
                        conflicts.Add(new HotkeyConflictReport(
                            unitEntry.Rawcode,
                            StripColorTags(unitEntry.Name),
                            otherKeyAbil,
                            abilLabel,
                            $"Misma tecla rápida '{cKey}'"));
                    }
                    else
                    {
                        seenKeys[cKey] = abilLabel;
                    }
                }
            }
        }

        return conflicts;
    }

    public static string BuildTooltipTemplate(W3ObjectCategory category, string rawcode, string cleanName)
    {
        string safeName = string.IsNullOrWhiteSpace(cleanName) ? "Habilidad" : cleanName;
        return category switch
        {
            W3ObjectCategory.Abilities =>
                $"Lanza |cffffcc00{safeName}|r sobre el objetivo, infligiendo daño mágico y aplicando un efecto especial.|n|n" +
                $"|cffffcc00Nivel 1|r - 100 de daño.|n" +
                $"|cffffcc00Nivel 2|r - 175 de daño.|n" +
                $"|cffffcc00Nivel 3|r - 250 de daño.|n|n" +
                $"|cff00bfffTiempo de reutilización:|r <{rawcode},Cool1> s",

            W3ObjectCategory.Items =>
                $"Otorga bonificaciones al portador:|n" +
                $"|cff32cd32+15|r Daño de ataque|n" +
                $"|cff32cd32+8|r Todos los atributos|n|n" +
                $"|cffffcc00Activa:|r Restaura |cff00bfff250|r de maná al instante.|n|n" +
                $"|cff9098a0Forjado por los antiguos herreros de Lordaeron.|r",

            _ =>
                $"Unidad versátil de combate cuerpo a cuerpo.|n|n" +
                $"|cffffcc00Ataques:|r Unidades terrestres.|n" +
                $"|cff32cd32Especial:|r Alta resistencia frente a proyectiles."
        };
    }

    private static (int X, int Y) ResolveEffectiveButtonPos(W3ObjectEntry entry, WarcraftBaseDataService? baseData)
    {
        var (xField, yField) = ObjectEditorHelper.GetButtonPositionFieldIds(entry.Category);
        var baseMeta = baseData?.GetBaseObject(!string.IsNullOrEmpty(entry.BaseRawcode) ? entry.BaseRawcode : entry.Rawcode);
        int x = ParseIntField(entry, baseMeta, xField, "Buttonpos1", entry.ButtonPosX);
        int y = ParseIntField(entry, baseMeta, yField, "Buttonpos2", entry.ButtonPosY);
        return (x, y);
    }

    private static (int X, int Y, bool IsHeroAbil) ResolveHeroLearnPos(W3ObjectEntry entry, WarcraftBaseDataService? baseData)
    {
        var baseMeta = baseData?.GetBaseObject(!string.IsNullOrEmpty(entry.BaseRawcode) ? entry.BaseRawcode : entry.Rawcode);
        string heroFlag = GetFieldString(entry, baseData, "aher", 0, baseMeta != null && baseMeta.DefaultFields.TryGetValue("hero", out var h) ? h : "0");
        bool isHero = heroFlag.Trim() == "1";
        int rx = ParseIntField(entry, baseMeta, "arpx", "Researchbuttonpos1", entry.ButtonPosX);
        int ry = ParseIntField(entry, baseMeta, "arpy", "Researchbuttonpos2", 0);
        return (rx, ry, isHero);
    }

    private static int ResolveLevelCount(W3ObjectEntry entry, WarcraftBaseDataService? baseData)
    {
        string lvField = entry.Category == W3ObjectCategory.Upgrades ? "glvl" : "alev";
        string slkCol = entry.Category == W3ObjectCategory.Upgrades ? "maxlevel" : "levels";
        var baseMeta = baseData?.GetBaseObject(!string.IsNullOrEmpty(entry.BaseRawcode) ? entry.BaseRawcode : entry.Rawcode);
        return Math.Clamp(ParseIntField(entry, baseMeta, lvField, slkCol, 1), 1, 20);
    }

    private static int ParseIntField(W3ObjectEntry? entry, BaseObjectMetadata? baseMeta, string fieldId, string slkCol, int fallback)
    {
        var f = entry?.Fields.FirstOrDefault(x => x.FieldId.Equals(fieldId, StringComparison.OrdinalIgnoreCase));
        if (f != null && int.TryParse(f.ResolvedValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            return v;
        if (baseMeta != null && baseMeta.DefaultFields.TryGetValue(slkCol, out var sv) &&
            int.TryParse(sv.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int bv))
            return bv;
        return fallback;
    }

    private static string GetAbilHotkey(W3ObjectEntry? customAbil, BaseObjectMetadata? baseAbil)
    {
        var f = customAbil?.Fields.FirstOrDefault(x => x.FieldId.Equals("ahky", StringComparison.OrdinalIgnoreCase));
        if (f != null && !string.IsNullOrWhiteSpace(f.ResolvedValue))
            return f.ResolvedValue.Trim();
        if (customAbil != null && !string.IsNullOrWhiteSpace(customAbil.Hotkey))
            return customAbil.Hotkey.Trim();
        if (baseAbil != null && baseAbil.DefaultFields.TryGetValue("Hotkey", out var hk))
            return hk.Trim();
        return string.Empty;
    }

    private static string GetFieldString(W3ObjectEntry entry, WarcraftBaseDataService? baseData, string fieldId, int level, string fallback)
    {
        var f = entry.Fields.FirstOrDefault(x =>
            x.FieldId.Equals(fieldId, StringComparison.OrdinalIgnoreCase) &&
            (level <= 0 || x.Level == level || x.Level == 0));
        if (f != null && !string.IsNullOrWhiteSpace(f.ResolvedValue))
            return f.ResolvedValue;

        var baseMeta = baseData?.GetBaseObject(!string.IsNullOrEmpty(entry.BaseRawcode) ? entry.BaseRawcode : entry.Rawcode);
        if (baseMeta != null)
        {
            if (fieldId.Equals("uabi", StringComparison.OrdinalIgnoreCase) && baseMeta.DefaultFields.TryGetValue("abilList", out var al))
                return al;
            if (fieldId.Equals("uhab", StringComparison.OrdinalIgnoreCase) && baseMeta.DefaultFields.TryGetValue("heroAbilList", out var hal))
                return hal;
        }
        return fallback;
    }

    private static void UpsertStringField(W3ObjectEntry entry, string fieldId, int level, string newValue)
    {
        var existing = entry.Fields.FirstOrDefault(f =>
            f.FieldId.Equals(fieldId, StringComparison.OrdinalIgnoreCase) && f.Level == level);
        if (existing != null)
        {
            existing.RawValue = newValue;
            existing.ResolvedValue = newValue;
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
                DataPointer = 0,
                DataType = ObjectDataType.String,
                RawValue = newValue,
                ResolvedValue = newValue,
                IsModified = true
            });
        }
    }

    private static Color LerpColor(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return Color.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }
}
