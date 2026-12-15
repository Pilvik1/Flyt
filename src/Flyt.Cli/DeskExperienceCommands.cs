using System.Globalization;
using Flyt.Core;
using Flyt.Persistence;
using Flyt.Providers;
using Flyt.Terminal;
using Spectre.Console;

namespace Flyt.Cli;

internal static partial class Program
{
    private static async Task<int> OpenDeskAsync(
        PsmuxClient psmux,
        FlytStateStore store,
        ProviderRegistry providers,
        string[] args,
        CancellationToken cancellationToken)
    {
        var name = GetOption(args, "--name");
        var suppliedTemplate = false;
        if (name is null && GetOption(args, "--template") is { } templateReference)
        {
            var path = Path.GetFullPath(GetOption(args, "--path") ?? Environment.CurrentDirectory);
            var (template, _) = await DeskTemplateLoader.LoadAsync(templateReference, path, cancellationToken)
                .ConfigureAwait(false);
            name = PsmuxLayoutPlanner.NormalizeSessionName(template.Name);
            suppliedTemplate = true;
        }

        if (name is null)
        {
            var requestedPath = Path.GetFullPath(GetOption(args, "--path") ?? Environment.CurrentDirectory);
            if (GetOption(args, "--sessions") is not null)
            {
                throw new ArgumentException(
                    "Creating a Desk from --sessions now requires 'flyt desk new'.");
            }

            var desks = await store.ListDesksAsync(cancellationToken).ConfigureAwait(false);
            var matches = desks.Where(value => string.Equals(
                    Path.GetFullPath(value.WorkspacePath),
                    requestedPath,
                    OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal)).ToArray();
            if (matches.Length == 0)
            {
                throw new KeyNotFoundException(
                    $"No Desk is registered for '{requestedPath}'. Create one with 'flyt desk new --path . --name NAME'.");
            }

            if (matches.Length == 1)
            {
                name = matches[0].SessionName;
            }
            else if (Console.IsInputRedirected)
            {
                throw new InvalidOperationException(
                    $"Multiple Desks match '{requestedPath}': {string.Join(", ", matches.Select(value => value.SessionName))}. "
                    + "Specify --name.");
            }
            else
            {
                name = AnsiConsole.Prompt(
                    new SelectionPrompt<string>()
                        .Title("Open which Desk?")
                        .PageSize(12)
                        .AddChoices(matches.Select(value => value.SessionName)));
            }
        }
        else
        {
            name = PsmuxLayoutPlanner.NormalizeSessionName(name);
        }

        var desk = await store.GetDeskAsync(name, cancellationToken).ConfigureAwait(false);
        if (desk is null)
        {
            throw new KeyNotFoundException(
                $"Desk '{name}' is not registered. Create it with 'flyt desk new --name {name} --path .'.");
        }

        if (suppliedTemplate)
        {
            throw new InvalidOperationException(
                $"Desk '{name}' is already registered. Opening a template never replaces persisted panes. "
                + $"Use 'flyt desk configure --name {name} --replace' to replace it explicitly.");
        }

        var snapshot = await DeskRuntime.ReconcileAsync(
            psmux, store, applyStyles: true, captureFailures: true, cancellationToken).ConfigureAwait(false);
        desk = snapshot.Desks.Single(value => string.Equals(
            value.SessionName, name, StringComparison.OrdinalIgnoreCase));
        if (desk.Status is DeskStatus.Missing or DeskStatus.Stopped)
        {
            var reopened = await ReopenDeskAsync(
                psmux,
                store,
                providers,
                ["--name", name],
                cancellationToken).ConfigureAwait(false);
            if (reopened != 0)
            {
                return reopened;
            }
        }

        desk = await store.GetDeskAsync(name, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Desk '{name}' disappeared before attach.");
        await EnsureInteractiveCompatibilityAsync(
            psmux,
            desk.Panes.Count,
            HasFlag(args, "--allow-small-terminal") || HasFlag(args, "--no-attach"),
            cancellationToken).ConfigureAwait(false);
        await psmux.ConfigureDeskPresentationAsync(name, cancellationToken).ConfigureAwait(false);
        await psmux.ConfigureRoleBorderFormatAsync(
            name,
            desk.Panes.Select(value => new DeskPaneHandle(
                value.PaneId,
                SessionFromPane(value, providers))).ToArray(),
            cancellationToken).ConfigureAwait(false);
        await psmux.ConfigureDeskControlsAsync(name, cancellationToken).ConfigureAwait(false);
        await psmux.ApplyLayoutAsync(name, desk.Panes.Count, cancellationToken).ConfigureAwait(false);
        if (desk.FocusedPaneName is not null
            && desk.Panes.SingleOrDefault(value => string.Equals(
                value.Name, desk.FocusedPaneName, StringComparison.OrdinalIgnoreCase)) is { } focused)
        {
            await psmux.FocusAsync(name, focused.PaneId, cancellationToken).ConfigureAwait(false);
        }

        var workspaceLabel = await GetWorkspaceLabelAsync(desk, cancellationToken).ConfigureAwait(false);
        if (HasFlag(args, "--no-attach"))
        {
            var readySnapshot = await DeskRuntime.ReconcileAsync(
                psmux, store, applyStyles: true, captureFailures: true, cancellationToken).ConfigureAwait(false);
            var dispatch = await DeskQueueDispatcher.DispatchAsync(
                psmux, store, readySnapshot, name, cancellationToken).ConfigureAwait(false);
            await UpdateIntegratedChromeAsync(
                psmux, readySnapshot, dispatch, name, workspaceLabel, cancellationToken).ConfigureAwait(false);
            AnsiConsole.MarkupLine($"[green]Desk cockpit ready:[/] {Markup.Escape(name)}");
            return 0;
        }

        var openInWindow = HasFlag(args, "--window");
        if (!openInWindow && PsmuxClient.IsAttachedClient())
        {
            if (Console.IsInputRedirected)
            {
                throw new InvalidOperationException(
                    "Flyt is already attached to psmux. Use 'flyt desk switch --name NAME' or 'flyt desk open --name NAME --window'.");
            }

            var attachedAction = AnsiConsole.Prompt(
                new SelectionPrompt<string>()
                    .Title("Flyt is already attached. How should this Desk open?")
                    .AddChoices("Switch here", "Open in new window", "Cancel"));
            if (attachedAction == "Cancel")
            {
                return 2;
            }

            openInWindow = attachedAction == "Open in new window";
            if (!openInWindow)
            {
                await psmux.SwitchClientAsync(name, cancellationToken).ConfigureAwait(false);
                await store.MarkDeskOpenedAsync(name, cancellationToken).ConfigureAwait(false);
                return 0;
            }
        }

        if (openInWindow)
        {
            var launcher = new WindowsTerminalLauncher(CommandExecutor);
            await launcher.LaunchDeskAsync(
                name,
                desk.WorkspacePath,
                HasFlag(args, "--allow-small-terminal"),
                cancellationToken).ConfigureAwait(false);
            await store.MarkDeskOpenedAsync(name, cancellationToken).ConfigureAwait(false);
            AnsiConsole.MarkupLine($"[green]Desk opened in a new window:[/] {Markup.Escape(name)}");
            return 0;
        }

        using var monitorCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var monitor = MonitorOpenDeskAsync(
            psmux,
            store,
            name,
            workspaceLabel,
            monitorCancellation.Token);
        try
        {
            await store.MarkDeskOpenedAsync(name, cancellationToken).ConfigureAwait(false);
            return await psmux.AttachAsync(name, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await monitorCancellation.CancelAsync().ConfigureAwait(false);
            try
            {
                await monitor.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when the attached psmux client detaches.
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                await DeskRuntime.ReconcileAsync(
                    psmux, store, applyStyles: true, captureFailures: true, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private static async Task MonitorOpenDeskAsync(
        PsmuxClient psmux,
        FlytStateStore store,
        string deskName,
        string workspaceLabel,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var snapshot = await DeskRuntime.ReconcileAsync(
                    psmux, store, applyStyles: true, captureFailures: true, cancellationToken)
                    .ConfigureAwait(false);
                var dispatch = await DeskQueueDispatcher.DispatchAsync(
                    psmux, store, snapshot, deskName, cancellationToken).ConfigureAwait(false);
                await UpdateIntegratedChromeAsync(
                    psmux, snapshot, dispatch, deskName, workspaceLabel, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                var desk = await store.GetDeskAsync(deskName, CancellationToken.None).ConfigureAwait(false);
                if (desk is not null)
                {
                    await store.AddDeskEventAsync(
                        desk.Id,
                        "cockpit.monitor.failed",
                        paneName: null,
                        exception.Message,
                        cancellationToken: CancellationToken.None).ConfigureAwait(false);
                }
            }

            await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task UpdateIntegratedChromeAsync(
        PsmuxClient psmux,
        DeskRuntimeSnapshot snapshot,
        DeskDispatchResult dispatch,
        string deskName,
        string workspaceLabel,
        CancellationToken cancellationToken)
    {
        var desk = snapshot.Desks.SingleOrDefault(value => string.Equals(
            value.SessionName, deskName, StringComparison.OrdinalIgnoreCase));
        if (desk is null || desk.Status != DeskStatus.Running)
        {
            return;
        }

        var working = desk.Panes.Count(value => value.Status is DeskPaneStatus.Working or DeskPaneStatus.Running);
        var waiting = desk.Panes.Count(value => value.Status == DeskPaneStatus.NeedsInput);
        var memoryBytes = desk.Panes
            .Select(value => snapshot.Resources.GetValueOrDefault(
                DeskRuntime.ResourceKey(desk.SessionName, value.Name))?.WorkingSetBytes)
            .Where(value => value.HasValue)
            .Sum(value => value!.Value);
        var memory = memoryBytes == 0 ? "RAM -" : $"RAM {memoryBytes / 1024d / 1024d / 1024d:N1} GB";
        var summary = $"{desk.Panes.Count} agents · {working} working · {waiting} waiting · queue {dispatch.Remaining} · {memory}";
        var activePane = desk.Panes.SingleOrDefault(value => string.Equals(
            value.Name, desk.FocusedPaneName, StringComparison.OrdinalIgnoreCase));
        var activeRoleColor = activePane?.Color ?? "white";
        await psmux.UpdateDeskChromeAsync(
            desk.SessionName,
            workspaceLabel,
            summary,
            activeRoleColor,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> GetWorkspaceLabelAsync(Desk desk, CancellationToken cancellationToken)
    {
        var repository = new DirectoryInfo(desk.WorkspacePath).Name;
        var branch = await ProbeCommandAsync(
            "git", ["-C", desk.WorkspacePath, "branch", "--show-current"], cancellationToken).ConfigureAwait(false);
        var branchName = branch.IsSuccess ? branch.StandardOutput.Trim() : string.Empty;
        return string.IsNullOrWhiteSpace(branchName) ? repository : $"{repository}/{branchName}";
    }

    private static async Task<int> RunDeskActionAsync(
        PsmuxClient psmux,
        FlytStateStore store,
        ProviderRegistry providers,
        string[] args,
        CancellationToken cancellationToken)
    {
        var action = RequireOption(args, "--action").ToLowerInvariant();
        var snapshot = await DeskRuntime.ReconcileAsync(
            psmux, store, applyStyles: true, captureFailures: true, cancellationToken).ConfigureAwait(false);
        var paneId = GetOption(args, "--pane-id") ?? Environment.GetEnvironmentVariable("TMUX_PANE");
        var requestedName = GetOption(args, "--name") ?? Environment.GetEnvironmentVariable("PSMUX_SESSION");
        var name = ResolveDeskNameFromContext(snapshot.Desks, requestedName, paneId);
        var desk = snapshot.Desks.SingleOrDefault(value => string.Equals(
            value.SessionName, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"Desk '{name}' is not registered.");
        if (paneId is null)
        {
            paneId = (await psmux.ListPanesAsync(name, cancellationToken).ConfigureAwait(false))
                .SingleOrDefault(value => value.IsActive)?.PaneId;
        }
        var pane = paneId is null
            ? null
            : desk.Panes.SingleOrDefault(value => string.Equals(value.PaneId, paneId, StringComparison.Ordinal));

        switch (action)
        {
            case "menu":
                var selected = AnsiConsole.Prompt(
                    new SelectionPrompt<string>()
                        .Title("[bold aqua]Flyt Desk[/] action")
                        .PageSize(12)
                        .AddChoices(
                            "Overview",
                            "Jump to pane",
                            "Add pane",
                            "Close pane",
                            "Recent logs",
                            "Send text",
                            "Queue work",
                            "Restart pane",
                            "Create handoff",
                            "Queue status",
                            "Failure receipts",
                            "Session history",
                            "Keyboard help"));
                var nextAction = selected switch
                {
                    "Overview" => "overview",
                    "Jump to pane" => "jump",
                    "Add pane" => "add-pane",
                    "Close pane" => "remove-pane",
                    "Recent logs" => "logs",
                    "Send text" => "send",
                    "Queue work" => "queue",
                    "Restart pane" => "restart",
                    "Create handoff" => "handoff",
                    "Queue status" => "queue-view",
                    "Failure receipts" => "failures",
                    "Session history" => "history",
                    "Keyboard help" => "help",
                    _ => throw new InvalidOperationException($"Unknown action menu choice '{selected}'."),
                };
                var nextArguments = new List<string>
                {
                    "--name", name,
                    "--action", nextAction,
                };
                if (paneId is not null)
                {
                    nextArguments.AddRange(["--pane-id", paneId]);
                }

                return await RunDeskActionAsync(
                    psmux, store, providers, nextArguments.ToArray(), cancellationToken).ConfigureAwait(false);

            case "add-pane":
                return await AddDeskPaneAsync(
                    psmux, store, providers, ["--name", name], cancellationToken).ConfigureAwait(false);

            case "focus-next":
                return await FocusDeskPaneAsync(
                    psmux, store, ["--name", name, "--next"], cancellationToken).ConfigureAwait(false);

            case "remove-pane":
                pane = RequireActionPane(pane, paneId);
                return await RemoveDeskPaneAsync(
                    psmux,
                    store,
                    providers,
                    ["--name", name, "--pane", pane.Name],
                    cancellationToken).ConfigureAwait(false);

            case "overview":
                var dispatch = await DeskQueueDispatcher.DispatchAsync(
                    psmux, store, snapshot, name, cancellationToken).ConfigureAwait(false);
                AnsiConsole.Write(BuildDeskDashboard(snapshot, ["--name", name], dispatch));
                PrintDeskWarnings(snapshot);
                return 0;

            case "help":
                PrintDeskShortcutHelp();
                return 0;

            case "queue-view":
                return await RunDeskQueueAsync(
                    psmux, store, ["list", "--name", name, "--limit", "100"], cancellationToken)
                    .ConfigureAwait(false);

            case "failures":
                return await ShowFailureReceiptsAsync(
                    store, ["--name", name], cancellationToken).ConfigureAwait(false);

            case "history":
                var historySearch = GetOption(args, "--search");
                if (historySearch is null && !HasFlag(args, "--all"))
                {
                    historySearch = AnsiConsole.Prompt(
                        new TextPrompt<string>("History search (blank for recent):").AllowEmpty());
                }

                var historyArguments = new List<string> { "--name", name, "--limit", "100" };
                if (!string.IsNullOrWhiteSpace(historySearch))
                {
                    historyArguments.AddRange(["--search", historySearch]);
                }

                return await ShowDeskHistoryAsync(
                    store, historyArguments.ToArray(), cancellationToken).ConfigureAwait(false);

            case "jump":
                var jumpSearch = GetOption(args, "--search");
                if (jumpSearch is null && !HasFlag(args, "--all"))
                {
                    jumpSearch = AnsiConsole.Prompt(
                        new TextPrompt<string>("Filter by pane, role, task, tag, or state (blank for all):").AllowEmpty());
                }

                var jumpCandidates = desk.Panes.Where(value => string.IsNullOrWhiteSpace(jumpSearch)
                    || new[]
                    {
                        value.Name,
                        value.Role,
                        value.Task,
                        value.Status.ToString(),
                        string.Join(',', value.Tags),
                    }.Any(field => field.Contains(jumpSearch, StringComparison.OrdinalIgnoreCase))).ToArray();
                if (jumpCandidates.Length == 0)
                {
                    throw new InvalidOperationException($"No panes match '{jumpSearch}'.");
                }

                var jumpTarget = AnsiConsole.Prompt(
                    new SelectionPrompt<string>()
                        .Title("Jump to pane:")
                        .AddChoices(jumpCandidates.Select(value =>
                            $"{value.Name} · {StateLabel(value.Status)} · {value.Task}")));
                var targetName = jumpTarget.Split('·', 2, StringSplitOptions.TrimEntries)[0];
                var targetPane = desk.Panes.Single(value => string.Equals(
                    value.Name, targetName, StringComparison.OrdinalIgnoreCase));
                await psmux.FocusAsync(desk.SessionName, targetPane.PaneId, cancellationToken)
                    .ConfigureAwait(false);
                return 0;

            case "logs":
                pane = RequireActionPane(pane, paneId);
                var output = await psmux.CapturePaneAsync(
                    desk.SessionName,
                    pane.PaneId,
                    ParseBoundedIntOption(args, "--lines", 160, 1, 10000),
                    cancellationToken).ConfigureAwait(false);
                AnsiConsole.Write(new Panel(Markup.Escape(output)).Header($"[bold]{Markup.Escape(pane.Name)} logs[/]"));
                return 0;

            case "restart":
                pane = RequireActionPane(pane, paneId);
                if (!HasFlag(args, "--yes")
                    && !AnsiConsole.Confirm($"Restart [yellow]{Markup.Escape(pane.Name)}[/]?", defaultValue: false))
                {
                    return 2;
                }

                await psmux.RestartPaneAsync(
                    desk.SessionName,
                    pane.PaneId,
                    SessionFromPane(pane, providers),
                    cancellationToken)
                    .ConfigureAwait(false);
                await store.AddDeskEventAsync(
                    desk.Id, "pane.restarted", pane.Name, "Restarted from cockpit action.",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return 0;

            case "send":
                pane = RequireActionPane(pane, paneId);
                var text = GetOption(args, "--text") ?? AnsiConsole.Ask<string>(
                    $"Text for [aqua]{Markup.Escape(pane.Name)}[/]:");
                AnsiConsole.Write(new Panel(Markup.Escape(text)).Header("[bold]Send preview[/]"));
                if (!HasFlag(args, "--yes") && !AnsiConsole.Confirm("Send and submit?", defaultValue: true))
                {
                    return 2;
                }

                await psmux.SendTextAsync(
                    desk.SessionName,
                    pane.PaneId,
                    text,
                    submit: true,
                    cancellationToken)
                    .ConfigureAwait(false);
                await store.AddDeskEventAsync(
                    desk.Id, "pane.sent", pane.Name, $"Cockpit sent {text.Length} characters.",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return 0;

            case "queue":
                pane = RequireActionPane(pane, paneId);
                var payload = GetOption(args, "--text") ?? AnsiConsole.Ask<string>(
                    $"Queue work for [aqua]{Markup.Escape(pane.Name)}[/]:");
                var expensive = HasFlag(args, "--expensive")
                    || (!HasFlag(args, "--normal") && AnsiConsole.Confirm("Treat as expensive work?", defaultValue: false));
                var item = await store.EnqueueWorkItemAsync(
                    desk.SessionName, pane.Name, payload, expensive, cancellationToken).ConfigureAwait(false);
                AnsiConsole.MarkupLine($"[green]Queued:[/] {item.Id.ToString("N", CultureInfo.InvariantCulture)[..8]}");
                return 0;

            case "handoff":
                pane = RequireActionPane(pane, paneId);
                var candidates = desk.Panes.Where(value => !string.Equals(
                    value.Name, pane.Name, StringComparison.OrdinalIgnoreCase)).Select(value => value.Name).ToArray();
                if (candidates.Length == 0)
                {
                    throw new InvalidOperationException("A handoff requires at least two panes.");
                }

                var target = GetOption(args, "--to") ?? AnsiConsole.Prompt(
                    new SelectionPrompt<string>().Title("Handoff target:").AddChoices(candidates));
                var goal = GetOption(args, "--goal") ?? AnsiConsole.Ask<string>("Goal:");
                var requestedAction = GetOption(args, "--requested-action")
                    ?? AnsiConsole.Ask<string>("Requested action:");
                return await CreateDeskHandoffAsync(
                    psmux,
                    store,
                    [
                        "--name", desk.SessionName,
                        "--from", pane.Name,
                        "--to", target,
                        "--goal", goal,
                        "--action", requestedAction,
                        "--send",
                    ],
                    cancellationToken).ConfigureAwait(false);

            default:
                throw new ArgumentException($"Unknown Desk action '{action}'.");
        }
    }

    private static void PrintDeskShortcutHelp()
    {
        var table = new Table()
            .Border(TableBorder.Rounded)
            .Title("[bold aqua]Flyt Desk controls[/]")
            .AddColumn("Keys")
            .AddColumn("Action");
        table.AddRow("Alt+1 … Alt+0", "Jump to panes 1-10");
        table.AddRow("F1", "Open this shortcut sheet without the prefix");
        table.AddRow("Ctrl+b, A", "Focus the next pane needing attention");
        table.AddRow("Ctrl+b, n", "Add a pane to this Desk");
        table.AddRow("Ctrl+b, x", "Close the active pane after confirmation");
        table.AddRow("Ctrl+b, O", "Open the action menu");
        table.AddRow("Ctrl+b, S", "Send text");
        table.AddRow("Ctrl+b, R", "Restart or resume the active pane");
        table.AddRow("Ctrl+b, H", "Create a handoff");
        table.AddRow("Ctrl+b, Q", "Queue work");
        table.AddRow("Ctrl+b, L", "Show recent output");
        table.AddRow("Ctrl+b, Z", "Zoom or restore the active pane");
        table.AddRow("Ctrl+b, d", "Detach without stopping the Desk");
        table.Caption("[grey]Prefix keys are sequential: press Ctrl+b, release, then press the action key.[/]");
        AnsiConsole.Write(table);
    }

    private static DeskPane RequireActionPane(DeskPane? pane, string? paneId) => pane
        ?? throw new KeyNotFoundException($"Pane '{paneId ?? "(unknown)"}' is not registered in this Desk.");

    internal static string ResolveDeskNameFromContext(
        IReadOnlyList<Desk> desks,
        string? requestedName,
        string? paneId)
    {
        ArgumentNullException.ThrowIfNull(desks);
        if (!string.IsNullOrWhiteSpace(requestedName))
        {
            return PsmuxLayoutPlanner.NormalizeSessionName(requestedName);
        }

        if (string.IsNullOrWhiteSpace(paneId))
        {
            throw new ArgumentException(
                "Missing Desk context. Provide --name NAME, or run this action from inside a Flyt Desk pane.");
        }

        var matches = desks.Where(desk => desk.Panes.Any(pane => string.Equals(
            pane.PaneId,
            paneId,
            StringComparison.Ordinal))).ToArray();
        return matches.Length switch
        {
            1 => matches[0].SessionName,
            0 => throw new KeyNotFoundException(
                $"Pane '{paneId}' is not registered in a Flyt Desk. Reopen the Desk to refresh its controls."),
            _ => throw new InvalidOperationException(
                $"Pane '{paneId}' belongs to multiple registered Desks. Specify --name NAME explicitly."),
        };
    }
}
