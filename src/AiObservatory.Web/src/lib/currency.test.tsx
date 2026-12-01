import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { renderHook, waitFor } from '@testing-library/react'
import type { ReactNode } from 'react'
import { afterEach, expect, test, vi } from 'vitest'
import { formatCurrency, useUsdToGbp } from './currency'

afterEach(() => {
  vi.unstubAllGlobals()
})

function renderRate() {
  // retryDelay only: the hook sets its own retry count.
  const client = new QueryClient({ defaultOptions: { queries: { retryDelay: 0 } } })
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={client}>{children}</QueryClientProvider>
  )
  return { client, ...renderHook(() => useUsdToGbp(), { wrapper }) }
}

test('returns the fetched rate once it arrives', async () => {
  const fetchMock = vi.fn().mockResolvedValue(Response.json({ rates: { GBP: 0.5 } }))
  vi.stubGlobal('fetch', fetchMock)

  const { result } = renderRate()

  await waitFor(() => {
    expect(result.current).toBe(0.5)
  })
  expect(fetchMock).toHaveBeenCalledWith('https://api.frankfurter.dev/v1/latest?from=USD&to=GBP')
})

test.each([
  ['an HTTP error', () => Promise.resolve(new Response('', { status: 503 }))],
  ['a response without a GBP rate', () => Promise.resolve(Response.json({ rates: {} }))],
  ['a network failure', () => Promise.reject(new Error('offline'))],
])('falls back to 0.79 after %s, having retried once', async (_name, respond) => {
  const fetchMock = vi.fn().mockImplementation(respond)
  vi.stubGlobal('fetch', fetchMock)

  const { result, client } = renderRate()

  await waitFor(() => {
    expect(client.getQueryState(['fx', 'usd-gbp'])?.status).toBe('error')
  })
  expect(fetchMock).toHaveBeenCalledTimes(2)
  expect(result.current).toBe(0.79)
})

test('formats a known currency code in any case', () => {
  expect(formatCurrency(12.5, 'usd')).toBe('US$12.50')
  expect(formatCurrency(12.5, 'GBP')).toBe('£12.50')
})

test('shows a malformed currency code beside the amount instead of throwing', () => {
  expect(formatCurrency(12.5, 'pounds')).toBe('POUNDS 12.50')
})
