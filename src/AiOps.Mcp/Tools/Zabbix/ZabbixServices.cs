namespace AiOps.Mcp.Tools.Zabbix;

internal static class ZabbixServices
{
    public static IServiceCollection AddZabbix(this IServiceCollection services, IConfiguration configuration)
        => services
            .Configure<ZabbixOptions>(configuration.GetSection(ZabbixOptions.SectionName))
            .AddSingleton<ZabbixApi>();
}
