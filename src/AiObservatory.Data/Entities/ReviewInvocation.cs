using System.Text.Json.Serialization;
using NodaTime;

namespace AiObservatory.Data.Entities;

/// <summary>One immutable version of a call. No usage or spend aggregate consumes these rows.</summary>
public sealed class ReviewInvocation
{
    public Guid InvocationId { get; init; }
    public int Revision { get; init; }
    public string RunId { get; init; } = "";
    public string Vendor { get; init; } = "";
    public string? EvidenceKey { get; init; }
    public Instant OccurredAt { get; init; }
    public Instant ObservedAt { get; init; }
    public string Payload { get; init; } = "";
}

public sealed class DeletedReview
{
    public string RunId { get; init; } = "";
}

public sealed record ReviewModelUsage(
    string Model,
    long? Input,
    long? Output,
    long? Read,
    long? Write,
    [property: JsonPropertyName("write1h")] long? HourlyWrites,
    string? Context = null
);

public sealed record ReviewCall(
    Guid InvocationId,
    string RunId,
    DateTimeOffset OccurredAt,
    string Vendor,
    string Actor,
    string Phase,
    string Role,
    string Funding,
    string Status,
    ReviewModelUsage[] Models,
    string? Chunk = null,
    string? EvidenceKey = null,
    decimal? ClientUsd = null,
    decimal? ProviderUsd = null,
    decimal? BilledUsd = null,
    decimal? HeuristicUsd = null,
    string? Reason = null,
    string Producer = "generic",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PlanId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PlanSize = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? ExpectedRoles = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? ExpectedRunRoles = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Service = null
);
