using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using AiOps.Mcp.Inventory;
using AiOps.Mcp.Inventory.Search;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Qdrant.Client.Grpc;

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

    [Theory]
    [InlineData(StatusCode.AlreadyExists)]
    [InlineData(StatusCode.InvalidArgument)]
    public async Task Another_host_that_creates_the_collection_first_is_no_failure(StatusCode refusal)
    {
        var asked = 0;
        await using var qdrant = await FakeAsync(path => path switch
        {
            "/qdrant.Collections/CollectionExists" => (StatusCode.OK, new CollectionExistsResponse { Result = new CollectionExists { Exists = ++asked > 1 } }),
            "/qdrant.Collections/Create" => (refusal, null),
            _ => (StatusCode.OK, new PointsOperationResponse { Result = new UpdateResult { Status = UpdateStatus.Completed } }),
        });
        var index = CreateIndex(new Uri(qdrant.Urls.Single()).Port, TimeSpan.FromSeconds(30));

        await index.UpsertAsync("srv1", null, [1f], "summary", DateTimeOffset.UtcNow, CancellationToken.None);
        await index.UpsertAsync("srv2", null, [1f], "summary", DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task A_collection_that_cannot_be_created_is_a_failure()
    {
        await using var qdrant = await FakeAsync(path => path switch
        {
            "/qdrant.Collections/CollectionExists" => (StatusCode.OK, new CollectionExistsResponse { Result = new CollectionExists { Exists = false } }),
            "/qdrant.Collections/Create" => (StatusCode.InvalidArgument, null),
            _ => (StatusCode.OK, new PointsOperationResponse { Result = new UpdateResult { Status = UpdateStatus.Completed } }),
        });
        var index = CreateIndex(new Uri(qdrant.Urls.Single()).Port, TimeSpan.FromSeconds(30));

        var error = await Assert.ThrowsAsync<RpcException>(
            () => index.UpsertAsync("srv1", null, [1f], "summary", DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    /// <summary>Speaks just enough gRPC to give one answer per call.</summary>
    private static async Task<WebApplication> FakeAsync(Func<string, (StatusCode Status, IMessage? Message)> answer)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
        var app = builder.Build();
        app.Run(async context =>
        {
            await context.Request.Body.CopyToAsync(Stream.Null);
            var (status, message) = answer(context.Request.Path);
            context.Response.ContentType = "application/grpc";
            context.Response.DeclareTrailer("grpc-status");
            if (message is not null)
            {
                var body = message.ToByteArray();
                var frame = new byte[5 + body.Length]; // not compressed, then the length
                BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), body.Length);
                body.CopyTo(frame, 5);
                await context.Response.Body.WriteAsync(frame);
            }

            context.Response.AppendTrailer("grpc-status", ((int)status).ToString(CultureInfo.InvariantCulture));
        });
        await app.StartAsync();
        return app;
    }

    /// <summary>The system accepts the connections, and nobody ever reads from them.</summary>
    private static TcpListener Silent()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static QdrantVectorIndex CreateIndex(TcpListener listener)
        => CreateIndex(((IPEndPoint)listener.LocalEndpoint).Port, TimeSpan.FromMilliseconds(300));

    private static QdrantVectorIndex CreateIndex(int port, TimeSpan callTimeout) => new(
        Options.Create(new InventoryOptions { QdrantEndpoint = $"http://127.0.0.1:{port}" }),
        NullLogger<QdrantVectorIndex>.Instance, callTimeout);
}
