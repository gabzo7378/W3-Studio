using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using War3Net.IO.Mpq;

namespace W3Studio.Services;

public enum WtgEcaType
{
    Event = 0,
    Condition = 1,
    Action = 2,
    Call = 3
}

public sealed class TriggerFunctionDef
{
    public WtgEcaType Kind { get; init; }
    public string Name { get; init; } = string.Empty;
    public string ScriptName { get; set; } = string.Empty;
    public string CategoryId { get; set; } = "TC_NOTHING";
    public string CategoryName { get; set; } = "General";
    public string ReturnType { get; set; } = "nothing";
    public bool UsableInEvents { get; set; }
    public List<string> ParameterTypes { get; } = new();
    public List<string> Defaults { get; } = new();
    public List<string> Limits { get; } = new();
    public string DisplayName { get; set; } = string.Empty;
    public string FormatTemplate { get; set; } = string.Empty;
    public string Hint { get; set; } = string.Empty;

    public int ParameterCount => ParameterTypes.Count;
}

public sealed class TriggerPresetDef
{
    public string Key { get; init; } = string.Empty;
    public string Type { get; init; } = string.Empty;
    public string ScriptValue { get; init; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
}

public sealed class TriggerTypeDef
{
    public string Name { get; init; } = string.Empty;
    public string BaseType { get; init; } = string.Empty;
    public bool CanBeGlobal { get; init; }
    public bool CanBeCompared { get; init; }
    public string DisplayName { get; init; } = string.Empty;
}

/// <summary>
/// Parses Blizzard's authentic Warcraft III 1.27b UI\TriggerData.txt and UI\TriggerStrings.txt
/// directly from the game's MPQ archives (War3Patch -> War3xlocal -> War3x -> war3).
/// Provides exact parameter counts, types, presets, categories, and display templates required
/// for lossless binary war3map.wtg (v7) reading/writing and authentic World Editor GUI editing.
/// </summary>
public sealed class TriggerDataCatalogService
{
    private readonly Dictionary<string, string> _categories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TriggerTypeDef> _types = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TriggerPresetDef> _presets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TriggerFunctionDef> _events = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TriggerFunctionDef> _conditions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TriggerFunctionDef> _actions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TriggerFunctionDef> _calls = new(StringComparer.OrdinalIgnoreCase);

    public bool IsLoaded { get; private set; }
    public string LoadedSource { get; private set; } = string.Empty;

    public IReadOnlyDictionary<string, string> Categories => _categories;
    public IReadOnlyDictionary<string, TriggerTypeDef> Types => _types;
    public IReadOnlyDictionary<string, TriggerPresetDef> Presets => _presets;
    public IReadOnlyDictionary<string, TriggerFunctionDef> Events => _events;
    public IReadOnlyDictionary<string, TriggerFunctionDef> Conditions => _conditions;
    public IReadOnlyDictionary<string, TriggerFunctionDef> Actions => _actions;
    public IReadOnlyDictionary<string, TriggerFunctionDef> Calls => _calls;

    public bool LoadFromWarcraftDir(string? war3Dir)
    {
        if (string.IsNullOrWhiteSpace(war3Dir) || !Directory.Exists(war3Dir))
            return false;

        // Official WC3 1.27b MPQ override order (highest priority first)
        string[] mpqPriority = { "War3Patch.mpq", "War3xlocal.mpq", "War3x.mpq", "War3Local.mpq", "war3.mpq" };
        string? triggerDataTxt = ReadFirstFromMpqs(war3Dir, mpqPriority, @"UI\TriggerData.txt");
        string? triggerStringsTxt = ReadFirstFromMpqs(war3Dir, mpqPriority, @"UI\TriggerStrings.txt");

        if (string.IsNullOrWhiteSpace(triggerDataTxt))
            return false;

        LoadFromText(triggerDataTxt, triggerStringsTxt);
        LoadedSource = war3Dir;
        return IsLoaded;
    }

    public bool LoadFromBlpService(BlpIconService? blpService)
    {
        if (blpService == null)
            return false;

        var tdBytes = blpService.FindRawFileBytes(@"UI\TriggerData.txt");
        if (tdBytes == null || tdBytes.Length == 0)
            return false;

        var tsBytes = blpService.FindRawFileBytes(@"UI\TriggerStrings.txt");
        LoadFromText(DecodeText(tdBytes), tsBytes != null ? DecodeText(tsBytes) : null);
        LoadedSource = "BlpIconService MPQ";
        return IsLoaded;
    }

    public void LoadFromText(string triggerDataText, string? triggerStringsText = null)
    {
        _categories.Clear();
        _types.Clear();
        _presets.Clear();
        _events.Clear();
        _conditions.Clear();
        _actions.Clear();
        _calls.Clear();

        ParseTriggerData(triggerDataText ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(triggerStringsText))
        {
            ParseTriggerStrings(triggerStringsText);
        }

        // Resolve human-readable category names on all function definitions
        foreach (var dict in new[] { _events, _conditions, _actions, _calls })
        {
            foreach (var def in dict.Values)
            {
                if (!string.IsNullOrEmpty(def.CategoryId) && _categories.TryGetValue(def.CategoryId, out var catName))
                    def.CategoryName = catName;
                if (string.IsNullOrEmpty(def.DisplayName))
                    def.DisplayName = def.Name;
                if (string.IsNullOrEmpty(def.ScriptName))
                    def.ScriptName = def.Name;
            }
        }

        IsLoaded = _events.Count > 0 || _conditions.Count > 0 || _actions.Count > 0 || _calls.Count > 0;
    }

    public TriggerFunctionDef? GetFunctionDef(WtgEcaType type, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        var primary = type switch
        {
            WtgEcaType.Event => _events,
            WtgEcaType.Condition => _conditions,
            WtgEcaType.Action => _actions,
            WtgEcaType.Call => _calls,
            _ => _actions
        };
        if (primary.TryGetValue(name, out var def))
            return def;

        // Cross-section fallback (some WE sub-calls or conditions can reference calls/conditions)
        if (_calls.TryGetValue(name, out def)) return def;
        if (_conditions.TryGetValue(name, out def)) return def;
        if (_actions.TryGetValue(name, out def)) return def;
        if (_events.TryGetValue(name, out def)) return def;
        return null;
    }

    public int GetParameterCount(WtgEcaType type, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return 0;

        var def = GetFunctionDef(type, name);
        if (def != null)
            return def.ParameterCount;

        // Well-known WC3 built-in structural ECAs fallback if TriggerData.txt isn't mounted
        return name switch
        {
            "MapInitializationEvent" or "DoNothing" or "IfThenElseMultiple" or "AndMultiple" or "OrMultiple"
                or "MeleeStartingVisibility" or "MeleeStartingHeroLimit" or "MeleeGrantHeroItems"
                or "MeleeStartingResources" or "MeleeClearExcessUnits" or "MeleeStartingUnits"
                or "MeleeStartingAI" or "MeleeInitVictoryDefeat" or "ReturnAction" or "SkipRemainingActions" => 0,
            "SetVariable" or "ForLoopAMultiple" or "ForLoopBMultiple" or "ForForceMultiple" or "ForGroupMultiple" => 2,
            "ForLoopVarMultiple" or "IfThenElse" or "OperatorCompareInteger" or "OperatorCompareReal"
                or "OperatorCompareBoolean" or "OperatorCompareString" or "OperatorCompareUnit"
                or "OperatorComparePlayer" or "OperatorCompareUnitCode" or "OperatorCompareAbilityId"
                or "OperatorCompareItemCode" or "OperatorCompareDestructableCode" or "OperatorCompareBuffCode"
                or "OperatorInt" or "OperatorReal" => 3,
            "TriggerRegisterTimerEventPeriodic" or "TriggerRegisterTimerEventSingle" => 1,
            "TriggerRegisterPlayerUnitEventSimple" or "TriggerRegisterAnyUnitEventBJ" => 1,
            "DisplayTextToForce" or "DisplayTimedTextToForce" => name == "DisplayTextToForce" ? 2 : 3,
            _ => 0
        };
    }

    public IEnumerable<TriggerPresetDef> GetPresetsForType(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
            return Enumerable.Empty<TriggerPresetDef>();
        return _presets.Values.Where(p => p.Type.Equals(typeName, StringComparison.OrdinalIgnoreCase));
    }

    public string ResolvePresetScriptValue(string? presetKey)
    {
        if (string.IsNullOrWhiteSpace(presetKey))
            return string.Empty;
        if (_presets.TryGetValue(presetKey, out var p))
            return p.ScriptValue;
        return presetKey;
    }

    public string FormatParameterDisplay(WtgParameter param, Func<string, string>? resolveTrigStr = null)
    {
        if (param == null) return string.Empty;

        if (param.SubFunction != null)
        {
            return FormatEcaDisplayText(param.SubFunction, resolveTrigStr);
        }

        string text = param.Type switch
        {
            WtgParameterType.Preset => _presets.TryGetValue(param.Value, out var pr) && !string.IsNullOrWhiteSpace(pr.DisplayName)
                ? pr.DisplayName
                : param.Value,
            WtgParameterType.Variable => param.Value,
            WtgParameterType.String => resolveTrigStr != null ? resolveTrigStr(param.Value) : param.Value,
            _ => param.Value
        };

        if (param.ArrayIndex != null)
        {
            text = $"{text}[{FormatParameterDisplay(param.ArrayIndex, resolveTrigStr)}]";
        }
        return text;
    }

    public string FormatEcaDisplayText(WtgEca eca, Func<string, string>? resolveTrigStr = null)
    {
        if (eca == null) return string.Empty;

        var def = GetFunctionDef(eca.Type, eca.Name);
        if (def != null && !string.IsNullOrWhiteSpace(def.FormatTemplate))
        {
            return ApplyFormatTemplate(def.FormatTemplate, eca.Parameters, resolveTrigStr);
        }

        var prefix = def != null && !string.IsNullOrWhiteSpace(def.DisplayName) ? def.DisplayName : eca.Name;
        if (eca.Parameters.Count == 0)
            return prefix;

        var args = string.Join(", ", eca.Parameters.Select(p => FormatParameterDisplay(p, resolveTrigStr)));
        return $"{prefix} ({args})";
    }

    private string ApplyFormatTemplate(string template, List<WtgParameter> parameters, Func<string, string>? resolveTrigStr)
    {
        // TriggerStrings.txt template format: "Kill ",~Unit  or  "Set ",~Variable," = ",~Value
        var tokens = SplitCsvRespectingQuotes(template);
        var sb = new StringBuilder();
        int paramIdx = 0;

        foreach (var rawTok in tokens)
        {
            var tok = rawTok.Trim();
            if (tok.Length == 0) continue;

            if (tok.StartsWith("~", StringComparison.Ordinal))
            {
                if (paramIdx < parameters.Count)
                {
                    sb.Append(FormatParameterDisplay(parameters[paramIdx], resolveTrigStr));
                }
                else
                {
                    sb.Append(tok);
                }
                paramIdx++;
            }
            else
            {
                sb.Append(Unquote(tok));
            }
        }
        return sb.ToString().Trim();
    }

    private void ParseTriggerData(string text)
    {
        string section = string.Empty;
        using var sr = new StringReader(text);
        string? rawLine;
        while ((rawLine = sr.ReadLine()) != null)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
                continue;

            if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
            {
                section = line.Substring(1, line.Length - 2).Trim();
                continue;
            }

            int eq = line.IndexOf('=');
            if (eq <= 0)
                continue;

            string key = line.Substring(0, eq).Trim();
            string val = line.Substring(eq + 1).Trim();

            if (section.Equals("TriggerCategories", StringComparison.OrdinalIgnoreCase))
            {
                var parts = SplitCsvRespectingQuotes(val);
                if (parts.Count > 0)
                {
                    var label = Unquote(parts[0]).Trim();
                    if (!label.StartsWith("WESTRING_", StringComparison.OrdinalIgnoreCase))
                        _categories[key] = label;
                    else
                        _categories[key] = key.StartsWith("TC_", StringComparison.OrdinalIgnoreCase) ? key.Substring(3) : key;
                }
            }
            else if (section.Equals("TriggerTypes", StringComparison.OrdinalIgnoreCase))
            {
                // key = version,canBeGlobal,canBeCompared,displayName,baseType,...
                var parts = SplitCsvRespectingQuotes(val);
                if (parts.Count >= 4)
                {
                    _types[key] = new TriggerTypeDef
                    {
                        Name = key,
                        CanBeGlobal = parts[1].Trim() == "1",
                        CanBeCompared = parts[2].Trim() == "1",
                        DisplayName = Unquote(parts[3]),
                        BaseType = parts.Count >= 5 ? parts[4].Trim() : string.Empty
                    };
                }
            }
            else if (section.Equals("TriggerParams", StringComparison.OrdinalIgnoreCase))
            {
                // key = version,type,scriptValue,displayName
                var parts = SplitCsvRespectingQuotes(val);
                if (parts.Count >= 3)
                {
                    string scriptVal = Unquote(parts[2].Trim()).Trim('`');
                    string disp = parts.Count >= 4 ? Unquote(parts[3].Trim()) : key;
                    _presets[key] = new TriggerPresetDef
                    {
                        Key = key,
                        Type = parts[1].Trim(),
                        ScriptValue = scriptVal,
                        DisplayName = disp
                    };
                }
            }
            else if (section.Equals("TriggerEvents", StringComparison.OrdinalIgnoreCase))
            {
                ParseFunctionSectionLine(_events, WtgEcaType.Event, key, val, isCall: false);
            }
            else if (section.Equals("TriggerConditions", StringComparison.OrdinalIgnoreCase))
            {
                ParseFunctionSectionLine(_conditions, WtgEcaType.Condition, key, val, isCall: false);
            }
            else if (section.Equals("TriggerActions", StringComparison.OrdinalIgnoreCase))
            {
                ParseFunctionSectionLine(_actions, WtgEcaType.Action, key, val, isCall: false);
            }
            else if (section.Equals("TriggerCalls", StringComparison.OrdinalIgnoreCase))
            {
                ParseFunctionSectionLine(_calls, WtgEcaType.Call, key, val, isCall: true);
            }
        }
    }

    private static void ParseFunctionSectionLine(
        Dictionary<string, TriggerFunctionDef> dict,
        WtgEcaType kind,
        string key,
        string val,
        bool isCall)
    {
        if (key.StartsWith("_", StringComparison.Ordinal))
        {
            // Metadata lines: _FuncName_Category, _FuncName_Defaults, _FuncName_Limits, _FuncName_ScriptName
            int lastUnderscore = key.LastIndexOf('_');
            if (lastUnderscore <= 1) return;
            string fnName = key.Substring(1, lastUnderscore - 1);
            string metaKey = key.Substring(lastUnderscore + 1);
            if (!dict.TryGetValue(fnName, out var target))
                return;

            if (metaKey.Equals("Category", StringComparison.OrdinalIgnoreCase))
                target.CategoryId = val.Trim();
            else if (metaKey.Equals("ScriptName", StringComparison.OrdinalIgnoreCase))
                target.ScriptName = val.Trim();
            else if (metaKey.Equals("Defaults", StringComparison.OrdinalIgnoreCase))
            {
                target.Defaults.Clear();
                foreach (var p in SplitCsvRespectingQuotes(val))
                    target.Defaults.Add(Unquote(p.Trim()));
            }
            else if (metaKey.Equals("Limits", StringComparison.OrdinalIgnoreCase))
            {
                target.Limits.Clear();
                foreach (var p in SplitCsvRespectingQuotes(val))
                    target.Limits.Add(p.Trim());
            }
            return;
        }

        var parts = SplitCsvRespectingQuotes(val);
        if (parts.Count == 0) return;

        var def = new TriggerFunctionDef
        {
            Kind = kind,
            Name = key,
            ScriptName = key
        };

        int argStartIdx;
        if (isCall)
        {
            // version, usableInEvents, returnType, arg1, arg2, ...
            if (parts.Count >= 2) def.UsableInEvents = parts[1].Trim() == "1";
            if (parts.Count >= 3) def.ReturnType = parts[2].Trim();
            argStartIdx = 3;
        }
        else
        {
            // version, arg1, arg2, ...
            argStartIdx = 1;
        }

        for (int i = argStartIdx; i < parts.Count; i++)
        {
            var argType = parts[i].Trim();
            if (string.IsNullOrEmpty(argType) || argType.Equals("nothing", StringComparison.OrdinalIgnoreCase))
                continue;
            def.ParameterTypes.Add(argType);
        }

        dict[key] = def;
    }

    private void ParseTriggerStrings(string text)
    {
        string section = string.Empty;
        var seenDisplayKey = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var sr = new StringReader(text);
        string? rawLine;
        while ((rawLine = sr.ReadLine()) != null)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
                continue;

            if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
            {
                section = line.Substring(1, line.Length - 2).Trim();
                seenDisplayKey.Clear();
                continue;
            }

            int eq = line.IndexOf('=');
            if (eq <= 0)
                continue;

            string key = line.Substring(0, eq).Trim();
            string val = line.Substring(eq + 1).Trim();

            Dictionary<string, TriggerFunctionDef>? dict = null;
            if (section.Equals("TriggerEventStrings", StringComparison.OrdinalIgnoreCase)) dict = _events;
            else if (section.Equals("TriggerConditionStrings", StringComparison.OrdinalIgnoreCase)) dict = _conditions;
            else if (section.Equals("TriggerActionStrings", StringComparison.OrdinalIgnoreCase)) dict = _actions;
            else if (section.Equals("TriggerCallStrings", StringComparison.OrdinalIgnoreCase)) dict = _calls;
            else if (section.Equals("TriggerParamStrings", StringComparison.OrdinalIgnoreCase))
            {
                if (_presets.TryGetValue(key, out var p))
                    p.DisplayName = Unquote(val);
                continue;
            }

            if (dict == null)
                continue;

            if (key.EndsWith("Hint", StringComparison.OrdinalIgnoreCase))
            {
                var baseKey = key.Substring(0, key.Length - 4);
                if (dict.TryGetValue(baseKey, out var hDef))
                    hDef.Hint = Unquote(val);
                continue;
            }

            if (!dict.TryGetValue(key, out var def))
                continue;

            // Blizzard TriggerStrings.txt lists each function key TWICE:
            // 1st occurrence = short display name ("Unit - Kill")
            // 2nd occurrence = parameterized template ("Kill ",~Unit)
            if (seenDisplayKey.Add(key))
            {
                if (val.Contains("~", StringComparison.Ordinal))
                    def.FormatTemplate = val;
                else
                    def.DisplayName = Unquote(val);
            }
            else
            {
                def.FormatTemplate = val;
            }
        }
    }

    private static string? ReadFirstFromMpqs(string war3Dir, string[] mpqNames, string internalPath)
    {
        foreach (var mpqName in mpqNames)
        {
            var fullPath = Path.Combine(war3Dir, mpqName);
            if (!File.Exists(fullPath)) continue;
            try
            {
                using var archive = MpqArchive.Open(fullPath);
                if (archive.FileExists(internalPath))
                {
                    using var stream = archive.OpenFile(internalPath);
                    using var ms = new MemoryStream();
                    stream.CopyTo(ms);
                    return DecodeText(ms.ToArray());
                }
            }
            catch
            {
                // Continue to next archive
            }
        }
        return null;
    }

    private static string DecodeText(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        return Encoding.UTF8.GetString(bytes);
    }

    private static List<string> SplitCsvRespectingQuotes(string input)
    {
        var list = new List<string>();
        var cur = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
                cur.Append(c);
            }
            else if (c == ',' && !inQuotes)
            {
                list.Add(cur.ToString());
                cur.Clear();
            }
            else
            {
                cur.Append(c);
            }
        }
        if (cur.Length > 0 || input.EndsWith(",", StringComparison.Ordinal))
            list.Add(cur.ToString());
        return list;
    }

    private static string Unquote(string s)
    {
        var t = s.Trim();
        if (t.Length >= 2 && t[0] == '"' && t[^1] == '"')
            return t.Substring(1, t.Length - 2);
        return t;
    }
}
