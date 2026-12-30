using System.ComponentModel;
using System.Diagnostics;

namespace CodeGraph.Processes;

/// <summary>What a command printed and how it ended. After a timeout there is no output, and <see cref="Exit"/> is -1.</summary>
public sealed record CommandResult(int Exit, string Output, string Error, bool TimedOut)
{
    public bool Succeeded => Exit == 0 && !TimedOut;
}

/// <summary>
/// Runs a short command and collects its output, always within a time limit. Both streams are drained while the
/// command runs: reading one to its end first lets a child that fills the other's pipe block for good, and lets a
/// silent child outlast any limit that is checked after the read.
/// </summary>
public static class CommandRunner
{
    /// <summary>Runs the command, or returns null when it cannot start (not installed). A command over the limit is killed with its children.</summary>
    public static CommandResult? Run(string file, IEnumerable<string> arguments, TimeSpan timeout, string? workingDirectory = null)
    {
        try
        {
            // Redirect stdin too: inside the MCP server, stdin is the JSON-RPC pipe, and a child that inherits it
            // stalls the server's reads until the client hangs up.
            using var process = Process.Start(new ProcessStartInfo(file, arguments)
            {
                WorkingDirectory = workingDirectory ?? "",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            });
            if (process is null)
            {
                return null;
            }

            var clock = Stopwatch.StartNew();
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();

            // The streams end when the last holder closes them, which can be a grandchild that outlives the command,
            // so the limit covers them as well.
            if (!process.WaitForExit(timeout) || !Task.WaitAll([output, error], Remaining(timeout, clock)))
            {
                Kill(process);
                return new CommandResult(-1, "", "", TimedOut: true);
            }

            return new CommandResult(process.ExitCode, output.Result, error.Result, TimedOut: false);
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>What is left of the limit, with a moment to read what an already finished command left in its pipes.</summary>
    private static TimeSpan Remaining(TimeSpan timeout, Stopwatch clock)
    {
        var left = timeout - clock.Elapsed;
        var least = TimeSpan.FromSeconds(1);
        return left > least ? left : least;
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or AggregateException)
        {
            // It ended by itself in the meantime, or cannot be ended; the caller gets the timeout either way.
        }
    }
}
