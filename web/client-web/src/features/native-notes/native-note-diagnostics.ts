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

export interface NativeNoteRecoveryDiagnostic {
  correlationId: string
  attempt: number
}

const recoveryDiagnostics = new Map<string, NativeNoteRecoveryDiagnostic>()

export function createNativeNoteDiagnosticCorrelationId(): string {
  const uuid = globalThis.crypto?.randomUUID?.()
  return uuid
    ? 'note-op-' + uuid
    : 'note-op-' + Date.now().toString(36) + '-' + Math.random().toString(36).slice(2, 12)
}

export function getNativeNoteRecoveryDiagnostic(materialId: string): NativeNoteRecoveryDiagnostic | undefined {
  return recoveryDiagnostics.get(materialId)
}

export function recordNativeNoteRecoveryFailure(
  materialId: string,
  stage: string,
  failure: unknown,
): NativeNoteRecoveryDiagnostic {
  const previous = recoveryDiagnostics.get(materialId)
  const diagnostic = {
    correlationId: previous?.correlationId ?? createNativeNoteDiagnosticCorrelationId(),
    attempt: (previous?.attempt ?? 0) + 1,
  }
  recoveryDiagnostics.set(materialId, diagnostic)
  recordNativeNoteDiagnostic({
    materialId,
    operation: 'ink-recovery',
    stage,
    outcome: 'failed',
    attempt: diagnostic.attempt,
    correlationId: diagnostic.correlationId,
    error: failure instanceof Error ? failure.message : String(failure),
  })
  return diagnostic
}

export function recordNativeNoteRecoveryRetrySuccess(
  materialId: string,
  stage: string,
): NativeNoteRecoveryDiagnostic | undefined {
  const previous = recoveryDiagnostics.get(materialId)
  if (!previous) return undefined
  recordNativeNoteDiagnostic({
    materialId,
    operation: 'ink-recovery',
    stage,
    outcome: 'retry-succeeded',
    attempt: previous.attempt + 1,
    correlationId: previous.correlationId,
  })
  recoveryDiagnostics.delete(materialId)
  return previous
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
