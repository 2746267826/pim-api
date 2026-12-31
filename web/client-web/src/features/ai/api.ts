import { ApiError, apiDelete, apiGet, apiPost, apiPut, fetchBlob } from '@/api/client'
import type { components as AiComponents } from '@/api/generated/ai'
import type { components as NativeNotesComponents } from '@/api/generated/native-notes'
import type { PagedResult } from '@/api/types'

export type Capability = AiComponents['schemas']['AiModelCapability'] | 'AudioUnderstanding'
export type Model = Omit<AiComponents['schemas']['AiModelDto'], 'capabilities'> & { capabilities: Capability[] }
export type AiPriceRate = AiComponents['schemas']['AiPriceRateDto']
export type AiModelPricing = AiComponents['schemas']['AiModelPricingDto']
export type SaveAiModelPricing = AiComponents['schemas']['SaveAiModelPricingRequest']
export type ModelSettings = Omit<AiComponents['schemas']['AiModelSettingsDto'], 'callContentRetentionDays'> & {
  callContentRetentionDays?: number | null
}
export type SaveModel = Omit<AiComponents['schemas']['SaveAiModelRequest'], 'capabilities'> & { capabilities: Capability[] }
export type SaveSettings = Omit<AiComponents['schemas']['SaveAiModelSettingsRequest'], 'callContentRetentionDays'> & {
  callContentRetentionDays?: number | null
}
export type CallRequest = AiComponents['schemas']['AiTextCallRequest']
export type CallResult = AiComponents['schemas']['AiTextCallResultDto']
export type VisionRequest = AiComponents['schemas']['AiVisionCallRequest']
export type CallImage = AiComponents['schemas']['AiCallImageDto']
export type AsrPreset = AiComponents['schemas']['AiAsrPresetDto']
export type AsrRequest = AiComponents['schemas']['AiAsrCallRequest'] & { explicitCancel?: boolean }
export type AsrJobStatus = 'Queued' | 'Running' | 'Cancelling' | 'Succeeded' | 'Incomplete' | 'Failed' | 'Cancelled' | 'Blocked' | 'TimedOut'
export type AsrJobDiagnostics = {
  abortSource: string
  outcomeKnown: boolean
  gatewayStatus: number | null
  gatewayName: string | null
  gatewayEvidenceSource?: string | null
  transportObservationKind?: string | null
  gatewayObservedAt?: string | null
  upstreamStatus: number | null
  providerAttempted: boolean
  responseBodyComplete: boolean
  maxOutputTokens: number
  estimatedAudioSeconds: number | null
  estimatedCompletionTokens: number | null
  outputLimitExceeded: boolean
  nextAction: string | null
}
export type AsrJobResult = {
  clientRequestId: string
  logId: string
  status: AsrJobStatus
  responseText: string | null
  errorCode: string | null
  errorMessage: string | null
  acceptedAt: string
  startedAt: string | null
  cancelRequestedAt: string | null
  finishedAt: string | null
  replayed: boolean
  diagnostics: AsrJobDiagnostics
}
export type AsrTransportKind = 'AsyncSubmit' | 'AsyncPoll' | 'SyncFileCall' | 'SyncUrlCall'
export type AsrTransportObservationSource = 'ClientHttpResponse' | 'ClientNetworkFailure'
export type AsrTransportObservationRequest = {
  clientRequestId: string
  expectedUserId: string
  transportKind: AsrTransportKind
  source: AsrTransportObservationSource
  gatewayStatus?: number | null
  gatewayName?: string | null
}
export type AsrTransportObservation = {
  clientRequestId: string
  logId: string
  transportKind: AsrTransportKind
  source: AsrTransportObservationSource
  gatewayStatus: number | null
  gatewayName: string | null
  observedAt: string
}
export type CallAudio = AiComponents['schemas']['AiCallAudioDto']
export type AsrUrlRequest = AiComponents['schemas']['AiAsrUrlCallRequest']
export type AsrUrlResult = AiComponents['schemas']['AiAsrUrlCallResultDto'] & {
  diagnostics?: AsrJobDiagnostics
}
export type NoteAsrTask = NativeNotesComponents['schemas']['NoteAsrTaskDto']
export type NoteAsrStart = NativeNotesComponents['schemas']['StartNoteAsrRequest']
export type NoteAsrRetry = NativeNotesComponents['schemas']['RetryNoteAsrRequest']
export type NoteAsrSegments = NativeNotesComponents['schemas']['NoteAsrSegmentsDto']
export type NoteAsrTranscriptSentence = {
  id: string
  ordinal: number
  startSeconds: number
  endSeconds: number
  text: string
  modelSpeaker?: string | null
  speakerId?: string | null
  speakerName?: string | null
  hasSpeakerOverride?: boolean
  timestampEstimated?: boolean
  sourceRequestId?: string | null
}
export type NoteAsrSpeaker = { speakerId: string; name: string; sentenceCount: number }
export type NoteAsrSegment = NoteAsrSegments['items'][number] & {
  sentences?: NoteAsrTranscriptSentence[] | null
  pendingSentences?: NoteAsrTranscriptSentence[] | null
  sentenceTimelineIssue?: string | null
  sentenceTimelineHasGaps?: boolean
  sentenceTimelineHasOverlaps?: boolean
  speakers?: NoteAsrSpeaker[] | null
  transcriptManuallyCleared?: boolean
  transcriptEditing?: boolean
  pendingSentenceTimelineIssue?: string | null
  pendingSentenceTimelineHasGaps?: boolean
  pendingSentenceTimelineHasOverlaps?: boolean
  transcriptResultIdentity?: string | null
}
type NoteAsrOperation = { operationId: string; expectedUserId: string; expectedRevision: string }
export type NoteAsrTranscriptHistoryOperation = {
  operationId: string
  expectedUserId: string
  expectedHistoryRevision: string
}
export type NoteAsrTranscriptHistory = { revision: string; canUndo: boolean; canRedo: boolean }
export type NoteAsrSegmentSentenceRequest = NoteAsrOperation & { text: string }
export type NoteAsrTranscriptEditSessionRequest = NoteAsrOperation & { sessionId: string }
export type NoteAsrSegmentTranscriptEditRequest =
  NativeNotesComponents['schemas']['NoteAsrSegmentTranscriptRequest'] & { editSessionId?: string | null }
export type NoteAsrSegmentSentenceEditRequest = NoteAsrSegmentSentenceRequest & { editSessionId?: string | null }
export type NoteAsrSpeakerAssignmentRequest = NoteAsrOperation & {
  expectedSpeakerRevision: string
  speakerId?: string | null
  name?: string | null
  applyToMatchingModelSpeaker?: boolean
  restoreModelSpeaker?: boolean
}
export type NoteAsrSpeakerRenameRequest = NoteAsrOperation & { expectedSpeakerRevision: string; name: string }
export type NoteAsrSpeakerMergeRequest = NoteAsrOperation & { expectedSpeakerRevision: string; targetSpeakerId: string }
export type NoteAsrSpeakers = { revision: string; items: NoteAsrSpeaker[] }
export type NoteAsrSources = NativeNotesComponents['schemas']['NoteAsrSourcesDto']
export type NoteAsrDestinations = NativeNotesComponents['schemas']['NoteAsrDestinationsDto']
export type NoteAsrDestination = NativeNotesComponents['schemas']['NoteAsrDestinationDto']
export type NoteAsrRouteConfig = NativeNotesComponents['schemas']['NoteAsrRouteConfigDto']
export type NoteAsrRouteConfigSave = NativeNotesComponents['schemas']['UpdateNoteAsrRouteConfigRequest']
export type NoteAsrAttemptDetail = NativeNotesComponents['schemas']['NoteAsrAttemptDetailDto']
export type NoteAsrNode = NativeNotesComponents['schemas']['NoteAsrNodeDto']
export type NoteAsrBatchJob = NativeNotesComponents['schemas']['NoteAsrBatchJobDto']
export type NoteAsrReprocessHistory = NativeNotesComponents['schemas']['NoteAsrReprocessHistoryDto']
export type NoteAsrReprocessRequest = NativeNotesComponents['schemas']['ReprocessNoteAsrRequest']
export type NoteAsrReprocessResult = NativeNotesComponents['schemas']['NoteAsrReprocessResultDto']
export type NoteAsrBatchFromTaskRequest = NativeNotesComponents['schemas']['StartNoteAsrBatchFromTaskRequest']
export type NoteAsrBatchRetryFailedRequest = NativeNotesComponents['schemas']['RetryFailedNoteAsrBatchRequest']
export type NoteAsrBatchTarget = NativeNotesComponents['schemas']['NoteAsrBatchTarget']
export type NoteAsrBatchSubmission = NativeNotesComponents['schemas']['NoteAsrBatchSubmissionResultDto']
export type NoteAsrReprocessReason = NativeNotesComponents['schemas']['NoteAsrReprocessReason']
export type NoteAsrReprocessRoute = NativeNotesComponents['schemas']['NoteAsrReprocessRoute']
export type CallItem = AiComponents['schemas']['AiRequestLogListItemDto'] & { initiatedAt?: string | null }
export type CallDetail = AiComponents['schemas']['AiRequestLogDetailDto']
export type Usage = AiComponents['schemas']['AiUsageSummaryDto'] & {
  submittedCount?: number
  pendingCount?: number
  resultUnknownCount?: number
  cancelledCount?: number
  confirmedRequestCount?: number
  confirmedFailureCount?: number
  costTotals?: AiComponents['schemas']['AiUsageCostTotalDto'][] | null
  averageProviderDurationMs?: number | null
  averageBatchWaitMs?: number | null
  notSubmittedCount?: number
  submissionUnknownCount?: number
  unknownPromptTokenUsageCount?: number
  unknownCompletionTokenUsageCount?: number
  unknownTotalTokenUsageCount?: number
  byConnection?: UsageGroup[] | null
  byModelProfile?: UsageGroup[] | null
}
export type UsageGroup = AiComponents['schemas']['AiUsageGroupDto'] & {
  providerConnectionId?: string | null
  modelProfileId?: string | null
  pendingCount?: number
  resultUnknownCount?: number
  cancelledCount?: number
  submissionUnknownCount?: number
  unknownPromptTokenUsageCount?: number
  unknownCompletionTokenUsageCount?: number
  unknownTotalTokenUsageCount?: number
  costTotals?: AiComponents['schemas']['AiUsageCostTotalDto'][] | null
}
export type UsageQuery = {
  from?: string
  to?: string
  connectionId?: string
  modelProfileId?: string
  purpose?: string
}
export type AiProviderConnection = AiComponents['schemas']['AiProviderConnectionDto']
export type SaveAiProviderConnection = AiComponents['schemas']['SaveAiProviderConnectionRequest']
export type AiUsageLimitRule = AiComponents['schemas']['AiUsageLimitRuleDto']
export type SaveAiUsageLimitRule = AiComponents['schemas']['SaveAiUsageLimitRuleRequest']
export type AiUsageLimitUsage = AiComponents['schemas']['AiUsageLimitUsageDto']
export type AiUsageReminder = AiComponents['schemas']['AiUsageReminderDto']
export type AiUsageRequest = AiComponents['schemas']['AiUsageRequestDto']
export type AiUsageRequestPage = AiComponents['schemas']['AiUsageRequestPageDto']
export type UsagePeriod = Pick<AiUsageLimitUsage, 'period' | 'cycleKey'> & { reminderId?: string }
export type ConnectionTestExecutionMode = 'Normal' | 'Batch'
export type ConnectionTestRequest = Omit<AiComponents['schemas']['AiConnectionTestRequest'], 'capability' | 'executionMode'> & {
  capability: Capability
  executionMode: ConnectionTestExecutionMode
}
export type ConnectionTestResult = Omit<AiComponents['schemas']['AiConnectionTestResultDto'], 'capability' | 'executionMode'> & {
  capability: Capability
  executionMode: ConnectionTestExecutionMode
}
export type ConnectionTestSummary = Omit<AiComponents['schemas']['AiConnectionTestSummaryDto'], 'capability' | 'executionMode'> & {
  capability: Capability
  executionMode: ConnectionTestExecutionMode
}
export type AiPurpose = NativeNotesComponents['schemas']['AiPurpose']

const noteAsrSegmentPath = (id: string, index: number) =>
  '/api/v1/native-notes/asr-tasks/' + encodeURIComponent(id) + '/segments/' + index

export const aiApi = {
  myDetail: (id: string, signal?: AbortSignal) =>
    apiGet<CallDetail>('/api/v1/ai/my/requests/' + encodeURIComponent(id), { signal }),
  clearMyContent: (id: string) =>
    apiDelete<boolean>('/api/v1/ai/my/requests/' + encodeURIComponent(id) + '/content'),
  noteAsrSources: (offset: number, signal?: AbortSignal) => apiGet<NoteAsrSources>(`/api/v1/native-notes/asr-tasks/sources?offset=${offset}&limit=20`, { signal }),
  noteAsrDestinations: (signal?: AbortSignal) => apiGet<NoteAsrDestinations>('/api/v1/native-notes/asr-tasks/destinations', { signal }),
  noteAsrTasks: (signal?: AbortSignal) => apiGet<NoteAsrTask[]>('/api/v1/native-notes/asr-tasks', { signal }),
  noteAsrVersion: (versionId: string, signal?: AbortSignal) =>
    apiGet<NativeNotesComponents['schemas']['NoteMaterialVersionDto']>(
      `/api/v1/native-notes/versions/${encodeURIComponent(versionId)}`,
      { signal },
    ),
  noteAsrStart: (body: NoteAsrStart) => apiPost<NoteAsrTask>('/api/v1/native-notes/asr-tasks', body),
  noteAsrTask: (id: string, signal?: AbortSignal) => apiGet<NoteAsrTask>(`/api/v1/native-notes/asr-tasks/${encodeURIComponent(id)}`, { signal }),
  noteAsrTaskOrNull: async (id: string, signal?: AbortSignal): Promise<NoteAsrTask | null> => {
    try {
      return await apiGet<NoteAsrTask>(`/api/v1/native-notes/asr-tasks/${encodeURIComponent(id)}`, { signal })
    } catch (failure) {
      if (failure instanceof ApiError && failure.status === 404) return null
      throw failure
    }
  },
  noteAsrSegments: (id: string, offset: number, signal?: AbortSignal) => apiGet<NoteAsrSegments>(`/api/v1/native-notes/asr-tasks/${encodeURIComponent(id)}/segments?offset=${offset}&limit=10`, { signal }),
  noteAsrSpeakers: (id: string, signal?: AbortSignal) => apiGet<NoteAsrSpeakers>(`/api/v1/native-notes/asr-tasks/${encodeURIComponent(id)}/speakers`, { signal }),
  noteAsrTranscriptHistory: (id: string, signal?: AbortSignal) =>
    apiGet<NoteAsrTranscriptHistory>(`/api/v1/native-notes/asr-tasks/${encodeURIComponent(id)}/transcript-history`, { signal }),
  noteAsrUndoTranscript: (id: string, body: NoteAsrTranscriptHistoryOperation) =>
    apiPost<NoteAsrTranscriptHistory>(`/api/v1/native-notes/asr-tasks/${encodeURIComponent(id)}/transcript-history/undo`, body),
  noteAsrRedoTranscript: (id: string, body: NoteAsrTranscriptHistoryOperation) =>
    apiPost<NoteAsrTranscriptHistory>(`/api/v1/native-notes/asr-tasks/${encodeURIComponent(id)}/transcript-history/redo`, body),
  noteAsrStop: (id: string) => apiPost<NoteAsrTask>(`/api/v1/native-notes/asr-tasks/${encodeURIComponent(id)}/stop`, {}),
  noteAsrRetry: (id: string, body: NoteAsrRetry) => apiPost<NoteAsrTask>(`/api/v1/native-notes/asr-tasks/${encodeURIComponent(id)}/retry`, body),
  noteAsrRetranscribe: (id: string, index: number, body: NoteAsrRetry) =>
    apiPost<NoteAsrTask>(noteAsrSegmentPath(id, index) + '/retranscribe', body),
  noteAsrSegmentDisposition: (id: string, index: number, restore: boolean, body: NativeNotesComponents['schemas']['NoteAsrSegmentDispositionRequest']) =>
    apiPost<NoteAsrTask>(noteAsrSegmentPath(id, index) + (restore ? '/restore-no-content' : '/no-content'), body),
  noteAsrEditTranscript: (id: string, index: number, body: NoteAsrSegmentTranscriptEditRequest) =>
    apiPost<NoteAsrTask>(noteAsrSegmentPath(id, index) + '/transcript', body),
  noteAsrBeginTranscriptEdit: (id: string, index: number, body: NoteAsrTranscriptEditSessionRequest) =>
    apiPost<NoteAsrTask>(noteAsrSegmentPath(id, index) + '/transcript-edit-session', body),
  noteAsrRenewTranscriptEdit: (id: string, index: number, sessionId: string) =>
    apiPost<NoteAsrTask>(noteAsrSegmentPath(id, index) + '/transcript-edit-session/' + encodeURIComponent(sessionId) + '/renew', {}),
  noteAsrEndTranscriptEdit: (id: string, index: number, body: NoteAsrTranscriptEditSessionRequest) =>
    apiPost<NoteAsrTask>(noteAsrSegmentPath(id, index) + '/transcript-edit-session/end', body),
  noteAsrEditSentence: (id: string, index: number, sentenceId: string, body: NoteAsrSegmentSentenceEditRequest) =>
    apiPost<NoteAsrTask>(noteAsrSegmentPath(id, index) + '/sentences/' + encodeURIComponent(sentenceId) + '/transcript', body),
  noteAsrCreateSpeaker: (id: string, body: NoteAsrSpeakerRenameRequest) =>
    apiPost<NoteAsrTask>(`/api/v1/native-notes/asr-tasks/${encodeURIComponent(id)}/speakers`, body),
  noteAsrRenameSpeaker: (id: string, speakerId: string, body: NoteAsrSpeakerRenameRequest) =>
    apiPut<NoteAsrTask>(`/api/v1/native-notes/asr-tasks/${encodeURIComponent(id)}/speakers/${encodeURIComponent(speakerId)}`, body),
  noteAsrMergeSpeakers: (id: string, speakerId: string, body: NoteAsrSpeakerMergeRequest) =>
    apiPost<NoteAsrTask>(`/api/v1/native-notes/asr-tasks/${encodeURIComponent(id)}/speakers/${encodeURIComponent(speakerId)}/merge`, body),
  noteAsrAssignSpeaker: (id: string, index: number, sentenceId: string, body: NoteAsrSpeakerAssignmentRequest) =>
    apiPost<NoteAsrTask>(noteAsrSegmentPath(id, index) + '/sentences/' + encodeURIComponent(sentenceId) + '/speaker', body),
  noteAsrResolveTranscript: (id: string, index: number, body: NativeNotesComponents['schemas']['NoteAsrSegmentResultRequest']) =>
    apiPost<NoteAsrTask>(noteAsrSegmentPath(id, index) + '/transcript-result', body),
  asrReprocessHistory: (sourceTaskId: string, expectedUserId: string, offset = 0, limit = 20, signal?: AbortSignal) =>
    apiGet<NoteAsrReprocessHistory>(`/api/v1/native-notes/asr-tasks/${encodeURIComponent(sourceTaskId)}/reprocess-history?expectedUserId=${encodeURIComponent(expectedUserId)}&offset=${offset}&limit=${limit}`, { signal }),
  asrReprocess: (sourceTaskId: string, body: NoteAsrReprocessRequest) =>
    apiPost<NoteAsrReprocessResult>(`/api/v1/native-notes/asr-tasks/${encodeURIComponent(sourceTaskId)}/reprocess`, body),
  asrRouteConfig: (signal?: AbortSignal) => apiGet<NoteAsrRouteConfig>('/api/v1/native-notes/asr-routing/config', { signal }),
  asrRouteConfigSave: (body: NoteAsrRouteConfigSave) => apiPut<NoteAsrRouteConfig>('/api/v1/native-notes/asr-routing/config', body),
  asrRoutingAttempts: (taskId?: string, signal?: AbortSignal) =>
    apiGet<NoteAsrAttemptDetail[]>(`/api/v1/native-notes/asr-routing/attempts${taskId ? `?taskId=${encodeURIComponent(taskId)}` : ''}`, { signal }),
  asrRoutingAttemptStop: (attemptId: string) => apiPost<NoteAsrAttemptDetail>(`/api/v1/native-notes/asr-routing/attempts/${encodeURIComponent(attemptId)}/stop`, {}),
  asrRoutingNodes: (signal?: AbortSignal) => apiGet<NoteAsrNode[]>('/api/v1/native-notes/asr-routing/nodes', { signal }),
  asrBatchJobs: (signal?: AbortSignal) => apiGet<NoteAsrBatchJob[]>('/api/v1/native-notes/asr-routing/batches', { signal }),
  asrBatchJob: (batchJobId: string, signal?: AbortSignal) =>
    apiGet<NoteAsrBatchJob>(`/api/v1/native-notes/asr-routing/batches/${encodeURIComponent(batchJobId)}`, { signal }),
  asrBatchPoll: (batchJobId: string) => apiPost<NoteAsrBatchJob>(`/api/v1/native-notes/asr-routing/batches/${encodeURIComponent(batchJobId)}/poll`, {}),
  asrBatchCancel: (batchJobId: string) => apiPost<NoteAsrBatchJob>(`/api/v1/native-notes/asr-routing/batches/${encodeURIComponent(batchJobId)}/cancel`, {}),
  asrBatchFromTask: (sourceTaskId: string, body: NoteAsrBatchFromTaskRequest) =>
    apiPost<NoteAsrBatchSubmission>(`/api/v1/native-notes/asr-tasks/${encodeURIComponent(sourceTaskId)}/batch-from-task`, body),
  asrBatchRetryFailed: (sourceJobId: string, body: NoteAsrBatchRetryFailedRequest) =>
    apiPost<NoteAsrBatchSubmission>(`/api/v1/native-notes/asr-tasks/${encodeURIComponent(sourceJobId)}/batch-retry-failed`, body),
  asrPresets: (signal?: AbortSignal) => apiGet<AsrPreset[]>('/api/v1/ai/asr-presets', { signal }),
  asrJobSubmit: (body: AsrRequest, signal: AbortSignal) => apiPost<AsrJobResult>('/api/v1/ai/asr-jobs', body, { signal }),
  asrJobLookup: (id: string, signal?: AbortSignal) => apiGet<AsrJobResult>(`/api/v1/ai/asr-jobs/${encodeURIComponent(id)}`, { signal }),
  asrJobCancel: (id: string) => apiDelete<AsrJobResult>(`/api/v1/ai/asr-jobs/${encodeURIComponent(id)}`),
  asrTransportObserve: (body: AsrTransportObservationRequest) =>
    apiPost<AsrTransportObservation>('/api/v1/ai/asr-transport-observations', body),
  asrCall: (body: AsrRequest, signal: AbortSignal) => apiPost<CallResult>('/api/v1/ai/asr-calls', body, { signal }),
  asrLookup: (id: string) => apiGet<CallResult>(`/api/v1/ai/asr-calls/${encodeURIComponent(id)}`),
  asrUrlCall: (body: AsrUrlRequest, signal: AbortSignal) => apiPost<AsrUrlResult>('/api/v1/ai/asr-url-calls', body, { signal }),
  asrUrlLookup: (id: string, signal?: AbortSignal) =>
    apiGet<AsrUrlResult>(`/api/v1/ai/asr-url-calls/${encodeURIComponent(id)}`, { signal }),
  audio: (id: string, signal?: AbortSignal) => apiGet<CallAudio | null>(`/api/v1/ai/requests/${encodeURIComponent(id)}/audio`, { signal }),
  audioContent: (id: string, signal: AbortSignal) => fetchBlob(`/api/v1/ai/requests/${encodeURIComponent(id)}/audio/content`, signal, { refreshOn401: true }),
  models: (signal?: AbortSignal) => apiGet<Model[]>('/api/v1/ai/models', { signal }),
  modelPricing: (id: string, signal?: AbortSignal) =>
    apiGet<AiModelPricing>(`/api/v1/ai/models/${encodeURIComponent(id)}/pricing`, { signal }),
  saveModelPricing: (id: string, body: SaveAiModelPricing) =>
    apiPut<AiModelPricing>(`/api/v1/ai/models/${encodeURIComponent(id)}/pricing`, body),
  settings: (signal?: AbortSignal) => apiGet<ModelSettings>('/api/v1/ai/model-settings', { signal }),
  saveModel: (id: string | undefined, body: SaveModel) => id
    ? apiPut<Model>(`/api/v1/ai/models/${encodeURIComponent(id)}`, body)
    : apiPost<Model>('/api/v1/ai/models', body),
  removeModel: (model: Model) => apiDelete<boolean>(`/api/v1/ai/models/${encodeURIComponent(model.id)}?revision=${encodeURIComponent(model.revision)}`),
  saveSettings: (body: SaveSettings) => apiPut<ModelSettings>('/api/v1/ai/model-settings', body),
  connections: (signal?: AbortSignal) => apiGet<AiProviderConnection[]>('/api/v1/ai/connections', { signal }),
  createConnection: (body: SaveAiProviderConnection) => apiPost<AiProviderConnection>('/api/v1/ai/connections', body),
  updateConnection: (id: string, body: SaveAiProviderConnection) =>
    apiPut<AiProviderConnection>(`/api/v1/ai/connections/${encodeURIComponent(id)}`, body),
  connectionUsageLimit: (id: string, signal?: AbortSignal) =>
    apiGet<AiUsageLimitRule>(`/api/v1/ai/connections/${encodeURIComponent(id)}/usage-limit`, { signal }),
  saveConnectionUsageLimit: (id: string, body: SaveAiUsageLimitRule) =>
    apiPut<AiUsageLimitRule>(`/api/v1/ai/connections/${encodeURIComponent(id)}/usage-limit`, body),
  connectionUsage: (id: string, period?: string, cycleKey?: string, signal?: AbortSignal, reminderId?: string) => {
    const query = new URLSearchParams()
    if (period) query.set('period', period)
    if (cycleKey) query.set('cycleKey', cycleKey)
    if (reminderId) query.set('reminderId', reminderId)
    const suffix = query.toString() ? `?${query.toString()}` : ''
    return apiGet<AiUsageLimitUsage>(`/api/v1/ai/connections/${encodeURIComponent(id)}/usage${suffix}`, { signal })
  },
  connectionUsageRequests: (id: string, scope: UsagePeriod, offset: number, limit: number, signal?: AbortSignal) => {
    const query = new URLSearchParams({ period: scope.period, cycleKey: scope.cycleKey,
      offset: String(offset), limit: String(limit) })
    if (scope.reminderId) query.set('reminderId', scope.reminderId)
    return apiGet<AiUsageRequestPage>(`/api/v1/ai/connections/${encodeURIComponent(id)}/usage-requests?${query}`, { signal })
  },
  usageReminders: (options: { connectionId?: string; unreadOnly?: boolean; limit?: number } = {}, signal?: AbortSignal) => {
    const query = new URLSearchParams()
    if (options.connectionId) query.set('connectionId', options.connectionId)
    if (options.unreadOnly !== undefined) query.set('unreadOnly', String(options.unreadOnly))
    if (options.limit !== undefined) query.set('limit', String(options.limit))
    const suffix = query.toString() ? `?${query.toString()}` : ''
    return apiGet<AiUsageReminder[]>(`/api/v1/ai/usage-reminders${suffix}`, { signal })
  },
  markUsageReminderRead: (id: string) =>
    apiPost<boolean>(`/api/v1/ai/usage-reminders/${encodeURIComponent(id)}/read`, {}),
  call: (body: CallRequest, signal: AbortSignal) => apiPost<CallResult>('/api/v1/ai/text-calls', body, { signal }),
  lookup: (id: string) => apiGet<CallResult>(`/api/v1/ai/text-calls/${encodeURIComponent(id)}`),
  visionCall: (body: VisionRequest, signal: AbortSignal) => apiPost<CallResult>('/api/v1/ai/vision-calls', body, { signal }),
  visionLookup: (id: string) => apiGet<CallResult>(`/api/v1/ai/vision-calls/${encodeURIComponent(id)}`),
  images: (logId: string, signal?: AbortSignal) => apiGet<CallImage[]>(`/api/v1/ai/requests/${encodeURIComponent(logId)}/images`, { signal }),
  image: (logId: string, imageId: string, signal: AbortSignal) => fetchBlob(`/api/v1/ai/requests/${encodeURIComponent(logId)}/images/${encodeURIComponent(imageId)}`, signal, { refreshOn401: true }),
  history: (page: number, status: string, model: string, signal?: AbortSignal,
    filters: Pick<UsageQuery, 'from' | 'to' | 'connectionId' | 'modelProfileId' | 'purpose'> = {}) => {
    const q = new URLSearchParams({ page: String(page), pageSize: '20' })
    if (status) q.set('status', status)
    if (model.trim()) q.set('model', model.trim())
    if (filters.from) q.set('from', filters.from)
    if (filters.to) q.set('to', filters.to)
    if (filters.connectionId) q.set('connectionId', filters.connectionId)
    if (filters.modelProfileId) q.set('modelProfileId', filters.modelProfileId)
    if (filters.purpose) q.set('purpose', filters.purpose)
    return apiGet<PagedResult<CallItem>>(`/api/v1/ai/requests?${q}`, { signal })
  },
  myHistory: (page: number, signal?: AbortSignal) =>
    apiGet<PagedResult<CallItem>>(`/api/v1/ai/my/requests?page=${page}&pageSize=20`, { signal }),
  detail: (id: string, signal?: AbortSignal) => apiGet<CallDetail>(`/api/v1/ai/requests/${encodeURIComponent(id)}`, { signal }),
  clearContent: (id: string) => apiDelete<boolean>(`/api/v1/ai/requests/${encodeURIComponent(id)}/content`),
  usage: (optionsOrSignal: UsageQuery | AbortSignal = {}, signal?: AbortSignal) => {
    let options: UsageQuery
    let requestSignal = signal
    if ('aborted' in optionsOrSignal) {
      options = {}
      requestSignal = optionsOrSignal
    } else {
      options = optionsOrSignal
    }
    const query = new URLSearchParams()
    if (options.from) query.set('from', options.from)
    if (options.to) query.set('to', options.to)
    if (options.connectionId) query.set('connectionId', options.connectionId)
    if (options.modelProfileId) query.set('modelProfileId', options.modelProfileId)
    if (options.purpose) query.set('purpose', options.purpose)
    const suffix = query.toString() ? '?' + query.toString() : ''
    return apiGet<Usage>('/api/v1/ai/usage/summary' + suffix, { signal: requestSignal })
  },
  testConnection: (id: string, body: ConnectionTestRequest) =>
    apiPost<ConnectionTestResult>(`/api/v1/ai/models/${encodeURIComponent(id)}/connection-test`, body),
  connectionTestLatest: async (id: string, revision: string, capability: Capability,
    clientRequestId?: string, executionMode?: ConnectionTestExecutionMode,
    signal?: AbortSignal): Promise<ConnectionTestResult | null> => {
    const query = new URLSearchParams({ revision, capability })
    if (clientRequestId) query.set('clientRequestId', clientRequestId)
    if (executionMode) query.set('executionMode', executionMode)
    try {
      return await apiGet<ConnectionTestResult>(
        `/api/v1/ai/models/${encodeURIComponent(id)}/connection-tests/latest?${query}`, { signal })
    } catch (failure) {
      if (failure instanceof ApiError && failure.status === 404) return null
      throw failure
    }
  },
  connectionTests: (signal?: AbortSignal) =>
    apiGet<ConnectionTestSummary[]>('/api/v1/ai/models/connection-tests/latest', { signal }),
}
