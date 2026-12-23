using AiOps.Mcp.Inventory.Search;

namespace AiOps.Mcp.Inventory;

internal static class InventoryServices
{
    public static IServiceCollection AddInventory(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<InventoryOptions>(configuration.GetSection(InventoryOptions.SectionName));
        services.AddSingleton<InventoryDatabase>();
        services.AddSingleton<InventoryCollector>();
        services.AddSingleton<IInventoryRepository, SqlInventoryRepository>();
        services.AddSingleton<ILinuxInventoryRepository, SqlLinuxInventoryRepository>();
        services.AddSingleton<LinuxInventorySweep>();
        services.AddHostedService<NightlyInventoryService>();

        // Named client + singleton service (not a typed client): the singleton indexer would
        // otherwise capture one HttpClient/handler for the process lifetime.
        services.AddHttpClient(OpenAiCompatibleEmbeddingClient.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            // The endpoint is unauthenticated plain HTTP; without this cap a hostile/broken
            // response could buffer up to the 2 GiB framework default and OOM the host.
            // A bge-m3 batch is well under 16 MB.
            client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
        });
        services.AddSingleton<IEmbeddingClient, OpenAiCompatibleEmbeddingClient>();
        services.AddSingleton<IVectorIndex, QdrantVectorIndex>();
        services.AddSingleton<IStoredInventory, SqlStoredInventory>();
        if (configuration.GetSection(InventoryOptions.SectionName).Get<InventoryOptions>()?.SearchConfigured == true)
            services.AddSingleton<IInventoryIndexer, QdrantInventoryIndexer>();
        else
            services.AddSingleton<IInventoryIndexer, NoOpInventoryIndexer>();
        return services;
    }
}
