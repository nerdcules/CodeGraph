using System.Runtime.CompilerServices;
using System.Xml.Linq;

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
            .Select(p => Path.GetFullPath(Path.Combine(root, p.Attribute("Path")!.Value))).ToList();
        var listed = projects.ToDictionary(p => p, References);

        var missing = projects.SelectMany(p => Reached(p, listed).Except(listed[p])
            .Select(m => $"{Path.GetFileNameWithoutExtension(p)} does not list {Path.GetFileNameWithoutExtension(m)}"));

        Assert.True(projects.Count > 5, "the solution lists too few projects for this check to mean anything");
        Assert.Empty(missing);
    }

    private static List<string> References(string project) => [.. XDocument.Load(project).Descendants("ProjectReference")
        .Select(r => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project)!, r.Attribute("Include")!.Value)))];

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
