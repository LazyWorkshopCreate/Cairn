import type { SearchHit } from '../api'

export const GLOBAL_SEARCH_TABS = [
  { value: '', label: '全部' },
  { value: 'requirement', label: '需求' },
  { value: 'task', label: '任务' },
  { value: 'document', label: '文档' },
  { value: 'site', label: '站点' },
  { value: 'workspace', label: '空间' },
  { value: 'project', label: '项目' },
] as const

export interface HighlightSegment {
  text: string
  match: boolean
}

function escapeRegExp(value: string): string {
  return value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
}

/**
 * Splits plain text into non-overlapping highlighted and plain segments.
 * Never produces HTML strings: callers render each segment via Vue text interpolation
 * so untrusted text (e.g. `<script>` or `<img onerror=...>`) is always escaped.
 */
export function splitHighlightSegments(
  text: string | null | undefined,
  terms: readonly string[] | null | undefined,
): HighlightSegment[] {
  if (!text) return []
  if (!terms || terms.length === 0) return [{ text, match: false }]

  const seen = new Set<string>()
  const cleaned: string[] = []
  for (const raw of terms) {
    const term = raw.trim()
    if (!term) continue
    const key = term.toLowerCase()
    if (seen.has(key)) continue
    seen.add(key)
    cleaned.push(term)
  }

  if (cleaned.length === 0) return [{ text, match: false }]

  cleaned.sort((a, b) => b.length - a.length)
  const pattern = new RegExp(cleaned.map(escapeRegExp).join('|'), 'gi')
  const segments: HighlightSegment[] = []
  let cursor = 0

  for (const match of text.matchAll(pattern)) {
    const start = match.index ?? -1
    const matchedText = match[0] ?? ''
    if (start < 0 || !matchedText) continue
    if (start > cursor) {
      segments.push({ text: text.slice(cursor, start), match: false })
    }
    segments.push({ text: matchedText, match: true })
    cursor = start + matchedText.length
  }

  if (cursor < text.length) {
    segments.push({ text: text.slice(cursor), match: false })
  }

  return segments.length > 0 ? segments : [{ text, match: false }]
}

/**
 * Parses SQLite FTS5 `snippet(..., '<b>', '</b>', ...)` output into safe plain-text
 * highlight segments rendered via Vue `<mark>` nodes (never `v-html`).
 * Any untrusted HTML inside the document (e.g. `<script>`, `<img onerror=...>`,
 * or unmatched `<b>`) remains literal plain text. When no `<b>...</b>` marker pair
 * is present (such as the 1–2 char LIKE fallback), falls back to term-based highlighting.
 */
export function splitFtsHighlightSegments(
  snippet: string | null | undefined,
  fallbackTerms?: readonly string[] | null,
): HighlightSegment[] {
  if (!snippet) return []

  const segments: HighlightSegment[] = []
  let cursor = 0
  let matchedAny = false

  while (cursor < snippet.length) {
    const openIdx = snippet.indexOf('<b>', cursor)
    if (openIdx < 0) break
    const closeIdx = snippet.indexOf('</b>', openIdx + 3)
    if (closeIdx < 0) break

    if (openIdx > cursor) {
      segments.push({ text: snippet.slice(cursor, openIdx), match: false })
    }
    const inner = snippet.slice(openIdx + 3, closeIdx)
    if (inner.length > 0) {
      segments.push({ text: inner, match: true })
    }
    matchedAny = true
    cursor = closeIdx + 4
  }

  if (!matchedAny) {
    return splitHighlightSegments(snippet, fallbackTerms)
  }

  if (cursor < snippet.length) {
    segments.push({ text: snippet.slice(cursor), match: false })
  }

  return segments.length > 0 ? segments : [{ text: snippet, match: false }]
}

export function searchHitKey(hit: SearchHit): string {
  const id = hit.taskId ?? hit.requirementId ?? hit.projectId ?? hit.siteId ?? hit.fileNodeId ?? hit.workspaceId ?? hit.name
  return `${hit.type}:${id}`
}

export function isAbortError(cause: unknown): boolean {
  if (!cause) return false
  if (cause instanceof DOMException && cause.name === 'AbortError') return true
  if (cause instanceof Error && cause.name === 'AbortError') return true
  return typeof cause === 'object' && 'name' in cause && (cause as { name?: unknown }).name === 'AbortError'
}

export function isGlobalSearchShortcut(event: KeyboardEvent): boolean {
  return (event.metaKey || event.ctrlKey)
    && !event.altKey
    && !event.shiftKey
    && !event.isComposing
    && event.key.toLowerCase() === 'k'
}

export function isEditableShortcutTarget(target: EventTarget | null): boolean {
  if (!(target instanceof HTMLElement)) return false
  if (target.closest('[data-global-search-trigger="true"]')) return false
  if (target.closest('.cm-editor, .cm-content, .ProseMirror, [contenteditable="true"], [contenteditable=""]')) {
    return true
  }
  const tag = target.tagName.toLowerCase()
  if (tag === 'input' || tag === 'textarea' || tag === 'select') return true
  return target.isContentEditable
}
