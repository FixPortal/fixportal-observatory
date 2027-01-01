import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { fireEvent, render, screen } from '@testing-library/react'
import { expect, test, vi } from 'vitest'
import { getReviewCosts } from '../api/client'
import { ReviewCosts } from './ReviewCosts'

vi.mock('../api/client', () => ({ getReviewCosts: vi.fn() }))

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
        models: [],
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
})
