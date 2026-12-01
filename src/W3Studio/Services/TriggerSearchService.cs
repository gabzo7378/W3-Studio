using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using W3Studio.Models;

namespace W3Studio.Services;

public enum TriggerSearchScope
{
    AllMap = 0,
    CurrentCategory = 1,
    CurrentTrigger = 2
}

public sealed record TriggerSearchOptions(
    string Query,
    bool MatchCase = false,
    bool WholeWord = false,
    bool UseRegex = false,
    TriggerSearchScope Scope = TriggerSearchScope.AllMap);

public sealed class TriggerSearchMatch
{
    public required TriggerNode Node { get; init; }
    public string TriggerName => Node.Name;
    public string CategoryName => string.IsNullOrWhiteSpace(Node.CategoryName) ? "General" : Node.CategoryName;
    public int LineNumber { get; init; }
    public int Offset { get; init; }
    public int Length { get; init; }
    public string MatchedText { get; init; } = string.Empty;
    public string LinePreview { get; init; } = string.Empty;
    public string DisplayLine => $"Línea {LineNumber}";
}

/// <summary>
/// Fast multi-scope search & replace engine across Trigger Editor nodes
/// (All Map, Current Category, or Current Trigger) with Case, Whole-Word, and Regex support.
/// </summary>
public static class TriggerSearchService
{
    public static Regex? BuildRegex(TriggerSearchOptions options, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(options.Query))
            return null;

        string pattern = options.UseRegex ? options.Query : Regex.Escape(options.Query);
        if (options.WholeWord)
            pattern = $@"\b(?:{pattern})\b";

        var rxOpts = RegexOptions.Multiline;
        if (!options.MatchCase)
            rxOpts |= RegexOptions.IgnoreCase;

        try
        {
            return new Regex(pattern, rxOpts, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            error = $"Expresión regular inválida: {ex.Message}";
            return null;
        }
    }

    public static List<TriggerNode> ResolveTargetNodes(MapProject? project, TriggerNode? activeNode, TriggerSearchScope scope)
    {
        if (project == null)
            return new List<TriggerNode>();

        if (scope == TriggerSearchScope.CurrentTrigger)
        {
            if (activeNode != null && activeNode.Kind != TriggerNodeKind.Category)
                return new List<TriggerNode> { activeNode };
            return new List<TriggerNode>();
        }

        if (scope == TriggerSearchScope.CurrentCategory && activeNode != null)
        {
            int targetCatId = activeNode.CategoryId;
            string targetCatName = activeNode.Kind == TriggerNodeKind.Category ? activeNode.Name : activeNode.CategoryName;

            var inCat = project.AllTriggerNodes
                .Where(n => n.Kind != TriggerNodeKind.Category &&
                            n.Kind != TriggerNodeKind.RootScript &&
                            ((targetCatId > 0 && n.CategoryId == targetCatId) ||
                             (!string.IsNullOrWhiteSpace(targetCatName) &&
                              string.Equals(n.CategoryName, targetCatName, StringComparison.OrdinalIgnoreCase))))
                .ToList();

            if (inCat.Count > 0)
                return inCat;
        }

        return project.AllTriggerNodes
            .Where(n => n.Kind != TriggerNodeKind.Category && n.Kind != TriggerNodeKind.RootScript)
            .ToList();
    }

    public static string GetSearchableCode(TriggerNode node)
    {
        if (!string.IsNullOrEmpty(node.Code))
            return node.Code;
        if (node.IsGui)
            return node.GenerateJassFromGui();
        return string.Empty;
    }

    public static List<TriggerSearchMatch> Search(
        MapProject? project,
        TriggerNode? activeNode,
        TriggerSearchOptions options,
        out string? error)
    {
        var results = new List<TriggerSearchMatch>();
        var rx = BuildRegex(options, out error);
        if (rx == null || project == null)
            return results;

        var targets = ResolveTargetNodes(project, activeNode, options.Scope);
        foreach (var node in targets)
        {
            var code = GetSearchableCode(node);
            if (string.IsNullOrEmpty(code))
                continue;

            var lineStarts = BuildLineStartOffsets(code);
            MatchCollection matches;
            try
            {
                matches = rx.Matches(code);
            }
            catch (RegexMatchTimeoutException)
            {
                error = "La búsqueda excedió el tiempo límite.";
                break;
            }

            foreach (Match m in matches)
            {
                if (!m.Success || m.Length == 0)
                    continue;

                int lineIdx = FindLineIndex(lineStarts, m.Index);
                int lineStart = lineStarts[lineIdx];
                int lineEnd = lineIdx + 1 < lineStarts.Count ? lineStarts[lineIdx + 1] : code.Length;
                string lineText = code.Substring(lineStart, lineEnd - lineStart).TrimEnd('\r', '\n').Trim();
                if (lineText.Length > 160)
                    lineText = lineText.Substring(0, 160) + "…";

                results.Add(new TriggerSearchMatch
                {
                    Node = node,
                    LineNumber = lineIdx + 1,
                    Offset = m.Index,
                    Length = m.Length,
                    MatchedText = m.Value,
                    LinePreview = lineText
                });
            }
        }

        return results;
    }

    public static bool ReplaceSingle(
        TriggerSearchMatch match,
        string replacement,
        TriggerSearchOptions options,
        out string? error)
    {
        var rx = BuildRegex(options, out error);
        if (rx == null)
            return false;

        var code = GetSearchableCode(match.Node);
        if (match.Offset < 0 || match.Offset + match.Length > code.Length)
            return false;

        var segment = code.Substring(match.Offset, match.Length);
        var m = rx.Match(segment);
        if (!m.Success || m.Index != 0 || m.Length != segment.Length)
            return false;

        string replacedSegment = options.UseRegex ? m.Result(replacement ?? string.Empty) : (replacement ?? string.Empty);
        var updated = code.Substring(0, match.Offset) + replacedSegment + code.Substring(match.Offset + match.Length);

        if (match.Node.IsGui)
            match.Node.IsCustomText = true;

        match.Node.Code = updated;
        match.Node.IsModified = true;
        return true;
    }

    public static int ReplaceAll(
        MapProject? project,
        TriggerNode? activeNode,
        TriggerSearchOptions options,
        string replacement,
        out int triggersTouched,
        out string? error)
    {
        triggersTouched = 0;
        var rx = BuildRegex(options, out error);
        if (rx == null || project == null)
            return 0;

        int totalReplacements = 0;
        var targets = ResolveTargetNodes(project, activeNode, options.Scope);

        foreach (var node in targets)
        {
            var code = GetSearchableCode(node);
            if (string.IsNullOrEmpty(code))
                continue;

            int nodeCount = 0;
            string updated = rx.Replace(code, m =>
            {
                if (m.Length == 0)
                    return m.Value;
                nodeCount++;
                return options.UseRegex ? m.Result(replacement ?? string.Empty) : (replacement ?? string.Empty);
            });

            if (nodeCount > 0 && !string.Equals(updated, code, StringComparison.Ordinal))
            {
                if (node.IsGui)
                    node.IsCustomText = true;

                node.Code = updated;
                node.IsModified = true;
                totalReplacements += nodeCount;
                triggersTouched++;
            }
        }

        return totalReplacements;
    }

    private static List<int> BuildLineStartOffsets(string text)
    {
        var starts = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
                starts.Add(i + 1);
        }
        return starts;
    }

    private static int FindLineIndex(List<int> lineStarts, int offset)
    {
        int lo = 0, hi = lineStarts.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (lineStarts[mid] <= offset)
                lo = mid + 1;
            else
                hi = mid - 1;
        }
        return Math.Max(0, hi);
    }
}
