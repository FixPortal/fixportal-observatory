using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiObservatory.Data.Entities;
using AiObservatory.Data.Pricing.Catalogs;
using Microsoft.Extensions.Logging;

namespace AiObservatory.Data.Pricing;

public sealed class UsagePriceResolver
{
    private const int MaximumWarningKeys = 4096;
    private const int MaximumLoggedModelLength = 160;
    private static readonly object WarningGate = new();
    private static readonly HashSet<(Provider Provider, string ModelFingerprint, string Missing)> Warnings = [];
    private static bool _warningCapLogged;
    private readonly PricingSnapshotStore _store;
    private readonly IReadOnlyDictionary<Provider, IProviderPriceCalculator> _calculators;
    private readonly ILogger<UsagePriceResolver> _logger;

    public UsagePriceResolver(
        PricingSnapshotStore store,
        IEnumerable<IProviderPriceCalculator> calculators,
        ILogger<UsagePriceResolver> logger
    )
    {
        _store = store;
        _calculators = calculators.ToDictionary(calculator => calculator.Provider);
        _logger = logger;
    }

    public Task<UsagePriceQuote?> ResolveAsync(UsageEvent usage, CancellationToken cancellationToken = default) =>
        ResolveAsync(usage, snapshotsBySourceId: null, cancellationToken);

    /// <summary>
    /// As <see cref="ResolveAsync(UsageEvent, CancellationToken)"/>, but resolves the snapshot through
    /// <paramref name="snapshotsBySourceId"/> so a pass over many events does not re-query it per event.
    /// The dictionary belongs to the caller and must not outlive the pass that created it.
    /// </summary>
    internal async Task<UsagePriceQuote?> ResolveAsync(
        UsageEvent usage,
        Dictionary<string, List<PricingSnapshot>>? snapshotsBySourceId,
        CancellationToken cancellationToken
    ) => (await ResolveWithEvidenceAsync(usage, snapshotsBySourceId, cancellationToken))?.Quote;

    public Task<ResolvedPriceApplication?> ResolveWithEvidenceAsync(UsageEvent usage, CancellationToken ct = default) =>
        ResolveWithEvidenceAsync(usage, null, ct);

    internal async Task<ResolvedPriceApplication?> ResolveWithEvidenceAsync(
        UsageEvent usage,
        Dictionary<string, List<PricingSnapshot>>? snapshotsBySourceId,
        CancellationToken cancellationToken,
        bool observedByCallDate = false
    )
    {
        ArgumentNullException.ThrowIfNull(usage);
        if (IsExactZeroUsage(usage))
        {
            return new(
                new UsagePriceQuote(0m, 0m),
                null,
                null,
                "exact-zero",
                PricingEvidence.Dimensions(usage),
                DateOnly.FromDateTime(usage.OccurredAt.ToDateTimeUtc()),
                "1",
                true
            );
        }

        if (!_calculators.TryGetValue(usage.Provider, out var calculator))
        {
            WarnOnce(usage, "calculator");
            return null;
        }

        var snapshots = await _store.GetCoveringSnapshotsAsync(
            usage,
            snapshotsBySourceId,
            cancellationToken,
            observedByCallDate
        );
        if (snapshots.Count == 0)
        {
            WarnOnce(usage, "catalog");
            return null;
        }

        // Anchor Notional admission to the active valuation date before trying any retained
        // catalog. Recomputing this requirement from each old snapshot would reopen flat rates.
        var allowHistoricalFlatClaim = await AllowsHistoricalClaudeFlatQuoteAsync(
            usage,
            observedByCallDate,
            snapshotsBySourceId,
            cancellationToken
        );
        var requiresClaudeContext = RequiresClaudeContext(
            usage,
            snapshots,
            checkProspectiveClaim: !allowHistoricalFlatClaim
        );

        // The active snapshot comes first, but a refresh that retires this model must not make
        // the event unpriceable: fall through to older retained snapshots until one produces a
        // quote.
        foreach (var snapshot in snapshots)
        {
            var quote =
                calculator is AnthropicPriceCalculator anthropic && allowHistoricalFlatClaim
                    ? anthropic.CalculateWithEvidence(usage, snapshot.NormalizedCatalog, allowHistoricalFlatClaim: true)
                    : calculator.CalculateWithEvidence(usage, snapshot.NormalizedCatalog);
            if (
                quote is not null
                && (!requiresClaudeContext || quote.Dimensions.Context is "prompt_le_100000" or "prompt_gt_100000")
            )
            {
                return new(
                    quote.Quote,
                    snapshot.Id,
                    snapshot.ContentHash,
                    quote.RateKey,
                    quote.Dimensions,
                    quote.PricingDate,
                    "1"
                );
            }

            // This snapshot carries the model but refuses the write dimension: stopping here keeps
            // one event from pricing wholly from a superseded catalog, and surfaces the gap.
            if (
                calculator is OpenAiPriceCalculator openAi
                && openAi.RefusesCacheWrite(usage, snapshot.NormalizedCatalog)
            )
            {
                WarnOnce(usage, "cache-write-rate");
                return null;
            }
        }

        WarnOnce(usage, MissingDimensions(usage));
        return null;
    }

    private async Task<bool> AllowsHistoricalClaudeFlatQuoteAsync(
        UsageEvent usage,
        bool observedByCallDate,
        Dictionary<string, List<PricingSnapshot>>? snapshotsBySourceId,
        CancellationToken cancellationToken
    )
    {
        if (usage.Provider != Provider.Anthropic || usage.CostBasis != CostBasis.ListPriceEstimate)
        {
            return false;
        }
        using var evidence = ProviderPricingJson.Evidence(usage.RawPayload);
        if (PricingEvidence.ClaudePromptContext(usage, evidence.RootElement) is null)
        {
            return false;
        }
        // For dated review evidence use the latest observation then known,
        // even if a different catalog has since become active.
        if (observedByCallDate)
        {
            var observed = await _store.ObservedSnapshotsAsync(
                PricingSourceIds.Claude,
                usage.OccurredAt.InUtc().Date,
                snapshotsBySourceId,
                cancellationToken
            );
            return observed.FirstOrDefault() is { Provider: Provider.Anthropic } latest
                && PricingEvidence.AllowsHistoricalClaudeFlatQuote(
                    usage,
                    evidence.RootElement,
                    ParsedAnthropicCatalog(latest),
                    usage.OccurredAt.InUtc().Date
                );
        }
        // Date coverage may exclude the active catalog from the candidate list. Only that
        // active catalog, never an arbitrary retained snapshot, may establish the later band.
        var active =
            snapshotsBySourceId is not null
            && snapshotsBySourceId.TryGetValue(PricingSourceIds.Claude, out var installed)
                ? installed.FirstOrDefault(snapshot => snapshot.IsActive)
                : await _store.GetActiveAsync(PricingSourceIds.Claude, cancellationToken);
        return active is { Provider: Provider.Anthropic, IsActive: true, SourceId: PricingSourceIds.Claude }
            && PricingEvidence.AllowsHistoricalClaudeFlatQuote(
                usage,
                evidence.RootElement,
                ParsedAnthropicCatalog(active),
                usage.OccurredAt.InUtc().Date
            );
    }

    // Parsed once per distinct catalog content rather than once per event: every load of a snapshot
    // yields a fresh string, so the key is the content. Retained catalogs are few; the bound only
    // stops a pathological stream of distinct catalogs from growing the cache without limit.
    private const int MaximumParsedAnthropicCatalogs = 64;
    private static readonly ConcurrentDictionary<string, AnthropicPriceCatalog> ParsedAnthropicCatalogs = new(
        StringComparer.Ordinal
    );

    internal static AnthropicPriceCatalog ParsedAnthropicCatalog(PricingSnapshot snapshot)
    {
        if (ParsedAnthropicCatalogs.Count >= MaximumParsedAnthropicCatalogs)
        {
            ParsedAnthropicCatalogs.Clear();
        }

        return ParsedAnthropicCatalogs.GetOrAdd(snapshot.NormalizedCatalog, static json =>
            PricingCatalogJson.Deserialize<AnthropicPriceCatalog>(json)
        );
    }

    internal async Task<bool> RequiresDatedClaudeContextAsync(
        UsageEvent usage,
        Dictionary<string, List<PricingSnapshot>> snapshotsBySourceId,
        CancellationToken ct
    )
    {
        var covering = await _store.GetCoveringSnapshotsAsync(usage, snapshotsBySourceId, ct, observedByCallDate: true);
        // An admission guard for prospective claims cannot establish that
        // an actual banded price was available on the call date.
        return RequiresClaudeContext(usage, covering, checkProspectiveClaim: false);
    }

    private static bool RequiresClaudeContext(
        UsageEvent usage,
        IReadOnlyList<PricingSnapshot> snapshots,
        bool checkProspectiveClaim
    )
    {
        if (usage.Provider != Provider.Anthropic || usage.Model is null)
        {
            return false;
        }
        var date =
            usage.CostBasis == CostBasis.Notional
                ? snapshots[0].RetrievedAt.InUtc().Date
                : usage.OccurredAt.InUtc().Date;
        using var evidence = ProviderPricingJson.Evidence(usage.RawPayload);
        foreach (var snapshot in snapshots)
        {
            var catalog = ParsedAnthropicCatalog(snapshot);
            if (
                catalog.RequiresPromptContext(usage.Model, date)
                || checkProspectiveClaim
                    && PricingEvidence.RequiresProspectiveClaudePromptContext(
                        usage,
                        evidence.RootElement,
                        catalog,
                        date
                    )
            )
            {
                return true;
            }
            if (catalog.Resolve(usage.Model, date) is not null)
            {
                return false;
            }
        }
        return false;
    }

    private void WarnOnce(UsageEvent usage, string missing)
    {
        var model = usage.Model ?? "<missing>";
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(model)));
        if (TryMarkCapReached())
        {
            _logger.LogWarning(
                "Usage price warning cap of {MaximumWarningKeys} distinct keys reached; further unpriced-model warnings are suppressed.",
                MaximumWarningKeys
            );
            return;
        }

        if (!TryMarkReported(usage.Provider, fingerprint, missing))
        {
            return;
        }

        _logger.LogWarning(
            "No exact {Provider} price for model '{Model}'; missing or unmatched dimensions: {MissingDimensions}.",
            usage.Provider,
            SanitizeModelForLog(model),
            missing
        );
    }

    // The model string is producer-supplied and unbounded: strip line breaks and cap the length
    // before it reaches a log line.
    internal static string SanitizeModelForLog(string model)
    {
        var sanitized = model.Replace('\r', ' ').Replace('\n', ' ');
        return sanitized.Length > MaximumLoggedModelLength ? sanitized[..MaximumLoggedModelLength] + "..." : sanitized;
    }

    private static bool TryMarkReported(Provider provider, string modelFingerprint, string missing)
    {
        lock (WarningGate)
        {
            return Warnings.Count < MaximumWarningKeys && Warnings.Add((provider, modelFingerprint, missing));
        }
    }

    private static bool TryMarkCapReached()
    {
        lock (WarningGate)
        {
            // At the cap new unpriceable models would stop being reported entirely; say so once
            // rather than going silently dark.
            if (Warnings.Count < MaximumWarningKeys || _warningCapLogged)
            {
                return false;
            }

            _warningCapLogged = true;
            return true;
        }
    }

    private static bool IsExactZeroUsage(UsageEvent usage) =>
        usage.InputTokens == 0
        && usage.OutputTokens == 0
        && (usage.CacheReadTokens ?? 0) == 0
        && (usage.CacheWriteTokens ?? 0) == 0
        && (usage.CacheWrite1hTokens ?? 0) == 0
        && (usage.ThoughtTokens ?? 0) == 0;

    private static string MissingDimensions(UsageEvent usage)
    {
        var missing = new List<string>();
        try
        {
            using var evidence = ProviderPricingJson.Evidence(usage.RawPayload);
            var root = evidence.RootElement;
            switch (usage.Provider)
            {
                case Provider.OpenAI:
                    RequireString(root, "processing", missing);
                    RequireString(root, "context", missing);
                    RequireString(root, "region", missing);
                    break;
                case Provider.Anthropic:
                    RequireString(root, "service_tier", missing);
                    RequireString(root, "speed", missing);
                    RequireString(root, "inference_geo", missing);
                    if ((usage.CacheWriteTokens ?? 0) > 0)
                    {
                        RequireNestedInt(root, "cache_creation", "ephemeral_5m_input_tokens", missing);
                        RequireNestedInt(root, "cache_creation", "ephemeral_1h_input_tokens", missing);
                    }
                    break;
                case Provider.Moonshot:
                    RequireBoolean(root, "high_speed", missing);
                    RequireBoolean(root, "batch", missing);
                    break;
                case Provider.Google:
                    RequireGoogleDimensions(root, missing);
                    break;
                case Provider.Xai:
                    RequireBoolean(root, "long_context", missing);
                    break;
                case Provider.Meta:
                    // OpenRouter's rate is fixed by the model id alone, so there is no dimension
                    // to be missing — an unpriced Meta row is always a catalog gap.
                    break;
                case Provider.Zai:
                case Provider.DeepSeek:
                    // Rate is fixed by the model id (and, for DeepSeek, the event timestamp), so
                    // an unpriced row is always a catalog gap.
                    break;
            }
        }
        catch (JsonException)
        {
            missing.Add("raw_payload");
        }

        if (string.IsNullOrWhiteSpace(usage.Model) && usage.Provider != Provider.Google)
        {
            missing.Add("model");
        }

        return missing.Count == 0 ? "catalog-entry" : string.Join(',', missing.Order(StringComparer.Ordinal));
    }

    private static void RequireGoogleDimensions(JsonElement root, ICollection<string> missing)
    {
        RequireString(root, "service", missing);
        if (
            ProviderPricingJson.TryString(root, "service", out var service)
            && service.Equals("Gemini Developer API", StringComparison.OrdinalIgnoreCase)
        )
        {
            RequireString(root, "tier", missing);
            RequireString(root, "context", missing);
            return;
        }

        foreach (var dimension in new[] { "sku_id", "region", "modality", "tier", "cache_lane" })
        {
            RequireString(root, dimension, missing);
        }
        if (!ProviderPricingJson.TryInt64(root, "context_threshold", out _))
        {
            missing.Add("context_threshold");
        }
    }

    private static void RequireString(JsonElement root, string name, ICollection<string> missing)
    {
        if (!ProviderPricingJson.TryString(root, name, out _))
        {
            missing.Add(name);
        }
    }

    private static void RequireBoolean(JsonElement root, string name, ICollection<string> missing)
    {
        if (!ProviderPricingJson.TryBoolean(root, name, out _))
        {
            missing.Add(name);
        }
    }

    private static void RequireNestedInt(JsonElement root, string parent, string name, ICollection<string> missing)
    {
        if (!ProviderPricingJson.TryNestedInt64(root, parent, name, out _))
        {
            missing.Add($"{parent}.{name}");
        }
    }
}
