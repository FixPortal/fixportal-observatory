using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AiObservatory.Api.Services.Intelligence;
using AiObservatory.Data;
using AiObservatory.Data.Entities;
using AwesomeAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NodaTime;

namespace AiObservatory.Api.IntegrationTests;

/// <summary>POST /api/insights/{id}/explain, driven through the real Anthropic SDK over a stubbed channel.</summary>
[Trait("Category", "Integration")]
[Collection("ApiFactory")]
public class InsightExplainWafTests(AiObservatoryApiFactory factory)
{
    private const string Explanation =
        """{"id":"msg_1","type":"message","role":"assistant","model":"claude-sonnet-4-6","content":[{"type":"text","text":"Do this."}],"stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1}}""";

    [Theory]
    [InlineData(HttpStatusCode.OK, Explanation, HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.InternalServerError, """{"type":"error"}""", HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"type":"error"}""", HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.OK, """{"content":[]}""", HttpStatusCode.BadGateway)]
    public async Task A_provider_failure_is_a_502_not_an_unhandled_error(
        HttpStatusCode providerStatus,
        string providerBody,
        HttpStatusCode expected
    )
    {
        var ct = TestContext.Current.CancellationToken;
        var insight = new Insight
        {
            InsightType = InsightType.Recommendation,
            Title = "title",
            Body = "body",
            Data = "{}",
            GeneratedAt = Instant.FromUtc(2026, 1, 2, 3, 4),
            PeriodStart = new LocalDate(2026, 1, 1),
            PeriodEnd = new LocalDate(2026, 1, 1),
        };
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AiObservatoryDbContext>();
            db.Insights.Add(insight);
            await db.SaveChangesAsync(ct);
        }
        using var provider = new HttpClient(new Canned(providerStatus, providerBody));
        await using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddSingleton(
                    new AnthropicIntelligenceClient(
                        new ConfigurationBuilder()
                            .AddInMemoryCollection([new("ANTHROPIC_API_KEY", "synthetic-key")])
                            .Build(),
                        NullLogger<AnthropicIntelligenceClient>.Instance,
                        provider
                    )
                )
            )
        );
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Observatory-Key", AiObservatoryApiFactory.AdminKey);

        using var response = await client.PostAsync($"/api/insights/{insight.Id}/explain", null, ct);

        response.StatusCode.Should().Be(expected);
        if (expected == HttpStatusCode.OK)
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            body.GetProperty("explanation").GetString().Should().Be("Do this.");
        }
    }

    private sealed class Canned(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
            );
    }
}
