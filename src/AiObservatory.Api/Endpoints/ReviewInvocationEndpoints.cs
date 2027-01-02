using AiObservatory.Data.Entities;
using AiObservatory.Data.Repositories;
using NodaTime;

namespace AiObservatory.Api.Endpoints;

internal static class ReviewInvocationEndpoints
{
    private const string Route = "/adversarial-review/invocations";

    internal static void MapReviewInvocations(this IEndpointRouteBuilder app)
    {
        app.MapPost(Route, RecordAsync).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(32768));
        app.MapGet(Route, ReportAsync);
    }

    private static async Task<IResult> RecordAsync(ReviewCall call, ReviewInvocationLedger ledger, CancellationToken ct)
    {
        if (!Valid(call) || !ReviewInvocationLedger.FitsPayload(call))
        {
            return Results.BadRequest("Invalid review invocation identity, metadata or counters.");
        }
        var revision = await ledger.RecordAsync(call, ct);
        return revision is null
            ? Results.Conflict("Conflicting identity, deleted call or incompatible evidence.")
            : Results.Ok(new { call.InvocationId, revision });
    }

    private static async Task<IResult> ReportAsync(
        string? runId,
        string? vendor,
        DateOnly? from,
        DateOnly? until,
        ReviewInvocationLedger ledger,
        CancellationToken ct
    )
    {
        if (from == null || until == null || from >= until || until.Value.DayNumber - from.Value.DayNumber > 366)
        {
            return Results.BadRequest("Supply a UTC interval of 1–366 days, end exclusive.");
        }
        return Results.Ok(
            await ledger.ReportAsync(
                runId,
                vendor?.ToLowerInvariant(),
                LocalDate.FromDateOnly(from.Value).AtMidnight().InUtc().ToInstant(),
                LocalDate.FromDateOnly(until.Value).AtMidnight().InUtc().ToInstant(),
                ct
            )
        );
    }

    private static bool Label(string? value) =>
        value is { Length: > 0 and <= 200 }
        && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or ':' or '/' or '+');

    private static bool Valid(ReviewCall c) =>
        c.InvocationId != Guid.Empty
        && c.OccurredAt != default
        && c.OccurredAt.Offset == TimeSpan.Zero
        && Label(c.Producer)
        && (c.Status != "recovered" || c.EvidenceKey != null)
        && Label(c.RunId)
        && Label(c.Actor)
        && Label(c.Vendor)
        && char.IsAsciiLetter(c.Vendor[0])
        && (
            c.Service == null
            || c.Service == "gemini-developer-api" && c.Vendor.Equals("google", StringComparison.OrdinalIgnoreCase)
        )
        && Label(c.Role)
        && Label(c.Phase)
        && (c.Chunk == null || Label(c.Chunk))
        && (c.EvidenceKey == null || c.EvidenceKey.Length == 64 && c.EvidenceKey.All(char.IsAsciiHexDigitLower))
        && c.Funding is "subscription" or "api" or "unknown"
        && ValidRoles(c.ExpectedRoles)
        && ValidRoles(c.ExpectedRunRoles)
        && ValidPlan(c)
        && c.Status is "completed" or "failed" or "incomplete" or "recovered" or "planned" or "skipped"
        && c.Reason
            is null
                or "no-terminal"
                or "invalid-sidecar"
                or "missing-dimensions"
                or "host-usage-unavailable"
                or "terminal-disagreement"
                or "partial-messages"
        && Money(c.ClientUsd)
        && Money(c.ProviderUsd)
        && Money(c.BilledUsd)
        && Money(c.HeuristicUsd)
        && c.Models is { Length: <= 32 }
        && c.Models.All(ValidLine)
        && (
            c.Vendor.Equals("anthropic", StringComparison.OrdinalIgnoreCase)
            || c.Models.All(m => m.Context is null or "long" or "short")
        )
        && c.Models.Select(m => m.Model).Distinct(StringComparer.OrdinalIgnoreCase).Count() == c.Models.Length;

    // A reservation or explicit skip never contributes money or counts as a call.
    private static bool ValidPlan(ReviewCall c)
    {
        if (c.PlanId == null)
        {
            return c.PlanSize == null && c.Status is not ("planned" or "skipped");
        }
        if (c.PlanId == Guid.Empty || c.PlanSize is not (>= 1 and <= 100000))
        {
            return false;
        }
        return c.Status is not ("planned" or "skipped")
            || c.Models is { Length: 0 }
                && c.BilledUsd == null
                && c.ProviderUsd == null
                && c.ClientUsd == null
                && c.HeuristicUsd == null
                && c.EvidenceKey == null
                && c.Reason == null;
    }

    private static bool Money(decimal? value) => value is null or >= 0 and <= 1000000000m;

    private static bool Count(long? value) => value is null or >= 0 and <= 1000000000000L;

    private static bool ValidRoles(string[]? roles) => roles == null || roles.Length <= 32 && roles.All(Label);

    private static bool ValidLine(ReviewModelUsage m) =>
        m != null
        && Label(m.Model)
        && m.Context is null or "long" or "short" or "prompt_le_100000" or "prompt_gt_100000"
        && Count(m.Input)
        && Count(m.Output)
        && Count(m.Read)
        && Count(m.Write)
        && Count(m.HourlyWrites)
        && (m.HourlyWrites == null || m.HourlyWrites <= m.Write);
}
