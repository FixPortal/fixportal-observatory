import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { expect, test, vi } from 'vitest'
import { getReviewCosts } from '../api/client'
import { ReviewCosts } from './ReviewCosts'

vi.mock('../api/client', () => ({
  getReviewCosts: vi.fn(),
  getSourceStatuses: vi.fn().mockResolvedValue([
    { sourceId: 'healthy', status: 'fresh', consecutiveFailureCount: 0 },
    { sourceId: 'demo', status: 'failing', consecutiveFailureCount: 3 },
    { sourceId: 'review-delivery@host', status: 'unavailable', heldFiles: 2 },
  ]),
}))

function calculate() {
  render(
    <QueryClientProvider client={new QueryClient()}>
      <ReviewCosts />
    </QueryClientProvider>,
  )
  fireEvent.click(screen.getByText('API equivalent by invocation'))
  fireEvent.change(screen.getByLabelText('From UTC'), { target: { value: '2026-12-01' } })
  fireEvent.change(screen.getByLabelText(/Until UTC/), { target: { value: '2027-01-01' } })
  fireEvent.change(screen.getByLabelText('Vendor'), { target: { value: 'example' } })
  fireEvent.click(screen.getByRole('button', { name: 'Calculate' }))
}

test('a zero bill and positive estimate cannot fill in a missing API quote', async () => {
  vi.mocked(getReviewCosts).mockResolvedValue({
    subscriptionUsd: null,
    subscriptionCalls: 1,
    subscriptionGaps: 1,
    unknownFunding: 0,
    knownUsd: null,
    unknownCalls: 1,
    partialCalls: 0,
    verificationGaps: [{ runId: 'r', chunkId: 'C1', recorded: 1, findings: 6 }],
    roleGaps: [{ runId: 'r', chunk: 'C1', role: 'judge' }],
    activity: {
      declared: 3,
      absent: 1,
      pending: 1,
      skipped: 0,
      inProgress: 0,
      unplanned: 0,
      measured: 0,
      problemGroups: [],
      excluded: [
        {
          invocationId: '2',
          runId: 'r',
          actor: 'a',
          role: 'auditor',
          phase: 'audit',
          chunk: null,
          status: 'planned',
        },
      ],
    },
    calls: [
      {
        invocationId: '1',
        runId: 'r',
        actor: 'a',
        chunk: null,
        phase: 'verification',
        role: 'verifier',
        vendor: 'example',
        status: 'completed',
        funding: 'subscription',
        reason: null,
        occurredAt: '2026-12-03T12:00:00Z',
        billedUsd: 0,
        clientUsd: 2,
        providerUsd: null,
        heuristicUsd: null,
        models: [
          {
            model: 'future',
            input: 2,
            output: 1,
            read: 0,
            write: 0,
            write1h: 0,
            apiUsd: null,
            sourceId: 'demo',
            snapshotId: null,
            pricingDate: null,
            rateKey: null,
            gap: 'no-applicable-rate',
          },
        ],
      },
    ],
  })
  calculate()
  expect(await screen.findByText(/Known API equivalent/)).toHaveTextContent(
    'Unknown · 1 recorded call · 0 partial · 1 unpriced',
  )
  expect(screen.getByText(/Subscription subset/)).toHaveTextContent(
    'Unknown · 1 recorded · 1 partial or unpriced',
  )
  expect(screen.getByText('Incomplete accounting')).toBeVisible()
  expect(screen.getByText(/completed verifier call/)).toHaveTextContent('for 6 accepted or refuted')
  expect(screen.getByText(/Missing applicable pricing/)).toHaveTextContent('example / future')
  expect(await screen.findByText(/Check pricing refresh/)).toHaveTextContent('demo · failing')
  expect(screen.getByText(/Known API equivalent/)).toHaveTextContent('Pricing refresh uncertain')
  expect(screen.getByText(/Check pricing refresh/)).toHaveTextContent('consecutive failures 3')
  expect(screen.getByText(/review-delivery@host/)).toHaveTextContent('2 pending or quarantined')
  fireEvent.click(screen.getByText(/expected roles without/))
  expect(screen.getByText(/C1 · judge/)).toBeVisible()
  fireEvent.click(screen.getByText('Activity gaps and skips'))
  expect(screen.getByText(/auditor \/ audit/)).toHaveTextContent('planned')
  expect(getReviewCosts).toHaveBeenCalledWith({
    from: '2026-12-01',
    until: '2027-01-01',
    runId: '',
    vendor: 'example',
  })
  fireEvent.click(screen.getByText('Contributing calls'))
  expect(screen.getByText(/Billed \$0.00/)).toHaveTextContent('Client estimate $2.00')
})

test('distinguishes absent evidence from a free month', async () => {
  vi.mocked(getReviewCosts).mockResolvedValue({
    knownUsd: null,
    subscriptionUsd: null,
    subscriptionCalls: 0,
    subscriptionGaps: 0,
    unknownFunding: 0,
    unknownCalls: 0,
    partialCalls: 0,
    calls: [],
  })
  calculate()
  expect(await screen.findByText(/No recorded invocations/)).toBeVisible()
  const previous = vi.mocked(getReviewCosts).mock.calls.length
  fireEvent.click(screen.getByRole('button', { name: 'Calculate' }))
  await waitFor(() => {
    expect(getReviewCosts).toHaveBeenCalledTimes(previous + 1)
  })
  fireEvent.change(screen.getByLabelText('Vendor'), { target: { value: 'other' } })
  expect(screen.queryByText(/No recorded invocations/)).not.toBeInTheDocument()
  expect(getReviewCosts).toHaveBeenCalledTimes(previous + 1)
  fireEvent.click(screen.getByRole('button', { name: 'Calculate' }))
  await waitFor(() => {
    expect(getReviewCosts).toHaveBeenLastCalledWith(expect.objectContaining({ vendor: 'other' }))
  })
})

test('a later healthy refresh does not hide the age of the selected rate', async () => {
  vi.mocked(getReviewCosts).mockResolvedValue({
    knownUsd: 1,
    subscriptionUsd: 1,
    subscriptionCalls: 1,
    subscriptionGaps: 0,
    partialCalls: 0,
    unknownCalls: 0,
    unknownFunding: 0,
    activity: {
      declared: 1,
      pending: 0,
      absent: 0,
      skipped: 0,
      inProgress: 0,
      measured: 1,
      unplanned: 0,
      excluded: [],
      problemGroups: [],
      roleExpectations: true,
    },
    calls: [
      {
        invocationId: '1',
        runId: 'r',
        actor: 'a',
        chunk: null,
        phase: 'verification',
        role: 'verifier',
        vendor: 'example',
        status: 'completed',
        funding: 'subscription',
        reason: null,
        occurredAt: '2026-12-03T12:00:00Z',
        billedUsd: null,
        providerUsd: null,
        clientUsd: null,
        heuristicUsd: null,
        models: [
          {
            model: 'known',
            input: 100,
            output: 1,
            read: 0,
            write: 0,
            write1h: 0,
            apiUsd: 1,
            gap: null,
            sourceId: 'healthy',
            rateKey: 'rate',
            pricingDate: '2026-12-03',
            snapshotId: 's',
            catalogObservedAt: '2026-12-01T00:00:00Z',
          },
        ],
      },
    ],
  })
  calculate()
  expect(await screen.findByText(/1 call uses prices observed/)).toBeVisible()
  fireEvent.click(screen.getByText('Contributing calls'))
  fireEvent.click(screen.getByText(/known · \$1.00/))
  expect(screen.getByText(/Catalog observed/)).toHaveTextContent('2026-12-01T00:00:00Z')
})
