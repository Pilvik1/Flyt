using System.Text.Json;
using Flyt.Core;
using Flyt.Persistence;
using Flyt.Providers;
using Flyt.Terminal;
using Spectre.Console;

namespace Flyt.Cli;

internal static partial class Program
{
    private static async Task<int> ListDesksAsync(
        FlytStateStore store,
        string[] args,
        CancellationToken cancellationToken)
    {
        var desks = await store.ListDesksAsync(cancellationToken).ConfigureAwait(false);
        if (HasFlag(args, "--json"))
        {
            AnsiConsole.WriteLine(JsonSerializer.Serialize(new
            {
                registered = desks.Select(desk => new
                {
                    sessionName = desk.SessionName,
                    workspacePath = desk.WorkspacePath,
                    status = desk.Status,
                    paneCount = desk.Panes.Count,
                    lastOpenedAt = desk.LastOpenedAt,
                    lastReconciledAt = desk.LastReconciledAt,
                    panes = desk.Panes.Select(pane => new { name = pane.Name }),
                }),
            }, JsonOptions));
            return 0;
        }

        if (desks.Count == 0)
        {
            AnsiConsole.MarkupLine("[grey]No Desks are registered. Create one with 'flyt desk new --name NAME --path .'.[/]");
            return 0;
        }

        var table = new Table()
            .Border(TableBorder.Rounded)
            .Title("[bold aqua]Flyt Desks[/]")
            .AddColumn("Name")
            .AddColumn("State")
            .AddColumn("Panes")
            .AddColumn("Last opened")
            .AddColumn("Workspace");
        foreach (var desk in desks)
        {
            table.AddRow(
                Markup.Escape(desk.SessionName),
                Markup.Escape(desk.Status.ToString()),
                desk.Panes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Markup.Escape(desk.LastOpenedAt?.ToLocalTime().ToString(
                    "g", System.Globalization.CultureInfo.CurrentCulture) ?? "never"),
                Markup.Escape(desk.WorkspacePath));
        }

        AnsiConsole.Write(table);
        return 0;
    }

    private static async Task<int> NewDeskAsync(
        PsmuxClient psmux,
        FlytStateStore store,
        ProviderRegistry providers,
        string[] args,
        CancellationToken cancellationToken)
    {
        var name = GetOption(args, "--name");
        if (name is null && GetOption(args, "--template") is { } templateReference)
        {
            var path = Path.GetFullPath(GetOption(args, "--path") ?? Environment.CurrentDirectory);
            var (template, _) = await DeskTemplateLoader.LoadAsync(
                templateReference, path, cancellationToken).ConfigureAwait(false);
            name = template.Name;
        }

        if (name is null)
        {
            if (Console.IsInputRedirected)
            {
                throw new ArgumentException("Provide --name when creating a Desk non-interactively.");
            }

            name = AnsiConsole.Ask<string>("Desk name?");
        }

        var normalizedName = PsmuxLayoutPlanner.NormalizeSessionName(name);
        if (await store.GetDeskAsync(normalizedName, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw new InvalidOperationException(
                $"Desk '{normalizedName}' already exists. Use 'flyt desk open --name {normalizedName}'.");
        }

        var startArguments = args.ToList();
        if (GetOption(args, "--name") is null)
        {
            startArguments.AddRange(["--name", normalizedName]);
        }

        var started = await StartDeskAsync(
            psmux, store, providers, startArguments.ToArray(), cancellationToken).ConfigureAwait(false);
        if (started != 0 || HasFlag(args, "--no-attach"))
        {
            return started;
        }

        var shouldOpen = HasFlag(args, "--open") || !Console.IsInputRedirected;
        if (!shouldOpen)
        {
            return started;
        }

        var openArguments = new List<string> { "--name", normalizedName };
        if (HasFlag(args, "--window"))
        {
            openArguments.Add("--window");
        }
        if (HasFlag(args, "--allow-small-terminal"))
        {
            openArguments.Add("--allow-small-terminal");
        }

        return await OpenDeskAsync(
            psmux, store, providers, openArguments.ToArray(), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> SwitchDeskAsync(
        PsmuxClient psmux,
        FlytStateStore store,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (!PsmuxClient.IsAttachedClient())
        {
            throw new InvalidOperationException(
                "Desk switching requires an attached psmux client. Use 'flyt desk open --name NAME' from a normal terminal.");
        }

        var name = PsmuxLayoutPlanner.NormalizeSessionName(RequireOption(args, "--name"));
        var desk = await store.GetDeskAsync(name, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Desk '{name}' is not registered.");
        if (desk.Status != DeskStatus.Running)
        {
            throw new InvalidOperationException(
                $"Desk '{name}' is {desk.Status}. Reopen it before switching.");
        }

        await psmux.SwitchClientAsync(name, cancellationToken).ConfigureAwait(false);
        await store.MarkDeskOpenedAsync(name, cancellationToken).ConfigureAwait(false);
        return 0;
    }

    internal static async Task<int> DeleteDeskAsync(
        PsmuxClient psmux,
        FlytStateStore store,
        string[] args,
        CancellationToken cancellationToken)
    {
        var deleteAll = HasFlag(args, "--all");
        var requestedName = GetOption(args, "--name");
        if (deleteAll && requestedName is not null)
        {
            throw new ArgumentException("Choose either --name NAME or --all, not both.");
        }

        if (deleteAll)
        {
            return await DeleteAllDesksAsync(psmux, store, args, cancellationToken).ConfigureAwait(false);
        }

        var name = PsmuxLayoutPlanner.NormalizeSessionName(
            requestedName ?? throw new ArgumentException("Missing required option --name. Use --all to delete every Desk."));
        var desk = await store.GetDeskAsync(name, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Desk '{name}' is not registered.");
        var sessions = await psmux.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        var running = sessions.Contains(name, StringComparer.OrdinalIgnoreCase);
        if (running && !HasFlag(args, "--stop"))
        {
            throw new InvalidOperationException(
                $"Desk '{name}' is running. Re-run with --stop to stop and delete it.");
        }

        if (!HasFlag(args, "--yes"))
        {
            if (Console.IsInputRedirected)
            {
                throw new InvalidOperationException("Desk deletion requires --yes when input is redirected.");
            }

            var confirmed = AnsiConsole.Confirm(
                $"Delete Desk [yellow]{Markup.Escape(name)}[/] and its panes, events, receipts, work items, "
                + "and Flyt provider-resume links? Provider-owned conversation history is not deleted.",
                defaultValue: false);
            if (!confirmed)
            {
                AnsiConsole.MarkupLine("[yellow]Deletion cancelled.[/]");
                return 2;
            }
        }

        if (running)
        {
            await psmux.StopAsync(name, cancellationToken).ConfigureAwait(false);
        }

        var result = await store.DeleteDeskAsync(name, cancellationToken).ConfigureAwait(false);
        AnsiConsole.MarkupLine($"[green]Desk deleted:[/] {Markup.Escape(result.SessionName)}");
        AnsiConsole.MarkupLine(
            $"[grey]Removed {result.PanesDeleted} pane(s), {result.EventsDeleted} event(s), "
            + $"{result.FailureReceiptsDeleted} receipt(s), and {result.WorkItemsDeleted} work item(s). "
            + "Flyt provider-resume links were removed; provider-owned history, Missions, and templates were preserved.[/]");
        return 0;
    }

    private static async Task<int> DeleteAllDesksAsync(
        PsmuxClient psmux,
        FlytStateStore store,
        string[] args,
        CancellationToken cancellationToken)
    {
        if (PsmuxClient.IsAttachedClient())
        {
            throw new InvalidOperationException(
                "Deleting every Desk would terminate the client running this command. "
                + "Detach with Ctrl+b then d, open a normal PowerShell window, and run 'flyt desk delete --all'.");
        }

        var confirmed = HasFlag(args, "--yes");
        var explicitlyConfirmed = HasFlag(args, "--confirm-delete-all");
        if (confirmed != explicitlyConfirmed)
        {
            throw new ArgumentException(
                "Automated delete-all requires both --yes and --confirm-delete-all.");
        }

        var desks = await store.ListDesksAsync(cancellationToken).ConfigureAwait(false);
        if (desks.Count == 0)
        {
            AnsiConsole.MarkupLine("[green]No registered Desks to delete.[/]");
            return 0;
        }

        var sessions = await psmux.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        var runningSessions = sessions.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!confirmed)
        {
            if (Console.IsInputRedirected)
            {
                throw new InvalidOperationException(
                    "Deleting every Desk requires --yes --confirm-delete-all when input is redirected.");
            }

            AnsiConsole.MarkupLine(
                $"[red bold]Permanent deletion:[/] {desks.Count} Desk(s), their panes, events, receipts, and work items. "
                + $"{desks.Count(desk => runningSessions.Contains(desk.SessionName))} running session(s) will be stopped. "
                + "Flyt provider-resume links will be removed. Provider-owned conversation history, Missions, and "
                + "templates are preserved.");
            if (!AnsiConsole.Confirm("Delete every registered Desk?", defaultValue: false))
            {
                AnsiConsole.MarkupLine("[yellow]Deletion cancelled.[/]");
                return 2;
            }

            var phrase = AnsiConsole.Prompt(
                new TextPrompt<string>("Type [red]DELETE ALL[/] to confirm:").AllowEmpty());
            if (!string.Equals(phrase.Trim(), "DELETE ALL", StringComparison.Ordinal))
            {
                AnsiConsole.MarkupLine("[yellow]Confirmation did not match. Nothing was deleted.[/]");
                return 2;
            }
        }

        var panes = 0;
        var events = 0;
        var receipts = 0;
        var workItems = 0;
        foreach (var desk in desks)
        {
            if (runningSessions.Contains(desk.SessionName))
            {
                await psmux.StopAsync(desk.SessionName, cancellationToken).ConfigureAwait(false);
            }

            var result = await store.DeleteDeskAsync(desk.SessionName, cancellationToken).ConfigureAwait(false);
            panes += result.PanesDeleted;
            events += result.EventsDeleted;
            receipts += result.FailureReceiptsDeleted;
            workItems += result.WorkItemsDeleted;
        }

        AnsiConsole.MarkupLine($"[green]All {desks.Count} Desk(s) deleted.[/]");
        AnsiConsole.MarkupLine(
            $"[grey]Removed {panes} pane(s), {events} event(s), {receipts} receipt(s), and {workItems} work item(s). "
            + "Flyt provider-resume links were removed; provider-owned history, Missions, and templates were preserved.[/]");
        return 0;
    }

    private static async Task<int> ManageDesksAsync(
        PsmuxClient psmux,
        FlytStateStore store,
        ProviderRegistry providers,
        CancellationToken cancellationToken)
    {
        if (Console.IsInputRedirected)
        {
            throw new InvalidOperationException(
                "The Desk manager requires an interactive terminal. Use 'flyt desk list --json' for automation.");
        }

        var desks = await store.ListDesksAsync(cancellationToken).ConfigureAwait(false);
        var actions = new List<string>();
        if (desks.Count > 0)
        {
            actions.Add("Open");
            if (PsmuxClient.IsAttachedClient())
            {
                actions.Add("Switch");
            }

            actions.AddRange(["Stop", "Delete", "Reconfigure", "View status"]);
            if (!PsmuxClient.IsAttachedClient())
            {
                actions.AddRange(["Stop all Desks", "Delete all Desks"]);
            }
        }
        actions.AddRange(["New", "Exit"]);
        var action = AnsiConsole.Prompt(
            new SelectionPrompt<string>()
                .Title("[bold aqua]Manage Desks[/]")
                .AddChoices(actions));
        if (action == "Exit")
        {
            return 0;
        }

        if (action == "New")
        {
            return await ConfigureDeskAsync(
                psmux, store, providers, ["--path", Environment.CurrentDirectory, "--open"], cancellationToken)
                .ConfigureAwait(false);
        }

        if (action == "Stop all Desks")
        {
            return await StopDeskAsync(
                psmux, store, ["--all"], cancellationToken).ConfigureAwait(false);
        }

        if (action == "Delete all Desks")
        {
            return await DeleteDeskAsync(
                psmux, store, ["--all"], cancellationToken).ConfigureAwait(false);
        }

        var selectedName = AnsiConsole.Prompt(
            new SelectionPrompt<string>()
                .Title($"{action} which Desk?")
                .PageSize(12)
                .AddChoices(desks.Select(desk => desk.SessionName)));
        return action switch
        {
            "Open" => await OpenDeskAsync(
                psmux, store, providers, ["--name", selectedName], cancellationToken).ConfigureAwait(false),
            "Switch" => await SwitchDeskAsync(
                psmux, store, ["--name", selectedName], cancellationToken).ConfigureAwait(false),
            "Stop" => await StopDeskAsync(
                psmux, store, ["--name", selectedName], cancellationToken).ConfigureAwait(false),
            "Delete" => await DeleteDeskAsync(
                psmux, store, ["--name", selectedName], cancellationToken).ConfigureAwait(false),
            "Reconfigure" => await ConfigureDeskAsync(
                psmux, store, providers,
                ["--path", desks.Single(desk => desk.SessionName == selectedName).WorkspacePath, "--name", selectedName],
                cancellationToken).ConfigureAwait(false),
            "View status" => await ShowDeskStatusAsync(
                psmux, store, ["--name", selectedName], cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"Unsupported Desk manager action '{action}'."),
        };
    }
}
