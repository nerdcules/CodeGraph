using System.Runtime.InteropServices;
using CodeGraph.Processes;
using Microsoft.Build.Locator;

namespace CodeGraph.Workspaces;

/// <summary>
/// Finds the MSBuild that loads the solution. MSBuildLocator only offers SDKs this process's runtime can load, so a
/// machine with only a newer SDK (the .NET 11 SDK under an indexer running on .NET 10) has none; without this,
/// <see cref="MSBuildLocator.RegisterDefaults"/> throws and the process dies with an unhandled exception.
/// </summary>
public static class MsBuildSetup
{
    /// <summary>
    /// Registers MSBuild and returns null, or returns what to tell the user of <paramref name="tool"/> when no usable SDK
    /// is installed.
    /// </summary>
    public static string? Register(string tool)
    {
        if (MSBuildLocator.QueryVisualStudioInstances().Any())
        {
            MSBuildLocator.RegisterDefaults();
            return null;
        }

        return Explain(tool, Environment.Version.Major, InstalledSdks(), SelfContained());
    }

    internal static string Explain(string tool, int runtimeMajor, IReadOnlyList<string> sdks, bool selfContained)
    {
        var found = sdks.Count == 0
            ? "no .NET SDK was found (dotnet --list-sdks lists none)"
            : $"the SDKs installed are {string.Join(", ", sdks)}";
        var message =
            $"{tool} cannot load the solution: it runs on .NET {runtimeMajor} and needs a .NET SDK no newer " +
            $"than {runtimeMajor}, and {found}. Install the .NET {runtimeMajor} SDK: " +
            $"https://dotnet.microsoft.com/download/dotnet/{runtimeMajor}.0";
        // A framework-dependent build can roll forward onto a newer runtime and use that runtime's SDK; a
        // self-contained one (the release archives) carries its own runtime and cannot.
        return selfContained || sdks.Count == 0
            ? message
            : message + ". Or set DOTNET_ROLL_FORWARD=LatestMajor, so it runs on the newest .NET installed and uses its SDK.";
    }

    /// <summary>The versions <c>dotnet --list-sdks</c> prints, or none when dotnet cannot be run.</summary>
    private static IReadOnlyList<string> InstalledSdks() =>
        (CommandRunner.Run("dotnet", ["--list-sdks"], TimeSpan.FromSeconds(10))?.Output ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', 2)[0])
            .ToList();

    /// <summary>True when the runtime ships inside the app's own folder, as in the self-contained release archives.</summary>
    private static bool SelfContained() =>
        Path.GetFullPath(RuntimeEnvironment.GetRuntimeDirectory())
            .StartsWith(Path.GetFullPath(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase);
}
