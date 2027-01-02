import type { AdversarialReviewRun } from '../api/client'
import type { FindingRow } from '../api/useAdversarialFindings'

export type {
  Assessment,
  AssessmentVerdict,
  FindingOutcome,
  FindingParticipant,
  FindingRow,
  FindingSeverity,
} from '../api/useAdversarialFindings'

export type RunRow = AdversarialReviewRun
export type Pivot = 'unique' | 'corroborated' | 'accepted' | 'retainedUnverified' | 'acceptanceRate'

export interface SeatMetrics {
  key: string
  label: string
  mixed: boolean
  runs: number
  raised: number
  accepted: number
  unique: number
  corroborated: number
  peerAgreement: number
  refuted: number
  dropped: number
  indeterminate: number
  retainedUnverified: number
  uniqueUnverified: number
  verificationCoverage: number | null
  costPerUniqueRetained: number | null
  falsePositiveRate: number | null
  acceptanceRate: number | null
  knownCostUsd: number
  unknownCostRuns: number
  costPerUnique: number | null
  countsOnlyRuns: number
  smallSample: boolean
  // influence is null for a week with nothing raised under the acceptance-rate pivot.
  byWeek: { week: string; costUsd: number; influence: number | null }[]
}

interface FindingAggregates {
  raised: number
  accepted: number
  unique: number
  corroborated: number
  refuted: number
  dropped: number
  indeterminate: number
  retainedUnverified: number
  uniqueUnverified: number
}

interface WeekAggregates extends FindingAggregates {
  costUsd: number
  runs: number
  detailedRuns: number
}

interface SeatAggregates extends FindingAggregates {
  key: string
  label: string
  mixed: boolean
  runs: number
  peerAgreement: number
  knownCostRuns: number
  knownCostUsd: number
  // Known cost of runs that carry finding detail only: unique catches exist for those runs
  // alone, so cost per unique catch must not be divided over counts-only runs' spend.
  detailedKnownCostUsd: number
  // Unique catches from known-cost runs: pairs with detailedKnownCostUsd so a catch from a run
  // with no cost adds nothing to the numerator's divisor.
  knownCostUnique: number
  knownCostUniqueRetained: number
  v2Checked: number
  v2Eligible: number
  unknownCostRuns: number
  countsOnlyRuns: number
  byWeek: Map<string, WeekAggregates>
}

const runKey = (runId: string, reviewer: string) => `${runId}\u0000${reviewer}`

export function isoWeekUtc(iso: string): string {
  const parsed = new Date(iso)
  // Whole days only: a time of day would push the fractional week count over a boundary.
  const instant = new Date(
    Date.UTC(parsed.getUTCFullYear(), parsed.getUTCMonth(), parsed.getUTCDate()),
  )
  const day = instant.getUTCDay() || 7
  const thursday = new Date(instant)
  thursday.setUTCDate(instant.getUTCDate() + 4 - day)
  const yearStart = Date.UTC(thursday.getUTCFullYear(), 0, 1)
  const week = Math.ceil(((thursday.getTime() - yearStart) / 86_400_000 + 1) / 7)
  return `${thursday.getUTCFullYear()}-W${String(week).padStart(2, '0')}`
}

function emptyFindingAggregates(): FindingAggregates {
  return {
    raised: 0,
    accepted: 0,
    unique: 0,
    corroborated: 0,
    refuted: 0,
    dropped: 0,
    indeterminate: 0,
    retainedUnverified: 0,
    uniqueUnverified: 0,
  }
}

function emptyWeek(): WeekAggregates {
  return {
    ...emptyFindingAggregates(),
    costUsd: 0,
    runs: 0,
    detailedRuns: 0,
  }
}

function emptySeat(model: string): SeatAggregates {
  return {
    ...emptyFindingAggregates(),
    key: model,
    label: model.includes('+') ? `mixed: ${model}` : model,
    mixed: model.includes('+'),
    runs: 0,
    peerAgreement: 0,
    knownCostUsd: 0,
    detailedKnownCostUsd: 0,
    knownCostUnique: 0,
    knownCostUniqueRetained: 0,
    v2Checked: 0,
    v2Eligible: 0,
    unknownCostRuns: 0,
    knownCostRuns: 0,
    countsOnlyRuns: 0,
    byWeek: new Map(),
  }
}

function weekFor(seat: SeatAggregates, recordedAt: string): WeekAggregates {
  const week = isoWeekUtc(recordedAt)
  const existing = seat.byWeek.get(week)
  if (existing) return existing
  const created = emptyWeek()
  seat.byWeek.set(week, created)
  return created
}

function influenceFor(
  seat: SeatAggregates,
  week: WeekAggregates | undefined,
  pivot: Pivot,
): number | null {
  if (pivot === 'acceptanceRate') {
    const raised = week?.raised ?? seat.raised
    return raised === 0 ? null : (week?.accepted ?? seat.accepted) / raised
  }
  if (pivot === 'accepted') return (week?.accepted ?? seat.accepted) / (week?.runs ?? seat.runs)
  const value = (week ?? seat)[pivot]
  const detailedRuns = week?.detailedRuns ?? seat.runs - seat.countsOnlyRuns
  if (pivot === 'retainedUnverified' && detailedRuns === 0) return null
  return detailedRuns === 0 ? 0 : value / detailedRuns
}

function accumulateRun(seat: SeatAggregates, row: RunRow, detailedRunIds: Set<string>): void {
  const countsOnly = !detailedRunIds.has(row.runId)
  seat.runs += 1
  if (countsOnly) {
    seat.countsOnlyRuns += 1
    seat.raised += row.issuesRaised
    seat.accepted += row.issuesAccepted
  }
  if (row.costUnknown) {
    seat.unknownCostRuns += 1
  } else {
    seat.knownCostRuns += 1
    seat.knownCostUsd += row.costUsd
    if (!countsOnly) seat.detailedKnownCostUsd += row.costUsd
  }

  const week = weekFor(seat, row.recordedAt)
  week.runs += 1
  if (countsOnly) {
    week.raised += row.issuesRaised
    week.accepted += row.issuesAccepted
  } else {
    week.detailedRuns += 1
  }
  if (!row.costUnknown) week.costUsd += row.costUsd
}

// One seat per vendor: two models of one vendor raising a finding is still one raiser, so the
// catch is unique. Mirrors SeatMetricsCalculator.RaisingVendors.
const raisingVendors = (finding: FindingRow) =>
  new Set(finding.raisedBy.map((raiser) => raiser.reviewer)).size

export class UnsupportedOutcome extends Error {
  constructor(outcome: never) {
    super(`Unsupported review finding outcome (${typeof outcome})`)
  }
}

function accumulateFinding(target: FindingAggregates, finding: FindingRow): void {
  target.raised += 1
  switch (finding.outcome) {
    case 'accepted':
      target.accepted += 1
      if (raisingVendors(finding) === 1) target.unique += 1
      else target.corroborated += 1
      break
    case 'retained-unverified':
      target.retainedUnverified += 1
      if (raisingVendors(finding) === 1) target.uniqueUnverified += 1
      break
    case 'dropped':
    case 'refuted':
    case 'indeterminate':
      target[finding.outcome] += 1
      break
    default:
      throw new UnsupportedOutcome(finding.outcome)
  }
}

function peerAgreementReceived(finding: FindingRow, reviewers: Set<string>): number {
  return finding.assessments.reduce(
    (total, assessment) =>
      assessment.verdict === 'agree' && !reviewers.has(assessment.reviewer) ? total + 1 : total,
    0,
  )
}

interface FindingTarget {
  row: RunRow
  reviewers: Set<string>
}

function targetsForFinding(
  finding: FindingRow,
  reviewerRows: Map<string, RunRow>,
): Map<string, FindingTarget> {
  const targets = new Map<string, FindingTarget>()
  for (const raiser of finding.raisedBy) {
    const row = reviewerRows.get(runKey(finding.runId, raiser.reviewer))
    if (row?.role !== 'reviewer') continue
    const target = targets.get(row.model)
    if (target) {
      target.reviewers.add(raiser.reviewer)
    } else {
      targets.set(row.model, { row, reviewers: new Set([raiser.reviewer]) })
    }
  }
  return targets
}

function accumulateFindingForSeat(
  seat: SeatAggregates,
  finding: FindingRow,
  target: FindingTarget,
): void {
  accumulateFinding(seat, finding)
  // Only v2 distinguishes a checked acceptance from a verification exemption.
  if (target.row.contractVersion === 2 && finding.outcome !== 'dropped') {
    seat.v2Eligible += 1
    if (finding.outcome !== 'retained-unverified') seat.v2Checked += 1
  }
  if (raisingVendors(finding) === 1 && !target.row.costUnknown && target.row.costUsd > 0) {
    if (finding.outcome === 'accepted') seat.knownCostUnique += 1
    if (finding.outcome === 'accepted' || finding.outcome === 'retained-unverified')
      seat.knownCostUniqueRetained += 1
  }
  seat.peerAgreement += peerAgreementReceived(finding, target.reviewers)
  const week = weekFor(seat, target.row.recordedAt)
  accumulateFinding(week, finding)
}

export function computeSeatMetrics(
  runs: RunRow[],
  findings: FindingRow[],
  pivot: Pivot,
  // The findings endpoint returns findings by their own RecordedAt, which is reset on every re-post,
  // so a run older than this UTC date can still have findings inside the window and would be
  // miscounted as counts-only. Runs are windowed by their RecordedAt instead, so the metrics and
  // the drill-down (SeatsTab) both describe the runs recorded since this date.
  since?: string,
): SeatMetrics[] {
  if (since !== undefined) runs = runs.filter((row) => row.recordedAt >= since)
  const seats = new Map<string, SeatAggregates>()
  const reviewerRows = new Map<string, RunRow>()
  // From the stored marker, not from finding rows, so a clean run posted as [] is detailed. Any row
  // of a run carrying it marks the whole run. Mirrors SeatMetricsCalculator.DetailedRunIds.
  const detailedRunIds = new Set(runs.filter((row) => row.findingsCaptured).map((row) => row.runId))

  const seatFor = (model: string): SeatAggregates => {
    const existing = seats.get(model)
    if (existing) return existing
    const created = emptySeat(model)
    seats.set(model, created)
    return created
  }

  for (const row of runs) {
    if (row.role !== 'reviewer') continue
    const key = runKey(row.runId, row.reviewer)
    if (!reviewerRows.has(key)) reviewerRows.set(key, row)

    accumulateRun(seatFor(row.model), row, detailedRunIds)
  }

  for (const finding of findings) {
    const targets = targetsForFinding(finding, reviewerRows)
    for (const [model, target] of targets) {
      accumulateFindingForSeat(seatFor(model), finding, target)
    }
  }

  return [...seats.values()]
    .toSorted((a, b) => a.label.localeCompare(b.label))
    .map((seat) => {
      // Finding rows only: `accepted` also carries counts-only runs' accepted totals, which have
      // no refuted counterpart and would understate the rate for a seat with older runs.
      const settled = seat.unique + seat.corroborated + seat.refuted
      return {
        key: seat.key,
        label: seat.label,
        mixed: seat.mixed,
        runs: seat.runs,
        raised: seat.raised,
        accepted: seat.accepted,
        unique: seat.unique,
        corroborated: seat.corroborated,
        peerAgreement: seat.peerAgreement,
        refuted: seat.refuted,
        dropped: seat.dropped,
        indeterminate: seat.indeterminate,
        retainedUnverified: seat.retainedUnverified,
        uniqueUnverified: seat.uniqueUnverified,
        verificationCoverage: seat.v2Eligible === 0 ? null : seat.v2Checked / seat.v2Eligible,
        costPerUniqueRetained:
          seat.knownCostUniqueRetained === 0
            ? null
            : seat.detailedKnownCostUsd / seat.knownCostUniqueRetained,
        falsePositiveRate: settled === 0 ? null : seat.refuted / settled,
        acceptanceRate: seat.raised === 0 ? null : seat.accepted / seat.raised,
        knownCostUsd: seat.knownCostUsd,
        unknownCostRuns: seat.unknownCostRuns,
        costPerUnique:
          seat.knownCostUnique === 0 || seat.detailedKnownCostUsd === 0
            ? null
            : seat.detailedKnownCostUsd / seat.knownCostUnique,
        countsOnlyRuns: seat.countsOnlyRuns,
        smallSample: seat.runs < 5,
        byWeek: [...seat.byWeek.entries()]
          .toSorted(([a], [b]) => a.localeCompare(b))
          .map(([week, values]) => ({
            week,
            costUsd: values.costUsd,
            influence: influenceFor(seat, values, pivot),
          })),
      }
    })
}
