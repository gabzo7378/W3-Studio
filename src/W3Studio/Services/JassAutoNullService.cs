using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace W3Studio.Services;

public sealed record AutoNullResult(
    string Script,
    int FunctionsUpdated,
    int NullStatementsAdded,
    bool SkippedByDirective);

/// <summary>
/// Automatically inserts "set x = null" statements for local JASS handle/agent variables
/// before function exits and return statements during compilation, preventing WC3 handle
/// reference-count leaks without altering the user's editable trigger source.
/// Respects the "// @nonull" directive anywhere in the script to opt out per map.
/// </summary>
public static class JassAutoNullService
{
    private static readonly Regex TypeExtendsRegex = new(
        @"^\s*type\s+([A-Za-z_][A-Za-z0-9_]*)\s+extends\s+([A-Za-z_][A-Za-z0-9_]*)\b",
        RegexOptions.Compiled);

    private static readonly Regex FuncHeaderRegex = new(
        @"^(?:constant\s+)?function\s+([A-Za-z_][A-Za-z0-9_]*)\s+takes\s+.*?\s+returns\s+([A-Za-z_][A-Za-z0-9_]*)\b",
        RegexOptions.Compiled);

    private static readonly Regex LocalDeclRegex = new(
        @"^local\s+([A-Za-z_][A-Za-z0-9_]*)\s+([A-Za-z_][A-Za-z0-9_]*)(.*)$",
        RegexOptions.Compiled);

    private static readonly Regex SetAssignRegex = new(
        @"^set\s+([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.+)$",
        RegexOptions.Compiled);

    private static readonly Regex ReturnRegex = new(
        @"^return(?:\s+(.*))?$",
        RegexOptions.Compiled);

    private static readonly HashSet<string> DefaultLeakableTypes = new(StringComparer.Ordinal)
    {
        "handle", "agent", "event", "widget", "unit", "destructable", "item",
        "ability", "buff", "force", "group", "trigger", "triggercondition",
        "triggeraction", "timer", "location", "region", "rect", "boolexpr",
        "sound", "conditionfunc", "filterfunc", "unitpool", "itempool",
        "effect", "quest", "questitem", "defeatcondition", "timerdialog",
        "leaderboard", "multiboard", "multiboarditem", "trackable",
        "gamecache", "hashtable", "dialog", "button", "fogmodifier",
        "camerasetup", "weathereffect", "terraindeformation", "lightning",
        "image", "ubersplat", "texttag", "player"
    };

    private static readonly HashSet<string> NonNullPrimitiveTypes = new(StringComparer.Ordinal)
    {
        "integer", "real", "boolean", "string", "code", "nothing"
    };

    public static HashSet<string> LoadLeakableTypes(string? commonJPath)
    {
        if (string.IsNullOrWhiteSpace(commonJPath) || !File.Exists(commonJPath))
            return new HashSet<string>(DefaultLeakableTypes, StringComparer.Ordinal);

        try
        {
            var parentMap = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var rawLine in File.ReadLines(commonJPath))
            {
                var m = TypeExtendsRegex.Match(rawLine);
                if (m.Success)
                {
                    parentMap[m.Groups[1].Value] = m.Groups[2].Value;
                }
            }

            if (parentMap.Count == 0)
                return new HashSet<string>(DefaultLeakableTypes, StringComparer.Ordinal);

            string root = parentMap.ContainsKey("agent") ? "agent" : "handle";
            var types = new HashSet<string>(StringComparer.Ordinal) { "handle", root };

            foreach (var typeName in parentMap.Keys)
            {
                string? cur = typeName;
                for (int depth = 0; depth < 64 && cur != null; depth++)
                {
                    if (cur == root)
                    {
                        types.Add(typeName);
                        break;
                    }
                    parentMap.TryGetValue(cur, out cur);
                }
            }

            return types;
        }
        catch
        {
            return new HashSet<string>(DefaultLeakableTypes, StringComparer.Ordinal);
        }
    }

    public static AutoNullResult Apply(string script, string? commonJPath = null)
    {
        if (string.IsNullOrEmpty(script))
            return new AutoNullResult(script ?? string.Empty, 0, 0, false);

        if (Regex.IsMatch(script, @"//\s*@nonull\b", RegexOptions.IgnoreCase))
            return new AutoNullResult(script, 0, 0, true);

        var leakableTypes = LoadLeakableTypes(commonJPath);
        string eol = script.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var rawLines = script.Replace("\r\n", "\n").Split('\n');
        var codeLines = new string[rawLines.Length];

        bool inMultilineString = false;
        for (int i = 0; i < rawLines.Length; i++)
        {
            codeLines[i] = MaskLineForCodeAnalysis(rawLines[i], ref inMultilineString);
        }

        int globalsEndIndex = -1;
        int firstFunctionIndex = -1;
        var tempRetGlobals = new Dictionary<string, string>(StringComparer.Ordinal);
        var tempRetOrder = new List<string>();
        var outputLines = new List<string>(rawLines.Length + 64);

        int functionsUpdated = 0;
        int nullStatementsAdded = 0;

        string GetOrRegisterTempGlobal(string returnType)
        {
            if (!tempRetGlobals.TryGetValue(returnType, out var gName))
            {
                gName = $"w3s__autonull_ret_{returnType}";
                tempRetGlobals[returnType] = gName;
                tempRetOrder.Add(returnType);
            }
            return gName;
        }

        int idx = 0;
        while (idx < rawLines.Length)
        {
            var code = codeLines[idx].Trim();
            if (code == "endglobals" && globalsEndIndex < 0)
            {
                globalsEndIndex = outputLines.Count;
            }

            var funcMatch = FuncHeaderRegex.Match(code);
            if (funcMatch.Success)
            {
                if (firstFunctionIndex < 0)
                    firstFunctionIndex = outputLines.Count;

                string returnType = funcMatch.Groups[2].Value;
                int endIdx = idx + 1;
                while (endIdx < rawLines.Length && codeLines[endIdx].Trim() != "endfunction")
                    endIdx++;

                if (endIdx < rawLines.Length)
                {
                    var rewritten = ProcessFunction(
                        rawLines,
                        codeLines,
                        idx,
                        endIdx,
                        returnType,
                        leakableTypes,
                        GetOrRegisterTempGlobal,
                        out int addedInFunc);

                    if (rewritten != null && addedInFunc > 0)
                    {
                        outputLines.AddRange(rewritten);
                        functionsUpdated++;
                        nullStatementsAdded += addedInFunc;
                    }
                    else
                    {
                        for (int k = idx; k <= endIdx; k++)
                            outputLines.Add(rawLines[k]);
                    }

                    idx = endIdx + 1;
                    continue;
                }
            }

            outputLines.Add(rawLines[idx]);
            idx++;
        }

        if (functionsUpdated == 0)
            return new AutoNullResult(script, 0, 0, false);

        if (tempRetOrder.Count > 0)
        {
            var decls = tempRetOrder
                .Select(t => $"    {t} {tempRetGlobals[t]} = null")
                .ToList();

            if (globalsEndIndex >= 0 && globalsEndIndex <= outputLines.Count)
            {
                outputLines.InsertRange(globalsEndIndex, decls);
            }
            else if (firstFunctionIndex >= 0 && firstFunctionIndex <= outputLines.Count)
            {
                var block = new List<string> { "globals" };
                block.AddRange(decls);
                block.Add("endglobals");
                outputLines.InsertRange(firstFunctionIndex, block);
            }
            else
            {
                var block = new List<string> { "globals" };
                block.AddRange(decls);
                block.Add("endglobals");
                outputLines.InsertRange(0, block);
            }
        }

        return new AutoNullResult(
            string.Join(eol, outputLines),
            functionsUpdated,
            nullStatementsAdded,
            false);
    }

    private static List<string>? ProcessFunction(
        string[] rawLines,
        string[] codeLines,
        int startIdx,
        int endIdx,
        string returnType,
        HashSet<string> leakableTypes,
        Func<string, string> getOrRegisterTempGlobal,
        out int addedCount)
    {
        addedCount = 0;

        // Avoid injecting temp globals for 'code' return types (JASS disallows global code return trick in some cases)
        bool canUseTempReturn = !string.Equals(returnType, "code", StringComparison.Ordinal) &&
                                !string.Equals(returnType, "nothing", StringComparison.Ordinal);

        var localOrder = new List<string>();
        var localSet = new HashSet<string>(StringComparer.Ordinal);
        var everAssignedNonNull = new HashSet<string>(StringComparer.Ordinal);
        var bodyHasControlFlow = false;

        for (int k = startIdx + 1; k < endIdx; k++)
        {
            var c = codeLines[k].Trim();
            if (string.IsNullOrEmpty(c))
                continue;

            var lm = LocalDeclRegex.Match(c);
            if (lm.Success)
            {
                string typeName = lm.Groups[1].Value;
                string varName = lm.Groups[2].Value;
                string rest = lm.Groups[3].Value.Trim();

                // Skip local arrays: "local unit array u"
                if (varName == "array")
                    continue;

                if (!NonNullPrimitiveTypes.Contains(typeName) && leakableTypes.Contains(typeName))
                {
                    if (localSet.Add(varName))
                        localOrder.Add(varName);

                    if (rest.StartsWith("=", StringComparison.Ordinal))
                    {
                        var initExpr = rest.Substring(1).Trim();
                        if (!string.Equals(initExpr, "null", StringComparison.Ordinal))
                            everAssignedNonNull.Add(varName);
                    }
                }
                continue;
            }

            if (c.StartsWith("if ", StringComparison.Ordinal) || c.StartsWith("if(", StringComparison.Ordinal) ||
                c == "else" || c.StartsWith("elseif ", StringComparison.Ordinal) || c.StartsWith("elseif(", StringComparison.Ordinal) ||
                c == "loop" || c == "endif" || c == "endloop")
            {
                bodyHasControlFlow = true;
            }

            var sm = SetAssignRegex.Match(c);
            if (sm.Success)
            {
                string target = sm.Groups[1].Value;
                string expr = sm.Groups[2].Value.Trim();
                if (localSet.Contains(target) && !string.Equals(expr, "null", StringComparison.Ordinal))
                {
                    everAssignedNonNull.Add(target);
                }
            }
        }

        var candidates = localOrder.Where(n => everAssignedNonNull.Contains(n)).ToList();
        if (candidates.Count == 0)
            return null;

        // Track which locals were already explicitly set to null right before exit/return in straight-line code
        var result = new List<string>(endIdx - startIdx + candidates.Count + 4) { rawLines[startIdx] };
        var alreadyNulledAtEnd = new HashSet<string>(StringComparer.Ordinal);
        bool lastExecutableWasReturn = false;

        for (int k = startIdx + 1; k < endIdx; k++)
        {
            var raw = rawLines[k];
            var c = codeLines[k].Trim();

            if (string.IsNullOrEmpty(c))
            {
                result.Add(raw);
                continue;
            }

            var rm = ReturnRegex.Match(c);
            if (rm.Success)
            {
                string indent = GetLeadingWhitespace(raw);
                string expr = rm.Groups[1].Success ? rm.Groups[1].Value.Trim() : string.Empty;
                var toNullHere = candidates.Where(n => !alreadyNulledAtEnd.Contains(n)).ToList();

                if (toNullHere.Count > 0)
                {
                    if (string.IsNullOrEmpty(expr))
                    {
                        foreach (var v in toNullHere)
                        {
                            result.Add($"{indent}set {v} = null");
                            addedCount++;
                        }
                        result.Add(raw);
                    }
                    else
                    {
                        bool exprRefsCandidate = toNullHere.Any(v => ContainsIdentifier(expr, v));
                        if (!exprRefsCandidate)
                        {
                            foreach (var v in toNullHere)
                            {
                                result.Add($"{indent}set {v} = null");
                                addedCount++;
                            }
                            result.Add(raw);
                        }
                        else if (canUseTempReturn)
                        {
                            // Extract original return expression preserving strings/comments from raw line
                            string rawExpr = ExtractRawReturnExpression(raw);
                            string tempGlobal = getOrRegisterTempGlobal(returnType);
                            result.Add($"{indent}set {tempGlobal} = {rawExpr}");
                            foreach (var v in toNullHere)
                            {
                                result.Add($"{indent}set {v} = null");
                                addedCount++;
                            }
                            result.Add($"{indent}return {tempGlobal}");
                        }
                        else
                        {
                            // Safe fallback for rare 'returns code' referencing a handle local
                            result.Add(raw);
                        }
                    }
                }
                else
                {
                    result.Add(raw);
                }

                lastExecutableWasReturn = true;
                alreadyNulledAtEnd.Clear();
                continue;
            }

            lastExecutableWasReturn = false;

            // Update straight-line null tracking (reset conservatively around branches/loops)
            if (c.StartsWith("if ", StringComparison.Ordinal) || c.StartsWith("if(", StringComparison.Ordinal) ||
                c == "else" || c.StartsWith("elseif ", StringComparison.Ordinal) || c.StartsWith("elseif(", StringComparison.Ordinal) ||
                c == "endif" || c == "loop" || c == "endloop")
            {
                alreadyNulledAtEnd.Clear();
            }
            else
            {
                var sm = SetAssignRegex.Match(c);
                if (sm.Success)
                {
                    string target = sm.Groups[1].Value;
                    string rhs = sm.Groups[2].Value.Trim();
                    if (localSet.Contains(target))
                    {
                        if (string.Equals(rhs, "null", StringComparison.Ordinal))
                            alreadyNulledAtEnd.Add(target);
                        else
                            alreadyNulledAtEnd.Remove(target);
                    }
                }
            }

            result.Add(raw);
        }

        // Before endfunction, null any candidates if the function doesn't unconditionally end with return
        if (!lastExecutableWasReturn || bodyHasControlFlow)
        {
            if (!lastExecutableWasReturn)
            {
                var remaining = candidates.Where(n => !alreadyNulledAtEnd.Contains(n)).ToList();
                if (remaining.Count > 0)
                {
                    string bodyIndent = GuessBodyIndent(rawLines, startIdx, endIdx);
                    foreach (var v in remaining)
                    {
                        result.Add($"{bodyIndent}set {v} = null");
                        addedCount++;
                    }
                }
            }
        }

        result.Add(rawLines[endIdx]);
        return addedCount > 0 ? result : null;
    }

    private static string ExtractRawReturnExpression(string rawLine)
    {
        var stripped = StripTrailingComment(rawLine).Trim();
        if (stripped.StartsWith("return", StringComparison.Ordinal) && stripped.Length > 6)
            return stripped.Substring(6).Trim();
        return stripped;
    }

    private static string StripTrailingComment(string rawLine)
    {
        bool inString = false;
        for (int i = 0; i < rawLine.Length; i++)
        {
            char c = rawLine[i];
            if (c == '"' && (i == 0 || rawLine[i - 1] != '\\'))
                inString = !inString;
            else if (!inString && c == '/' && i + 1 < rawLine.Length && rawLine[i + 1] == '/')
                return rawLine.Substring(0, i);
        }
        return rawLine;
    }

    private static bool ContainsIdentifier(string codeExpr, string identifier)
    {
        return Regex.IsMatch(codeExpr, $@"\b{Regex.Escape(identifier)}\b");
    }

    private static string GetLeadingWhitespace(string line)
    {
        int i = 0;
        while (i < line.Length && (line[i] == ' ' || line[i] == '\t'))
            i++;
        return line.Substring(0, i);
    }

    private static string GuessBodyIndent(string[] rawLines, int startIdx, int endIdx)
    {
        for (int k = startIdx + 1; k < endIdx; k++)
        {
            if (!string.IsNullOrWhiteSpace(rawLines[k]))
            {
                var ws = GetLeadingWhitespace(rawLines[k]);
                if (ws.Length > 0)
                    return ws;
            }
        }
        return "    ";
    }

    private static string MaskLineForCodeAnalysis(string rawLine, ref bool inString)
    {
        var sb = new StringBuilder(rawLine.Length);
        int i = 0;
        int n = rawLine.Length;
        while (i < n)
        {
            if (inString)
            {
                if (rawLine[i] == '\\' && i + 1 < n)
                {
                    i += 2;
                    continue;
                }
                if (rawLine[i] == '"')
                {
                    inString = false;
                    sb.Append("\"\"");
                }
                i++;
                continue;
            }

            char c = rawLine[i];
            if (c == '"')
            {
                inString = true;
                i++;
                continue;
            }
            if (c == '\'')
            {
                i++;
                while (i < n && rawLine[i] != '\'')
                {
                    if (rawLine[i] == '\\' && i + 1 < n)
                        i += 2;
                    else
                        i++;
                }
                if (i < n) i++;
                sb.Append('0');
                continue;
            }
            if (c == '/' && i + 1 < n && rawLine[i + 1] == '/')
            {
                break;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }
}
