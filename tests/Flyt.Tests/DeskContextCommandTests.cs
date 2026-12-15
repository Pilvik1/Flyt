using Flyt.Cli;
using Flyt.Core;

namespace Flyt.Tests;

public sealed class DeskContextCommandTests
{
    [Fact]
    public void ResolveDeskNameFromContext_UsesActivePsmuxPane()
    {
        var desks = new[]
        {
            CreateDesk("alpha", "%1"),
            CreateDesk("beta", "%9"),
        };

        var resolved = Program.ResolveDeskNameFromContext(desks, requestedName: null, paneId: "%9");

        Assert.Equal("beta", resolved);
    }

    [Fact]
    public void ResolveDeskNameFromContext_PreservesExplicitDeskSelection()
    {
        var resolved = Program.ResolveDeskNameFromContext(
            [CreateDesk("alpha", "%1")],
            requestedName: "My Desk",
            paneId: "%1");

        Assert.Equal("My-Desk", resolved);
    }

    [Fact]
    public void ResolveDeskNameFromContext_RejectsUnknownPane()
    {
        var exception = Assert.Throws<KeyNotFoundException>(() =>
            Program.ResolveDeskNameFromContext(
                [CreateDesk("alpha", "%1")],
                requestedName: null,
                paneId: "%404"));

        Assert.Contains("not registered", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static Desk CreateDesk(string name, string paneId)
    {
        var now = DateTimeOffset.UtcNow;
        var deskId = Guid.NewGuid();
        return new Desk(
            deskId,
            name,
            Environment.CurrentDirectory,
            null,
            [],
            2,
            12_000,
            DeskStatus.Running,
            [new DeskPane(
                Guid.NewGuid(), deskId, paneId, AgentProvider.Shell, "ops", Environment.CurrentDirectory,
                "pwsh", "ops", "Operate", "green", [], null, DeskPaneStatus.Running,
                DeskStateSource.Registered, null, null, now, now, now)],
            now,
            now,
            now);
    }
}
