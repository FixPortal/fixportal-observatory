import { useQuery } from '@tanstack/react-query'
import { useState } from 'react'
import { getSourceStatuses, getReviewCosts, type ReviewCostReport } from '../api/client'
import { Button } from '../design/Button'

const usd = (n: number | null) =>
  n == null ? 'Unknown' : n > 0 && n < 0.01 ? '<$0.01' : '$' + n.toFixed(2)

function Coverage({ data }: { readonly data: ReviewCostReport }) {
  const statuses = useQuery({
    queryKey: ['source-statuses'],
    queryFn: getSourceStatuses,
    refetchOnMount: 'always',
  })
  const delivery =
    statuses.data?.filter(
      (s) => s.sourceId.startsWith('review-delivery@') && (s.status !== 'fresh' || s.heldFiles),
    ) ?? []
  const a = data.activity
  if (!a)
    return (
      <>
        <CallResults data={data} />
        <p>Expected activity unknown.</p>
      </>
    )
  const incomplete = a.pending + a.absent + a.inProgress + data.unknownCalls + data.partialCalls
  const gaps = [data.roleGaps, data.missingParticipants, data.verificationGaps].some((rows) =>
    Boolean(rows?.length),
  )
  const missingRates = new Set(
    data.calls.flatMap((c) =>
      c.models
        .filter((m) => m.gap === 'no-applicable-rate' || m.gap === 'catalog-postdates-call')
        .map((m) => c.vendor + ' / ' + m.model),
    ),
  )
  const sources = new Set(
    data.calls.flatMap((c) => c.models.flatMap((m) => (m.sourceId ? [m.sourceId] : []))),
  )
  const degraded =
    statuses.data?.filter((s) => sources.has(s.sourceId) && s.status !== 'fresh') ?? []
  const uncertain = delivery.length > 0 || !statuses.isSuccess || degraded.length > 0
  let label = 'Declared roles covered in this window'
  if (!a.declared || a.unplanned || !a.roleExpectations || uncertain)
    label = 'Expected activity only partly known'
  if (incomplete || gaps || a.problemGroups.length || data.chunkGaps?.length)
    label = 'Incomplete accounting'
  const earlierRates = data.calls.filter((c) =>
    c.models.some(
      (m) =>
        m.apiUsd != null &&
        m.catalogObservedAt &&
        Date.parse(m.catalogObservedAt.slice(0, 10)) < Date.parse(c.occurredAt.slice(0, 10)),
    ),
  ).length
  return (
    <>
      <CallResults data={data} pricingWarning={degraded.length > 0 || statuses.isError} />
      {!!earlierRates && (
        <p>
          {earlierRates} {earlierRates === 1 ? 'call uses' : 'calls use'} prices observed before the
          call date. Check the catalog timestamps in contributing calls.
        </p>
      )}
      <p>
        <strong>{label}</strong> · {a.declared} planned · {a.pending} pending · {a.absent} absent
        from selection · {a.skipped} skipped · {a.inProgress} unfinished · {a.unplanned} without
        plan
      </p>
      <p>
        Complete usage counters for {a.measured} of {data.calls.length} recorded calls. Plans cover
        declared activities only. A role match cannot verify the number of calls.
      </p>
      <ReviewGaps data={data} />
      {statuses.isError && <p role="alert">Pricing and review delivery status unavailable.</p>}
      {delivery.map((s) => (
        <p role="alert" key={s.sourceId}>
          {s.sourceId} · {s.status} · {s.heldFiles ?? 'Unknown'} pending or quarantined files across
          all dates and runs.
        </p>
      ))}
      {!!degraded.length && (
        <p role="alert">
          Check pricing refresh.{' '}
          {degraded
            .map(
              (s) =>
                s.sourceId +
                ' · ' +
                s.status +
                ' · consecutive failures ' +
                String(s.consecutiveFailureCount),
            )
            .join(', ')}
          . Retained rates may still apply.
        </p>
      )}
      {!!missingRates.size && (
        <p role="alert">Missing applicable pricing for {[...missingRates].join(', ')}.</p>
      )}
      <PlanGaps activity={a} />
    </>
  )
}

function ReviewGaps({ data }: { readonly data: ReviewCostReport }) {
  return (
    <>
      {data.verificationGaps?.map((g) => (
        <p role="alert" key={JSON.stringify(g)}>
          {g.runId} · {g.chunkId} · {g.recorded} completed verifier{' '}
          {g.recorded === 1 ? 'call' : 'calls'} across vendors in this window for {g.findings}{' '}
          accepted or refuted findings. Check for batched verification or missing calls.
        </p>
      ))}
      {data.chunkGaps?.map((c) => (
        <p key={JSON.stringify(c)}>
          {c.runId} · {c.reviewer} · Calls recorded for {c.observed} of {c.chunkCount} reported
          chunks in this window.
        </p>
      ))}
      {!!data.roleGaps?.length && (
        <details>
          <summary>
            {data.roleGaps.length} expected roles without a call or explicit skip across vendors
          </summary>
          <ul>
            {data.roleGaps.map((g) => (
              <li key={JSON.stringify(g)}>
                {g.runId} · {g.chunk ?? 'whole run'} · {g.role}
              </li>
            ))}
          </ul>
        </details>
      )}
    </>
  )
}

function PlanGaps({
  activity: a,
}: {
  readonly activity: NonNullable<ReviewCostReport['activity']>
}) {
  if (!a.excluded.length && !a.problemGroups.length) return null
  return (
    <details>
      <summary>Activity gaps and skips</summary>
      <ul>
        {a.problemGroups.map((g) => (
          <li key={JSON.stringify(g.key)}>
            {g.key.runId} {g.key.chunk} · {g.key.vendor} · {g.received} of {g.expected} in window{' '}
            {g.conflict && ' · inconsistent plan'}
          </li>
        ))}
        {a.excluded.map((c) => (
          <li key={c.invocationId}>
            {c.runId} {c.chunk} · {c.actor} · {c.role} / {c.phase} · {c.status}
          </li>
        ))}
      </ul>
    </details>
  )
}

function CallResults({
  data,
  pricingWarning,
}: {
  readonly data: ReviewCostReport
  readonly pricingWarning?: boolean
}) {
  if (!data.calls.length) return <p>No recorded invocations for this selection. Cost is unknown.</p>
  return (
    <>
      <p role="status">
        Known API equivalent <strong>{usd(data.knownUsd)}</strong> · {data.calls.length} recorded{' '}
        {data.calls.length === 1 ? 'call' : 'calls'} · {data.partialCalls} partial ·{' '}
        {data.unknownCalls} unpriced
        {pricingWarning && ' · Pricing refresh uncertain'}
      </p>
      <p>
        Subscription subset <strong>{usd(data.subscriptionUsd)}</strong> · {data.subscriptionCalls}{' '}
        recorded · {data.subscriptionGaps} partial or unpriced · {data.unknownFunding} with unknown
        funding excluded
      </p>
      <p className="panel-note">
        Standard global token prices at call time. Coverage outside these records is unverified.
        Subscription identifies the reported access route. Overage and credit use may be unknown.
        Billed amounts and estimates are separate comparisons.
      </p>
      <details>
        <summary>Contributing calls</summary>
        <div className="table-scroll">
          <table>
            <thead>
              <tr>
                <th>Run / chunk</th>
                <th>Vendor / actor</th>
                <th>Role / phase</th>
                <th>Model and API equivalent</th>
                <th>Funding / status</th>
                <th>Other USD evidence</th>
              </tr>
            </thead>
            <tbody>
              {data.calls.map((c) => (
                <tr key={c.invocationId}>
                  <td>
                    {c.runId} {c.chunk}
                    <br />
                    {c.occurredAt}
                  </td>
                  <td>
                    {c.vendor} / {c.actor}
                  </td>
                  <td>
                    {c.role} / {c.phase}
                  </td>
                  <td>
                    {!c.models.length && 'Unknown · no measured usage'}
                    {c.models.map((m) => (
                      <details key={m.model}>
                        <summary>
                          {m.model} · {usd(m.apiUsd)} {m.gap}
                        </summary>
                        Input {m.input ?? '—'} · output {m.output ?? '—'} · cache reads{' '}
                        {m.read ?? '—'} · writes {m.write ?? '—'} (1h {m.write1h ?? '—'})<br />
                        {m.rateKey} {m.pricingDate} {m.snapshotId}
                        {m.catalogObservedAt && <> · Catalog observed {m.catalogObservedAt}</>}
                        {m.pricingRuleVersion && <> · rule {m.pricingRuleVersion}</>}
                      </details>
                    ))}
                    {c.reason}
                  </td>
                  <td>
                    {c.funding} / {c.status}
                  </td>
                  <td>
                    Billed {usd(c.billedUsd)}
                    <br />
                    Client estimate {usd(c.clientUsd)}
                    <br />
                    Provider estimate {usd(c.providerUsd)}
                    <br />
                    Heuristic {usd(c.heuristicUsd)}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </details>
    </>
  )
}

export function ReviewCosts() {
  const [range, setRange] = useState<{
    from: string
    until: string
    runId: string
    vendor: string
  }>()
  const report = useQuery({
    queryKey: ['review-costs', range],
    queryFn: () => (range ? getReviewCosts(range) : Promise.reject(new Error('Select dates'))),
    enabled: !!range,
  })
  return (
    <details className="panel">
      <summary>API equivalent by invocation</summary>
      <form
        onChange={() => {
          setRange(undefined)
        }}
        onSubmit={(event) => {
          event.preventDefault()
          const input = new FormData(event.currentTarget)
          const field = (name: string) => {
            const v = input.get(name)
            return typeof v === 'string' ? v.trim() : ''
          }
          const selection = {
            from: field('from'),
            until: field('until'),
            runId: field('runId'),
            vendor: field('vendor'),
          }
          if (
            range?.from === selection.from &&
            range.until === selection.until &&
            range.runId === selection.runId &&
            range.vendor === selection.vendor
          ) {
            void report.refetch()
          } else {
            setRange(selection)
          }
        }}
      >
        <label>
          From UTC <input type="date" name="from" required />
        </label>{' '}
        <label>
          Until UTC (exclusive) <input type="date" name="until" required />
        </label>{' '}
        <label>
          Run ID <input name="runId" placeholder="All runs" />
        </label>{' '}
        <label>
          Vendor <input name="vendor" placeholder="All vendors" />
        </label>{' '}
        <Button type="submit">Calculate</Button>
      </form>
      {report.isFetching && <p role="status">Loading calls…</p>}
      {report.isError && (
        <p role="alert">Cost evidence unavailable. Check the dates and server connection.</p>
      )}
      {report.isSuccess && !report.isFetching && (
        <>
          <Coverage data={report.data} />
          {!!report.data.missingParticipants?.length && (
            <details>
              <summary>
                {report.data.missingParticipants.length} of {report.data.participantRows}{' '}
                participant rows recorded in this window have no matching call
              </summary>
              <ul>
                {report.data.missingParticipants.map((p) => (
                  <li key={JSON.stringify(p)}>
                    {p.runId} · {p.reviewer} · {p.role}
                  </li>
                ))}
              </ul>
            </details>
          )}
        </>
      )}
    </details>
  )
}
