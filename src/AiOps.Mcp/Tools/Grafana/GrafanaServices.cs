namespace AiOps.Mcp.Tools.Grafana;

internal static class GrafanaServices
{
    public static IServiceCollection AddGrafana(this IServiceCollection services, IConfiguration configuration)
        => services.Configure<GrafanaOptions>(configuration.GetSection(GrafanaOptions.SectionName));
}
