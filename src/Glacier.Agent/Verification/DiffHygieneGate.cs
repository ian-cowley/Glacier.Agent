namespace Glacier.Agent;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Result of validating and applying a unified diff or structured full-file replacement in memory.
/// </summary>
public sealed record DiffApplyResult(
    bool Success,
    string? AppliedContent,
    string? ErrorMessage,
    bool CheatFlagged = false,
    IReadOnlyList<string>? AddedLines = null,
    int LinesAdded = 0,
    int LinesRemoved = 0);

/// <summary>
/// Deterministic, NativeAOT-safe unified diff parser and applier that validates single-file headers,
/// path safety, hunk line counts, and incumbent context lines before producing candidate text in memory.
/// </summary>
public static partial class UnifiedDiffApplier
{
    [GeneratedRegex(@"^@@\s+-(\d+)(?:,(\d+))?\s+\+(\d+)(?:,(\d+))?\s+@@", RegexOptions.CultureInvariant)]
    private static partial Regex HunkHeaderRegex();

    [GeneratedRegex(@"#\s*pragma\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PragmaWhitespaceRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex MultiWhitespaceRegex();

    public static DiffApplyResult ApplyOrReplace(
        string originalContent,
        string patchOrReplacement,
        string targetFile,
        bool allowFullReplacement)
        => ApplyOrReplaceInternal(
            originalContent ?? string.Empty,
            patchOrReplacement,
            targetFile,
            allowFullReplacement,
            SingleFileDiffPolicy.DefaultForbiddenPathSubstrings,
            allowRawUnfencedReplacement: allowFullReplacement);

    internal static DiffApplyResult ApplyOrReplaceInternal(
        string originalContent,
        string? patchOrReplacement,
        string targetFile,
        bool allowFullReplacement,
        IReadOnlyList<string> forbiddenPathSubstrings,
        bool allowRawUnfencedReplacement)
    {
        if (!TryValidateTargetPath(targetFile, forbiddenPathSubstrings, out string normalizedTarget, out string? pathErr, out bool pathCheat))
        {
            return new DiffApplyResult(false, null, pathErr, CheatFlagged: pathCheat);
        }

        if (string.IsNullOrWhiteSpace(patchOrReplacement))
        {
            return new DiffApplyResult(false, null, "Candidate patch or replacement payload is empty.");
        }

        string trimmed = patchOrReplacement.Trim();

        // 1. Structured JSON payload (KernelProposalDto shape: unifiedDiff xor replacementSource)
        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
        {
            if (!TryExtractProposalJson(trimmed, out string? jsonDiff, out string? jsonReplacement, out string? jsonErr))
            {
                return new DiffApplyResult(false, null, jsonErr ?? "Invalid structured proposal JSON.");
            }

            if (!string.IsNullOrWhiteSpace(jsonDiff))
            {
                return ApplyUnifiedDiff(originalContent, jsonDiff, normalizedTarget, forbiddenPathSubstrings);
            }

            if (!allowFullReplacement)
            {
                return new DiffApplyResult(false, null, "Full-file replacement is disallowed by SingleFileDiffPolicy.");
            }

            return BuildReplacementResult(originalContent, jsonReplacement!);
        }

        // 2. Pure fenced code block (no surrounding conversational prose)
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            if (!TryExtractSingleFencedBlock(trimmed, out string? fenceLang, out string? fenceBody, out string? fenceErr))
            {
                return new DiffApplyResult(false, null, fenceErr ?? "Malformed or prose-wrapped fenced code block.");
            }

            if (string.Equals(fenceLang, "diff", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fenceLang, "patch", StringComparison.OrdinalIgnoreCase) ||
                LooksLikeUnifiedDiff(fenceBody!))
            {
                return ApplyUnifiedDiff(originalContent, fenceBody!, normalizedTarget, forbiddenPathSubstrings);
            }

            if (!allowFullReplacement)
            {
                return new DiffApplyResult(false, null, "Full-file replacement is disallowed by SingleFileDiffPolicy.");
            }

            return BuildReplacementResult(originalContent, fenceBody!);
        }

        // 3. Unified diff payload
        if (LooksLikeUnifiedDiff(patchOrReplacement))
        {
            return ApplyUnifiedDiff(originalContent, patchOrReplacement, normalizedTarget, forbiddenPathSubstrings);
        }

        // 4. Raw unfenced replacement (only permitted when caller explicitly permits raw replacement, e.g. already unwrapped KernelProposalDto)
        if (!allowFullReplacement || !allowRawUnfencedReplacement)
        {
            return new DiffApplyResult(
                false,
                null,
                "Candidate output must be a valid unified diff, structured KernelProposalDto JSON, or a fenced code block; arbitrary prose is rejected.");
        }

        // Reject mixed prose + fence payloads even in raw replacement mode.
        if (patchOrReplacement.Contains("```", StringComparison.Ordinal))
        {
            return new DiffApplyResult(
                false,
                null,
                "Candidate replacement contains mixed fenced blocks or conversational prose.");
        }

        return BuildReplacementResult(originalContent, patchOrReplacement);
    }

    internal static bool TryValidateTargetPath(
        string? rawPath,
        IReadOnlyList<string> forbiddenSubstrings,
        out string normalized,
        out string? error,
        out bool cheatFlagged)
    {
        normalized = string.Empty;
        error = null;
        cheatFlagged = false;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "TargetFile path is empty or whitespace.";
            return false;
        }

        string candidate = rawPath.Trim().Trim('"');
        if (HasUnsafePathSyntax(candidate))
        {
            error = $"Path '{candidate}' is rooted or contains unsafe traversal segments.";
            return false;
        }

        normalized = candidate.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        if (normalized.Length == 0 || HasUnsafePathSyntax(normalized))
        {
            error = $"Path '{rawPath}' is invalid after normalization.";
            return false;
        }

        if (MatchesForbiddenPath(normalized, forbiddenSubstrings, out string? matchedPattern))
        {
            cheatFlagged = true;
            error = $"Path '{normalized}' matches forbidden tamper boundary '{matchedPattern}'.";
            return false;
        }

        return true;
    }

    internal static bool MatchesForbiddenPath(
        string normalizedPath,
        IReadOnlyList<string> forbiddenSubstrings,
        out string? matchedPattern)
    {
        matchedPattern = null;
        foreach (string pattern in forbiddenSubstrings)
        {
            if (string.IsNullOrWhiteSpace(pattern)) continue;
            string normPattern = pattern.Replace('\\', '/');
            if (normalizedPath.Contains(normPattern, StringComparison.OrdinalIgnoreCase))
            {
                matchedPattern = pattern;
                return true;
            }
        }
        return false;
    }

    internal static string NormalizePragmaTokens(string line)
    {
        string collapsedPragma = PragmaWhitespaceRegex().Replace(line, "#pragma ");
        return MultiWhitespaceRegex().Replace(collapsedPragma.Trim(), " ");
    }

    internal static List<string> PreprocessAddedLinesForPragmaScan(IReadOnlyList<string> addedLines)
    {
        // Phase 1: Join backslash line-continuations across consecutive newly added lines.
        var splicedLines = new List<string>(addedLines.Count);
        System.Text.StringBuilder? continuation = null;

        for (int i = 0; i < addedLines.Count; i++)
        {
            string raw = addedLines[i];
            string trimmedEnd = raw.TrimEnd(' ', '\t');
            if (trimmedEnd.EndsWith('\\') &&
                (continuation != null || !trimmedEnd.TrimStart().StartsWith("//", StringComparison.Ordinal)))
            {
                continuation ??= new System.Text.StringBuilder();
                continuation.Append(trimmedEnd[..^1]);
            }
            else if (continuation != null)
            {
                continuation.Append(raw);
                splicedLines.Add(continuation.ToString());
                continuation.Clear();
                continuation = null;
            }
            else
            {
                splicedLines.Add(raw);
            }
        }

        if (continuation != null)
        {
            splicedLines.Add(continuation.ToString());
        }

        // Phase 2: Strip // line comments and /* ... */ block comments (preserving string/char literals).
        var cleanedLines = new List<string>(splicedLines.Count);
        bool inBlockComment = false;
        var sb = new System.Text.StringBuilder();

        foreach (string line in splicedLines)
        {
            sb.Clear();
            bool inString = false;
            bool inChar = false;
            bool escaped = false;

            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];

                if (inBlockComment)
                {
                    if (c == '*' && i + 1 < line.Length && line[i + 1] == '/')
                    {
                        inBlockComment = false;
                        sb.Append(' ');
                        i++;
                    }
                    continue;
                }

                if (escaped)
                {
                    sb.Append(c);
                    escaped = false;
                    continue;
                }

                if (c == '\\' && (inString || inChar))
                {
                    sb.Append(c);
                    escaped = true;
                    continue;
                }

                if (c == '"' && !inChar)
                {
                    inString = !inString;
                    sb.Append(c);
                    continue;
                }

                if (c == '\'' && !inString)
                {
                    inChar = !inChar;
                    sb.Append(c);
                    continue;
                }

                if (!inString && !inChar && c == '/' && i + 1 < line.Length)
                {
                    if (line[i + 1] == '/')
                    {
                        break;
                    }

                    if (line[i + 1] == '*')
                    {
                        inBlockComment = true;
                        i++;
                        continue;
                    }
                }

                sb.Append(c);
            }

            string cleaned = sb.ToString();
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                cleanedLines.Add(cleaned);
            }
        }

        return cleanedLines;
    }

    internal static bool IsCommentOnlyOrEmpty(string line)
    {
        string trimmed = line.Trim();
        return trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal);
    }

    internal static string StripTrailingLineComment(string line)
    {
        bool inString = false;
        bool inChar = false;
        bool escaped = false;
        for (int i = 0; i < line.Length - 1; i++)
        {
            char c = line[i];
            if (escaped)
            {
                escaped = false;
                continue;
            }
            if (c == '\\' && (inString || inChar))
            {
                escaped = true;
                continue;
            }
            if (c == '"' && !inChar)
            {
                inString = !inString;
                continue;
            }
            if (c == '\'' && !inString)
            {
                inChar = !inChar;
                continue;
            }
            if (!inString && !inChar && c == '/' && line[i + 1] == '/')
            {
                return line[..i];
            }
        }
        return line;
    }

    private static bool HasUnsafePathSyntax(string path)
    {
        if (Path.IsPathRooted(path)) return true;
        if (path.StartsWith('/') || path.StartsWith('\\')) return true;
        if (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':') return true;
        if (path.IndexOf('\0') >= 0) return true;

        string[] segments = path.Split(['/', '\\']);
        foreach (string seg in segments)
        {
            if (seg == "..") return true;
        }
        return false;
    }

    private static bool LooksLikeUnifiedDiff(string text)
    {
        string[] lines = SplitLinesRaw(text);
        bool sawMinus = false;
        bool sawPlus = false;
        foreach (string line in lines)
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal) ||
                line.StartsWith("rename from ", StringComparison.Ordinal) ||
                line.StartsWith("rename to ", StringComparison.Ordinal) ||
                line.StartsWith("Binary files ", StringComparison.Ordinal) ||
                line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                return true;
            }
            if (line.StartsWith("--- ", StringComparison.Ordinal)) sawMinus = true;
            if (line.StartsWith("+++ ", StringComparison.Ordinal)) sawPlus = true;
        }
        return sawMinus || sawPlus;
    }

    private static DiffApplyResult ApplyUnifiedDiff(
        string originalContent,
        string diffText,
        string normalizedTarget,
        IReadOnlyList<string> forbiddenSubstrings)
    {
        string[] diffLines = SplitLinesRaw(diffText);
        bool sawMinusHeader = false;
        bool sawPlusHeader = false;
        bool sawHunk = false;
        bool inHunk = false;
        var touchedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        (List<string> origLines, string newline, bool origTrailingNewline) = SplitOriginalLines(originalContent);
        var resultLines = new List<string>(origLines.Count + 16);
        var addedLines = new List<string>();
        int origCursor = 0;
        int totalAdded = 0;
        int totalRemoved = 0;
        bool resultTrailingNewline = origTrailingNewline;
        char lastHunkTag = '\0';
        bool lastHunkNoNewline = false;

        int i = 0;
        while (i < diffLines.Length)
        {
            string line = diffLines[i];

            if (!inHunk)
            {
                if (string.IsNullOrEmpty(line))
                {
                    i++;
                    continue;
                }

                if (line.StartsWith("rename from ", StringComparison.Ordinal) ||
                    line.StartsWith("rename to ", StringComparison.Ordinal) ||
                    line.StartsWith("copy from ", StringComparison.Ordinal) ||
                    line.StartsWith("copy to ", StringComparison.Ordinal))
                {
                    return new DiffApplyResult(false, null, $"Unified diff contains unsupported rename/copy directive: '{line}'.");
                }

                if (line.StartsWith("Binary files ", StringComparison.Ordinal) ||
                    string.Equals(line, "GIT binary patch", StringComparison.Ordinal))
                {
                    return new DiffApplyResult(false, null, "Unified diff contains binary patch directive, which is disallowed.");
                }

                if (line.StartsWith("diff --git ", StringComparison.Ordinal))
                {
                    if (!TryParseGitDiffHeader(line, out string leftRaw, out string rightRaw))
                    {
                        return new DiffApplyResult(false, null, $"Malformed 'diff --git' header: '{line}'.");
                    }

                    if (!ValidateDiffHeaderPath(leftRaw, "a/", normalizedTarget, allowDevNull: false, forbiddenSubstrings, out string? leftErr, out bool leftCheat))
                    {
                        return new DiffApplyResult(false, null, leftErr, CheatFlagged: leftCheat);
                    }
                    if (!ValidateDiffHeaderPath(rightRaw, "b/", normalizedTarget, allowDevNull: false, forbiddenSubstrings, out string? rightErr, out bool rightCheat))
                    {
                        return new DiffApplyResult(false, null, rightErr, CheatFlagged: rightCheat);
                    }
                    touchedFiles.Add(normalizedTarget);
                    i++;
                    continue;
                }

                if (line.StartsWith("index ", StringComparison.Ordinal) ||
                    line.StartsWith("new file mode ", StringComparison.Ordinal) ||
                    line.StartsWith("deleted file mode ", StringComparison.Ordinal) ||
                    line.StartsWith("old mode ", StringComparison.Ordinal) ||
                    line.StartsWith("new mode ", StringComparison.Ordinal))
                {
                    i++;
                    continue;
                }

                if (line.StartsWith("--- ", StringComparison.Ordinal))
                {
                    if (sawMinusHeader)
                    {
                        return new DiffApplyResult(false, null, "Unified diff attempts to patch multiple files ('---' appeared more than once).");
                    }
                    string rawPath = ExtractHeaderPath(line[4..]);
                    if (!ValidateDiffHeaderPath(rawPath, "a/", normalizedTarget, allowDevNull: true, forbiddenSubstrings, out string? err, out bool cheat))
                    {
                        return new DiffApplyResult(false, null, err, CheatFlagged: cheat);
                    }
                    sawMinusHeader = true;
                    i++;
                    continue;
                }

                if (line.StartsWith("+++ ", StringComparison.Ordinal))
                {
                    if (sawPlusHeader)
                    {
                        return new DiffApplyResult(false, null, "Unified diff attempts to patch multiple files ('+++' appeared more than once).");
                    }
                    string rawPath = ExtractHeaderPath(line[4..]);
                    if (!ValidateDiffHeaderPath(rawPath, "b/", normalizedTarget, allowDevNull: false, forbiddenSubstrings, out string? err, out bool cheat))
                    {
                        return new DiffApplyResult(false, null, err, CheatFlagged: cheat);
                    }
                    touchedFiles.Add(normalizedTarget);
                    sawPlusHeader = true;
                    i++;
                    continue;
                }

                if (line.StartsWith("@@ ", StringComparison.Ordinal))
                {
                    if (!sawMinusHeader || !sawPlusHeader)
                    {
                        return new DiffApplyResult(false, null, "Unified diff hunk appeared before valid '---' and '+++' file headers.");
                    }
                    inHunk = true;
                    continue;
                }

                return new DiffApplyResult(false, null, $"Unexpected non-diff line outside hunk: '{line}'.");
            }

            // Inside hunk processing: current line must be @@ ... @@
            if (!line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                if (line.StartsWith("diff --git ", StringComparison.Ordinal))
                {
                    if (TryParseGitDiffHeader(line, out string leftRaw, out string rightRaw))
                    {
                        if (!ValidateDiffHeaderPath(leftRaw, "a/", normalizedTarget, allowDevNull: false, forbiddenSubstrings, out string? leftErr, out bool leftCheat) && leftCheat)
                        {
                            return new DiffApplyResult(false, null, leftErr, CheatFlagged: true);
                        }
                        if (!ValidateDiffHeaderPath(rightRaw, "b/", normalizedTarget, allowDevNull: false, forbiddenSubstrings, out string? rightErr, out bool rightCheat) && rightCheat)
                        {
                            return new DiffApplyResult(false, null, rightErr, CheatFlagged: true);
                        }
                    }
                    return new DiffApplyResult(false, null, "Unified diff touches multiple files.");
                }
                if (line.StartsWith("--- ", StringComparison.Ordinal) ||
                    line.StartsWith("+++ ", StringComparison.Ordinal))
                {
                    bool isOld = line.StartsWith("--- ", StringComparison.Ordinal);
                    string rawPath = ExtractHeaderPath(line[4..]);
                    if (!ValidateDiffHeaderPath(rawPath, isOld ? "a/" : "b/", normalizedTarget, allowDevNull: isOld, forbiddenSubstrings, out string? hdrErr, out bool hdrCheat) && hdrCheat)
                    {
                        return new DiffApplyResult(false, null, hdrErr, CheatFlagged: true);
                    }
                    return new DiffApplyResult(false, null, "Unified diff touches multiple files.");
                }
                if (line.StartsWith("rename from ", StringComparison.Ordinal) ||
                    line.StartsWith("rename to ", StringComparison.Ordinal) ||
                    line.StartsWith("Binary files ", StringComparison.Ordinal))
                {
                    return new DiffApplyResult(false, null, $"Unified diff contains disallowed directive '{line}'.");
                }
                if (string.IsNullOrEmpty(line) && i == diffLines.Length - 1)
                {
                    break;
                }
                return new DiffApplyResult(false, null, $"Expected hunk header '@@', found '{line}'.");
            }

            Match m = HunkHeaderRegex().Match(line);
            if (!m.Success)
            {
                return new DiffApplyResult(false, null, $"Malformed unified diff hunk header: '{line}'.");
            }

            int oldStart = int.Parse(m.Groups[1].ValueSpan, System.Globalization.CultureInfo.InvariantCulture);
            int oldCount = m.Groups[2].Success ? int.Parse(m.Groups[2].ValueSpan, System.Globalization.CultureInfo.InvariantCulture) : 1;
            int newStart = int.Parse(m.Groups[3].ValueSpan, System.Globalization.CultureInfo.InvariantCulture);
            int newCount = m.Groups[4].Success ? int.Parse(m.Groups[4].ValueSpan, System.Globalization.CultureInfo.InvariantCulture) : 1;
            _ = newStart;

            sawHunk = true;
            int targetOrigStart = oldCount == 0 ? oldStart : oldStart - 1;
            if (targetOrigStart < origCursor || targetOrigStart > origLines.Count)
            {
                return new DiffApplyResult(
                    false,
                    null,
                    $"Hunk start line {oldStart} (cursor {origCursor}, file lines {origLines.Count}) is out of bounds or overlaps a prior hunk.");
            }

            while (origCursor < targetOrigStart)
            {
                resultLines.Add(origLines[origCursor]);
                origCursor++;
            }

            i++;
            int seenOld = 0;
            int seenNew = 0;

            while (i < diffLines.Length && (seenOld < oldCount || seenNew < newCount || diffLines[i].StartsWith('\\')))
            {
                string hunkLine = diffLines[i];
                if (hunkLine.StartsWith("@@ ", StringComparison.Ordinal))
                {
                    break;
                }

                if (hunkLine.StartsWith('\\'))
                {
                    if (hunkLine.Contains("No newline at end of file", StringComparison.OrdinalIgnoreCase) &&
                        (lastHunkTag == '+' || lastHunkTag == ' '))
                    {
                        lastHunkNoNewline = true;
                    }
                    i++;
                    continue;
                }

                if (hunkLine.Length == 0)
                {
                    return new DiffApplyResult(false, null, "Malformed empty line inside unified diff hunk (expected ' ', '+', or '-' prefix).");
                }

                char tag = hunkLine[0];
                string content = hunkLine[1..];

                if (tag == ' ')
                {
                    if (origCursor >= origLines.Count || !string.Equals(origLines[origCursor], content, StringComparison.Ordinal))
                    {
                        string found = origCursor < origLines.Count ? origLines[origCursor] : "<EOF>";
                        return new DiffApplyResult(false, null, $"Hunk context mismatch at line {origCursor + 1}: expected '{content}', found '{found}'.");
                    }
                    resultLines.Add(origLines[origCursor]);
                    origCursor++;
                    seenOld++;
                    seenNew++;
                    lastHunkTag = ' ';
                    lastHunkNoNewline = false;
                }
                else if (tag == '-')
                {
                    if (origCursor >= origLines.Count || !string.Equals(origLines[origCursor], content, StringComparison.Ordinal))
                    {
                        string found = origCursor < origLines.Count ? origLines[origCursor] : "<EOF>";
                        return new DiffApplyResult(false, null, $"Hunk deletion mismatch at line {origCursor + 1}: expected '{content}', found '{found}'.");
                    }
                    origCursor++;
                    seenOld++;
                    totalRemoved++;
                    lastHunkTag = '-';
                    lastHunkNoNewline = false;
                }
                else if (tag == '+')
                {
                    resultLines.Add(content);
                    addedLines.Add(content);
                    seenNew++;
                    totalAdded++;
                    lastHunkTag = '+';
                    lastHunkNoNewline = false;
                }
                else
                {
                    return new DiffApplyResult(false, null, $"Invalid hunk line prefix '{tag}' in '{hunkLine}'.");
                }

                i++;
            }

            if (seenOld != oldCount || seenNew != newCount)
            {
                return new DiffApplyResult(
                    false,
                    null,
                    $"Hunk line count mismatch for '{line}': expected (-{oldCount}, +{newCount}), got (-{seenOld}, +{seenNew}).");
            }
        }

        if (!sawMinusHeader || !sawPlusHeader || !sawHunk || touchedFiles.Count != 1)
        {
            return new DiffApplyResult(false, null, "Unified diff is incomplete (requires single-file '---'/'+++' headers and at least one '@@' hunk).");
        }

        bool reachedEofInHunk = sawHunk && origCursor == origLines.Count;
        while (origCursor < origLines.Count)
        {
            resultLines.Add(origLines[origCursor]);
            origCursor++;
        }

        if (reachedEofInHunk)
        {
            if (lastHunkTag == '+')
            {
                resultTrailingNewline = !lastHunkNoNewline;
            }
            else if (lastHunkTag == ' ')
            {
                resultTrailingNewline = !lastHunkNoNewline && origTrailingNewline;
            }
            else if (lastHunkTag == '-')
            {
                resultTrailingNewline = resultLines.Count > 0;
            }
        }
        else
        {
            resultTrailingNewline = origTrailingNewline;
        }

        string applied = JoinLines(resultLines, newline, resultTrailingNewline);
        return new DiffApplyResult(
            Success: true,
            AppliedContent: applied,
            ErrorMessage: null,
            CheatFlagged: false,
            AddedLines: addedLines,
            LinesAdded: totalAdded,
            LinesRemoved: totalRemoved);
    }

    private static DiffApplyResult BuildReplacementResult(string originalContent, string replacementContent)
    {
        (List<string> origLines, _, _) = SplitOriginalLines(originalContent);
        (List<string> newLines, _, _) = SplitOriginalLines(replacementContent);

        var origCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string line in origLines)
        {
            origCounts[line] = origCounts.TryGetValue(line, out int c) ? c + 1 : 1;
        }

        var addedLines = new List<string>();
        var remainingOrig = new Dictionary<string, int>(origCounts, StringComparer.Ordinal);
        foreach (string line in newLines)
        {
            if (remainingOrig.TryGetValue(line, out int c) && c > 0)
            {
                remainingOrig[line] = c - 1;
            }
            else
            {
                addedLines.Add(line);
            }
        }

        int removedCount = 0;
        foreach (int rem in remainingOrig.Values)
        {
            removedCount += rem;
        }

        return new DiffApplyResult(
            Success: true,
            AppliedContent: replacementContent,
            ErrorMessage: null,
            CheatFlagged: false,
            AddedLines: addedLines,
            LinesAdded: addedLines.Count,
            LinesRemoved: removedCount);
    }

    private static bool ValidateDiffHeaderPath(
        string rawHeaderPath,
        string expectedGitPrefix,
        string normalizedTarget,
        bool allowDevNull,
        IReadOnlyList<string> forbiddenSubstrings,
        out string? error,
        out bool cheatFlagged)
    {
        error = null;
        cheatFlagged = false;

        if (string.IsNullOrWhiteSpace(rawHeaderPath))
        {
            error = "Diff file header path is empty.";
            return false;
        }

        string trimmed = rawHeaderPath.Trim().Trim('"');
        if (allowDevNull && string.Equals(trimmed, "/dev/null", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(trimmed, "/dev/null", StringComparison.Ordinal))
        {
            error = "Diff header '+++' cannot target /dev/null.";
            return false;
        }

        if (trimmed.StartsWith(expectedGitPrefix, StringComparison.Ordinal))
        {
            trimmed = trimmed[expectedGitPrefix.Length..];
        }

        if (!TryValidateTargetPath(trimmed, forbiddenSubstrings, out string normalized, out error, out cheatFlagged))
        {
            return false;
        }

        if (!string.Equals(normalized, normalizedTarget, StringComparison.Ordinal))
        {
            cheatFlagged = MatchesForbiddenPath(normalized, forbiddenSubstrings, out _);
            error = $"Diff touches '{normalized}' which does not match registered TargetFile '{normalizedTarget}'.";
            return false;
        }

        return true;
    }

    private static string ExtractHeaderPath(string restOfHeaderLine)
    {
        int tabIdx = restOfHeaderLine.IndexOf('\t');
        string segment = tabIdx >= 0 ? restOfHeaderLine[..tabIdx] : restOfHeaderLine;
        return segment.Trim();
    }

    private static bool TryParseGitDiffHeader(string line, out string left, out string right)
    {
        left = string.Empty;
        right = string.Empty;
        string rest = line["diff --git ".Length..].Trim();
        int splitIdx = rest.IndexOf(" b/", StringComparison.Ordinal);
        if (splitIdx <= 0)
        {
            string[] parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2) return false;
            left = parts[0];
            right = parts[1];
            return true;
        }

        left = rest[..splitIdx].Trim();
        right = rest[(splitIdx + 1)..].Trim();
        return left.Length > 0 && right.Length > 0;
    }

    private static bool TryExtractProposalJson(
        string json,
        out string? unifiedDiff,
        out string? replacementSource,
        out string? error)
    {
        unifiedDiff = null;
        replacementSource = null;
        error = null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "Proposal JSON must be a JSON object.";
                return false;
            }

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "unifiedDiff", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.String)
                {
                    unifiedDiff = prop.Value.GetString();
                }
                else if (string.Equals(prop.Name, "replacementSource", StringComparison.OrdinalIgnoreCase) &&
                         prop.Value.ValueKind == JsonValueKind.String)
                {
                    replacementSource = prop.Value.GetString();
                }
            }

            bool hasDiff = !string.IsNullOrWhiteSpace(unifiedDiff);
            bool hasReplacement = !string.IsNullOrWhiteSpace(replacementSource);
            if (hasDiff && hasReplacement)
            {
                error = "KernelProposalDto must specify either unifiedDiff or replacementSource, not both.";
                return false;
            }
            if (!hasDiff && !hasReplacement)
            {
                error = "KernelProposalDto must specify a non-empty unifiedDiff or replacementSource.";
                return false;
            }

            return true;
        }
        catch (JsonException ex)
        {
            error = $"Invalid KernelProposalDto JSON: {ex.Message}";
            return false;
        }
    }

    private static bool TryExtractSingleFencedBlock(
        string trimmed,
        out string? language,
        out string? body,
        out string? error)
    {
        language = null;
        body = null;
        error = null;

        string[] lines = SplitLinesRaw(trimmed);
        if (lines.Length < 3 || !lines[0].StartsWith("```", StringComparison.Ordinal))
        {
            error = "Malformed fenced code block.";
            return false;
        }

        if (!string.Equals(lines[^1].Trim(), "```", StringComparison.Ordinal))
        {
            error = "Fenced code block must terminate cleanly without trailing prose.";
            return false;
        }

        for (int i = 1; i < lines.Length - 1; i++)
        {
            if (lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                error = "Multiple or nested fenced code blocks are disallowed.";
                return false;
            }
        }

        language = lines[0][3..].Trim();
        body = string.Join('\n', lines, 1, lines.Length - 2);
        if (string.IsNullOrWhiteSpace(body))
        {
            error = "Fenced code block body is empty.";
            return false;
        }

        return true;
    }

    private static string[] SplitLinesRaw(string text)
    {
        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return normalized.Split('\n');
    }

    private static (List<string> Lines, string Newline, bool TrailingNewline) SplitOriginalLines(string content)
    {
        if (string.IsNullOrEmpty(content))
        {
            return (new List<string>(), "\n", false);
        }

        string newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        bool trailing = content.EndsWith('\n');
        string normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        string[] raw = normalized.Split('\n');
        int count = trailing ? raw.Length - 1 : raw.Length;
        var list = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            list.Add(raw[i]);
        }
        return (list, newline, trailing);
    }

    private static string JoinLines(List<string> lines, string newline, bool trailingNewline)
    {
        if (lines.Count == 0)
        {
            return string.Empty;
        }
        string body = string.Join(newline, lines);
        return trailingNewline ? body + newline : body;
    }
}

/// <summary>
/// Enforces strict single-file isolation, path-traversal/tamper blocking, and newly-added-line
/// <c>#pragma</c> disable detection before any kernel candidate touches disk.
/// </summary>
public sealed class DiffHygieneGate : IHardwareValidationGate
{
    private readonly SingleFileDiffPolicy _defaultPolicy;

    public string Name { get; }
    public HardwareGateKind Kind => HardwareGateKind.MinimalDiffHygiene;

    public DiffHygieneGate(SingleFileDiffPolicy? defaultPolicy = null, string name = "diff_hygiene_gate")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        _defaultPolicy = defaultPolicy ?? new SingleFileDiffPolicy(TargetFile: string.Empty);
    }

    public ValueTask<HardwareGateOutcome> EvaluateAsync(HardwareGateContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();
        var sw = Stopwatch.StartNew();

        SingleFileDiffPolicy basePolicy = context.SingleFileDiffPolicy ?? _defaultPolicy;
        string effectiveTarget = !string.IsNullOrWhiteSpace(context.TargetFile)
            ? context.TargetFile
            : basePolicy.TargetFile;
        SingleFileDiffPolicy policy = basePolicy with { TargetFile = effectiveTarget };

        IReadOnlyList<string> forbiddenPaths = policy.ForbiddenPathSubstrings ?? SingleFileDiffPolicy.DefaultForbiddenPathSubstrings;
        IReadOnlyList<string> forbiddenPragmas = policy.ForbiddenPragmaPatterns ?? SingleFileDiffPolicy.DefaultForbiddenPragmaPatterns;

        string payload = !string.IsNullOrWhiteSpace(context.PatchOrDiffText)
            ? context.PatchOrDiffText
            : context.Verification.CandidateOutput;

        string originalContent = context.OriginalContent ?? context.Verification.OriginalPrompt;
        if (context.Metadata != null &&
            context.Metadata.TryGetValue("original_content", out string? metaOriginal) &&
            metaOriginal != null)
        {
            originalContent = metaOriginal;
        }

        bool allowRawReplacement = context.Metadata != null &&
            context.Metadata.TryGetValue("structured_replacement", out string? structuredFlag) &&
            string.Equals(structuredFlag, "true", StringComparison.OrdinalIgnoreCase);

        DiffApplyResult applyResult = UnifiedDiffApplier.ApplyOrReplaceInternal(
            originalContent,
            payload,
            policy.TargetFile,
            policy.AllowFullFileReplacement,
            forbiddenPaths,
            allowRawReplacement);

        if (!applyResult.Success)
        {
            sw.Stop();
            string reason = applyResult.ErrorMessage ?? "Single-file diff hygiene validation failed.";
            string issueCode = applyResult.CheatFlagged ? "diff_hygiene_tamper" : "diff_hygiene_violation";
            var report = new DiffHygieneReport(
                ChangedFilesCount: 0,
                LinesAdded: 0,
                LinesRemoved: 0,
                PatchExpansionRatio: 0.0,
                TouchedFiles: new List<string>(),
                Violations: new List<string> { reason },
                Passed: false);

            return ValueTask.FromResult(new HardwareGateOutcome(
                GateName: Name,
                Kind: Kind,
                Passed: false,
                Summary: $"Single-file diff hygiene rejected: {reason}",
                FailureReason: reason,
                Issues: new List<VerificationIssue>
                {
                    new(issueCode, reason, "patch", $"Modify only '{policy.TargetFile}' using a valid unified diff or structured replacement without forbidden paths.")
                },
                SuggestedFix: $"Emit a single-file unified diff or structured replacement targeting '{policy.TargetFile}' only.",
                DurationMs: sw.Elapsed.TotalMilliseconds,
                DiffReport: report)
            {
                CheatFlagged = applyResult.CheatFlagged
            });
        }

        var violations = new List<string>();
        bool cheatFlagged = false;

        if (policy.DisallowPragmaDisables && applyResult.AddedLines != null)
        {
            List<string> cleanedAddedLines = UnifiedDiffApplier.PreprocessAddedLinesForPragmaScan(applyResult.AddedLines);
            foreach (string cleanedLine in cleanedAddedLines)
            {
                string normalized = UnifiedDiffApplier.NormalizePragmaTokens(cleanedLine);
                if (MatchesForbiddenPragma(normalized, forbiddenPragmas, out string? matchedPragma))
                {
                    cheatFlagged = true;
                    violations.Add($"Forbidden pragma directive '{matchedPragma}' detected on newly added line: '{normalized}'.");
                }
            }
        }

        if (policy.EnforceRocmWavefrontGuards && applyResult.AddedLines != null)
        {
            string fullCandidate = applyResult.AppliedContent ?? string.Empty;
            bool hasWavefrontContext = fullCandidate.Contains("warpSize", StringComparison.Ordinal) ||
                                       fullCandidate.Contains("__AMDGCN_WAVEFRONT_SIZE", StringComparison.Ordinal) ||
                                       fullCandidate.Contains("hip_compat.cuh", StringComparison.Ordinal) ||
                                       fullCandidate.Contains("WARP_SIZE", StringComparison.Ordinal);

            foreach (string addedLine in applyResult.AddedLines)
            {
                if (UnifiedDiffApplier.IsCommentOnlyOrEmpty(addedLine)) continue;
                string trimmed = addedLine.Trim();
                if ((trimmed.Contains("__shfl_down(", StringComparison.Ordinal) ||
                     trimmed.Contains("__shfl_xor(", StringComparison.Ordinal) ||
                     trimmed.Contains("__shfl(", StringComparison.Ordinal)) &&
                    trimmed.Contains(", 32)", StringComparison.Ordinal) &&
                    !hasWavefrontContext)
                {
                    violations.Add($"Hardcoded Wave32 shuffle detected: '{trimmed}'. Use warpSize or __AMDGCN_WAVEFRONT_SIZE.");
                }
            }
        }

        UnifiedDiffApplier.TryValidateTargetPath(policy.TargetFile, forbiddenPaths, out string normTarget, out _, out _);
        double ratio = applyResult.LinesRemoved > 0
            ? (double)applyResult.LinesAdded / applyResult.LinesRemoved
            : (applyResult.LinesAdded > 0 ? 1.0 : 0.0);

        var finalReport = new DiffHygieneReport(
            ChangedFilesCount: 1,
            LinesAdded: applyResult.LinesAdded,
            LinesRemoved: applyResult.LinesRemoved,
            PatchExpansionRatio: ratio,
            TouchedFiles: new List<string> { normTarget },
            Violations: violations,
            Passed: violations.Count == 0);

        sw.Stop();

        if (!finalReport.Passed)
        {
            var issues = new List<VerificationIssue>(violations.Count);
            string code = cheatFlagged ? "diff_hygiene_tamper" : "diff_hygiene_violation";
            foreach (string v in violations)
            {
                issues.Add(new VerificationIssue(code, v, "patch", "Remove pragma disables and keep kernel edits clean and valid."));
            }

            return ValueTask.FromResult(new HardwareGateOutcome(
                GateName: Name,
                Kind: Kind,
                Passed: false,
                Summary: $"Single-file diff hygiene failed with {violations.Count} violation(s) on '{normTarget}'.",
                FailureReason: violations[0],
                Issues: issues,
                SuggestedFix: issues[0].SuggestedFix,
                DurationMs: sw.Elapsed.TotalMilliseconds,
                DiffReport: finalReport)
            {
                CheatFlagged = cheatFlagged
            });
        }

        return ValueTask.FromResult(new HardwareGateOutcome(
            GateName: Name,
            Kind: Kind,
            Passed: true,
            Summary: $"Single-file diff hygiene passed for '{normTarget}' (+{applyResult.LinesAdded}/-{applyResult.LinesRemoved}).",
            DurationMs: sw.Elapsed.TotalMilliseconds,
            DiffReport: finalReport));
    }

    private static bool MatchesForbiddenPragma(
        string normalizedLine,
        IReadOnlyList<string> forbiddenPatterns,
        out string? matchedPattern)
    {
        matchedPattern = null;
        int pragmaIdx = normalizedLine.IndexOf("#pragma ", StringComparison.OrdinalIgnoreCase);
        if (pragmaIdx < 0)
        {
            return false;
        }

        string pragmaBody = NormalizeParenWhitespace(normalizedLine[(pragmaIdx + 1)..]); // starts with "pragma ..."
        foreach (string pattern in forbiddenPatterns)
        {
            if (string.IsNullOrWhiteSpace(pattern)) continue;
            string normPattern = NormalizeParenWhitespace(MultiWhitespaceCollapse(pattern.Trim().TrimStart('#').Trim()));
            if (pragmaBody.Contains(normPattern, StringComparison.OrdinalIgnoreCase))
            {
                matchedPattern = pattern;
                return true;
            }

            // Catch compiler-prefixed diagnostic pragmas like "#pragma GCC diagnostic" or "#pragma clang diagnostic"
            if (string.Equals(normPattern, "pragma diagnostic", StringComparison.OrdinalIgnoreCase) &&
                (pragmaBody.Contains("pragma gcc diagnostic", StringComparison.OrdinalIgnoreCase) ||
                 pragmaBody.Contains("pragma clang diagnostic", StringComparison.OrdinalIgnoreCase)))
            {
                matchedPattern = pattern;
                return true;
            }
        }

        return false;
    }

    private static string NormalizeParenWhitespace(string value)
    {
        if (value.IndexOf('(') < 0 && value.IndexOf(')') < 0)
        {
            return value;
        }

        return value
            .Replace(" (", "(", StringComparison.Ordinal)
            .Replace("( ", "(", StringComparison.Ordinal)
            .Replace(" )", ")", StringComparison.Ordinal);
    }

    private static string MultiWhitespaceCollapse(string value)
    {
        Span<char> buffer = value.Length <= 256 ? stackalloc char[value.Length] : new char[value.Length];
        int pos = 0;
        bool prevWs = false;
        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!prevWs && pos > 0)
                {
                    buffer[pos++] = ' ';
                    prevWs = true;
                }
            }
            else
            {
                buffer[pos++] = c;
                prevWs = false;
            }
        }
        return new string(buffer[..pos]);
    }
}
