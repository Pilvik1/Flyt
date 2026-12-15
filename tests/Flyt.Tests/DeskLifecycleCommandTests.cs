using Flyt.Cli;
using Flyt.Core;
using Flyt.Persistence;
using Flyt.Terminal;
using Microsoft.Data.Sqlite;

namespace Flyt.Tests;

public sealed class DeskLifecycleCommandTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "flyt-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task StopAll_StopsRunningSessionsAndRetainsRegisteredDesks()
    {
        var store = new FlytStateStore(Path.Combine(_directory, "stop-all.db"));
        await store.InitializeAsync();
        await store.SaveDeskAsync(CreateDesk("alpha", DeskStatus.Running));
        await store.SaveDeskAsync(CreateDesk("beta", DeskStatus.Running));
        await store.SaveDeskAsync(CreateDesk("parked", DeskStatus.Stopped));
        var executor = new DeskExecutor("alpha", "beta");
        var psmux = new PsmuxClient(executor);

        var result = await Program.StopDeskAsync(psmux, store, ["--all", "--yes"], CancellationToken.None);

        Assert.Equal(0, result);
        Assert.Equal(
            ["alpha", "beta"],
            executor.Invocations
                .Where(value => value.Arguments[0] == "kill-session")
                .Select(value => value.Arguments[^1])
                .OrderBy(value => value, StringComparer.Ordinal)
                .ToArray());
        var desks = await store.ListDesksAsync();
        Assert.Equal(3, desks.Count);
        Assert.All(desks, desk => Assert.Equal(DeskStatus.Stopped, desk.Status));
    }

    [Fact]
    public async Task StopAll_RejectsConflictingNameOption()
    {
        var store = new FlytStateStore(Path.Combine(_directory, "stop-conflict.db"));
        await store.InitializeAsync();
        var psmux = new PsmuxClient(new DeskExecutor());

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            Program.StopDeskAsync(
                psmux,
                store,
                ["--all", "--name", "alpha", "--yes"],
                CancellationToken.None));

        Assert.Contains("either --name", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeleteAll_StopsRunningSessionsAndRemovesRegisteredDesks()
    {
        var store = new FlytStateStore(Path.Combine(_directory, "delete-all.db"));
        await store.InitializeAsync();
        await store.SaveDeskAsync(CreateDesk("alpha", DeskStatus.Running));
        await store.SaveDeskAsync(CreateDesk("beta", DeskStatus.Stopped));
        var executor = new DeskExecutor("alpha");
        var psmux = new PsmuxClient(executor);

        var result = await Program.DeleteDeskAsync(
            psmux,
            store,
            ["--all", "--yes", "--confirm-delete-all"],
            CancellationToken.None);

        Assert.Equal(0, result);
        Assert.Empty(await store.ListDesksAsync());
        Assert.Contains(executor.Invocations, invocation =>
            invocation.Arguments.SequenceEqual(["kill-session", "-t", "alpha"]));
    }

    [Fact]
    public async Task DeleteAll_RequiresBothAutomationConfirmations()
    {
        var store = new FlytStateStore(Path.Combine(_directory, "delete-all-confirm.db"));
        await store.InitializeAsync();
        await store.SaveDeskAsync(CreateDesk("alpha", DeskStatus.Stopped));
        var psmux = new PsmuxClient(new DeskExecutor());

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            Program.DeleteDeskAsync(
                psmux,
                store,
                ["--all", "--yes"],
                CancellationToken.None));

        Assert.Contains("both --yes and --confirm-delete-all", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(await store.ListDesksAsync());
    }

    private Desk CreateDesk(string name, DeskStatus status)
    {
        var now = DateTimeOffset.UtcNow;
        var deskId = Guid.NewGuid();
        return new Desk(
            deskId,
            name,
            _directory,
            null,
            [],
            2,
            12_000,
            status,
            [new DeskPane(
                Guid.NewGuid(), deskId, "%1", AgentProvider.Shell, "ops", _directory,
                "pwsh", "ops", "Operate", "green", [], null,
                status == DeskStatus.Running ? DeskPaneStatus.Running : DeskPaneStatus.Stopped,
                DeskStateSource.Registered, null, null, now, now, now)],
            now,
            now,
            now);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed class DeskExecutor(params string[] sessions) : ICommandExecutor
    {
        public List<CommandInvocation> Invocations { get; } = [];

        public Task<CommandResult> RunAsync(
            CommandInvocation invocation,
            CancellationToken cancellationToken = default)
        {
            Invocations.Add(invocation);
            var output = invocation.Arguments[0] == "list-sessions"
                ? string.Join(Environment.NewLine, sessions)
                : string.Empty;
            return Task.FromResult(new CommandResult(0, output, string.Empty));
        }

        public Task<int> RunInteractiveAsync(
            CommandInvocation invocation,
            CancellationToken cancellationToken = default)
        {
            Invocations.Add(invocation);
            return Task.FromResult(0);
        }
    }
}
