using AiOps.Mcp.Inventory;
using Xunit;

namespace AiOps.Mcp.Tests;

public class SetupGateTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 7, 6, 2, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();
    private int _attempts;
    private Exception? _failure = new TimeoutException("no answer");

    private readonly SetupGate _gate;

    public SetupGateTests() => _gate = new("failed recently", _clock);

    private Task EnsureAsync(CancellationToken cancellationToken = default) => _gate.EnsureAsync(async _ =>
    {
        _attempts++;
        await Task.Yield();
        if (_failure is not null)
            throw _failure;
    }, cancellationToken);

    [Fact]
    public async Task A_failure_is_not_repeated_for_every_server()
    {
        await Assert.ThrowsAsync<TimeoutException>(() => EnsureAsync());

        for (var i = 0; i < 100; i++)
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureAsync());
            Assert.Equal("failed recently", refused.Message);
            // The original failure each time, not a chain of refusals that grows in the log.
            Assert.Same(_failure, refused.InnerException);
        }

        Assert.Equal(1, _attempts);
    }

    [Fact]
    public async Task Callers_during_the_cooldown_do_not_prolong_it()
    {
        await Assert.ThrowsAsync<TimeoutException>(() => EnsureAsync());
        _failure = null;

        for (var waited = TimeSpan.Zero; waited < SetupGate.FailureCooldown; waited += TimeSpan.FromSeconds(10))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureAsync());
            _clock.Now += TimeSpan.FromSeconds(10);
        }

        await EnsureAsync();
        await EnsureAsync();
        Assert.Equal(2, _attempts);
    }

    [Fact]
    public async Task A_caller_that_gives_up_is_not_a_failure_of_the_store()
    {
        using var stop = new CancellationTokenSource();
        _failure = new OperationCanceledException();
        var call = _gate.EnsureAsync(async _ =>
        {
            await stop.CancelAsync();
            throw _failure;
        }, stop.Token);
        await Assert.ThrowsAsync<OperationCanceledException>(() => call);

        _failure = null;
        await EnsureAsync();
    }

    [Fact]
    public async Task After_a_reset_it_is_done_again()
    {
        _failure = null;
        await EnsureAsync();
        _gate.Reset();
        await EnsureAsync();
        await EnsureAsync();
        Assert.Equal(2, _attempts);
    }
}
