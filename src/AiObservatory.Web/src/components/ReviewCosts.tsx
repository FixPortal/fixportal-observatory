import { useQuery } from '@tanstack/react-query'
import { useState } from 'react'
import { getReviewCosts, type ReviewCostReport } from '../api/client'
import { Button } from '../design/Button'

const usd = (n: number | null) =>
  n == null ? 'Unknown' : n > 0 && n < 0.01 ? '<$0.01' : '$' + n.toFixed(2)

function CallResults({ data }: { readonly data: ReviewCostReport }) {
  if (!data.calls.length) return <p>No recorded invocations for this selection. Cost is unknown.</p>
  return (
    <>
      <p role="status">
        Known API equivalent <strong>{usd(data.knownUsd)}</strong> · {data.calls.length} recorded{' '}
        {data.calls.length === 1 ? 'call' : 'calls'} · {data.partialCalls} partial ·{' '}
        {data.unknownCalls} unpriced
      </p>
      <p>
        Subscription subset <strong>{usd(data.subscriptionUsd)}</strong> · {data.subscriptionCalls}{' '}
        recorded · {data.subscriptionGaps} partial or unpriced · {data.unknownFunding} with unknown
        funding excluded
      </p>
      <p className="panel-note">
        Standard global token prices at call time. Coverage outside these records is unverified.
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
          setRange({
            from: field('from'),
            until: field('until'),
            runId: field('runId'),
            vendor: field('vendor'),
          })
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
      {report.data && !report.isError && (
        <>
          <CallResults data={report.data} />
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
