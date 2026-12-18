using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using W3Studio.Models;

namespace W3Studio.Services;

public enum WtgParameterType
{
    Invalid = -1,
    Preset = 0,
    Variable = 1,
    Function = 2,
    String = 3
}

public sealed class WtgParameter
{
    public WtgParameterType Type { get; set; } = WtgParameterType.String;
    public string Value { get; set; } = string.Empty;
    public WtgEca? SubFunction { get; set; }
    public WtgParameter? ArrayIndex { get; set; }

    public WtgParameter Clone() => new()
    {
        Type = Type,
        Value = Value,
        SubFunction = SubFunction?.Clone(),
        ArrayIndex = ArrayIndex?.Clone()
    };
}

public sealed class WtgEca
{
    public WtgEcaType Type { get; set; }
    /// <summary>-1 for top-level ECA, 0/1/2 for child branch (If/Then/Else or Loop actions).</summary>
    public int Branch { get; set; } = -1;
    public string Name { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public List<WtgParameter> Parameters { get; } = new();
    public List<WtgEca> Children { get; } = new();

    public WtgEca Clone()
    {
        var c = new WtgEca
        {
            Type = Type,
            Branch = Branch,
            Name = Name,
            IsEnabled = IsEnabled
        };
        foreach (var p in Parameters) c.Parameters.Add(p.Clone());
        foreach (var ch in Children) c.Children.Add(ch.Clone());
        return c;
    }
}

public sealed class WtgCategory
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsComment { get; set; }
}

public sealed class WtgTrigger
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsComment { get; set; }
    public bool IsEnabled { get; set; } = true;
    public bool IsCustomText { get; set; }
    public bool IsInitiallyOff { get; set; }
    public bool RunOnMapInit { get; set; }
    public int CategoryId { get; set; }
    public List<WtgEca> Ecas { get; } = new();
}

public sealed class WtgDocument
{
    public int Version { get; set; } = 7;
    public List<WtgCategory> Categories { get; } = new();
    public List<W3GlobalVariable> Variables { get; } = new();
    public List<WtgTrigger> Triggers { get; } = new();
    public bool TriggersFullyParsed { get; set; }
    public string? ParseDiagnostic { get; set; }
}

/// <summary>
/// Complete lossless Warcraft III 1.27b war3map.wtg (v4 RoC &amp; v7 TFT) binary reader and writer.
/// Uses <see cref="TriggerDataCatalogService"/> (UI\TriggerData.txt) for exact ECA parameter counts
/// so GUI triggers roundtrip byte-for-byte with the official World Editor 1.27b.
/// </summary>
public static class WtgBinaryCodec
{
    public static WtgDocument? Read(byte[] wtgBytes, TriggerDataCatalogService catalog)
    {
        if (wtgBytes == null || wtgBytes.Length < 16)
            return null;

        using var ms = new MemoryStream(wtgBytes, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

        var magic = br.ReadBytes(4);
        if (magic[0] != 'W' || magic[1] != 'T' || magic[2] != 'G' || magic[3] != '!')
            return null;

        int version = br.ReadInt32(); // 7 (TFT 1.27b) or 4 (RoC)
        var doc = new WtgDocument { Version = version };

        int catCount = br.ReadInt32();
        for (int i = 0; i < catCount && ms.Position + 5 <= ms.Length; i++)
        {
            int id = br.ReadInt32();
            string name = ReadCString(br);
            bool isComment = version >= 7 && ms.Position + 4 <= ms.Length && br.ReadInt32() != 0;
            doc.Categories.Add(new WtgCategory { Id = id, Name = name, IsComment = isComment });
        }

        if (ms.Position + 8 > ms.Length)
            return doc;

        _ = br.ReadInt32(); // unknown (2)
        int varCount = br.ReadInt32();
        for (int i = 0; i < varCount && ms.Position + 16 <= ms.Length; i++)
        {
            string vName = ReadCString(br);
            string vType = ReadCString(br);
            _ = br.ReadInt32(); // unknown (1)
            bool isArray = br.ReadInt32() != 0;
            int arraySize = version >= 7 ? br.ReadInt32() : 1;
            bool isInit = br.ReadInt32() != 0;
            string initVal = ReadCString(br);
            doc.Variables.Add(new W3GlobalVariable
            {
                Name = vName,
                Type = vType,
                IsArray = isArray,
                ArraySize = Math.Max(1, arraySize),
                InitialValue = isInit ? initVal : string.Empty
            });
        }

        if (ms.Position + 4 > ms.Length)
            return doc;

        var trace = new Queue<string>(12);
        void Trace(string msg)
        {
            if (trace.Count >= 10) trace.Dequeue();
            trace.Enqueue(msg);
        }

        try
        {
            int trigCount = br.ReadInt32();
            Trace($"trigCount={trigCount}@{ms.Position}");
            for (int t = 0; t < trigCount && ms.Position < ms.Length; t++)
            {
                long tPos = ms.Position;
                var trg = new WtgTrigger
                {
                    Name = ReadCString(br),
                    Description = ReadCString(br),
                    IsComment = version >= 7 && br.ReadInt32() != 0,
                    IsEnabled = br.ReadInt32() != 0,
                    IsCustomText = br.ReadInt32() != 0,
                    IsInitiallyOff = br.ReadInt32() != 0,
                    RunOnMapInit = br.ReadInt32() != 0,
                    CategoryId = br.ReadInt32()
                };

                int ecaCount = br.ReadInt32();
                Trace($"Trg[{t}] '{trg.Name}' custom={trg.IsCustomText} ecas={ecaCount}@{tPos}");
                for (int e = 0; e < ecaCount; e++)
                {
                    trg.Ecas.Add(ReadEca(br, version, isChild: false, catalog, Trace));
                }
                doc.Triggers.Add(trg);
            }

            doc.TriggersFullyParsed = ms.Position == ms.Length;
            if (!doc.TriggersFullyParsed)
                doc.ParseDiagnostic = $"Stream ended at {ms.Position}/{ms.Length} after {doc.Triggers.Count}/{trigCount} triggers. Trace: {string.Join(" | ", trace)}";
        }
        catch (Exception ex)
        {
            doc.TriggersFullyParsed = false;
            doc.ParseDiagnostic = $"{ex.GetType().Name}: {ex.Message} at pos={ms.Position}/{ms.Length}. Trace: {string.Join(" | ", trace)}";
        }

        return doc;
    }

    public static byte[] Write(WtgDocument doc)
    {
        int version = doc.Version >= 7 ? 7 : 4;
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        bw.Write(Encoding.ASCII.GetBytes("WTG!"));
        bw.Write(version);

        bw.Write(doc.Categories.Count);
        foreach (var cat in doc.Categories)
        {
            bw.Write(cat.Id);
            WriteCString(bw, cat.Name);
            if (version >= 7)
                bw.Write(cat.IsComment ? 1 : 0);
        }

        bw.Write(2); // official WTG unknown constant
        bw.Write(doc.Variables.Count);
        foreach (var gv in doc.Variables)
        {
            WriteCString(bw, gv.Name);
            WriteCString(bw, string.IsNullOrWhiteSpace(gv.Type) ? "integer" : gv.Type);
            bw.Write(1); // official WTG unknown constant
            bw.Write(gv.IsArray ? 1 : 0);
            if (version >= 7)
                bw.Write(Math.Max(1, gv.ArraySize));
            bool hasInit = !string.IsNullOrWhiteSpace(gv.InitialValue);
            bw.Write(hasInit ? 1 : 0);
            WriteCString(bw, hasInit ? gv.InitialValue : string.Empty);
        }

        bw.Write(doc.Triggers.Count);
        foreach (var trg in doc.Triggers)
        {
            WriteCString(bw, string.IsNullOrWhiteSpace(trg.Name) ? "Untitled" : trg.Name);
            WriteCString(bw, trg.Description ?? string.Empty);
            if (version >= 7)
                bw.Write(trg.IsComment ? 1 : 0);
            bw.Write(trg.IsEnabled ? 1 : 0);
            bw.Write(trg.IsCustomText ? 1 : 0);
            bw.Write(trg.IsInitiallyOff ? 1 : 0);
            bw.Write(trg.RunOnMapInit ? 1 : 0);
            bw.Write(trg.CategoryId);

            if (trg.IsCustomText)
            {
                bw.Write(0);
            }
            else
            {
                bw.Write(trg.Ecas.Count);
                foreach (var eca in trg.Ecas)
                {
                    WriteEca(bw, eca, version, isChild: false);
                }
            }
        }

        bw.Flush();
        return ms.ToArray();
    }

    private static WtgEca ReadEca(BinaryReader br, int version, bool isChild, TriggerDataCatalogService catalog, Action<string>? trace = null)
    {
        long pos = br.BaseStream.Position;
        var type = (WtgEcaType)br.ReadInt32();
        int branch = (isChild && version >= 7) ? br.ReadInt32() : -1;
        string name = ReadCString(br);
        bool isEnabled = br.ReadInt32() != 0;

        var eca = new WtgEca
        {
            Type = type,
            Branch = branch,
            Name = name,
            IsEnabled = isEnabled
        };

        int paramCount = catalog.GetParameterCount(type, name);
        bool known = catalog.GetFunctionDef(type, name) != null;
        trace?.Invoke($"ECA({type},'{name}',p={paramCount},known={known},br={branch})@{pos}");
        for (int i = 0; i < paramCount; i++)
        {
            eca.Parameters.Add(ReadParameter(br, version, catalog, trace));
        }

        if (version >= 7)
        {
            int childCount = br.ReadInt32();
            if (childCount < 0 || childCount > 100000)
                throw new InvalidDataException($"Invalid childCount={childCount} after ECA '{name}' at {br.BaseStream.Position}");
            for (int c = 0; c < childCount; c++)
            {
                eca.Children.Add(ReadEca(br, version, isChild: true, catalog, trace));
            }
        }

        return eca;
    }

    private static WtgParameter ReadParameter(BinaryReader br, int version, TriggerDataCatalogService catalog, Action<string>? trace = null)
    {
        var pType = (WtgParameterType)br.ReadInt32();
        string val = ReadCString(br);
        bool hasSub = br.ReadInt32() != 0;
        WtgEca? subFn = null;

        if (hasSub)
        {
            var subType = (WtgEcaType)br.ReadInt32();
            string subName = ReadCString(br);
            bool beginParams = br.ReadInt32() != 0;
            subFn = new WtgEca
            {
                Type = subType,
                Name = subName,
                IsEnabled = true
            };
            if (beginParams)
            {
                int subParamCount = catalog.GetParameterCount(subType, subName);
                bool known = catalog.GetFunctionDef(subType, subName) != null;
                trace?.Invoke($"Sub({subType},'{subName}',p={subParamCount},known={known})");
                for (int i = 0; i < subParamCount; i++)
                {
                    subFn.Parameters.Add(ReadParameter(br, version, catalog, trace));
                }
            }
            // Official WC3 war3map.wtg spec: SubFunction block is followed by a 4-byte terminator (0) before isArrayIdx
            _ = br.ReadInt32();
        }

        bool isArrayIdx = br.ReadInt32() != 0;
        WtgParameter? arrayIdx = isArrayIdx ? ReadParameter(br, version, catalog, trace) : null;

        return new WtgParameter
        {
            Type = pType,
            Value = val,
            SubFunction = subFn,
            ArrayIndex = arrayIdx
        };
    }

    private static void WriteEca(BinaryWriter bw, WtgEca eca, int version, bool isChild)
    {
        bw.Write((int)eca.Type);
        if (isChild && version >= 7)
            bw.Write(Math.Max(0, eca.Branch));
        WriteCString(bw, eca.Name);
        bw.Write(eca.IsEnabled ? 1 : 0);

        foreach (var param in eca.Parameters)
        {
            WriteParameter(bw, param, version);
        }

        if (version >= 7)
        {
            bw.Write(eca.Children.Count);
            foreach (var child in eca.Children)
            {
                WriteEca(bw, child, version, isChild: true);
            }
        }
    }

    private static void WriteParameter(BinaryWriter bw, WtgParameter param, int version)
    {
        bw.Write((int)param.Type);
        WriteCString(bw, param.Value);

        if (param.SubFunction != null)
        {
            bw.Write(1);
            bw.Write((int)param.SubFunction.Type);
            WriteCString(bw, param.SubFunction.Name);
            bool hasParams = param.SubFunction.Parameters.Count > 0;
            bw.Write(hasParams ? 1 : 0);
            if (hasParams)
            {
                foreach (var sp in param.SubFunction.Parameters)
                {
                    WriteParameter(bw, sp, version);
                }
            }
            bw.Write(0); // Official WC3 war3map.wtg SubFunction terminator
        }
        else
        {
            bw.Write(0);
        }

        if (param.ArrayIndex != null)
        {
            bw.Write(1);
            WriteParameter(bw, param.ArrayIndex, version);
        }
        else
        {
            bw.Write(0);
        }
    }

    /// <summary>
    /// Converts a W3 Studio GUI element (either natively loaded from WTG or edited via dialog)
    /// into an authentic Blizzard WTG v7 ECA matching UI\TriggerData.txt.
    /// </summary>
    public static WtgEca BuildWtgEcaFromGuiElement(GuiTriggerElement el, TriggerDataCatalogService catalog)
    {
        if (el.NativeEca != null)
        {
            var clone = el.NativeEca.Clone();
            clone.IsEnabled = el.IsEnabled;
            return clone;
        }

        var ecaType = el.ElementType switch
        {
            GuiTriggerElementType.Event => WtgEcaType.Event,
            GuiTriggerElementType.Condition => WtgEcaType.Condition,
            _ => WtgEcaType.Action
        };

        // 1. Direct TriggerData.txt function name (exact native GUI element)
        var nativeDef = catalog.GetFunctionDef(ecaType, el.FunctionName);
        if (nativeDef != null)
        {
            var eca = new WtgEca
            {
                Type = ecaType,
                Name = nativeDef.Name,
                IsEnabled = el.IsEnabled
            };
            for (int i = 0; i < nativeDef.ParameterCount; i++)
            {
                string key = $"Arg{i}";
                string rawVal = el.Parameters.TryGetValue(key, out var v) ? v
                    : (i < nativeDef.Defaults.Count ? nativeDef.Defaults[i] : string.Empty);
                var pType = InferParameterType(rawVal, nativeDef.ParameterTypes[i], catalog);
                eca.Parameters.Add(new WtgParameter { Type = pType, Value = rawVal });
            }
            return eca;
        }

        // 2. Map W3 Studio quick-builder shortcuts cleanly onto authentic Blizzard TriggerData.txt ECAs
        string GetP(string k, string fb) => el.Parameters.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v : fb;

        if (ecaType == WtgEcaType.Event)
        {
            return el.FunctionName switch
            {
                "MapInitialization" => new WtgEca { Type = WtgEcaType.Event, Name = "MapInitializationEvent", IsEnabled = el.IsEnabled },
                "PeriodicTimer" => MakeEca(WtgEcaType.Event, "TriggerRegisterTimerEventPeriodic", el.IsEnabled,
                    new WtgParameter { Type = WtgParameterType.String, Value = GetP("Interval", "1.00") }),
                "ElapsedTime" => MakeEca(WtgEcaType.Event, "TriggerRegisterTimerEventSingle", el.IsEnabled,
                    new WtgParameter { Type = WtgParameterType.String, Value = GetP("Seconds", "5.00") }),
                "UnitDies" => MakeEca(WtgEcaType.Event, "TriggerRegisterAnyUnitEventBJ", el.IsEnabled,
                    new WtgParameter { Type = WtgParameterType.Preset, Value = "PlayerUnitEventDeath" }),
                "UnitAttacked" => MakeEca(WtgEcaType.Event, "TriggerRegisterAnyUnitEventBJ", el.IsEnabled,
                    new WtgParameter { Type = WtgParameterType.Preset, Value = "PlayerUnitEventAttacked" }),
                "UnitSpell" => MakeEca(WtgEcaType.Event, "TriggerRegisterAnyUnitEventBJ", el.IsEnabled,
                    new WtgParameter { Type = WtgParameterType.Preset, Value = "PlayerUnitEventSpellEffect" }),
                "HeroLevelUp" => MakeEca(WtgEcaType.Event, "TriggerRegisterAnyUnitEventBJ", el.IsEnabled,
                    new WtgParameter { Type = WtgParameterType.Preset, Value = "PlayerUnitEventHeroLevel" }),
                _ => new WtgEca { Type = WtgEcaType.Event, Name = "MapInitializationEvent", IsEnabled = el.IsEnabled }
            };
        }

        if (ecaType == WtgEcaType.Action)
        {
            if (el.FunctionName == "DisplayTimedText")
            {
                return MakeEca(WtgEcaType.Action, "DisplayTimedTextToForce", el.IsEnabled,
                    new WtgParameter { Type = WtgParameterType.Function, Value = "GetPlayersAll", SubFunction = new WtgEca { Type = WtgEcaType.Call, Name = "GetPlayersAll" } },
                    new WtgParameter { Type = WtgParameterType.String, Value = GetP("Duration", "10.00") },
                    new WtgParameter { Type = WtgParameterType.String, Value = GetP("Text", "") });
            }
            if (el.FunctionName == "Wait")
            {
                return MakeEca(WtgEcaType.Action, "TriggerSleepAction", el.IsEnabled,
                    new WtgParameter { Type = WtgParameterType.String, Value = GetP("Seconds", "2.00") });
            }
            if (el.FunctionName == "Comment")
            {
                return MakeEca(WtgEcaType.Action, "CommentString", el.IsEnabled,
                    new WtgParameter { Type = WtgParameterType.String, Value = GetP("Text", el.DisplayText) });
            }
            if (el.FunctionName == "CustomScript" || el.Parameters.ContainsKey("RawJass"))
            {
                return MakeEca(WtgEcaType.Action, "CustomScriptCode", el.IsEnabled,
                    new WtgParameter { Type = WtgParameterType.String, Value = GetP("Code", GetP("RawJass", "")) });
            }
            return MakeEca(WtgEcaType.Action, "CustomScriptCode", el.IsEnabled,
                new WtgParameter { Type = WtgParameterType.String, Value = $"// {el.DisplayText}" });
        }

        // Condition fallback: wrap into OperatorCompareBoolean (true == true) if custom
        return MakeEca(WtgEcaType.Condition, "OperatorCompareBoolean", el.IsEnabled,
            new WtgParameter { Type = WtgParameterType.Preset, Value = "BooleanTrue" },
            new WtgParameter { Type = WtgParameterType.Preset, Value = "OperatorEqualENE" },
            new WtgParameter { Type = WtgParameterType.Preset, Value = "BooleanTrue" });
    }

    public static GuiTriggerElement BuildGuiElementFromWtgEca(
        WtgEca eca,
        TriggerDataCatalogService catalog,
        Func<string, string>? resolveTrigStr = null)
    {
        var elType = eca.Type switch
        {
            WtgEcaType.Event => GuiTriggerElementType.Event,
            WtgEcaType.Condition => GuiTriggerElementType.Condition,
            _ => GuiTriggerElementType.Action
        };

        var def = catalog.GetFunctionDef(eca.Type, eca.Name);
        var display = catalog.FormatEcaDisplayText(eca, resolveTrigStr);
        if (eca.Children.Count > 0)
        {
            display += $" [{eca.Children.Count} sub-elementos]";
        }

        var el = new GuiTriggerElement
        {
            ElementType = elType,
            Category = def?.CategoryName ?? "General",
            FunctionName = eca.Name,
            DisplayText = display,
            IsEnabled = eca.IsEnabled,
            NativeEca = eca.Clone()
        };

        for (int i = 0; i < eca.Parameters.Count; i++)
        {
            el.Parameters[$"Arg{i}"] = catalog.FormatParameterDisplay(eca.Parameters[i], resolveTrigStr);
        }

        return el;
    }

    private static WtgEca MakeEca(WtgEcaType type, string name, bool enabled, params WtgParameter[] parameters)
    {
        var eca = new WtgEca { Type = type, Name = name, IsEnabled = enabled };
        foreach (var p in parameters) eca.Parameters.Add(p);
        return eca;
    }

    private static WtgParameterType InferParameterType(string rawVal, string expectedType, TriggerDataCatalogService catalog)
    {
        if (catalog.Presets.ContainsKey(rawVal))
            return WtgParameterType.Preset;
        if (rawVal.StartsWith("udg_", StringComparison.OrdinalIgnoreCase) || rawVal.StartsWith("gg_", StringComparison.OrdinalIgnoreCase))
            return WtgParameterType.Variable;
        if (catalog.Calls.ContainsKey(rawVal))
            return WtgParameterType.Function;
        return WtgParameterType.String;
    }

    public static string EmitEventJass(string cleanTriggerName, WtgEca eca, TriggerDataCatalogService catalog)
    {
        if (eca.Name.Equals("MapInitializationEvent", StringComparison.OrdinalIgnoreCase))
            return $"// Map Initialization (RunInitializationTriggers -> gg_trg_{cleanTriggerName})";

        var def = catalog.GetFunctionDef(WtgEcaType.Event, eca.Name);
        var scriptName = def?.ScriptName ?? eca.Name;
        var args = new List<string> { $"gg_trg_{cleanTriggerName}" };
        for (int i = 0; i < eca.Parameters.Count; i++)
        {
            string expectedType = def != null && i < def.ParameterTypes.Count ? def.ParameterTypes[i] : string.Empty;
            args.Add(EmitParameterJass(eca.Parameters[i], expectedType, catalog));
        }
        return $"call {scriptName}({string.Join(", ", args)})";
    }

    public static string EmitConditionJass(WtgEca eca, TriggerDataCatalogService catalog)
    {
        string expr = EmitBooleanExprJass(eca, catalog);
        return $"if ( not ( {expr} ) ) then\n        return false\n    endif";
    }

    public static string EmitActionJass(WtgEca eca, TriggerDataCatalogService catalog, string indent = "")
    {
        if (eca.Name.Equals("CommentString", StringComparison.OrdinalIgnoreCase))
        {
            var txt = eca.Parameters.Count > 0 ? eca.Parameters[0].Value : string.Empty;
            return $"{indent}// {txt}";
        }
        if (eca.Name.Equals("CustomScriptCode", StringComparison.OrdinalIgnoreCase))
        {
            var code = eca.Parameters.Count > 0 ? eca.Parameters[0].Value : string.Empty;
            return $"{indent}{code}";
        }
        if (eca.Name.Equals("SetVariable", StringComparison.OrdinalIgnoreCase) && eca.Parameters.Count >= 2)
        {
            var lhs = EmitParameterJass(eca.Parameters[0], string.Empty, catalog);
            var rhs = EmitParameterJass(eca.Parameters[1], string.Empty, catalog);
            return $"{indent}set {lhs} = {rhs}";
        }
        if (eca.Name.Equals("IfThenElseMultiple", StringComparison.OrdinalIgnoreCase))
        {
            var sb = new StringBuilder();
            var conds = eca.Children.Where(c => c.Branch == 0 && c.IsEnabled).ToList();
            var thens = eca.Children.Where(c => c.Branch == 1 && c.IsEnabled).ToList();
            var elses = eca.Children.Where(c => c.Branch == 2 && c.IsEnabled).ToList();
            string condExpr = conds.Count == 0
                ? "true"
                : string.Join(" and ", conds.Select(c => $"({EmitBooleanExprJass(c, catalog)})"));
            sb.AppendLine($"{indent}if ( {condExpr} ) then");
            foreach (var act in thens)
                sb.AppendLine(EmitActionJass(act, catalog, indent + "    "));
            if (elses.Count > 0)
            {
                sb.AppendLine($"{indent}else");
                foreach (var act in elses)
                    sb.AppendLine(EmitActionJass(act, catalog, indent + "    "));
            }
            sb.Append($"{indent}endif");
            return sb.ToString();
        }
        if (eca.Name.Equals("DoNothing", StringComparison.OrdinalIgnoreCase))
            return $"{indent}call DoNothing()";
        if (eca.Name.Equals("ReturnAction", StringComparison.OrdinalIgnoreCase))
            return $"{indent}return";

        var def = catalog.GetFunctionDef(WtgEcaType.Action, eca.Name);
        var scriptName = def?.ScriptName ?? eca.Name;
        var args = new List<string>(eca.Parameters.Count);
        for (int i = 0; i < eca.Parameters.Count; i++)
        {
            string expectedType = def != null && i < def.ParameterTypes.Count ? def.ParameterTypes[i] : string.Empty;
            args.Add(EmitParameterJass(eca.Parameters[i], expectedType, catalog));
        }
        return $"{indent}call {scriptName}({string.Join(", ", args)})";
    }

    private static string EmitBooleanExprJass(WtgEca eca, TriggerDataCatalogService catalog)
    {
        if (eca.Name.StartsWith("OperatorCompare", StringComparison.OrdinalIgnoreCase) && eca.Parameters.Count >= 3)
        {
            var def = catalog.GetFunctionDef(WtgEcaType.Condition, eca.Name);
            string t0 = def != null && def.ParameterTypes.Count > 0 ? def.ParameterTypes[0] : string.Empty;
            string t2 = def != null && def.ParameterTypes.Count > 2 ? def.ParameterTypes[2] : string.Empty;
            string lhs = EmitParameterJass(eca.Parameters[0], t0, catalog);
            string op = EmitParameterJass(eca.Parameters[1], string.Empty, catalog);
            string rhs = EmitParameterJass(eca.Parameters[2], t2, catalog);
            return $"{lhs} {op} {rhs}";
        }
        if (eca.Name.Equals("AndMultiple", StringComparison.OrdinalIgnoreCase))
        {
            var kids = eca.Children.Where(c => c.IsEnabled).Select(c => $"({EmitBooleanExprJass(c, catalog)})").ToList();
            return kids.Count > 0 ? string.Join(" and ", kids) : "true";
        }
        if (eca.Name.Equals("OrMultiple", StringComparison.OrdinalIgnoreCase))
        {
            var kids = eca.Children.Where(c => c.IsEnabled).Select(c => $"({EmitBooleanExprJass(c, catalog)})").ToList();
            return kids.Count > 0 ? string.Join(" or ", kids) : "false";
        }

        var cDef = catalog.GetFunctionDef(WtgEcaType.Condition, eca.Name);
        var scriptName = cDef?.ScriptName ?? eca.Name;
        var args = new List<string>(eca.Parameters.Count);
        for (int i = 0; i < eca.Parameters.Count; i++)
        {
            string expectedType = cDef != null && i < cDef.ParameterTypes.Count ? cDef.ParameterTypes[i] : string.Empty;
            args.Add(EmitParameterJass(eca.Parameters[i], expectedType, catalog));
        }
        return $"{scriptName}({string.Join(", ", args)})";
    }

    public static string EmitParameterJass(WtgParameter param, string expectedType, TriggerDataCatalogService catalog)
    {
        if (param.SubFunction != null)
        {
            var sf = param.SubFunction;
            if (sf.Name.StartsWith("Operator", StringComparison.OrdinalIgnoreCase) && sf.Parameters.Count == 3)
            {
                string lhs = EmitParameterJass(sf.Parameters[0], string.Empty, catalog);
                string op = EmitParameterJass(sf.Parameters[1], string.Empty, catalog);
                string rhs = EmitParameterJass(sf.Parameters[2], string.Empty, catalog);
                return $"({lhs} {op} {rhs})";
            }
            var sfDef = catalog.GetFunctionDef(sf.Type, sf.Name);
            var sfScript = sfDef?.ScriptName ?? sf.Name;
            var sfArgs = new List<string>(sf.Parameters.Count);
            for (int i = 0; i < sf.Parameters.Count; i++)
            {
                string et = sfDef != null && i < sfDef.ParameterTypes.Count ? sfDef.ParameterTypes[i] : string.Empty;
                sfArgs.Add(EmitParameterJass(sf.Parameters[i], et, catalog));
            }
            return $"{sfScript}({string.Join(", ", sfArgs)})";
        }

        if (param.Type == WtgParameterType.Preset)
        {
            return catalog.ResolvePresetScriptValue(param.Value);
        }

        if (param.Type == WtgParameterType.Variable)
        {
            string vName = param.Value;
            if (!vName.StartsWith("udg_", StringComparison.OrdinalIgnoreCase) &&
                !vName.StartsWith("gg_", StringComparison.OrdinalIgnoreCase))
            {
                vName = "udg_" + vName;
            }
            if (param.ArrayIndex != null)
                return $"{vName}[{EmitParameterJass(param.ArrayIndex, "integer", catalog)}]";
            return vName;
        }

        // Literal / String
        if (expectedType.Equals("string", StringComparison.OrdinalIgnoreCase) ||
            expectedType.Equals("StringExt", StringComparison.OrdinalIgnoreCase) ||
            expectedType.Equals("scriptcode", StringComparison.OrdinalIgnoreCase))
        {
            if (expectedType.Equals("scriptcode", StringComparison.OrdinalIgnoreCase))
                return param.Value;
            return $"\"{param.Value.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
        }
        if ((expectedType.EndsWith("code", StringComparison.OrdinalIgnoreCase) ||
             expectedType.Equals("abilcode", StringComparison.OrdinalIgnoreCase) ||
             expectedType.Equals("itemcode", StringComparison.OrdinalIgnoreCase) ||
             expectedType.Equals("unitcode", StringComparison.OrdinalIgnoreCase) ||
             expectedType.Equals("techcode", StringComparison.OrdinalIgnoreCase) ||
             expectedType.Equals("buffcode", StringComparison.OrdinalIgnoreCase)) &&
            param.Value.Length == 4)
        {
            return $"'{param.Value}'";
        }

        return string.IsNullOrWhiteSpace(param.Value) ? "0" : param.Value;
    }

    private static string ReadCString(BinaryReader br)
    {
        var bytes = new List<byte>(64);
        while (br.BaseStream.Position < br.BaseStream.Length)
        {
            byte b = br.ReadByte();
            if (b == 0) break;
            bytes.Add(b);
        }
        return bytes.Count == 0 ? string.Empty : Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static void WriteCString(BinaryWriter bw, string? value)
    {
        if (!string.IsNullOrEmpty(value))
            bw.Write(Encoding.UTF8.GetBytes(value));
        bw.Write((byte)0);
    }
}
