using Microsoft.Extensions.Configuration;
using SourceTrail.Core.Models;

namespace SourceTrail.Mcp;

/// <summary>What the project mode decided for this process, kept for status hints.</summary>
public sealed record ProjectContext(string? Root, string? SettingsFile, bool SourceSkipped, bool SqlConfigured, string? SettingsStamp)
{
    public static readonly ProjectContext None = new(null, null, false, true, null);
}

/// <summary>
/// Project mode (--project): the project folder is the analysis target and its .sourcetrail.json holds the settings
/// that differ per project, such as the SQL folder. Paths in that file may be relative to the project folder, so one
/// committed file works for every checkout.
/// </summary>
public static class ProjectSettings
{
    public const string FileName = ".sourcetrail.json";

    public static string SettingsFile(string root) => Path.Combine(root, FileName);

    /// <summary>
    /// Adds the project's settings file as an optional JSON source. The default physical file provider hides
    /// dot-prefixed files, which would silently skip .sourcetrail.json, so the provider here excludes nothing.
    /// </summary>
    public static IConfigurationBuilder AddSettingsFile(this IConfigurationBuilder configuration, string root) =>
        !Directory.Exists(root) ? configuration : configuration.AddJsonFile(source =>
        {
            source.FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(root,
                Microsoft.Extensions.FileProviders.Physical.ExclusionFilters.None);
            source.Path = FileName;
            source.Optional = true;
            source.ReloadOnChange = false;
        });

    /// <summary>
    /// Whether the folder can be indexed without a settings file: it has one, or a solution/project file at its top.
    /// Guards against indexing a whole home folder when a client starts outside a project.
    /// </summary>
    public static bool LooksLikeProject(string root)
    {
        if (File.Exists(SettingsFile(root))) return true;
        try
        {
            return Directory.EnumerateFiles(root, "*.sln").Any() || Directory.EnumerateFiles(root, "*.slnx").Any() ||
                Directory.EnumerateFiles(root, "*.csproj").Any();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Sets the analysis target from the project. Only the project's own file decides the source and SQL folders: values
    /// from the appsettings.json next to the server belong to the single shared server and are ignored here.
    /// Without Analysis.SolutionPath the project folder itself is indexed; without Database.SqlFolder SQL stays off.
    /// </summary>
    public static ProjectContext Apply(string? root, AnalysisOptions analysis, DatabaseOptions database)
    {
        if (root is null) return ProjectContext.None;
        var file = SettingsFile(root);
        var stamp = SettingsStamp(root);
        var project = new ConfigurationBuilder().AddSettingsFile(root).Build();
        var solution = project["Analysis:SolutionPath"];
        var sqlFolder = project["Database:SqlFolder"];
        var skipped = false;
        if (!string.IsNullOrWhiteSpace(solution))
            analysis.SolutionPath = Path.GetFullPath(solution, root);
        else if (LooksLikeProject(root))
            analysis.SolutionPath = root;
        else
        {
            analysis.SolutionPath = "";
            skipped = true;
        }
        database.SqlFolder = string.IsNullOrWhiteSpace(sqlFolder) ? "" : Path.GetFullPath(sqlFolder, root);
        return new ProjectContext(root, File.Exists(file) ? file : null, skipped, database.SqlFolder.Length > 0, stamp);
    }

    /// <summary>Status hint for a project without a SQL folder, so the client can ask the user and create the file.</summary>
    public static string MissingSqlFolderHint(ProjectContext project) =>
        $"No SQL folder is configured for project '{project.Root}'. To analyze SQL scripts, add Database.SqlFolder " +
        $"(absolute, or relative to the project folder) to {SettingsFile(project.Root!)}, e.g. " +
        "{ \"Database\": { \"SqlFolder\": \"DatabaseScripts\" } }. The next bridge connection restarts this project's server with it.";

    /// <summary>
    /// Identifies the settings a server started with: the settings file's last write time, or "none". A bridge that sees
    /// a different stamp restarts the project's server so an added or edited file takes effect.
    /// </summary>
    public static string SettingsStamp(string root)
    {
        var file = SettingsFile(root);
        return File.Exists(file) ? File.GetLastWriteTimeUtc(file).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none";
    }

    /// <summary>Status hint for a folder that was not indexed because it does not look like a project.</summary>
    public static string SkippedSourceHint(ProjectContext project) =>
        $"'{project.Root}' has no .sln, .slnx or .csproj at its top and no {FileName}, so it was not indexed. " +
        $"Start the client in the project folder, or set Analysis.SolutionPath in {SettingsFile(project.Root!)}.";
}
