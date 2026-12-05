using System.Text.Json;
using System.Text.Json.Serialization;
using SourceTrail.Relations;

// Separate-process probe: proves that a later process answers from the stored index alone.
//   index <solution.sln> <index.db> <sqlFolder|-> [wrappers.json]
//     wrappers.json: [{"TypeFullName":"...","MethodName":"...","ArgumentIndex":0,"ParameterName":"cmdText"}, ...]
//   trace <index.db> <start> <target> <budgetChars>
//   relations <index.db> <symbol> <Forward|Backward> <mode>
var json = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
switch (args.ElementAtOrDefault(0))
{
    case "index" when args.Length is 4 or 5:
        ProcedureWrapperRule[] wrappers = args.Length == 5
            ? JsonSerializer.Deserialize<ProcedureWrapperRule[]>(File.ReadAllText(args[4]), json) ?? []
            : [new("Rel.Core.Db", "ExecuteProcedure", 0), new("Rel.Core.Db", "ExecuteDefault", 0)];
        var result = await RelationIndexer.RefreshAsync(new RelationIndexOptions
        {
            SolutionPath = args[1], DatabasePath = args[2], SqlFolder = args[3] == "-" ? null : args[3],
            ProcedureWrappers = wrappers
        }, CancellationToken.None);
        Console.WriteLine(JsonSerializer.Serialize(result, json));
        return 0;
    case "trace" when args.Length == 5:
    {
        using var snapshot = RelationSnapshot.Open(args[1]);
        var path = PathFinder.Find(snapshot, new PathRequest(args[2], args[3]));
        var excerpts = SourceExcerpts.Build(snapshot, path, int.Parse(args[4]));
        Console.WriteLine(JsonSerializer.Serialize(new { path, excerpts, processId = Environment.ProcessId }, json));
        return 0;
    }
    case "relations" when args.Length == 5:
    {
        using var snapshot = RelationSnapshot.Open(args[1]);
        var relations = RelationQueries.GetRelations(snapshot, args[2], Enum.Parse<TraversalDirection>(args[3]),
            new TraversalOptions(Enum.Parse<TraversalMode>(args[4])));
        Console.WriteLine(JsonSerializer.Serialize(relations, json));
        return 0;
    }
    case "measure" when args.Length == 4:
    {
        // Cold (first in this process) and warm timings of: snapshot open, path query, excerpt build.
        var samples = new List<object>();
        for (int run = 0; run < 6; run++)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using var snapshot = RelationSnapshot.Open(args[1]);
            var open = watch.Elapsed.TotalMilliseconds; watch.Restart();
            var path = PathFinder.Find(snapshot, new PathRequest(args[2], args[3]));
            var find = watch.Elapsed.TotalMilliseconds; watch.Restart();
            var excerpts = SourceExcerpts.Build(snapshot, path, 100_000);
            var source = watch.Elapsed.TotalMilliseconds;
            samples.Add(new { run, open, find, source, path.Status, steps = path.Steps.Count, path.Visited, excerpts.UsedChars });
        }
        Console.WriteLine(JsonSerializer.Serialize(samples, json));
        return 0;
    }
    default:
        Console.Error.WriteLine("Usage: index <sln> <db> <sql|-> | trace <db> <start> <target> <budget> | relations <db> <symbol> <dir> <mode>");
        return 2;
}
