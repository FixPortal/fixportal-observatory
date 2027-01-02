using System.Text.Json;
using AiObservatory.Data.Entities;
using AiObservatory.Data.Pricing;
using AiObservatory.Data.Pricing.Catalogs;
using AiObservatory.Data.Repositories;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NodaTime;
using NodaTime.Serialization.SystemTextJson;
using NodaTime.Testing;
using Npgsql;

namespace AiObservatory.Data.Tests.Pricing;

[Trait("Category", "Integration")]
public sealed class UsagePriceResolverTests : IAsyncLifetime
{
    private static readonly LocalDate EffectiveFrom = new(2026, 8, 24);
    private static readonly Instant RetrievedAt = Instant.FromUtc(2026, 8, 24, 12, 0);
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(
        JsonSerializerDefaults.Web
    ).ConfigureForNodaTime(DateTimeZoneProviders.Tzdb);
    private AiObservatoryDbContext _db = null!;
    private PricingSnapshotStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        var baseConnection = Environment.GetEnvironmentVariable("TEST_DB_CONNECTION")
            ?? "Host=localhost;Database=aiobs_test;Username=postgres;Password=postgres";
        var connectionString = new NpgsqlConnectionStringBuilder(baseConnection)
        {
            Database = $"aiobs_test_price_resolver_{Guid.NewGuid():N}",
        }.ConnectionString;
        var options = new DbContextOptionsBuilder<AiObservatoryDbContext>()
            .UseNpgsql(connectionString, npgsql => npgsql.UseNodaTime())
            .Options;
        _db = new AiObservatoryDbContext(options);
        await _db.Database.MigrateAsync(TestContext.Current.CancellationToken);
        _store = new PricingSnapshotStore(_db);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _db.Database.EnsureDeletedAsync();
        }
        finally
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    public void OpenAiCalculatorPricesEveryObservedLaneAndComputesCounterfactualCacheSavings()
    {
        var usage = Event(
            Provider.OpenAI,
            "gpt-5.4-2026-08-24",
            """{"processing":"standard","context":"short","region":"global"}""",
            input: 1_000_000,
            output: 1_000_000,
            cacheRead: 1_000_000,
            cacheWrite: 1_000_000
        );
        var catalog = OpenAiCatalog(
            new OpenAiPriceEntry(
                "gpt-5.4",
                ["gpt-5.4"],
                EffectiveFrom,
                false,
                "standard",
                "short",
                "global",
                2m,
                0.5m,
                10m,
                3m
            )
        );

        var quote = new OpenAiPriceCalculator().Calculate(usage, Json(catalog));

        quote.Should().Be(new UsagePriceQuote(15.5m, 0.5m));
    }

    [Theory]
    [InlineData("processing", "batch")]
    [InlineData("context", "long")]
    [InlineData("region", "us")]
    public void OpenAiCalculatorRequiresAnExactObservedDimensionMatch(string dimension, string wrongValue)
    {
        var dimensions = new Dictionary<string, string>
        {
            ["processing"] = "standard",
            ["context"] = "short",
            ["region"] = "global",
        };
        dimensions[dimension] = wrongValue;
        var usage = Event(Provider.OpenAI, "gpt-5.4", Json(dimensions));

        new OpenAiPriceCalculator().Calculate(usage, Json(OpenAiCatalog())).Should().BeNull();
    }

    [Fact]
    public void OpenAiCalculatorReturnsNullForUnknownModelWithoutFallback()
    {
        var usage = Event(
            Provider.OpenAI,
            "unknown-model",
            """{"processing":"standard","context":"short","region":"global"}"""
        );

        new OpenAiPriceCalculator().Calculate(usage, Json(OpenAiCatalog())).Should().BeNull();
    }

    [Fact]
    public void OpenAiCalculatorReturnsNullWhenAnObservedCacheLaneHasNoRate()
    {
        var usage = Event(
            Provider.OpenAI,
            "gpt-5.4",
            """{"processing":"standard","context":"short","region":"global"}""",
            cacheWrite: 1
        );
        var entry = OpenAiCatalog().Entries.Single() with { CacheWrite = null };

        new OpenAiPriceCalculator().Calculate(usage, Json(OpenAiCatalog(entry))).Should().BeNull();
    }

    [Fact]
    public void AnthropicCalculatorPricesCacheDurationsExactly()
    {
        var usage = Event(
            Provider.Anthropic,
            "claude-sonnet-5",
            """{"service_tier":"standard","speed":"standard","inference_geo":"global","cache_creation":{"ephemeral_5m_input_tokens":1000000,"ephemeral_1h_input_tokens":1000000}}""",
            input: 1_000_000,
            output: 1_000_000,
            cacheRead: 1_000_000,
            cacheWrite: 2_000_000,
            cacheWrite1H: 1_000_000
        );

        var quote = new AnthropicPriceCalculator().Calculate(usage, Json(AnthropicCatalog()));

        quote.Should().Be(new UsagePriceQuote(18.7m, -0.7m));
    }

    [Theory]
    [InlineData("batch", "standard", "global", 6)]
    [InlineData("standard", "fast", "global", 60)]
    [InlineData("standard", "standard", "us", 13.2)]
    public void AnthropicCalculatorAppliesOnlyObservedBatchFastAndGeography(
        string tier,
        string speed,
        string geography,
        double expected
    )
    {
        var usage = Event(
            Provider.Anthropic,
            "claude-sonnet-5",
            $$"""{"service_tier":"{{tier}}","speed":"{{speed}}","inference_geo":"{{geography}}"}""",
            input: 1_000_000,
            output: 1_000_000
        );

        var quote = new AnthropicPriceCalculator().Calculate(usage, Json(AnthropicCatalog()));

        quote!.CostUsd.Should().Be((decimal)expected);
    }

    [Theory]
    [InlineData("batch", "standard", 1.35, 0.65)]
    [InlineData("standard", "fast", 13.5, 6.5)]
    public void AnthropicCalculatorStacksBatchAndFastWithCacheMultipliers(
        string tier,
        string speed,
        double expectedCost,
        double expectedSavings
    )
    {
        var usage = Event(
            Provider.Anthropic,
            "claude-sonnet-5",
            Json(
                new
                {
                    service_tier = tier,
                    speed,
                    inference_geo = "global",
                    cache_creation = new { ephemeral_5m_input_tokens = 1_000_000, ephemeral_1h_input_tokens = 0 },
                }
            ),
            input: 0,
            output: 0,
            cacheRead: 1_000_000,
            cacheWrite: 1_000_000
        );

        var quote = new AnthropicPriceCalculator().Calculate(usage, Json(AnthropicCatalog()));

        quote.Should().Be(new UsagePriceQuote((decimal)expectedCost, (decimal)expectedSavings));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"service_tier\":\"standard\",\"speed\":\"standard\"}")]
    [InlineData("{\"service_tier\":\"standard\",\"speed\":\"standard\",\"inference_geo\":\"not_available\"}")]
    [InlineData(
        "{\"service_tier\":\"standard\",\"speed\":\"fast\",\"inference_geo\":\"global\",\"cache_creation\":{\"ephemeral_5m_input_tokens\":1,\"ephemeral_1h_input_tokens\":0}}"
    )]
    public void AnthropicCalculatorReturnsNullWhenRequiredObservedDimensionsAreMissingOrInconsistent(string raw)
    {
        var usage = Event(
            Provider.Anthropic,
            "claude-sonnet-5",
            raw,
            cacheWrite: raw.Contains("cache_creation", StringComparison.Ordinal) ? 2 : 0
        );

        new AnthropicPriceCalculator().Calculate(usage, Json(AnthropicCatalog())).Should().BeNull();
    }

    [Fact]
    public void AnthropicCalculatorUsesStandardPublicRatesForSparseSubscriptionTelemetry()
    {
        var usage = Event(
            Provider.Anthropic,
            "claude-sonnet-5",
            "{}",
            cacheWrite: 1_000_000,
            costBasis: CostBasis.Notional
        );

        var quote = new AnthropicPriceCalculator().Calculate(usage, Json(AnthropicCatalog()));

        quote.Should().Be(new UsagePriceQuote(14.5m, -0.5m));
    }

    [Theory]
    [InlineData(false, false, 5.14, 0.76)]
    [InlineData(false, true, 3.084, 0.456)]
    [InlineData(true, false, 10.28, 1.52)]
    public void KimiCalculatorKeepsHighSpeedAndEligibleBatchDistinct(
        bool highSpeed,
        bool batch,
        double expectedCost,
        double expectedSavings
    )
    {
        var model = highSpeed ? "kimi-k2.7-code-highspeed" : "kimi-k2.7-code";
        var usage = Event(
            Provider.Moonshot,
            model,
            $$"""{"high_speed":{{highSpeed.ToString().ToLowerInvariant()}},"batch":{{batch.ToString().ToLowerInvariant()}}}""",
            input: 1_000_000,
            output: 1_000_000,
            cacheRead: 1_000_000
        );

        var quote = new KimiPriceCalculator().Calculate(usage, Json(KimiCatalog()));

        quote.Should().Be(new UsagePriceQuote((decimal)expectedCost, (decimal)expectedSavings));
    }

    [Theory]
    [InlineData("kimi-for-coding", "{\"high_speed\":false,\"batch\":false}")]
    [InlineData("kimi-k2.7-code", "{}")]
    [InlineData("kimi-k3", "{\"high_speed\":false,\"batch\":true}")]
    public void KimiCalculatorReturnsNullForGenericModelMissingDimensionsOrIneligibleBatch(string model, string raw)
    {
        new KimiPriceCalculator()
            .Calculate(Event(Provider.Moonshot, model, raw), Json(KimiCatalog()))
            .Should()
            .BeNull();
    }

    [Theory]
    [InlineData("kimi-code/kimi-for-coding", 4.95)]
    [InlineData("kimi-code/k3", 18)]
    [InlineData("kimi-code/k3-256k", 18)]
    public void KimiCalculatorMapsSubscriptionModelIdsToPublishedApiRates(string model, double expectedCost)
    {
        var usage = Event(Provider.Moonshot, model, "{}", costBasis: CostBasis.Notional);

        var quote = new KimiPriceCalculator().Calculate(usage, Json(KimiCatalog()));

        quote!.CostUsd.Should().Be((decimal)expectedCost);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("service", "Changed service")]
    [InlineData("sku_id", "SKU-input-us")]
    [InlineData("region", "europe")]
    [InlineData("modality", "image")]
    [InlineData("tier", "batch")]
    [InlineData("cache_lane", "read")]
    [InlineData("context_threshold", 1L)]
    public void GoogleCalculatorRequiresEveryExactSkuDimension(string? changedDimension, object? wrongValue)
    {
        var dimensions = new Dictionary<string, object?>
        {
            ["service"] = "Gemini Enterprise Agent Platform",
            ["sku_id"] = "sku-input-us",
            ["region"] = "us",
            ["modality"] = "text",
            ["tier"] = "standard",
            ["cache_lane"] = "none",
            ["context_threshold"] = 128_000L,
        };
        if (changedDimension is not null)
        {
            dimensions[changedDimension] = wrongValue;
        }
        var usage = Event(Provider.Google, "gemini-enterprise", Json(dimensions), input: 2_000_000);

        var quote = new GooglePriceCalculator().Calculate(usage, Json(GoogleCatalog()));

        if (changedDimension is null)
        {
            quote.Should().Be(new UsagePriceQuote(2.5m, 0m));
        }
        else
        {
            quote.Should().BeNull();
        }
    }

    // Distinct token counts per lane, so a swapped read/write or input/output mapping changes the figure.
    [Theory]
    [InlineData("text", "none", 2, 0)]
    [InlineData("text", "read", 0.3, 2.7)]
    [InlineData("text", "write", 8.75, -1.75)]
    [InlineData("text-output", "none", 44, 0)]
    public void GoogleCalculatorPricesEachCacheLaneAndTheOutputModality(
        string modality,
        string cacheLane,
        double expectedCost,
        double expectedSavings
    )
    {
        var template = GoogleCatalog().Entries[0];
        GooglePriceEntry Lane(string laneModality, string lane, int nanos) =>
            template with
            {
                SkuId = $"sku-{laneModality}-{lane}",
                SkuName = $"services/test/skus/sku-{laneModality}-{lane}",
                Modality = laneModality,
                CacheLane = lane,
                UnitPriceNanos = nanos,
                Rate = nanos / 1000m,
            };
        var catalog = GoogleCatalog() with
        {
            Entries =
            [
                Lane("text", "none", 1000),
                Lane("text", "read", 100),
                Lane("text", "write", 1250),
                Lane("text-output", "none", 4000),
            ],
        };
        var usage = Event(
            Provider.Google,
            "gemini-enterprise",
            Json(
                new Dictionary<string, object?>
                {
                    ["service"] = "Gemini Enterprise Agent Platform",
                    ["sku_id"] = $"sku-{modality}-{cacheLane}",
                    ["region"] = "us",
                    ["modality"] = modality,
                    ["tier"] = "standard",
                    ["cache_lane"] = cacheLane,
                    ["context_threshold"] = 128_000L,
                }
            ),
            input: 2_000_000,
            output: 11_000_000,
            cacheRead: 3_000_000,
            cacheWrite: 7_000_000
        );

        var quote = new GooglePriceCalculator().Calculate(usage, Json(catalog));

        quote.Should().Be(new UsagePriceQuote((decimal)expectedCost, (decimal)expectedSavings));
    }

    [Fact]
    public async Task ResolverValuesGeminiDeveloperApiInputCacheOutputAndThoughtTokens()
    {
        var usage = Event(
            Provider.Google,
            "gemini-3.1-pro-preview",
            """{"service":"Gemini Developer API","tier":"standard","context":"short"}""",
            input: 1_000_000,
            output: 1_000_000,
            cacheRead: 1_000_000,
            thought: 1_000_000
        );
        var catalog = new GeminiDeveloperPriceCatalog(
            "USD",
            "https://ai.google.dev/gemini-api/docs/pricing",
            RetrievedAt,
            [
                new(
                    "gemini-3.1-pro-preview",
                    ["gemini-3.1-pro-preview"],
                    EffectiveFrom,
                    false,
                    "standard",
                    "short",
                    2m,
                    0.2m,
                    12m
                ),
            ]
        );
        const string evidence = "Gemini Developer API pricing evidence";
        await _store.ActivateAsync(
            new PricingSnapshotCandidate(
                Provider.Google,
                PricingSourceIds.GeminiDeveloperApi,
                RetrievedAt,
                catalog.SourceUrl,
                PricingSnapshotCandidate.ComputeContentHash(evidence, Json(catalog)),
                evidence,
                Json(catalog)
            ),
            TestContext.Current.CancellationToken
        );

        (await Resolver().ResolveAsync(usage, TestContext.Current.CancellationToken))
            .Should()
            .Be(new UsagePriceQuote(26.2m, 1.8m));
    }

    [Fact]
    public async Task ResolverValuesGoogleSubscriptionUsageAtStandardGeminiDeveloperApiRates()
    {
        var usage = Event(
            Provider.Google,
            "gemini-3.1-pro-high",
            "{}",
            input: 1_000_000,
            output: 1_000_000,
            thought: 1_000_000,
            costBasis: CostBasis.Notional
        );
        var catalog = new GeminiDeveloperPriceCatalog(
            "USD",
            "https://ai.google.dev/gemini-api/docs/pricing",
            RetrievedAt,
            [
                new(
                    "gemini-3.1-pro-preview",
                    ["gemini-3.1-pro-preview", "gemini-3.1-pro"],
                    EffectiveFrom,
                    false,
                    "standard",
                    "short",
                    2m,
                    0.2m,
                    12m
                ),
            ]
        );
        const string evidence = "Gemini Developer API pricing evidence";
        await _store.ActivateAsync(
            new PricingSnapshotCandidate(
                Provider.Google,
                PricingSourceIds.GeminiDeveloperApi,
                RetrievedAt,
                catalog.SourceUrl,
                PricingSnapshotCandidate.ComputeContentHash(evidence, Json(catalog)),
                evidence,
                Json(catalog)
            ),
            TestContext.Current.CancellationToken
        );

        var quote = await Resolver().ResolveAsync(usage, TestContext.Current.CancellationToken);

        quote.Should().Be(new UsagePriceQuote(26m, 0m));
    }

    [Fact]
    public async Task ResolverPricesHistoryBeforeTheEarliestAssumedEffectiveWindow()
    {
        // Bundled catalogs stamp effectiveFrom with the fetch date (assumed, not
        // provider-declared), so usage predating the first fetch resolves against the
        // earliest known window instead of becoming unpriceable.
        var ct = TestContext.Current.CancellationToken;
        await _store.ActivateAsync(Candidate(OpenAiCatalog()), ct);
        var resolver = Resolver();
        var dimensions = """{"processing":"standard","context":"short","region":"global"}""";

        var before = await resolver.ResolveAsync(
            Event(Provider.OpenAI, "gpt-5.4", dimensions, occurredOn: EffectiveFrom.PlusDays(-1)),
            ct
        );
        var effective = await resolver.ResolveAsync(
            Event(Provider.OpenAI, "gpt-5.4", dimensions, occurredOn: EffectiveFrom),
            ct
        );

        before!.CostUsd.Should().Be(12m);
        effective!.CostUsd.Should().Be(12m);
    }

    [Fact]
    public async Task ResolverFallsThroughToAnOlderSnapshotWhenTheNewestCannotPriceTheModel()
    {
        // A catalog refresh that retires a model must not make its history unpriceable: the
        // retained snapshot that still carries the model is consulted next.
        var ct = TestContext.Current.CancellationToken;
        await _store.ActivateAsync(Candidate(OpenAiCatalog()), ct);
        var refreshed = new OpenAiPriceCatalog(
            "USD",
            "https://developers.openai.com/api/docs/pricing.md",
            RetrievedAt.Plus(Duration.FromDays(1)),
            [
                new OpenAiPriceEntry(
                    "gpt-6",
                    ["gpt-6"],
                    EffectiveFrom,
                    false,
                    "standard",
                    "short",
                    "global",
                    4m,
                    1m,
                    20m,
                    6m
                ),
            ]
        );
        await _store.ActivateAsync(Candidate(refreshed), ct);
        var usage = Event(
            Provider.OpenAI,
            "gpt-5.4",
            """{"processing":"standard","context":"short","region":"global"}"""
        );

        var quote = await Resolver().ResolveAsync(usage, ct);

        quote!.CostUsd.Should().Be(12m);
    }

    [Theory]
    [InlineData(CostBasis.ListPriceEstimate)]
    [InlineData(CostBasis.Notional)]
    public async Task ResolverDoesNotPriceACacheWriteFromASupersededCatalogWhenTheCurrentOneRefusesIt(CostBasis basis)
    {
        // The current document prices cache writes by duration, so the parser stores no write rate:
        // a positive write is deliberately unpriceable. That is a refusal by a catalog that DOES
        // carry the model, not a catalog that lacks it, so older snapshots must not be consulted.
        var ct = TestContext.Current.CancellationToken;
        var baseEntry = OpenAiCatalog().Entries.Single();
        await _store.ActivateAsync(Candidate(OpenAiCatalog(baseEntry)), ct);
        var current = OpenAiCatalog(baseEntry with { Input = 9m, Output = 30m, CacheWrite = null }) with
        {
            RetrievedAt = RetrievedAt.Plus(Duration.FromDays(1)),
        };
        await _store.ActivateAsync(Candidate(current), ct);
        var resolver = Resolver();
        const string raw = """{"processing":"standard","context":"short","region":"global"}""";

        var writing = await resolver.ResolveWithEvidenceAsync(
            Event(Provider.OpenAI, "gpt-5.4", raw, cacheWrite: 1, costBasis: basis),
            ct
        );
        var writeFree = await resolver.ResolveWithEvidenceAsync(
            Event(Provider.OpenAI, "gpt-5.4", raw, costBasis: basis),
            ct
        );

        writing.Should().BeNull("the superseded catalog's generic write rate must not price this event");
        writeFree!.Quote.CostUsd.Should().Be(39m, "write-free usage still prices from the current catalog");
    }

    [Fact]
    public void ResolverParsesAnAnthropicCatalogOncePerSnapshotContentNotOncePerEvent()
    {
        // Two loads of the same snapshot yield distinct string instances with equal content.
        var content = Json(AnthropicCatalog());
        var first = UsagePriceResolver.ParsedAnthropicCatalog(new PricingSnapshot { NormalizedCatalog = content });
        var second = UsagePriceResolver.ParsedAnthropicCatalog(
            new PricingSnapshot { NormalizedCatalog = new string(content.AsSpan()) }
        );

        second.Should().BeSameAs(first, "a pass over N events must not re-deserialise the same catalog N times");
    }

    [Fact]
    public async Task ResolverFallsThroughToAnOlderSnapshotForANotionalModelRetiredFromTheActiveCatalog()
    {
        var ct = TestContext.Current.CancellationToken;
        var baseEntry = OpenAiCatalog().Entries.Single();
        var mini = baseEntry with { ModelPrefix = "gpt-5.4-mini", Aliases = ["gpt-5.4-mini"] };
        await _store.ActivateAsync(Candidate(OpenAiCatalog(mini)), ct);
        var retained = await _store.GetActiveAsync(PricingSourceIds.OpenAi, ct);
        var current = OpenAiCatalog(baseEntry with { Input = 9m, Output = 30m }) with
        {
            RetrievedAt = RetrievedAt.Plus(Duration.FromDays(1)),
        };
        await _store.ActivateAsync(Candidate(current), ct);
        var resolver = Resolver();
        var missingMini = Event(Provider.OpenAI, "gpt-5.4-mini", "{}", costBasis: CostBasis.Notional);

        var miniApplication = await resolver.ResolveWithEvidenceAsync(missingMini, ct);
        var baseApplication = await resolver.ResolveWithEvidenceAsync(
            Event(Provider.OpenAI, "gpt-5.4", "{}", costBasis: CostBasis.Notional),
            ct
        );
        var zero = await resolver.ResolveWithEvidenceAsync(
            Event(Provider.OpenAI, "gpt-5.4-unknown", "{}", input: 0, output: 0, costBasis: CostBasis.Notional),
            ct
        );

        miniApplication.Should().NotBeNull();
        miniApplication.Quote.CostUsd.Should().Be(12m);
        miniApplication.SnapshotId.Should().Be(retained!.Id);
        miniApplication.RateKey.Should().Be(PricingEvidence.RateKey(mini));
        baseApplication!.Quote.CostUsd.Should().Be(39m);
        baseApplication.SnapshotId.Should().NotBe(retained.Id);
        zero!.Quote.CostUsd.Should().Be(0m);
        zero.RuleDerived.Should().BeTrue();
    }

    [Fact]
    public async Task ResolverPricesNotionalUsageFromTheActiveSnapshotBeforeRetainedOnes()
    {
        // The active catalog prices notional usage; older retained snapshots are only a
        // fall-through for models the active one can no longer price.
        var ct = TestContext.Current.CancellationToken;
        await _store.ActivateAsync(Candidate(OpenAiCatalog()), ct);
        var refreshed = new OpenAiPriceCatalog(
            "USD",
            "https://developers.openai.com/api/docs/pricing.md",
            RetrievedAt.Plus(Duration.FromDays(1)),
            [
                new OpenAiPriceEntry(
                    "gpt-5.4",
                    ["gpt-5.4"],
                    EffectiveFrom,
                    false,
                    "standard",
                    "short",
                    "global",
                    4m,
                    1m,
                    20m,
                    6m
                ),
            ]
        );
        await _store.ActivateAsync(Candidate(refreshed), ct);
        var usage = Event(Provider.OpenAI, "gpt-5.4", "{}", costBasis: CostBasis.Notional);

        var quote = await Resolver().ResolveAsync(usage, ct);

        quote!.CostUsd.Should().Be(24m);
    }

    [Fact]
    public void OpenAiCalculatorDefaultsToTheStandardPublicTierForSparseNotionalTelemetry()
    {
        var usage = Event(Provider.OpenAI, "gpt-5.4", "{}", costBasis: CostBasis.Notional);

        var quote = new OpenAiPriceCalculator().Calculate(usage, Json(OpenAiCatalog()));

        quote.Should().Be(new UsagePriceQuote(12m, 0m));
    }

    [Fact]
    public void KimiCalculatorReturnsNullWhenTheModelSuffixAndHighSpeedFlagConflict()
    {
        // "…-highspeed" in the model id but high_speed:false in the payload: either reading
        // prices the wrong lane, so the event is surfaced as unpriceable instead.
        var usage = Event(Provider.Moonshot, "kimi-k2.7-code-highspeed", """{"high_speed":false,"batch":false}""");

        new KimiPriceCalculator().Calculate(usage, Json(KimiCatalog())).Should().BeNull();
    }

    [Fact]
    public async Task ResolverAppliesCurrentPublishedRatesToEarlierNotionalUsage()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.ActivateAsync(Candidate(OpenAiCatalog()), ct);
        var usage = Event(
            Provider.OpenAI,
            "gpt-5.4",
            """{"processing":"standard","context":"short","region":"global"}""",
            occurredOn: EffectiveFrom.PlusDays(-1),
            costBasis: CostBasis.Notional
        );

        var quote = await Resolver().ResolveAsync(usage, ct);

        quote!.CostUsd.Should().Be(12m);
    }

    [Fact]
    public async Task ResolverRateLimitsTheSameUnknownDimensionDiagnostic()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.ActivateAsync(Candidate(OpenAiCatalog()), ct);
        var logger = new CapturingLogger<UsagePriceResolver>();
        var usage = Event(Provider.OpenAI, "gpt-5.4", "{}");

        (await Resolver(logger).ResolveAsync(usage, ct)).Should().BeNull();
        (await Resolver(logger).ResolveAsync(usage, ct)).Should().BeNull();

        logger.Warnings.Should().ContainSingle().Which.Should().Contain("context,processing,region");
    }

    [Fact]
    public async Task ResolverReturnsAnExactZeroQuoteWithoutCatalogOrPricingDimensions()
    {
        var usage = Event(Provider.OpenAI, "removed-local-snapshot", "{}", input: 0, output: 0);

        var quote = await Resolver().ResolveAsync(usage, TestContext.Current.CancellationToken);

        quote.Should().Be(new UsagePriceQuote(0m, 0m));
    }

    [Fact]
    public async Task ResolverBoundsTheDiagnosticForAnUntrustedLongModelName()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.ActivateAsync(Candidate(OpenAiCatalog()), ct);
        var logger = new CapturingLogger<UsagePriceResolver>();
        var model = $"diagnostic-{Guid.NewGuid():N}-" + new string('x', 10_000) + "\r\nsecret-tail";

        (await Resolver(logger).ResolveAsync(Event(Provider.OpenAI, model, "{}"), ct)).Should().BeNull();

        logger.Warnings.Should().ContainSingle();
        logger.Warnings.Single().Should().Contain(model[..48]);
        logger.Warnings.Single().Should().NotContain("secret-tail");
        logger.Warnings.Single().Length.Should().BeLessThan(512);
    }

    [Theory]
    [InlineData(false, 8.5, 1.5)]
    [InlineData(true, 17, 3)]
    public void XaiCalculatorPricesTheLaneTheRequestDeclaresAndCreditsCacheSavingsAgainstIt(
        bool longContext,
        double expectedCost,
        double expectedSavings
    )
    {
        var usage = Event(
            Provider.Xai,
            "grok-4.6",
            $$"""{"long_context":{{longContext.ToString().ToLowerInvariant()}}}""",
            cacheRead: 1_000_000
        );
        var quote = new XaiPriceCalculator().Calculate(usage, Json(XaiCatalog()));
        quote.Should().Be(new UsagePriceQuote((decimal)expectedCost, (decimal)expectedSavings));
    }

    /// <summary>
    /// The two lanes differ by 2x, and only the source that saw the request knows which one it
    /// took, so a measured event that does not say stays unpriced rather than being guessed.
    /// </summary>
    [Fact]
    public void XaiCalculatorReturnsNullWhenAMeasuredEventDoesNotDeclareItsLane()
    {
        new XaiPriceCalculator().Calculate(Event(Provider.Xai, "grok-4.6", "{}"), Json(XaiCatalog())).Should().BeNull();
    }

    /// <summary>
    /// A notional row is a session aggregate of many requests and can never carry the flag, so
    /// it takes the standard lane — the same treatment Kimi's notional subscription rows get.
    /// </summary>
    [Fact]
    public void XaiCalculatorPricesNotionalAggregatesOnTheStandardLane()
    {
        var usage = Event(Provider.Xai, "grok-4.6", "{}", cacheRead: 1_000_000, costBasis: CostBasis.Notional);
        var quote = new XaiPriceCalculator().Calculate(usage, Json(XaiCatalog()));
        quote!.CostUsd.Should().Be(8.5m);
    }

    /// <summary>
    /// `grok-4.6-build` is what the Grok CLI reports for most of its work and the published
    /// table does not price it. Prefix matching would silently charge it at 4.6's rates.
    /// </summary>
    [Fact]
    public void XaiCalculatorReturnsNullForAModelThePublishedTableDoesNotPrice()
    {
        new XaiPriceCalculator()
            .Calculate(Event(Provider.Xai, "grok-4.6-build", """{"long_context":false}"""), Json(XaiCatalog()))
            .Should()
            .BeNull();
    }

    /// <summary>
    /// xAI bills reasoning as completion tokens and the Grok CLI already counts them inside its
    /// output total, so a source reporting them separately must not be charged for them twice.
    /// </summary>
    [Fact]
    public void XaiCalculatorDoesNotBillReasoningTokensOnTopOfOutput()
    {
        var withReasoning = Event(Provider.Xai, "grok-4.6", """{"long_context":false}""", thought: 500_000);
        var withoutReasoning = Event(Provider.Xai, "grok-4.6", """{"long_context":false}""");
        var quote = new XaiPriceCalculator().Calculate(withReasoning, Json(XaiCatalog()));
        quote.Should().Be(new XaiPriceCalculator().Calculate(withoutReasoning, Json(XaiCatalog())));
    }

    [Theory]
    [InlineData("meta/muse-spark-1.3", 5.65, 1.10)]
    [InlineData("meta/muse-spark-1.3-contributor", 0.302, 0.098)]
    public void MetaCalculatorKeepsTheContributorLaneDistinctFromTheStandardOne(
        string model,
        double expectedCost,
        double expectedSavings
    )
    {
        var usage = Event(Provider.Meta, model, "{}", cacheRead: 1_000_000);
        var quote = new MetaPriceCalculator().Calculate(usage, Json(MetaCatalog()));
        quote.Should().Be(new UsagePriceQuote((decimal)expectedCost, (decimal)expectedSavings));
    }

    [Theory]
    [InlineData("meta/muse-spark-1.3-preview")]
    [InlineData("muse-spark-1.3")]
    public void MetaCalculatorReturnsNullForAModelOpenRouterDoesNotList(string model)
    {
        new MetaPriceCalculator().Calculate(Event(Provider.Meta, model, "{}"), Json(MetaCatalog())).Should().BeNull();
    }

    /// <summary>
    /// An endpoint with no published cache-read rate cannot price cached tokens. Charging them
    /// as input overstates and charging zero understates, so the row stays unpriced.
    /// </summary>
    [Fact]
    public void MetaCalculatorReturnsNullWhenCachedTokensHaveNoPublishedRate()
    {
        var usage = Event(Provider.Meta, "meta/muse-glimmer-30b", "{}", cacheRead: 1_000);
        new MetaPriceCalculator().Calculate(usage, Json(MetaCatalog())).Should().BeNull();
    }

    [Fact]
    public void MetaCalculatorPricesAnEndpointWithoutACacheRateWhenNothingWasCached()
    {
        var usage = Event(Provider.Meta, "meta/muse-glimmer-30b", "{}");
        var quote = new MetaPriceCalculator().Calculate(usage, Json(MetaCatalog()));
        quote!.CostUsd.Should().Be(1.85m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentNotionalMissingBandCannotFallBackToRetainedFlatCatalog(bool prospective)
    {
        await InstallClaudeHistory();
        var usage = ClaudeContextFixture.Event(prospective ? ClaudeContextFixture.Raw(null) : "{}");
        usage.OccurredAt = Instant.FromUtc(2026, 9, 20, 0, 0);
        (await Resolver().ResolveWithEvidenceAsync(usage, TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ClaudeContextFixture.Lower)]
    [InlineData(ClaudeContextFixture.Upper)]
    public async Task CurrentBandedEraCannotUseFlatFallback(string? context)
    {
        var (_, current) = await InstallClaudeHistory();
        var usage = ClaudeContextFixture.Event(ClaudeContextFixture.Raw(context, speed: "fast"));
        // The upper band's fast lane is deliberately unavailable, unlike the retained flat lane.
        var quote = await Resolver().ResolveWithEvidenceAsync(usage, TestContext.Current.CancellationToken);
        if (context != ClaudeContextFixture.Lower)
        {
            quote.Should().BeNull();
            return;
        }
        quote.Should().NotBeNull();
        quote.SnapshotId.Should().Be(current.Id);
        quote.SnapshotHash.Should().Be(current.ContentHash);
        quote.RateKey.Should().Be(PricingEvidence.RateKey(ClaudeContextFixture.Entry(context)));
        quote.Dimensions.Context.Should().Be(context);
        quote.Quote.CostUsd.Should().Be(10m);
        quote.PricingRuleVersion.Should().Be("1");
    }

    [Fact]
    public async Task HistoricalDatedListPriceUsesApplicableFlatEra()
    {
        var (retained, _) = await InstallClaudeHistory();
        var usage = ClaudeContextFixture.Event(
            """{"service_tier":"standard","speed":"standard","inference_geo":"global"}"""
        );
        usage.CostBasis = CostBasis.ListPriceEstimate;
        usage.OccurredAt = Instant.FromUtc(2026, 9, 20, 0, 0);
        var quote = await Resolver().ResolveWithEvidenceAsync(usage, TestContext.Current.CancellationToken);
        quote.Should().NotBeNull();
        quote.SnapshotId.Should().Be(retained.Id);
        quote
            .RateKey.Should()
            .Be(PricingEvidence.RateKey(ClaudeContextFixture.Entry(null) with { EffectiveFrom = new(2026, 9, 1) }));
        quote.Dimensions.Context.Should().BeNull();
        quote.Quote.CostUsd.Should().Be(2m);
        quote.PricingDate.Should().Be(new DateOnly(2026, 9, 20));
    }

    [Theory]
    [InlineData("claude-haiku-5-5", false, false)]
    [InlineData("claude-haiku-5-5-20261022", false, false)]
    [InlineData("claude-haiku-5-5", true, false)]
    [InlineData("claude-haiku-5-5", false, true)]
    public async Task ClaimedHistoricalListPriceUsesExplicitActiveBandHistory(
        string model,
        bool sameCatalog,
        bool cached
    )
    {
        var (retained, current) = await InstallClaudeHistory();
        var flat = ClaudeContextFixture.Entry(null) with { EffectiveFrom = new(2026, 9, 1) };
        if (sameCatalog)
        {
            await _db
                .PricingSnapshots.Where(s => s.Id == current.Id)
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(
                            p => p.NormalizedCatalog,
                            PricingCatalogJson.Serialize(
                                ClaudeContextFixture.Catalog(
                                    flat,
                                    ClaudeContextFixture.Entry(ClaudeContextFixture.Lower),
                                    ClaudeContextFixture.Entry(ClaudeContextFixture.Upper)
                                )
                            )
                        ),
                    TestContext.Current.CancellationToken
                );
        }
        var usage = ClaudeContextFixture.Event(ClaudeContextFixture.Raw(ClaudeContextFixture.Upper));
        usage.Model = model;
        usage.CostBasis = CostBasis.ListPriceEstimate;
        usage.OccurredAt = Instant.FromUtc(2026, 9, 20, 0, 0);
        var resolver = Resolver();
        var quote = cached
            ? await resolver.ResolveWithEvidenceAsync(usage, [], TestContext.Current.CancellationToken)
            : await resolver.ResolveWithEvidenceAsync(usage, TestContext.Current.CancellationToken);
        quote.Should().NotBeNull();
        quote.SnapshotId.Should().Be(sameCatalog ? current.Id : retained.Id);
        quote.SnapshotHash.Should().Be(sameCatalog ? current.ContentHash : retained.ContentHash);
        quote.RateKey.Should().Be(PricingEvidence.RateKey(flat));
        quote.Dimensions.Context.Should().BeNull();
        quote.Quote.CostUsd.Should().Be(2m);
        quote.PricingDate.Should().Be(new DateOnly(2026, 9, 20));
        quote.PricingRuleVersion.Should().Be("1");
        // The same historical date cannot turn a legacy-only calculator into band-history evidence.
        new AnthropicPriceCalculator()
            .CalculateWithEvidence(usage, PricingCatalogJson.Serialize(ClaudeContextFixture.Catalog(flat)))
            .Should()
            .BeNull();
    }

    [Theory]
    [InlineData("claude-haiku-5-5", false, false)]
    [InlineData("claude-haiku-5-5", true, false)]
    [InlineData("claude-haiku-5-5-20261022", false, false)]
    [InlineData("claude-haiku-5-5", false, true)]
    [InlineData("claude-haiku-5-5", true, true)]
    [InlineData("claude-haiku-5-5-20261022", true, true)]
    public async Task HistoricalAdmissionCannotPriceRetainedWrongCanonicalFamily(
        string model,
        bool cached,
        bool correctFallback
    )
    {
        var ct = TestContext.Current.CancellationToken;
        var (retained, _) = await InstallClaudeHistory();
        var flat = ClaudeContextFixture.Entry(null) with { EffectiveFrom = new(2026, 9, 1) };
        var wrong = flat with { ModelPrefix = "claude-haiku-5", Aliases = ["claude-haiku-5-5"], Input = 99m };
        await _db
            .PricingSnapshots.Where(row => row.Id == retained.Id)
            .ExecuteUpdateAsync(
                update =>
                    update.SetProperty(
                        row => row.NormalizedCatalog,
                        PricingCatalogJson.Serialize(ClaudeContextFixture.Catalog(wrong))
                    ),
                ct
            );
        var correct = new PricingSnapshot
        {
            Provider = Provider.Anthropic,
            SourceId = PricingSourceIds.Claude,
            RetrievedAt = Instant.FromUtc(2026, 8, 31, 12, 0),
            IsActive = false,
            ContentHash = new string('c', 64),
            NormalizedCatalog = PricingCatalogJson.Serialize(ClaudeContextFixture.Catalog(flat)),
        };
        if (correctFallback)
        {
            _db.PricingSnapshots.Add(correct);
            await _db.SaveChangesAsync(ct);
        }
        var usage = ClaudeContextFixture.Event(ClaudeContextFixture.Raw(ClaudeContextFixture.Upper));
        usage.Model = model;
        usage.CostBasis = CostBasis.ListPriceEstimate;
        usage.OccurredAt = Instant.FromUtc(2026, 9, 20, 0, 0);
        var resolver = Resolver();
        var quote = cached
            ? await resolver.ResolveWithEvidenceAsync(usage, [], ct)
            : await resolver.ResolveWithEvidenceAsync(usage, ct);
        if (!correctFallback)
        {
            quote.Should().BeNull();
            return;
        }
        quote.Should().NotBeNull();
        quote.SnapshotId.Should().Be(correct.Id);
        quote.SnapshotHash.Should().Be(correct.ContentHash);
        quote.RateKey.Should().Be(PricingEvidence.RateKey(flat));
        quote.RateKey.Should().NotBe(PricingEvidence.RateKey(wrong));
        quote.Quote.CostUsd.Should().Be(2m);
        quote.Dimensions.Context.Should().BeNull();
        quote.PricingDate.Should().Be(new DateOnly(2026, 9, 20));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetainedOrUndeclaredBandHistoryCannotAdmitHistoricalClaim(bool undeclared)
    {
        var (retained, current) = await InstallClaudeHistory();
        var flat = ClaudeContextFixture.Entry(null) with { EffectiveFrom = new(2026, 9, 1) };
        var currentCatalog = undeclared
            ? ClaudeContextFixture.Catalog(
                ClaudeContextFixture.Entry(ClaudeContextFixture.Lower) with
                {
                    EffectiveDateIsProviderDeclared = false,
                },
                ClaudeContextFixture.Entry(ClaudeContextFixture.Upper) with
                {
                    EffectiveDateIsProviderDeclared = false,
                    FastInput = null,
                    FastOutput = null,
                }
            )
            : ClaudeContextFixture.Catalog(flat);
        await _db
            .PricingSnapshots.Where(s => s.Id == current.Id)
            .ExecuteUpdateAsync(
                s => s.SetProperty(p => p.NormalizedCatalog, PricingCatalogJson.Serialize(currentCatalog)),
                TestContext.Current.CancellationToken
            );
        if (!undeclared)
        {
            // Older inactive bands are not permission for an active legacy-only catalog.
            await _db
                .PricingSnapshots.Where(s => s.Id == retained.Id)
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(
                            p => p.NormalizedCatalog,
                            PricingCatalogJson.Serialize(
                                ClaudeContextFixture.Catalog(
                                    flat,
                                    ClaudeContextFixture.Entry(ClaudeContextFixture.Lower),
                                    ClaudeContextFixture.Entry(ClaudeContextFixture.Upper)
                                )
                            )
                        ),
                    TestContext.Current.CancellationToken
                );
        }
        var usage = ClaudeContextFixture.Event(ClaudeContextFixture.Raw(ClaudeContextFixture.Upper, speed: "fast"));
        usage.CostBasis = CostBasis.ListPriceEstimate;
        usage.OccurredAt = Instant.FromUtc(2026, 9, 20, 0, 0);
        (await Resolver().ResolveWithEvidenceAsync(usage, TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Theory]
    [InlineData("claude_prompt_context_version", "2", false)]
    [InlineData("claude_prompt_context_version", "2", true)]
    [InlineData("claude_prompt_context_version", 1, false)]
    [InlineData("claude_prompt_context_basis", "daily_total", false)]
    [InlineData("context", "PROMPT_LE_100000", false)]
    [InlineData("context", null, false)]
    public async Task InvalidHistoricalClaimCannotUseExplicitActiveBandHistory(
        string field,
        object? value,
        bool sameCatalog
    )
    {
        var (_, current) = await InstallClaudeHistory();
        if (sameCatalog)
        {
            await _db
                .PricingSnapshots.Where(s => s.Id == current.Id)
                .ExecuteUpdateAsync(
                    s =>
                        s.SetProperty(
                            p => p.NormalizedCatalog,
                            PricingCatalogJson.Serialize(
                                ClaudeContextFixture.Catalog(
                                    ClaudeContextFixture.Entry(null) with
                                    {
                                        EffectiveFrom = new(2026, 9, 1),
                                    },
                                    ClaudeContextFixture.Entry(ClaudeContextFixture.Lower),
                                    ClaudeContextFixture.Entry(ClaudeContextFixture.Upper)
                                )
                            )
                        ),
                    TestContext.Current.CancellationToken
                );
        }
        var raw = System.Text.Json.Nodes.JsonNode.Parse(ClaudeContextFixture.Raw(ClaudeContextFixture.Lower))!;
        raw[field] = JsonSerializer.SerializeToNode(value);
        var usage = ClaudeContextFixture.Event(raw.ToJsonString());
        usage.CostBasis = CostBasis.ListPriceEstimate;
        usage.OccurredAt = Instant.FromUtc(2026, 9, 20, 0, 0);
        (await Resolver().ResolveWithEvidenceAsync(usage, TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Theory]
    [InlineData(CostBasis.Notional)]
    [InlineData(CostBasis.ListPriceEstimate)]
    public async Task ClaimedBandedValuationCannotUseRetainedFlatWhenSelectedBandLaneIsMissing(CostBasis basis)
    {
        await InstallClaudeHistory();
        var usage = ClaudeContextFixture.Event(ClaudeContextFixture.Raw(ClaudeContextFixture.Upper, speed: "fast"));
        usage.CostBasis = basis;
        if (basis == CostBasis.Notional)
        {
            usage.OccurredAt = Instant.FromUtc(2026, 9, 20, 0, 0);
        }
        (await Resolver().ResolveWithEvidenceAsync(usage, TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ClaudeContextFixture.Lower)]
    public async Task ProspectiveTieredClaimCannotUseOnlyInstalledLegacyFlatCatalog(string? context)
    {
        await InstallClaudeHistory(legacyOnly: true);
        var usage = ClaudeContextFixture.Event(ClaudeContextFixture.Raw(context));
        (await Resolver().ResolveWithEvidenceAsync(usage, TestContext.Current.CancellationToken)).Should().BeNull();
        usage.InputTokens = 0;
        var zero = await Resolver().ResolveWithEvidenceAsync(usage, TestContext.Current.CancellationToken);
        zero!.RuleDerived.Should().BeTrue();
        zero.PricingRuleVersion.Should().Be("1");
        zero.Quote.CostUsd.Should().Be(0m);
    }

    [Fact]
    public async Task CurrentDatedBandedEraCannotFallBackToFlatWhenBandIsMissing()
    {
        await InstallClaudeHistory();
        var usage = ClaudeContextFixture.Event(
            """{"service_tier":"standard","speed":"standard","inference_geo":"global"}"""
        );
        usage.CostBasis = CostBasis.ListPriceEstimate;
        (await Resolver().ResolveWithEvidenceAsync(usage, TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Theory]
    [InlineData("{\"claude_prompt_context_version\":\"2\",\"context\":\"prompt_le_100000\"}")]
    [InlineData("{\"claude_prompt_context_basis\":\"daily_total\",\"context\":\"prompt_le_100000\"}")]
    [InlineData("{\"claude_prompt_context_version\":1,\"context\":\"prompt_le_100000\"}")]
    [InlineData(
        "{\"claude_prompt_context_version\":\"1\",\"claude_prompt_context_basis\":\"deduplicated_message_group\",\"context\":\"PROMPT_LE_100000\"}"
    )]
    public async Task InvalidProspectiveClaimCannotRegainLegacyFlatQuote(string raw)
    {
        await InstallClaudeHistory(legacyOnly: true);
        var usage = ClaudeContextFixture.Event(raw);
        (await Resolver().ResolveWithEvidenceAsync(usage, TestContext.Current.CancellationToken)).Should().BeNull();
        new AnthropicPriceCalculator()
            .CalculateWithEvidence(
                usage,
                PricingCatalogJson.Serialize(ClaudeContextFixture.Catalog(ClaudeContextFixture.Entry(null)))
            )
            .Should()
            .BeNull();
    }

    [Fact]
    public async Task ReviewAdmissionCannotUseBandedCatalogFirstSeenAfterCall()
    {
        var ct = TestContext.Current.CancellationToken;
        await InstallClaudeHistory();
        var usage = ClaudeContextFixture.Event(ClaudeContextFixture.Raw(ClaudeContextFixture.Upper));
        usage.CostBasis = CostBasis.ListPriceEstimate;
        usage.OccurredAt = Instant.FromUtc(2026, 9, 20, 0, 0);
        var resolver = Resolver();
        var cache = new Dictionary<string, List<PricingSnapshot>>();
        (await resolver.ResolveWithEvidenceAsync(usage, cache, ct)).Should().NotBeNull();
        (await resolver.ResolveWithEvidenceAsync(usage, cache, ct, observedByCallDate: true)).Should().BeNull();

        // A flat catalog alone cannot prove the missing input is a prompt band.
        (await resolver.RequiresDatedClaudeContextAsync(usage, cache, ct)).Should().BeFalse();
        var ledger = new ReviewInvocationLedger(_db, new FakeClock(ClaudeContextFixture.Now), resolver);
        var call = new ReviewCall(
            Guid.NewGuid(),
            "history",
            usage.OccurredAt.ToDateTimeOffset(),
            "anthropic",
            "seat",
            "p1",
            "reviewer",
            "subscription",
            "completed",
            [new ReviewModelUsage("claude-haiku-5-5", 1_000_000, 0, 0, 0, 0, ClaudeContextFixture.Upper)]
        );
        await ledger.RecordAsync(call, ct);
        var report = JsonSerializer.SerializeToElement(
            await ledger.ReportAsync(call.RunId, null, usage.OccurredAt, ClaudeContextFixture.Now, ct),
            JsonOptions
        );
        report.GetProperty("knownUsd").ValueKind.Should().Be(JsonValueKind.Null);
        report
            .GetProperty("calls")[0]
            .GetProperty("models")[0]
            .GetProperty("gap")
            .GetString()
            .Should()
            .Be("catalog-postdates-call");
    }

    private async Task<(PricingSnapshot Retained, PricingSnapshot Current)> InstallClaudeHistory(
        bool legacyOnly = false
    )
    {
        var retained = new PricingSnapshot
        {
            Provider = Provider.Anthropic,
            SourceId = PricingSourceIds.Claude,
            RetrievedAt = Instant.FromUtc(2026, 9, 1, 12, 0),
            IsActive = legacyOnly,
            ContentHash = new string('a', 64),
            NormalizedCatalog = PricingCatalogJson.Serialize(
                ClaudeContextFixture.Catalog(
                    ClaudeContextFixture.Entry(null) with
                    {
                        EffectiveFrom = new(2026, 9, 1),
                    }
                ) with
                {
                    RetrievedAt = Instant.FromUtc(2026, 9, 1, 12, 0),
                }
            ),
        };
        var current = new PricingSnapshot
        {
            Provider = Provider.Anthropic,
            SourceId = PricingSourceIds.Claude,
            RetrievedAt = ClaudeContextFixture.Now,
            IsActive = true,
            ContentHash = new string('b', 64),
            NormalizedCatalog = PricingCatalogJson.Serialize(
                ClaudeContextFixture.Catalog(
                    ClaudeContextFixture.Entry(ClaudeContextFixture.Lower),
                    ClaudeContextFixture.Entry(ClaudeContextFixture.Upper) with
                    {
                        FastInput = null,
                        FastOutput = null,
                    }
                )
            ),
        };
        _db.PricingSnapshots.Add(retained);
        if (!legacyOnly)
        {
            _db.PricingSnapshots.Add(current);
        }
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return (retained, current);
    }

    [Fact]
    public async Task ApplicableActiveFlatEraIsNotOverriddenByOlderBandedSnapshot()
    {
        var (retained, current) = await InstallClaudeHistory();
        var flat = PricingCatalogJson.Serialize(ClaudeContextFixture.Catalog(ClaudeContextFixture.Entry(null)));
        await _db
            .PricingSnapshots.Where(s => s.Id == retained.Id)
            .ExecuteUpdateAsync(
                s => s.SetProperty(p => p.NormalizedCatalog, ClaudeContextFixture.Json()),
                TestContext.Current.CancellationToken
            );
        await _db
            .PricingSnapshots.Where(s => s.Id == current.Id)
            .ExecuteUpdateAsync(
                s => s.SetProperty(p => p.NormalizedCatalog, flat),
                TestContext.Current.CancellationToken
            );
        var quote = await Resolver()
            .ResolveWithEvidenceAsync(ClaudeContextFixture.Event("{}"), TestContext.Current.CancellationToken);
        quote.Should().NotBeNull();
        quote.SnapshotId.Should().Be(current.Id);
        quote.RateKey.Should().Be(PricingEvidence.RateKey(ClaudeContextFixture.Entry(null)));
        quote.Dimensions.Context.Should().BeNull();
    }

    private UsagePriceResolver Resolver(ILogger<UsagePriceResolver>? logger = null) =>
        new(
            _store,
            [
                new OpenAiPriceCalculator(),
                new AnthropicPriceCalculator(),
                new KimiPriceCalculator(),
                new GooglePriceCalculator(),
                new XaiPriceCalculator(),
                new MetaPriceCalculator(),
            ],
            logger ?? new CapturingLogger<UsagePriceResolver>()
        );

    private static UsageEvent Event(
        Provider provider,
        string model,
        string raw,
        long input = 1_000_000,
        long output = 1_000_000,
        long cacheRead = 0,
        long cacheWrite = 0,
        long? cacheWrite1H = 0,
        long thought = 0,
        LocalDate? occurredOn = null,
        CostBasis costBasis = CostBasis.ListPriceEstimate
    ) =>
        new()
        {
            Provider = provider,
            Model = model,
            OccurredAt = (occurredOn ?? EffectiveFrom).AtMidnight().InZoneStrictly(DateTimeZone.Utc).ToInstant(),
            InputTokens = input,
            OutputTokens = output,
            CacheReadTokens = cacheRead,
            CacheWriteTokens = cacheWrite,
            CacheWrite1hTokens = cacheWrite1H,
            ThoughtTokens = thought,
            RawPayload = raw,
            CostBasis = costBasis,
        };

    private static XaiPriceCatalog XaiCatalog() =>
        new(
            "USD",
            "https://docs.x.ai/developers/pricing.md",
            RetrievedAt,
            200_000,
            [new XaiPriceEntry("grok-4.6", [], EffectiveFrom, false, 2m, 0.5m, 6m, 4m, 1m, 12m)]
        );

    private static MetaPriceCatalog MetaCatalog() =>
        new(
            "USD",
            "https://openrouter.ai/api/v1/models",
            RetrievedAt,
            [
                new MetaPriceEntry("meta/muse-spark-1.3", EffectiveFrom, false, 1.25m, 4.25m, 0.15m),
                new MetaPriceEntry("meta/muse-spark-1.3-contributor", EffectiveFrom, false, 0.10m, 0.20m, 0.002m),
                new MetaPriceEntry("meta/muse-glimmer-30b", EffectiveFrom, false, 0.35m, 1.50m, null),
            ]
        );

    private static OpenAiPriceCatalog OpenAiCatalog(OpenAiPriceEntry? entry = null) =>
        new(
            "USD",
            "https://developers.openai.com/api/docs/pricing.md",
            RetrievedAt,
            [
                entry
                    ?? new OpenAiPriceEntry(
                        "gpt-5.4",
                        ["gpt-5.4"],
                        EffectiveFrom,
                        false,
                        "standard",
                        "short",
                        "global",
                        2m,
                        0.5m,
                        10m,
                        3m
                    ),
            ]
        );

    private static AnthropicPriceCatalog AnthropicCatalog() =>
        new(
            "USD",
            "https://platform.claude.com/docs/en/about-claude/pricing.md",
            RetrievedAt,
            [
                new AnthropicPriceEntry(
                    "claude-sonnet-5",
                    ["claude-sonnet-5"],
                    EffectiveFrom,
                    false,
                    2m,
                    10m,
                    0.2m,
                    2.5m,
                    4m,
                    1m,
                    5m,
                    10m,
                    50m,
                    1.1m
                ),
            ]
        );

    private static KimiPriceCatalog KimiCatalog() =>
        new(
            "USD",
            "https://platform.kimi.ai/docs/llms.txt",
            RetrievedAt,
            [
                new KimiPriceEntry(
                    "kimi-k2.7-code",
                    ["kimi-k2.7-code"],
                    EffectiveFrom,
                    false,
                    0.19m,
                    0.95m,
                    4m,
                    false,
                    0.6m
                ),
                new KimiPriceEntry(
                    "kimi-k2.7-code-highspeed",
                    ["kimi-k2.7-code-highspeed"],
                    EffectiveFrom,
                    false,
                    0.38m,
                    1.9m,
                    8m,
                    true,
                    null
                ),
                new KimiPriceEntry("kimi-k3", ["kimi-k3"], EffectiveFrom, false, 0.3m, 3m, 15m, false, null),
            ]
        );

    private static GooglePriceCatalog GoogleCatalog() =>
        new(
            "USD",
            "https://cloud.google.com/billing/catalog",
            RetrievedAt,
            [
                new GooglePriceEntry(
                    "Gemini Enterprise Agent Platform",
                    "sku-input-us",
                    "services/test/skus/sku-input-us",
                    "Synthetic input price",
                    ["Gemini Enterprise Agent Platform"],
                    EffectiveFrom,
                    true,
                    EffectiveFrom.AtMidnight().InZoneStrictly(DateTimeZone.Utc).ToInstant(),
                    "us",
                    "REGIONAL",
                    ["us"],
                    ["us"],
                    "text",
                    "standard",
                    "none",
                    128_000,
                    "token",
                    "token",
                    "token",
                    "token",
                    1m,
                    1_000_000m,
                    0m,
                    "USD",
                    0,
                    1250,
                    "PROJECT",
                    "DAILY",
                    1,
                    1m,
                    1.25m
                ),
            ]
        );

    private static PricingSnapshotCandidate Candidate(OpenAiPriceCatalog catalog)
    {
        const string raw = "resolver catalog evidence";
        return new PricingSnapshotCandidate(
            Provider.OpenAI,
            PricingSourceIds.OpenAi,
            catalog.RetrievedAt,
            catalog.SourceUrl,
            PricingSnapshotCandidate.ComputeContentHash(raw, Json(catalog)),
            raw,
            Json(catalog)
        );
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
