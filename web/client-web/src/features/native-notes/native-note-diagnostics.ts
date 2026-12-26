import { diagnosticQueue } from '@/features/diagnostics/queue'

export type NativeNoteDiagnosticOperation = 'photo-edit' | 'photo-clipboard' | 'ink-recovery'
export type NativeNoteDiagnosticOutcome = 'failed' | 'retry-succeeded'

export interface NativeNoteDiagnosticEvent {
  materialId: string
  operation: NativeNoteDiagnosticOperation
  stage: string
  outcome: NativeNoteDiagnosticOutcome
  attempt: number
  correlationId: string
  error?: string
}

export function createNativeNoteDiagnosticCorrelationId(): string {
  const uuid = globalThis.crypto?.randomUUID?.()
  return uuid
    ? 'note-op-' + uuid
    : 'note-op-' + Date.now().toString(36) + '-' + Math.random().toString(36).slice(2, 12)
}

export function recordNativeNoteDiagnostic(event: NativeNoteDiagnosticEvent): void {
  try {
    const error = event.error?.trim()
    diagnosticQueue.enqueue({
      kind: event.outcome === 'failed' ? 'error' : 'warning',
      severity: event.outcome === 'failed' ? 'error' : 'warning',
      message: [
        'native-note ' + event.operation + ' ' + event.outcome,
        'materialId=' + event.materialId,
        'stage=' + event.stage,
        'attempt=' + event.attempt,
        'correlationId=' + event.correlationId,
        error ? 'error=' + error : '',
      ].filter(Boolean).join(' '),
      attributes: {
        source: 'native-note-editor',
        materialId: event.materialId,
        operation: event.operation,
        stage: event.stage,
        outcome: event.outcome,
        attempt: String(event.attempt),
        correlationId: event.correlationId,
      },
    })
  } catch {
    // Diagnostic storage must not interrupt preserving or editing the material.
  }
}
