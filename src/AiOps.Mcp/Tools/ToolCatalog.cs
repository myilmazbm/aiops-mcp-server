using System.Reflection;
using AiOps.Mcp.Tools.Grafana;
using AiOps.Mcp.Tools.Linux;
using AiOps.Mcp.Tools.SearchInventory;
using AiOps.Mcp.Tools.Zabbix;
using ModelContextProtocol.Server;

namespace AiOps.Mcp.Tools;

/// <summary>
/// Decides which tool classes are offered to clients. An integration that is not configured is
/// left out: every tool definition costs context on each LLM call, and a tool that can only
/// answer "not configured" invites calls that cannot succeed.
/// </summary>
public static class ToolCatalog
{
    /// <summary>
    /// The variable is typed on purpose. Handed a list type, overload resolution picks the SDK's
    /// generic WithTools&lt;T&gt;(T target), which compiles and registers no tool at all.
    /// </summary>
    public static IMcpServerBuilder WithConfiguredTools(this IMcpServerBuilder builder, IConfiguration configuration)
    {
        IEnumerable<Type> types = For(configuration);
        return builder.WithTools(types);
    }

    public static IReadOnlyList<Type> For(IConfiguration configuration)
    {
        var hidden = new List<string>();
        var linux = configuration.GetSection(LinuxOptions.SectionName).Get<LinuxOptions>() is { Configured: true };
        if (!linux)
            hidden.Add(typeof(LinuxOptions).Namespace!);
        if (configuration.GetSection(ZabbixOptions.SectionName).Get<ZabbixOptions>() is not { Configured: true })
            hidden.Add(typeof(ZabbixOptions).Namespace!);
        if (configuration.GetSection(GrafanaOptions.SectionName).Get<GrafanaOptions>() is not { Configured: true })
            hidden.Add(typeof(GrafanaOptions).Namespace!);

        return typeof(ToolCatalog).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .Where(t => !hidden.Contains(t.Namespace!, StringComparer.Ordinal))
            // Two classes for search_inventory: the description of a tool is fixed, and an
            // installation without Linux servers must not pay for the longer one.
            .Where(t => !linux || t != typeof(SearchInventoryTool))
            .ToList();
    }
}
