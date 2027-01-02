using NodaTime;

namespace AiObservatory.Data.Entities;

public sealed class PricingSnapshot
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Provider Provider { get; init; }
    public string SourceId { get; init; } = "";
    public Instant RetrievedAt { get; init; }

    // Identical content retains its hash and initial retrieval. Only fresh
    // observations on a transition back to this content belong here.
    public DateTimeOffset[]? ReobservedAt { get; init; }

    internal Instant LastObservation(LocalDate through) =>
        ReobservedAt
            ?.Select(Instant.FromDateTimeOffset)
            .Where(at => at.InUtc().Date <= through)
            .DefaultIfEmpty(RetrievedAt)
            .Max()
        ?? RetrievedAt;

    public string SourceUrl { get; init; } = "";
    public string ContentHash { get; init; } = "";
    public string RawEvidence { get; init; } = "";
    public string NormalizedCatalog { get; init; } = "";
    public bool IsActive { get; set; }
}
