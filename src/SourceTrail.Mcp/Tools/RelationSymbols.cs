using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using SourceTrail.Core.Models;
using SourceTrail.Relations;

namespace SourceTrail.Mcp.Tools;

/// <summary>
/// find_symbol and get_symbol_overview answered from the relation index (bound declarations of the configured .sln).
/// Every method returns null when the index cannot answer: no published index, no match, an input it does not know
/// (old source IDs, files outside the solution) or a matched file that changed on disk after indexing. Callers then
/// use the syntax index.
/// </summary>
public sealed class RelationSymbols(AnalysisOptions analysis, RelationOptions relations, ILogger<RelationSymbols> logger)
{
    private static readonly string[] TypeKinds = ["Class", "Struct", "Interface", "Enum"];
    private static readonly string[] MemberKinds = ["Field", "Property", "Method", "Constructor", "Event", "Delegate"];
    private static readonly string[] AccessorPrefixes = ["get_", "set_", "init_", "add_", "remove_"];
    private readonly Dictionary<string, (DateTime Written, long Length, string Hash)> _diskHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _hashLock = new();

    public Page<SymbolInfo>? Find(string query, int offset, int limit)
    {
        using var snapshot = Open();
        if (snapshot is null || string.IsNullOrWhiteSpace(query)) return null;
        var reader = new Reader(snapshot);
        var warnings = new List<string>();
        List<SymbolRecord> matches;
        if (query.Contains('|'))
        {
            if (snapshot.Symbol(query) is not { IsSource: true } exact) return null;
            matches = [exact];
        }
        else
        {
            var parts = query.Split('(')[0].TrimEnd('.').Split('.');
            var leaf = parts[^1];
            if (leaf.Length == 0) return null;
            matches = snapshot.SourceSymbolsByName(leaf)
                .Where(symbol => IsListed(symbol) && (symbol.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    symbol.Display.Contains(query, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(symbol => symbol.Name.Equals(query, StringComparison.OrdinalIgnoreCase) || symbol.Display == query)
                .ThenBy(symbol => symbol.Display, StringComparer.Ordinal).ToList();
            // Same rule as the syntax index: an exact name hides longer names that only contain it.
            var exact = matches.Where(symbol => IsExactMatch(symbol, query)).ToList();
            if (exact.Count > 0 && exact.Count < matches.Count)
            {
                warnings.Add($"Exact-name declarations only; {matches.Count - exact.Count} substring matches omitted. Query a longer or different name to see them.");
                matches = exact;
            }
            if (matches.Count == 0 && parts.Length > 1)
            {
                var (inherited, chain) = Inherited(snapshot, parts[^2].Split('<')[0], leaf);
                if (inherited.Count > 0)
                {
                    matches = inherited;
                    warnings.Add($"No member '{leaf}' is declared on {parts[^2]}; showing members declared on base types ({string.Join(" → ", chain)}), bound by the compiler.");
                }
            }
        }
        if (matches.Count == 0) return null;
        var page = matches.Skip(offset).Take(limit).Select(symbol => reader.Info(symbol, reader.Primary(symbol))).ToArray();
        if (page.Any(item => item.File is { } file && reader.Stale(file, this))) return null;
        warnings.Add(Notice(snapshot));
        return new(page, matches.Count, offset, limit, offset + page.Length < matches.Count, SnapshotId(snapshot), warnings);
    }

    public SymbolOverview? Overview(string symbolOrFile, string? memberQuery)
    {
        using var snapshot = Open();
        if (snapshot is null) return null;
        var reader = new Reader(snapshot);
        SymbolInfo[] items; SymbolRecord? owner = null;
        if (Path.IsPathFullyQualified(symbolOrFile))
        {
            if (!symbolOrFile.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || !File.Exists(symbolOrFile)) return null;
            var declared = snapshot.DeclaredIn(Path.GetFullPath(symbolOrFile));
            if (declared.Count == 0 || reader.Stale(declared[0].Declaration.File, this)) return null;
            items = declared.Where(row => IsListed(row.Symbol) && (TypeKinds.Contains(row.Symbol.Kind) || MemberKinds.Contains(row.Symbol.Kind)))
                .Select(row => reader.Info(row.Symbol, row.Declaration)).ToArray();
        }
        else if (symbolOrFile.Contains('|') && snapshot.Symbol(symbolOrFile) is { IsSource: true } found)
        {
            owner = found;
            items = new[] { found }.Concat(snapshot.Members(found.Key).Where(member => member.IsSource && IsListed(member)))
                .Select(symbol => reader.Info(symbol, reader.Primary(symbol))).ToArray();
            if (items.Select(item => item.File).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Any(file => reader.Stale(file, this))) return null;
        }
        else return null;

        var types = items.Where(item => TypeKinds.Contains(item.SymbolKind)).ToArray();
        var baseTypes = types.Select(type => (type, bases: snapshot.TypeHierarchy(type.Id, incoming: false)
                .Select(relation => relation.ToKey).OfType<string>().Distinct().Select(key => snapshot.Symbol(key)?.Display ?? key).ToArray()))
            .Where(entry => entry.bases.Length > 0).Select(entry => entry.type.FullName + " : " + string.Join(", ", entry.bases)).ToArray();
        var derivedFrom = owner is not null ? (TypeKinds.Contains(owner.Kind) ? owner.Key : null) : types.Length == 1 ? types[0].Id : null;
        var derived = derivedFrom is null ? [] : snapshot.TypeHierarchy(derivedFrom, incoming: true).Select(relation => relation.FromKey).Distinct()
            .Select(key => (key, symbol: snapshot.Symbol(key), declaration: reader.PrimaryOrNull(key)))
            .Where(entry => entry.declaration is not null)
            .Select(entry => new DerivedTypeInfo(entry.key, entry.symbol?.Display ?? entry.key, entry.declaration!.File, entry.declaration.StartLine))
            .OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
        var warnings = new List<string> { Notice(snapshot) };
        if (baseTypes.Length > 0) warnings.Add("Members inherited from BaseTypes are not listed; query find_symbol with 'BaseType.Member' or 'Type.Member'.");
        bool Member(SymbolInfo item) => string.IsNullOrWhiteSpace(memberQuery) || item.Name.Contains(memberQuery.Trim(), StringComparison.OrdinalIgnoreCase);
        SymbolInfo[] Of(string kind) => items.Where(item => item.SymbolKind == kind && Member(item)).ToArray();
        return new(types, Of("Field"), Of("Property"), Of("Method"), Of("Constructor"), Of("Event"), SnapshotId(snapshot), warnings)
        {
            BaseTypes = baseTypes.Length == 0 ? null : baseTypes, DerivedTypes = derived.Length == 0 ? null : derived
        };
    }

    /// <summary>The declaration of a relation key (the non-Designer part of a partial type first), for tools that take syntax-index IDs.</summary>
    public (string File, int StartLine, int EndLine, string Name, string Kind)? Declaration(string key)
    {
        using var snapshot = Open();
        if (snapshot?.Symbol(key) is not { IsSource: true } symbol) return null;
        var declaration = new Reader(snapshot).PrimaryOrNull(key);
        return declaration is null ? null : (declaration.File, declaration.StartLine, declaration.EndLine, symbol.Name, symbol.Kind);
    }

    private RelationSnapshot? Open()
    {
        var solution = analysis.SolutionPath;
        if (string.IsNullOrWhiteSpace(solution) || !solution.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)) return null;
        var path = relations.ResolveDatabasePath(solution);
        if (!File.Exists(path)) return null;
        try { return RelationSnapshot.Open(path); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogInformation("Relation index not used for symbol lookup ({ErrorType}).", error.GetType().Name);
            return null;
        }
    }

    private static string SnapshotId(RelationSnapshot snapshot) => "relation-generation-" + snapshot.Generation;

    private static string Notice(RelationSnapshot snapshot) =>
        $"From the relation index (generation {snapshot.Generation}, compiler-bound declarations). Ids are relation keys: pass them to get_relations / trace_path as is; other tools accept them too.";

    // Property and event accessors are listed through their property or event, as in the syntax index.
    private static bool IsListed(SymbolRecord symbol) => !(symbol.Kind == "Method" &&
        AccessorPrefixes.Any(prefix => symbol.Name.StartsWith(prefix, StringComparison.Ordinal) &&
            symbol.Display.EndsWith("." + prefix[..^1], StringComparison.Ordinal)));

    // "Save", "Repository.Save", "Repository.Save(" match every overload; "Repository.Save()" matches only that one.
    private static bool IsExactMatch(SymbolRecord symbol, string query)
    {
        if (query.EndsWith(')'))
            return symbol.Display.Equals(query, StringComparison.OrdinalIgnoreCase) || symbol.Display.EndsWith("." + query, StringComparison.OrdinalIgnoreCase);
        var name = query.Split('(')[0].TrimEnd('.');
        var declared = symbol.Display.Split('(')[0];
        return !name.Contains('.') ? symbol.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
            : declared.Equals(name, StringComparison.OrdinalIgnoreCase) || declared.EndsWith("." + name, StringComparison.OrdinalIgnoreCase);
    }

    // Bound base types (at most four levels) of the source types named typeName, and their members named member.
    private static (List<SymbolRecord> Members, List<string> Chain) Inherited(RelationSnapshot snapshot, string typeName, string member)
    {
        var chain = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = snapshot.SourceSymbolsByName(typeName).Where(symbol => TypeKinds.Contains(symbol.Kind) && symbol.Name == typeName)
            .Select(symbol => symbol.Key).ToList();
        for (int depth = 0; depth < 4 && current.Count > 0; depth++)
        {
            current = current.SelectMany(key => snapshot.TypeHierarchy(key, incoming: false)).Where(relation => relation.Kind == "Inherits")
                .Select(relation => relation.ToKey).OfType<string>().Where(seen.Add).ToList();
            if (current.Count == 0) break;
            chain.AddRange(current.Select(key => snapshot.Symbol(key)?.Name ?? key));
            var members = current.SelectMany(snapshot.Members).Where(symbol => symbol.IsSource && symbol.Name == member && IsListed(symbol)).ToList();
            if (members.Count > 0) return (members, chain);
        }
        return ([], chain);
    }

    private bool DiskMatches(string file, string indexedHash)
    {
        var info = new FileInfo(file);
        if (!info.Exists) return false;
        lock (_hashLock)
        {
            if (_diskHashes.TryGetValue(file, out var cached) && cached.Written == info.LastWriteTimeUtc && cached.Length == info.Length)
                return cached.Hash == indexedHash;
        }
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        lock (_hashLock) _diskHashes[file] = (info.LastWriteTimeUtc, info.Length, hash);
        return hash == indexedHash;
    }

    /// <summary>Per-answer reads: declarations, owners and staleness of one snapshot, cached for the answer.</summary>
    private sealed class Reader(RelationSnapshot snapshot)
    {
        private readonly Dictionary<string, bool> _stale = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, bool> _ui = new(StringComparer.Ordinal);

        public bool Stale(string file, RelationSymbols owner)
        {
            if (_stale.TryGetValue(file, out var known)) return known;
            var record = snapshot.File(file);
            return _stale[file] = record is null || !owner.DiskMatches(file, record.ContentHash);
        }

        public DeclarationRecord? PrimaryOrNull(string key) => snapshot.Declarations(key)
            .OrderBy(declaration => declaration.File.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();

        public DeclarationRecord? Primary(SymbolRecord symbol) => PrimaryOrNull(symbol.Key);

        public SymbolInfo Info(SymbolRecord symbol, DeclarationRecord? declaration)
        {
            var container = symbol.Container is null ? null : snapshot.Symbol(symbol.Container);
            var containingType = container is not null && TypeKinds.Contains(container.Kind) ? container : null;
            return new(symbol.Key, symbol.Name, symbol.Kind, Namespace(symbol), symbol.Display, symbol.Display, symbol.Project ?? "",
                declaration?.File, declaration?.StartLine, containingType?.Display, containingType is not null && IsUi(containingType.Key));
        }

        private string Namespace(SymbolRecord symbol)
        {
            for (var key = symbol.Container; key is not null; key = snapshot.Symbol(key)?.Container)
            {
                int at = key.IndexOf("|N:", StringComparison.Ordinal);
                if (at >= 0) return key[(at + 3)..];
            }
            return "";
        }

        // Same test as the syntax index: the containing type's base list names something with "Form".
        private bool IsUi(string typeKey)
        {
            if (_ui.TryGetValue(typeKey, out var known)) return known;
            return _ui[typeKey] = snapshot.TypeHierarchy(typeKey, incoming: false)
                .Any(relation => relation.ToKey is { } to && to[(to.LastIndexOf('.') + 1)..].Contains("Form", StringComparison.Ordinal));
        }
    }
}
