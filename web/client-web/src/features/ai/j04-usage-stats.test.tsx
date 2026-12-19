// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'

const apiGet = vi.hoisted(() => vi.fn())

vi.mock('@/api/client', () => ({
  ApiError: class ApiError extends Error {},
  apiDelete: vi.fn(),
  apiGet,
  apiPost: vi.fn(),
  apiPut: vi.fn(),
  fetchBlob: vi.fn(),
}))

import { aiApi } from './api'
import { Statistics } from './ai-settings-page'

afterEach(() => {
  cleanup()
  apiGet.mockReset()
})

describe('J04 AI usage statistics query', () => {
  it('passes the selected time range to the existing usage summary endpoint', async () => {
    apiGet.mockResolvedValue({ requestCount: 0 })
    const signal = new AbortController().signal

    await aiApi.usage({
      from: '2026-12-01T00:00:00.000Z',
      to: '2026-12-07T23:59:59.999Z',
    }, signal)

    expect(apiGet).toHaveBeenCalledWith(
      '/api/v1/ai/usage/summary?from=2026-12-01T00%3A00%3A00.000Z&to=2026-12-07T23%3A59%3A59.999Z',
      { signal },
    )
  })

  it('keeps the legacy signal-only usage call cancellable', async () => {
    apiGet.mockResolvedValue({ requestCount: 0 })
    const signal = new AbortController().signal

    await aiApi.usage(signal)

    expect(apiGet).toHaveBeenCalledWith('/api/v1/ai/usage/summary', { signal })
  })

  it('applies an inclusive date range from the statistics page', async () => {
    apiGet.mockResolvedValue({
      requestCount: 1,
      successCount: 1,
      failureCount: 0,
      runningCount: 0,
      promptTokens: 2,
      completionTokens: 3,
      totalTokens: 5,
      estimatedCost: 0,
      byModel: [],
      byModule: [],
      byPurpose: [],
      byStatus: [],
      unknownTokenUsageCount: 0,
      knownCostRequestCount: 0,
      averageDurationMs: 12,
    })
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    render(<QueryClientProvider client={client}><Statistics prefix={['ai', 'user']} /></QueryClientProvider>)

    await screen.findByText('记录数')
    fireEvent.change(screen.getByLabelText('开始日期'), { target: { value: '2026-12-01' } })
    fireEvent.change(screen.getByLabelText('结束日期'), { target: { value: '2026-12-07' } })
    fireEvent.click(screen.getByRole('button', { name: '应用筛选' }))
    await waitFor(() => expect(apiGet).toHaveBeenCalledTimes(2))

    expect(apiGet.mock.calls[0]![0]).toBe('/api/v1/ai/usage/summary')
    const requestUrl = new URL(apiGet.mock.calls[1]![0], 'https://example.test')
    expect(requestUrl.pathname).toBe('/api/v1/ai/usage/summary')
    expect(requestUrl.searchParams.get('from')).toBe(new Date(2026, 11, 1, 0, 0, 0, 0).toISOString())
    expect(requestUrl.searchParams.get('to')).toBe(new Date(2026, 11, 7, 23, 59, 59, 999).toISOString().replace('.999Z', '.999999Z'))
    expect(screen.getByText('当前范围：2026-12-01 至 2026-12-07')).toBeTruthy()

    fireEvent.change(screen.getByLabelText('开始日期'), { target: { value: '' } })
    fireEvent.change(screen.getByLabelText('结束日期'), { target: { value: '' } })
    const clearButton = screen.getByRole('button', { name: '清除日期' })
    expect(clearButton.hasAttribute('disabled')).toBe(false)
    fireEvent.click(clearButton)

    expect((screen.getByLabelText('开始日期') as HTMLInputElement).value).toBe('')
    expect((screen.getByLabelText('结束日期') as HTMLInputElement).value).toBe('')
    expect(screen.getByText('当前范围：全部历史')).toBeTruthy()
    await waitFor(() => expect(apiGet).toHaveBeenCalledTimes(3))
    expect(apiGet.mock.calls[2]![0]).toBe('/api/v1/ai/usage/summary')
  })
})
