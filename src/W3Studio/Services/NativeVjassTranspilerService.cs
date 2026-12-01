using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using W3Studio.Models;

namespace W3Studio.Services;

public sealed class NativeTranspileResult
{
    public bool Success => Diagnostics.All(d => !string.Equals(d.Severity, "Error", StringComparison.OrdinalIgnoreCase));
    public string CompiledScript { get; set; } = string.Empty;
    public List<CompilerDiagnostic> Diagnostics { get; } = new();
    public double ElapsedSeconds { get; set; }
    public int TextMacrosExpanded { get; set; }
    public int ZincBlocksTranspiled { get; set; }
    public int LibrariesCompiled { get; set; }
    public int ScopesCompiled { get; set; }
    public int StructsLowered { get; set; }
}

/// <summary>
/// Compilador / Transpilador Nativo vJASS + Zinc en C# puro (sin ejecutables externos de 32 bits).
/// Soporta:
///   - //! textmacro / //! runtextmacro (con parámetros, optional y expansión anidada)
///   - //! import y //! novjass ... //! endnovjass
///   - Bloques //! zinc ... //! endzinc (library, struct, method, globals, {}, while, for, break, +=, ++, &&, ||, !, lambdas)
///   - library / library_once (requires/uses/needs, ordenamiento topológico, initializer, static if)
///   - scope (public / private scoping y initializers)
///   - struct / struct extends array (campos, arrays de instancia, allocate/deallocate/create/destroy/onDestroy/onInit, thistype, métodos)
///   - Fusión automática de múltiples bloques globals ... endglobals en el bloque único válido para JASS 1.27b.
/// </summary>
public static class NativeVjassTranspilerService
{
    private sealed class TextMacroDef
    {
        public string Name { get; init; } = string.Empty;
        public List<string> Parameters { get; } = new();
        public string Body { get; init; } = string.Empty;
    }

    private sealed class StructFieldInfo
    {
        public string Name { get; init; } = string.Empty;
        public string TypeName { get; init; } = "integer";
        public bool IsStatic { get; init; }
        public bool IsArray { get; init; }
        public int ArraySize { get; init; }
        public bool IsPrivate { get; init; }
        public bool IsPublic { get; init; }
        public string? DefaultValue { get; init; }
    }

    private sealed class StructMethodInfo
    {
        public string Name { get; init; } = string.Empty;
        public string ParamsRaw { get; init; } = "nothing";
        public string ReturnType { get; init; } = "nothing";
        public bool IsStatic { get; init; }
        public bool IsPrivate { get; init; }
        public bool IsPublic { get; init; }
        public List<(string TypeName, string Name)> Parameters { get; } = new();
        public List<string> BodyLines { get; } = new();
    }

    private sealed class StructDef
    {
        public string OriginalName { get; init; } = string.Empty;
        public string MangledName { get; set; } = string.Empty;
        public string Visibility { get; init; } = string.Empty; // "", "private", "public"
        public string? ExtendsType { get; init; }
        public bool ExtendsArray => string.Equals(ExtendsType, "array", StringComparison.Ordinal);
        public string? ContainerPrefix { get; init; }
        public Dictionary<string, StructFieldInfo> Fields { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, StructMethodInfo> Methods { get; } = new(StringComparer.Ordinal);
        public bool HasCustomCreate => Methods.ContainsKey("create");
        public bool HasOnDestroy => Methods.ContainsKey("onDestroy");
        public bool HasOnInit => Methods.ContainsKey("onInit");
    }

    private sealed class ContainerBlock
    {
        public bool IsLibrary { get; init; }
        public bool IsOnce { get; init; }
        public string Name { get; init; } = string.Empty;
        public string? Initializer { get; set; }
        public List<(string Name, bool Optional)> Requirements { get; } = new();
        public int DeclarationOrder { get; init; }
        public List<string> Lines { get; set; } = new();
    }

    private sealed class ZincContext
    {
        public int AnonCounter;
        public List<string> EmittedTopHelpers { get; } = new();
    }

    public static string NormalizeWc3ScriptLineEndings(string? scriptText)
    {
        if (string.IsNullOrEmpty(scriptText))
            return string.Empty;
        // Block O6 (OpenWar3 lexer.ts): strip UTF-8 BOM and normalize CRLF + bare CR (old-Mac / map-protector scripts like DotA 6.71b)
        return scriptText.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
    }

    public static bool ContainsVjassOrZincConstructs(string scriptText)
    {
        if (string.IsNullOrWhiteSpace(scriptText))
            return false;

        string normalized = NormalizeWc3ScriptLineEndings(scriptText);
        if (Regex.IsMatch(
            normalized,
            @"^\s*(?:library|library_once|endlibrary|scope|endscope|struct|endstruct|static\s+if)\b|^\s*//!\s*(?:import|textmacro|runtextmacro|zinc|novjass)",
            RegexOptions.Multiline))
        {
            return true;
        }

        // Check for multiple scattered globals ... endglobals blocks
        int globalsCount = Regex.Matches(normalized, @"^\s*globals\b", RegexOptions.Multiline).Count;
        return globalsCount > 1;
    }

    public static NativeTranspileResult Transpile(
        string scriptText,
        string sourceLabel = "war3map.j",
        string? baseDirectory = null)
    {
        var sw = Stopwatch.StartNew();
        var result = new NativeTranspileResult();

        if (string.IsNullOrEmpty(scriptText))
        {
            result.CompiledScript = string.Empty;
            sw.Stop();
            result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
            return result;
        }

        string eol = scriptText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string normalized = NormalizeWc3ScriptLineEndings(scriptText);

        // 1. Protect //! novjass ... //! endnovjass blocks
        var novjassBlocks = new List<string>();
        normalized = ExtractNoVjassBlocks(normalized, novjassBlocks);

        // 2. Resolve //! import directives (when baseDirectory is provided)
        normalized = ResolveImports(normalized, baseDirectory, sourceLabel, result, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        // 3. Strip /* ... */ multiline comments safely outside strings and //! directives
        normalized = StripBlockComments(normalized);

        // 4. Expand //! textmacro / //! runtextmacro (with nested expansion support)
        normalized = ExpandTextMacros(normalized, sourceLabel, result);

        // 5. Transpile //! zinc ... //! endzinc blocks into clean vJASS
        normalized = TranspileZincBlocks(normalized, sourceLabel, result);

        // 6. Resolve library / scope blocks, static if, structs, visibility mangling & global merging
        string compiled = CompileVjassTree(normalized, sourceLabel, result);

        // 7. Restore //! novjass blocks
        compiled = RestoreNoVjassBlocks(compiled, novjassBlocks);

        if (!string.Equals(eol, "\n", StringComparison.Ordinal))
            compiled = compiled.Replace("\n", eol);

        result.CompiledScript = compiled;
        sw.Stop();
        result.ElapsedSeconds = sw.Elapsed.TotalSeconds;

        if (result.Success)
        {
            result.Diagnostics.Add(new CompilerDiagnostic
            {
                Severity = "Info",
                Line = 1,
                Source = "Compilador Nativo vJASS/Zinc",
                TriggerOrFile = sourceLabel,
                Message = $"Transpilación nativa C# completada en {result.ElapsedSeconds * 1000:F0} ms " +
                          $"({result.LibrariesCompiled} libraries, {result.ScopesCompiled} scopes, {result.StructsLowered} structs, " +
                          $"{result.ZincBlocksTranspiled} bloques Zinc, {result.TextMacrosExpanded} textmacros)."
            });
        }

        return result;
    }

    // =========================================================================
    // 1. //! novjass Protection
    // =========================================================================
    private static string ExtractNoVjassBlocks(string text, List<string> blocks)
    {
        var lines = text.Split('\n');
        var sb = new StringBuilder(text.Length);
        bool inBlock = false;
        var cur = new StringBuilder();

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (!inBlock && Regex.IsMatch(trimmed, @"^//!\s*novjass\b"))
            {
                inBlock = true;
                cur.Clear();
                continue;
            }
            if (inBlock && Regex.IsMatch(trimmed, @"^//!\s*endnovjass\b"))
            {
                inBlock = false;
                int idx = blocks.Count;
                blocks.Add(cur.ToString().TrimEnd('\n'));
                sb.Append("__W3S_NOVJASS_").Append(idx).Append("__\n");
                continue;
            }
            if (inBlock)
            {
                cur.Append(line).Append('\n');
            }
            else
            {
                sb.Append(line).Append('\n');
            }
        }

        if (inBlock)
        {
            sb.Append(cur);
        }
        return sb.ToString();
    }

    private static string RestoreNoVjassBlocks(string text, List<string> blocks)
    {
        for (int i = 0; i < blocks.Count; i++)
        {
            text = text.Replace($"__W3S_NOVJASS_{i}__", blocks[i], StringComparison.Ordinal);
        }
        return text;
    }

    // =========================================================================
    // 2. //! import Resolution
    // =========================================================================
    private static string ResolveImports(
        string text,
        string? baseDirectory,
        string sourceLabel,
        NativeTranspileResult result,
        HashSet<string> visitedFiles)
    {
        if (!text.Contains("import", StringComparison.Ordinal))
            return text;

        var lines = text.Split('\n');
        var sb = new StringBuilder(text.Length);

        for (int i = 0; i < lines.Length; i++)
        {
            var m = Regex.Match(lines[i], @"^\s*//!\s*import\s+(?:(vjass|zinc)\s+)?""([^""]+)""\s*$");
            if (!m.Success)
            {
                sb.Append(lines[i]).Append('\n');
                continue;
            }

            string mode = m.Groups[1].Value;
            string relPath = m.Groups[2].Value;
            string? resolved = null;

            if (Path.IsPathRooted(relPath) && File.Exists(relPath))
                resolved = Path.GetFullPath(relPath);
            else if (!string.IsNullOrWhiteSpace(baseDirectory))
            {
                var candidate = Path.GetFullPath(Path.Combine(baseDirectory, relPath));
                if (File.Exists(candidate))
                    resolved = candidate;
            }

            if (resolved == null)
            {
                result.Diagnostics.Add(new CompilerDiagnostic
                {
                    Severity = "Error",
                    Line = i + 1,
                    Source = "vJASS Import",
                    TriggerOrFile = sourceLabel,
                    Message = $"No se pudo resolver '//! import \"{relPath}\"'."
                });
                continue;
            }

            if (!visitedFiles.Add(resolved))
                continue;

            string imported = File.ReadAllText(resolved).Replace("\r\n", "\n");
            imported = ResolveImports(imported, Path.GetDirectoryName(resolved), Path.GetFileName(resolved), result, visitedFiles);
            if (string.Equals(mode, "zinc", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append("//! zinc\n").Append(imported).Append("\n//! endzinc\n");
            }
            else
            {
                sb.Append(imported).Append('\n');
            }
        }

        return sb.ToString();
    }

    // =========================================================================
    // 3. Block Comment Stripping (Respects Strings, Rawcodes & // Directives)
    // =========================================================================
    private static string StripBlockComments(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool inString = false;
        bool inRawcode = false;
        bool inLineComment = false;
        bool inBlockComment = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            char next = i + 1 < text.Length ? text[i + 1] : '\0';

            if (inBlockComment)
            {
                if (c == '*' && next == '/')
                {
                    inBlockComment = false;
                    i++;
                }
                else if (c == '\n')
                {
                    sb.Append('\n');
                }
                continue;
            }

            if (inLineComment)
            {
                sb.Append(c);
                if (c == '\n') inLineComment = false;
                continue;
            }

            if (inString)
            {
                sb.Append(c);
                if (c == '\\' && next != '\0')
                {
                    sb.Append(next);
                    i++;
                }
                else if (c == '"')
                {
                    inString = false;
                }
                continue;
            }

            if (inRawcode)
            {
                sb.Append(c);
                if (c == '\'') inRawcode = false;
                continue;
            }

            if (c == '"')
            {
                inString = true;
                sb.Append(c);
            }
            else if (c == '\'')
            {
                inRawcode = true;
                sb.Append(c);
            }
            else if (c == '/' && next == '/')
            {
                inLineComment = true;
                sb.Append("//");
                i++;
            }
            else if (c == '/' && next == '*')
            {
                inBlockComment = true;
                i++;
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    // =========================================================================
    // 4. //! textmacro & //! runtextmacro Expansion
    // =========================================================================
    private static string ExpandTextMacros(string text, string sourceLabel, NativeTranspileResult result)
    {
        var macros = new Dictionary<string, TextMacroDef>(StringComparer.Ordinal);
        var lines = text.Split('\n');
        var withoutDefs = new StringBuilder(text.Length);

        bool inMacro = false;
        string curName = string.Empty;
        var curParams = new List<string>();
        var curBody = new StringBuilder();
        int macroStartLine = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (!inMacro)
            {
                var mStart = Regex.Match(trimmed, @"^//!\s*textmacro\s+([A-Za-z_][A-Za-z0-9_]*)(?:\s+takes\s+(.*))?$");
                if (mStart.Success)
                {
                    inMacro = true;
                    macroStartLine = i + 1;
                    curName = mStart.Groups[1].Value;
                    curParams.Clear();
                    curBody.Clear();

                    var rawParams = mStart.Groups[2].Value.Trim();
                    if (!string.IsNullOrEmpty(rawParams) && !string.Equals(rawParams, "nothing", StringComparison.Ordinal))
                    {
                        foreach (var p in rawParams.Split(','))
                        {
                            var pn = p.Trim();
                            if (!string.IsNullOrEmpty(pn))
                                curParams.Add(pn);
                        }
                    }
                    continue;
                }
                withoutDefs.Append(lines[i]).Append('\n');
            }
            else
            {
                if (Regex.IsMatch(trimmed, @"^//!\s*endtextmacro\b"))
                {
                    var def = new TextMacroDef { Name = curName, Body = curBody.ToString().TrimEnd('\n') };
                    def.Parameters.AddRange(curParams);
                    macros[curName] = def;
                    inMacro = false;
                }
                else
                {
                    curBody.Append(lines[i]).Append('\n');
                }
            }
        }

        if (inMacro)
        {
            result.Diagnostics.Add(new CompilerDiagnostic
            {
                Severity = "Error",
                Line = macroStartLine,
                Source = "vJASS TextMacro",
                TriggerOrFile = sourceLabel,
                Message = $"Textmacro '{curName}' abierto sin '//! endtextmacro'."
            });
            return text;
        }

        string current = withoutDefs.ToString();
        for (int pass = 0; pass < 64; pass++)
        {
            bool changed = false;
            var curLines = current.Split('\n');
            var sb = new StringBuilder(current.Length);

            for (int i = 0; i < curLines.Length; i++)
            {
                var line = curLines[i];
                var mRun = Regex.Match(line, @"^\s*//!\s*runtextmacro\s+(?:(optional)\s+)?([A-Za-z_][A-Za-z0-9_]*)\s*\((.*)\)\s*$");
                if (!mRun.Success)
                {
                    // Allow parameterless invocation without parentheses if ever written
                    var mRunNoParen = Regex.Match(line, @"^\s*//!\s*runtextmacro\s+(?:(optional)\s+)?([A-Za-z_][A-Za-z0-9_]*)\s*$");
                    if (!mRunNoParen.Success)
                    {
                        sb.Append(line).Append('\n');
                        continue;
                    }
                    mRun = mRunNoParen;
                }

                bool isOptional = !string.IsNullOrEmpty(mRun.Groups[1].Value);
                string macroName = mRun.Groups[2].Value;
                string argsRaw = mRun.Groups.Count > 3 ? mRun.Groups[3].Value : string.Empty;

                if (!macros.TryGetValue(macroName, out var macroDef))
                {
                    if (!isOptional)
                    {
                        result.Diagnostics.Add(new CompilerDiagnostic
                        {
                            Severity = "Error",
                            Line = i + 1,
                            Source = "vJASS TextMacro",
                            TriggerOrFile = sourceLabel,
                            Message = $"Textmacro '{macroName}' no existe."
                        });
                    }
                    continue;
                }

                var args = ParseMacroArgs(argsRaw);
                if (macroDef.Parameters.Count > 0 && args.Count != macroDef.Parameters.Count)
                {
                    result.Diagnostics.Add(new CompilerDiagnostic
                    {
                        Severity = "Error",
                        Line = i + 1,
                        Source = "vJASS TextMacro",
                        TriggerOrFile = sourceLabel,
                        Message = $"Textmacro '{macroName}' espera {macroDef.Parameters.Count} argumento(s) y recibió {args.Count}."
                    });
                    continue;
                }

                string expanded = macroDef.Body;
                for (int p = 0; p < macroDef.Parameters.Count && p < args.Count; p++)
                {
                    expanded = expanded.Replace($"${macroDef.Parameters[p]}$", args[p], StringComparison.Ordinal);
                }

                sb.Append(expanded).Append('\n');
                result.TextMacrosExpanded++;
                changed = true;
            }

            current = sb.ToString();
            if (!changed) break;
        }

        return current;
    }

    private static List<string> ParseMacroArgs(string raw)
    {
        var args = new List<string>();
        if (string.IsNullOrWhiteSpace(raw))
            return args;

        var cur = new StringBuilder();
        bool inQuotes = false;
        bool hasQuotes = false;
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < raw.Length && raw[i + 1] == '"')
                {
                    cur.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                    hasQuotes = true;
                }
            }
            else if (c == ',' && !inQuotes)
            {
                args.Add(hasQuotes ? cur.ToString() : cur.ToString().Trim());
                cur.Clear();
                hasQuotes = false;
            }
            else
            {
                if (inQuotes || !char.IsWhiteSpace(c) || cur.Length > 0)
                    cur.Append(c);
            }
        }
        args.Add(hasQuotes ? cur.ToString() : cur.ToString().Trim());
        return args;
    }

    // =========================================================================
    // 5. //! zinc ... //! endzinc -> vJASS Transpiler
    // =========================================================================
    private static string TranspileZincBlocks(string text, string sourceLabel, NativeTranspileResult result)
    {
        if (!text.Contains("zinc", StringComparison.Ordinal))
            return text;

        var lines = text.Split('\n');
        var sb = new StringBuilder(text.Length);
        bool inZinc = false;
        int zincStartLine = 1;
        var zincBuf = new StringBuilder();
        var ctx = new ZincContext();

        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (!inZinc && Regex.IsMatch(trimmed, @"^//!\s*zinc\b"))
            {
                inZinc = true;
                zincStartLine = i + 1;
                zincBuf.Clear();
                continue;
            }
            if (inZinc && Regex.IsMatch(trimmed, @"^//!\s*endzinc\b"))
            {
                inZinc = false;
                result.ZincBlocksTranspiled++;
                string converted = ConvertZincSource(zincBuf.ToString(), zincStartLine, sourceLabel, result, ctx);
                sb.Append(converted).Append('\n');
                continue;
            }

            if (inZinc)
                zincBuf.Append(lines[i]).Append('\n');
            else
                sb.Append(lines[i]).Append('\n');
        }

        if (inZinc)
        {
            result.Diagnostics.Add(new CompilerDiagnostic
            {
                Severity = "Error",
                Line = zincStartLine,
                Source = "Zinc",
                TriggerOrFile = sourceLabel,
                Message = $"Bloque '//! zinc' abierto en la línea {zincStartLine} sin '//! endzinc'."
            });
        }

        return sb.ToString();
    }

    private static string ConvertZincSource(
        string src,
        int baseLine,
        string sourceLabel,
        NativeTranspileResult result,
        ZincContext ctx)
    {
        // Strip single-line // comments cleanly (respecting strings) before brace parsing
        string clean = StripZincComments(src);
        var outSb = new StringBuilder();
        int pos = 0;
        EmitZincTopLevelItems(clean, ref pos, clean.Length, inLibrary: false, libraryName: string.Empty, outSb, baseLine, sourceLabel, result, ctx);
        return outSb.ToString();
    }

    private static string StripZincComments(string src)
    {
        var lines = src.Split('\n');
        var sb = new StringBuilder(src.Length);
        foreach (var line in lines)
        {
            sb.Append(StripLineCommentRespectingStrings(line)).Append('\n');
        }
        return sb.ToString();
    }

    private static void SkipWs(string s, ref int pos, int end)
    {
        while (pos < end && char.IsWhiteSpace(s[pos])) pos++;
    }

    private static int FindMatchingBrace(string s, int openBracePos, int end)
    {
        int depth = 0;
        bool inString = false;
        bool inRaw = false;
        for (int i = openBracePos; i < end; i++)
        {
            char c = s[i];
            if (inString)
            {
                if (c == '\\' && i + 1 < end) i++;
                else if (c == '"') inString = false;
                continue;
            }
            if (inRaw)
            {
                if (c == '\'') inRaw = false;
                continue;
            }
            if (c == '"') inString = true;
            else if (c == '\'') inRaw = true;
            else if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static int FindStatementEndOutsideDelims(string s, int start, int end)
    {
        int paren = 0, bracket = 0, brace = 0;
        bool inString = false;
        bool inRaw = false;
        for (int i = start; i < end; i++)
        {
            char c = s[i];
            if (inString)
            {
                if (c == '\\' && i + 1 < end) i++;
                else if (c == '"') inString = false;
                continue;
            }
            if (inRaw)
            {
                if (c == '\'') inRaw = false;
                continue;
            }
            if (c == '"') inString = true;
            else if (c == '\'') inRaw = true;
            else if (c == '(') paren++;
            else if (c == ')') paren--;
            else if (c == '[') bracket++;
            else if (c == ']') bracket--;
            else if (c == '{')
            {
                if (paren == 0 && bracket == 0 && brace == 0) return i;
                brace++;
            }
            else if (c == '}') brace--;
            else if (c == ';' && paren == 0 && bracket == 0 && brace == 0)
            {
                return i;
            }
        }
        return end;
    }

    private static void EmitZincTopLevelItems(
        string s,
        ref int pos,
        int end,
        bool inLibrary,
        string libraryName,
        StringBuilder outSb,
        int baseLine,
        string sourceLabel,
        NativeTranspileResult result,
        ZincContext ctx)
    {
        var globalDecls = new List<string>();
        var bodyItems = new StringBuilder();
        string? detectedOnInit = null;

        while (true)
        {
            SkipWs(s, ref pos, end);
            if (pos >= end) break;

            // Check for closing brace of outer block
            if (s[pos] == '}') { pos++; break; }

            // Look ahead for either '{' or ';' at depth 0
            int delim = FindStatementEndOutsideDelims(s, pos, end);
            if (delim >= end) break;

            string header = s.Substring(pos, delim - pos).Trim();
            if (s[delim] == '{')
            {
                int closeBrace = FindMatchingBrace(s, delim, end);
                if (closeBrace < 0)
                {
                    result.Diagnostics.Add(new CompilerDiagnostic
                    {
                        Severity = "Error",
                        Line = baseLine,
                        Source = "Zinc",
                        TriggerOrFile = sourceLabel,
                        Message = $"Llave '{{' sin cerrar en Zinc cerca de '{header}'."
                    });
                    pos = end;
                    break;
                }

                string blockInner = s.Substring(delim + 1, closeBrace - delim - 1);
                pos = closeBrace + 1;

                // 1) library Name [requires ...] { ... }
                var mLib = Regex.Match(header, @"^(library|library_once)\s+([A-Za-z_][A-Za-z0-9_]*)(?:\s+(requires|uses|needs)\s+(.+))?$");
                if (mLib.Success)
                {
                    string kw = mLib.Groups[1].Value;
                    string libName = mLib.Groups[2].Value;
                    string reqKw = mLib.Groups[3].Value;
                    string reqList = mLib.Groups[4].Value.Trim();

                    var innerSb = new StringBuilder();
                    int p2 = 0;
                    var innerCtx = new ZincContext();
                    string initName = string.Empty;

                    // Convert library body
                    EmitZincLibraryBody(blockInner, ref p2, blockInner.Length, libName, innerSb, out initName, baseLine, sourceLabel, result, innerCtx);

                    outSb.Append(kw).Append(' ').Append(libName);
                    if (!string.IsNullOrEmpty(initName))
                        outSb.Append(" initializer ").Append(initName);
                    if (!string.IsNullOrEmpty(reqKw) && !string.IsNullOrEmpty(reqList))
                    {
                        string reqNorm = Regex.Replace(reqList, @"\s+", " ").Replace(" ,", ",");
                        outSb.Append(' ').Append(reqKw).Append(' ').Append(reqNorm);
                    }
                    outSb.Append('\n');
                    outSb.Append(innerSb);
                    outSb.Append("endlibrary\n");
                    continue;
                }

                // 2) static if (...) { ... } else { ... }
                var mStaticIf = Regex.Match(header, @"^static\s+if\s*\((.+)\)$");
                if (mStaticIf.Success)
                {
                    string cond = ConvertZincExpr(mStaticIf.Groups[1].Value, ctx);
                    var subSb = new StringBuilder();
                    int p2 = 0;
                    EmitZincTopLevelItems(blockInner, ref p2, blockInner.Length, inLibrary, libraryName, subSb, baseLine, sourceLabel, result, ctx);
                    bodyItems.Append($"static if {cond} then\n").Append(subSb);

                    SkipWs(s, ref pos, end);
                    while (pos + 4 <= end && s.Substring(pos).StartsWith("else", StringComparison.Ordinal))
                    {
                        int afterElse = pos + 4;
                        SkipWs(s, ref afterElse, end);
                        if (afterElse < end && s[afterElse] == '{')
                        {
                            int ebClose = FindMatchingBrace(s, afterElse, end);
                            if (ebClose < 0) break;
                            string elseInner = s.Substring(afterElse + 1, ebClose - afterElse - 1);
                            pos = ebClose + 1;
                            var elseSb = new StringBuilder();
                            int p3 = 0;
                            EmitZincTopLevelItems(elseInner, ref p3, elseInner.Length, inLibrary, libraryName, elseSb, baseLine, sourceLabel, result, ctx);
                            bodyItems.Append("else\n").Append(elseSb);
                            break;
                        }
                        else break;
                    }
                    bodyItems.Append("endif\n");
                    continue;
                }

                // 3) [public|private] struct Name [extends ...] { ... }
                var mStruct = Regex.Match(header, @"^(?:(public|private)\s+)?struct\s*(?:\[\s*\d*\s*\]\s*)?([A-Za-z_][A-Za-z0-9_]*)(?:\s+extends\s+([A-Za-z_][A-Za-z0-9_]*))?$");
                if (mStruct.Success)
                {
                    string vis = mStruct.Groups[1].Value;
                    string sName = mStruct.Groups[2].Value;
                    string ext = mStruct.Groups[3].Value;
                    string visPrefix = string.IsNullOrEmpty(vis) ? string.Empty : vis + " ";
                    string extClause = string.IsNullOrEmpty(ext) ? string.Empty : $" extends {ext}";
                    string structConverted = ConvertZincStructBody(blockInner, baseLine, sourceLabel, result, ctx);
                    if (ctx.EmittedTopHelpers.Count > 0)
                    {
                        foreach (var helper in ctx.EmittedTopHelpers)
                            bodyItems.Append(helper).Append('\n');
                        ctx.EmittedTopHelpers.Clear();
                    }
                    bodyItems.Append($"{visPrefix}struct {sName}{extClause}\n");
                    bodyItems.Append(structConverted);
                    bodyItems.Append("endstruct\n");
                    continue;
                }

                // 4) [public|private] function name(params) [-> retType] { ... }
                var mFunc = Regex.Match(header, @"^(?:(public|private)\s+)?function\s+([A-Za-z_][A-Za-z0-9_]*)\s*\((.*)\)\s*(?:->\s*([A-Za-z_][A-Za-z0-9_]*))?$");
                if (mFunc.Success)
                {
                    string vis = mFunc.Groups[1].Value;
                    string fnName = mFunc.Groups[2].Value;
                    string pList = mFunc.Groups[3].Value.Trim();
                    string retType = string.IsNullOrEmpty(mFunc.Groups[4].Value) ? "nothing" : mFunc.Groups[4].Value;

                    if (inLibrary && string.Equals(fnName, "onInit", StringComparison.Ordinal))
                    {
                        vis = "private";
                        detectedOnInit = $"{libraryName}__onInit";
                    }

                    string jassParams = ConvertZincParamList(pList);
                    string visPrefix = string.IsNullOrEmpty(vis) ? string.Empty : vis + " ";
                    string convertedBody = ConvertZincFunctionBody(blockInner, baseLine, sourceLabel, result, ctx);

                    if (ctx.EmittedTopHelpers.Count > 0)
                    {
                        foreach (var helper in ctx.EmittedTopHelpers)
                            bodyItems.Append(helper).Append('\n');
                        ctx.EmittedTopHelpers.Clear();
                    }
                    bodyItems.Append($"{visPrefix}function {fnName} takes {jassParams} returns {retType}\n");
                    bodyItems.Append(convertedBody);
                    bodyItems.Append("endfunction\n");
                    continue;
                }

                // 5) Fallback unknown braced block
                bodyItems.Append($"// [Zinc unrecognized block: {header}]\n");
            }
            else
            {
                // Semicolon-terminated global declaration: [public|private] [constant] type decl1, decl2;
                pos = delim + 1;
                if (string.IsNullOrWhiteSpace(header)) continue;

                foreach (var gLine in ConvertZincGlobalDeclaration(header, ctx))
                {
                    globalDecls.Add(gLine);
                }
            }
        }

        if (globalDecls.Count > 0)
        {
            outSb.Append("globals\n");
            foreach (var g in globalDecls)
                outSb.Append("    ").Append(g).Append('\n');
            outSb.Append("endglobals\n");
        }
        outSb.Append(bodyItems);

        if (inLibrary && !string.IsNullOrEmpty(detectedOnInit))
        {
            outSb.Insert(0, $"//__ZINC_ONINIT__:{detectedOnInit}\n");
        }
    }

    private static void EmitZincLibraryBody(
        string blockInner,
        ref int pos,
        int end,
        string libName,
        StringBuilder outSb,
        out string initName,
        int baseLine,
        string sourceLabel,
        NativeTranspileResult result,
        ZincContext ctx)
    {
        var tmp = new StringBuilder();
        EmitZincTopLevelItems(blockInner, ref pos, end, inLibrary: true, libName, tmp, baseLine, sourceLabel, result, ctx);
        string raw = tmp.ToString();
        initName = string.Empty;
        var m = Regex.Match(raw, @"^//__ZINC_ONINIT__:([^\r\n]+)\n");
        if (m.Success)
        {
            initName = m.Groups[1].Value;
            raw = raw.Substring(m.Length);
        }
        outSb.Append(raw);
    }

    private static string ConvertZincStructBody(
        string body,
        int baseLine,
        string sourceLabel,
        NativeTranspileResult result,
        ZincContext ctx)
    {
        var sb = new StringBuilder();
        int pos = 0;
        int end = body.Length;

        while (true)
        {
            SkipWs(body, ref pos, end);
            if (pos >= end) break;
            int delim = FindStatementEndOutsideDelims(body, pos, end);
            if (delim >= end) break;
            string header = body.Substring(pos, delim - pos).Trim();

            if (body[delim] == '{')
            {
                int closeBrace = FindMatchingBrace(body, delim, end);
                if (closeBrace < 0)
                {
                    pos = end;
                    break;
                }
                string inner = body.Substring(delim + 1, closeBrace - delim - 1);
                pos = closeBrace + 1;

                // [public|private] [static] method name(params) [-> ret] { ... }
                var mMeth = Regex.Match(header, @"^(?:(public|private)\s+)?(?:(static)\s+)?method\s+([A-Za-z_][A-Za-z0-9_]*)\s*\((.*)\)\s*(?:->\s*([A-Za-z_][A-Za-z0-9_]*))?$");
                if (mMeth.Success)
                {
                    string vis = mMeth.Groups[1].Value;
                    string stat = mMeth.Groups[2].Value;
                    string mName = mMeth.Groups[3].Value;
                    string pList = mMeth.Groups[4].Value.Trim();
                    string ret = string.IsNullOrEmpty(mMeth.Groups[5].Value) ? "nothing" : mMeth.Groups[5].Value;

                    string visP = string.IsNullOrEmpty(vis) ? string.Empty : vis + " ";
                    string statP = string.IsNullOrEmpty(stat) ? string.Empty : stat + " ";
                    string jassParams = ConvertZincParamList(pList);
                    string bodyText = ConvertZincFunctionBody(inner, baseLine, sourceLabel, result, ctx);

                    sb.Append($"    {visP}{statP}method {mName} takes {jassParams} returns {ret}\n");
                    sb.Append(bodyText);
                    sb.Append("    endmethod\n");
                }
            }
            else
            {
                pos = delim + 1;
                if (string.IsNullOrWhiteSpace(header)) continue;
                foreach (var fieldLine in ConvertZincFieldDeclaration(header, ctx))
                {
                    sb.Append("    ").Append(fieldLine).Append('\n');
                }
            }
        }
        return sb.ToString();
    }

    private static List<string> ConvertZincGlobalDeclaration(string header, ZincContext ctx)
    {
        // Format: [public|private] [constant] type item1, item2
        var lines = new List<string>();
        var m = Regex.Match(header, @"^(?:(public|private)\s+)?(?:(constant)\s+)?([A-Za-z_][A-Za-z0-9_]*)\s+(.+)$");
        if (!m.Success) return lines;

        string vis = m.Groups[1].Value;
        string cnst = m.Groups[2].Value;
        string typeName = m.Groups[3].Value;
        string rest = m.Groups[4].Value;

        string prefix = (string.IsNullOrEmpty(vis) ? "" : vis + " ") + (string.IsNullOrEmpty(cnst) ? "" : cnst + " ");
        foreach (var part in SplitTopLevelCommas(rest))
        {
            var mArr = Regex.Match(part.Trim(), @"^([A-Za-z_][A-Za-z0-9_]*)\s*\[\s*(\d*)\s*\]$");
            if (mArr.Success)
            {
                lines.Add($"{prefix}{typeName} array {mArr.Groups[1].Value}");
                continue;
            }
            var mInit = Regex.Match(part.Trim(), @"^([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.+)$");
            if (mInit.Success)
            {
                lines.Add($"{prefix}{typeName} {mInit.Groups[1].Value} = {ConvertZincExpr(mInit.Groups[2].Value, ctx)}");
            }
            else
            {
                lines.Add($"{prefix}{typeName} {part.Trim()}");
            }
        }
        return lines;
    }

    private static List<string> ConvertZincFieldDeclaration(string header, ZincContext ctx)
    {
        var lines = new List<string>();
        var m = Regex.Match(header, @"^(?:(public|private)\s+)?(?:(static)\s+)?(?:(constant)\s+)?([A-Za-z_][A-Za-z0-9_]*)\s+(.+)$");
        if (!m.Success) return lines;

        string vis = m.Groups[1].Value;
        string stat = m.Groups[2].Value;
        string cnst = m.Groups[3].Value;
        string typeName = m.Groups[4].Value;
        string rest = m.Groups[5].Value;

        string prefix = (string.IsNullOrEmpty(vis) ? "" : vis + " ") +
                        (string.IsNullOrEmpty(stat) ? "" : stat + " ") +
                        (string.IsNullOrEmpty(cnst) ? "" : cnst + " ");

        foreach (var part in SplitTopLevelCommas(rest))
        {
            var p = part.Trim();
            var mArr = Regex.Match(p, @"^([A-Za-z_][A-Za-z0-9_]*)\s*\[\s*(\d*)\s*\]$");
            if (mArr.Success)
            {
                string sz = mArr.Groups[2].Value;
                if (string.IsNullOrEmpty(stat))
                    lines.Add($"{prefix}{typeName} {mArr.Groups[1].Value}[{(string.IsNullOrEmpty(sz) ? "1" : sz)}]");
                else
                    lines.Add($"{prefix}{typeName} array {mArr.Groups[1].Value}");
                continue;
            }
            var mInit = Regex.Match(p, @"^([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.+)$");
            if (mInit.Success)
            {
                lines.Add($"{prefix}{typeName} {mInit.Groups[1].Value} = {ConvertZincExpr(mInit.Groups[2].Value, ctx)}");
            }
            else
            {
                lines.Add($"{prefix}{typeName} {p}");
            }
        }
        return lines;
    }

    private static string ConvertZincParamList(string pList)
    {
        if (string.IsNullOrWhiteSpace(pList) || string.Equals(pList, "nothing", StringComparison.Ordinal))
            return "nothing";

        var items = new List<string>();
        foreach (var p in pList.Split(','))
        {
            var pt = Regex.Replace(p.Trim(), @"\s+", " ");
            if (!string.IsNullOrEmpty(pt))
                items.Add(pt);
        }
        return items.Count == 0 ? "nothing" : string.Join(", ", items);
    }

    private static string ConvertZincFunctionBody(
        string body,
        int baseLine,
        string sourceLabel,
        NativeTranspileResult result,
        ZincContext ctx)
    {
        var hoistedLocals = new List<string>();
        var execStmts = new List<string>();
        int pos = 0;
        EmitZincStatements(body, ref pos, body.Length, hoistedLocals, execStmts, indent: "    ", baseLine, sourceLabel, result, ctx, allowInitialLocalInit: true);

        var sb = new StringBuilder();
        foreach (var l in hoistedLocals)
            sb.Append("    ").Append(l).Append('\n');
        foreach (var st in execStmts)
            sb.Append(st).Append('\n');
        return sb.ToString();
    }

    private static readonly HashSet<string> ZincStatementKeywords = new(StringComparer.Ordinal)
    {
        "if", "else", "while", "for", "return", "break", "local"
    };

    private static void EmitZincStatements(
        string s,
        ref int pos,
        int end,
        List<string> hoistedLocals,
        List<string> execStmts,
        string indent,
        int baseLine,
        string sourceLabel,
        NativeTranspileResult result,
        ZincContext ctx,
        bool allowInitialLocalInit)
    {
        bool seenExec = !allowInitialLocalInit;

        while (true)
        {
            SkipWs(s, ref pos, end);
            if (pos >= end) break;
            if (s[pos] == '}') { pos++; break; }

            int delim = FindStatementEndOutsideDelims(s, pos, end);
            if (delim >= end)
            {
                string rem = s.Substring(pos, end - pos).Trim();
                pos = end;
                if (!string.IsNullOrEmpty(rem))
                    EmitSingleZincStatement(rem, hoistedLocals, execStmts, indent, ref seenExec, ctx);
                break;
            }

            string head = s.Substring(pos, delim - pos).Trim();

            if (s[delim] == '{')
            {
                int closeBrace = FindMatchingBrace(s, delim, end);
                if (closeBrace < 0)
                {
                    result.Diagnostics.Add(new CompilerDiagnostic
                    {
                        Severity = "Error",
                        Line = baseLine,
                        Source = "Zinc",
                        TriggerOrFile = sourceLabel,
                        Message = $"Llave '{{' sin cerrar dentro de función Zinc cerca de '{head}'."
                    });
                    pos = end;
                    break;
                }
                string inner = s.Substring(delim + 1, closeBrace - delim - 1);
                pos = closeBrace + 1;
                seenExec = true;

                // 1) if (cond) { ... } else if (cond) { ... } else { ... }
                var mIf = Regex.Match(head, @"^if\s*\((.+)\)$");
                if (mIf.Success)
                {
                    execStmts.Add($"{indent}if {ConvertZincExpr(mIf.Groups[1].Value, ctx)} then");
                    int p2 = 0;
                    EmitZincStatements(inner, ref p2, inner.Length, hoistedLocals, execStmts, indent + "    ", baseLine, sourceLabel, result, ctx, allowInitialLocalInit: false);

                    while (true)
                    {
                        SkipWs(s, ref pos, end);
                        if (!s.Substring(pos, Math.Min(12, end - pos)).StartsWith("else", StringComparison.Ordinal))
                            break;

                        int pAfter = pos + 4;
                        SkipWs(s, ref pAfter, end);
                        if (s.Substring(pAfter, Math.Min(12, end - pAfter)).StartsWith("if", StringComparison.Ordinal))
                        {
                            int elifDelim = FindStatementEndOutsideDelims(s, pAfter, end);
                            if (elifDelim < end && s[elifDelim] == '{')
                            {
                                string elifHead = s.Substring(pAfter, elifDelim - pAfter).Trim();
                                var mElif = Regex.Match(elifHead, @"^if\s*\((.+)\)$");
                                int elifClose = FindMatchingBrace(s, elifDelim, end);
                                if (mElif.Success && elifClose >= 0)
                                {
                                    string elifInner = s.Substring(elifDelim + 1, elifClose - elifDelim - 1);
                                    pos = elifClose + 1;
                                    execStmts.Add($"{indent}elseif {ConvertZincExpr(mElif.Groups[1].Value, ctx)} then");
                                    int p3 = 0;
                                    EmitZincStatements(elifInner, ref p3, elifInner.Length, hoistedLocals, execStmts, indent + "    ", baseLine, sourceLabel, result, ctx, allowInitialLocalInit: false);
                                    continue;
                                }
                            }
                        }
                        else if (pAfter < end && s[pAfter] == '{')
                        {
                            int elseClose = FindMatchingBrace(s, pAfter, end);
                            if (elseClose >= 0)
                            {
                                string elseInner = s.Substring(pAfter + 1, elseClose - pAfter - 1);
                                pos = elseClose + 1;
                                execStmts.Add($"{indent}else");
                                int p3 = 0;
                                EmitZincStatements(elseInner, ref p3, elseInner.Length, hoistedLocals, execStmts, indent + "    ", baseLine, sourceLabel, result, ctx, allowInitialLocalInit: false);
                            }
                        }
                        break;
                    }

                    execStmts.Add($"{indent}endif");
                    continue;
                }

                // 2) while (cond) { ... }
                var mWhile = Regex.Match(head, @"^while\s*\((.+)\)$");
                if (mWhile.Success)
                {
                    execStmts.Add($"{indent}loop");
                    execStmts.Add($"{indent}    exitwhen not ({ConvertZincExpr(mWhile.Groups[1].Value, ctx)})");
                    int p2 = 0;
                    EmitZincStatements(inner, ref p2, inner.Length, hoistedLocals, execStmts, indent + "    ", baseLine, sourceLabel, result, ctx, allowInitialLocalInit: false);
                    execStmts.Add($"{indent}endloop");
                    continue;
                }

                // 3) for (...) { ... }
                var mFor = Regex.Match(head, @"^for\s*\((.+)\)$");
                if (mFor.Success)
                {
                    EmitZincForLoop(mFor.Groups[1].Value, inner, hoistedLocals, execStmts, indent, baseLine, sourceLabel, result, ctx);
                    continue;
                }

                // 4) static if inside function
                var mSif = Regex.Match(head, @"^static\s+if\s*\((.+)\)$");
                if (mSif.Success)
                {
                    execStmts.Add($"{indent}static if {ConvertZincExpr(mSif.Groups[1].Value, ctx)} then");
                    int p2 = 0;
                    EmitZincStatements(inner, ref p2, inner.Length, hoistedLocals, execStmts, indent + "    ", baseLine, sourceLabel, result, ctx, allowInitialLocalInit: false);
                    execStmts.Add($"{indent}endif");
                    continue;
                }
            }
            else
            {
                pos = delim + 1;
                if (!string.IsNullOrWhiteSpace(head))
                {
                    EmitSingleZincStatement(head, hoistedLocals, execStmts, indent, ref seenExec, ctx);
                }
            }
        }
    }

    private static void EmitZincForLoop(
        string headerExpr,
        string inner,
        List<string> hoistedLocals,
        List<string> execStmts,
        string indent,
        int baseLine,
        string sourceLabel,
        NativeTranspileResult result,
        ZincContext ctx)
    {
        // Style A: C-style for (init; cond; step)
        var semiParts = SplitTopLevelSemicolons(headerExpr);
        if (semiParts.Count == 3)
        {
            string init = semiParts[0].Trim();
            string cond = semiParts[1].Trim();
            string step = semiParts[2].Trim();
            bool dummyExec = true;
            if (!string.IsNullOrEmpty(init))
                EmitSingleZincStatement(init, hoistedLocals, execStmts, indent, ref dummyExec, ctx);
            execStmts.Add($"{indent}loop");
            if (!string.IsNullOrEmpty(cond))
                execStmts.Add($"{indent}    exitwhen not ({ConvertZincExpr(cond, ctx)})");
            int p2 = 0;
            EmitZincStatements(inner, ref p2, inner.Length, hoistedLocals, execStmts, indent + "    ", baseLine, sourceLabel, result, ctx, allowInitialLocalInit: false);
            if (!string.IsNullOrEmpty(step))
                EmitSingleZincStatement(step, hoistedLocals, execStmts, indent + "    ", ref dummyExec, ctx);
            execStmts.Add($"{indent}endloop");
            return;
        }

        // Style B: Zinc range loop e.g. for (0 <= i < 10) or for (10 >= i > 0)
        var mRange = Regex.Match(headerExpr.Trim(), @"^(.+?)\s*(<=|<|>=|>)\s*([A-Za-z_][A-Za-z0-9_]*)\s*(<=|<|>=|>)\s*(.+)$");
        if (mRange.Success)
        {
            string startRaw = ConvertZincExpr(mRange.Groups[1].Value, ctx);
            string op1 = mRange.Groups[2].Value;
            string varName = mRange.Groups[3].Value;
            string op2 = mRange.Groups[4].Value;
            string endRaw = ConvertZincExpr(mRange.Groups[5].Value, ctx);

            bool descending = op1.Contains('>');
            string initVal = op1 == "<" ? $"({startRaw}) + 1" : (op1 == ">" ? $"({startRaw}) - 1" : startRaw);
            string exitCond = op2 switch
            {
                "<=" => $"{varName} > ({endRaw})",
                "<" => $"{varName} >= ({endRaw})",
                ">=" => $"{varName} < ({endRaw})",
                ">" => $"{varName} <= ({endRaw})",
                _ => "true"
            };
            string stepStmt = descending ? $"set {varName} = {varName} - 1" : $"set {varName} = {varName} + 1";

            execStmts.Add($"{indent}set {varName} = {initVal}");
            execStmts.Add($"{indent}loop");
            execStmts.Add($"{indent}    exitwhen {exitCond}");
            int p2 = 0;
            EmitZincStatements(inner, ref p2, inner.Length, hoistedLocals, execStmts, indent + "    ", baseLine, sourceLabel, result, ctx, allowInitialLocalInit: false);
            execStmts.Add($"{indent}    {stepStmt}");
            execStmts.Add($"{indent}endloop");
            return;
        }

        // Fallback: for (cond) acts like while
        execStmts.Add($"{indent}loop");
        execStmts.Add($"{indent}    exitwhen not ({ConvertZincExpr(headerExpr, ctx)})");
        int p3 = 0;
        EmitZincStatements(inner, ref p3, inner.Length, hoistedLocals, execStmts, indent + "    ", baseLine, sourceLabel, result, ctx, allowInitialLocalInit: false);
        execStmts.Add($"{indent}endloop");
    }

    private static void EmitSingleZincStatement(
        string stmt,
        List<string> hoistedLocals,
        List<string> execStmts,
        string indent,
        ref bool seenExec,
        ZincContext ctx)
    {
        stmt = stmt.Trim();
        if (string.IsNullOrEmpty(stmt)) return;

        if (string.Equals(stmt, "break", StringComparison.Ordinal))
        {
            seenExec = true;
            execStmts.Add($"{indent}exitwhen true");
            return;
        }

        if (string.Equals(stmt, "return", StringComparison.Ordinal))
        {
            seenExec = true;
            execStmts.Add($"{indent}return");
            return;
        }

        var mRet = Regex.Match(stmt, @"^return\s+(.+)$");
        if (mRet.Success)
        {
            seenExec = true;
            execStmts.Add($"{indent}return {ConvertZincExpr(mRet.Groups[1].Value, ctx)}");
            return;
        }

        // Local declaration: [local] type var [= init], var2... OR type arr[];
        var mDecl = Regex.Match(stmt, @"^(?:local\s+)?([A-Za-z_][A-Za-z0-9_]*)\s+([A-Za-z_][A-Za-z0-9_]*(?:\s*\[[^\]]*\])?(?:\s*=\s*.+)?(?:\s*,\s*[A-Za-z_][A-Za-z0-9_]*(?:\s*\[[^\]]*\])?(?:\s*=\s*.+)?)*)$");
        if (mDecl.Success && !ZincStatementKeywords.Contains(mDecl.Groups[1].Value) && !stmt.StartsWith("set ", StringComparison.Ordinal) && !stmt.StartsWith("call ", StringComparison.Ordinal))
        {
            string typeName = mDecl.Groups[1].Value;
            string rest = mDecl.Groups[2].Value;
            foreach (var part in SplitTopLevelCommas(rest))
            {
                var p = part.Trim();
                var mArr = Regex.Match(p, @"^([A-Za-z_][A-Za-z0-9_]*)\s*\[\s*\]$");
                if (mArr.Success)
                {
                    hoistedLocals.Add($"local {typeName} array {mArr.Groups[1].Value}");
                    continue;
                }
                var mInit = Regex.Match(p, @"^([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.+)$");
                if (mInit.Success)
                {
                    string vName = mInit.Groups[1].Value;
                    string vInit = ConvertZincExpr(mInit.Groups[2].Value, ctx);
                    if (!seenExec)
                    {
                        hoistedLocals.Add($"local {typeName} {vName} = {vInit}");
                    }
                    else
                    {
                        hoistedLocals.Add($"local {typeName} {vName}");
                        execStmts.Add($"{indent}set {vName} = {vInit}");
                    }
                }
                else
                {
                    hoistedLocals.Add($"local {typeName} {p}");
                }
            }
            return;
        }

        seenExec = true;

        // Increment / Decrement: x++ / ++x / x-- / --x
        var mInc = Regex.Match(stmt, @"^(?:\+\+(.+)|(.+?)\+\+)$");
        if (mInc.Success)
        {
            string target = (mInc.Groups[1].Success && mInc.Groups[1].Value.Length > 0 ? mInc.Groups[1].Value : mInc.Groups[2].Value).Trim();
            execStmts.Add($"{indent}set {target} = {target} + 1");
            return;
        }
        var mDec = Regex.Match(stmt, @"^(?:--(.+)|(.+?)--)$");
        if (mDec.Success)
        {
            string target = (mDec.Groups[1].Success && mDec.Groups[1].Value.Length > 0 ? mDec.Groups[1].Value : mDec.Groups[2].Value).Trim();
            execStmts.Add($"{indent}set {target} = {target} - 1");
            return;
        }

        // Compound assignment: +=, -=, *=, /=
        var mComp = Regex.Match(stmt, @"^(.+?)\s*(\+=|-=|\*=|/=)\s*(.+)$");
        if (mComp.Success)
        {
            string lhs = mComp.Groups[1].Value.Trim();
            string op = mComp.Groups[2].Value.Substring(0, 1);
            string rhs = ConvertZincExpr(mComp.Groups[3].Value, ctx);
            execStmts.Add($"{indent}set {lhs} = ({lhs}) {op} ({rhs})");
            return;
        }

        // Regular assignment: lhs = rhs (not ==, !=, <=, >=)
        int eqIdx = FindAssignmentEqualsIndex(stmt);
        if (eqIdx > 0)
        {
            string lhs = stmt.Substring(0, eqIdx).Trim();
            if (lhs.StartsWith("set ", StringComparison.Ordinal))
                lhs = lhs.Substring(4).Trim();
            string rhs = ConvertZincExpr(stmt.Substring(eqIdx + 1), ctx);
            execStmts.Add($"{indent}set {lhs} = {rhs}");
            return;
        }

        // Function / method call
        string exprConv = ConvertZincExpr(stmt, ctx);
        if (!exprConv.StartsWith("call ", StringComparison.Ordinal))
            execStmts.Add($"{indent}call {exprConv}");
        else
            execStmts.Add($"{indent}{exprConv}");
    }

    private static int FindAssignmentEqualsIndex(string s)
    {
        int paren = 0, bracket = 0;
        bool inStr = false, inRaw = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (inStr)
            {
                if (c == '\\' && i + 1 < s.Length) i++;
                else if (c == '"') inStr = false;
                continue;
            }
            if (inRaw) { if (c == '\'') inRaw = false; continue; }
            if (c == '"') inStr = true;
            else if (c == '\'') inRaw = true;
            else if (c == '(') paren++;
            else if (c == ')') paren--;
            else if (c == '[') bracket++;
            else if (c == ']') bracket--;
            else if (c == '=' && paren == 0 && bracket == 0)
            {
                char prev = i > 0 ? s[i - 1] : '\0';
                char next = i + 1 < s.Length ? s[i + 1] : '\0';
                if (prev != '=' && prev != '!' && prev != '<' && prev != '>' && next != '=')
                    return i;
            }
        }
        return -1;
    }

    private static string ConvertZincExpr(string expr, ZincContext ctx)
    {
        expr = expr.Trim();
        if (string.IsNullOrEmpty(expr)) return expr;

        // Expand any inline anonymous Zinc functions: function(params) [-> ret] { ... }
        expr = ExpandAnonymousZincFunctions(expr, ctx);

        // Convert &&, ||, ! outside strings and rawcodes
        var sb = new StringBuilder(expr.Length + 8);
        bool inStr = false, inRaw = false;
        for (int i = 0; i < expr.Length; i++)
        {
            char c = expr[i];
            char next = i + 1 < expr.Length ? expr[i + 1] : '\0';
            if (inStr)
            {
                sb.Append(c);
                if (c == '\\' && next != '\0') { sb.Append(next); i++; }
                else if (c == '"') inStr = false;
                continue;
            }
            if (inRaw)
            {
                sb.Append(c);
                if (c == '\'') inRaw = false;
                continue;
            }
            if (c == '"') { inStr = true; sb.Append(c); }
            else if (c == '\'') { inRaw = true; sb.Append(c); }
            else if (c == '&' && next == '&') { sb.Append(" and "); i++; }
            else if (c == '|' && next == '|') { sb.Append(" or "); i++; }
            else if (c == '!' && next != '=') { sb.Append("not "); }
            else sb.Append(c);
        }
        return Regex.Replace(sb.ToString(), @"[ \t]{2,}", " ").Trim();
    }

    private static string ExpandAnonymousZincFunctions(string expr, ZincContext ctx)
    {
        while (true)
        {
            var m = Regex.Match(expr, @"\bfunction\s*\(([^)]*)\)\s*(?:->\s*([A-Za-z_][A-Za-z0-9_]*))?\s*\{");
            if (!m.Success) break;

            int openBrace = m.Index + m.Length - 1;
            int closeBrace = FindMatchingBrace(expr, openBrace, expr.Length);
            if (closeBrace < 0) break;

            string paramsRaw = m.Groups[1].Value.Trim();
            string retType = string.IsNullOrEmpty(m.Groups[2].Value) ? "nothing" : m.Groups[2].Value;
            string inner = expr.Substring(openBrace + 1, closeBrace - openBrace - 1);

            ctx.AnonCounter++;
            string anonName = $"zn__anon_{ctx.AnonCounter}";
            var dummyResult = new NativeTranspileResult();
            string convertedBody = ConvertZincFunctionBody(inner, 1, "zinc", dummyResult, ctx);
            string helper = $"private function {anonName} takes {ConvertZincParamList(paramsRaw)} returns {retType}\n{convertedBody}endfunction";
            ctx.EmittedTopHelpers.Add(helper);

            expr = expr.Substring(0, m.Index) + $"function {anonName}" + expr.Substring(closeBrace + 1);
        }
        return expr;
    }

    private static List<string> SplitTopLevelCommas(string s)
    {
        var list = new List<string>();
        int paren = 0, bracket = 0, brace = 0;
        bool inStr = false, inRaw = false;
        int start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (inStr)
            {
                if (c == '\\' && i + 1 < s.Length) i++;
                else if (c == '"') inStr = false;
                continue;
            }
            if (inRaw) { if (c == '\'') inRaw = false; continue; }
            if (c == '"') inStr = true;
            else if (c == '\'') inRaw = true;
            else if (c == '(') paren++;
            else if (c == ')') paren--;
            else if (c == '[') bracket++;
            else if (c == ']') bracket--;
            else if (c == '{') brace++;
            else if (c == '}') brace--;
            else if (c == ',' && paren == 0 && bracket == 0 && brace == 0)
            {
                list.Add(s.Substring(start, i - start));
                start = i + 1;
            }
        }
        list.Add(s.Substring(start));
        return list;
    }

    private static List<string> SplitTopLevelSemicolons(string s)
    {
        var list = new List<string>();
        int paren = 0, bracket = 0;
        bool inStr = false, inRaw = false;
        int start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (inStr)
            {
                if (c == '\\' && i + 1 < s.Length) i++;
                else if (c == '"') inStr = false;
                continue;
            }
            if (inRaw) { if (c == '\'') inRaw = false; continue; }
            if (c == '"') inStr = true;
            else if (c == '\'') inRaw = true;
            else if (c == '(') paren++;
            else if (c == ')') paren--;
            else if (c == '[') bracket++;
            else if (c == ']') bracket--;
            else if (c == ';' && paren == 0 && bracket == 0)
            {
                list.Add(s.Substring(start, i - start));
                start = i + 1;
            }
        }
        list.Add(s.Substring(start));
        return list;
    }

    // =========================================================================
    // 6. vJASS Container Parsing, Topological Sort, static if, Structs, Scoping & Globals Merging
    // =========================================================================
    private static string CompileVjassTree(string script, string sourceLabel, NativeTranspileResult result)
    {
        var lines = script.Split('\n');
        var libraries = new List<ContainerBlock>();
        var scopes = new List<ContainerBlock>();
        var topLevelLines = new List<string>();
        var seenLibraries = new HashSet<string>(StringComparer.Ordinal);
        int orderCounter = 0;

        ContainerBlock? current = null;
        int currentOpenLine = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            string code = StripLineCommentRespectingStrings(line).Trim();

            if (current == null)
            {
                var mLib = Regex.Match(
                    code,
                    @"^(library|library_once)\s+([A-Za-z_][A-Za-z0-9_]*)(?:\s+initializer\s+([A-Za-z_][A-Za-z0-9_]*))?(?:\s+(?:requires|uses|needs)\s+(.+))?$");
                if (mLib.Success)
                {
                    bool isOnce = string.Equals(mLib.Groups[1].Value, "library_once", StringComparison.Ordinal);
                    string libName = mLib.Groups[2].Value;
                    string? init = mLib.Groups[3].Success && !string.IsNullOrEmpty(mLib.Groups[3].Value) ? mLib.Groups[3].Value : null;
                    string reqRaw = mLib.Groups[4].Value;

                    currentOpenLine = i + 1;
                    current = new ContainerBlock
                    {
                        IsLibrary = true,
                        IsOnce = isOnce,
                        Name = libName,
                        Initializer = init,
                        DeclarationOrder = orderCounter++
                    };

                    if (!string.IsNullOrWhiteSpace(reqRaw))
                    {
                        foreach (var req in reqRaw.Split(','))
                        {
                            var rt = Regex.Replace(req.Trim(), @"\s+", " ");
                            if (string.IsNullOrEmpty(rt)) continue;
                            bool opt = false;
                            if (rt.StartsWith("optional ", StringComparison.Ordinal))
                            {
                                opt = true;
                                rt = rt.Substring("optional ".Length).Trim();
                            }
                            if (!string.IsNullOrEmpty(rt))
                                current.Requirements.Add((rt, opt));
                        }
                    }
                    continue;
                }

                var mScope = Regex.Match(code, @"^scope\s+([A-Za-z_][A-Za-z0-9_]*)(?:\s+initializer\s+([A-Za-z_][A-Za-z0-9_]*))?$");
                if (mScope.Success)
                {
                    currentOpenLine = i + 1;
                    current = new ContainerBlock
                    {
                        IsLibrary = false,
                        Name = mScope.Groups[1].Value,
                        Initializer = mScope.Groups[2].Success && !string.IsNullOrEmpty(mScope.Groups[2].Value) ? mScope.Groups[2].Value : null,
                        DeclarationOrder = orderCounter++
                    };
                    continue;
                }

                topLevelLines.Add(line);
            }
            else
            {
                if (current.IsLibrary && Regex.IsMatch(code, @"^endlibrary\b"))
                {
                    if (seenLibraries.Contains(current.Name))
                    {
                        if (!current.IsOnce)
                        {
                            result.Diagnostics.Add(new CompilerDiagnostic
                            {
                                Severity = "Error",
                                Line = currentOpenLine,
                                Source = "vJASS Library",
                                TriggerOrFile = sourceLabel,
                                Message = $"Library duplicada: '{current.Name}'."
                            });
                        }
                    }
                    else
                    {
                        seenLibraries.Add(current.Name);
                        libraries.Add(current);
                    }
                    current = null;
                    continue;
                }

                if (!current.IsLibrary && Regex.IsMatch(code, @"^endscope\b"))
                {
                    scopes.Add(current);
                    current = null;
                    continue;
                }

                current.Lines.Add(line);
            }
        }

        if (current != null)
        {
            result.Diagnostics.Add(new CompilerDiagnostic
            {
                Severity = "Error",
                Line = currentOpenLine,
                Source = current.IsLibrary ? "vJASS Library" : "vJASS Scope",
                TriggerOrFile = sourceLabel,
                Message = $"{(current.IsLibrary ? "Library" : "Scope")} '{current.Name}' sin cerrar."
            });
        }

        result.LibrariesCompiled = libraries.Count;
        result.ScopesCompiled = scopes.Count;

        // Topological sort of libraries
        var sortedLibraries = SortLibrariesTopologically(libraries, sourceLabel, result);

        // Collect static flags: LIBRARY_<Name> = true + constant boolean flags
        var staticFlags = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var lib in sortedLibraries)
            staticFlags[$"LIBRARY_{lib.Name}"] = true;
        CollectConstantBooleanFlags(topLevelLines, staticFlags);
        foreach (var lib in sortedLibraries) CollectConstantBooleanFlags(lib.Lines, staticFlags);
        foreach (var sc in scopes) CollectConstantBooleanFlags(sc.Lines, staticFlags);

        // Evaluate static if blocks everywhere
        topLevelLines = EvaluateStaticIfs(topLevelLines, staticFlags);
        foreach (var lib in sortedLibraries) lib.Lines = EvaluateStaticIfs(lib.Lines, staticFlags);
        foreach (var sc in scopes) sc.Lines = EvaluateStaticIfs(sc.Lines, staticFlags);

        var typeDeclLines = new List<string>();
        var mergedGlobals = new List<string>();
        var libraryOutputLines = new List<string>();
        var scopeOutputLines = new List<string>();
        var initCalls = new List<string>();
        var allStructs = new Dictionary<string, StructDef>(StringComparer.Ordinal);
        var globalVarTypes = new Dictionary<string, string>(StringComparer.Ordinal);

        // Extract top-level types & globals from topLevelLines first
        topLevelLines = ExtractTypesAndGlobals(topLevelLines, typeDeclLines, mergedGlobals, globalVarTypes);

        // Compile each library (structs + private/public mangling + globals)
        foreach (var lib in sortedLibraries)
        {
            CompileContainer(lib, mergedGlobals, libraryOutputLines, initCalls, allStructs, globalVarTypes, result, sourceLabel);
        }

        // Compile each scope
        foreach (var sc in scopes)
        {
            CompileContainer(sc, mergedGlobals, scopeOutputLines, initCalls, allStructs, globalVarTypes, result, sourceLabel);
        }

        // Lower any top-level structs
        topLevelLines = LowerStructsInLines(topLevelLines, containerPrefix: null, mergedGlobals, initCalls, allStructs, globalVarTypes, result, sourceLabel);

        // Rewrite struct member accesses (obj.field, obj.method(), Struct.staticMethod(), Struct(expr), Struct -> integer) across ALL code
        libraryOutputLines = RewriteStructAccessesAndTypes(libraryOutputLines, allStructs, globalVarTypes);
        scopeOutputLines = RewriteStructAccessesAndTypes(scopeOutputLines, allStructs, globalVarTypes);
        topLevelLines = RewriteStructAccessesAndTypes(topLevelLines, allStructs, globalVarTypes);
        for (int g = 0; g < mergedGlobals.Count; g++)
        {
            mergedGlobals[g] = LowerStructTypeInGlobalLine(mergedGlobals[g], allStructs);
        }

        // Deduplicate identical global lines? Better preserve order; emit one clean globals block
        var finalLines = new List<string>();
        if (typeDeclLines.Count > 0)
        {
            finalLines.AddRange(typeDeclLines);
        }

        if (mergedGlobals.Count > 0)
        {
            finalLines.Add("globals");
            foreach (var gl in mergedGlobals)
            {
                finalLines.Add(string.IsNullOrWhiteSpace(gl) ? string.Empty : "    " + gl.Trim());
            }
            finalLines.Add("endglobals");
        }

        finalLines.AddRange(libraryOutputLines);
        finalLines.AddRange(scopeOutputLines);

        // Inject initializers into main() right after InitGlobals() (or before InitCustomTriggers(), or at start of main)
        if (initCalls.Count > 0)
        {
            topLevelLines = InjectInitializerCallsIntoMain(topLevelLines, initCalls);
        }

        finalLines.AddRange(topLevelLines);
        return string.Join("\n", finalLines);
    }

    private static List<ContainerBlock> SortLibrariesTopologically(
        List<ContainerBlock> libraries,
        string sourceLabel,
        NativeTranspileResult result)
    {
        var byName = libraries.ToDictionary(l => l.Name, l => l, StringComparer.Ordinal);
        var inDegree = libraries.ToDictionary(l => l.Name, _ => 0, StringComparer.Ordinal);
        var dependents = libraries.ToDictionary(l => l.Name, _ => new List<string>(), StringComparer.Ordinal);

        foreach (var lib in libraries)
        {
            foreach (var (reqName, isOptional) in lib.Requirements)
            {
                if (!byName.ContainsKey(reqName))
                {
                    if (!isOptional)
                    {
                        result.Diagnostics.Add(new CompilerDiagnostic
                        {
                            Severity = "Error",
                            Line = 1,
                            Source = "vJASS Library",
                            TriggerOrFile = sourceLabel,
                            Message = $"Library '{lib.Name}' requiere '{reqName}', que no fue encontrada."
                        });
                    }
                    continue;
                }

                if (!dependents[reqName].Contains(lib.Name))
                {
                    dependents[reqName].Add(lib.Name);
                    inDegree[lib.Name]++;
                }
            }
        }

        var ready = libraries.Where(l => inDegree[l.Name] == 0).OrderBy(l => l.DeclarationOrder).ToList();
        var sorted = new List<ContainerBlock>(libraries.Count);

        while (ready.Count > 0)
        {
            var cur = ready[0];
            ready.RemoveAt(0);
            sorted.Add(cur);

            foreach (var depName in dependents[cur.Name])
            {
                inDegree[depName]--;
                if (inDegree[depName] == 0)
                {
                    ready.Add(byName[depName]);
                    ready = ready.OrderBy(l => l.DeclarationOrder).ToList();
                }
            }
        }

        if (sorted.Count < libraries.Count)
        {
            var cycleNames = string.Join(", ", libraries.Where(l => !sorted.Contains(l)).Select(l => l.Name));
            result.Diagnostics.Add(new CompilerDiagnostic
            {
                Severity = "Error",
                Line = 1,
                Source = "vJASS Library",
                TriggerOrFile = sourceLabel,
                Message = $"Dependencia circular detectada entre libraries: {cycleNames}."
            });
            foreach (var rem in libraries)
            {
                if (!sorted.Contains(rem)) sorted.Add(rem);
            }
        }

        return sorted;
    }

    private static void CollectConstantBooleanFlags(List<string> lines, Dictionary<string, bool> flags)
    {
        foreach (var line in lines)
        {
            var code = StripLineCommentRespectingStrings(line).Trim();
            var m = Regex.Match(code, @"^(?:(?:public|private)\s+)?constant\s+boolean\s+([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(true|false)\b");
            if (m.Success)
            {
                flags[m.Groups[1].Value] = string.Equals(m.Groups[2].Value, "true", StringComparison.Ordinal);
            }
        }
    }

    private static List<string> EvaluateStaticIfs(List<string> lines, Dictionary<string, bool> flags)
    {
        var output = new List<string>(lines.Count);
        var stack = new Stack<(bool BranchMatched, bool CurrentActive)>();

        foreach (var line in lines)
        {
            var code = StripLineCommentRespectingStrings(line).Trim();
            var mIf = Regex.Match(code, @"^static\s+if\s+(.+?)\s+then$");
            if (mIf.Success)
            {
                bool parentActive = stack.Count == 0 || stack.Peek().CurrentActive;
                bool cond = parentActive && EvalStaticCondition(mIf.Groups[1].Value, flags);
                stack.Push((cond, cond));
                continue;
            }
            var mElseIf = Regex.Match(code, @"^elseif\s+(.+?)\s+then$");
            if (stack.Count > 0 && mElseIf.Success)
            {
                var top = stack.Pop();
                bool parentActive = stack.Count == 0 || stack.Peek().CurrentActive;
                bool cond = parentActive && !top.BranchMatched && EvalStaticCondition(mElseIf.Groups[1].Value, flags);
                stack.Push((top.BranchMatched || cond, cond));
                continue;
            }
            if (stack.Count > 0 && Regex.IsMatch(code, @"^else\b"))
            {
                var top = stack.Pop();
                bool parentActive = stack.Count == 0 || stack.Peek().CurrentActive;
                bool cond = parentActive && !top.BranchMatched;
                stack.Push((true, cond));
                continue;
            }
            if (stack.Count > 0 && Regex.IsMatch(code, @"^endif\b"))
            {
                stack.Pop();
                continue;
            }

            if (stack.Count == 0 || stack.Peek().CurrentActive)
                output.Add(line);
        }

        return output;
    }

    private static bool EvalStaticCondition(string expr, Dictionary<string, bool> flags)
    {
        expr = expr.Trim();
        // Substitute true/false and known boolean flags, then evaluate simple 'not'/'and'/'or'/parens
        string eval = Regex.Replace(expr, @"\b([A-Za-z_][A-Za-z0-9_]*)\b", m =>
        {
            var id = m.Groups[1].Value;
            if (id is "and" or "or" or "not" or "true" or "false") return id;
            return flags.TryGetValue(id, out var b) && b ? "true" : "false";
        });

        try
        {
            var partsOr = Regex.Split(eval, @"\bor\b");
            foreach (var orTerm in partsOr)
            {
                var partsAnd = Regex.Split(orTerm, @"\band\b");
                bool andOk = true;
                foreach (var rawAtom in partsAnd)
                {
                    var atom = rawAtom.Trim().Trim('(', ')').Trim();
                    bool neg = false;
                    while (atom.StartsWith("not ", StringComparison.Ordinal))
                    {
                        neg = !neg;
                        atom = atom.Substring(4).Trim().Trim('(', ')').Trim();
                    }
                    bool val = string.Equals(atom, "true", StringComparison.Ordinal);
                    if (neg) val = !val;
                    if (!val) { andOk = false; break; }
                }
                if (andOk) return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static List<string> ExtractTypesAndGlobals(
        List<string> lines,
        List<string> typeDeclLines,
        List<string> mergedGlobals,
        Dictionary<string, string> globalVarTypes)
    {
        var remaining = new List<string>(lines.Count);
        bool inGlobals = false;

        foreach (var line in lines)
        {
            var code = StripLineCommentRespectingStrings(line).Trim();
            if (!inGlobals && Regex.IsMatch(code, @"^globals\b"))
            {
                inGlobals = true;
                continue;
            }
            if (inGlobals && Regex.IsMatch(code, @"^endglobals\b"))
            {
                inGlobals = false;
                continue;
            }
            if (inGlobals)
            {
                if (!string.IsNullOrWhiteSpace(code))
                {
                    mergedGlobals.Add(code);
                    RecordGlobalVarType(code, globalVarTypes);
                }
                continue;
            }
            if (Regex.IsMatch(code, @"^type\s+[A-Za-z_][A-Za-z0-9_]*\s+extends\s+"))
            {
                typeDeclLines.Add(line);
                continue;
            }

            remaining.Add(line);
        }

        return remaining;
    }

    private static void RecordGlobalVarType(string declCode, Dictionary<string, string> varTypes)
    {
        var m = Regex.Match(declCode, @"^(?:(?:private|public)\s+)?(?:constant\s+)?([A-Za-z_][A-Za-z0-9_]*)\s+(?:array\s+)?([A-Za-z_][A-Za-z0-9_]*)\b");
        if (m.Success)
        {
            varTypes[m.Groups[2].Value] = m.Groups[1].Value;
        }
    }

    private static void CompileContainer(
        ContainerBlock block,
        List<string> mergedGlobals,
        List<string> outputLines,
        List<string> initCalls,
        Dictionary<string, StructDef> allStructs,
        Dictionary<string, string> globalVarTypes,
        NativeTranspileResult result,
        string sourceLabel)
    {
        string prefix = block.Name;
        var containerGlobals = new List<string>();
        var bodyWithoutGlobals = new List<string>();
        bool inGlobals = false;

        foreach (var line in block.Lines)
        {
            var code = StripLineCommentRespectingStrings(line).Trim();
            if (!inGlobals && Regex.IsMatch(code, @"^globals\b"))
            {
                inGlobals = true;
                continue;
            }
            if (inGlobals && Regex.IsMatch(code, @"^endglobals\b"))
            {
                inGlobals = false;
                continue;
            }
            if (inGlobals)
            {
                if (!string.IsNullOrWhiteSpace(code))
                    containerGlobals.Add(code);
            }
            else
            {
                bodyWithoutGlobals.Add(line);
            }
        }

        // Track visibility symbols in this library/scope: origName -> mangledName
        var symbolMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var localStructs = new Dictionary<string, StructDef>(StringComparer.Ordinal);

        // 1. Globals visibility
        var loweredGlobals = new List<string>();
        foreach (var gl in containerGlobals)
        {
            var mVis = Regex.Match(gl, @"^(private|public)\s+(.+)$");
            if (mVis.Success)
            {
                bool isPriv = mVis.Groups[1].Value == "private";
                string decl = mVis.Groups[2].Value.Trim();
                var mId = Regex.Match(decl, @"^(?:constant\s+)?([A-Za-z_][A-Za-z0-9_]*)\s+(?:array\s+)?([A-Za-z_][A-Za-z0-9_]*)\b");
                if (mId.Success)
                {
                    string vName = mId.Groups[2].Value;
                    string mangled = isPriv ? $"{prefix}__{vName}" : $"{prefix}_{vName}";
                    symbolMap[vName] = mangled;
                    if (!isPriv) symbolMap[$"{prefix}_{vName}"] = mangled;
                    decl = ReplaceIdentifierOutsideStringsAndMemberAccess(decl, new Dictionary<string, string> { [vName] = mangled });
                }
                loweredGlobals.Add(decl);
            }
            else
            {
                loweredGlobals.Add(gl);
            }
        }

        // 2. Scan struct & function declarations in bodyWithoutGlobals for private/public names
        foreach (var line in bodyWithoutGlobals)
        {
            var code = StripLineCommentRespectingStrings(line).Trim();
            var mSt = Regex.Match(code, @"^(?:(private|public)\s+)?struct\s*(?:\[\s*\d*\s*\]\s*)?([A-Za-z_][A-Za-z0-9_]*)\b");
            if (mSt.Success && !string.IsNullOrEmpty(mSt.Groups[1].Value))
            {
                bool isPriv = mSt.Groups[1].Value == "private";
                string sName = mSt.Groups[2].Value;
                string mangled = isPriv ? $"{prefix}__{sName}" : $"{prefix}_{sName}";
                symbolMap[sName] = mangled;
            }

            var mFn = Regex.Match(code, @"^(?:(private|public)\s+)(?:constant\s+)?function\s+([A-Za-z_][A-Za-z0-9_]*)\b");
            if (mFn.Success)
            {
                bool isPriv = mFn.Groups[1].Value == "private";
                string fnName = mFn.Groups[2].Value;
                string mangled = isPriv ? $"{prefix}__{fnName}" : $"{prefix}_{fnName}";
                symbolMap[fnName] = mangled;
            }
        }

        // 3. Lower structs inside this container
        var bodyAfterStructs = LowerStructsInLines(
            bodyWithoutGlobals,
            containerPrefix: prefix,
            mergedGlobals: loweredGlobals,
            initCalls: initCalls,
            allStructs: allStructs,
            globalVarTypes: globalVarTypes,
            result: result,
            sourceLabel: sourceLabel,
            localStructsOut: localStructs);

        // 4. Rewrite private/public symbols inside loweredGlobals & bodyAfterStructs
        for (int g = 0; g < loweredGlobals.Count; g++)
        {
            string rewritten = ReplaceIdentifierOutsideStringsAndMemberAccess(loweredGlobals[g], symbolMap);
            mergedGlobals.Add(rewritten);
            RecordGlobalVarType(rewritten, globalVarTypes);
        }

        // Strip private/public keywords on function lines and rewrite identifiers
        foreach (var line in bodyAfterStructs)
        {
            string l = Regex.Replace(line, @"^(\s*)(?:private|public)\s+((?:constant\s+)?function\b)", "$1$2");
            l = ReplaceIdentifierOutsideStringsAndMemberAccess(l, symbolMap);
            outputLines.Add(l);
        }

        // 5. Register library/scope initializer if declared
        if (!string.IsNullOrWhiteSpace(block.Initializer))
        {
            string initResolved = symbolMap.TryGetValue(block.Initializer, out var mapped) ? mapped : block.Initializer;
            initCalls.Add($"call {initResolved}()");
        }
    }

    private static List<string> LowerStructsInLines(
        List<string> lines,
        string? containerPrefix,
        List<string> mergedGlobals,
        List<string> initCalls,
        Dictionary<string, StructDef> allStructs,
        Dictionary<string, string> globalVarTypes,
        NativeTranspileResult result,
        string sourceLabel,
        Dictionary<string, StructDef>? localStructsOut = null)
    {
        var output = new List<string>(lines.Count);
        StructDef? curStruct = null;
        StructMethodInfo? curMethod = null;
        int structStartLine = 0;

        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i];
            string code = StripLineCommentRespectingStrings(line).Trim();

            if (curStruct == null)
            {
                var mSt = Regex.Match(code, @"^(?:(private|public)\s+)?struct\s*(?:\[\s*\d*\s*\]\s*)?([A-Za-z_][A-Za-z0-9_]*)(?:\s+extends\s+([A-Za-z_][A-Za-z0-9_]*))?\s*$");
                if (mSt.Success)
                {
                    structStartLine = i + 1;
                    string vis = mSt.Groups[1].Value;
                    string origName = mSt.Groups[2].Value;
                    string? ext = mSt.Groups[3].Success && !string.IsNullOrEmpty(mSt.Groups[3].Value) ? mSt.Groups[3].Value : null;

                    string mangled = origName;
                    if (!string.IsNullOrEmpty(containerPrefix))
                    {
                        if (vis == "private") mangled = $"{containerPrefix}__{origName}";
                        else if (vis == "public") mangled = $"{containerPrefix}_{origName}";
                    }

                    curStruct = new StructDef
                    {
                        OriginalName = origName,
                        MangledName = mangled,
                        Visibility = vis,
                        ExtendsType = ext,
                        ContainerPrefix = containerPrefix
                    };
                    continue;
                }

                output.Add(line);
            }
            else
            {
                if (curMethod == null)
                {
                    if (Regex.IsMatch(code, @"^endstruct\b"))
                    {
                        result.StructsLowered++;
                        allStructs[curStruct.MangledName] = curStruct;
                        if (!string.Equals(curStruct.Visibility, "private", StringComparison.Ordinal) &&
                            !string.Equals(curStruct.OriginalName, curStruct.MangledName, StringComparison.Ordinal) &&
                            !allStructs.ContainsKey(curStruct.OriginalName))
                        {
                            allStructs[curStruct.OriginalName] = curStruct;
                        }
                        if (localStructsOut != null)
                            localStructsOut[curStruct.OriginalName] = curStruct;

                        EmitLoweredStruct(curStruct, mergedGlobals, output, initCalls, globalVarTypes);
                        curStruct = null;
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(code))
                        continue;

                    // Method header: [private|public] [static] method name takes ... returns ...
                    var mMeth = Regex.Match(code, @"^(?:(private|public)\s+)?(?:(static)\s+)?method\s+([A-Za-z_][A-Za-z0-9_]*)\s+takes\s+(.+?)\s+returns\s+([A-Za-z_][A-Za-z0-9_]*)\s*$");
                    if (mMeth.Success)
                    {
                        string mVis = mMeth.Groups[1].Value;
                        bool isStat = !string.IsNullOrEmpty(mMeth.Groups[2].Value);
                        string mName = mMeth.Groups[3].Value;
                        string pRaw = mMeth.Groups[4].Value.Trim();
                        string ret = mMeth.Groups[5].Value.Trim();

                        curMethod = new StructMethodInfo
                        {
                            Name = mName,
                            ParamsRaw = pRaw,
                            ReturnType = ret,
                            IsStatic = isStat,
                            IsPrivate = mVis == "private",
                            IsPublic = mVis == "public"
                        };

                        if (!string.Equals(pRaw, "nothing", StringComparison.Ordinal))
                        {
                            foreach (var p in pRaw.Split(','))
                            {
                                var tokens = Regex.Split(p.Trim(), @"\s+");
                                if (tokens.Length >= 2)
                                    curMethod.Parameters.Add((tokens[0], tokens[1]));
                            }
                        }
                        continue;
                    }

                    // Field declaration: [private|public] [static] [constant] type [array] name[size] [= default]
                    var mField = Regex.Match(code, @"^(?:(private|public)\s+)?(?:(static)\s+)?(?:(constant)\s+)?([A-Za-z_][A-Za-z0-9_]*)\s+(?:(array)\s+)?([A-Za-z_][A-Za-z0-9_]*)(?:\[\s*(\d+)\s*\])?(?:\s*=\s*(.+))?$");
                    if (mField.Success)
                    {
                        string fVis = mField.Groups[1].Value;
                        bool isStat = !string.IsNullOrEmpty(mField.Groups[2].Value);
                        string fType = mField.Groups[4].Value;
                        bool isArrKw = !string.IsNullOrEmpty(mField.Groups[5].Value);
                        string fName = mField.Groups[6].Value;
                        int arrSize = mField.Groups[7].Success && int.TryParse(mField.Groups[7].Value, out var sz) ? sz : 1;
                        bool isArr = isArrKw || mField.Groups[7].Success;
                        string? defVal = mField.Groups[8].Success && !string.IsNullOrEmpty(mField.Groups[8].Value) ? mField.Groups[8].Value.Trim() : null;

                        curStruct.Fields[fName] = new StructFieldInfo
                        {
                            Name = fName,
                            TypeName = fType,
                            IsStatic = isStat,
                            IsArray = isArr,
                            ArraySize = arrSize,
                            IsPrivate = fVis == "private",
                            IsPublic = fVis == "public",
                            DefaultValue = defVal
                        };
                    }
                }
                else
                {
                    if (Regex.IsMatch(code, @"^endmethod\b"))
                    {
                        curStruct.Methods[curMethod.Name] = curMethod;
                        curMethod = null;
                        continue;
                    }
                    curMethod.BodyLines.Add(line);
                }
            }
        }

        if (curStruct != null)
        {
            result.Diagnostics.Add(new CompilerDiagnostic
            {
                Severity = "Error",
                Line = structStartLine,
                Source = "vJASS Struct",
                TriggerOrFile = sourceLabel,
                Message = $"Struct '{curStruct.OriginalName}' abierto sin 'endstruct'."
            });
        }

        return output;
    }

    private static void EmitLoweredStruct(
        StructDef st,
        List<string> mergedGlobals,
        List<string> output,
        List<string> initCalls,
        Dictionary<string, string> globalVarTypes)
    {
        string prefix = $"s__{st.MangledName}";

        // 1. Allocator globals (unless extends array)
        if (!st.ExtendsArray)
        {
            mergedGlobals.Add($"integer array {prefix}__recycle");
            mergedGlobals.Add($"integer {prefix}__recycleCount = 0");
            mergedGlobals.Add($"integer {prefix}__instanceCount = 0");
        }

        // 2. Field globals
        foreach (var f in st.Fields.Values)
        {
            string jType = string.Equals(f.TypeName, "thistype", StringComparison.Ordinal) ? "integer" : f.TypeName;
            string gName = $"{prefix}_{f.Name}";
            globalVarTypes[gName] = f.TypeName;

            if (f.IsStatic)
            {
                if (f.IsArray)
                    mergedGlobals.Add($"{jType} array {gName}");
                else if (!string.IsNullOrEmpty(f.DefaultValue))
                    mergedGlobals.Add($"{jType} {gName} = {f.DefaultValue}");
                else
                    mergedGlobals.Add($"{jType} {gName}");
            }
            else
            {
                // Instance fields become JASS global arrays indexed by 'this'
                mergedGlobals.Add($"{jType} array {gName}");
            }
        }

        // 3. Allocator & Deallocator functions (unless extends array)
        if (!st.ExtendsArray)
        {
            output.Add($"function {prefix}__allocate takes nothing returns integer");
            output.Add($"    local integer this");
            output.Add($"    if {prefix}__recycleCount > 0 then");
            output.Add($"        set {prefix}__recycleCount = {prefix}__recycleCount - 1");
            output.Add($"        set this = {prefix}__recycle[{prefix}__recycleCount]");
            output.Add($"    else");
            output.Add($"        set {prefix}__instanceCount = {prefix}__instanceCount + 1");
            output.Add($"        set this = {prefix}__instanceCount");
            output.Add($"    endif");
            foreach (var f in st.Fields.Values)
            {
                if (!f.IsStatic && !f.IsArray && !string.IsNullOrEmpty(f.DefaultValue))
                {
                    output.Add($"    set {prefix}_{f.Name}[this] = {f.DefaultValue}");
                }
            }
            output.Add($"    return this");
            output.Add($"endfunction");

            output.Add($"function {prefix}_deallocate takes integer this returns nothing");
            output.Add($"    if this <= 0 then");
            output.Add($"        return");
            output.Add($"    endif");
            output.Add($"    set {prefix}__recycle[{prefix}__recycleCount] = this");
            output.Add($"    set {prefix}__recycleCount = {prefix}__recycleCount + 1");
            output.Add($"endfunction");
        }

        // 4. Emit onDestroy & destroy first (so any other method calling .destroy() sees it declared above),
        //    then non-static methods, then static methods (e.g. create / onInit).
        void EmitMethod(StructMethodInfo m)
        {
            string mFuncName = $"{prefix}_{m.Name}";
            string takesClause;
            if (m.IsStatic)
            {
                takesClause = string.IsNullOrWhiteSpace(m.ParamsRaw) ? "nothing" : m.ParamsRaw;
            }
            else
            {
                takesClause = string.Equals(m.ParamsRaw, "nothing", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(m.ParamsRaw)
                    ? $"{st.MangledName} this"
                    : $"{st.MangledName} this, {m.ParamsRaw}";
            }

            takesClause = Regex.Replace(takesClause, @"\bthistype\b", st.MangledName);
            string retType = string.Equals(m.ReturnType, "thistype", StringComparison.Ordinal) ? st.MangledName : m.ReturnType;

            var localAndParamNames = new HashSet<string>(
                m.Parameters.Select(p => p.Name),
                StringComparer.Ordinal);
            foreach (var rawBodyLine in m.BodyLines)
            {
                var lc = StripLineCommentRespectingStrings(rawBodyLine).Trim();
                var mLoc = Regex.Match(lc, @"^local\s+[A-Za-z_][A-Za-z0-9_]*\s+(?:array\s+)?([A-Za-z_][A-Za-z0-9_]*)\b");
                if (mLoc.Success) localAndParamNames.Add(mLoc.Groups[1].Value);
            }

            output.Add($"function {mFuncName} takes {takesClause} returns {retType}");
            foreach (var rawBodyLine in m.BodyLines)
            {
                string rewritten = RewriteStructInternalLine(rawBodyLine, st, prefix, localAndParamNames);
                output.Add(rewritten);
            }
            output.Add("endfunction");

            if (m.IsStatic && string.Equals(m.Name, "onInit", StringComparison.Ordinal))
            {
                initCalls.Add($"call {mFuncName}()");
            }
        }

        if (st.Methods.TryGetValue("onDestroy", out var onDestroyMethod))
            EmitMethod(onDestroyMethod);

        if (st.Methods.TryGetValue("destroy", out var userDestroyMethod))
        {
            EmitMethod(userDestroyMethod);
        }
        else if (!st.ExtendsArray)
        {
            output.Add($"function {prefix}_destroy takes integer this returns nothing");
            if (st.HasOnDestroy)
            {
                output.Add($"    if this > 0 then");
                output.Add($"        call {prefix}_onDestroy(this)");
                output.Add($"    endif");
            }
            output.Add($"    call {prefix}_deallocate(this)");
            output.Add($"endfunction");
        }

        foreach (var m in st.Methods.Values.Where(m => !m.IsStatic && m.Name != "onDestroy" && m.Name != "destroy"))
            EmitMethod(m);

        foreach (var m in st.Methods.Values.Where(m => m.IsStatic && m.Name != "onDestroy" && m.Name != "destroy"))
            EmitMethod(m);

        // 5. Default create if not user-defined (and not extends array)
        if (!st.ExtendsArray && !st.HasCustomCreate)
        {
            output.Add($"function {prefix}_create takes nothing returns integer");
            output.Add($"    return {prefix}__allocate()");
            output.Add($"endfunction");
        }
    }

    private static string RewriteStructInternalLine(
        string line,
        StructDef st,
        string prefix,
        HashSet<string> localAndParamNames)
    {
        var (codePart, commentPart) = SplitCodeAndComment(line);
        codePart = Regex.Replace(codePart, @"\bthistype\b", st.MangledName);
        codePart = Regex.Replace(codePart, @"\ballocate\s*\(", $"{prefix}__allocate(");

        // Expand shorthand '.member' (not preceded by identifier/digit/.) into 'this.member' or 'Struct.member'
        // Works inside both instance methods and static methods like 'create' declaring 'local thistype this'.
        codePart = ReplaceOutsideStrings(codePart, seg =>
            Regex.Replace(seg, @"(?<![A-Za-z0-9_.\]])\.([A-Za-z_][A-Za-z0-9_]*)", m =>
            {
                string mem = m.Groups[1].Value;
                if (st.Fields.TryGetValue(mem, out var f) && f.IsStatic)
                    return $"{st.MangledName}.{mem}";
                if (st.Methods.TryGetValue(mem, out var meth) && meth.IsStatic)
                    return $"{st.MangledName}.{mem}";
                return $"this.{mem}";
            }));

        // Expand bare static fields & bare static method calls referenced inside the struct (e.g. 'set count = count + 1')
        var staticFieldNames = st.Fields.Values
            .Where(f => f.IsStatic && !localAndParamNames.Contains(f.Name))
            .Select(f => f.Name)
            .OrderByDescending(n => n.Length)
            .ToList();
        if (staticFieldNames.Count > 0)
        {
            string fPat = $@"(?<!\.)\b({string.Join("|", staticFieldNames.Select(Regex.Escape))})\b(?!\s*\()";
            codePart = ReplaceOutsideStrings(codePart, seg => Regex.Replace(seg, fPat, m => $"{prefix}_{m.Groups[1].Value}"));
        }

        var staticMethodNames = st.Methods.Values
            .Where(m => m.IsStatic)
            .Select(m => m.Name)
            .OrderByDescending(n => n.Length)
            .ToList();
        if (staticMethodNames.Count > 0)
        {
            string mPat = $@"(?<!\.)\b({string.Join("|", staticMethodNames.Select(Regex.Escape))})\s*\(";
            codePart = ReplaceOutsideStrings(codePart, seg => Regex.Replace(seg, mPat, m => $"{prefix}_{m.Groups[1].Value}("));
        }

        return codePart + commentPart;
    }

    private static List<string> RewriteStructAccessesAndTypes(
        List<string> lines,
        Dictionary<string, StructDef> allStructs,
        Dictionary<string, string> globalVarTypes)
    {
        if (allStructs.Count == 0)
            return lines;

        var result = new List<string>(lines.Count);
        var funcVarTypes = new Dictionary<string, string>(globalVarTypes, StringComparer.Ordinal);
        bool inFunction = false;

        foreach (var line in lines)
        {
            var (codePart, commentPart) = SplitCodeAndComment(line);
            string trimmed = codePart.Trim();

            var mFunc = Regex.Match(trimmed, @"^(?:constant\s+)?function\s+([A-Za-z_][A-Za-z0-9_]*)\s+takes\s+(.+?)\s+returns\s+([A-Za-z_][A-Za-z0-9_]*)\b");
            if (mFunc.Success)
            {
                inFunction = true;
                funcVarTypes = new Dictionary<string, string>(globalVarTypes, StringComparer.Ordinal);
                string pRaw = mFunc.Groups[2].Value.Trim();
                if (!string.Equals(pRaw, "nothing", StringComparison.Ordinal))
                {
                    foreach (var p in pRaw.Split(','))
                    {
                        var toks = Regex.Split(p.Trim(), @"\s+");
                        if (toks.Length >= 2)
                            funcVarTypes[toks[1]] = toks[0];
                    }
                }
            }
            else if (Regex.IsMatch(trimmed, @"^endfunction\b"))
            {
                inFunction = false;
                funcVarTypes = new Dictionary<string, string>(globalVarTypes, StringComparer.Ordinal);
            }
            else if (inFunction)
            {
                var mLoc = Regex.Match(trimmed, @"^local\s+([A-Za-z_][A-Za-z0-9_]*)\s+(?:array\s+)?([A-Za-z_][A-Za-z0-9_]*)\b");
                if (mLoc.Success)
                    funcVarTypes[mLoc.Groups[2].Value] = mLoc.Groups[1].Value;
            }

            // 1. Rewrite member accesses: obj.method(args), Type.staticMethod(args), obj.field, Type.staticField
            codePart = ReplaceOutsideStrings(codePart, seg => RewriteMemberAccessesSegment(seg, allStructs, funcVarTypes));

            // 2. Rewrite struct type names in variable/parameter/return declarations + Type(expr) casts -> integer / expr
            codePart = ReplaceOutsideStrings(codePart, seg => LowerStructTypesInCodeSegment(seg, allStructs));

            result.Add(codePart + commentPart);
        }

        return result;
    }

    private static string RewriteMemberAccessesSegment(
        string seg,
        Dictionary<string, StructDef> allStructs,
        Dictionary<string, string> varTypes)
    {
        if (!seg.Contains('.', StringComparison.Ordinal))
            return seg;

        // First resolve Type.staticMethod(...) and var.method(...) from innermost/left-to-right safely
        // Pattern: <ident>.<member>( ... )
        for (int pass = 0; pass < 8; pass++)
        {
            var mCall = Regex.Match(seg, @"\b([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)\s*\(");
            if (!mCall.Success) break;

            string lhs = mCall.Groups[1].Value;
            string member = mCall.Groups[2].Value;
            int openParen = mCall.Index + mCall.Length - 1;
            int closeParen = FindMatchingParen(seg, openParen);
            if (closeParen < 0) break;

            string argsInner = seg.Substring(openParen + 1, closeParen - openParen - 1).Trim();
            string? resolvedCall = null;

            if (allStructs.TryGetValue(lhs, out var staticSt))
            {
                // Static call: MyStruct.create(...) / MyStruct.allocate() / MyStruct.foo(...)
                string fnName = member == "allocate" ? $"s__{staticSt.MangledName}__allocate" : $"s__{staticSt.MangledName}_{member}";
                resolvedCall = $"{fnName}({argsInner})";
            }
            else if (varTypes.TryGetValue(lhs, out var varType) && allStructs.TryGetValue(varType, out var instSt))
            {
                string fnName = $"s__{instSt.MangledName}_{member}";
                string fullArgs = string.IsNullOrEmpty(argsInner) ? lhs : $"{lhs}, {argsInner}";
                resolvedCall = $"{fnName}({fullArgs})";
            }
            else
            {
                // Fallback: resolve by unique method owner if variable type wasn't explicitly typed (e.g. expression return)
                var owner = allStructs.Values.FirstOrDefault(s => s.Methods.ContainsKey(member) || member is "destroy" or "deallocate");
                if (owner != null)
                {
                    string fnName = $"s__{owner.MangledName}_{member}";
                    string fullArgs = string.IsNullOrEmpty(argsInner) ? lhs : $"{lhs}, {argsInner}";
                    resolvedCall = $"{fnName}({fullArgs})";
                }
            }

            if (resolvedCall == null)
                break;

            seg = seg.Substring(0, mCall.Index) + resolvedCall + seg.Substring(closeParen + 1);
        }

        // Now resolve array field accesses: obj.arrField[idx]
        seg = Regex.Replace(seg, @"\b([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)\s*\[([^\]]+)\]", m =>
        {
            string lhs = m.Groups[1].Value;
            string member = m.Groups[2].Value;
            string idxExpr = m.Groups[3].Value;

            if (allStructs.TryGetValue(lhs, out var staticSt))
                return $"s__{staticSt.MangledName}_{member}[{idxExpr}]";

            if (varTypes.TryGetValue(lhs, out var varType) && allStructs.TryGetValue(varType, out var instSt) &&
                instSt.Fields.TryGetValue(member, out var f) && f.IsArray)
            {
                return $"s__{instSt.MangledName}_{member}[({lhs}) * {Math.Max(1, f.ArraySize)} + ({idxExpr})]";
            }

            return m.Value;
        });

        // Now resolve scalar field accesses: Type.staticField or obj.field
        seg = Regex.Replace(seg, @"\b([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)\b(?!\s*\()", m =>
        {
            string lhs = m.Groups[1].Value;
            string member = m.Groups[2].Value;

            if (allStructs.TryGetValue(lhs, out var staticSt))
                return $"s__{staticSt.MangledName}_{member}";

            if (varTypes.TryGetValue(lhs, out var varType) && allStructs.TryGetValue(varType, out var instSt))
            {
                if (instSt.Fields.TryGetValue(member, out var f) && f.IsStatic)
                    return $"s__{instSt.MangledName}_{member}";
                return $"s__{instSt.MangledName}_{member}[{lhs}]";
            }

            var owner = allStructs.Values.FirstOrDefault(s => s.Fields.ContainsKey(member));
            if (owner != null)
            {
                if (owner.Fields[member].IsStatic)
                    return $"s__{owner.MangledName}_{member}";
                return $"s__{owner.MangledName}_{member}[{lhs}]";
            }

            return m.Value;
        });

        return seg;
    }

    private static string LowerStructTypesInCodeSegment(string seg, Dictionary<string, StructDef> allStructs)
    {
        if (allStructs.Count == 0) return seg;

        string patternNames = string.Join("|", allStructs.Keys.OrderByDescending(k => k.Length).Select(Regex.Escape));
        if (string.IsNullOrEmpty(patternNames)) return seg;

        // 1. Cast: StructType(expr) -> (expr)
        seg = Regex.Replace(seg, $@"(?<!\bfunction\s+)\b(?:{patternNames})\s*\(", m =>
        {
            // Keep if it's after 'returns ' or 'takes ' (won't have '(' anyway)
            return "(";
        });

        // 2. Declaration positions: local Type ..., takes Type p, , Type p, returns Type
        seg = Regex.Replace(seg, $@"\b(local|takes|returns)\s+({patternNames})\b", "$1 integer");
        seg = Regex.Replace(seg, $@"(,\s*)({patternNames})(\s+[A-Za-z_])", "$1integer$3");

        return seg;
    }

    private static string LowerStructTypeInGlobalLine(string globalLine, Dictionary<string, StructDef> allStructs)
    {
        if (allStructs.Count == 0) return globalLine;
        string patternNames = string.Join("|", allStructs.Keys.OrderByDescending(k => k.Length).Select(Regex.Escape));
        if (string.IsNullOrEmpty(patternNames)) return globalLine;

        return Regex.Replace(globalLine, $@"^((?:constant\s+)?)(?:{patternNames})\b", "$1integer");
    }

    private static int FindMatchingParen(string s, int openIdx)
    {
        int depth = 0;
        bool inStr = false, inRaw = false;
        for (int i = openIdx; i < s.Length; i++)
        {
            char c = s[i];
            if (inStr)
            {
                if (c == '\\' && i + 1 < s.Length) i++;
                else if (c == '"') inStr = false;
                continue;
            }
            if (inRaw) { if (c == '\'') inRaw = false; continue; }
            if (c == '"') inStr = true;
            else if (c == '\'') inRaw = true;
            else if (c == '(') depth++;
            else if (c == ')')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static List<string> InjectInitializerCallsIntoMain(List<string> lines, List<string> initCalls)
    {
        var output = new List<string>(lines.Count + initCalls.Count);
        bool inMain = false;
        bool injected = false;

        foreach (var line in lines)
        {
            var code = StripLineCommentRespectingStrings(line).Trim();
            if (!inMain && Regex.IsMatch(code, @"^function\s+main\s+takes\s+nothing\s+returns\s+nothing\b"))
            {
                inMain = true;
                output.Add(line);
                continue;
            }

            if (inMain && !injected)
            {
                if (Regex.IsMatch(code, @"^call\s+InitGlobals\s*\("))
                {
                    output.Add(line);
                    foreach (var ic in initCalls) output.Add("    " + ic);
                    injected = true;
                    continue;
                }
                if (Regex.IsMatch(code, @"^call\s+InitCustomTriggers\s*\(") || Regex.IsMatch(code, @"^endfunction\b"))
                {
                    foreach (var ic in initCalls) output.Add("    " + ic);
                    output.Add(line);
                    injected = true;
                    if (Regex.IsMatch(code, @"^endfunction\b")) inMain = false;
                    continue;
                }
            }

            if (inMain && Regex.IsMatch(code, @"^endfunction\b"))
                inMain = false;

            output.Add(line);
        }

        return output;
    }

    // =========================================================================
    // Lexing Helpers
    // =========================================================================
    private static (string Code, string Comment) SplitCodeAndComment(string rawLine)
    {
        bool inStr = false, inRaw = false;
        for (int i = 0; i < rawLine.Length; i++)
        {
            char c = rawLine[i];
            if (inStr)
            {
                if (c == '\\' && i + 1 < rawLine.Length) i++;
                else if (c == '"') inStr = false;
                continue;
            }
            if (inRaw)
            {
                if (c == '\'') inRaw = false;
                continue;
            }
            if (c == '"') inStr = true;
            else if (c == '\'') inRaw = true;
            else if (c == '/' && i + 1 < rawLine.Length && rawLine[i + 1] == '/')
                return (rawLine.Substring(0, i), rawLine.Substring(i));
        }
        return (rawLine, string.Empty);
    }

    private static string StripLineCommentRespectingStrings(string rawLine) => SplitCodeAndComment(rawLine).Code;

    private static string ReplaceOutsideStrings(string line, Func<string, string> transform)
    {
        var sb = new StringBuilder(line.Length);
        int segStart = 0;
        bool inStr = false, inRaw = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inStr)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < line.Length)
                {
                    sb.Append(line[i + 1]);
                    i++;
                }
                else if (c == '"')
                {
                    inStr = false;
                    segStart = i + 1;
                }
                continue;
            }
            if (inRaw)
            {
                sb.Append(c);
                if (c == '\'')
                {
                    inRaw = false;
                    segStart = i + 1;
                }
                continue;
            }

            if (c == '"' || c == '\'')
            {
                if (i > segStart)
                    sb.Append(transform(line.Substring(segStart, i - segStart)));
                sb.Append(c);
                if (c == '"') inStr = true;
                else inRaw = true;
            }
        }

        if (!inStr && !inRaw && segStart < line.Length)
            sb.Append(transform(line.Substring(segStart)));

        return sb.ToString();
    }

    private static string ReplaceIdentifierOutsideStringsAndMemberAccess(string line, Dictionary<string, string> map)
    {
        if (map.Count == 0) return line;
        var (codePart, commentPart) = SplitCodeAndComment(line);
        string pattern = $@"(?<!\.)\b({string.Join("|", map.Keys.OrderByDescending(k => k.Length).Select(Regex.Escape))})\b";

        string rewritten = ReplaceOutsideStrings(codePart, seg =>
            Regex.Replace(seg, pattern, m => map.TryGetValue(m.Groups[1].Value, out var rep) ? rep : m.Value));

        return rewritten + commentPart;
    }
}
