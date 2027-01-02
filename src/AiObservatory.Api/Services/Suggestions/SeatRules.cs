using System.Globalization;

namespace AiObservatory.Api.Services.Suggestions;

/// <summary>
/// Shared plumbing for the seat rules. Every seat rule is stated in detailed runs (runs whose finding
/// detail was captured, an empty set included) and finding-row catches only, so counts-only history can never satisfy a floor.
/// </summary>
public abstract class SeatRuleBase : ISuggestionRule
{
    private const int MaxRunIds = 20;

    public abstract string RuleId { get; }

    protected virtual string Severity => "attention";

    public abstract RuleOutcome Evaluate(SuggestionInputs inputs, SuggestionOptions options);

    protected static int DetailedRuns(SeatMetrics seat) => seat.Runs - seat.CountsOnlyRuns;

    protected static IReadOnlyList<SeatMetrics> Metrics(SuggestionInputs inputs) =>
        SeatMetricsCalculator.Compute(inputs.Runs, inputs.Findings);

    protected static string Fixed(double value, string format = "0.##") =>
        value.ToString(format, CultureInfo.InvariantCulture);

    protected SuggestionCandidate Candidate(
        SuggestionInputs inputs,
        SeatMetrics seat,
        int sampleSize,
        string title,
        string primaryFigureLabel,
        params SuggestionFigure[] figures
    )
    {
        var detailedRunIds = SeatMetricsCalculator.DetailedRunIds(inputs.Runs);
        var runIds = inputs
            .Runs.Where(r => r.Role == "reviewer" && r.Model == seat.Key && detailedRunIds.Contains(r.RunId))
            .OrderByDescending(r => r.RecordedAt)
            .Select(r => r.RunId)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxRunIds)
            .ToList();
        return new SuggestionCandidate(
            RuleId,
            seat.Key,
            Severity,
            title,
            new SuggestionEvidence(inputs.SeatWindow, sampleSize, figures, runIds),
            primaryFigureLabel
        );
    }

    protected RuleOutcome Outcome(
        IReadOnlyList<SuggestionCandidate> candidates,
        IReadOnlyCollection<string> judgedSeats,
        string notEvaluatedReason
    ) =>
        judgedSeats.Count == 0
            ? RuleOutcome.NotEvaluated(RuleId, notEvaluatedReason)
            : new RuleOutcome(
                RuleId,
                candidates,
                true,
                null,
                judgedSeats.Count,
                judgedSeats.ToHashSet(StringComparer.Ordinal)
            );
}

public sealed class SeatNoUniqueCatchRule : SeatRuleBase
{
    public override string RuleId => "seat.no-unique-catch";

    public override RuleOutcome Evaluate(SuggestionInputs inputs, SuggestionOptions options)
    {
        var judged = Metrics(inputs).Where(s => DetailedRuns(s) >= options.MinDetailedRuns).ToList();
        var candidates = judged
            .Where(s => s.UniqueRetained == 0)
            .Select(s =>
                Candidate(
                    inputs,
                    s,
                    DetailedRuns(s),
                    $"Seat {s.Label} added no unique retained catch in {DetailedRuns(s)} runs",
                    "Detailed runs",
                    new SuggestionFigure("Detailed runs", DetailedRuns(s), "runs"),
                    new SuggestionFigure("Unique retained without verification", s.UniqueUnverified, "findings"),
                    new SuggestionFigure(
                        "Corroborated without verification",
                        s.RetainedUnverified - s.UniqueUnverified,
                        "findings"
                    ),
                    new SuggestionFigure("Unique accepted catches", s.Unique, "findings"),
                    new SuggestionFigure("Corroborated accepted catches", s.Corroborated, "findings"),
                    new SuggestionFigure("Known cost", s.KnownCostUsd, "USD")
                )
            )
            .ToList();
        return Outcome(
            candidates,
            judged.Select(s => s.Key).ToList(),
            $"No seat has {options.MinDetailedRuns} runs with finding rows in the last {options.SeatWindowDays} days yet"
        );
    }
}

public sealed class SeatHighFalsePositiveRule : SeatRuleBase
{
    public override string RuleId => "seat.high-false-positive";

    public override RuleOutcome Evaluate(SuggestionInputs inputs, SuggestionOptions options)
    {
        var judged = Metrics(inputs)
            .Where(s => s.Unique + s.Corroborated + s.Refuted >= options.MinSettledFindings)
            .ToList();
        var candidates = judged
            .Where(s => s.FalsePositiveRate > options.FalsePositiveThreshold)
            .Select(s =>
                Candidate(
                    inputs,
                    s,
                    s.Unique + s.Corroborated + s.Refuted,
                    $"Seat {s.Label} has a {Fixed(s.FalsePositiveRate.GetValueOrDefault() * 100, "0")}% false-positive rate over {s.Unique + s.Corroborated + s.Refuted} settled findings",
                    "False-positive rate",
                    new SuggestionFigure(
                        "False-positive rate",
                        Math.Round(s.FalsePositiveRate.GetValueOrDefault(), 4),
                        "ratio"
                    ),
                    new SuggestionFigure("Refuted findings", s.Refuted, "findings"),
                    new SuggestionFigure("Accepted findings", s.Unique + s.Corroborated, "findings")
                )
            )
            .ToList();
        return Outcome(
            candidates,
            judged.Select(s => s.Key).ToList(),
            $"No seat has {options.MinSettledFindings} settled findings in the last {options.SeatWindowDays} days yet"
        );
    }
}

public sealed class SeatConfirmationOnlyRule : SeatRuleBase
{
    public override string RuleId => "seat.confirmation-only";

    protected override string Severity => "info";

    public override RuleOutcome Evaluate(SuggestionInputs inputs, SuggestionOptions options)
    {
        var judged = Metrics(inputs).Where(s => s.TotalRetained >= options.MinCatchesForConfirmationOnly).ToList();
        var candidates = judged
            .Where(s => s.UniqueRetained == 0)
            .Select(s =>
                Candidate(
                    inputs,
                    s,
                    s.TotalRetained,
                    $"Seat {s.Label}'s retained catches were all also raised by another seat ({s.TotalRetained} of {s.TotalRetained})",
                    "Corroborated retained catches",
                    new SuggestionFigure("Corroborated retained catches", s.TotalRetained, "findings"),
                    new SuggestionFigure("Corroborated accepted catches", s.Corroborated, "findings"),
                    new SuggestionFigure("Unique retained without verification", s.UniqueUnverified, "findings"),
                    new SuggestionFigure(
                        "Corroborated without verification",
                        s.RetainedUnverified - s.UniqueUnverified,
                        "findings"
                    ),
                    new SuggestionFigure("Unique accepted catches", s.Unique, "findings")
                )
            )
            .ToList();
        return Outcome(
            candidates,
            judged.Select(s => s.Key).ToList(),
            $"No seat has {options.MinCatchesForConfirmationOnly} retained catches in the last {options.SeatWindowDays} days yet"
        );
    }
}

public sealed class SeatCostOutlierRule : SeatRuleBase
{
    public override string RuleId => "seat.cost-outlier";

    public override RuleOutcome Evaluate(SuggestionInputs inputs, SuggestionOptions options)
    {
        // A seat takes part only with enough detailed runs AND a cost per unique retained catch; a seat
        // without one is neither judged nor used as a peer.
        var eligible = Metrics(inputs)
            .Where(s => DetailedRuns(s) >= options.CostOutlierMinPeerRuns && s.CostPerUniqueRetained is not null)
            .ToList();
        var candidates = new List<SuggestionCandidate>();
        var judged = new List<string>();
        foreach (var seat in eligible)
        {
            var peers = eligible
                .Where(p => p.Key != seat.Key)
                .Select(p => p.CostPerUniqueRetained!.Value)
                .Order()
                .ToList();
            if (peers.Count < options.CostOutlierMinPeers)
            {
                continue;
            }
            judged.Add(seat.Key);
            var median = Median(peers);
            if (median > 0 && seat.CostPerUniqueRetained > options.CostOutlierMultiple * median)
            {
                var ratio = (double)(seat.CostPerUniqueRetained.Value / median);
                candidates.Add(
                    Candidate(
                        inputs,
                        seat,
                        DetailedRuns(seat),
                        $"Seat {seat.Label} costs ${Fixed((double)seat.CostPerUniqueRetained.Value)} per unique retained catch, {Fixed(ratio, "0.#")}x its peers' median",
                        "Cost per unique retained catch",
                        new SuggestionFigure(
                            "Cost per unique retained catch",
                            Math.Round(seat.CostPerUniqueRetained.Value, 4),
                            "USD"
                        ),
                        new SuggestionFigure(
                            "Peer median cost per unique retained catch",
                            Math.Round(median, 4),
                            "USD"
                        ),
                        new SuggestionFigure("Unique accepted catches", seat.Unique, "findings"),
                        new SuggestionFigure("Unique retained without verification", seat.UniqueUnverified, "findings"),
                        new SuggestionFigure(
                            "Cost per unique accepted catch",
                            seat.CostPerUnique is decimal verified ? Math.Round(verified, 4) : "Unavailable",
                            "USD"
                        ),
                        new SuggestionFigure("Peers compared", peers.Count, "seats")
                    )
                );
            }
        }
        return Outcome(
            candidates,
            judged,
            $"Fewer than {options.CostOutlierMinPeers} peer seats have a cost per unique retained catch in the last {options.SeatWindowDays} days"
        );
    }

    private static decimal Median(IReadOnlyList<decimal> sorted) =>
        sorted.Count % 2 == 1
            ? sorted[sorted.Count / 2]
            : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2m;
}
