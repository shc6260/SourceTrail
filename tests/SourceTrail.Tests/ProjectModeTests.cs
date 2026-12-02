using Microsoft.Extensions.Logging.Abstractions;
using SourceTrail.Core.Models;
using SourceTrail.Mcp;
using SourceTrail.Mcp.Bridge;
using SourceTrail.Mcp.Tools;
using SourceTrail.SqlServer.Metadata;
using Xunit;

namespace SourceTrail.Tests;

public sealed class ProjectModeTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "sourcetrail-project-" + Guid.NewGuid().ToString("N"));

    public ProjectModeTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, true); } catch (IOException) { }
    }

    [Fact]
    public void ProjectSwitchMapsToServerProject()
    {
        Assert.Equal(["--Server:Transport=Bridge", "--Server:Project=."],
            ServerOptions.NormalizeArguments(["--bridge", "--project", "."]));
        Assert.Equal([@"--Server:Project=C:\dev\phase2", "--Server:Transport=Http"],
            ServerOptions.NormalizeArguments([@"--project=C:\dev\phase2", "--http"]));
        // A trailing --project without a value is left for the configuration provider to report.
        Assert.Equal(["--project"], ServerOptions.NormalizeArguments(["--project"]));
    }

    [Fact]
    public void ProjectResolvesToFullPathWithoutTrailingSeparator()
    {
        var options = new ServerOptions { Project = root + Path.DirectorySeparatorChar };
        options.NormalizeProject();
        Assert.Equal(root, options.Project);
        var empty = new ServerOptions { Project = " " };
        empty.NormalizeProject();
        Assert.Null(empty.Project);
    }

    [Fact]
    public void ProjectPortsAreStableAndCoverTheRange()
    {
        var ports = ServerOptions.ProjectPortCandidates(@"C:\dev\phase2").ToArray();
        Assert.Equal(ServerOptions.ProjectPortCount, ports.Distinct().Count());
        Assert.All(ports, port => Assert.InRange(port, 3921, 3999));
        Assert.Equal(ports, ServerOptions.ProjectPortCandidates(@"c:\DEV\phase2"));
        Assert.NotEqual(ports[0], ServerOptions.ProjectPortCandidates(@"D:\SUS\dolgoji\phase2").First());
    }

    [Theory]
    [InlineData(@"C:\dev\phase2", @"SourceTrail\C--dev-phase2")]
    [InlineData(@"D:\SUS\dolgoji\phase2", @"SourceTrail\D--SUS-dolgoji-phase2")]
    [InlineData(@"C:\", @"SourceTrail\C")]
    public void ProjectTaskNameIsReadableAndSafe(string project, string expected) =>
        Assert.Equal(expected, ServerOptions.ProjectTaskName(project));

    [Fact]
    public void BridgeUsesProjectPortAndTask()
    {
        var options = new ServerOptions { Transport = "Bridge", Project = @"C:\dev\phase2" };
        options.ApplyProject();
        Assert.Equal(ServerOptions.ProjectPortCandidates(@"C:\dev\phase2").First(), options.BaseUri.Port);
        Assert.Equal(@"SourceTrail\C--dev-phase2", options.LaunchTask);
        options.Validate();

        var noTask = new ServerOptions { Project = @"C:\dev\phase2", LaunchTask = "" };
        noTask.ApplyProject();
        Assert.Equal("", noTask.LaunchTask);

        var shared = new ServerOptions();
        shared.ApplyProject();
        Assert.Equal("http://127.0.0.1:3920", shared.Url);
        Assert.Equal("SourceTrail MCP", shared.LaunchTask);
    }

    [Fact]
    public void ProjectTaskCarriesPortAndProject()
    {
        var arguments = LaunchTask.ProjectServerArguments("http://127.0.0.1:3930", "/mcp", @"C:\dev\phase2");
        Assert.Equal(@"--http --Server:AutoShutdown=true --Server:Url=http://127.0.0.1:3930 --Server:Path=/mcp --project ""C:\dev\phase2""", arguments);
        Assert.EndsWith(@"--project ""C:\.""", LaunchTask.ProjectServerArguments("http://127.0.0.1:3930", "/mcp", @"C:\"));
        var xml = LaunchTask.Build(@"C:\Tools\SourceTrail.Launcher.exe", @"PC\user", arguments);
        Assert.Equal(arguments, LaunchTask.ArgumentsOf(xml));
        Assert.Equal(LaunchTask.ServerArguments, LaunchTask.ArgumentsOf(LaunchTask.Build(@"C:\Tools\SourceTrail.Launcher.exe", @"PC\user")));
        Assert.Null(LaunchTask.ArgumentsOf("not xml"));
    }

    [Fact]
    public void ProjectFolderIsTheTargetAndServerWidePathsAreIgnored()
    {
        File.WriteAllText(Path.Combine(root, "App.sln"), "");
        var analysis = new AnalysisOptions { SolutionPath = @"C:\elsewhere\Other.sln" };
        var database = new DatabaseOptions { SqlFolder = @"C:\elsewhere\Sql" };
        var project = ProjectSettings.Apply(root, analysis, database);
        Assert.Equal(root, analysis.SolutionPath);
        Assert.Equal("", database.SqlFolder);
        Assert.False(project.SqlConfigured);
        Assert.False(project.SourceSkipped);
        Assert.Null(project.SettingsFile);
        Assert.Equal("none", project.SettingsStamp);
    }

    [Fact]
    public void SettingsFilePathsResolveAgainstTheProject()
    {
        File.WriteAllText(ProjectSettings.SettingsFile(root),
            """{ "Analysis": { "SolutionPath": "App.sln" }, "Database": { "SqlFolder": "Database\\Latest" } }""");
        var analysis = new AnalysisOptions();
        var database = new DatabaseOptions();
        var project = ProjectSettings.Apply(root, analysis, database);
        Assert.Equal(Path.Combine(root, "App.sln"), analysis.SolutionPath);
        Assert.Equal(Path.Combine(root, "Database", "Latest"), database.SqlFolder);
        Assert.True(project.SqlConfigured);
        Assert.Equal(ProjectSettings.SettingsFile(root), project.SettingsFile);
        Assert.NotEqual("none", project.SettingsStamp);
    }

    [Fact]
    public void FolderWithoutProjectFilesIsNotIndexed()
    {
        var analysis = new AnalysisOptions();
        var project = ProjectSettings.Apply(root, analysis, new DatabaseOptions());
        Assert.Equal("", analysis.SolutionPath);
        Assert.True(project.SourceSkipped);
        Assert.Contains(root, ProjectSettings.SkippedSourceHint(project));
    }

    [Fact]
    public void WithoutProjectNothingChanges()
    {
        var analysis = new AnalysisOptions { SolutionPath = @"C:\dev\phase2\Phase2.sln" };
        var database = new DatabaseOptions { SqlFolder = @"C:\dev\phase2\CheckupDatabase\Latest" };
        Assert.Same(ProjectContext.None, ProjectSettings.Apply(null, analysis, database));
        Assert.Equal(@"C:\dev\phase2\Phase2.sln", analysis.SolutionPath);
        Assert.Equal(@"C:\dev\phase2\CheckupDatabase\Latest", database.SqlFolder);
    }

    [Fact]
    public void DatabaseStatusTellsHowToConfigureTheSqlFolder()
    {
        File.WriteAllText(Path.Combine(root, "App.csproj"), "");
        var database = new DatabaseOptions { CacheDirectory = Path.Combine(root, "cache") };
        var project = ProjectSettings.Apply(root, new AnalysisOptions(), database);
        using var db = new DatabaseAnalyzer(database);
        var withProject = new DatabaseTools(db, NullLogger<DatabaseTools>.Instance, new ServerOptions(), project).GetDatabaseStatus();
        Assert.Contains(withProject.Warnings, warning => warning.Contains(ProjectSettings.SettingsFile(root)));
        var shared = new DatabaseTools(db, NullLogger<DatabaseTools>.Instance, new ServerOptions()).GetDatabaseStatus();
        Assert.Empty(shared.Warnings);
    }
}
