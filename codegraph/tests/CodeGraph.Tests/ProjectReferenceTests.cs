using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using CodeGraph.Processes;

namespace CodeGraph.Tests;

/// <summary>
/// Every project lists all the projects it depends on, also those it reaches only through another one. NuGet adds a
/// missing one by a path that a symlink can spell differently, and then a Release build makes it in Debug as well (see
/// Directory.Build.targets). tests/install-through-symlink.sh shows that on Linux and macOS; this runs everywhere.
/// </summary>
public sealed class ProjectReferenceTests
{
    [Fact]
    public void Every_project_lists_the_projects_it_reaches_through_another()
    {
        var root = Root();
        var projects = XDocument.Load(Path.Combine(root, "CodeGraph.slnx")).Descendants("Project")
            .Select(p => FullPath(root, p.Attribute("Path")!.Value)).ToList();
        var listed = projects.ToDictionary(p => p, References);

        var outside = listed.Values.SelectMany(r => r).Except(projects).Select(Path.GetFileName);
        Assert.Empty(outside); // a project that the solution does not list

        var missing = projects.SelectMany(p => Reached(p, listed).Except(listed[p])
            .Select(m => $"{Path.GetFileNameWithoutExtension(p)} does not list {Path.GetFileNameWithoutExtension(m)}"));

        Assert.True(projects.Count > 5, "the solution lists too few projects for this check to mean anything");
        Assert.Empty(missing);
    }

    /// <summary>
    /// Roslyn's build host is content files. Without them a program that uses the package cannot open a solution, while
    /// every program in this repository still can: it gets them through the project reference.
    /// </summary>
    [Fact]
    public void The_workspaces_package_passes_the_build_host_on_to_the_programs_that_use_it()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codegraph-tests", Guid.NewGuid().ToString("n"))).FullName;
        try
        {
            // The configuration these tests were built in is the one whose output exists.
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            var project = Path.Combine(Root(), "src", "CodeGraph.Workspaces", "CodeGraph.Workspaces.csproj");
            var pack = CommandRunner.Run("dotnet", ["pack", project, "--no-build", "-c", configuration, "-o", folder, "--nologo"], TimeSpan.FromMinutes(2), Root());
            Assert.True(pack is { Succeeded: true }, pack?.Output ?? "dotnet pack did not finish");

            using var package = ZipFile.OpenRead(Assert.Single(Directory.GetFiles(folder, "*.nupkg")));
            using var nuspec = Assert.Single(package.Entries, e => e.Name.EndsWith(".nuspec", StringComparison.Ordinal)).Open();
            var roslyn = Assert.Single(XDocument.Load(nuspec).Descendants(), e => e.Attribute("id")?.Value == "Microsoft.CodeAnalysis.Workspaces.MSBuild");
            Assert.Equal("All", roslyn.Attribute("include")?.Value);
            Assert.Null(roslyn.Attribute("exclude"));
        }
        finally
        {
            TempDb.TryDelete(folder);
        }
    }

    private static List<string> References(string project) => [.. XDocument.Load(project).Descendants("ProjectReference")
        .Select(r => FullPath(Path.GetDirectoryName(project)!, r.Attribute("Include")!.Value))];

    /// <summary>MSBuild takes both slashes everywhere; .NET takes the backslash only on Windows.</summary>
    private static string FullPath(string folder, string relative) => Path.GetFullPath(Path.Combine(folder, relative.Replace('\\', '/')));

    private static HashSet<string> Reached(string project, Dictionary<string, List<string>> listed)
    {
        var reached = new HashSet<string>();
        var next = new Stack<string>(listed[project]);
        while (next.TryPop(out var one))
        {
            if (reached.Add(one))
            {
                listed[one].ForEach(next.Push);
            }
        }

        return reached;
    }

    private static string Root([CallerFilePath] string thisFile = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));
}
