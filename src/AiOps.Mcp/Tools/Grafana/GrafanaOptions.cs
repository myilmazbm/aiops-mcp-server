using AiOps.Mcp.Http;

namespace AiOps.Mcp.Tools.Grafana;

/// <summary>Url is the Grafana root, including a sub-path when Grafana is served under one.</summary>
public sealed class GrafanaOptions : JsonApiOptions
{
    public const string SectionName = "Grafana";
}
