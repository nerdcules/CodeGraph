using System.Diagnostics;
using CodeGraph.Indexer;
using CodeGraph.Processes;

namespace CodeGraph.Tests;

/// <summary>The one way to run a short command: its limit holds, and neither output stream can block it.</summary>
public sealed class CommandRunnerTests : IDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(60);
    private readonly string _root = Directory.CreateTempSubdirectory("codegraph-command-").FullName;

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal); // git's objects are read-only, which stops a delete on Windows
        }

        Directory.Delete(_root, recursive: true);
    }

    private static CommandResult? Shell(string windows, string unix, TimeSpan timeout) => OperatingSystem.IsWindows()
        ? CommandRunner.Run("cmd.exe", ["/d", "/c", windows], timeout)
        : CommandRunner.Run("/bin/sh", ["-c", unix], timeout);

    [Fact]
    public void A_silent_command_is_stopped_at_the_limit()
    {
        var clock = Stopwatch.StartNew();
        var result = Shell("ping -n 60 127.0.0.1 >nul", "sleep 60", TimeSpan.FromSeconds(1));

        Assert.NotNull(result);
        Assert.True(result.TimedOut);
        Assert.False(result.Succeeded);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"took {clock.Elapsed}");
    }

    [Fact]
    public void Errors_that_overfill_the_pipe_do_not_block_the_command()
    {
        var result = Shell(
            "for /L %i in (1,1,5000) do @echo warning: could not open a directory 1>&2",
            "i=0; while [ $i -lt 5000 ]; do echo 'warning: could not open a directory' >&2; i=$((i+1)); done",
            Generous);

        Assert.NotNull(result);
        Assert.True(result.Succeeded);
        Assert.Equal(5000, result.Error.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal("", result.Output);
    }

    [Fact]
    public void The_exit_code_and_both_streams_come_back()
    {
        var result = Shell("echo out& echo err>&2& exit 3", "echo out; echo err >&2; exit 3", Generous);

        Assert.NotNull(result);
        Assert.Equal((3, "out", "err", false), (result.Exit, result.Output.Trim(), result.Error.Trim(), result.TimedOut));
        Assert.False(result.Succeeded);
    }

    [Fact]
    public void A_command_that_is_not_installed_is_null() =>
        Assert.Null(CommandRunner.Run("codegraph-no-such-command", [], Generous));

    [Fact]
    public void The_tree_state_changes_with_a_file_and_leaves_out_the_graph_folder()
    {
        if (CommandRunner.Run("git", ["init", "-q"], Generous, _root) is not { Succeeded: true })
        {
            return; // no git on this machine
        }

        var file = Path.Combine(_root, "a.txt");
        File.WriteAllText(file, "one");
        var before = CompareCommand.TreeState(_root);
        Assert.Contains("a.txt", before);

        Directory.CreateDirectory(Path.Combine(_root, ".codegraph"));
        File.WriteAllText(Path.Combine(_root, ".codegraph", "graph.db"), "x");
        Assert.Equal(before, CompareCommand.TreeState(_root));

        File.WriteAllText(file, "two");
        Assert.NotEqual(before, CompareCommand.TreeState(_root));
    }

    [Fact]
    public void A_tree_state_that_timed_out_is_reported_and_never_passes_for_unchanged()
    {
        const string timedOut = CompareCommand.TreeStateTimedOut;
        var problems = CompareCommand.Problems("without", "0", ClaudeLog.Parse([]), timedOut, timedOut, model: null);

        Assert.Contains(problems, p => p.Contains("git status timed out", StringComparison.Ordinal));
        Assert.DoesNotContain("the working tree changed during the run", problems);
    }
}
