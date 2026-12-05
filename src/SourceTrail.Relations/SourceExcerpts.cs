using System.Security.Cryptography;
using Microsoft.CodeAnalysis.Text;

namespace SourceTrail.Relations;

/// <summary>
/// One piece of verbatim source from the index generation the relations came from (never the current disk text).
/// Role: CallSite / RuleEvidence (required) or StartBody / MethodBody / SqlDefinition (context).
/// </summary>
public sealed record SourceExcerpt(string Role, bool Required, string Language, string File, string ContentHash, int StartLine,
    int EndLine, string? Text, bool Complete, int? NextStartLine, int? NextColumn, bool DiskMatches, int? StepIndex, string? Symbol);

/// <summary>
/// Status: Complete, ContextOmitted (all required evidence returned, some context deferred) or
/// RequiredEvidenceExceedsBudget (some required evidence is split or deferred; read Pending with read_indexed_source).
/// </summary>
public sealed record ExcerptSet(long Generation, int BudgetChars, int UsedChars, string Status, IReadOnlyList<SourceExcerpt> Items,
    IReadOnlyList<SourceExcerpt> Pending, bool Stale, IReadOnlyList<string> StaleFiles);

public sealed record SourceRead(string Status, long Generation, string File, string? ContentHash, int StartLine, int EndLine,
    string? Text, bool Complete, int? NextStartLine, int? NextColumn, bool DiskMatches);

public static class SourceExcerpts
{
    public static ExcerptSet Build(RelationSnapshot snapshot, PathResult path, int budgetChars, bool includeContext = true)
    {
        if (budgetChars < 1) throw new ArgumentOutOfRangeException(nameof(budgetChars));
        var disk = new DiskCheck();
        var required = new List<SourceExcerpt>();
        var context = new List<SourceExcerpt>();
        var seen = new HashSet<(string, int, int)>();
        foreach (var step in path.Steps)
        {
            var relation = step.Relation;
            Add(required, Excerpt(snapshot, disk, "CallSite", true, relation.OwnerFile, relation.StatementStartLine, relation.StatementEndLine,
                step.Index, step.FromKey), seen);
            if (relation.RuleFile is not null && relation.RuleLine is { } ruleLine)
                Add(required, Excerpt(snapshot, disk, "RuleEvidence", true, relation.RuleFile, ruleLine, ruleLine, step.Index, step.ToKey), seen);
        }
        if (includeContext && path.Start is not null)
        {
            var bodies = new List<string> { path.Start.Key };
            bodies.AddRange(path.Steps.Select(step => step.FromKey));
            foreach (var key in bodies.Distinct())
                foreach (var declaration in snapshot.Declarations(key))
                    Add(context, Excerpt(snapshot, disk, key == path.Start.Key ? "StartBody" : "MethodBody", false, declaration.File,
                        declaration.StartLine, declaration.EndLine, null, key), seen);
            if (path.Target is { } target && path.Steps.Count > 0)
                foreach (var declaration in snapshot.Declarations(target.Key))
                    Add(context, Excerpt(snapshot, disk, target.Key.StartsWith("sql:", StringComparison.Ordinal) ? "SqlDefinition" : "MethodBody",
                        false, declaration.File, declaration.StartLine, declaration.EndLine, null, target.Key), seen);
        }

        var items = new List<SourceExcerpt>(); var pending = new List<SourceExcerpt>();
        int used = 0; bool requiredShort = false;
        foreach (var excerpt in required)
        {
            int length = excerpt.Text?.Length ?? 0;
            if (excerpt.Text is null) { pending.Add(excerpt); requiredShort = true; continue; }
            if (used + length <= budgetChars) { items.Add(excerpt); used += length; continue; }
            requiredShort = true;
            if (items.Count == 0 && pending.Count == 0)
            {
                // One required piece is larger than the whole budget: return an explicit first part, never a silent cut.
                var part = Split(snapshot, excerpt, budgetChars);
                items.Add(part); used += part.Text?.Length ?? 0;
                if (part.NextStartLine is not null)
                    pending.Add(excerpt with { StartLine = part.NextStartLine.Value, Text = null, Complete = false, NextStartLine = part.NextStartLine,
                        NextColumn = part.NextColumn });
                continue;
            }
            pending.Add(excerpt with { Text = null, Complete = false });
        }
        bool contextShort = false;
        foreach (var excerpt in context)
        {
            int length = excerpt.Text?.Length ?? 0;
            if (excerpt.Text is not null && !requiredShort && used + length <= budgetChars) { items.Add(excerpt); used += length; }
            else { pending.Add(excerpt with { Text = null, Complete = false }); contextShort = true; }
        }
        var staleFiles = items.Concat(pending).Where(item => !item.DiskMatches).Select(item => item.File).Distinct().ToArray();
        return new(snapshot.Generation, budgetChars, used,
            requiredShort ? "RequiredEvidenceExceedsBudget" : contextShort ? "ContextOmitted" : "Complete",
            items, pending, staleFiles.Length > 0, staleFiles);
    }

    /// <summary>Reads stored text of a file from this generation. A changed expected hash returns no text.</summary>
    public static SourceRead Read(RelationSnapshot snapshot, string file, string? expectedHash, int startLine, int endLine, int maxChars,
        int startColumn = 1)
    {
        var record = snapshot.File(file);
        if (record is null) return new("FileNotIndexed", snapshot.Generation, file, null, startLine, endLine, null, false, null, null, false);
        bool diskMatches = new DiskCheck().Matches(file, record.ContentHash);
        if (expectedHash is not null && expectedHash != record.ContentHash)
            return new("IndexedVersionChanged", snapshot.Generation, file, record.ContentHash, startLine, endLine, null, false, null, null, diskMatches);
        var content = snapshot.Content(record.ContentHash);
        if (content is null) return new("ContentMissing", snapshot.Generation, file, record.ContentHash, startLine, endLine, null, false, null, null, diskMatches);
        var (text, complete, nextLine, nextColumn, lastLine) = Slice(content, startLine, startColumn, endLine, maxChars);
        return new(complete ? "Complete" : "Partial", snapshot.Generation, file, record.ContentHash, startLine, lastLine, text, complete,
            nextLine, nextColumn, diskMatches);
    }

    private static void Add(List<SourceExcerpt> list, SourceExcerpt excerpt, HashSet<(string, int, int)> seen)
    {
        if (seen.Add((excerpt.File, excerpt.StartLine, excerpt.EndLine))) list.Add(excerpt);
    }

    private static SourceExcerpt Excerpt(RelationSnapshot snapshot, DiskCheck disk, string role, bool required, string file,
        int startLine, int endLine, int? step, string? symbol)
    {
        var record = snapshot.File(file);
        var language = file.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) ? "Sql" : "CSharp";
        if (record is null || snapshot.Content(record.ContentHash) is not { } content)
            return new(role, required, language, file, record?.ContentHash ?? "", startLine, endLine, null, false, null, null, false, step, symbol);
        var (text, _, _, _, _) = Slice(content, startLine, 1, endLine, int.MaxValue);
        return new(role, required, language, file, record.ContentHash, startLine, endLine, text, true, null, null,
            disk.Matches(file, record.ContentHash), step, symbol);
    }

    private static SourceExcerpt Split(RelationSnapshot snapshot, SourceExcerpt excerpt, int budget)
    {
        var content = snapshot.Content(excerpt.ContentHash)!;
        var (text, complete, nextLine, nextColumn, lastLine) = Slice(content, excerpt.StartLine, 1, excerpt.EndLine, budget);
        return excerpt with { EndLine = lastLine, Text = text, Complete = complete, NextStartLine = nextLine, NextColumn = nextColumn };
    }

    /// <summary>Whole lines while they fit; a single line longer than the budget is cut at a reported column.</summary>
    private static (string Text, bool Complete, int? NextLine, int? NextColumn, int LastLine) Slice(string content, int startLine,
        int startColumn, int endLine, int maxChars)
    {
        var lines = SourceText.From(content).Lines;
        startLine = Math.Clamp(startLine, 1, lines.Count); endLine = Math.Clamp(endLine, startLine, lines.Count);
        var builder = new System.Text.StringBuilder();
        for (int number = startLine; number <= endLine; number++)
        {
            var line = lines[number - 1];
            int offset = number == startLine ? Math.Clamp(startColumn - 1, 0, line.Span.Length) : 0;
            var lineText = content.Substring(line.Start + offset, line.EndIncludingLineBreak - line.Start - offset);
            if (number == endLine) lineText = lineText.TrimEnd('\r', '\n');
            if (builder.Length + lineText.Length <= maxChars) { builder.Append(lineText); continue; }
            if (builder.Length == 0)
            {
                builder.Append(lineText.AsSpan(0, maxChars));
                return (builder.ToString(), false, number, offset + maxChars + 1, number);
            }
            return (builder.ToString(), false, number, 1, number - 1);
        }
        return (builder.ToString(), true, null, null, endLine);
    }

    private sealed class DiskCheck
    {
        private readonly Dictionary<string, string?> _hashes = new(StringComparer.OrdinalIgnoreCase);
        public bool Matches(string file, string hash)
        {
            if (!_hashes.TryGetValue(file, out var current))
                _hashes[file] = current = File.Exists(file) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))) : null;
            return current == hash;
        }
    }
}
