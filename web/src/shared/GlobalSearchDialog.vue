<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue'
import { ElDialog } from 'element-plus'
import { api, buildSearchQuery, isHighRiskTag, type SearchHit, type SearchResponse } from '../api'
import { desktopOffline } from '../desktop/bridge'
import { errorText } from '../desktop/errors'
import {
  isLocalSearchFallbackError,
  localSearch,
  mapLocalSearchHit,
  matchesLocalSearchTypeFilter,
  supportsLocalSearchType,
} from '../desktop/sync'
import { layoutState } from '../mobile/layout'
import { isDesktopShell } from '../platform'
import { REQUIREMENT_STATUS_LABELS, type RequirementStatus } from '../tasks/requirementsApi'
import { statusNames } from '../tasks/tasksApi'
import {
  GLOBAL_SEARCH_TABS,
  type HighlightSegment,
  isAbortError,
  isEditableShortcutTarget,
  isGlobalSearchShortcut,
  searchHitKey,
  splitFtsHighlightSegments,
  splitHighlightSegments,
} from './searchHighlight'

const TYPE_LABELS: Record<string, string> = {
  requirement: '需求',
  task: '任务',
  document: '文档',
  markdown: '文档',
  html: 'HTML',
  image: '图片',
  asset: '附件',
  site: '站点',
  workspace: '空间',
  project: '项目',
}

const SEARCH_DEBOUNCE_MS = 200
const SEARCH_PAGE_LIMIT = 20

const props = withDefaults(defineProps<{
  open: boolean
  initialQuery?: string
  initialTag?: string
  initialType?: string
  compact?: boolean
}>(), {
  initialQuery: '',
  initialTag: '',
  initialType: '',
  compact: undefined,
})

const emit = defineEmits<{
  'update:open': [value: boolean]
  'update:query': [value: string]
  select: [hit: SearchHit]
}>()

const isCompact = computed(() => props.compact ?? layoutState.level === 'compact')
const dialogOpen = computed({
  get: () => props.open,
  set: value => emit('update:open', value),
})

const query = ref('')
const tag = ref('')
const activeType = ref('')
const tagInputOpen = ref(false)

const hits = ref<SearchHit[]>([])
const nextCursor = ref<string | null>(null)
const hasMore = ref(false)
const loading = ref(false)
const loadingMore = ref(false)
const searched = ref(false)
const error = ref('')
const activeIndex = ref(-1)
const queryDirty = ref(false)
const usingLocalFallback = ref(false)

const queryInputRef = ref<HTMLInputElement | null>(null)
const resultsListRef = ref<HTMLElement | null>(null)

let debounceTimer: ReturnType<typeof setTimeout> | null = null
let activeController: AbortController | null = null
let requestSeq = 0
let syncingProps = false
let ignoreHoverUntilPointerMove = false

const canSearch = computed(() => Boolean(query.value.trim() || tag.value.trim()))
const activeOptionId = computed(() =>
  activeIndex.value >= 0 && activeIndex.value < hits.value.length
    ? `global-search-option-${activeIndex.value}`
    : undefined,
)

function clearDebounce() {
  if (debounceTimer !== null) {
    clearTimeout(debounceTimer)
    debounceTimer = null
  }
}

function abortPending() {
  clearDebounce()
  activeController?.abort()
  activeController = null
  requestSeq += 1
}

function resetResults() {
  hits.value = []
  nextCursor.value = null
  hasMore.value = false
  searched.value = false
  error.value = ''
  activeIndex.value = -1
  loading.value = false
  loadingMore.value = false
  queryDirty.value = false
  usingLocalFallback.value = false
}

function focusSearchInput() {
  const input = queryInputRef.value
  if (!input) return
  input.focus()
  input.select()
}

function clearStaleSearchResults() {
  hits.value = []
  activeIndex.value = -1
  nextCursor.value = null
  hasMore.value = false
  searched.value = false
  usingLocalFallback.value = false
}

function scheduleSearch() {
  abortPending()
  loading.value = false
  loadingMore.value = false
  clearStaleSearchResults()
  error.value = ''
  emit('update:query', query.value)
  if (!canSearch.value) {
    resetResults()
    return
  }
  queryDirty.value = true
  debounceTimer = setTimeout(() => {
    debounceTimer = null
    void executeSearch({ append: false })
  }, SEARCH_DEBOUNCE_MS)
}

async function executeSearch(options: { append: boolean }) {
  clearDebounce()
  const q = query.value.trim()
  const t = tag.value.trim()
  if (!q && !t) {
    abortPending()
    resetResults()
    return
  }

  const shouldAppend = options.append && !queryDirty.value
  const cursorToUse = shouldAppend ? nextCursor.value : null
  if (shouldAppend && (!cursorToUse || loading.value || loadingMore.value)) {
    return
  }

  activeController?.abort()
  const controller = new AbortController()
  activeController = controller
  const seq = ++requestSeq

  error.value = ''
  if (shouldAppend) {
    loadingMore.value = true
  } else {
    loading.value = true
    loadingMore.value = false
    clearStaleSearchResults()
    queryDirty.value = false
  }

  try {
    const qs = buildSearchQuery({
      q,
      tag: t,
      type: activeType.value,
      limit: SEARCH_PAGE_LIMIT,
      includeSnippets: true,
      cursor: cursorToUse,
    })
    const response = await api<SearchResponse>(`/v1/search?${qs.toString()}`, {
      signal: controller.signal,
    })

    if (seq !== requestSeq || controller.signal.aborted) return

    const incoming = Array.isArray(response.results) ? response.results : []
    usingLocalFallback.value = false
    if (shouldAppend) {
      const seen = new Set(hits.value.map(searchHitKey))
      const merged = [...hits.value]
      for (const item of incoming) {
        const key = searchHitKey(item)
        if (!seen.has(key)) {
          seen.add(key)
          merged.push(item)
        }
      }
      hits.value = merged
    } else {
      hits.value = incoming
      activeIndex.value = incoming.length > 0 ? 0 : -1
    }

    nextCursor.value = response.nextCursor ?? null
    hasMore.value = Boolean(response.hasMore && response.nextCursor)
    searched.value = true
  } catch (cause) {
    if (seq !== requestSeq || controller.signal.aborted || isAbortError(cause)) return
    const canFallbackLocal = isDesktopShell()
      && !shouldAppend
      && isLocalSearchFallbackError(cause, desktopOffline())
    if (canFallbackLocal) {
      if (t) {
        clearStaleSearchResults()
        error.value = '当前处于离线或服务暂不可用状态，本地缓存搜索暂不支持按标签筛选，请清除标签或联网后重试。'
        return
      }
      if (!supportsLocalSearchType(activeType.value)) {
        clearStaleSearchResults()
        error.value = '当前处于离线或服务暂不可用状态，本地缓存仅支持搜索已同步的 Markdown/HTML 文档，请切换至“全部”或“文档”分类或联网后重试。'
        return
      }
      if (q) {
        try {
          const localRows = await localSearch(q, SEARCH_PAGE_LIMIT)
          if (seq !== requestSeq || controller.signal.aborted) return
          const mapped = (Array.isArray(localRows) ? localRows : [])
            .map(row => mapLocalSearchHit(row, q))
            .filter(hit => matchesLocalSearchTypeFilter(hit.type as 'markdown' | 'html', activeType.value))
          usingLocalFallback.value = true
          hits.value = mapped
          activeIndex.value = mapped.length > 0 ? 0 : -1
          nextCursor.value = null
          hasMore.value = false
          searched.value = true
          error.value = ''
          return
        } catch {
          if (seq !== requestSeq || controller.signal.aborted) return
          // 本地离线索引同样受在线访问或租约约束不可用时，清理旧状态并保留原始服务端错误提示。
        }
      }
    }
    if (!shouldAppend) {
      clearStaleSearchResults()
    }
    error.value = errorText(cause)
  } finally {
    if (seq === requestSeq) {
      loading.value = false
      loadingMore.value = false
      if (activeController === controller) {
        activeController = null
      }
    }
  }
}

function selectTab(tabValue: string) {
  if (activeType.value === tabValue) return
  activeType.value = tabValue
  abortPending()
  nextCursor.value = null
  hasMore.value = false
  error.value = ''
  if (canSearch.value) {
    void executeSearch({ append: false })
  } else {
    resetResults()
  }
}

function clearQuery() {
  syncingProps = true
  query.value = ''
  syncingProps = false
  emit('update:query', '')
  if (tag.value.trim()) {
    void executeSearch({ append: false })
  } else {
    abortPending()
    resetResults()
  }
  void nextTick(focusSearchInput)
}

function clearTag() {
  syncingProps = true
  tag.value = ''
  syncingProps = false
  if (query.value.trim()) {
    void executeSearch({ append: false })
  } else {
    abortPending()
    resetResults()
  }
}

function selectHit(hit: SearchHit) {
  if (queryDirty.value || loading.value || !searched.value) return
  emit('select', hit)
  emit('update:open', false)
}

function scrollActiveOptionIntoView() {
  void nextTick(() => {
    const id = activeOptionId.value
    if (!id) return
    const target = resultsListRef.value?.querySelector<HTMLElement>(`#${id}`)
    target?.scrollIntoView({ block: 'nearest' })
  })
}

function onOptionHover(idx: number) {
  if (ignoreHoverUntilPointerMove) return
  activeIndex.value = idx
}

function onResultsPointerMove() {
  ignoreHoverUntilPointerMove = false
}

function onDialogKeydown(event: KeyboardEvent) {
  if (!props.open) return
  if (event.isComposing || event.keyCode === 229) return
  if (event.key === 'Escape') {
    event.preventDefault()
    event.stopPropagation()
    emit('update:open', false)
    return
  }
  if (event.key === 'ArrowDown') {
    if (hits.value.length === 0) return
    event.preventDefault()
    ignoreHoverUntilPointerMove = true
    activeIndex.value = activeIndex.value < 0 ? 0 : (activeIndex.value + 1) % hits.value.length
    scrollActiveOptionIntoView()
    return
  }
  if (event.key === 'ArrowUp') {
    if (hits.value.length === 0) return
    event.preventDefault()
    ignoreHoverUntilPointerMove = true
    activeIndex.value = activeIndex.value <= 0 ? hits.value.length - 1 : activeIndex.value - 1
    scrollActiveOptionIntoView()
    return
  }
  if (event.key === 'Enter') {
    const target = event.target as HTMLElement | null
    if (target?.closest('button[data-search-action]')) return
    event.preventDefault()
    if (queryDirty.value) {
      void executeSearch({ append: false })
      return
    }
    if (loading.value) return
    if (!searched.value) {
      if (canSearch.value) void executeSearch({ append: false })
      return
    }
    const chosen = activeIndex.value >= 0 ? hits.value[activeIndex.value] : undefined
    if (chosen) {
      selectHit(chosen)
    } else if (canSearch.value) {
      void executeSearch({ append: false })
    }
  }
}

function onGlobalKeydown(event: KeyboardEvent) {
  if (!isGlobalSearchShortcut(event)) return
  if (props.open) {
    event.preventDefault()
    focusSearchInput()
    return
  }
  if (isEditableShortcutTarget(event.target)) return
  event.preventDefault()
  emit('update:open', true)
}

function hitTypeLabel(type: string): string {
  return TYPE_LABELS[type] ?? type
}

function hitStatusLabel(hit: SearchHit): string | null {
  if (!hit.status) return null
  if (hit.type === 'requirement') {
    return REQUIREMENT_STATUS_LABELS[hit.status as RequirementStatus] ?? hit.status
  }
  if (hit.type === 'task') {
    return statusNames[hit.status] ?? hit.status
  }
  return hit.status
}

function hitLocation(hit: SearchHit): string {
  if (hit.type === 'site') {
    return [hit.pagePath, hit.headingPath].filter(Boolean).join(' · ') || '站点'
  }
  if (hit.type === 'workspace') {
    return '工作空间'
  }
  if (hit.type === 'project' || hit.type === 'requirement' || hit.type === 'task') {
    return hit.path || hitTypeLabel(hit.type)
  }
  return [hit.path, hit.headingPath].filter(Boolean).join(' · ') || hitTypeLabel(hit.type)
}

function hitSnippet(hit: SearchHit): string {
  return hit.snippet?.trim() || hit.summary?.trim() || hit.description?.trim() || ''
}

function hitSnippetSegments(hit: SearchHit): HighlightSegment[] {
  const text = hitSnippet(hit)
  if (!text) return []
  return usingLocalFallback.value
    ? splitFtsHighlightSegments(text, hit.highlightTerms)
    : splitHighlightSegments(text, hit.highlightTerms)
}

function hitIsHighRisk(hit: SearchHit): boolean {
  return hit.securityRiskLevel === 'high'
    || (hit.generatedTags ?? []).some(isHighRiskTag)
    || (hit.tags ?? []).some(isHighRiskTag)
}

function hitAllTags(hit: SearchHit): string[] {
  const seen = new Set<string>()
  const merged: string[] = []
  const all = [...(hit.humanTags ?? []), ...(hit.generatedTags ?? []), ...(hit.tags ?? [])]
  for (const item of all) {
    if (!item || seen.has(item)) continue
    seen.add(item)
    merged.push(item)
    if (merged.length >= 6) break
  }
  return merged
}

function openFromProps() {
  syncingProps = true
  query.value = props.initialQuery ?? ''
  tag.value = props.initialTag ?? ''
  activeType.value = props.initialType ?? ''
  tagInputOpen.value = Boolean(tag.value.trim())
  syncingProps = false

  if (canSearch.value) {
    void executeSearch({ append: false })
  } else {
    abortPending()
    resetResults()
  }

  void nextTick(() => {
    focusSearchInput()
    window.setTimeout(focusSearchInput, 60)
  })
}

watch(
  () => props.open,
  opened => {
    if (opened) {
      openFromProps()
    } else {
      abortPending()
    }
  },
  { immediate: true },
)

watch(
  () => [props.initialQuery, props.initialTag, props.initialType] as const,
  ([nextQuery, nextTag, nextType], [prevQuery, prevTag, prevType]) => {
    if (!props.open) return
    let changed = false
    syncingProps = true
    if (nextQuery !== prevQuery && (nextQuery ?? '') !== query.value) {
      query.value = nextQuery ?? ''
      changed = true
    }
    if (nextTag !== prevTag && (nextTag ?? '') !== tag.value) {
      tag.value = nextTag ?? ''
      tagInputOpen.value = Boolean(tag.value.trim())
      changed = true
    }
    if (nextType !== prevType && (nextType ?? '') !== activeType.value) {
      activeType.value = nextType ?? ''
      changed = true
    }
    syncingProps = false
    if (!changed) return
    if (canSearch.value) {
      void executeSearch({ append: false })
    } else {
      abortPending()
      resetResults()
    }
  },
)

watch([query, tag], () => {
  if (!props.open || syncingProps) return
  scheduleSearch()
}, { flush: 'sync' })

onMounted(() => {
  window.addEventListener('keydown', onGlobalKeydown)
})

onUnmounted(() => {
  window.removeEventListener('keydown', onGlobalKeydown)
  abortPending()
})
</script>

<template>
  <ElDialog
    v-model="dialogOpen"
    title="快捷搜索"
    width="min(94vw, 760px)"
    :fullscreen="isCompact"
    :close-on-press-escape="false"
    class="global-search-dialog"
    :class="{ 'mobile-fullscreen-dialog': isCompact }"
    @opened="focusSearchInput"
  >
    <div
      class="gs-shell"
      :class="{ 'is-compact': isCompact }"
      @keydown="onDialogKeydown"
    >
      <div class="gs-top">
        <div class="gs-input-row">
          <div class="gs-query-box">
            <svg class="gs-icon" viewBox="0 0 24 24" fill="none" aria-hidden="true">
              <circle cx="11" cy="11" r="7" stroke="currentColor" stroke-width="2" />
              <path d="m20 20-3.5-3.5" stroke="currentColor" stroke-width="2" stroke-linecap="round" />
            </svg>
            <input
              id="search-dialog-query"
              ref="queryInputRef"
              v-model="query"
              type="search"
              maxlength="100"
              role="combobox"
              aria-label="搜索关键词"
              aria-autocomplete="list"
              aria-controls="global-search-results"
              :aria-expanded="hits.length > 0"
              :aria-activedescendant="activeOptionId"
              placeholder="搜索需求、任务、文档、站点、空间、项目"
            />
            <button
              v-if="query"
              type="button"
              class="gs-clear-btn"
              data-search-action="clear"
              aria-label="清空关键词"
              @click="clearQuery"
            >
              ×
            </button>
          </div>

          <button
            type="button"
            class="secondary-button gs-tag-toggle"
            :class="{ active: tagInputOpen || Boolean(tag.trim()) }"
            data-search-action="tag-toggle"
            :aria-expanded="tagInputOpen"
            @click="tagInputOpen = !tagInputOpen"
          >
            标签{{ tag.trim() ? ' · 1' : '' }}
          </button>
        </div>

        <div v-if="tagInputOpen || tag.trim()" class="gs-tag-row">
          <label class="gs-tag-label" for="global-search-tag">按标签筛选</label>
          <input
            id="global-search-tag"
            v-model="tag"
            type="search"
            maxlength="40"
            class="gs-tag-input"
            placeholder="输入人工或自动标签"
          />
          <button
            v-if="tag.trim()"
            type="button"
            class="secondary-button gs-tag-clear"
            data-search-action="clear-tag"
            @click="clearTag"
          >
            清除标签
          </button>
        </div>

        <div class="gs-tabs" role="tablist" aria-label="资源分类">
          <button
            v-for="tabItem in GLOBAL_SEARCH_TABS"
            :key="tabItem.value || 'all'"
            type="button"
            role="tab"
            data-search-action="tab"
            :data-tab="tabItem.value || 'all'"
            :aria-selected="activeType === tabItem.value"
            class="gs-tab"
            :class="{ active: activeType === tabItem.value }"
            @click="selectTab(tabItem.value)"
          >
            {{ tabItem.label }}
          </button>
        </div>
      </div>

      <p v-if="usingLocalFallback" class="gs-fallback-banner" role="status">
        当前处于离线或服务暂不可用状态，以下为本地缓存文档的搜索结果（仅支持已同步正文）。
      </p>

      <p v-if="error" class="form-error gs-feedback" role="alert">{{ error }}</p>

      <div
        v-if="loading && hits.length === 0"
        class="gs-state"
        role="status"
      >
        正在搜索…
      </div>
      <div
        v-else-if="!searched"
        class="gs-state"
      >
        输入关键词或标签开始搜索。
      </div>
      <div
        v-else-if="hits.length === 0"
        class="gs-state"
      >
        没有找到匹配结果。
      </div>
      <div
        v-else
        id="global-search-results"
        ref="resultsListRef"
        class="gs-results"
        role="listbox"
        aria-label="搜索结果"
        @pointermove="onResultsPointerMove"
      >
        <button
          v-for="(hit, idx) in hits"
          :id="`global-search-option-${idx}`"
          :key="searchHitKey(hit)"
          type="button"
          role="option"
          :aria-selected="idx === activeIndex"
          class="gs-hit"
          :class="{ active: idx === activeIndex }"
          @mouseenter="onOptionHover(idx)"
          @click="selectHit(hit)"
        >
          <div class="gs-hit-head">
            <span class="gs-type-badge" :class="`type-${hit.type}`">{{ hitTypeLabel(hit.type) }}</span>
            <strong class="gs-hit-title">
              <template v-for="(seg, sIdx) in splitHighlightSegments(hit.name, hit.highlightTerms)" :key="sIdx">
                <mark v-if="seg.match" class="gs-mark">{{ seg.text }}</mark>
                <template v-else>{{ seg.text }}</template>
              </template>
            </strong>
            <span
              v-if="hitStatusLabel(hit)"
              class="gs-status-badge"
              :class="`st-${hit.status}`"
            >
              {{ hitStatusLabel(hit) }}
            </span>
            <span v-if="hitIsHighRisk(hit)" class="security-risk-badge high">高危内容</span>
          </div>

          <div class="gs-hit-location">{{ hitLocation(hit) }}</div>

          <p v-if="hitSnippet(hit)" class="gs-hit-snippet">
            <template v-for="(seg, sIdx) in hitSnippetSegments(hit)" :key="sIdx">
              <mark v-if="seg.match" class="gs-mark">{{ seg.text }}</mark>
              <template v-else>{{ seg.text }}</template>
            </template>
          </p>

          <div v-if="hitAllTags(hit).length" class="gs-hit-tags">
            <span
              v-for="item in hitAllTags(hit)"
              :key="item"
              class="gs-hit-tag"
              :class="{ 'high-risk': isHighRiskTag(item) }"
            >
              # {{ item }}
            </span>
          </div>
        </button>

        <div v-if="hasMore && nextCursor && !queryDirty && !loading && !usingLocalFallback" class="gs-load-more-wrap">
          <button
            type="button"
            class="secondary-button gs-load-more"
            data-search-action="load-more"
            :disabled="loadingMore || loading"
            @click="executeSearch({ append: true })"
          >
            {{ loadingMore ? '正在加载…' : '加载更多' }}
          </button>
        </div>
      </div>

      <div v-if="!isCompact" class="gs-footer" aria-hidden="true">
        <span><kbd>↑</kbd> <kbd>↓</kbd> 切换</span>
        <span><kbd>Enter</kbd> 打开</span>
        <span><kbd>Esc</kbd> 关闭</span>
      </div>
    </div>
  </ElDialog>
</template>

<style scoped>
.gs-shell {
  display: flex;
  flex-direction: column;
  gap: 10px;
  min-width: 0;
}

.gs-top {
  display: flex;
  flex-direction: column;
  gap: 8px;
  min-width: 0;
}

.gs-input-row {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
}

.gs-query-box {
  flex: 1;
  min-width: 0;
  display: flex;
  align-items: center;
  gap: 8px;
  min-height: var(--control-height, 34px);
  padding: 0 8px 0 10px;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background: var(--surface);
}

.gs-query-box:focus-within {
  border-color: var(--accent);
  outline: 2px solid var(--refined-ring);
  outline-offset: 0;
}

.gs-icon {
  width: 15px;
  height: 15px;
  flex: none;
  color: var(--muted);
}

.gs-query-box input {
  flex: 1;
  min-width: 0;
  min-height: calc(var(--control-height, 34px) - 2px);
  border: 0;
  padding: 0;
  background: transparent;
  color: var(--ink);
  font-size: 13px;
}

.gs-query-box input:focus-visible {
  outline: none;
}

.gs-clear-btn {
  display: inline-grid;
  place-items: center;
  flex: none;
  width: 24px;
  height: 24px;
  min-height: 24px;
  padding: 0;
  border: 0;
  border-radius: 4px;
  background: transparent;
  color: var(--muted);
  font-size: 16px;
  line-height: 1;
}

.gs-clear-btn:hover {
  background: var(--line-soft);
  color: var(--ink);
}

.gs-tag-toggle {
  flex: none;
  min-height: var(--control-height, 34px);
  white-space: nowrap;
}

.gs-tag-toggle.active {
  border-color: var(--accent);
  background: var(--accent-soft);
  color: var(--accent);
}

.gs-tag-row {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
}

.gs-tag-label {
  flex: none;
  margin: 0;
  color: var(--muted);
  font-size: 12px;
  font-weight: 600;
}

.gs-tag-input {
  flex: 1;
  min-width: 0;
  min-height: var(--control-height, 34px);
}

.gs-tag-clear {
  flex: none;
  min-height: var(--control-height, 34px);
  white-space: nowrap;
}

.gs-tabs {
  display: flex;
  align-items: center;
  gap: 6px;
  overflow-x: auto;
  scrollbar-width: none;
  padding-bottom: 2px;
}

.gs-tabs::-webkit-scrollbar {
  display: none;
}

.gs-tab {
  flex: none;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-height: 30px;
  padding: 0 11px;
  border: 1px solid var(--line);
  border-radius: 6px;
  background: var(--surface);
  color: var(--ink-2);
  font-size: 12.5px;
  font-weight: 600;
  white-space: nowrap;
}

.gs-tab:hover {
  border-color: #c5d9d5;
  background: var(--accent-wash);
  color: var(--accent);
}

.gs-tab.active {
  border-color: var(--accent);
  background: var(--accent-soft);
  color: var(--accent);
}

.gs-fallback-banner {
  margin: 0;
  padding: 7px 10px;
  border: 1px solid #f0d39a;
  border-radius: 6px;
  background: #fffbeb;
  color: #854d0e;
  font-size: 12px;
  line-height: 1.45;
}

.gs-feedback {
  margin: 0;
}

.gs-state {
  padding: 28px 16px;
  text-align: center;
  color: var(--muted);
  font-size: 13px;
}

.gs-results {
  display: flex;
  flex-direction: column;
  gap: 6px;
  max-height: min(56vh, 460px);
  overflow-y: auto;
  padding-right: 2px;
}

.gs-hit {
  display: flex;
  flex-direction: column;
  align-items: stretch;
  gap: 4px;
  width: 100%;
  min-width: 0;
  text-align: left;
  padding: 10px 12px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--surface);
  color: var(--ink);
  transition: background-color 0.12s ease, border-color 0.12s ease;
}

.gs-hit:hover,
.gs-hit.active {
  border-color: #b6d3cf;
  background: var(--accent-wash);
}

.gs-hit-head {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
  min-width: 0;
}

.gs-type-badge {
  flex: none;
  display: inline-flex;
  align-items: center;
  padding: 1px 6px;
  border-radius: 4px;
  background: #f0f2f4;
  color: var(--ink-2);
  font-size: 11px;
  font-weight: 650;
  line-height: 1.5;
}

.gs-type-badge.type-requirement {
  background: #eef4ff;
  color: #2f5fb3;
}

.gs-type-badge.type-task {
  background: #fef3c7;
  color: #92400e;
}

.gs-type-badge.type-document,
.gs-type-badge.type-markdown,
.gs-type-badge.type-html {
  background: var(--accent-soft);
  color: var(--accent);
}

.gs-type-badge.type-site {
  background: #f3e8ff;
  color: #6b21a8;
}

.gs-type-badge.type-workspace,
.gs-type-badge.type-project {
  background: #ecfdf3;
  color: #15803d;
}

.gs-hit-title {
  flex: 1;
  min-width: 0;
  font-size: 13.5px;
  font-weight: 650;
  color: var(--ink);
  overflow-wrap: anywhere;
}

.gs-status-badge {
  flex: none;
  display: inline-flex;
  align-items: center;
  padding: 1px 7px;
  border-radius: 999px;
  background: #f3f4f6;
  color: #4b5563;
  font-size: 11px;
  font-weight: 600;
}

.gs-status-badge.st-active,
.gs-status-badge.st-in_progress {
  background: var(--accent-soft);
  color: var(--accent);
}

.gs-status-badge.st-completed,
.gs-status-badge.st-done {
  background: #ecfdf3;
  color: #15803d;
}

.gs-hit-location {
  color: var(--muted);
  font-size: 12px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.gs-hit-snippet {
  margin: 0;
  color: var(--ink-2);
  font-size: 12.5px;
  line-height: 1.5;
  display: -webkit-box;
  -webkit-line-clamp: 2;
  -webkit-box-orient: vertical;
  overflow: hidden;
  overflow-wrap: anywhere;
}

.gs-mark {
  background: #fef08a;
  color: var(--ink);
  padding: 0 2px;
  border-radius: 3px;
  font-weight: 600;
}

.gs-hit-tags {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
}

.gs-hit-tag {
  display: inline-flex;
  align-items: center;
  padding: 1px 6px;
  border-radius: 4px;
  background: var(--canvas);
  border: 1px solid var(--line);
  color: var(--muted);
  font-size: 11px;
}

.gs-hit-tag.high-risk {
  border-color: #f3c4c0;
  background: #fbeceb;
  color: var(--danger);
}

.gs-load-more-wrap {
  display: flex;
  justify-content: center;
  padding: 6px 0 2px;
}

.gs-load-more {
  min-width: 140px;
}

.gs-footer {
  display: flex;
  align-items: center;
  gap: 14px;
  padding-top: 8px;
  border-top: 1px solid var(--line-soft);
  color: var(--muted);
  font-size: 11.5px;
}

.gs-footer kbd {
  display: inline-block;
  padding: 1px 5px;
  border: 1px solid var(--line-strong);
  border-radius: 4px;
  background: var(--canvas);
  color: var(--ink-2);
  font-family: inherit;
  font-size: 11px;
}

.gs-shell.is-compact {
  flex: 1;
  min-height: 0;
}

.gs-shell.is-compact .gs-top {
  position: sticky;
  top: 0;
  z-index: 2;
  background: var(--surface);
  padding-bottom: 6px;
  border-bottom: 1px solid var(--line-soft);
}

.gs-shell.is-compact .gs-query-box {
  min-height: var(--tap-min, 44px);
}

.gs-shell.is-compact .gs-query-box input {
  min-height: calc(var(--tap-min, 44px) - 2px);
  font-size: var(--mobile-font-body, 16px);
}

.gs-shell.is-compact .gs-clear-btn {
  width: var(--tap-min, 44px);
  height: var(--tap-min, 44px);
  min-height: var(--tap-min, 44px);
  font-size: 20px;
}

.gs-shell.is-compact .gs-tag-toggle,
.gs-shell.is-compact .gs-tag-input,
.gs-shell.is-compact .gs-tag-clear,
.gs-shell.is-compact .gs-tab,
.gs-shell.is-compact .gs-load-more {
  min-height: var(--tap-min, 44px);
}

.gs-shell.is-compact .gs-tag-row {
  flex-wrap: wrap;
}

.gs-shell.is-compact .gs-tag-input {
  flex: 1 1 180px;
}

.gs-shell.is-compact .gs-tab {
  padding: 0 14px;
  border-radius: 999px;
  font-size: 13px;
}

.gs-shell.is-compact .gs-results {
  max-height: none;
  overflow: visible;
  padding-right: 0;
}

.gs-shell.is-compact .gs-hit {
  min-height: 60px;
  padding: 12px 14px;
}

.gs-shell.is-compact .gs-hit-location {
  white-space: normal;
  overflow-wrap: anywhere;
}

.gs-shell.is-compact .gs-load-more {
  width: 100%;
}

@media (max-width: 760px) {
  .gs-query-box,
  .gs-tag-toggle,
  .gs-tag-input,
  .gs-tag-clear,
  .gs-tab,
  .gs-load-more {
    min-height: var(--tap-min, 44px);
  }
}
</style>
