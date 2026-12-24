using System.Management.Automation;
using AiOps.Contracts;
using AiOps.Mcp.Inventory;
using AiOps.Mcp.Remoting;
using AiOps.Mcp.Tools.Linux;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace AiOps.Mcp.Tests;

public class NightlyInventoryServiceTests
{
    // --- NextRun scheduling ---

    [Fact]
    public void Before_the_hour_runs_today()
    {
        var now = new DateTimeOffset(2026, 7, 6, 1, 15, 0, TimeSpan.FromHours(3));

        var next = NightlyInventoryService.NextRun(now, 2);

        Assert.Equal(new DateTimeOffset(2026, 7, 6, 2, 0, 0, TimeSpan.FromHours(3)), next);
    }

    [Fact]
    public void After_the_hour_runs_tomorrow()
    {
        var now = new DateTimeOffset(2026, 7, 6, 14, 0, 0, TimeSpan.FromHours(3));

        var next = NightlyInventoryService.NextRun(now, 2);

        Assert.Equal(new DateTimeOffset(2026, 7, 7, 2, 0, 0, TimeSpan.FromHours(3)), next);
    }

    [Fact]
    public void Exactly_at_the_hour_runs_tomorrow_not_now()
    {
        var now = new DateTimeOffset(2026, 7, 6, 2, 0, 0, TimeSpan.FromHours(3));

        var next = NightlyInventoryService.NextRun(now, 2);

        Assert.Equal(now.AddDays(1), next);
    }

    [Fact]
    public void Misconfigured_hour_is_clamped_not_thrown()
    {
        var now = new DateTimeOffset(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);

        var next = NightlyInventoryService.NextRun(now, 99);

        Assert.Equal(23, next.Hour);
        Assert.True(next > now);
    }

    [Fact]
    public void Delay_is_never_negative_at_the_hour_boundary()
    {
        // Exactly at the run hour, NextRun rolls to tomorrow, so the delay is positive; the
        // clamp guarantees Task.Delay never gets a negative argument (which would fault the
        // host past the OCE-only catch).
        var atBoundary = new DateTimeOffset(2026, 7, 6, 2, 0, 0, TimeSpan.Zero);
        Assert.True(NightlyInventoryService.DelayUntilNextRun(atBoundary, 2) >= TimeSpan.Zero);

        var justBefore = new DateTimeOffset(2026, 7, 6, 1, 59, 59, TimeSpan.Zero);
        Assert.InRange(NightlyInventoryService.DelayUntilNextRun(justBefore, 2), TimeSpan.Zero, TimeSpan.FromSeconds(2));
    }

    // --- SweepOnce ---

    private readonly IRemoteExecutor _executor = Substitute.For<IRemoteExecutor>();
    private readonly IInventoryRepository _repository = Substitute.For<IInventoryRepository>();
    private readonly AiOps.Mcp.Inventory.Search.IInventoryIndexer _indexer =
        Substitute.For<AiOps.Mcp.Inventory.Search.IInventoryIndexer>();
    private readonly ILinuxExecutor _linuxExecutor = Substitute.For<ILinuxExecutor>();
    private readonly ILinuxInventoryRepository _linuxRepository = Substitute.For<ILinuxInventoryRepository>();
    private readonly LogCapture _log = new();

    private NightlyInventoryService CreateService(params string[] servers) => CreateService(servers, []);

    private NightlyInventoryService CreateService(string[] servers, string[] linuxServers, string? sql = "unused-in-test", IServiceProvider? provider = null)
    {
        provider ??= new ServiceCollection()
            .AddSingleton(_repository)
            .BuildServiceProvider();

        return new NightlyInventoryService(
            new InventoryCollector(_executor),
            provider,
            _indexer,
            new LinuxInventorySweep(_linuxExecutor, _linuxRepository, _indexer,
                Options.Create(new LinuxOptions { Servers = linuxServers, KnownHostsFile = "known_hosts" }), NullLogger<LinuxInventorySweep>.Instance),
            Options.Create(new InventoryOptions { SqlConnectionString = sql, Servers = servers }),
            Options.Create(new RemotingOptions()),
            _log.CreateLogger<NightlyInventoryService>());
    }

    private void SetupExecutor(Func<string, ServerCallResult> perServer)
        => _executor.InvokeAsync(Arg.Any<string>(), Arg.Any<RemoteCommand>(), Arg.Any<CancellationToken>())
            .Returns(call => perServer(call.ArgAt<string>(0)) with { Server = call.ArgAt<string>(0) });

    [Fact]
    public async Task Sweep_upserts_every_reachable_server()
    {
        SetupExecutor(_ => new ServerCallResult
        {
            Server = "x",
            Status = ServerCallStatus.Ok,
            Output = [PSObject.AsPSObject(new { Name = "WinRM" })],
        });

        await CreateService("srv1", "srv2").SweepOnceAsync(CancellationToken.None);

        await _repository.Received(1).UpsertAsync(
            Arg.Is<WindowsSnapshot>(s => s.Inventory.Server == "srv1" && s.Inventory.Services != null), Arg.Any<CancellationToken>());
        await _repository.Received(1).UpsertAsync(
            Arg.Is<WindowsSnapshot>(s => s.Inventory.Server == "srv2"), Arg.Any<CancellationToken>());
        // The stored row is only needed to fill a gap.
        await _repository.DidNotReceiveWithAnyArgs().FindAsync(default!, default);
    }

    [Fact]
    public async Task Unreachable_server_is_never_upserted()
    {
        SetupExecutor(server => server == "dead"
            ? new ServerCallResult { Server = server, Status = ServerCallStatus.Unreachable, Error = "timeout" }
            : new ServerCallResult { Server = server, Status = ServerCallStatus.Ok });

        await CreateService("srv1", "dead").SweepOnceAsync(CancellationToken.None);

        await _repository.DidNotReceive().UpsertAsync(
            Arg.Is<WindowsSnapshot>(s => s.Inventory.Server == "dead"), Arg.Any<CancellationToken>());
        await _repository.Received(1).UpsertAsync(
            Arg.Is<WindowsSnapshot>(s => s.Inventory.Server == "srv1"), Arg.Any<CancellationToken>());
    }

    /// <summary>One answer for one command, another for the rest.</summary>
    private void SetupExecutor(string command, ServerCallResult answer, ServerCallResult others)
        => _executor.InvokeAsync(Arg.Any<string>(), Arg.Any<RemoteCommand>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<RemoteCommand>().CommandName == command ? answer : others);

    private static readonly ServerCallResult Answered = new() { Server = "srv1", Status = ServerCallStatus.Ok };
    private static readonly ServerCallResult Gone = new() { Server = "srv1", Status = ServerCallStatus.Unreachable, Error = "No session within 15 s" };
    private static readonly ServerCallResult Late = new() { Server = "srv1", Status = ServerCallStatus.Unreachable, TimedOut = true, Error = "No response within 30 s" };
    private static readonly ServerCallResult Failed = new() { Server = "srv1", Status = ServerCallStatus.Error, Error = "Access denied" };

    public static TheoryData<bool> LateOrFailed => [true, false];

    [Theory]
    [MemberData(nameof(LateOrFailed))]
    public async Task A_section_that_could_not_be_read_is_filled_from_the_stored_row_for_both_stores(bool late)
    {
        var yesterday = DateTimeOffset.UtcNow.AddDays(-1);
        _repository.FindAsync("srv1", Arg.Any<CancellationToken>()).Returns(new WindowsSnapshot(
            new InventorySnapshot { Server = "srv1", CollectedAt = yesterday, Hotfix = [new HotfixDto { Id = "KB1" }], Services = [new ServiceDto { Name = "old" }] },
            new Dictionary<string, SectionNote>()));
        SetupExecutor(FleetCommands.GetHotFix, late ? Late : Failed, Answered);
        WindowsSnapshot? stored = null;
        await _repository.UpsertAsync(Arg.Do<WindowsSnapshot>(s => stored = s), Arg.Any<CancellationToken>());

        await CreateService("srv1").SweepOnceAsync(CancellationToken.None);

        Assert.Equal("KB1", Assert.Single(stored!.Inventory.Hotfix!).Id);
        Assert.Empty(stored.Inventory.Services!);
        var problem = late ? Late.Error! : Failed.Error!;
        Assert.Equal(new SectionNote(problem, yesterday, Incomplete: false), Assert.Single(stored.Notes).Value);
        // The vector would otherwise forget what the row still has.
        await _indexer.Received(1).IndexAsync(stored, Arg.Any<CancellationToken>());
        Assert.Contains($"Inventory of srv1 is incomplete: hotfix: {problem}", _log.Lines);
        Assert.Contains(_log.Lines, l => l.Contains("1 stored (1 incomplete), 0 unreachable, 0 failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_a_server_told_before_it_went_away_is_stored_and_the_rest_is_kept()
    {
        var yesterday = DateTimeOffset.UtcNow.AddDays(-1);
        _repository.FindAsync("srv1", Arg.Any<CancellationToken>()).Returns(new WindowsSnapshot(
            new InventorySnapshot { Server = "srv1", CollectedAt = yesterday, Services = [new ServiceDto { Name = "old" }], Tasks = [new ScheduledTaskDto { Name = "Backup" }] },
            new Dictionary<string, SectionNote>()));
        SetupExecutor(FleetCommands.GetService, Answered, Gone);
        WindowsSnapshot? stored = null;
        await _repository.UpsertAsync(Arg.Do<WindowsSnapshot>(s => stored = s), Arg.Any<CancellationToken>());

        await CreateService("srv1").SweepOnceAsync(CancellationToken.None);

        Assert.Empty(stored!.Inventory.Services!);
        Assert.Equal("Backup", Assert.Single(stored.Inventory.Tasks!).Name);
        Assert.Equal(new SectionNote(Gone.Error!, yesterday, Incomplete: false), stored.Notes["tasks"]);
        // The sections that were not asked for any more are missing as well.
        Assert.Equal(InventoryCollector.AllSections.Except(["services"]).Order(), stored.Notes.Keys.Order());
        Assert.Contains(_log.Lines, l => l.Contains("1 stored (1 incomplete), 0 unreachable, 0 failed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("does not answer at all", "0 stored (0 incomplete), 1 unreachable, 0 failed")]
    [InlineData("answers nothing in time", "0 stored (0 incomplete), 0 unreachable, 1 failed")]
    [InlineData("answers one section too late and fails the others", "0 stored (0 incomplete), 0 unreachable, 1 failed")]
    [InlineData("fails everything", "0 stored (0 incomplete), 0 unreachable, 1 failed")]
    public async Task A_server_without_an_inventory_keeps_its_row_and_vector(string what, string summary)
    {
        var (first, others) = what switch
        {
            "does not answer at all" => (Gone, Gone),
            "answers nothing in time" => (Late, Late),
            "fails everything" => (Failed, Failed),
            _ => (Late, Failed),
        };
        SetupExecutor(FleetCommands.GetService, first, others);
        // When no server can be read, the list may be wrong, so the other one is not removed either.
        _repository.ListServersAsync(default, default).ReturnsForAnyArgs(["srv1", "retired"]);

        await CreateService("srv1").SweepOnceAsync(CancellationToken.None);

        await _repository.DidNotReceiveWithAnyArgs().DeleteAsync(default!, default, default!, default);
        Assert.Contains(_log.Lines, l => l.Contains(summary, StringComparison.Ordinal));
        // The documentation names the first words.
        Assert.Contains(_log.Lines, l => l.StartsWith("Inventory sweep", StringComparison.Ordinal)
            && l.Contains("srv1", StringComparison.Ordinal) && l.Contains(others.Error!, StringComparison.Ordinal));

        await _repository.DidNotReceiveWithAnyArgs().UpsertAsync(default!, default);
        await _indexer.DidNotReceiveWithAnyArgs().IndexAsync(default(WindowsSnapshot)!, default);
    }

    [Fact]
    public async Task A_row_that_cannot_be_read_is_not_overwritten()
    {
        SetupExecutor(FleetCommands.GetHotFix, Failed, Answered);
        _repository.FindAsync("srv1", Arg.Any<CancellationToken>()).Returns<WindowsSnapshot?>(_ => throw new InvalidOperationException("sql down"));

        await CreateService("srv1").SweepOnceAsync(CancellationToken.None);

        await _repository.DidNotReceiveWithAnyArgs().UpsertAsync(default!, default);
        Assert.Contains(_log.Lines, l => l.Contains("0 stored (0 incomplete), 0 unreachable, 1 failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_server_that_is_no_longer_configured_is_removed_with_its_vector()
    {
        SetupExecutor(server => server == "dead" ? Gone : Answered);
        var before = DateTimeOffset.MaxValue;
        _repository.ListServersAsync(Arg.Do<DateTimeOffset>(b => before = b), Arg.Any<CancellationToken>()).Returns(["SRV1", "dead", "retired", "elsewhere"]);
        // The other one was reached by another MCP host after the list was read.
        _repository.DeleteAsync("retired", Arg.Any<DateTimeOffset>(), Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await call.Arg<Func<CancellationToken, Task>>()(default);
            return true;
        });

        await CreateService("srv1", "dead").SweepOnceAsync(CancellationToken.None);

        // Only what no run has refreshed for a week: a mistake in the list can still be corrected.
        Assert.InRange(DateTimeOffset.UtcNow - before, TimeSpan.FromDays(7), TimeSpan.FromDays(7.1));

        await _indexer.Received(1).RemoveAsync("retired", null, Arg.Any<CancellationToken>());
        await _indexer.ReceivedWithAnyArgs(1).RemoveAsync(default!, default, default);
        await _repository.Received(1).DeleteAsync("elsewhere", before, Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>());
        await _repository.ReceivedWithAnyArgs(2).DeleteAsync(default!, default, default!, default);
        Assert.Contains("Removed retired from the inventory: it is no longer in Inventory:Servers", _log.Lines);
        Assert.Contains(_log.Lines, l => l.Contains("1 unreachable, 0 failed, 1 removed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_configured_windows_servers_nothing_is_removed()
    {
        _linuxExecutor.InvokeAsync(Arg.Any<string>(), Arg.Any<LinuxRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LinuxCallResult { Server = "lnx01", Status = ServerCallStatus.Unreachable });

        await CreateService([], ["lnx01"]).RunConfiguredAsync(CancellationToken.None);

        Assert.Empty(_repository.ReceivedCalls());
    }

    [Fact]
    public async Task A_night_that_does_not_end_is_given_up()
    {
        _executor.InvokeAsync(Arg.Any<string>(), Arg.Any<RemoteCommand>(), Arg.Any<CancellationToken>())
            .Returns(new TaskCompletionSource<ServerCallResult>().Task);
        var service = CreateService("srv1");

        await service.RunNightAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        // The end of the service is still told apart from that.
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.RunNightAsync(TimeSpan.FromHours(1), stop.Token).WaitAsync(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public async Task One_servers_sql_failure_does_not_abort_the_sweep()
    {
        SetupExecutor(_ => new ServerCallResult { Server = "x", Status = ServerCallStatus.Ok });
        _repository.UpsertAsync(Arg.Is<WindowsSnapshot>(s => s.Inventory.Server == "srv1"), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("sql down"));

        await CreateService("srv1", "srv2").SweepOnceAsync(CancellationToken.None);

        await _repository.Received(1).UpsertAsync(
            Arg.Is<WindowsSnapshot>(s => s.Inventory.Server == "srv2"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reachable_servers_are_semantically_indexed()
    {
        SetupExecutor(server => server == "dead"
            ? new ServerCallResult { Server = server, Status = ServerCallStatus.Unreachable, Error = "timeout" }
            : new ServerCallResult { Server = server, Status = ServerCallStatus.Ok });

        await CreateService("srv1", "dead").SweepOnceAsync(CancellationToken.None);

        await _indexer.Received(1).IndexAsync(
            Arg.Is<WindowsSnapshot>(s => s.Inventory.Server == "srv1"), Arg.Any<CancellationToken>());
        await _indexer.DidNotReceive().IndexAsync(
            Arg.Is<WindowsSnapshot>(s => s.Inventory.Server == "dead"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Indexing_failure_is_tolerated_after_the_sql_snapshot_is_saved()
    {
        SetupExecutor(_ => new ServerCallResult { Server = "x", Status = ServerCallStatus.Ok });
        _indexer.IndexAsync(Arg.Any<WindowsSnapshot>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("qdrant down"));

        // Must not throw: the vector index is a secondary store.
        await CreateService("srv1", "srv2").SweepOnceAsync(CancellationToken.None);

        await _repository.Received(2).UpsertAsync(Arg.Any<WindowsSnapshot>(), Arg.Any<CancellationToken>());
    }

    // --- Windows and Linux together ---

    [Fact]
    public void The_run_is_started_with_the_host()
        => Assert.Contains(new ServiceCollection().AddInventory(new ConfigurationBuilder().Build()), s => s.ImplementationType == typeof(NightlyInventoryService));

    [Theory]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, true, true)]
    [InlineData(false, true, true, true)]
    [InlineData(true, true, true, true)]
    [InlineData(true, true, false, false)]
    public void The_run_needs_a_database_and_any_server(bool windows, bool linux, bool sql, bool expected)
        => Assert.Equal(expected, CreateService(windows ? ["srv1"] : [], linux ? ["lnx01"] : [], sql ? "unused-in-test" : "").Enabled);

    [Fact]
    public async Task Only_what_is_configured_is_contacted()
    {
        SetupExecutor(_ => new ServerCallResult { Server = "x", Status = ServerCallStatus.Ok });
        _linuxExecutor.InvokeAsync(Arg.Any<string>(), Arg.Any<LinuxRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LinuxCallResult { Server = "lnx01", Status = ServerCallStatus.Unreachable });

        await CreateService(["srv1"], []).RunConfiguredAsync(CancellationToken.None);
        Assert.NotEmpty(_executor.ReceivedCalls());
        Assert.Empty(_linuxExecutor.ReceivedCalls());
        Assert.Empty(_linuxRepository.ReceivedCalls());

        _executor.ClearReceivedCalls();
        await CreateService([], ["lnx01"]).RunConfiguredAsync(CancellationToken.None);
        Assert.Empty(_executor.ReceivedCalls());
        Assert.Single(_linuxExecutor.ReceivedCalls());
    }

    [Fact]
    public async Task A_part_that_fails_as_a_whole_does_not_stop_the_other()
    {
        _linuxExecutor.InvokeAsync(Arg.Any<string>(), Arg.Any<LinuxRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LinuxCallResult { Server = "lnx01", Status = ServerCallStatus.Unreachable });

        // Without a repository the Windows part throws before its first server.
        await CreateService(["srv1"], ["lnx01"], provider: new ServiceCollection().BuildServiceProvider()).RunConfiguredAsync(CancellationToken.None);

        Assert.Empty(_executor.ReceivedCalls());
        Assert.Single(_linuxExecutor.ReceivedCalls());
    }
}
