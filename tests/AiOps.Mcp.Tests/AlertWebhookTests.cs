using System.Text;
using AiOps.Mcp.Alerts;
using AiOps.Mcp.Tools.Grafana;
using AiOps.Mcp.Tools.Zabbix;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AiOps.Mcp.Tests;

/// <summary>What all alert webhooks do before they look at the alert.</summary>
public class AlertWebhookTests
{
    private readonly WebhookTestClient _scom = new(ScomWebhookHandler.HandleAsync);

    private static WebhookTestClient ClientFor(string source) => new(source switch
    {
        "zabbix" => ZabbixWebhookHandler.HandleAsync,
        "grafana" => GrafanaWebhookHandler.HandleAsync,
        _ => throw new ArgumentOutOfRangeException(nameof(source)),
    });

    [Fact]
    public async Task A_body_that_is_not_utf8_costs_a_character_and_not_the_alert()
    {
        // Invoke-RestMethod of Windows PowerShell 5.1 without a charset sends Latin-1.
        var (status, _, queued) = await _scom.PostAsync(Encoding.Latin1.GetBytes("""{"alertName":"Bölüm dolu"}"""));

        Assert.Equal(202, status);
        Assert.StartsWith("B\uFFFD", Assert.Single(queued).Name);
    }

    [Fact]
    public async Task A_byte_order_mark_does_not_cost_the_alert()
    {
        // Windows PowerShell 5.1 starts every file it writes as UTF-8 with one.
        var (status, _, queued) = await _scom.PostAsync([.. Encoding.UTF8.GetPreamble(), .. """{"alertName":"Disk full"}"""u8]);

        Assert.Equal(202, status);
        Assert.Equal("Disk full", Assert.Single(queued).Name);
    }

    [Fact]
    public async Task Half_a_surrogate_pair_is_a_bad_request()
    {
        var (status, answer, queued) = await _scom.PostAsync("""{"alertName":"x \ud800"}""");

        Assert.Equal(400, status);
        Assert.Equal("Body is not valid JSON.", answer.GetProperty("error").GetString());
        Assert.Empty(queued);
    }

    [Theory]
    [InlineData("zabbix")]
    [InlineData("grafana")]
    public async Task Every_webhook_checks_sender_size_and_syntax(string source)
    {
        var client = ClientFor(source);
        client.Options.AllowedSourceIps = ["192.0.2.10"];
        client.Options.MaxBodyBytes = 100;

        Assert.Equal(403, (await client.PostAsync("{}", remoteIp: "192.0.2.11")).Status);
        Assert.Equal(413, (await client.PostAsync(new string(' ', 101))).Status);
        Assert.Equal(400, (await client.PostAsync("{")).Status);
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData(null)]
    public async Task What_a_web_page_can_send_without_asking_is_refused(string? contentType)
    {
        Assert.Equal(415, (await ClientFor("zabbix").PostAsync("{}", contentType: contentType)).Status);
        Assert.Equal(415, (await ClientFor("grafana").PostAsync("""{"alerts":[]}""", contentType: contentType)).Status);
        // Channel scripts of SCOM have always been free to send this.
        Assert.Equal(202, (await _scom.PostAsync("""{"alertName":"Disk full"}""", contentType: contentType)).Status);
    }

    [Fact]
    public async Task Json_with_a_charset_is_json()
        => Assert.Equal(202, (await ClientFor("grafana").PostAsync("""{"alerts":[]}""", contentType: "application/json; charset=utf-8")).Status);

    [Theory]
    [InlineData("/webhooks/scom")]
    [InlineData("/webhooks/scom,/webhooks/zabbix", "Zabbix:Url")]
    [InlineData("/webhooks/scom,/webhooks/grafana", "Grafana:Url")]
    [InlineData("/webhooks/scom,/webhooks/zabbix,/webhooks/grafana", "Zabbix:Url", "Grafana:Url")]
    public void An_endpoint_exists_only_for_a_source_whose_tools_are_offered(string expected, params string[] configured)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(configured.ToDictionary(key => key, string? (_) => "https://monitoring.contoso.local"));
        builder.Services.AddZabbix(builder.Configuration).AddGrafana(builder.Configuration);
        builder.Services.AddSingleton<AlertQueue>();
        using var app = builder.Build();

        var paths = app.MapAlertWebhooks();

        Assert.Equal(expected.Split(','), paths);
        Assert.Equal(paths, ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints)
            .Cast<RouteEndpoint>().Select(e => e.RoutePattern.RawText));
    }
}
