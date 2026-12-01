using AiObservatory.Api.Audit;
using AiObservatory.Audit.Contracts;
using AwesomeAssertions;

namespace AiObservatory.Api.Tests.Audit;

/// <summary>
/// Each case breaks exactly one clause of <see cref="AuditCompatibilityEvaluator"/>. The verdict-level
/// tests cannot do this: the verifier emits incomplete_capture on its own, masking the qualification.
/// </summary>
public class AuditCompatibilityEvaluatorTests
{
    private const string Source = "claude";
    private static readonly Guid Machine = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly DateOnly From = new(2026, 9, 1);
    private static readonly DateOnly To = new(2026, 9, 7);

    [Theory]
    [InlineData("complete", "revision_unverified", true)]
    [InlineData("no-captures", "capture_missing", false)]
    [InlineData("other-machine", "capture_missing", false)]
    [InlineData("starts-late", "capture_missing", false)]
    [InlineData("ends-early", "capture_missing", false)]
    [InlineData("unread-file", "incomplete_capture", false)]
    [InlineData("skipped-file", "incomplete_capture", false)]
    [InlineData("changed-file", "incomplete_capture", false)]
    [InlineData("diagnostic", "incomplete_capture", false)]
    [InlineData("unknown-format", "unsupported_source_format", false)]
    public void Qualification_names_the_one_thing_wrong_with_a_capture(
        string variant,
        string expectedCode,
        bool allowsHistoricalMatch
    )
    {
        var capture = Capture();
        CaptureManifest[] captures = variant switch
        {
            "complete" => [capture],
            "no-captures" => [],
            "other-machine" => [capture with { MachineId = Guid.NewGuid() }],
            "starts-late" => [capture with { Scope = Scope(From.AddDays(1), To) }],
            "ends-early" => [capture with { Scope = Scope(From, To.AddDays(-1)) }],
            "unread-file" => [capture with { ReadFiles = 1 }],
            "skipped-file" => [capture with { SkippedFiles = 1 }],
            "changed-file" => [capture with { ChangedFiles = 1 }],
            "diagnostic" => [capture with { Diagnostics = [new DiagnosticCount("truncated_line", 1)] }],
            "unknown-format" => [capture with { SourceFormats = [new SourceFormat(Source, "claude-jsonl", "999")] }],
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };

        var qualified = AuditCompatibilityEvaluator.Qualify(
            new AuditInput
            {
                SchemaVersion = 1,
                VerifierVersion = "test",
                RuleVersion = "test",
                Scope = Scope(From, To),
                Captures = captures,
            }
        );

        qualified
            .SourceQualifications.Should()
            .Equal(new SourceQualification(Source, expectedCode, allowsHistoricalMatch));
    }

    private static AuditScope Scope(DateOnly from, DateOnly to) =>
        new(from, to, [new SourceSelection(Machine, Source)], [], [], false);

    private static CaptureManifest Capture() =>
        new(
            1,
            Guid.NewGuid(),
            Guid.NewGuid(),
            Machine,
            "generation",
            "extractor",
            DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch,
            Scope(From, To),
            [new SourceFormat(Source, "claude-jsonl", "2")],
            2,
            2,
            0,
            0,
            0,
            null,
            null,
            [],
            [],
            DateTimeOffset.UnixEpoch
        );
}
