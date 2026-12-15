using Flyt.Core;

namespace Flyt.Terminal;

public sealed class WindowsTerminalLauncher(ICommandExecutor executor)
{
    private readonly ICommandExecutor _executor = executor ?? throw new ArgumentNullException(nameof(executor));

    public async Task LaunchDeskAsync(
        string sessionName,
        string workspacePath,
        bool allowSmallTerminal,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "Opening a Desk in a new window currently requires Windows Terminal on Windows.");
        }

        var result = await _executor.RunAsync(
            BuildInvocation(sessionName, workspacePath, allowSmallTerminal),
            cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            var detail = string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardOutput.Trim()
                : result.StandardError.Trim();
            throw new InvalidOperationException(
                $"Windows Terminal could not open Desk '{sessionName}' (exit {result.ExitCode}): {detail}");
        }
    }

    public static CommandInvocation BuildInvocation(
        string sessionName,
        string workspacePath,
        bool allowSmallTerminal = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        var normalizedName = PsmuxLayoutPlanner.NormalizeSessionName(sessionName);
        var arguments = new List<string>
        {
            "-w", "new",
            "new-tab",
            "--title", $"Flyt · {normalizedName}",
            "-d", Path.GetFullPath(workspacePath),
            "flyt", "desk", "open", "--name", normalizedName,
        };
        if (allowSmallTerminal)
        {
            arguments.Add("--allow-small-terminal");
        }

        return new CommandInvocation("wt.exe", arguments);
    }
}
