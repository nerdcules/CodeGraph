using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

namespace CodeGraph.Workspaces;

/// <summary>Opens a solution or project with Roslyn. Call <see cref="MsBuildSetup.Register"/> first, before the JIT meets this type.</summary>
public static class SolutionLoader
{
    /// <summary>
    /// Loads a solution or project through MSBuild. This is the fixed cost of every run (seconds to tens of
    /// seconds); a long-running caller pays it once, keeps the workspace and applies later edits in memory.
    /// </summary>
    public static async Task<MSBuildWorkspace> OpenAsync(string solutionOrProjectPath, Action<string> log, CancellationToken cancellationToken)
    {
        var workspace = MSBuildWorkspace.Create();
        workspace.RegisterWorkspaceFailedHandler(e =>
        {
            if (e.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
            {
                log($"workspace: {e.Diagnostic.Message}");
            }
        });

        var extension = Path.GetExtension(solutionOrProjectPath);
        if (extension is ".sln" or ".slnx")
        {
            await workspace.OpenSolutionAsync(solutionOrProjectPath, cancellationToken: cancellationToken);
        }
        else
        {
            await workspace.OpenProjectAsync(solutionOrProjectPath, cancellationToken: cancellationToken);
        }

        return workspace;
    }
}
