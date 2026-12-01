using AiObservatory.Api.Services;
using AiObservatory.Api.Services.Intelligence;
using AiObservatory.Data;
using AiObservatory.Data.Repositories;
using Microsoft.EntityFrameworkCore;
using NodaTime;

namespace AiObservatory.Api.Endpoints;

public static class InsightsEndpoints
{
    private const int NewestInsights = 50;
    private const int MaxInsights = 500;

    // Returning the builder is the standard fluent endpoint-mapping convention.
    // ReSharper disable once UnusedMethodReturnValue.Global
    public static IEndpointRouteBuilder MapInsightsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/insights", async (AiObservatoryDbContext db) =>
        {
            // The newest rows, plus every unread one. The feed shows unread insights only, so a
            // plain "newest 50" let acknowledged rows push older unread ones out of the window
            // and out of the "New insights" count. MaxInsights bounds the unread tail.
            var newest = db.Insights.OrderByDescending(i => i.GeneratedAt).Take(NewestInsights).Select(i => i.Id);
            var data = await db
                .Insights.AsNoTracking()
                .Where(i => i.AcknowledgedAt == null || newest.Contains(i.Id))
                .OrderByDescending(i => i.GeneratedAt)
                .Take(MaxInsights)
                .Select(i => new
                {
                    i.Id,
                    generatedAt = i.GeneratedAt.ToString(),
                    insightType = i.InsightType.ToString().ToLower(),
                    i.Title,
                    i.Body,
                    i.Data,
                    acknowledged = i.AcknowledgedAt != null,
                })
                .ToListAsync();
            return Results.Ok(data);
        });

        // Clear ALL insights (admin-key gated; it's a DELETE). Used for a fresh start
        // before regenerating. Irreversible for insights; alert claims survive as tombstones.
        app.MapDelete("/insights", async (AiObservatoryDbContext db, IClock clock, CancellationToken ct) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlRawAsync("""LOCK TABLE "BudgetAlertClaims" IN SHARE ROW EXCLUSIVE MODE""", ct);
            var activeLeaseCutoff = clock.GetCurrentInstant().Minus(BudgetAlertEmailLease.Duration);
            var hasActiveLease = await db.BudgetAlertClaims.AnyAsync(
                claim =>
                    claim.EmailSentAt == null
                    && claim.EmailLeaseAcquiredAt != null
                    && claim.EmailLeaseAcquiredAt > activeLeaseCutoff,
                ct
            );
            if (hasActiveLease)
            {
                return Results.Conflict("Budget alert email delivery is in progress; retry after its lease expires.");
            }

            // Claims are kept: a daily rule rescans from its start date with no watermark, so the
            // (rule, period) claim is the only thing stopping every past breach re-alerting. The
            // FK nulls each claim's InsightId when its insight goes.
            var deleted = await db.Insights.ExecuteDeleteAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Ok(new { deleted });
        });

        // Generate insights on demand for yesterday (UTC), the same date the daily worker
        // analyses. Today is partial, and analysing it would advance the daily watermark and
        // make the next scheduled run skip that day. Admin-key gated (POST). Returns how many
        // were written.
        app.MapPost("/insights/generate", async (IInsightGenerator generator, IClock clock, CancellationToken ct) =>
        {
            var date = clock.GetCurrentInstant().InUtc().Date.PlusDays(-1);
            var result = await generator.GenerateForDateAsync(date, ct);
            return Results.Ok(new { generated = result.Persisted });
        });

        app.MapPost("/insights/{id:guid}/acknowledge", async (Guid id, IUsageRepository repo, IClock clock) =>
        {
            await repo.AcknowledgeInsightAsync(id, clock.GetCurrentInstant());
            return Results.NoContent();
        });

        app.MapPost(
            "/insights/{id:guid}/explain",
            async (
                Guid id,
                AiObservatoryDbContext db,
                AnthropicIntelligenceClient client,
                ILoggerFactory loggers,
                CancellationToken ct
            ) =>
            {
                var insight = await db
                    .Insights.AsNoTracking()
                    .Where(i => i.Id == id)
                    .Select(i => new { i.Title, i.Body })
                    .FirstOrDefaultAsync(ct);

                if (insight is null)
                {
                    return Results.NotFound();
                }
                if (!client.IsConfigured)
                {
                    return Results.Problem("ANTHROPIC_API_KEY is not configured.", statusCode: 503);
                }

                try
                {
                    var explanation = await client.GenerateExplanationAsync(insight.Title, insight.Body, ct);
                    return Results.Ok(new { explanation });
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // Broad by design: the SDK throws its own types per status, and each one means the same
                    // thing to the caller.
                    loggers
                        .CreateLogger("AiObservatory.Api.Endpoints.Insights")
                        .LogError(ex, "Insight explanation failed for {InsightId}", id);
                    return Results.Problem("The AI provider could not produce an explanation.", statusCode: 502);
                }
            }
        );

        return app;
    }
}
