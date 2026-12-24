using AiOps.Mcp.Inventory;
using AiOps.Mcp.Inventory.Search;
using AiOps.Mcp.Remoting;
using AiOps.Mcp.Tools.Linux;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace AiOps.Mcp.Tests;

public class LinuxInventorySweepTests
{
    private readonly ILinuxExecutor _executor = Substitute.For<ILinuxExecutor>();
    private readonly ILinuxInventoryRepository _repository = Substitute.For<ILinuxInventoryRepository>();
    private readonly IInventoryIndexer _indexer = Substitute.For<IInventoryIndexer>();
    private readonly Recorder _log = new();
    private readonly List<(string Server, string Request)> _calls = [];
    private readonly List<LinuxSnapshot> _stored = [];
    private readonly List<LinuxSnapshot> _indexed = [];

    private sealed class Recorder : ILogger<LinuxInventorySweep>
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
                Lines.Add((logLevel, formatter(state, exception)));
        }
    }

    private static readonly string[] Healthy =
    [
        "#os", " PRETTY_NAME=\"Oracle Linux Server 8.10\"",
        "#software", " bash\t4.4.20-5.el8\tx86_64\tOracle America\t1700000000\t",
        "#ports", " tcp LISTEN 0 128 0.0.0.0:22 0.0.0.0:* ino:1 sk:1 <->",
        "#services.units", " sshd.service loaded active running OpenSSH server daemon",
        "#services.files", " sshd.service enabled",
        "#timers", "#disks",
        "#network.links", " 2: eth0: <UP> mtu 1500 state UP",
        "#network.addresses", " 2: eth0    inet 192.0.2.10/24 scope global eth0",
        "#network.routes", "#network.dns",
    ];

    private static readonly string[] WithoutSoftware = Healthy.Select(l => l.StartsWith(" bash", StringComparison.Ordinal) ? "!rpm failed" : l).ToArray();

    private static LinuxCallResult Ok(params string[] lines) => new()
    {
        Server = "x",
        Status = ServerCallStatus.Ok,
        Answer = LinuxAnswer.Parse(string.Join('\n', ["aiops-reader 1", .. lines, ".", ""])),
    };

    private static LinuxCallResult Failed(ServerCallStatus status, string error) => new() { Server = "x", Status = status, Error = error };

    private LinuxInventorySweep Sweep(Func<string, LinuxCallResult> answer, params string[] servers)
    {
        _executor.InvokeAsync(Arg.Any<string>(), Arg.Any<LinuxRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            lock (_calls)
                _calls.Add((call.Arg<string>(), call.Arg<LinuxRequest>().Encode()));
            return answer(call.Arg<string>()) with { Server = call.Arg<string>() };
        });
        _repository.When(r => r.UpsertAsync(Arg.Any<LinuxSnapshot>(), Arg.Any<CancellationToken>())).Do(call => Add(_stored, call.Arg<LinuxSnapshot>()));
        _indexer.When(i => i.IndexAsync(Arg.Any<LinuxSnapshot>(), Arg.Any<CancellationToken>())).Do(call => Add(_indexed, call.Arg<LinuxSnapshot>()));
        return new LinuxInventorySweep(_executor, _repository, _indexer,
            Options.Create(new LinuxOptions { Servers = servers, KnownHostsFile = @"C:\known_hosts" }), _log);

        static void Add(List<LinuxSnapshot> list, LinuxSnapshot snapshot)
        {
            lock (list)
                list.Add(snapshot);
        }
    }

    private void Stores(params string[] servers)
    {
        _repository.ListServersAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(servers);
        _repository.DeleteAsync(default!, default, default!, default).ReturnsForAnyArgs(async call =>
        {
            await call.Arg<Func<CancellationToken, Task>>()(default);
            return true;
        });
    }

    [Fact]
    public async Task Every_server_is_asked_once_for_everything()
    {
        await Sweep(_ => Ok(Healthy), "LNX01.contoso.local", "lnx02.contoso.local", "lnx01.contoso.local").SweepOnceAsync(default);

        // The order decides what is missing when the role runs out of time.
        var request = new LinuxRequest("inventory", ("sections", "os,software,ports,services,timers,disks,network")).Encode();
        Assert.Equal([("LNX01.contoso.local", request), ("lnx02.contoso.local", request)], _calls.OrderBy(c => c.Server, StringComparer.OrdinalIgnoreCase));
        Assert.Equal(2, _stored.Count);
        Assert.All(_stored, s => Assert.Empty(s.Notes));
        Assert.All(_stored, s => Assert.Equal(LinuxInventoryParser.Sections.Order(), s.Sections.Keys.Order()));
        Assert.Equal(_stored.Select(s => s.Server).Order(), _indexed.Select(s => s.Server).Order());
        await _repository.DidNotReceiveWithAnyArgs().FindAsync(default!, default);
        Assert.Contains(_log.Lines, l => l.Text.Contains("2 stored (0 incomplete), 0 unreachable, 0 failed, 0 removed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task No_more_servers_are_contacted_at_once_than_configured()
    {
        var (running, most) = (0, 0);
        _executor.InvokeAsync(Arg.Any<string>(), Arg.Any<LinuxRequest>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            lock (_calls)
                most = Math.Max(most, ++running);
            await Task.Delay(20);
            lock (_calls)
                running--;
            return Failed(ServerCallStatus.Unreachable, "timeout");
        });
        var options = new LinuxOptions { Servers = [.. Enumerable.Range(0, 12).Select(i => $"lnx{i}")], KnownHostsFile = @"C:\known_hosts", MaxConcurrency = 3 };

        await new LinuxInventorySweep(_executor, _repository, _indexer, Options.Create(options), _log).SweepOnceAsync(default);

        Assert.Equal((12, 3), (_executor.ReceivedCalls().Count(), most));
    }

    [Fact]
    public async Task More_rows_than_the_tool_returns_are_stored()
    {
        var packages = Enumerable.Range(0, 1200).Select(i => $" p{i:0000}\t1\tx\ty\t\t");

        await Sweep(_ => Ok([.. Healthy.TakeWhile(l => l != "#software"), "#software", .. packages, .. Healthy.SkipWhile(l => l != "#ports")]), "lnx01").SweepOnceAsync(default);

        Assert.Equal(1200, _stored.Single().Read<string[]>("software")!.Length);
        Assert.Empty(_stored.Single().Notes);
    }

    [Theory]
    [InlineData("unreachable", LogLevel.Warning, "Host key unknown")]
    [InlineData("error", LogLevel.Error, "role is not installed")]
    [InlineData("empty", LogLevel.Error, "software: rpm failed")]
    public async Task A_server_without_an_inventory_keeps_its_row_and_vector(string kind, LogLevel level, string reason)
    {
        Stores("lnx01");
        await Sweep(_ => kind switch
        {
            "unreachable" => Failed(ServerCallStatus.Unreachable, "Host key unknown"),
            "error" => Failed(ServerCallStatus.Error, "The aiops-reader role is not installed correctly"),
            _ => Ok("#software", "!rpm failed", "#timers", "!systemctl is not installed", "#disks", "!lsblk is not installed"),
        }, "lnx01").SweepOnceAsync(default);

        Assert.Empty(_stored);
        Assert.Empty(_indexed);
        await _indexer.DidNotReceiveWithAnyArgs().RemoveAsync(default!, default, default);
        await _repository.DidNotReceiveWithAnyArgs().DeleteAsync(default!, default, default!, default);
        Assert.Contains(_log.Lines, l => l.Level == level && l.Text.Contains("lnx01", StringComparison.Ordinal) && l.Text.Contains(reason, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_section_is_filled_from_the_stored_row_for_both_stores()
    {
        var yesterday = DateTimeOffset.UtcNow.AddDays(-1);
        _repository.FindAsync("lnx01", Arg.Any<CancellationToken>()).Returns(new LinuxSnapshot
        {
            Server = "lnx01",
            CollectedAt = yesterday,
            Sections = new Dictionary<string, string> { ["software"] = """["nginx 1.20.1"]""" },
            Notes = new Dictionary<string, SectionNote>(),
        });

        await Sweep(_ => Ok(WithoutSoftware), "lnx01").SweepOnceAsync(default);

        var stored = Assert.Single(_stored);
        Assert.Equal(["nginx 1.20.1"], stored.Read<string[]>("software")!);
        Assert.Equal(new SectionNote("rpm failed", yesterday, Incomplete: false), Assert.Single(stored.Notes).Value);
        // The vector would otherwise forget the software that the row still has.
        Assert.Same(stored, Assert.Single(_indexed));
        Assert.Contains(_log.Lines, l => l is (LogLevel.Warning, "Inventory of lnx01 is incomplete: software: rpm failed"));
        Assert.Contains(_log.Lines, l => l.Text.Contains("1 stored (1 incomplete)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task One_servers_failure_does_not_stop_the_others()
    {
        var sweep = Sweep(s => s == "throws" ? throw new InvalidOperationException("boom") : Ok(Healthy), "throws", "sql", "vector", "good");
        _repository.UpsertAsync(Arg.Is<LinuxSnapshot>(s => s.Server == "sql"), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("sql down"));
        _indexer.IndexAsync(Arg.Is<LinuxSnapshot>(s => s.Server == "vector"), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("qdrant down"));

        await sweep.SweepOnceAsync(default);

        Assert.Contains(_indexed, s => s.Server == "good");
        Assert.DoesNotContain(_indexed, s => s.Server == "sql");
        // An index that is down does not make a saved server a failed one.
        Assert.Contains(_log.Lines, l => l.Text.Contains("2 stored (0 incomplete), 0 unreachable, 2 failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_server_that_is_no_longer_configured_is_removed_with_its_vector()
    {
        Stores("LNX01", "dead", "retired");

        await Sweep(s => s == "dead" ? Failed(ServerCallStatus.Unreachable, "timeout") : Ok(Healthy), "lnx01", "dead").SweepOnceAsync(default);

        await _indexer.Received(1).RemoveAsync("retired", "linux", Arg.Any<CancellationToken>());
        await _repository.ReceivedWithAnyArgs(1).DeleteAsync(default!, default, default!, default);
        Assert.Contains(_log.Lines, l => l.Text.Contains("1 removed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task One_that_cannot_be_removed_does_not_stop_the_others()
    {
        Stores("retired1", "retired2");
        _indexer.RemoveAsync("retired1", "linux", Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("qdrant down"));

        await Sweep(_ => Ok(Healthy), "lnx01").SweepOnceAsync(default);

        await _indexer.Received(1).RemoveAsync("retired2", "linux", Arg.Any<CancellationToken>());
        Assert.Contains(_log.Lines, l => l.Level == LogLevel.Error && l.Text.Contains("retired1", StringComparison.Ordinal));
        Assert.Contains(_log.Lines, l => l.Text.Contains("1 removed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_list_that_cannot_be_read_removes_nothing_and_fails_nothing()
    {
        _repository.ListServersAsync(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("sql down"));

        await Sweep(_ => Ok(Healthy), "lnx01").SweepOnceAsync(default);

        Assert.Single(_stored);
        await _repository.DidNotReceiveWithAnyArgs().DeleteAsync(default!, default, default!, default);
    }

    [Fact]
    public async Task A_mistake_in_the_configuration_is_logged_once_and_nothing_is_contacted()
    {
        Stores("lnx01", "retired");
        var sweep = new LinuxInventorySweep(_executor, _repository, _indexer, Options.Create(new LinuxOptions { Servers = ["lnx01", "lnx02"] }), _log);

        await sweep.SweepOnceAsync(default);

        Assert.Contains("KnownHostsFile", Assert.Single(_log.Lines, l => l.Level == LogLevel.Error).Text, StringComparison.Ordinal);
        Assert.Empty(_executor.ReceivedCalls());
        Assert.Empty(_repository.ReceivedCalls());
    }

    [Fact]
    public async Task Cancellation_is_passed_on_and_removes_nothing()
    {
        Stores("retired");
        using var stop = new CancellationTokenSource();
        var sweep = Sweep(_ => { stop.Cancel(); throw new OperationCanceledException(stop.Token); }, "lnx01");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sweep.SweepOnceAsync(stop.Token));

        Assert.Empty(_repository.ReceivedCalls());
        Assert.Empty(_indexer.ReceivedCalls());
    }
}
