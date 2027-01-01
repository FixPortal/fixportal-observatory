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
            var previous = Read(prior);
            // A delayed reservation or start can arrive after its result. Acknowledge
            // only an empty predecessor whose forward transition would be valid.
            if (IsDelayedStart(call, previous))
            {
                return prior.Revision;
            }
            if (!CanUpgrade(previous, call))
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

    private static bool IsDelayedStart(ReviewCall call, ReviewCall previous) =>
        call.Status is "planned" or "incomplete"
        && call.Models.Length == 0
        && call.Status != previous.Status
        && CanUpgrade(call, previous);

    // Append an enrichment only. Replacing measured counters needs human resolution.
    private static bool CanUpgrade(ReviewCall old, ReviewCall next) =>
        old.Producer == next.Producer
        && old.RunId == next.RunId
        && old.PlanId == next.PlanId
        && old.PlanSize == next.PlanSize
        && (
            old.OccurredAt == next.OccurredAt
            || old.Status == "planned" && next.Status != "planned" && next.OccurredAt >= old.OccurredAt
        )
        && old.Role == next.Role
        && old.Actor == next.Actor
        && old.Phase == next.Phase
        && old.Chunk == next.Chunk
        && old.Vendor == next.Vendor
        && (old.Funding == "unknown" || old.Funding == next.Funding)
        && (
            old.Status == next.Status
            || old.Status == "planned"
            || old.Status == "incomplete" && next.Status is "failed" or "completed" or "recovered"
        )
        && (old.EvidenceKey == null || old.EvidenceKey == next.EvidenceKey)
        && (old.BilledUsd == null || old.BilledUsd == next.BilledUsd)
        && (old.ProviderUsd == null || old.ProviderUsd == next.ProviderUsd)
        && (old.ClientUsd == null || old.ClientUsd == next.ClientUsd)
        && PreservesCounters(old, next)
        && (old.HeuristicUsd == null || old.HeuristicUsd == next.HeuristicUsd);

    private static bool PreservesCounters(ReviewCall old, ReviewCall next)
    {
        if (old.Models.Length == 0)
        {
            return true;
        }
        if (!Enriches(old, next))
        {
            return false;
        }
        return old.Reason == next.Reason
            || old.Reason == "missing-dimensions" && next.Reason == null && !old.Models.SequenceEqual(next.Models)
            || old is { Status: "incomplete", Reason: "partial-messages", EvidenceKey: not null }
                && next.Status is "completed" or "failed";
    }

    private static bool Enriches(ReviewCall old, ReviewCall next)
    {
        var checkpoint = old is { Status: "incomplete", Reason: "partial-messages", EvidenceKey: not null };
        if (!checkpoint && old.Models.Length != next.Models.Length)
        {
            return false;
        }
        bool Preserved(long? before, long? after) => before == null || before == after || checkpoint && after >= before;
        return old.Models.All(m =>
            next.Models.Any(n =>
                m.Model == n.Model
                && Preserved(m.Input, n.Input)
                && Preserved(m.Output, n.Output)
                && Preserved(m.Read, n.Read)
                && Preserved(m.Write, n.Write)
                && Preserved(m.HourlyWrites, n.HourlyWrites)
                && (m.Context == null || m.Context == n.Context)
            )
        );
    }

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
                r.ChunkCount,
            })
            .ToListAsync(ct);
        var all = rows.Select(r => (Row: r, Call: Read(r))).ToList();
        var current = all.Where(x => x.Call.Status is not ("planned" or "skipped")).ToList();
        var observed = current.Select(r => (r.Row.RunId, r.Row.Vendor, r.Call.Role)).ToHashSet();
        var missingParticipants = legacy.Where(r => !observed.Contains((r.RunId, r.Reviewer, r.Role))).ToList();
        var chunkCounts = current
            .Where(x => x.Call.Chunk != null)
            .GroupBy(x => (x.Row.RunId, x.Row.Vendor, x.Call.Role))
            .ToDictionary(g => g.Key, g => g.Select(x => x.Call.Chunk).Distinct().Count());
        // A lost whole group has no surviving plan member. Use the outcome
        // chunk count as an independent cross-check for reviewer coverage.
        var chunkGaps = legacy
            .Where(p => p.Role == "reviewer" && p.ChunkCount > 0)
            .Select(p => new
            {
                p.RunId,
                p.Reviewer,
                p.ChunkCount,
                observed = chunkCounts.GetValueOrDefault((p.RunId, p.Reviewer, p.Role)),
            })
            .Where(p => p.observed != p.ChunkCount)
            .ToList();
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
            activity = Activity(all.Select(x => x.Call).ToList()),
            participantRows = legacy.Count,
            missingParticipants,
            chunkGaps,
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

    // Scope is the selected window. An absent slot may have fallen outside it.
    // Never infer run-wide completeness from all *received* records being priced.
    private static object Activity(List<ReviewCall> records)
    {
        var groups = records
            .Where(c => c.PlanId.HasValue)
            .GroupBy(c => new
            {
                c.RunId,
                c.Chunk,
                Vendor = c.Vendor.ToLowerInvariant(),
                c.PlanId,
            })
            .Select(g => new
            {
                g.Key,
                Received = g.Count(),
                Expected = g.Max(c => c.PlanSize!.Value),
                Conflict = g.Select(c => c.PlanSize).Distinct().Skip(1).Any() || g.Count() > g.Max(c => c.PlanSize),
            })
            .ToList();
        var excluded = records
            .Where(c => c.Status is "planned" or "skipped")
            .Select(c => new
            {
                c.InvocationId,
                c.RunId,
                c.Vendor,
                c.Actor,
                c.Role,
                c.Phase,
                c.Chunk,
                c.Status,
            });
        return new
        {
            declared = groups.Sum(g => (long)g.Expected),
            absent = groups.Sum(g => Math.Max(0L, (long)g.Expected - g.Received)),
            pending = records.Count(c => c.Status == "planned"),
            skipped = records.Count(c => c.Status == "skipped"),
            inProgress = records.Count(c => c.Status == "incomplete"),
            unplanned = records.Count(c => c.PlanId == null),
            measured = records.Count(c =>
                c.Models.Length > 0
                && c.Models.All(m =>
                    m.Input.HasValue
                    && m.Output.HasValue
                    && m.Read.HasValue
                    && m.Write.HasValue
                    && (m.Write == 0 || m.HourlyWrites.HasValue)
                )
                && c.Status is "completed" or "recovered"
                && c.Reason == null
            ),
            problemGroups = groups.Where(g => g.Expected != g.Received || g.Conflict),
            excluded,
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
        var sourceId = Enum.TryParse<Provider>(c.Vendor, true, out var provider)
            ? PricingSnapshotStore.GetSourceId(provider)
            : null;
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
                    sourceId,
                    quote?.SnapshotId,
                    quote?.SnapshotHash,
                    quote?.PricingRuleVersion,
                    quote?.PricingDate,
                    quote?.RateKey,
                    gap = quote == null ? Gap(c, m, catalog) : null,
                }
            );
        }
        var view = new
        {
            c.InvocationId,
            c.PlanId,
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

    private static string Gap(ReviewCall c, ReviewModelUsage m, PricingSnapshot? catalog)
    {
        if (catalog != null)
        {
            return "catalog-postdates-call";
        }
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
