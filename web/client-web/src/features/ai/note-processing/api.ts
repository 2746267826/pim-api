import { apiGet, apiPost, apiPut } from '@/api/client'
import type { components } from '@/api/generated/native-notes'

export type NoteProcessingStatus = components['schemas']['NoteProcessingStatusDto']
export type NoteProcessingChain = components['schemas']['NoteProcessingChainDto']
export type StartNoteProcessing = components['schemas']['StartNoteProcessingRequest']
export type NoteProcessingPlan = components['schemas']['NoteProcessingPlanDto']
export type NoteProcessingConsent = components['schemas']['NoteProcessingConsent']
export type NoteProcessingPreferences = components['schemas']['NoteProcessingPreferencesDto']
export type SaveNoteProcessingPreferences = components['schemas']['SaveNoteProcessingPreferencesRequest']
export type StartCurrentNoteProcessing = {
  noteId: string
  consent: NoteProcessingConsent
}

const identityMismatch = '处理状态与所选笔记版本不一致，请刷新核对'
const sameId = (left: string, right: string) =>
  left.trim().toLowerCase() === right.trim().toLowerCase()
const bindStatus = (status: NoteProcessingStatus, noteId: string, versionId: string) => {
  if (!sameId(status.noteId, noteId) || !sameId(status.versionId, versionId)) {
    throw new Error(identityMismatch)
  }
  return status
}

export const noteProcessingApi = {
  preferences: (signal?: AbortSignal) =>
    apiGet<NoteProcessingPreferences>('/api/v1/native-notes/processing/preferences', { signal }),
  savePreferences: (body: SaveNoteProcessingPreferences) =>
    apiPut<NoteProcessingPreferences>('/api/v1/native-notes/processing/preferences', body),
  status: async (noteId: string, versionId: string, signal?: AbortSignal) =>
    bindStatus(await apiGet<NoteProcessingStatus>(
      `/api/v1/native-notes/processing?noteId=${encodeURIComponent(noteId)}&versionId=${encodeURIComponent(versionId)}`,
      { signal },
    ), noteId, versionId),
  start: async (body: StartNoteProcessing) =>
    bindStatus(
      await apiPost<NoteProcessingStatus>('/api/v1/native-notes/processing/start', body),
      body.noteId,
      body.versionId,
    ),
  plan: (noteId: string, versionId: string, signal?: AbortSignal) =>
    apiGet<NoteProcessingPlan>(
      `/api/v1/native-notes/processing/plan?noteId=${encodeURIComponent(noteId)}&versionId=${encodeURIComponent(versionId)}`,
      { signal },
    ),
  currentPlan: (noteId: string, signal?: AbortSignal) =>
    apiGet<NoteProcessingPlan>(
      `/api/v1/native-notes/processing/current/plan?noteId=${encodeURIComponent(noteId)}`,
      { signal },
    ),
  startCurrent: async (body: StartCurrentNoteProcessing) => {
    const status = await apiPost<NoteProcessingStatus>(
      '/api/v1/native-notes/processing/current/start', body,
    )
    if (!sameId(status.noteId, body.noteId)) throw new Error(identityMismatch)
    return status
  },
}
