using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AiObservatory.Data;
using AiObservatory.Data.Entities;
using AiObservatory.Data.Pricing;
using AiObservatory.Data.Pricing.Catalogs;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NodaTime;

namespace AiObservatory.Api.IntegrationTests;

[Trait("Category", "Integration")]
[Collection("FixedClockApiFactory")]
public class ReviewInvocationTests(FixedClockApiFactory fixture)
{
    private const string Route = "/api/adversarial-review/invocations";

    private static object Call(string run, Guid id, string role, string phase, bool measured, string? key = null) =>
        new
        {
            runId = run,
            invocationId = id,
            vendor = "anthropic",
            actor = "one",
            phase,
            role,
            chunk = "C1",
            occurredAt = "2026-12-01T00:00:00Z",
            funding = "subscription",
            status = measured ? "completed" : "incomplete",
            billedUsd = 0m,
            clientUsd = measured ? 12m : (decimal?)null,
            evidenceKey = key,
            models = measured
                ? new object[]
                {
                    new
                    {
                        model = "future-model",
                        input = 1,
                        output = 10,
                        read = 0,
                        write = 0,
                        write1h = 0,
                    },
                }
                : Array.Empty<object>(),
        };

    [Fact]
    public async Task Multiple_calls_are_distinct_but_replay_and_upgrades_do_not_add_cost()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = fixture.Factory.CreateAdminClient();
        string run = $"inv-{Guid.NewGuid():N}";
        var id = Guid.NewGuid();
        var key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var missing = Call(run, id, "reviewer", "review", false);
        var measured = Call(run, id, "reviewer", "review", true, key);
        foreach (
            var call in new[]
            {
                missing,
                measured,
                measured,
                missing,
                Call(run, Guid.NewGuid(), "judge", "audit", true),
                Call(run, Guid.NewGuid(), "verifier", "verification", true),
                Call(run, Guid.NewGuid(), "verifier", "verification", false),
                Call(run, Guid.NewGuid(), "synthesizer", "synthesis", true),
            }
        )
        {
            (await client.PostAsJsonAsync(Route, call, ct)).IsSuccessStatusCode.Should().BeTrue();
        }
        (await client.PostAsJsonAsync(Route, Call(run, Guid.NewGuid(), "reviewer", "review", true, key), ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.Conflict);
        var query = $"{Route}?runId={run}&from=2026-12-01&until=2027-01-01";
        var result = await client.GetFromJsonAsync<JsonElement>(query, ct);
        result.GetProperty("calls").GetArrayLength().Should().Be(5);
        result.GetProperty("unknownCalls").GetInt32().Should().Be(5);
        result.GetProperty("knownUsd").ValueKind.Should().Be(JsonValueKind.Null);
        var corrected = result
            .GetProperty("calls")
            .EnumerateArray()
            .Single(x => x.GetProperty("invocationId").GetGuid() == id);
        corrected.GetProperty("revision").GetInt32().Should().Be(2);
        corrected.GetProperty("billedUsd").GetDecimal().Should().Be(0m);
        corrected.GetProperty("clientUsd").GetDecimal().Should().Be(12m);
        var before = await client.GetFromJsonAsync<JsonElement>(
            $"{Route}?runId={run}&from=2026-11-01&until=2026-12-01",
            ct
        );
        before.GetProperty("calls").GetArrayLength().Should().Be(0);
        (await client.DeleteAsync($"/api/adversarial-review/runs/{run}", ct)).IsSuccessStatusCode.Should().BeTrue();
        (await client.PostAsJsonAsync(Route, measured, ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task New_catalog_prices_counters_without_inserting_general_usage_or_changing_billed_zero()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = fixture.Factory.CreateAdminClient();
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AiObservatoryDbContext>();
        var before = await db.UsageEvents.CountAsync(ct);
        var run = $"price-{Guid.NewGuid():N}";
        var query = $"{Route}?runId={run}&from=2026-12-01&until=2027-01-01";
        var call = new
        {
            runId = run,
            invocationId = Guid.NewGuid(),
            vendor = "anthropic",
            actor = "editor",
            role = "judge",
            phase = "adjudication",
            status = "completed",
            funding = "subscription",
            billedUsd = 0,
            occurredAt = "2026-12-01T00:00:00Z",
            models = new[]
            {
                new
                {
                    model = "synthetic-price",
                    input = 2,
                    output = 3,
                    read = 4,
                    write = 5,
                    write1h = 1,
                },
            },
        };
        (await client.PostAsJsonAsync(Route, call, ct)).IsSuccessStatusCode.Should().BeTrue();
        (await client.GetFromJsonAsync<JsonElement>(query, ct))
            .GetProperty("knownUsd")
            .ValueKind.Should()
            .Be(JsonValueKind.Null);
        var at = Instant.FromUtc(2026, 11, 30, 0, 0);
        const string url = "https://platform.claude.com/docs/en/about-claude/pricing.md";
        var json = PricingCatalogJson.Serialize(
            new AnthropicPriceCatalog(
                "USD",
                url,
                at,
                [
                    new AnthropicPriceEntry(
                        "synthetic-price",
                        ["synthetic-price"],
                        at.InUtc().Date,
                        false,
                        1m,
                        5m,
                        0.1m,
                        1.25m,
                        2m,
                        null,
                        null,
                        null,
                        null,
                        null
                    ),
                ]
            )
        );
        await scope
            .ServiceProvider.GetRequiredService<PricingSnapshotStore>()
            .ActivateAsync(
                new PricingSnapshotCandidate(
                    Provider.Anthropic,
                    PricingSourceIds.Claude,
                    at,
                    url,
                    PricingSnapshotCandidate.ComputeContentHash("fixture", json),
                    "fixture",
                    json
                ),
                ct
            );
        var after = await client.GetFromJsonAsync<JsonElement>(query, ct);
        after.GetProperty("subscriptionUsd").GetDecimal().Should().Be(0.0000244m);
        after.GetProperty("subscriptionCalls").GetInt32().Should().Be(1);
        after.GetProperty("knownUsd").GetDecimal().Should().Be(0.0000244m);
        (await db.UsageEvents.CountAsync(ct)).Should().Be(before);

        // A missing second rate must leave a visible partial result. A failed
        // attempt can have billed tokens even if the review never completed.
        var multi = call with
        {
            runId = run + "-partial",
            invocationId = Guid.NewGuid(),
            status = "failed",
            models = [call.models[0], call.models[0] with { model = "missing" }],
        };
        (await client.PostAsJsonAsync(Route, multi, ct)).IsSuccessStatusCode.Should().BeTrue();
        var subset = await client.GetFromJsonAsync<JsonElement>(
            $"{Route}?runId={multi.runId}&from=2026-12-01&until=2027-01-01",
            ct
        );
        subset.GetProperty("knownUsd").GetDecimal().Should().Be(0.0000244m);
        subset.GetProperty("partialCalls").GetInt32().Should().Be(1);
        subset.GetProperty("subscriptionGaps").GetInt32().Should().Be(1);
        subset
            .GetProperty("calls")[0]
            .GetProperty("models")[1]
            .GetProperty("apiUsd")
            .ValueKind.Should()
            .Be(JsonValueKind.Null);

        foreach (var phase in new[] { "audit", "verification", "synthesis" })
        {
            var another = call with { invocationId = Guid.NewGuid(), phase = phase, funding = "unknown" };
            (await client.PostAsJsonAsync(Route, another, ct)).IsSuccessStatusCode.Should().BeTrue();
        }
        var combined = await client.GetFromJsonAsync<JsonElement>(query + "&vendor=Anthropic", ct);
        combined.GetProperty("unknownFunding").GetInt32().Should().Be(3);
        combined.GetProperty("subscriptionUsd").GetDecimal().Should().Be(0.0000244m);
        combined.GetProperty("knownUsd").GetDecimal().Should().Be(0.0000976m);
        (await client.GetFromJsonAsync<JsonElement>(query + "&vendor=other", ct))
            .GetProperty("knownUsd")
            .ValueKind.Should()
            .Be(JsonValueKind.Null);
    }
}
