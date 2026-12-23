using System.Text;
using AiOps.Mcp.Alerts;

namespace AiOps.Mcp.Tests;

/// <summary>What all alert webhooks do before they look at the alert.</summary>
public class AlertWebhookTests
{
    private readonly WebhookTestClient _scom = new(ScomWebhookHandler.HandleAsync);

    [Fact]
    public async Task A_body_that_is_not_utf8_costs_a_character_and_not_the_alert()
    {
        // Invoke-RestMethod of Windows PowerShell 5.1 without a charset sends Latin-1.
        var (status, _, queued) = await _scom.PostAsync(Encoding.Latin1.GetBytes("""{"alertName":"Bölüm dolu"}"""));

        Assert.Equal(202, status);
        Assert.StartsWith("B\uFFFD", Assert.Single(queued).Name);
    }

    [Fact]
    public async Task Half_a_surrogate_pair_is_a_bad_request()
    {
        var (status, answer, queued) = await _scom.PostAsync("""{"alertName":"x \ud800"}""");

        Assert.Equal(400, status);
        Assert.Equal("Body is not valid JSON.", answer.GetProperty("error").GetString());
        Assert.Empty(queued);
    }
}
