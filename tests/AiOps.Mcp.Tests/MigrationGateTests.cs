using AiOps.Mcp.Inventory;
using Xunit;

namespace AiOps.Mcp.Tests;

public class MigrationGateTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 7, 6, 2, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();
    private int _attempts;
    private Exception? _failure = new TimeoutException("no answer");

    private MigrationGate Gate() => new(() =>
    {
        _attempts++;
        if (_failure is not null)
            throw _failure;
    }, _clock);

    [Fact]
    public async Task A_failure_is_not_repeated_for_every_server()
    {
        var gate = Gate();
        await Assert.ThrowsAsync<TimeoutException>(() => gate.EnsureAsync(CancellationToken.None));

        for (var i = 0; i < 100; i++)
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => gate.EnsureAsync(CancellationToken.None));
            // The original failure each time, not a chain of refusals that grows in the log.
            Assert.Same(_failure, refused.InnerException);
        }

        Assert.Equal(1, _attempts);
    }

    [Fact]
    public async Task Callers_during_the_cooldown_do_not_prolong_it()
    {
        var gate = Gate();
        await Assert.ThrowsAsync<TimeoutException>(() => gate.EnsureAsync(CancellationToken.None));
        _failure = null;

        for (var waited = TimeSpan.Zero; waited < MigrationGate.FailureCooldown; waited += TimeSpan.FromSeconds(10))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => gate.EnsureAsync(CancellationToken.None));
            _clock.Now += TimeSpan.FromSeconds(10);
        }

        await gate.EnsureAsync(CancellationToken.None);
        await gate.EnsureAsync(CancellationToken.None);
        Assert.Equal(2, _attempts);
    }
}
