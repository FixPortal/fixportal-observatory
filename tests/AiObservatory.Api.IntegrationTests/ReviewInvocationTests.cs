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
        (
            await client.PostAsJsonAsync(
                "/api/adversarial-review/runs",
                new
                {
                    eventType = "review",
                    runId = run,
                    reviewer = "anthropic",
                    model = "example",
                    role = "reviewer",
                },
                ct
            )
        )
            .StatusCode.Should()
            .Be(HttpStatusCode.Conflict);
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
        var call = new ReviewCall(
            Guid.NewGuid(),
            run,
            Instant.FromUtc(2026, 12, 1, 0, 0).ToDateTimeOffset(),
            "anthropic",
            "editor",
            "adjudication",
            "judge",
            "subscription",
            "completed",
            [new ReviewModelUsage("synthetic-price", 2, 3, 4, 5, 1)],
            BilledUsd: 0m
        );
        (await client.PostAsJsonAsync(Route, call, ct)).IsSuccessStatusCode.Should().BeTrue();
        (await client.GetFromJsonAsync<JsonElement>(query, ct))
            .GetProperty("knownUsd")
            .ValueKind.Should()
            .Be(JsonValueKind.Null);
        await InstallCatalogAsync(scope, FirstCatalog, 1.25m, "fixture", ct);
        var after = await client.GetFromJsonAsync<JsonElement>(query, ct);
        after.GetProperty("subscriptionUsd").GetDecimal().Should().Be(0.0000244m);
        after.GetProperty("subscriptionCalls").GetInt32().Should().Be(1);
        after.GetProperty("knownUsd").GetDecimal().Should().Be(0.0000244m);
        (await db.UsageEvents.CountAsync(ct)).Should().Be(before);

        await CheckContextAndPartialLinesAsync(client, call, ct);
        // A backdated replacement seen after the call cannot evict the then-known quote.
        await InstallCatalogAsync(scope, FirstCatalog + Duration.FromDays(10), 1.50m, "updated", ct);
        // Returning to the first price must preserve the intervening rate.
        var newer = call with
        {
            RunId = run + "-newer",
            InvocationId = Guid.NewGuid(),
            OccurredAt = call.OccurredAt.AddDays(11),
        };
        (await client.PostAsJsonAsync(Route, newer, ct)).IsSuccessStatusCode.Should().BeTrue();
        var revertedAt = FirstCatalog + Duration.FromDays(15);
        await InstallCatalogAsync(scope, revertedAt, 1.25m, "fixture", ct);
        var afterReactivation = await client.GetFromJsonAsync<JsonElement>(
            $"{Route}?runId={newer.RunId}&from=2026-12-01&until=2027-01-01",
            ct
        );
        afterReactivation.GetProperty("knownUsd").GetDecimal().Should().Be(0.0000254m);
        var latest = call with
        {
            RunId = run + "-reverted",
            InvocationId = Guid.NewGuid(),
            OccurredAt = call.OccurredAt.AddDays(16),
        };
        (await client.PostAsJsonAsync(Route, latest, ct)).IsSuccessStatusCode.Should().BeTrue();
        var reverted = await client.GetFromJsonAsync<JsonElement>(
            $"{Route}?runId={latest.RunId}&from=2026-12-01&until=2027-01-01",
            ct
        );
        reverted.GetProperty("knownUsd").GetDecimal().Should().Be(0.0000244m);
        reverted
            .GetProperty("calls")[0]
            .GetProperty("models")[0]
            .GetProperty("catalogObservedAt")
            .GetString()
            .Should()
            .Be(revertedAt.ToString());
        var retained = await client.GetFromJsonAsync<JsonElement>(query, ct);
        retained.GetProperty("knownUsd").GetDecimal().Should().Be(0.0000244m);
        retained
            .GetProperty("calls")[0]
            .GetProperty("models")[0]
            .GetProperty("snapshotId")
            .ToString()
            .Should()
            .Be(after.GetProperty("calls")[0].GetProperty("models")[0].GetProperty("snapshotId").ToString());

        foreach (var phase in new[] { "audit", "verification", "synthesis" })
        {
            var another = call with { InvocationId = Guid.NewGuid(), Phase = phase, Funding = "unknown" };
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

    private static async Task CheckContextAndPartialLinesAsync(HttpClient client, ReviewCall call, CancellationToken ct)
    {
        var run = call.RunId;
        var banded = call with
        {
            RunId = run + "-banded",
            InvocationId = Guid.NewGuid(),
            Models = [call.Models[0] with { Model = "claude-haiku-5-5" }],
        };
        var bandQuery = $"{Route}?runId={banded.RunId}&from=2026-12-01&until=2027-01-01";
        (await client.PostAsJsonAsync(Route, banded, ct)).IsSuccessStatusCode.Should().BeTrue();
        var missingBand = await client.GetFromJsonAsync<JsonElement>(bandQuery, ct);
        missingBand.GetProperty("knownUsd").ValueKind.Should().Be(JsonValueKind.Null);
        missingBand
            .GetProperty("calls")[0]
            .GetProperty("models")[0]
            .GetProperty("gap")
            .GetString()
            .Should()
            .Be("unknown-context-band");
        var generic = banded with
        {
            InvocationId = Guid.NewGuid(),
            RunId = run + "-generic",
            Models = [banded.Models[0] with { Context = "short" }],
        };
        (await client.PostAsJsonAsync(Route, generic, ct)).IsSuccessStatusCode.Should().BeTrue();
        var unqualified = await client.GetFromJsonAsync<JsonElement>(
            $"{Route}?runId={generic.RunId}&from=2026-12-01&until=2027-01-01",
            ct
        );
        unqualified
            .GetProperty("calls")[0]
            .GetProperty("models")[0]
            .GetProperty("gap")
            .GetString()
            .Should()
            .Be("unknown-context-band");
        var qualified = banded with { Models = [banded.Models[0] with { Context = "prompt_le_100000" }] };
        (await client.PostAsJsonAsync(Route, qualified, ct)).IsSuccessStatusCode.Should().BeTrue();
        (await client.GetFromJsonAsync<JsonElement>(bandQuery, ct))
            .GetProperty("knownUsd")
            .GetDecimal()
            .Should()
            .Be(0.0000244m);

        // A missing second rate must leave a visible partial result. A failed
        // attempt can have billed tokens even if the review never completed.
        var multi = call with
        {
            RunId = run + "-partial",
            InvocationId = Guid.NewGuid(),
            Status = "failed",
            Models = [call.Models[0], call.Models[0] with { Model = "missing" }],
        };
        (await client.PostAsJsonAsync(Route, multi, ct)).IsSuccessStatusCode.Should().BeTrue();
        var subset = await client.GetFromJsonAsync<JsonElement>(
            $"{Route}?runId={multi.RunId}&from=2026-12-01&until=2027-01-01",
            ct
        );
        subset.GetProperty("knownUsd").GetDecimal().Should().Be(0.0000244m);
        subset.GetProperty("partialCalls").GetInt32().Should().Be(1);
        subset.GetProperty("subscriptionGaps").GetInt32().Should().Be(1);
        subset
            .GetProperty("calls")[0]
            .GetProperty("models")[1]
            .GetProperty("gap")
            .GetString()
            .Should()
            .Be("no-applicable-rate");
        subset
            .GetProperty("calls")[0]
            .GetProperty("models")[1]
            .GetProperty("apiUsd")
            .ValueKind.Should()
            .Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Only_explicit_developer_service_gets_a_google_developer_quote()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = fixture.Factory.CreateAdminClient();
        using var scope = fixture.Factory.Services.CreateScope();
        var catalog = new GeminiDeveloperPriceCatalog(
            "USD",
            "https://ai.google.dev/gemini-api/docs/pricing",
            FirstCatalog,
            [
                new(
                    "synthetic-gemini",
                    ["synthetic-gemini"],
                    FirstCatalog.InUtc().Date,
                    false,
                    "standard",
                    "short",
                    2m,
                    0.2m,
                    12m
                ),
            ]
        );
        var json = PricingCatalogJson.Serialize(catalog);
        await scope
            .ServiceProvider.GetRequiredService<PricingSnapshotStore>()
            .ActivateAsync(
                new PricingSnapshotCandidate(
                    Provider.Google,
                    PricingSourceIds.GeminiDeveloperApi,
                    FirstCatalog,
                    catalog.SourceUrl,
                    PricingSnapshotCandidate.ComputeContentHash("gemini", json),
                    "gemini",
                    json
                ),
                ct
            );
        var run = $"service-{Guid.NewGuid():N}";
        var call = new ReviewCall(
            Guid.NewGuid(),
            run,
            FirstCatalog.ToDateTimeOffset(),
            "google",
            "a",
            "p1",
            "reviewer",
            "unknown",
            "completed",
            [new("synthetic-gemini", 10, 2, 5, 0, 0, "short")]
        );
        var query = $"{Route}?runId={run}&from=2026-11-30&until=2026-12-01";
        (await client.PostAsJsonAsync(Route, call, ct)).IsSuccessStatusCode.Should().BeTrue();
        (await client.GetFromJsonAsync<JsonElement>(query, ct))
            .GetProperty("knownUsd")
            .ValueKind.Should()
            .Be(JsonValueKind.Null);
        var explicitCall = call with { Service = "gemini-developer-api" };
        (await client.PostAsJsonAsync(Route, explicitCall, ct)).IsSuccessStatusCode.Should().BeTrue();
        var result = await client.GetFromJsonAsync<JsonElement>(query, ct);
        result.GetProperty("knownUsd").GetDecimal().Should().Be(0.000045m);
        result
            .GetProperty("calls")[0]
            .GetProperty("models")[0]
            .GetProperty("sourceId")
            .GetString()
            .Should()
            .Be(PricingSourceIds.GeminiDeveloperApi);
        var missingBand = explicitCall with
        {
            RunId = run + "-unknown",
            InvocationId = Guid.NewGuid(),
            Models = [explicitCall.Models[0] with { Context = null }],
        };
        (await client.PostAsJsonAsync(Route, missingBand, ct)).IsSuccessStatusCode.Should().BeTrue();
        var unpriced = await client.GetFromJsonAsync<JsonElement>(
            $"{Route}?runId={missingBand.RunId}&from=2026-11-30&until=2026-12-01",
            ct
        );
        unpriced
            .GetProperty("calls")[0]
            .GetProperty("models")[0]
            .GetProperty("gap")
            .GetString()
            .Should()
            .Be("unknown-context-band");
        (await client.PostAsJsonAsync(Route, explicitCall with { Vendor = "anthropic" }, ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
    }

    private static readonly Instant FirstCatalog = Instant.FromUtc(2026, 11, 30, 0, 0);

    private static async Task InstallCatalogAsync(
        IServiceScope scope,
        Instant observed,
        decimal writePrice,
        string source,
        CancellationToken ct
    )
    {
        var at = FirstCatalog;
        const string url = "https://platform.claude.com/docs/en/about-claude/pricing.md";
        AnthropicPriceEntry Banded(string band, decimal price) =>
            new(
                "claude-haiku-5-5",
                ["claude-haiku-5-5"],
                at.InUtc().Date,
                false,
                price,
                5m,
                0.1m,
                1.25m,
                2m,
                null,
                null,
                null,
                null,
                null
            )
            {
                Context = band,
            };
        string Catalog(Instant fetched) =>
            PricingCatalogJson.Serialize(
                new AnthropicPriceCatalog(
                    "USD",
                    url,
                    fetched,
                    [
                        Banded("prompt_le_100000", 1m),
                        Banded("prompt_gt_100000", 2m),
                        new AnthropicPriceEntry(
                            "synthetic-price",
                            ["synthetic-price"],
                            at.InUtc().Date,
                            false,
                            1m,
                            5m,
                            0.1m,
                            writePrice,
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
        var json = Catalog(observed);
        await scope
            .ServiceProvider.GetRequiredService<PricingSnapshotStore>()
            .ActivateAsync(
                new PricingSnapshotCandidate(
                    Provider.Anthropic,
                    PricingSourceIds.Claude,
                    observed,
                    url,
                    PricingSnapshotCandidate.ComputeContentHash(source, json),
                    source,
                    json
                ),
                ct
            );
    }

    [Fact]
    public async Task Reservations_survive_delivery_reordering_and_never_masquerade_as_free_calls()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = fixture.Factory.CreateAdminClient();
        var run = $"manifest-{Guid.NewGuid():N}";
        var query = $"{Route}?runId={run}&from=2026-12-01&until=2027-01-01";
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AiObservatoryDbContext>();
        db.AdversarialReviewRuns.Add(
            new AdversarialReviewRun
            {
                RunId = run,
                Reviewer = "anthropic",
                Model = "example",
                ChunkCount = 2,
                RecordedAt = Instant.FromUtc(2026, 12, 1, 0, 0),
            }
        );
        await db.SaveChangesAsync(ct);
        var plan = new ReviewCall(
            Guid.NewGuid(),
            run,
            DateTimeOffset.Parse("2026-12-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
            "anthropic",
            "one",
            "review",
            "reviewer",
            "unknown",
            "planned",
            [],
            Chunk: "C1",
            PlanId: Guid.NewGuid(),
            ExpectedRoles: ["judge", "auditor", "verifier"],
            ExpectedRunRoles: ["synthesizer"],
            PlanSize: 4
        );
        var skip = plan with { InvocationId = Guid.NewGuid(), Phase = "cross", Status = "skipped" };
        var pending = plan with { InvocationId = Guid.NewGuid(), Actor = "two" };
        var result = plan with
        {
            Status = "completed",
            Funding = "subscription",
            BilledUsd = 0m,
            OccurredAt = plan.OccurredAt.AddSeconds(1),
        };
        foreach (var item in new[] { result, plan, skip, pending, skip })
        {
            (await client.PostAsJsonAsync(Route, item, ct)).IsSuccessStatusCode.Should().BeTrue();
        }
        (await client.PostAsJsonAsync(Route, skip with { BilledUsd = 0m }, ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(Route, result with { PlanSize = 1 }, ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.Conflict);
        foreach (var outcome in new[] { "accepted", "refuted", "dropped", "indeterminate" })
        {
            db.AdversarialReviewFindings.Add(
                new AdversarialReviewFinding
                {
                    RunId = run,
                    ChunkId = "C1",
                    FindingId = outcome,
                    Outcome = outcome,
                    RecordedAt = Instant.FromUtc(2026, 12, 1, 0, 0),
                }
            );
        }
        await db.SaveChangesAsync(ct);
        var report = await client.GetFromJsonAsync<JsonElement>(query, ct);
        report.GetProperty("chunkGaps")[0].GetProperty("observed").GetInt32().Should().Be(1);
        report.GetProperty("missingParticipants").GetArrayLength().Should().Be(0);
        report.GetProperty("roleGaps").GetArrayLength().Should().Be(4);
        var hostCalls = new[] { "judge", "auditor", "verifier", "synthesizer" }.Select(role =>
            skip with
            {
                InvocationId = Guid.NewGuid(),
                PlanId = Guid.NewGuid(),
                PlanSize = 1,
                Role = role,
                Vendor = "other",
                Chunk = role == "synthesizer" ? null : "C1",
                ExpectedRoles = null,
                ExpectedRunRoles = null,
                Status = role == "judge" ? "completed" : "skipped",
            }
        );
        foreach (var host in hostCalls)
        {
            (await client.PostAsJsonAsync(Route, host, ct)).IsSuccessStatusCode.Should().BeTrue();
        }
        var selected = await client.GetFromJsonAsync<JsonElement>(query + "&vendor=anthropic", ct);
        selected.GetProperty("roleGaps").GetArrayLength().Should().Be(0);
        selected.GetProperty("calls").GetArrayLength().Should().Be(1);
        var gap = selected.GetProperty("verificationGaps")[0];
        gap.GetProperty("findings").GetInt32().Should().Be(2);
        gap.GetProperty("recorded").GetInt32().Should().Be(0);
        selected.GetProperty("activity").GetProperty("roleExpectations").GetBoolean().Should().BeTrue();
        var verifier = result with
        {
            Vendor = "other",
            Role = "verifier",
            PlanId = Guid.NewGuid(),
            PlanSize = 1,
            ExpectedRoles = null,
            ExpectedRunRoles = null,
            InvocationId = Guid.NewGuid(),
        };
        (await client.PostAsJsonAsync(Route, verifier, ct)).IsSuccessStatusCode.Should().BeTrue();
        (await client.PostAsJsonAsync(Route, verifier, ct)).IsSuccessStatusCode.Should().BeTrue();
        var one = await client.GetFromJsonAsync<JsonElement>(query + "&vendor=anthropic", ct);
        one.GetProperty("verificationGaps")[0].GetProperty("recorded").GetInt32().Should().Be(1);
        (
            await client.PostAsJsonAsync(
                Route,
                verifier with
                {
                    InvocationId = Guid.NewGuid(),
                    PlanId = Guid.NewGuid(),
                },
                ct
            )
        )
            .IsSuccessStatusCode.Should()
            .BeTrue();
        var two = await client.GetFromJsonAsync<JsonElement>(query + "&vendor=anthropic", ct);
        two.GetProperty("verificationGaps").GetArrayLength().Should().Be(0);
        var otherRun = verifier with { RunId = run + "-older", InvocationId = Guid.NewGuid(), PlanId = Guid.NewGuid() };
        (await client.PostAsJsonAsync(Route, otherRun, ct)).IsSuccessStatusCode.Should().BeTrue();
        var mixed = await client.GetFromJsonAsync<JsonElement>($"{Route}?from=2026-12-01&until=2027-01-01", ct);
        mixed.GetProperty("activity").GetProperty("roleExpectations").GetBoolean().Should().BeFalse();
        var counts = report.GetProperty("activity");
        counts.GetProperty("declared").GetInt32().Should().Be(4);
        counts.GetProperty("absent").GetInt32().Should().Be(1);
        counts.GetProperty("pending").GetInt32().Should().Be(1);
        counts.GetProperty("skipped").GetInt32().Should().Be(1);
        report.GetProperty("calls").GetArrayLength().Should().Be(1);
        report.GetProperty("knownUsd").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("terminal-disagreement")]
    public async Task A_session_checkpoint_can_grow_but_a_terminal_measurement_cannot_be_overwritten(string? reason)
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = fixture.Factory.CreateAdminClient();
        var run = $"checkpoint-{Guid.NewGuid():N}";
        var line = new ReviewModelUsage("model", 1, 2, 3, 4, 1);
        var first = new ReviewCall(
            Guid.NewGuid(),
            run,
            DateTimeOffset.UnixEpoch,
            "anthropic",
            "one",
            "review",
            "reviewer",
            "unknown",
            "incomplete",
            [line],
            EvidenceKey: Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
            Reason: "partial-messages"
        );
        var final = first with
        {
            Models = [line with { Model = "corrected", Input = 0, Output = 5 }],
            Status = "completed",
            Reason = reason,
            Vendor = "Anthropic",
        };
        var sends = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.PostAsJsonAsync(Route, first, ct)));
        sends.Should().OnlyContain(x => x.IsSuccessStatusCode);
        var delayed = first with { Models = [], EvidenceKey = null, Reason = "no-terminal" };
        (await client.PostAsJsonAsync(Route, delayed, ct)).IsSuccessStatusCode.Should().BeTrue();
        (await client.PostAsJsonAsync(Route, first with { Models = [line with { Output = 1 }] }, ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.Conflict);
        (await client.PostAsJsonAsync(Route, final with { EvidenceKey = null }, ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.Conflict);
        (await client.PostAsJsonAsync(Route, final with { Models = [] }, ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.Conflict);
        (await client.PostAsJsonAsync(Route, final, ct)).IsSuccessStatusCode.Should().BeTrue();
        (await client.PostAsJsonAsync(Route, first with { Models = [line with { Output = 4 }] }, ct))
            .IsSuccessStatusCode.Should()
            .BeTrue();
        (await client.PostAsJsonAsync(Route, first, ct)).IsSuccessStatusCode.Should().BeTrue();
        (await client.PostAsJsonAsync(Route, final with { Models = [line] }, ct))
            .StatusCode.Should()
            .Be(HttpStatusCode.Conflict);
        var report = await client.GetFromJsonAsync<JsonElement>(
            $"{Route}?runId={run}&from=1970-01-01&until=1970-01-02",
            ct
        );
        var calls = report.GetProperty("calls");
        calls.GetArrayLength().Should().Be(1);
        calls[0].GetProperty("revision").GetInt32().Should().Be(2);
        calls[0].GetProperty("models")[0].GetProperty("output").GetInt32().Should().Be(5);
    }
}
