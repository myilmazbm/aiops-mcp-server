using System.Management.Automation;
using AiOps.Contracts;
using AiOps.Mcp.Inventory;
using AiOps.Mcp.Remoting;
using AiOps.Mcp.Tools.Linux;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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
            NullLogger<NightlyInventoryService>.Instance);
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
            Arg.Is<InventorySnapshot>(s => s.Server == "srv1" && s.Services != null), Arg.Any<CancellationToken>());
        await _repository.Received(1).UpsertAsync(
            Arg.Is<InventorySnapshot>(s => s.Server == "srv2"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unreachable_server_is_never_upserted()
    {
        SetupExecutor(server => server == "dead"
            ? new ServerCallResult { Server = server, Status = ServerCallStatus.Unreachable, Error = "timeout" }
            : new ServerCallResult { Server = server, Status = ServerCallStatus.Ok });

        await CreateService("srv1", "dead").SweepOnceAsync(CancellationToken.None);

        await _repository.DidNotReceive().UpsertAsync(
            Arg.Is<InventorySnapshot>(s => s.Server == "dead"), Arg.Any<CancellationToken>());
        await _repository.Received(1).UpsertAsync(
            Arg.Is<InventorySnapshot>(s => s.Server == "srv1"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_server_with_one_slow_section_is_stored_without_it()
    {
        _executor.InvokeAsync(Arg.Any<string>(), Arg.Any<RemoteCommand>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<RemoteCommand>().CommandName == FleetCommands.GetHotFix
                ? new ServerCallResult { Server = "srv1", Status = ServerCallStatus.Unreachable, TimedOut = true }
                : new ServerCallResult { Server = "srv1", Status = ServerCallStatus.Ok });

        await CreateService("srv1").SweepOnceAsync(CancellationToken.None);

        // The repository keeps the earlier rows of a section that is null.
        await _repository.Received(1).UpsertAsync(
            Arg.Is<InventorySnapshot>(s => s.Hotfix == null && s.Services != null && s.Tasks != null), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)] // goes away after the first section
    [InlineData(true)] // answers nothing in time
    public async Task A_server_that_stops_answering_keeps_what_is_stored_and_indexed(bool slow)
    {
        _executor.InvokeAsync(Arg.Any<string>(), Arg.Any<RemoteCommand>(), Arg.Any<CancellationToken>())
            .Returns(call => !slow && call.Arg<RemoteCommand>().CommandName == FleetCommands.GetService
                ? new ServerCallResult { Server = "srv1", Status = ServerCallStatus.Ok }
                : new ServerCallResult { Server = "srv1", Status = ServerCallStatus.Unreachable, TimedOut = slow });

        await CreateService("srv1").SweepOnceAsync(CancellationToken.None);

        await _repository.DidNotReceiveWithAnyArgs().UpsertAsync(default!, default);
        await _indexer.DidNotReceiveWithAnyArgs().IndexAsync(default(InventorySnapshot)!, default);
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
        _repository.UpsertAsync(Arg.Is<InventorySnapshot>(s => s.Server == "srv1"), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("sql down"));

        await CreateService("srv1", "srv2").SweepOnceAsync(CancellationToken.None);

        await _repository.Received(1).UpsertAsync(
            Arg.Is<InventorySnapshot>(s => s.Server == "srv2"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reachable_servers_are_semantically_indexed()
    {
        SetupExecutor(server => server == "dead"
            ? new ServerCallResult { Server = server, Status = ServerCallStatus.Unreachable, Error = "timeout" }
            : new ServerCallResult { Server = server, Status = ServerCallStatus.Ok });

        await CreateService("srv1", "dead").SweepOnceAsync(CancellationToken.None);

        await _indexer.Received(1).IndexAsync(
            Arg.Is<InventorySnapshot>(s => s.Server == "srv1"), Arg.Any<CancellationToken>());
        await _indexer.DidNotReceive().IndexAsync(
            Arg.Is<InventorySnapshot>(s => s.Server == "dead"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Indexing_failure_is_tolerated_after_the_sql_snapshot_is_saved()
    {
        SetupExecutor(_ => new ServerCallResult { Server = "x", Status = ServerCallStatus.Ok });
        _indexer.IndexAsync(Arg.Any<InventorySnapshot>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("qdrant down"));

        // Must not throw: the vector index is a secondary store.
        await CreateService("srv1", "srv2").SweepOnceAsync(CancellationToken.None);

        await _repository.Received(2).UpsertAsync(Arg.Any<InventorySnapshot>(), Arg.Any<CancellationToken>());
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
