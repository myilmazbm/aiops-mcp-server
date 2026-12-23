using System.Net;
using System.Net.Sockets;
using AiOps.Mcp.Inventory;
using AiOps.Mcp.Inventory.Search;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AiOps.Mcp.Tests;

/// <summary>What can be checked without a Qdrant; the lab tests use a real one.</summary>
public class QdrantVectorIndexTests
{
    [Fact]
    public async Task A_server_that_never_answers_does_not_hold_a_call_forever()
    {
        using var listener = Silent();
        var index = CreateIndex(listener);

        await Task.WhenAll(
            EndsAsync(index.SearchAsync([1f], 10, includeLinux: true, CancellationToken.None)),
            EndsAsync(index.UpsertAsync("lnx01", "linux", [1f], "summary", DateTimeOffset.UtcNow, CancellationToken.None)),
            EndsAsync(index.DeleteAsync("lnx01", "linux", CancellationToken.None)));

        static async Task EndsAsync(Task call)
        {
            var error = await Assert.ThrowsAsync<RpcException>(() => call.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(StatusCode.DeadlineExceeded, error.StatusCode);
        }
    }

    [Fact]
    public async Task The_servers_of_a_night_do_not_wait_for_it_one_after_another()
    {
        using var listener = Silent();
        var index = CreateIndex(listener);

        var errors = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Record.ExceptionAsync(
            () => index.UpsertAsync($"srv{i}", null, [1f], "summary", DateTimeOffset.UtcNow, CancellationToken.None))));

        // One finds out; the others are told.
        Assert.IsType<RpcException>(Assert.Single(errors, e => e is not InvalidOperationException));
    }

    /// <summary>The system accepts the connections, and nobody ever reads from them.</summary>
    private static TcpListener Silent()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static QdrantVectorIndex CreateIndex(TcpListener listener) => new(
        Options.Create(new InventoryOptions { QdrantEndpoint = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}" }),
        NullLogger<QdrantVectorIndex>.Instance, callTimeout: TimeSpan.FromMilliseconds(300));
}
