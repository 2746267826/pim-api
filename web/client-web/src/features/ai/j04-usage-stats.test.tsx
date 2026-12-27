// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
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

const initialFilters = {
  from: '2026-12-26',
  to: '2026-12-26',
  range: 'today' as const,
  connectionId: '',
  modelProfileId: '',
  purpose: '',
}

afterEach(() => {
  cleanup()
  apiGet.mockReset()
})

beforeEach(() => {
  Object.defineProperties(HTMLElement.prototype, {
    hasPointerCapture: { configurable: true, value: () => false },
    setPointerCapture: { configurable: true, value: () => undefined },
    releasePointerCapture: { configurable: true, value: () => undefined },
    scrollIntoView: { configurable: true, value: () => undefined },
  })
})

describe('J04 AI usage statistics query', () => {
  it('passes the selected half-open time range to the usage summary endpoint', async () => {
    apiGet.mockResolvedValue({ requestCount: 0 })
    const signal = new AbortController().signal

    await aiApi.usage({
      from: '2026-12-01T00:00:00.000Z',
      to: '2026-12-08T00:00:00.000Z',
    }, signal)

    expect(apiGet).toHaveBeenCalledWith(
      '/api/v1/ai/usage/summary?from=2026-12-01T00%3A00%3A00.000Z&to=2026-12-08T00%3A00%3A00.000Z',
      { signal },
    )
  })

  it('passes connection, model profile and purpose filters', async () => {
    apiGet.mockResolvedValue({ requestCount: 0 })
    await aiApi.usage({ connectionId: 'connection-1', modelProfileId: 'profile-1', purpose: 'ai.text-call' })

    expect(apiGet).toHaveBeenCalledWith(
      '/api/v1/ai/usage/summary?connectionId=connection-1&modelProfileId=profile-1&purpose=ai.text-call',
      { signal: undefined },
    )
  })

  it('keeps the legacy signal-only usage call cancellable', async () => {
    apiGet.mockResolvedValue({ requestCount: 0 })
    const signal = new AbortController().signal

    await aiApi.usage(signal)

    expect(apiGet).toHaveBeenCalledWith('/api/v1/ai/usage/summary', { signal })
  })

  it('passes statistics filters to the request history endpoint', async () => {
    apiGet.mockResolvedValue({ items: [], page: 1, pageSize: 20, totalCount: 0, totalPages: 0 })
    const signal = new AbortController().signal

    await aiApi.history(2, 'Succeeded', 'gpt-test', signal, {
      from: '2026-12-01T00:00:00.000Z',
      to: '2026-12-08T00:00:00.000Z',
      connectionId: 'connection-1',
      modelProfileId: 'profile-1',
      purpose: 'ai.text-call',
    })

    expect(apiGet).toHaveBeenCalledWith(
      '/api/v1/ai/requests?page=2&pageSize=20&status=Succeeded&model=gpt-test&from=2026-12-01T00%3A00%3A00.000Z&to=2026-12-08T00%3A00%3A00.000Z&connectionId=connection-1&modelProfileId=profile-1&purpose=ai.text-call',
      { signal },
    )
  })

  it('renders cost basis names for administrators', async () => {
    apiGet.mockResolvedValue({
      requestCount: 0,
      submittedCount: 0,
      successCount: 0,
      failureCount: 0,
      promptTokens: 0,
      completionTokens: 0,
      totalTokens: 0,
      byModel: [],
      byModule: [],
      byPurpose: [],
      byStatus: [],
      costTotals: [
        { basis: 'configured_estimate', currency: 'CNY', amount: 1.25, completeRequestCount: 1, partialRequestCount: 0 },
        { basis: 'provider_actual', currency: 'USD', amount: 0.5, completeRequestCount: 1, partialRequestCount: 0 },
        { basis: 'provider_estimate', currency: 'EUR', amount: 0.25, completeRequestCount: 1, partialRequestCount: 0 },
      ],
    })
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })

    render(<QueryClientProvider client={client}><Statistics prefix={['ai', 'user']} connections={[]} models={[]}
      initialFilters={initialFilters} onFiltersChange={vi.fn()} /></QueryClientProvider>)

    expect(await screen.findByText('按配置费率估算 · CNY')).toBeTruthy()
    expect(screen.getByText('服务商实际费用 · USD')).toBeTruthy()
    expect(screen.getByText('服务商估算费用 · EUR')).toBeTruthy()
    expect(screen.queryByText('provider_actual · USD')).toBeNull()
  })

  it('defaults to today, applies a custom inclusive date range and can clear to all time', async () => {
    apiGet.mockResolvedValue({
      requestCount: 1,
      submittedCount: 1,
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
    const onFiltersChange = vi.fn()
    render(<QueryClientProvider client={client}><Statistics prefix={['ai', 'user']} connections={[]} models={[]}
      initialFilters={initialFilters} onFiltersChange={onFiltersChange} /></QueryClientProvider>)

    await screen.findByText('已提交请求')
    const initialUrl = new URL(apiGet.mock.calls[0]![0], 'https://example.test')
    expect(initialUrl.searchParams.get('from')).toBe(new Date(2026, 11, 26, 0, 0, 0, 0).toISOString())
    expect(initialUrl.searchParams.get('to')).toBe(new Date(2026, 11, 27, 0, 0, 0, 0).toISOString())

    const user = userEvent.setup()
    await user.click(screen.getByRole('combobox', { name: '统计范围' }))
    await user.click(screen.getByRole('option', { name: '自定义日期' }))
    fireEvent.change(screen.getByLabelText('开始日期'), { target: { value: '2026-12-01' } })
    fireEvent.change(screen.getByLabelText('结束日期'), { target: { value: '2026-12-07' } })
    fireEvent.click(screen.getByRole('button', { name: '应用筛选' }))
    await waitFor(() => expect(apiGet).toHaveBeenCalledTimes(2))

    const requestUrl = new URL(apiGet.mock.calls[1]![0], 'https://example.test')
    expect(requestUrl.pathname).toBe('/api/v1/ai/usage/summary')
    expect(requestUrl.searchParams.get('from')).toBe(new Date(2026, 11, 1, 0, 0, 0, 0).toISOString())
    expect(requestUrl.searchParams.get('to')).toBe(new Date(2026, 11, 8, 0, 0, 0, 0).toISOString())
    expect(screen.getByText('当前范围：2026-12-01 至 2026-12-07 · 全部连接 · 全部模型配置 · 全部用途')).toBeTruthy()
    expect(onFiltersChange).toHaveBeenCalledWith({ ...initialFilters, from: '2026-12-01', to: '2026-12-07', range: 'custom' })
    const clearButton = screen.getByRole('button', { name: '清除筛选' })
    expect(clearButton.hasAttribute('disabled')).toBe(false)
    fireEvent.click(clearButton)

    await waitFor(() => expect(apiGet).toHaveBeenCalledTimes(3))
    expect(apiGet.mock.calls[2]![0]).toBe('/api/v1/ai/usage/summary')
    expect(onFiltersChange).toHaveBeenLastCalledWith({ from: '', to: '', range: 'all', connectionId: '', modelProfileId: '', purpose: '' })
  })
})
