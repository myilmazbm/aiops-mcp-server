using AiOps.Mcp.Http;

namespace AiOps.Mcp.Tools.Zabbix;

/// <summary>Url is the frontend root (e.g. https://zabbix.contoso.local or .../zabbix), without api_jsonrpc.php.</summary>
public sealed class ZabbixOptions : JsonApiOptions
{
    public const string SectionName = "Zabbix";
}
