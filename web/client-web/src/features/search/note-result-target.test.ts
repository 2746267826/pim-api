import { describe, expect, it } from 'vitest'
import {
  firstNoteSearchTermPosition,
  noteSearchExcerpt,
  noteSearchTextMatches,
  noteSearchHref,
  parseSearchFieldTarget,
  parseNoteSearchTarget,
  preferredNoteLocation,
  returnToSearchHref,
} from './note-result-target'
import type { SearchResult } from './types'

const NOTE_ID = '11111111-1111-4111-8111-111111111111'

function noteResult(locations: SearchResult['fieldLocations']): SearchResult {
  return {
    moduleName: 'notes',
    type: 'note',
    id: NOTE_ID,
    title: '课堂笔记',
    snippet: '梯度与学习率',
    url: `/native-notes?note=${NOTE_ID}`,
    domain: 'note',
    fieldLocations: locations,
    matchedFields: ['正文', '标题'],
    sourceState: 'server',
  }
}

describe('note search result target', () => {
  it('prefers a header location over body when the same note matched multiple fields', () => {
    const location = preferredNoteLocation([
      { field: 'body', label: '正文', index: 2 },
      { field: 'title', label: '标题' },
    ])
    expect(location?.field).toBe('title')
  })

  it('prefers body over tags and any other locatable field over tags', () => {
    expect(preferredNoteLocation([
      { field: 'tags', label: '标签' },
      { field: 'body', label: '正文', index: 2 },
    ])?.field).toBe('body')
    expect(preferredNoteLocation([
      { field: 'tags', label: '标签' },
      { field: 'summary', label: '总结' },
    ])?.field).toBe('summary')
    expect(preferredNoteLocation([{ field: 'tags', label: '标签' }])?.field).toBe('tags')
  })

  it('routes summary and overview hits to the matching same-note tab', () => {
    const summary = new URL(noteSearchHref(
      noteResult([{ field: 'record', label: '完整记录' }]),
      { query: '方法', scope: 'all', match: 'all', sort: 'relevance', lastLoadedPage: 1 },
    ), 'http://pim.local')
    expect(summary.pathname).toBe('/native-notes/' + NOTE_ID + '/overview')
    expect(summary.searchParams.get('view')).toBe('summary')
    expect(summary.searchParams.get('q')).toBe('方法')

    const overview = new URL(noteSearchHref(
      noteResult([{ field: 'overview', label: '概览' }]),
      { query: '结论', scope: 'all', match: 'all', sort: 'relevance', lastLoadedPage: 1 },
    ), 'http://pim.local')
    expect(overview.pathname).toBe('/native-notes/' + NOTE_ID + '/overview')
    expect(overview.searchParams.get('view')).toBe('overview')
    expect(overview.searchParams.get('q')).toBe('结论')
  })

  it('validates that the current text still contains at least one query term', () => {
    expect(noteSearchTextMatches('保留原文。', '保留 原文')).toBe(true)
    expect(noteSearchTextMatches('保留原文。', '梯度 学习率')).toBe(false)
    expect(noteSearchTextMatches('仅标题命中', '')).toBe(false)
    expect(firstNoteSearchTermPosition('保留原文。', '原文 保留'))
      .toEqual({ term: '保留', at: 0 })
  })

  it('carries the exact server-declared field and block index without re-searching on the client', () => {
    const href = noteSearchHref(
      noteResult([{ field: 'body', label: '正文', index: 3 }]),
      { query: '梯度 学习率', scope: 'all', match: 'all', sort: 'recent_edited', lastLoadedPage: 2 },
    )
    const url = new URL(href, 'http://pim.local')
    expect(url.pathname).toBe('/native-notes')
    expect(url.searchParams.get('note')).toBe(NOTE_ID)
    expect(url.searchParams.get('q')).toBe('梯度 学习率')
    expect(url.searchParams.get('scope')).toBe('all')
    expect(url.searchParams.get('field')).toBe('body')
    expect(url.searchParams.get('index')).toBe('3')
    expect(url.searchParams.get('page')).toBe('2')
  })

  it('carries task field identity and checklist index into the task detail route', () => {
    const href = noteSearchHref({
      ...noteResult([{ field: 'checklist', label: '清单', index: 2 }]),
      moduleName: 'calendar',
      type: 'task',
      domain: 'task',
      id: 'task-1',
      title: '准备发布',
      url: '/tasks?task=task-1',
    }, { query: '发布', scope: 'task', match: 'all', sort: 'relevance', lastLoadedPage: 1 })
    const url = new URL(href, 'http://pim.local')
    expect(url.pathname).toBe('/tasks')
    expect(url.searchParams.get('task')).toBe('task-1')
    expect(url.searchParams.get('field')).toBe('checklist')
    expect(url.searchParams.get('index')).toBe('2')
    expect(url.searchParams.get('q')).toBe('发布')
    expect(parseSearchFieldTarget(url.searchParams)).toEqual({ field: 'checklist', index: 2 })
  })

  it('carries the exact event occurrence and matched event field into the calendar route', () => {
    const recurrenceId = '2026-12-02T10:00:00.0000000+00:00'
    const href = noteSearchHref({
      ...noteResult([{ field: 'participants', label: '参与人' }]),
      moduleName: 'calendar',
      type: 'event',
      domain: 'event',
      id: 'series-1',
      title: '例会',
      url: '/calendar?event=series-1',
      eventOccurrence: {
        eventId: 'series-1',
        recurrenceId,
        seriesMasterId: 'series-1',
        startsAt: '2026-12-02T10:00:00.0000000+00:00',
      },
    }, { query: '张三', scope: 'event', match: 'any', sort: 'recent_created', lastLoadedPage: 3 })
    const url = new URL(href, 'http://pim.local')
    expect(url.pathname).toBe('/calendar')
    expect(url.searchParams.get('event')).toBe('series-1')
    expect(url.searchParams.get('occurrence')).toBe(recurrenceId)
    expect(url.searchParams.get('field')).toBe('participants')
    expect(url.searchParams.get('q')).toBe('张三')
    expect(url.searchParams.get('page')).toBe('3')
    expect(parseSearchFieldTarget(url.searchParams)).toEqual({ field: 'participants', index: null })
  })

  it('builds a visible excerpt that only marks the query terms', () => {
    const segments = noteSearchExcerpt('前文 梯度 与 学习率 后文', '梯度 学习率')
    expect(segments).not.toBeNull()
    expect((segments ?? []).map((segment) => segment.text).join(''))
      .toBe('前文 梯度 与 学习率 后文')
    expect((segments ?? []).filter((segment) => segment.hit).map((segment) => segment.text))
      .toEqual(['梯度', '学习率'])
  })

  it('refuses to fabricate a highlight when the current text lost the query', () => {
    expect(noteSearchExcerpt('内容已被替换', '梯度')).toBeNull()
  })

  it('parses only complete note targets and preserves return conditions', () => {
    expect(parseNoteSearchTarget(new URLSearchParams('q=梯度&field=body&index=2')))
      .toEqual({ query: '梯度', field: 'body', index: 2 })
    expect(parseNoteSearchTarget(new URLSearchParams(
      'q=梯度&field=transcript&index=0&sourceVersion=v1&sourceTask=t1&sourceSegment=3&sourceEvidence=e1',
    ))).toEqual({
      query: '梯度',
      field: 'transcript',
      index: 0,
      sourceVersionId: 'v1',
      sourceTaskId: 't1',
      sourceSegmentIndex: 3,
      sourceEvidenceId: 'e1',
    })
    expect(parseNoteSearchTarget(new URLSearchParams('q=梯度'))).toBeNull()
    expect(returnToSearchHref(new URLSearchParams('q=梯度&scope=note&match=any&sort=recent_created&page=3')))
      .toBe('/search?q=%E6%A2%AF%E5%BA%A6&scope=note&match=any&sort=recent_created&page=3')
    expect(returnToSearchHref(new URLSearchParams('q=梯度&match=any&sort=recent_created&page=3')))
      .toBe('/search?q=%E6%A2%AF%E5%BA%A6&match=any&sort=recent_created&page=3')
  })

  it('carries transcript source identity into the reader URL without losing the return context', () => {
    const href = noteSearchHref(
      noteResult([{
        field: 'transcript',
        label: '转写',
        index: 0,
        versionId: 'version-1',
        taskId: 'task-1',
        segmentIndex: 3,
        evidenceId: 'evidence-1',
      }]),
      { query: '梯度', scope: 'note', match: 'all', sort: 'relevance', lastLoadedPage: 2 },
    )
    const url = new URL(href, 'http://pim.local')
    expect(url.searchParams.get('field')).toBe('transcript')
    expect(url.searchParams.get('index')).toBe('0')
    expect(url.searchParams.get('sourceVersion')).toBe('version-1')
    expect(url.searchParams.get('sourceTask')).toBe('task-1')
    expect(url.searchParams.get('sourceSegment')).toBe('3')
    expect(url.searchParams.get('sourceEvidence')).toBe('evidence-1')
    expect(url.searchParams.get('page')).toBe('2')
  })

  it('carries the exact material card identity and server excerpt instead of guessing by index', () => {
    const href = noteSearchHref(
      noteResult([{
        field: 'image',
        label: '图片文字',
        index: 1,
        versionId: 'version-1',
        sourceId: 'image:block-1',
        excerpt: '图片上的说明：梯度裁剪参数。',
      }]),
      { query: '梯度', scope: 'note', match: 'all', sort: 'relevance', lastLoadedPage: 1 },
    )
    const url = new URL(href, 'http://pim.local')
    expect(url.searchParams.get('field')).toBe('image')
    expect(url.searchParams.get('index')).toBe('1')
    expect(url.searchParams.get('sourceVersion')).toBe('version-1')
    expect(url.searchParams.get('sourceMaterial')).toBe('image:block-1')
    expect(url.searchParams.get('sourceExcerpt')).toContain('梯度')
    expect(url.searchParams.get('sourcePending')).toBeNull()
  })

  it('prefers a pending location and carries its version, pending flag and conflict state', () => {
    const href = noteSearchHref(
      {
        ...noteResult([
          { field: 'title', label: '标题', versionId: 'current-version' },
          {
            field: 'handwriting',
            label: '手写文字',
            index: 2,
            versionId: 'pending-version',
            sourceId: 'handwriting:block-2',
            excerpt: '手写：梯度下降。',
            pending: true,
          },
        ]),
        hasConflict: true,
      },
      { query: '梯度', scope: 'note', match: 'all', sort: 'relevance', lastLoadedPage: 1 },
    )
    const url = new URL(href, 'http://pim.local')
    expect(url.searchParams.get('field')).toBe('handwriting')
    expect(url.searchParams.get('sourceVersion')).toBe('pending-version')
    expect(url.searchParams.get('sourceMaterial')).toBe('handwriting:block-2')
    expect(url.searchParams.get('sourcePending')).toBe('1')
    expect(url.searchParams.get('sourceConflict')).toBe('1')
  })

  it('parses material identity and pending/conflict flags for the reader', () => {
    expect(parseNoteSearchTarget(new URLSearchParams(
      'q=梯度&field=image&index=1&sourceVersion=v1&sourceMaterial=image%3Ablock-1'
      + '&sourceExcerpt=%E5%9B%BE%E7%89%87%E6%96%87%E5%AD%97&sourcePending=1&sourceConflict=1',
    ))).toEqual({
      query: '梯度',
      field: 'image',
      index: 1,
      sourceVersionId: 'v1',
      sourceMaterialId: 'image:block-1',
      sourceExcerpt: '图片文字',
      sourcePending: true,
      sourceConflict: true,
    })
  })
})
