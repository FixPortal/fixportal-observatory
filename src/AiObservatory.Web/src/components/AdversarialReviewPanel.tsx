import { useMemo, useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { useAdversarialReviewRuns, useAdversarialReviewStats } from '../api/queries'
import { deleteAdversarialReviewRun, type AdversarialReviewStats } from '../api/client'
import { participantColor } from '../theme/providerColors'
import { providerDisplayName } from '../config/providers'
import { CollapsiblePanel } from './CollapsiblePanel'
import { Button } from '../design/Button'
import { isReadonly } from '../auth/msal'
import {
  groupRuns,
  formatSeconds,
  formatMinutes,
  bankersRound,
  type RunGroup,
} from './adversarialReviewGrouping'
import {
  filterStats,
  sortStats,
  filterRunGroups,
  filterRunGroupsByStatus,
  sortRunGroups,
} from './adversarialReviewSort'
import type {
  StatsSortField,
  RunSortField,
  SortDirection,
  CompletenessFilter,
  ValidityFilter,
} from './adversarialReviewSort'
import { GitHubSortableHeader } from './GitHubSortableHeader'
import { SearchIcon } from '../design/SearchIcon'
import { ReviewCosts } from './ReviewCosts'
import { SeatsTab } from './SeatsTab'

const PUTATIVE_NOTE =
  '~ legacy Anthropic estimate. Other legacy amounts have no verified valuation basis.'

// recordedAt is a UTC (Z-suffixed) NodaTime Instant. Slicing the string showed the UTC
// wall-clock as if local (an hour early under BST); format it in the viewer's local zone.
const RECORDED_AT_FMT = new Intl.DateTimeFormat(undefined, {
  year: 'numeric',
  month: '2-digit',
  day: '2-digit',
  hour: '2-digit',
  minute: '2-digit',
  hour12: false,
})
function formatRecordedAt(iso: string): string {
  const d = new Date(iso)
  return Number.isNaN(d.getTime()) ? iso.slice(0, 16).replace('T', ' ') : RECORDED_AT_FMT.format(d)
}

// Legacy convention only. No vendor label proves that a dollar figure was billed.
function isPutativeCost(reviewer: string): boolean {
  return reviewer === 'anthropic'
}
// Only a figure that is actually shown can be an estimate; an unknown cost displays no number.
const isPutativeStat = (s: AdversarialReviewStats) =>
  s.unknownCostRuns < s.runCount && isPutativeCost(s.reviewer)
const isPutativeParticipant = (p: { reviewer: string; costUnknown: boolean }) =>
  !p.costUnknown && isPutativeCost(p.reviewer)

function formatCost(n: number | null | undefined, estimated = false): string {
  if (n == null) return '—'
  return `${estimated ? '~' : ''}$${bankersRound(n, 2).toFixed(2)}`
}
// A group with no known-cost run has no cost to show: say so rather than "—" or $0. When some
// runs were excluded from the average, say how many.
function formatStatCost(
  n: number | null | undefined,
  s: Pick<AdversarialReviewStats, 'runCount' | 'unknownCostRuns'>,
  estimated = false,
): string {
  if (s.unknownCostRuns >= s.runCount) return 'Unknown'
  const text = formatCost(n, estimated)
  return s.unknownCostRuns > 0 ? `${text} (${s.unknownCostRuns} unknown excluded)` : text
}
function formatAverageCount(n: number | null | undefined): string {
  if (n == null) return '—'
  return bankersRound(n, 1).toFixed(1)
}

function RunSummary({ group }: { group: RunGroup }) {
  const t = group.totals
  // Only participants whose cost is in the total can make it an estimate.
  const hasPutativeCost = group.participants.some(isPutativeParticipant)
  return (
    <span className="adv-run__summary">
      {group.summary && <span className="adv-run__meta">{formatRecordedAt(group.recordedAt)}</span>}
      {group.repo && <span className="adv-run__meta">{group.repo}</span>}
      {group.chunkCount != null && (
        <span
          className="adv-run__meta"
          title="Batched review: a large diff split into cohesive chunks, each a full panel run, summed per participant."
        >
          aggregate of {group.chunkCount} chunks
        </span>
      )}
      <span
        className={`adv-run__badge ${group.isComplete ? 'adv-run__badge--ok' : 'adv-run__badge--warn'}`}
      >
        {group.isComplete ? 'complete' : 'incomplete'}
      </span>
      {!group.isComplete && <span className="adv-run__meta">{group.statusReason}</span>}
      <span className="adv-run__totals">
        raised <b>{t.raised}</b> · accepted <b>{t.accepted}</b> ·{' '}
        <b title={hasPutativeCost ? PUTATIVE_NOTE : undefined}>
          {t.costUsd == null ? 'Unknown' : formatCost(t.costUsd, hasPutativeCost)}
        </b>{' '}
        {t.costUsd != null && t.unknownCostRuns > 0 && (
          <span className="adv-run__meta">+ {t.unknownCostRuns} unknown</span>
        )}{' '}
        · <b>{formatSeconds(t.durationMs)}</b>
      </span>
    </span>
  )
}

interface StatsTableProps {
  stats: AdversarialReviewStats[]
  isLoading: boolean
  isError: boolean
}

function StatsTable({ stats, isLoading, isError }: StatsTableProps) {
  const [query, setQuery] = useState('')
  const [sortField, setSortField] = useState<StatsSortField>('reviewer')
  const [sortDirection, setSortDirection] = useState<SortDirection>('asc')
  const visible = useMemo(
    () => sortStats(filterStats(stats, query), sortField, sortDirection),
    [stats, query, sortField, sortDirection],
  )
  const handleSort = (field: StatsSortField) => {
    if (sortField === field) setSortDirection((prev) => (prev === 'asc' ? 'desc' : 'asc'))
    else {
      setSortField(field)
      setSortDirection('desc')
    }
  }

  if (isLoading) return <p className="panel-empty">Loading review stats...</p>
  if (isError) return <p className="panel-empty">Couldn’t load review stats — try refreshing.</p>
  if (stats.length === 0)
    return <p className="panel-empty">No adversarial-review runs recorded yet.</p>

  return (
    <>
      <div className="breakdown-controls">
        <div className="breakdown-search-container">
          <SearchIcon />
          <input
            type="text"
            placeholder="Search reviewer or model..."
            value={query}
            onChange={(e) => {
              setQuery(e.target.value)
            }}
            className="breakdown-search"
            aria-label="Search stats by reviewer or model"
          />
        </div>
      </div>
      {visible.length === 0 ? (
        <p className="panel-empty">No matching stats found.</p>
      ) : (
        <div className="model-table-wrap">
          <table className="model-table">
            <thead>
              <tr>
                <GitHubSortableHeader
                  field="reviewer"
                  label="Reviewer"
                  sortField={sortField}
                  sortDirection={sortDirection}
                  onSort={handleSort}
                />
                <GitHubSortableHeader
                  field="model"
                  label="Model"
                  sortField={sortField}
                  sortDirection={sortDirection}
                  onSort={handleSort}
                />
                <GitHubSortableHeader
                  field="runCount"
                  label="Runs"
                  sortField={sortField}
                  sortDirection={sortDirection}
                  onSort={handleSort}
                />
                <GitHubSortableHeader
                  field="avgCostPerRun"
                  label="Avg cost/run"
                  sortField={sortField}
                  sortDirection={sortDirection}
                  onSort={handleSort}
                />
                <GitHubSortableHeader
                  field="avgIssuesRaised"
                  label="Avg raised"
                  sortField={sortField}
                  sortDirection={sortDirection}
                  onSort={handleSort}
                />
                <GitHubSortableHeader
                  field="avgIssuesAccepted"
                  label="Avg accepted"
                  sortField={sortField}
                  sortDirection={sortDirection}
                  onSort={handleSort}
                />
                <GitHubSortableHeader
                  field="avgCostPerAcceptedFinding"
                  label="Avg cost/finding"
                  sortField={sortField}
                  sortDirection={sortDirection}
                  onSort={handleSort}
                />
                <GitHubSortableHeader
                  field="avgDurationMs"
                  label="Avg dur"
                  sortField={sortField}
                  sortDirection={sortDirection}
                  onSort={handleSort}
                />
              </tr>
            </thead>
            <tbody>
              {visible.map((s) => (
                <tr key={`${s.reviewer}|${s.model}|${s.role}`}>
                  <td>
                    <span
                      className="model-table__dot"
                      style={{ background: participantColor(s.reviewer, s.role) }}
                      title={`${s.reviewer} ${s.role}`}
                    />
                    {providerDisplayName(s.reviewer)}
                    {s.role === 'judge' && ' (judge)'}
                  </td>
                  <td>{s.model}</td>
                  <td>{s.runCount}</td>
                  <td title={isPutativeStat(s) ? PUTATIVE_NOTE : undefined}>
                    {formatStatCost(s.avgCostPerRun, s, isPutativeStat(s))}
                  </td>
                  <td>{formatAverageCount(s.avgIssuesRaised)}</td>
                  <td>{formatAverageCount(s.avgIssuesAccepted)}</td>
                  <td title={isPutativeStat(s) ? PUTATIVE_NOTE : undefined}>
                    {formatStatCost(s.avgCostPerAcceptedFinding, s, isPutativeStat(s))}
                  </td>
                  <td>{formatMinutes(s.avgDurationMs)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </>
  )
}

interface RunsListProps {
  groups: RunGroup[]
  isLoading: boolean
  isError: boolean
}

function RunsList({ groups, isLoading, isError }: RunsListProps) {
  const qc = useQueryClient()
  const [query, setQuery] = useState('')
  const [sortField, setSortField] = useState<RunSortField>('recordedAt')
  const [sortDirection, setSortDirection] = useState<SortDirection>('desc')
  const [completeness, setCompleteness] = useState<CompletenessFilter>('all')
  const [validity, setValidity] = useState<ValidityFilter>('all')
  const [confirmDeleteRunId, setConfirmDeleteRunId] = useState<string | null>(null)
  const visible = useMemo(
    () =>
      sortRunGroups(
        filterRunGroupsByStatus(filterRunGroups(groups, query), completeness, validity),
        sortField,
        sortDirection,
      ),
    [groups, query, completeness, validity, sortField, sortDirection],
  )

  const deleteRun = useMutation({
    mutationFn: deleteAdversarialReviewRun,
    onSuccess: () => {
      void qc.invalidateQueries({ queryKey: ['adversarial-review-runs'] })
      void qc.invalidateQueries({ queryKey: ['adversarial-review-stats'] })
      void qc.invalidateQueries({ queryKey: ['review-costs'] })
      setConfirmDeleteRunId(null)
    },
  })

  if (isLoading) return <p className="panel-empty">Loading runs...</p>
  if (isError) return <p className="panel-empty">Couldn’t load runs — try refreshing.</p>
  if (groups.length === 0) return <p className="panel-empty">No runs recorded yet.</p>

  return (
    <>
      <div className="breakdown-controls">
        <div className="breakdown-search-container">
          <SearchIcon />
          <input
            type="text"
            placeholder="Search repo or summary..."
            value={query}
            onChange={(e) => {
              setQuery(e.target.value)
            }}
            className="breakdown-search"
            aria-label="Search runs by repo or summary"
          />
        </div>
        <select
          value={completeness}
          onChange={(e) => {
            setCompleteness(e.target.value as CompletenessFilter)
          }}
          className="breakdown-sort__field"
          aria-label="Filter runs by completeness"
        >
          <option value="all">All runs</option>
          <option value="complete">Complete only</option>
          <option value="incomplete">Incomplete only</option>
        </select>
        <select
          value={validity}
          onChange={(e) => {
            setValidity(e.target.value as ValidityFilter)
          }}
          className="breakdown-sort__field"
          aria-label="Filter runs by validity"
        >
          <option value="all">All runs</option>
          <option value="valid">Valid only</option>
          <option value="invalid">Invalid only</option>
        </select>
        <div className="breakdown-sort">
          <select
            value={sortField}
            onChange={(e) => {
              setSortField(e.target.value as RunSortField)
            }}
            className="breakdown-sort__field"
            aria-label="Sort runs by"
          >
            <option value="recordedAt">Date</option>
            <option value="repo">Repo</option>
            <option value="raised">Raised</option>
            <option value="accepted">Accepted</option>
            <option value="costUsd">Cost</option>
            <option value="durationMs">Duration</option>
          </select>
          <button
            type="button"
            className="breakdown-sort__direction"
            onClick={() => {
              setSortDirection((prev) => (prev === 'asc' ? 'desc' : 'asc'))
            }}
            aria-label={`Sort direction: ${sortDirection === 'asc' ? 'ascending' : 'descending'}`}
          >
            {sortDirection === 'asc' ? '▲' : '▼'}
          </button>
        </div>
      </div>
      {visible.length === 0 ? (
        <p className="panel-empty">No matching runs found.</p>
      ) : (
        visible.map((group) => (
          <CollapsiblePanel
            key={group.runId}
            id={`adv-run-${group.runId}`}
            title={group.summary ?? formatRecordedAt(group.recordedAt)}
            summary={<RunSummary group={group} />}
          >
            {!isReadonly && (
              <div className="adv-run__actions">
                {confirmDeleteRunId === group.runId ? (
                  <span>
                    Remove this sweep and every participant's numbers? This permanently deletes the
                    cost evidence and blocks future submissions for this run ID.{' '}
                    <Button
                      variant="danger"
                      onClick={() => {
                        deleteRun.mutate(group.runId)
                      }}
                      disabled={deleteRun.isPending}
                    >
                      {deleteRun.isPending ? 'Removing…' : 'Confirm remove'}
                    </Button>{' '}
                    <Button
                      variant="ghost"
                      onClick={() => {
                        setConfirmDeleteRunId(null)
                      }}
                    >
                      Cancel
                    </Button>
                  </span>
                ) : (
                  <Button
                    variant="ghost"
                    onClick={() => {
                      setConfirmDeleteRunId(group.runId)
                    }}
                  >
                    Remove sweep
                  </Button>
                )}
                {deleteRun.isError && deleteRun.variables === group.runId && (
                  <p className="panel-empty">Couldn’t remove the sweep — try again.</p>
                )}
              </div>
            )}
            <div className="model-table-wrap">
              <table className="model-table">
                <thead>
                  <tr>
                    <th>Reviewer</th>
                    <th>Model</th>
                    <th>Raised</th>
                    <th>Accepted</th>
                    <th>Cost</th>
                    <th>Cost/finding</th>
                    <th>Duration</th>
                  </tr>
                </thead>
                <tbody>
                  {group.participants.map((p) => (
                    <tr key={p.id}>
                      <td>
                        <span
                          className="model-table__dot"
                          style={{ background: participantColor(p.reviewer, p.role) }}
                          title={`${p.reviewer} ${p.role}`}
                        />
                        {providerDisplayName(p.reviewer)}
                        {p.role === 'judge' && ' (judge)'}
                      </td>
                      <td>{p.model}</td>
                      <td>{p.role === 'judge' ? '—' : p.issuesRaised}</td>
                      <td>{p.role === 'judge' ? '—' : p.issuesAccepted}</td>
                      <td title={isPutativeParticipant(p) ? PUTATIVE_NOTE : undefined}>
                        {p.costUnknown
                          ? 'Unknown'
                          : formatCost(p.costUsd, isPutativeCost(p.reviewer))}
                      </td>
                      <td title={isPutativeParticipant(p) ? PUTATIVE_NOTE : undefined}>
                        {p.role === 'judge'
                          ? '—'
                          : p.costUnknown
                            ? 'Unknown'
                            : formatCost(p.costPerAcceptedFinding, isPutativeCost(p.reviewer))}
                      </td>
                      <td>{formatSeconds(p.reviewDurationMs)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          </CollapsiblePanel>
        ))
      )}
    </>
  )
}

export function AdversarialReviewPanel() {
  const { stats, isError: statsError, isLoading: statsLoading } = useAdversarialReviewStats()
  const { runs, isError: runsError, isLoading: runsLoading } = useAdversarialReviewRuns()
  const groups = useMemo(() => groupRuns(runs), [runs])
  const [view, setView] = useState<'overview' | 'seats'>('overview')

  return (
    <div className="adv-review-panel">
      <div className="fpds-tab-list" role="tablist" aria-label="Adversarial review views">
        <button
          type="button"
          role="tab"
          id="adversarial-review-tab-overview"
          aria-selected={view === 'overview'}
          aria-controls="adversarial-review-panel-overview"
          className="fpds-tab"
          onClick={() => {
            setView('overview')
          }}
        >
          Overview
        </button>
        <button
          type="button"
          role="tab"
          id="adversarial-review-tab-seats"
          aria-selected={view === 'seats'}
          aria-controls="adversarial-review-panel-seats"
          className="fpds-tab"
          onClick={() => {
            setView('seats')
          }}
        >
          Seats
        </button>
      </div>

      {view === 'overview' ? (
        <div
          id="adversarial-review-panel-overview"
          role="tabpanel"
          aria-labelledby="adversarial-review-tab-overview"
        >
          <ReviewCosts />
          <p className="panel-note">
            Complete refers to workflow participation. Legacy participant costs may be estimates.
            Missing calls and unknown amounts are excluded. These figures do not establish billed
            spend.
          </p>
          <div className="panel">
            <div className="panel-title">Stats by reviewer &amp; model</div>
            <StatsTable stats={stats} isLoading={statsLoading} isError={statsError} />
          </div>

          <div className="panel">
            <div className="panel-title">Recent runs</div>
            <RunsList groups={groups} isLoading={runsLoading} isError={runsError} />
          </div>
        </div>
      ) : (
        <div
          id="adversarial-review-panel-seats"
          role="tabpanel"
          aria-labelledby="adversarial-review-tab-seats"
        >
          <SeatsTab runs={runs} runsLoading={runsLoading} runsError={runsError} />
        </div>
      )}
      {(stats.some(isPutativeStat) ||
        groups.some((g) => g.participants.some(isPutativeParticipant))) && (
        <p className="panel-note">{PUTATIVE_NOTE}</p>
      )}
    </div>
  )
}
