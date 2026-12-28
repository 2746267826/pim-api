import { apiGet, apiPost, apiPut } from '@/api/client'
import type { components } from '@/api/generated/native-notes'

export type NoteTaskSuggestion = components['schemas']['NoteTaskSuggestionDto']
export type NoteTaskSuggestionExtraction = components['schemas']['NoteTaskSuggestionExtractionDto']
export type NoteTaskSuggestionDerivedImport = components['schemas']['NoteTaskSuggestionDerivedImportDto']
export type NoteTaskSuggestionList = components['schemas']['NoteTaskSuggestionListDto']
export type NoteTaskSuggestionStatus = components['schemas']['NoteTaskSuggestionStatusDto']
export type NoteTaskSuggestionObjectState = components['schemas']['NoteTaskSuggestionObjectStateDto']
export type NoteTaskSuggestionLinkedObject = components['schemas']['NoteTaskSuggestionLinkedObjectDto']
export type NoteTaskSuggestionDuplicateCandidate = components['schemas']['NoteTaskSuggestionDuplicateCandidateDto']
export type NoteTaskSuggestionExtractionStatus = components['schemas']['NoteTaskSuggestionExtractionStatusDto']
export type StartNoteTaskSuggestionExtraction = components['schemas']['StartNoteTaskSuggestionExtractionRequest']
export type ImportNoteDerivedRecommendations = {
  requestId: string
  expectedUserId: string
  noteId: string
  artifactId: string
  versionId: string
  expectedContentSha256: string
}
export type UpdateNoteTaskSuggestion = components['schemas']['UpdateNoteTaskSuggestionRequest']
export type ConfirmNoteTaskSuggestion = components['schemas']['ConfirmNoteTaskSuggestionRequest']
export type RecreateNoteTaskSuggestion = components['schemas']['RecreateNoteTaskSuggestionRequest']
export type LinkExistingNoteTaskSuggestion = components['schemas']['LinkExistingNoteTaskSuggestionRequest']
export type DismissNoteTaskSuggestion = components['schemas']['DismissNoteTaskSuggestionRequest']
export type NoteTaskSuggestionLinkCandidate = {
  targetId: string
  kind: NoteTaskSuggestion['kind']
  linkedObject: NonNullable<NoteTaskSuggestion['linkedObject']>
}
export type NoteTaskSuggestionLinkCandidateList = { items: NoteTaskSuggestionLinkCandidate[] }

const root = '/api/v1/native-notes/task-suggestions'

export const noteTaskSuggestionsApi = {
  importDerivedRecommendations: (body: ImportNoteDerivedRecommendations) =>
    apiPost<NoteTaskSuggestionDerivedImport>(root + '/derived-recommendations/import', body),
  derivedRecommendationImport: (id: string, signal?: AbortSignal) =>
    apiGet<NoteTaskSuggestionDerivedImport>(
      `${root}/derived-recommendations/imports/${encodeURIComponent(id)}`, { signal }),
  linkCandidates: (id: string, query: string, signal?: AbortSignal) =>
    apiGet<NoteTaskSuggestionLinkCandidateList>(
      root + '/' + encodeURIComponent(id) + '/link-candidates?query=' + encodeURIComponent(query),
      { signal },
    ),
  list: (noteId: string, signal?: AbortSignal) =>
    apiGet<NoteTaskSuggestionList>(`${root}?noteId=${encodeURIComponent(noteId)}`, { signal }),
  get: (id: string, signal?: AbortSignal) =>
    apiGet<NoteTaskSuggestion>(`${root}/${encodeURIComponent(id)}`, { signal }),
  startExtraction: (body: StartNoteTaskSuggestionExtraction) =>
    apiPost<NoteTaskSuggestionExtraction>(`${root}/extractions`, body),
  extraction: (id: string, signal?: AbortSignal) =>
    apiGet<NoteTaskSuggestionExtraction>(`${root}/extractions/${encodeURIComponent(id)}`, { signal }),
  update: (id: string, body: UpdateNoteTaskSuggestion) =>
    apiPut<NoteTaskSuggestion>(`${root}/${encodeURIComponent(id)}`, body),
  confirm: (id: string, body: ConfirmNoteTaskSuggestion) =>
    apiPost<NoteTaskSuggestion>(`${root}/${encodeURIComponent(id)}/confirm`, body),
  dismiss: (id: string, body: DismissNoteTaskSuggestion) =>
    apiPost<NoteTaskSuggestion>(`${root}/${encodeURIComponent(id)}/dismiss`, body),
  restore: (id: string, body: DismissNoteTaskSuggestion) =>
    apiPost<NoteTaskSuggestion>(`${root}/${encodeURIComponent(id)}/restore`, body),
  linkExisting: (id: string, body: LinkExistingNoteTaskSuggestion) =>
    apiPost<NoteTaskSuggestion>(`${root}/${encodeURIComponent(id)}/link-existing`, body),
  recreate: (id: string, body: RecreateNoteTaskSuggestion) =>
    apiPost<NoteTaskSuggestion>(`${root}/${encodeURIComponent(id)}/recreate`, body),
}
