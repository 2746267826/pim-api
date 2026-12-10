// @vitest-environment jsdom
import { afterEach, expect, it } from 'vitest'
import { cleanup, render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { BatchMonitorPanel } from './batch-monitor-panel'
import type { BatchJobView } from './types'

const batch: BatchJobView = {
  id: 'j03-batch', title: '合成双片', status: 'partial', createdAtLabel: '', destinationLabel: '',
  completionWindowLabel: '24h', cashEstimateLabel: '', progressLabel: '1/2', providerRequestId: 'j03-provider',
}
const first = { CustomId: 'seg-000001', Disposition: 1, StatusCode: 200, Content: '第一项的合成回复',
  RawBody: '{"request_number":9007199254740993}', ErrorCode: null, ErrorMessage: null, Occurrences: 1 }
const second = { CustomId: 'seg-000002', Disposition: 5, StatusCode: null, Content: null,
  RawBody: null, ErrorCode: 'missing', ErrorMessage: '没有对应的结果行', Occurrences: 0 }
function job(items: unknown[]) {
  return { ...batch, resultJson: JSON.stringify({ Items: items, MalformedLines: 0 }) }
}
afterEach(cleanup)

it('按 CustomId 选择回复，结果顺序变化后仍指向同一项，原始正文逐字保留', async () => {
  const view = render(<BatchMonitorPanel jobs={[job([second, first])]} />)
  await userEvent.click(screen.getByRole('button', { name: '逐项调用详情' }))
  const select = screen.getByLabelText('批次项（custom_id）')
  await userEvent.selectOptions(select, first.CustomId)
  expect(screen.getByText(first.Content)).toBeTruthy()
  expect(screen.getByText(first.RawBody)).toBeTruthy()
  view.rerender(<BatchMonitorPanel jobs={[job([first, second])]} />)
  expect((select as HTMLSelectElement).value).toBe(first.CustomId)
  expect(screen.getByText(first.Content)).toBeTruthy()
  await userEvent.selectOptions(select, second.CustomId)
  expect(screen.getByText('缺少结果行')).toBeTruthy()
  expect(screen.queryByText(first.Content)).toBeNull()
  expect(screen.queryByText(first.RawBody)).toBeNull()
  expect(screen.getByText(/该项未提供实际请求正文和发送时的音频副本/)).toBeTruthy()
})

it('区分服务端对账的重复结果和含歧义标识的无效快照', async () => {
  const duplicate = { ...first, Disposition: 6, ErrorCode: 'duplicate', Occurrences: 2 }
  const view = render(<BatchMonitorPanel jobs={[job([duplicate])]} />)
  await userEvent.click(screen.getByRole('button', { name: '逐项调用详情' }))
  await userEvent.selectOptions(screen.getByLabelText('批次项（custom_id）'), first.CustomId)
  expect(screen.getByText(/收到 2 条同标识结果/)).toBeTruthy()
  view.rerender(<BatchMonitorPanel jobs={[job([first, { ...second, CustomId: first.CustomId }])]} />)
  expect(screen.getByText(/无法核对逐项记录/)).toBeTruthy()
  expect(screen.queryByText(first.Content)).toBeNull()
})

it('批次外返回的标识无法绑定原请求，正文和原始快照不作为本人结果展示', async () => {
  const orphan = { ...first, CustomId: 'unexpected', Disposition: 7 }
  render(<BatchMonitorPanel jobs={[job([orphan])]} showVersionDetails={false} />)
  await userEvent.click(screen.getByRole('button', { name: '逐项调用详情' }))
  await userEvent.selectOptions(screen.getByLabelText('批次项（custom_id）'), orphan.CustomId)
  expect(screen.getByText('批次外的标识')).toBeTruthy()
  expect(screen.getByText(/回复归属未确认/)).toBeTruthy()
  expect(screen.queryByText(orphan.Content)).toBeNull()
  expect(screen.queryByText(orphan.RawBody)).toBeNull()
})
