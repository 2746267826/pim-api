export function formatUsageAmount(amount: number | null | undefined, currency?: string | null) {
  if (amount == null) return '—（待确认）'
  const value = amount > 0 && amount < 0.0001
    ? '<0.0001'
    : amount.toLocaleString('zh-CN', { maximumFractionDigits: 4 })
  return currency ? value + ' ' + currency : value
}
