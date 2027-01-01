using System.Text.Json;
using AiObservatory.Data.Entities;
using AiObservatory.Data.Pricing;
using Microsoft.EntityFrameworkCore;
using NodaTime;

namespace AiObservatory.Data.Repositories;

public sealed class ReviewInvocationLedger(AiObservatoryDbContext db, IClock clock, UsagePriceResolver prices)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<int?> RecordAsync(ReviewCall call, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Same lock as run deletion. Keep the evidence lookup and the version insert atomic.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtext('adversarial-review-findings'))",
            ct
        );
        if (await db.DeletedReviews.AnyAsync(x => x.RunId == call.RunId, ct))
        {
            return null;
        }
        var rows = db.ReviewInvocations.AsNoTracking();
        if (
            call.EvidenceKey != null
            && await rows.AnyAsync(r => r.EvidenceKey == call.EvidenceKey && r.InvocationId != call.InvocationId, ct)
        )
        {
            return null;
        }
        var prior = await rows.Where(r => r.InvocationId == call.InvocationId)
            .OrderByDescending(r => r.Revision)
            .FirstOrDefaultAsync(ct);
        var payload = JsonSerializer.Serialize(call, Json);
        if (prior != null)
        {
            if (
                prior.Payload == payload
                || await rows.AnyAsync(x => x.InvocationId == call.InvocationId && x.Payload == payload, ct)
            )
            {
                return prior.Revision;
            }
            if (!CanUpgrade(Read(prior), call))
            {
                return null;
            }
        }
        var version = new ReviewInvocation
        {
            InvocationId = call.InvocationId,
            Revision = (prior?.Revision ?? 0) + 1,
            RunId = call.RunId,
            Vendor = call.Vendor.ToLowerInvariant(),
            EvidenceKey = prior != null && Read(prior).EvidenceKey != null ? null : call.EvidenceKey,
            OccurredAt = Instant.FromDateTimeOffset(call.OccurredAt),
            ObservedAt = clock.GetCurrentInstant(),
            Payload = payload,
        };
        db.ReviewInvocations.Add(version);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return version.Revision;
    }

    private static ReviewCall Read(ReviewInvocation row) => JsonSerializer.Deserialize<ReviewCall>(row.Payload, Json)!;

    // Append an enrichment only. Replacing measured counters needs human resolution.
    private static bool CanUpgrade(ReviewCall old, ReviewCall next) =>
        old.Producer == next.Producer
        && old.RunId == next.RunId
        && old.OccurredAt == next.OccurredAt
        && old.Role == next.Role
        && old.Actor == next.Actor
        && old.Phase == next.Phase
        && old.Chunk == next.Chunk
        && old.Vendor == next.Vendor
        && (old.Funding == "unknown" || old.Funding == next.Funding)
        && (old.Status == "incomplete" || old.Status == next.Status)
        && (old.EvidenceKey == null || old.EvidenceKey == next.EvidenceKey)
        && (old.BilledUsd == null || old.BilledUsd == next.BilledUsd)
        && (old.ProviderUsd == null || old.ProviderUsd == next.ProviderUsd)
        && (old.ClientUsd == null || old.ClientUsd == next.ClientUsd)
        && (old.Models.Length == 0 || old.Models.SequenceEqual(next.Models))
        && (old.Models.Length == 0 || old.Reason == next.Reason)
        && (old.HeuristicUsd == null || old.HeuristicUsd == next.HeuristicUsd);

    public async Task<object> ReportAsync(
        string? runId,
        string? vendor,
        Instant from,
        Instant until,
        CancellationToken ct
    )
    {
        var rows = await db
            .ReviewInvocations.AsNoTracking()
            .Where(r =>
                (runId == null || r.RunId == runId)
                && (vendor == null || r.Vendor == vendor)
                && r.OccurredAt >= from
                && r.OccurredAt < until
                && !db.ReviewInvocations.Any(x => x.InvocationId == r.InvocationId && x.Revision > r.Revision)
            )
            .OrderBy(r => r.OccurredAt)
            .ThenBy(r => r.InvocationId)
            .ToListAsync(ct);
        var snapshots = new Dictionary<string, List<PricingSnapshot>>(StringComparer.Ordinal);
        var calls = new List<object>();
        var legacy = await db
            .AdversarialReviewRuns.AsNoTracking()
            .Where(r =>
                (runId == null || r.RunId == runId)
                && (vendor == null || r.Reviewer == vendor)
                && r.RecordedAt >= from
                && r.RecordedAt < until
            )
            .Select(r => new
            {
                r.RunId,
                r.Reviewer,
                r.Role,
                r.CostUnknown,
            })
            .ToListAsync(ct);
        var current = rows.Select(r => (Row: r, Call: Read(r))).ToList();
        var observed = current.Select(r => (r.Row.RunId, r.Row.Vendor, r.Call.Role)).ToHashSet();
        var missingParticipants = legacy.Where(r => !observed.Contains((r.RunId, r.Reviewer, r.Role))).ToList();
        var amounts = new List<(string Funding, decimal? Amount, bool Partial)>();
        foreach (var (row, call) in current)
        {
            var (view, subtotal, isPartial) = await DescribeAsync(row, call, snapshots, ct);
            calls.Add(view);
            amounts.Add((call.Funding, subtotal, isPartial));
        }
        var subscriptions = amounts.Where(x => x.Funding == "subscription").ToList();
        return new
        {
            participantRows = legacy.Count,
            missingParticipants,
            knownUsd = KnownSum(amounts.Select(x => x.Amount)),
            subscriptionUsd = KnownSum(subscriptions.Select(x => x.Amount)),
            subscriptionCalls = subscriptions.Count,
            subscriptionGaps = subscriptions.Count(x => x.Partial || x.Amount == null),
            unknownFunding = amounts.Count(x => x.Funding == "unknown"),
            unknownCalls = amounts.Count(x => x.Amount == null),
            partialCalls = amounts.Count(x => x.Partial),
            calls,
        };
    }

    // LINQ Sum would turn an entirely unpriced selection into a measured zero.
    private static decimal? KnownSum(IEnumerable<decimal?> amounts) =>
        amounts.Aggregate((decimal?)null, (sum, amount) => amount == null ? sum : (sum ?? 0) + amount);

    private async Task<(object View, decimal? Amount, bool Partial)> DescribeAsync(
        ReviewInvocation row,
        ReviewCall c,
        Dictionary<string, List<PricingSnapshot>> snapshots,
        CancellationToken ct
    )
    {
        var lines = new List<object>();
        decimal? subtotal = null;
        int priced = 0;
        foreach (var m in c.Models)
        {
            var quote = await QuoteAsync(c, m, snapshots, ct);
            // A later first observation is not evidence of the price on the call date.
            var catalog =
                quote == null
                    ? null
                    : snapshots.Values.SelectMany(group => group).FirstOrDefault(x => x.Id == quote.SnapshotId);
            if (catalog != null && catalog.RetrievedAt.InUtc().Date > row.OccurredAt.InUtc().Date)
            {
                quote = null;
            }
            if (quote != null)
            {
                subtotal = (subtotal ?? 0) + quote.Quote.CostUsd;
                priced++;
            }
            lines.Add(
                new
                {
                    m.Model,
                    m.Input,
                    m.Output,
                    m.Read,
                    m.Write,
                    write1h = m.HourlyWrites,
                    m.Context,
                    apiUsd = quote?.Quote.CostUsd,
                    catalogObservedAt = catalog?.RetrievedAt.ToString(),
                    quote?.SnapshotId,
                    quote?.PricingDate,
                    quote?.RateKey,
                    gap = quote != null ? null : Gap(c, m),
                }
            );
        }
        var view = new
        {
            c.InvocationId,
            c.Producer,
            c.RunId,
            c.Actor,
            c.Chunk,
            c.Phase,
            c.Role,
            c.Vendor,
            c.Status,
            c.Funding,
            c.Reason,
            c.OccurredAt,
            row.Revision,
            observedAt = row.ObservedAt.ToString(),
            c.BilledUsd,
            c.ProviderUsd,
            c.ClientUsd,
            c.HeuristicUsd,
            models = lines,
            knownUsd = subtotal,
        };

        return (
            view,
            subtotal,
            subtotal != null && (priced < c.Models.Length || c.Status is "failed" or "incomplete" || c.Reason != null)
        );
    }

    private static string Gap(ReviewCall c, ReviewModelUsage m)
    {
        if (m.Input == null || m.Output == null || m.Read == null || m.Write == null)
        {
            return "missing-counters";
        }
        if (m.Context == null && c.Vendor.Equals("OpenAI", StringComparison.OrdinalIgnoreCase))
        {
            return "unknown-context-band";
        }
        return m.Write > 0 && m.HourlyWrites == null ? "unknown-write-duration" : "no-applicable-rate";
    }

    private Task<ResolvedPriceApplication?> QuoteAsync(
        ReviewCall c,
        ReviewModelUsage m,
        Dictionary<string, List<PricingSnapshot>> snapshots,
        CancellationToken ct
    )
    {
        if (
            !Enum.TryParse<Provider>(c.Vendor, true, out var vendor)
            || !Enum.IsDefined(vendor)
            || vendor == Provider.OpenAI && m.Context == null
            || m.Input == null
            || m.Output == null
            || m.Read == null
            || m.Write == null
            || m.Write > 0 && m.HourlyWrites == null
        )
        {
            return Task.FromResult<ResolvedPriceApplication?>(null);
        }

        // The comparison is a standard global token quote. No inference of actual billing,
        // no prompt-band assertion from cumulative counters and no UsageEvents insert.
        var usage = new UsageEvent
        {
            Provider = vendor,
            Model = m.Model,
            CostBasis = CostBasis.ListPriceEstimate,
            SourceKind = SourceKind.LocalTelemetry,
            OccurredAt = Instant.FromDateTimeOffset(c.OccurredAt),
            InputTokens = m.Input.Value,
            OutputTokens = m.Output.Value,
            CacheReadTokens = m.Read,
            CacheWriteTokens = m.Write,
            CacheWrite1hTokens = m.HourlyWrites,
            RawPayload = JsonSerializer.Serialize(
                new
                {
                    processing = "standard",
                    tier = "standard",
                    high_speed = false,
                    batch = false,
                    long_context = m.Context == null ? (bool?)null : m.Context == "long",
                    context = m.Context,
                    region = "global",
                    service_tier = "standard",
                    speed = "standard",
                    inference_geo = "global",
                    cache_creation = new
                    {
                        ephemeral_1h_input_tokens = m.HourlyWrites ?? 0,
                        ephemeral_5m_input_tokens = m.Write - (m.HourlyWrites ?? 0),
                    },
                },
                Json
            ),
        };
        return prices.ResolveWithEvidenceAsync(usage, snapshots, ct);
    }
}
