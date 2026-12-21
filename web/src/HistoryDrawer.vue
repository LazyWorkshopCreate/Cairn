<script setup lang="ts">
import { isDesktopShell } from './platform'
import { useRouter } from 'vue-router'
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import type { FileNode } from './api'
import TextDiffViewer from './TextDiffViewer.vue'
import RenderedDiffViewer from './RenderedDiffViewer.vue'
import ImageDiffViewer from './ImageDiffViewer.vue'
import { desktopIpcAvailable } from './desktop/bridge'
import { downloadDesktopAsset } from './desktop/assets'
import { errorText } from './desktop/errors'
import { confirmAction } from './dialog'
import { listCachedRevisions, readCachedRevisionText } from './desktop/revisions'
import {
  collapseRapidRevisions,
  compareRevisions,
  defaultDuplicateName,
  duplicateRevision,
  formatBytes,
  formatDeltaBytes,
  formatSourceKind,
  formatTimestamp,
  listRevisions,
  isPlainTextAttachment,
  readRevisionText,
  restoreRevision,
  revisionContentUrl,
  RevisionActionError,
  type CompareResponse,
  type DuplicateRevisionResponse,
  type RestoreRevisionResponse,
  type RevisionItem,
} from './revisions'

const router = isDesktopShell() ? useRouter() : undefined
const props = withDefaults(
  defineProps<{
    open: boolean
    workspaceId: string
    node: FileNode | null
    currentTag: string
    canWrite: boolean
    theme?: 'light' | 'dark'
    wide?: boolean
    compact?: boolean
    offline?: boolean
    dirty?: boolean
    initialRevId?: string | null
    initialCompareId?: string | null
    viewedRevisionId?: string | null
  }>(),
  {
    theme: 'light',
    wide: false,
    compact: false,
    offline: false,
    initialRevId: null,
    initialCompareId: null,
    viewedRevisionId: null,
  },
)

const emit = defineEmits<{
  close: []
  inspect: [revision: RevisionItem | null]
  restored: [result: RestoreRevisionResponse]
  duplicated: [result: DuplicateRevisionResponse]
  selectionChange: [payload: { revId: string | null; compareId: string | null }]
}>()

const revisions = ref<RevisionItem[]>([])
const totalCount = ref(0)
const hasMore = ref(false)
const nextCursor = ref<number | null>(null)
const loadingList = ref(false)
const loadingMore = ref(false)
const listError = ref('')

const collapseConsecutive = ref(true)
const expandedGroups = ref<Record<string, boolean>>({})

const baseRevisionId = ref<string | null>(null)
const targetRevisionId = ref<string | null>(null)
const compareResult = ref<CompareResponse | null>(null)
const baseText = ref('')
const targetText = ref('')
const loadingCompare = ref(false)
const downloadError = ref('')
async function downloadHistoryFile(event: MouseEvent, revisionId: string) {
  if (!isDesktopShell()) return
  event.preventDefault()
  downloadError.value = ''
  try {
    await downloadDesktopAsset(revisionContentUrl(props.workspaceId, revisionId, true), props.node?.name ?? '文件')
  } catch (cause) { downloadError.value = errorText(cause) }
}
const compareError = ref('')
const compareTab = ref<'source' | 'rendered'>('source')
const compactView = ref<'timeline' | 'compare'>('timeline')

const restoreTarget = ref<RevisionItem | null>(null)
const restoreNote = ref('')
const restoreBusy = ref(false)
const restoreError = ref('')

const duplicateTarget = ref<RevisionItem | null>(null)
const duplicateName = ref('')
const duplicateNote = ref('')
const duplicateBusy = ref(false)
const duplicateError = ref('')

let compareSeq = 0
let listSeq = 0

const pinnedIds = computed(() => {
  const set = new Set<string>()
  if (baseRevisionId.value) set.add(baseRevisionId.value)
  if (targetRevisionId.value) set.add(targetRevisionId.value)
  if (props.viewedRevisionId) set.add(props.viewedRevisionId)
  return set
})

const groupedTimeline = computed(() =>
  collapseConsecutive.value
    ? collapseRapidRevisions(revisions.value, pinnedIds.value)
    : revisions.value.map(item => ({ primary: item, collapsed: [] as RevisionItem[] })),
)

interface TimelineCardEntry {
  rev: RevisionItem
  isNested: boolean
  collapsedCount: number
  expanded: boolean
  fallbackBId: string
}

const timelineCards = computed<TimelineCardEntry[]>(() => {
  const entries: TimelineCardEntry[] = []
  for (const group of groupedTimeline.value) {
    const expanded = !!expandedGroups.value[group.primary.id]
    entries.push({
      rev: group.primary,
      isNested: false,
      collapsedCount: group.collapsed.length,
      expanded,
      fallbackBId: group.primary.id,
    })
    if (expanded) {
      for (const sub of group.collapsed) {
        entries.push({
          rev: sub,
          isNested: true,
          collapsedCount: 0,
          expanded: false,
          fallbackBId: group.primary.id,
        })
      }
    }
  }
  return entries
})

const drawerFullscreen = ref(false)

const isTextFile = computed(() => props.node?.kind === 1 || props.node?.kind === 2)
const isMarkdownOrHtml = computed(() => props.node?.kind === 1 || props.node?.kind === 2)
const isPlainTextAsset = computed(() => props.node?.kind === 4 && isPlainTextAttachment(props.node.name))
const textLanguage = computed<'markdown' | 'html' | 'plain'>(() =>
  props.node?.kind === 2 ? 'html' : props.node?.kind === 1 ? 'markdown' : 'plain',
)

const assetExtension = computed(() =>
  (props.node?.name ?? '').toLowerCase().split('.').pop() ?? '',
)

function defaultSelection(items: RevisionItem[]): void {
  if (!items.length) {
    baseRevisionId.value = null
    targetRevisionId.value = null
    return
  }

  const targetFromRoute = props.initialRevId && items.some(i => i.id === props.initialRevId)
    ? props.initialRevId
    : items[0].id

  const targetIdx = items.findIndex(i => i.id === targetFromRoute)
  const fallbackBase = targetIdx + 1 < items.length ? items[targetIdx + 1].id : items[0].id
  const baseFromRoute = props.initialCompareId && items.some(i => i.id === props.initialCompareId)
    ? props.initialCompareId
    : fallbackBase

  baseRevisionId.value = baseFromRoute
  targetRevisionId.value = targetFromRoute
}

const cachedBlobById = ref<Record<string, boolean>>({})

async function reloadList(): Promise<void> {
  if (!props.open || !props.node) return
  if (props.offline) {
    if (!desktopIpcAvailable()) {
      listError.value = ''
      revisions.value = []
      cachedBlobById.value = {}
      return
    }
    const seq = ++listSeq
    loadingList.value = true
    listError.value = ''
    try {
      const cached = await listCachedRevisions(props.workspaceId, props.node.id)
      if (seq !== listSeq) return
      const blobMap: Record<string, boolean> = {}
      const mapped: RevisionItem[] = cached.map((item, idx) => {
        blobMap[item.id] = item.blobCached
        return {
          id: item.id,
          revisionNumber: cached.length - idx,
          parentRevisionId: null,
          restoredFromRevisionId: null,
          restoredFromRevisionNumber: null,
          authorUserId: '',
          authorDisplayName: item.source === 'local' ? '本机离线草稿' : '离线缓存快照',
          sourceKind: item.source === 'local' ? ('desktop' as const) : ('unknown' as const),
          sourceClientId: null,
          note: item.blobCached ? null : '正文未缓存（仅元数据）',
          contentType: item.contentType,
          length: item.length,
          sha256: item.sha256,
          createdAt: item.createdAt,
          isCurrent: item.isCurrent,
        }
      })
      cachedBlobById.value = blobMap
      revisions.value = mapped
      totalCount.value = mapped.length
      hasMore.value = false
      nextCursor.value = null
      defaultSelection(mapped)
    } catch (cause) {
      if (seq !== listSeq) return
      revisions.value = []
      cachedBlobById.value = {}
      listError.value = cause instanceof Error ? cause.message : '读取离线缓存版本失败。'
    } finally {
      if (seq === listSeq) loadingList.value = false
    }
    return
  }

  cachedBlobById.value = {}
  const seq = ++listSeq
  loadingList.value = true
  listError.value = ''
  try {
    const res = await listRevisions(props.workspaceId, props.node.id, { limit: 30 })
    if (seq !== listSeq) return
    revisions.value = res.items
    totalCount.value = res.totalCount
    hasMore.value = res.hasMore
    nextCursor.value = res.nextBeforeRevisionNumber
    defaultSelection(res.items)
  } catch (cause) {
    if (seq !== listSeq) return
    listError.value = cause instanceof Error ? cause.message : '加载版本历史失败。'
  } finally {
    if (seq === listSeq) loadingList.value = false
  }
}

async function loadMore(): Promise<void> {
  if (!props.node || !hasMore.value || !nextCursor.value || loadingMore.value) return
  loadingMore.value = true
  try {
    const res = await listRevisions(props.workspaceId, props.node.id, {
      limit: 30,
      beforeRevisionNumber: nextCursor.value,
    })
    const known = new Set(revisions.value.map(i => i.id))
    for (const item of res.items) {
      if (!known.has(item.id)) revisions.value.push(item)
    }
    totalCount.value = res.totalCount
    hasMore.value = res.hasMore
    nextCursor.value = res.nextBeforeRevisionNumber
  } catch (cause) {
    listError.value = cause instanceof Error ? cause.message : '加载更多版本失败。'
  } finally {
    loadingMore.value = false
  }
}

async function runCompare(): Promise<void> {
  if (!props.open || !props.node) return
  const baseId = baseRevisionId.value
  const targetId = targetRevisionId.value
  if (!baseId || !targetId) {
    compareResult.value = null
    return
  }
  if (props.offline) {
    if (!desktopIpcAvailable()) return
    const baseItem = revisions.value.find(i => i.id === baseId)
    const targetItem = revisions.value.find(i => i.id === targetId)
    if (!baseItem || !targetItem) return
    if (!cachedBlobById.value[baseId] || !cachedBlobById.value[targetId] || !(isTextFile.value || isMarkdownOrHtml.value)) {
      compareResult.value = null
      compareError.value = '离线快照模式下仅支持对两份已在本机缓存的文本快照进行差异比对，其余对比需联网。'
      return
    }
    const seq = ++compareSeq
    loadingCompare.value = true
    compareError.value = ''
    compareTab.value = 'source'
    try {
      const [bTxt, tTxt] = await Promise.all([
        readCachedRevisionText(props.workspaceId, baseId),
        baseId === targetId
          ? Promise.resolve('')
          : readCachedRevisionText(props.workspaceId, targetId),
      ])
      if (seq !== compareSeq) return
      const finalTargetText = baseId === targetId ? bTxt : tTxt
      baseText.value = bTxt
      targetText.value = finalTargetText
      compareResult.value = {
        nodeId: props.node.id,
        kind: props.node.kind,
        compareMode: bTxt === finalTargetText ? 'identical' : 'text_diff',
        identical: bTxt === finalTargetText,
        base: {
          id: baseItem.id,
          revisionNumber: baseItem.revisionNumber,
          length: baseItem.length,
          sha256: baseItem.sha256,
          contentType: baseItem.contentType,
          createdAt: baseItem.createdAt,
          authorDisplayName: baseItem.authorDisplayName,
        },
        target: {
          id: targetItem.id,
          revisionNumber: targetItem.revisionNumber,
          length: targetItem.length,
          sha256: targetItem.sha256,
          contentType: targetItem.contentType,
          createdAt: targetItem.createdAt,
          authorDisplayName: targetItem.authorDisplayName,
        },
        summary: {
          addedLines: 0,
          removedLines: 0,
          hunkCount: 0,
          deltaBytes: targetItem.length - baseItem.length,
          patchTruncated: false,
        },
        unifiedDiff: null,
        blockDiffs: [],
      }
    } catch (cause) {
      if (seq !== compareSeq) return
      compareError.value = cause instanceof Error ? cause.message : '读取离线缓存差异失败。'
    } finally {
      if (seq === compareSeq) loadingCompare.value = false
    }
    return
  }

  const seq = ++compareSeq
  loadingCompare.value = true
  compareError.value = ''
  emit('selectionChange', { revId: targetId, compareId: baseId })

  try {
    const res = await compareRevisions(props.workspaceId, props.node.id, baseId, targetId)
    if (seq !== compareSeq) return
    compareResult.value = res

    if (res.compareMode === 'text_diff' && (isTextFile.value || isMarkdownOrHtml.value || isPlainTextAsset.value)) {
      const [bTxt, tTxt] = await Promise.all([
        readRevisionText(props.workspaceId, baseId),
        baseId === targetId
          ? Promise.resolve('')
          : readRevisionText(props.workspaceId, targetId),
      ])
      if (seq !== compareSeq) return
      baseText.value = bTxt
      targetText.value = baseId === targetId ? bTxt : tTxt
    } else if (res.compareMode === 'identical' && isTextFile.value) {
      const txt = await readRevisionText(props.workspaceId, targetId)
      if (seq !== compareSeq) return
      baseText.value = txt
      targetText.value = txt
    } else {
      baseText.value = ''
      targetText.value = ''
    }
  } catch (cause) {
    if (seq !== compareSeq) return
    compareError.value = cause instanceof Error ? cause.message : '版本对比失败。'
  } finally {
    if (seq === compareSeq) loadingCompare.value = false
  }
}

function selectPair(baseId: string, targetId: string): void {
  baseRevisionId.value = baseId
  targetRevisionId.value = targetId
  if (props.compact) compactView.value = 'compare'
}

function swapPair(): void {
  if (!baseRevisionId.value || !targetRevisionId.value) return
  const prevBase = baseRevisionId.value
  baseRevisionId.value = targetRevisionId.value
  targetRevisionId.value = prevBase
}

function toggleGroup(id: string): void {
  expandedGroups.value[id] = !expandedGroups.value[id]
}

function beginRestore(item: RevisionItem): void {
  restoreTarget.value = item
  restoreNote.value = ''
  restoreError.value = ''
}

async function confirmRestore(): Promise<void> {
  if (!props.node || !restoreTarget.value || restoreBusy.value) return
  if (props.dirty && !await confirmAction('编辑器中仍有未保存的本地修改，恢复历史版本会替换当前文档内容。确定继续恢复吗？', '恢复至此版本', true, '确认恢复')) return
  restoreBusy.value = true
  restoreError.value = ''
  try {
    const latestEtag = props.currentTag || `"${revisions.value.find(i => i.isCurrent)?.id.replaceAll('-', '') ?? ''}"`
    const result = await restoreRevision(
      props.workspaceId,
      props.node.id,
      restoreTarget.value.id,
      latestEtag,
      restoreNote.value,
    )
    restoreTarget.value = null
    restoreNote.value = ''
    emit('restored', result)
    await reloadList()
  } catch (cause) {
    restoreError.value = cause instanceof RevisionActionError
      ? cause.message
      : cause instanceof Error ? cause.message : '恢复失败。'
  } finally {
    restoreBusy.value = false
  }
}

function beginDuplicate(item: RevisionItem): void {
  if (!props.node) return
  duplicateTarget.value = item
  duplicateName.value = defaultDuplicateName(props.node.name, item.revisionNumber)
  duplicateNote.value = ''
  duplicateError.value = ''
}

async function confirmDuplicate(): Promise<void> {
  if (!props.node || !duplicateTarget.value || duplicateBusy.value) return
  duplicateBusy.value = true
  duplicateError.value = ''
  try {
    const result = await duplicateRevision(
      props.workspaceId,
      props.node.id,
      duplicateTarget.value.id,
      {
        name: duplicateName.value,
        note: duplicateNote.value,
      },
    )
    duplicateTarget.value = null
    duplicateName.value = ''
    duplicateNote.value = ''
    emit('duplicated', result)
  } catch (cause) {
    duplicateError.value = cause instanceof RevisionActionError
      ? cause.message
      : cause instanceof Error ? cause.message : '另存为副本失败。'
  } finally {
    duplicateBusy.value = false
  }
}

function openHistoricalPdf(revisionId: string): void {
  if (!props.node) return
  if (isDesktopShell() && router) {
    void router.push({ name: 'viewer', query: { workspaceId: props.workspaceId, fileId: props.node.id, revisionId } })
    return
  }
  window.open(
    `/viewer?workspaceId=${encodeURIComponent(props.workspaceId)}&fileId=${encodeURIComponent(props.node.id)}&revisionId=${encodeURIComponent(revisionId)}`,
    '_blank',
    'noopener,noreferrer',
  )
}

const drawerElement = ref<HTMLElement | null>(null)
let drawerReturnFocus: HTMLElement | null = null
let drawerBodyOverflow = ''
const FOCUSABLE_SELECTOR = 'a[href], button:not([disabled]), textarea:not([disabled]), input:not([disabled]), select:not([disabled]), [tabindex]:not([tabindex="-1"])'

function drawerFocusable(): HTMLElement[] {
  return Array.from(drawerElement.value?.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR) ?? [])
    .filter(element => element.getClientRects().length > 0)
}

function activateDrawerFocus(): void {
  drawerReturnFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
  drawerBodyOverflow = document.body.style.overflow
  document.body.style.overflow = 'hidden'
  void nextTick(() => {
    const first = drawerFocusable()[0]
    ;(first ?? drawerElement.value)?.focus()
  })
}

function deactivateDrawerFocus(): void {
  document.body.style.overflow = drawerBodyOverflow
  drawerReturnFocus?.focus()
  drawerReturnFocus = null
}

function onDrawerKeydown(event: KeyboardEvent): void {
  if (!props.open) return
  if (event.key === 'Tab') {
    const items = drawerFocusable()
    if (!items.length) {
      event.preventDefault()
      drawerElement.value?.focus()
      return
    }
    const first = items[0]!
    const last = items[items.length - 1]!
    const active = document.activeElement
    const outside = !drawerElement.value?.contains(active)
    if (event.shiftKey && (active === first || outside)) {
      event.preventDefault()
      last.focus()
    } else if (!event.shiftKey && (active === last || outside)) {
      event.preventDefault()
      first.focus()
    }
    return
  }
  if (event.key === 'Escape') {
    if (restoreTarget.value) { restoreTarget.value = null; return }
    if (duplicateTarget.value) { duplicateTarget.value = null; return }
    if (drawerFullscreen.value) { drawerFullscreen.value = false; return }
    emit('close')
  }
}

watch(() => props.open, open => {
  if (open) activateDrawerFocus()
  else deactivateDrawerFocus()
}, { immediate: true })

watch(() => [props.open, props.node?.id, props.currentTag, props.offline], ([open]) => {
  if (open) void reloadList()
  else drawerFullscreen.value = false
}, { immediate: true })

watch([baseRevisionId, targetRevisionId], () => {
  void runCompare()
})

onMounted(() => {
  document.addEventListener('keydown', onDrawerKeydown)
})
onBeforeUnmount(() => {
  document.removeEventListener('keydown', onDrawerKeydown)
  if (props.open) document.body.style.overflow = drawerBodyOverflow
})
</script>

<template>
  <Teleport to="body">
    <div v-if="open" class="history-backdrop" @click.self="emit('close')">
      <section
        ref="drawerElement"
        class="history-drawer"
        :class="{ 'is-compact': compact, 'is-fullscreen': drawerFullscreen }"
        role="dialog"
        aria-modal="true"
        tabindex="-1"
        :aria-label="`历史版本与差异对比：${node?.name ?? ''}`"
      >
        <p v-if="downloadError" class="form-error" role="alert">{{ downloadError }}</p>
      <header class="history-header">
          <div class="history-title-group">
            <h2>历史版本 · {{ node?.name }}</h2>
            <span v-if="totalCount" class="history-count">共 {{ totalCount }} 个版本</span>
          </div>
          <div class="history-header-actions">
            <div v-if="compact" class="compact-section-tabs" role="tablist" aria-label="历史与对比切换">
              <button
                type="button"
                role="tab"
                :aria-selected="compactView === 'timeline'"
                class="hdr-btn"
                :class="{ active: compactView === 'timeline' }"
                @click="compactView = 'timeline'"
              >版本时间轴</button>
              <button
                type="button"
                role="tab"
                :aria-selected="compactView === 'compare'"
                class="hdr-btn"
                :class="{ active: compactView === 'compare' }"
                @click="compactView = 'compare'"
              >差异对比</button>
            </div>
            <button type="button" class="hdr-icon-btn" aria-label="刷新历史列表" title="刷新" @click="reloadList">
              <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M20 11a8 8 0 1 1-2.5-5.8M20 4v6h-6" /></svg>
            </button>
            <slot name="browse" />
            <button
              type="button"
              class="hdr-icon-btn"
              :class="{ active: drawerFullscreen }"
              :aria-pressed="drawerFullscreen"
              :aria-label="drawerFullscreen ? '退出全屏' : '全屏查看'"
              :title="drawerFullscreen ? '退出全屏' : '全屏查看'"
              @click="drawerFullscreen = !drawerFullscreen"
            >
              <svg viewBox="0 0 24 24" fill="none" aria-hidden="true">
                <path v-if="!drawerFullscreen" d="M4 9V4h5m6 0h5v5M4 15v5h5m6 0h5v-5" />
                <path v-else d="M9 4v5H4m16 0h-5V4M4 15h5v5m6 0v-5h5" />
              </svg>
            </button>
            <button type="button" class="hdr-icon-btn close-btn" aria-label="关闭历史面板" title="关闭" @click="emit('close')">
              <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M18 6 6 18M6 6l12 12" /></svg>
            </button>
          </div>
        </header>

        <div v-if="offline" class="history-offline-banner" role="note">
          当前处于离线状态 · 离线快照模式（部分能力需联网）：仅展示本机已缓存快照，恢复、另存与云端历史比对需联网后使用。
        </div>

        <div class="history-body" :class="{ 'is-compact': compact }">
          <!-- Left pane: Revision Timeline -->
          <aside v-show="!compact || compactView === 'timeline'" class="timeline-pane" aria-label="版本历史时间轴">
            <div class="timeline-controls">
              <label class="collapse-toggle">
                <input v-model="collapseConsecutive" type="checkbox" />
                <span>合并 10 分钟内同作者连续保存</span>
              </label>
            </div>

            <p v-if="listError" class="form-error" role="alert">{{ listError }}</p>
            <div v-else-if="loadingList" class="timeline-loading" role="status">正在加载历史记录…</div>
            <div v-else-if="!groupedTimeline.length" class="timeline-empty">暂无历史记录。</div>

            <ul v-else class="revision-list">
              <li
                v-for="entry in timelineCards"
                :key="entry.rev.id"
                class="revision-card"
                :class="{
                  'is-nested': entry.isNested,
                  'is-current': entry.rev.isCurrent,
                  'is-base': entry.rev.id === baseRevisionId,
                  'is-target': entry.rev.id === targetRevisionId,
                  'is-inspected': entry.rev.id === viewedRevisionId,
                }"
              >
                <div class="rev-card-head">
                  <div class="rev-badges">
                    <strong class="rev-number">v{{ entry.rev.revisionNumber }}</strong>
                    <span v-if="entry.rev.isCurrent" class="badge badge-current">当前版</span>
                    <span class="badge badge-source">{{ formatSourceKind(entry.rev.sourceKind) }}</span>
                    <span v-if="entry.rev.restoredFromRevisionNumber" class="badge badge-restored">
                      恢复自 v{{ entry.rev.restoredFromRevisionNumber }}
                    </span>
                    <span v-if="entry.rev.id === baseRevisionId" class="badge badge-a">基准 A</span>
                    <span v-if="entry.rev.id === targetRevisionId" class="badge badge-b">对比 B</span>
                  </div>
                  <span class="rev-time">{{ formatTimestamp(entry.rev.createdAt) }}</span>
                </div>

                <div class="rev-meta-row">
                  <div class="rev-meta">
                    <span>{{ entry.rev.authorDisplayName }}</span>
                    <span>{{ formatBytes(entry.rev.length) }}</span>
                    <code v-if="!entry.isNested" class="rev-sha" :title="entry.rev.sha256">{{ entry.rev.sha256.slice(0, 8) }}</code>
                  </div>

                  <div class="rev-actions" role="group" :aria-label="`v${entry.rev.revisionNumber} 操作`">
                    <button
                      type="button"
                      class="rev-icon-btn"
                      aria-label="查看此历史版本"
                      :disabled="offline && cachedBlobById[entry.rev.id] === false"
                      :title="offline && cachedBlobById[entry.rev.id] === false ? '该快照正文未缓存到本机' : '查看快照'"
                      @click="emit('inspect', entry.rev); if (compact) emit('close')"
                    >
                      <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M2 12s3.5-6 10-6 10 6 10 6-3.5 6-10 6-10-6-10-6Z" /><circle cx="12" cy="12" r="2.5" /></svg>
                    </button>
                    <button
                      type="button"
                      class="rev-icon-btn"
                      :class="{ active: baseRevisionId === entry.rev.id }"
                      aria-label="设为对比基准 A"
                      title="设为对比基准 A"
                      @click="selectPair(entry.rev.id, targetRevisionId ?? entry.fallbackBId)"
                    >
                      <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><rect x="4" y="4" width="16" height="16" rx="4" /><path d="m9.5 16 2.5-8 2.5 8M10.2 13.5h3.6" /></svg>
                    </button>
                    <button
                      type="button"
                      class="rev-icon-btn"
                      :class="{ active: targetRevisionId === entry.rev.id }"
                      aria-label="设为对比目标 B"
                      title="设为对比目标 B"
                      @click="selectPair(baseRevisionId ?? entry.rev.id, entry.rev.id)"
                    >
                      <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><rect x="4" y="4" width="16" height="16" rx="4" /><path d="M9 8h4a2.2 2.2 0 0 1 0 4H9Zm0 4h4.4a2.2 2.2 0 0 1 0 4H9Z" /></svg>
                    </button>
                    <button
                      v-if="canWrite && !entry.rev.isCurrent"
                      type="button"
                      class="rev-icon-btn primary-tint"
                      :disabled="offline"
                      aria-label="恢复此版"
                      :title="offline ? '离线模式不可恢复，请联网后操作' : '恢复至此版本'"
                      @click="beginRestore(entry.rev)"
                    >
                      <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M3 12a9 9 0 1 0 3-6.7L3 8" /><path d="M3 3v5h5" /></svg>
                    </button>
                    <button
                      v-if="canWrite"
                      type="button"
                      class="rev-icon-btn"
                      :disabled="offline"
                      aria-label="另存副本"
                      :title="offline ? '离线模式不可另存副本，请联网后操作' : '另存为副本'"
                      @click="beginDuplicate(entry.rev)"
                    >
                      <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><rect x="9" y="9" width="11" height="11" rx="2" /><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1" /></svg>
                    </button>
                    <a
                      v-if="!offline"
                      class="rev-icon-btn"
                      :href="revisionContentUrl(workspaceId, entry.rev.id, true)"
                      @click="downloadHistoryFile($event, entry.rev.id)"
                      :download="node?.name"
                      aria-label="下载"
                      title="下载此版本"
                      rel="noopener noreferrer"
                    >
                      <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M12 3v12m0 0 4-4m-4 4-4-4M4 17v3h16v-3" /></svg>
                    </a>
                  </div>
                </div>

                <p v-if="entry.rev.note" class="rev-note">{{ entry.rev.note }}</p>

                <button
                  v-if="entry.collapsedCount"
                  type="button"
                  class="expand-group-btn"
                  :aria-expanded="entry.expanded"
                  @click="toggleGroup(entry.rev.id)"
                >
                  {{ entry.expanded
                    ? `收起中间 ${entry.collapsedCount} 次连续保存`
                    : `展开中间 ${entry.collapsedCount} 次连续保存` }}
                </button>
              </li>
            </ul>

            <button
              v-if="hasMore"
              type="button"
              class="load-more-btn"
              :disabled="loadingMore"
              @click="loadMore"
            >{{ loadingMore ? '正在加载更多…' : '加载更早版本' }}</button>
          </aside>

          <!-- Right pane: Diff Viewer & Strategy Workspace -->
          <div v-show="!compact || compactView === 'compare'" class="compare-pane">
            <div class="compare-header-bar">
              <button
                v-if="compact"
                type="button"
                class="hdr-btn compact-back-timeline"
                @click="compactView = 'timeline'"
              >
                ← 返回版本列表
              </button>
              <div class="pair-selectors">
                <label class="pair-select-label">
                  <span>基准 A</span>
                  <select v-model="baseRevisionId" aria-label="选择基准版本 A">
                    <option v-for="rev in revisions" :key="rev.id" :value="rev.id">
                      v{{ rev.revisionNumber }} · {{ rev.authorDisplayName }} ({{ formatTimestamp(rev.createdAt) }})
                    </option>
                  </select>
                </label>
                <button type="button" class="hdr-icon-btn swap-btn" aria-label="交换对比方向" title="对调 A/B" @click="swapPair">
                  <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="m17 4 4 4-4 4M21 8H7M7 20l-4-4 4-4M3 16h14" /></svg>
                </button>
                <label class="pair-select-label">
                  <span>目标 B</span>
                  <select v-model="targetRevisionId" aria-label="选择目标版本 B">
                    <option v-for="rev in revisions" :key="rev.id" :value="rev.id">
                      v{{ rev.revisionNumber }} · {{ rev.authorDisplayName }} ({{ formatTimestamp(rev.createdAt) }})
                    </option>
                  </select>
                </label>
              </div>

              <div class="compare-header-right">
                <div v-if="compareResult" class="compare-summary-badges">
                  <span class="sum-pill plus">+{{ compareResult.summary.addedLines }}</span>
                  <span class="sum-pill minus">-{{ compareResult.summary.removedLines }}</span>
                  <span class="sum-pill delta">{{ formatDeltaBytes(compareResult.summary.deltaBytes) }}</span>
                  <span v-if="compareResult.summary.hunkCount > 0" class="sum-pill hunks">
                    {{ compareResult.summary.hunkCount }} 处更改
                  </span>
                </div>
                <div
                  v-if="compareResult?.compareMode === 'text_diff' && isMarkdownOrHtml && !offline"
                  class="diff-mode-switch-bar"
                  role="tablist"
                  aria-label="文本对比视图类型"
                >
                  <button
                    type="button"
                    role="tab"
                    :aria-selected="compareTab === 'source'"
                    class="hdr-icon-btn"
                    :class="{ active: compareTab === 'source' }"
                    aria-label="源码 Diff"
                    title="源码 Diff"
                    @click="compareTab = 'source'"
                  >
                    <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="m8 7-5 5 5 5M16 7l5 5-5 5M13.5 5l-3 14" /></svg>
                  </button>
                  <button
                    type="button"
                    role="tab"
                    :aria-selected="compareTab === 'rendered'"
                    class="hdr-icon-btn"
                    :class="{ active: compareTab === 'rendered' }"
                    aria-label="渲染对照"
                    title="渲染对照"
                    @click="compareTab = 'rendered'"
                  >
                    <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M2 12s3.5-6 10-6 10 6 10 6-3.5 6-10 6-10-6-10-6Z" /><circle cx="12" cy="12" r="2.5" /></svg>
                  </button>
                </div>
              </div>
            </div>

            <!-- Inline confirmation dialogs inside drawer -->
            <div v-if="restoreTarget" class="inline-action-card" role="region" aria-label="确认恢复版本">
              <h3>恢复到 v{{ restoreTarget.revisionNumber }}？</h3>
              <p>恢复会新建一个最新修订号（保留所有历史不被覆盖），当前讨论批注将被标记待重新锚定。</p>
              <label>
                <span>可选恢复说明（最多 200 字）</span>
                <input v-model="restoreNote" maxlength="200" placeholder="例如：回滚到部署前稳定稿" />
              </label>
              <p v-if="restoreError" class="form-error" role="alert">{{ restoreError }}</p>
              <div class="inline-card-actions">
                <button type="button" class="secondary-button" :disabled="restoreBusy" @click="restoreTarget = null">取消</button>
                <button type="button" class="primary-button" :disabled="restoreBusy" @click="confirmRestore">
                  {{ restoreBusy ? '正在恢复…' : '确认恢复为此版本' }}
                </button>
              </div>
            </div>

            <div v-if="duplicateTarget" class="inline-action-card" role="region" aria-label="另存历史版本为副本">
              <h3>将 v{{ duplicateTarget.revisionNumber }} 另存为独立新文档</h3>
              <label>
                <span>副本名称（同目录，扩展名需保持一致）</span>
                <input v-model="duplicateName" maxlength="200" required />
              </label>
              <label>
                <span>可选备注（最多 200 字）</span>
                <input v-model="duplicateNote" maxlength="200" placeholder="例如：保存旧方案留档" />
              </label>
              <p v-if="duplicateError" class="form-error" role="alert">{{ duplicateError }}</p>
              <div class="inline-card-actions">
                <button type="button" class="secondary-button" :disabled="duplicateBusy" @click="duplicateTarget = null">取消</button>
                <button type="button" class="primary-button" :disabled="duplicateBusy" @click="confirmDuplicate">
                  {{ duplicateBusy ? '正在创建…' : '确认创建副本' }}
                </button>
              </div>
            </div>

            <p v-if="compareError" class="form-error" role="alert">{{ compareError }}</p>
            <div v-else-if="loadingCompare" class="compare-loading" role="status">正在计算差异…</div>

            <template v-else-if="compareResult">
              <div v-if="compareResult.compareMode === 'identical'" class="compare-notice-card">
                <h3>两个版本内容完全一致</h3>
                <p>v{{ compareResult.base.revisionNumber }} 与 v{{ compareResult.target.revisionNumber }} 字节哈希一致（<code>{{ compareResult.target.sha256.slice(0, 12) }}</code>），没有任何正文或文件变更。</p>
              </div>

              <div v-else-if="compareResult.compareMode === 'too_large' || compareResult.compareMode === 'timeout'" class="compare-notice-card warning">
                <h3>{{ compareResult.compareMode === 'timeout' ? '对比计算超时，已自动降级' : '文件超出交互式 Diff 阈值，已切换安全模式' }}</h3>
                <p>
                  原因：{{
                    compareResult.compareMode === 'timeout'
                      ? '复杂度较高已保护服务端响应'
                      : compareResult.exceededReason === 'line_limit'
                        ? '单版本超过 50,000 行'
                        : compareResult.exceededReason === 'binary_detected'
                          ? '包含非文本二进制字符'
                          : isPlainTextAsset
                            ? '单版本超过 1 MiB 纯文本对比限制'
                            : '单版本超过 2 MiB 限制'
                  }}。文件大小变化：<strong>{{ formatDeltaBytes(compareResult.summary.deltaBytes) }}</strong>。
                </p>
                <div class="inline-card-actions">
                  <a
                    class="secondary-button"
                    :href="revisionContentUrl(workspaceId, compareResult.base.id, true)"
                    @click="downloadHistoryFile($event, compareResult.base.id)"
                    rel="noopener noreferrer"
                  >下载 v{{ compareResult.base.revisionNumber }}</a>
                  <a
                    class="secondary-button"
                    :href="revisionContentUrl(workspaceId, compareResult.target.id, true)"
                    @click="downloadHistoryFile($event, compareResult.target.id)"
                    rel="noopener noreferrer"
                  >下载 v{{ compareResult.target.revisionNumber }}</a>
                </div>
              </div>

              <template v-else-if="compareResult.compareMode === 'text_diff'">
                <div class="compare-stage">
                  <TextDiffViewer
                    v-if="compareTab === 'source' || !isMarkdownOrHtml"
                    :base-text="baseText"
                    :target-text="targetText"
                    :language="textLanguage"
                    :theme="theme"
                    :compact="compact"
                    :base-label="`v${compareResult.base.revisionNumber}`"
                    :target-label="`v${compareResult.target.revisionNumber}`"
                  />
                  <RenderedDiffViewer
                    v-else-if="node"
                    :workspace-id="workspaceId"
                    :node-id="node.id"
                    :node-kind="node.kind"
                    :base-revision-id="compareResult.base.id"
                    :base-number="compareResult.base.revisionNumber"
                    :target-revision-id="compareResult.target.id"
                    :target-number="compareResult.target.revisionNumber"
                    :block-diffs="compareResult.blockDiffs"
                    :base-text="baseText"
                    :target-text="targetText"
                    :theme="theme"
                    :wide="wide"
                    :compact="compact"
                    :offline="offline"
                  />
                </div>

                <div v-if="isPlainTextAsset && !offline" class="inline-card-actions" style="margin-top: 8px;">
                  <a
                    class="secondary-button"
                    :href="revisionContentUrl(workspaceId, compareResult.base.id, true)"
                    @click="downloadHistoryFile($event, compareResult.base.id)"
                    rel="noopener noreferrer"
                  >下载 v{{ compareResult.base.revisionNumber }}</a>
                  <a
                    class="secondary-button"
                    :href="revisionContentUrl(workspaceId, compareResult.target.id, true)"
                    @click="downloadHistoryFile($event, compareResult.target.id)"
                    rel="noopener noreferrer"
                  >下载 v{{ compareResult.target.revisionNumber }}</a>
                </div>
              </template>

              <ImageDiffViewer
                v-else-if="compareResult.compareMode === 'image_visual'"
                :workspace-id="workspaceId"
                :base-revision-id="compareResult.base.id"
                :base-number="compareResult.base.revisionNumber"
                :base-length="compareResult.base.length"
                :target-revision-id="compareResult.target.id"
                :target-number="compareResult.target.revisionNumber"
                :target-length="compareResult.target.length"
                :alt="node?.name ?? '图片'"
                :compact="compact"
              />

              <div v-else-if="compareResult.compareMode === 'pdf_visual'" class="compare-notice-card">
                <h3>PDF 历史版本对比</h3>
                <p>
                  基准 <strong>v{{ compareResult.base.revisionNumber }}</strong>（{{ formatBytes(compareResult.base.length) }}）
                  对比 目标 <strong>v{{ compareResult.target.revisionNumber }}</strong>（{{ formatBytes(compareResult.target.length) }}），
                  大小差异 {{ formatDeltaBytes(compareResult.summary.deltaBytes) }}。
                </p>
                <p v-if="compareResult.viewerSupported === false" class="form-hint">
                  其中一个版本超过 64 MiB 在线查看上限，请下载后对比。
                </p>
                <div class="inline-card-actions">
                  <button
                    v-if="compareResult.viewerSupported !== false"
                    type="button"
                    class="secondary-button"
                    @click="openHistoricalPdf(compareResult.base.id)"
                  >在隔离查看器打开 v{{ compareResult.base.revisionNumber }} ↗</button>
                  <button
                    v-if="compareResult.viewerSupported !== false"
                    type="button"
                    class="primary-button"
                    @click="openHistoricalPdf(compareResult.target.id)"
                  >在隔离查看器打开 v{{ compareResult.target.revisionNumber }} ↗</button>
                  <a
                    class="secondary-button"
                    :href="revisionContentUrl(workspaceId, compareResult.base.id, true)"
                    @click="downloadHistoryFile($event, compareResult.base.id)"
                    rel="noopener noreferrer"
                  >下载 v{{ compareResult.base.revisionNumber }}</a>
                  <a
                    class="secondary-button"
                    :href="revisionContentUrl(workspaceId, compareResult.target.id, true)"
                    @click="downloadHistoryFile($event, compareResult.target.id)"
                    rel="noopener noreferrer"
                  >下载 v{{ compareResult.target.revisionNumber }}</a>
                </div>
              </div>

              <div v-else class="compare-notice-card">
                <h3>文件元信息与内容指纹对比</h3>
                <p v-if="assetExtension === 'pptx'" class="form-hint">
                  演示文稿（.pptx）出于转换隔离限制仅支持查看当前最新版本的幻灯片；任意历史版本均可通过下方链接安全下载后对比。
                </p>
                <div v-if="compact" class="meta-compare-cards" role="list" aria-label="元信息对比卡片">
                  <div class="meta-compare-card" role="listitem">
                    <span class="meta-compare-field">作者</span>
                    <div class="meta-compare-values">
                      <span><strong>v{{ compareResult.base.revisionNumber }}：</strong>{{ compareResult.base.authorDisplayName }}</span>
                      <span><strong>v{{ compareResult.target.revisionNumber }}：</strong>{{ compareResult.target.authorDisplayName }}</span>
                    </div>
                  </div>
                  <div class="meta-compare-card" role="listitem">
                    <span class="meta-compare-field">时间</span>
                    <div class="meta-compare-values">
                      <span><strong>v{{ compareResult.base.revisionNumber }}：</strong>{{ formatTimestamp(compareResult.base.createdAt) }}</span>
                      <span><strong>v{{ compareResult.target.revisionNumber }}：</strong>{{ formatTimestamp(compareResult.target.createdAt) }}</span>
                    </div>
                  </div>
                  <div class="meta-compare-card" role="listitem">
                    <span class="meta-compare-field">大小</span>
                    <div class="meta-compare-values">
                      <span><strong>v{{ compareResult.base.revisionNumber }}：</strong>{{ formatBytes(compareResult.base.length) }}</span>
                      <span><strong>v{{ compareResult.target.revisionNumber }}：</strong>{{ formatBytes(compareResult.target.length) }} ({{ formatDeltaBytes(compareResult.summary.deltaBytes) }})</span>
                    </div>
                  </div>
                  <div class="meta-compare-card" role="listitem">
                    <span class="meta-compare-field">SHA-256</span>
                    <div class="meta-compare-values">
                      <span><strong>v{{ compareResult.base.revisionNumber }}：</strong><code>{{ compareResult.base.sha256.slice(0, 16) }}…</code></span>
                      <span><strong>v{{ compareResult.target.revisionNumber }}：</strong><code>{{ compareResult.target.sha256.slice(0, 16) }}…</code></span>
                    </div>
                  </div>
                </div>
                <table v-else class="meta-compare-table">
                  <thead>
                    <tr><th>字段</th><th>v{{ compareResult.base.revisionNumber }}（基准）</th><th>v{{ compareResult.target.revisionNumber }}（目标）</th></tr>
                  </thead>
                  <tbody>
                    <tr><td>作者</td><td>{{ compareResult.base.authorDisplayName }}</td><td>{{ compareResult.target.authorDisplayName }}</td></tr>
                    <tr><td>时间</td><td>{{ formatTimestamp(compareResult.base.createdAt) }}</td><td>{{ formatTimestamp(compareResult.target.createdAt) }}</td></tr>
                    <tr><td>大小</td><td>{{ formatBytes(compareResult.base.length) }}</td><td>{{ formatBytes(compareResult.target.length) }} ({{ formatDeltaBytes(compareResult.summary.deltaBytes) }})</td></tr>
                    <tr><td>SHA-256</td><td><code>{{ compareResult.base.sha256.slice(0, 16) }}…</code></td><td><code>{{ compareResult.target.sha256.slice(0, 16) }}…</code></td></tr>
                  </tbody>
                </table>
                <div class="inline-card-actions">
                  <a
                    class="secondary-button"
                    :href="revisionContentUrl(workspaceId, compareResult.base.id, true)"
                    @click="downloadHistoryFile($event, compareResult.base.id)"
                    rel="noopener noreferrer"
                  >下载 v{{ compareResult.base.revisionNumber }}</a>
                  <a
                    class="secondary-button"
                    :href="revisionContentUrl(workspaceId, compareResult.target.id, true)"
                    @click="downloadHistoryFile($event, compareResult.target.id)"
                    rel="noopener noreferrer"
                  >下载 v{{ compareResult.target.revisionNumber }}</a>
                </div>
              </div>
            </template>
          </div>
        </div>
      </section>
    </div>
  </Teleport>
</template>

<style scoped>
.history-backdrop {
  position: fixed;
  inset: 0;
  z-index: 60;
  background: rgba(18, 30, 27, 0.42);
  display: flex;
  justify-content: flex-end;
}
.history-drawer {
  width: min(96vw, 1280px);
  height: 100%;
  background: #fff;
  display: flex;
  flex-direction: column;
  box-shadow: -8px 0 32px rgba(0, 0, 0, 0.16);
}
.history-drawer.is-compact {
  width: 100vw;
  max-width: 100vw;
  height: var(--app-height, 100dvh);
  padding: var(--safe-top) var(--safe-right) var(--safe-bottom) var(--safe-left);
  box-shadow: none;
}
.history-drawer.is-fullscreen {
  width: 100vw;
  max-width: 100vw;
  height: 100dvh;
  box-shadow: none;
}
.history-header {
  flex: none;
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 8px;
  padding: 10px 16px;
  border-bottom: 1px solid var(--line, #d9e2df);
  background: #f6f9f8;
}
.history-title-group {
  display: flex;
  align-items: baseline;
  gap: 10px;
  min-width: 0;
}
.history-title-group h2 {
  margin: 0;
  font-size: 16px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.history-count { font-size: 12px; color: #5b716b; white-space: nowrap; }
.history-header-actions {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
}
.compact-section-tabs { display: flex; gap: 4px; }
.hdr-btn {
  min-height: 32px;
  padding: 4px 12px;
  border: 1px solid #c9d6d2;
  border-radius: 6px;
  background: #fff;
  color: #18332d;
  font-size: 12px;
  cursor: pointer;
}
.hdr-btn.active {
  border-color: #165e3b;
  background: #e8f5ee;
  color: #165e3b;
  font-weight: 600;
}
.hdr-icon-btn {
  display: grid;
  flex: none;
  place-items: center;
  width: 28px;
  height: 28px;
  padding: 4px;
  border: 1px solid transparent;
  border-radius: 6px;
  background: transparent;
  color: #536a61;
  cursor: pointer;
}
.hdr-icon-btn:hover,
.hdr-icon-btn.active {
  background: #eaf3ee;
  color: var(--accent, #0b6b5f);
}
.hdr-icon-btn:focus-visible { outline: 2px solid var(--control-focus, #0b6b5f); outline-offset: 2px; }
.hdr-icon-btn svg {
  width: 15px;
  height: 15px;
  stroke: currentColor;
  stroke-width: 1.85;
  stroke-linecap: round;
  stroke-linejoin: round;
}
.history-offline-banner {
  flex: none;
  padding: 8px 16px;
  background: #fff8e6;
  border-bottom: 1px solid #eed595;
  color: #6b4e08;
  font-size: 12px;
}
.history-body {
  flex: 1 1 auto;
  min-height: 0;
  display: grid;
  grid-template-columns: 340px 1fr;
}
.history-body.is-compact {
  grid-template-columns: 1fr;
}
.timeline-pane {
  border-right: 1px solid var(--line, #d9e2df);
  overflow-y: auto;
  padding: 10px;
  display: flex;
  flex-direction: column;
  gap: 8px;
  background: #fbfdfc;
}
.timeline-controls { padding-bottom: 6px; border-bottom: 1px solid #e7eeec; }
.collapse-toggle {
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 12px;
  color: #384a45;
  cursor: pointer;
}
.revision-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.revision-card {
  border: 1px solid #dce6e3;
  border-radius: 8px;
  padding: 9px 10px;
  background: #fff;
  display: flex;
  flex-direction: column;
  gap: 6px;
}
.revision-card.is-nested {
  margin-left: 14px;
  background: #f9fbfa;
  border-style: dashed;
}
.revision-card.is-base { border-left: 3px solid #cf222e; }
.revision-card.is-target { border-right: 3px solid #1a7f37; }
.revision-card.is-inspected { box-shadow: 0 0 0 2px #0969da; }
.rev-card-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 6px;
}
.rev-badges {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 4px;
}
.rev-number { font-size: 13px; color: #18332d; }
.badge {
  padding: 1px 6px;
  border-radius: 999px;
  font-size: 11px;
  font-weight: 600;
}
.badge-current { background: #165e3b; color: #fff; }
.badge-source { background: #edf3f1; color: #384a45; }
.badge-restored { background: #eef4ff; color: #0550ae; }
.badge-a { background: #ffebe9; color: #cf222e; }
.badge-b { background: #dafbe1; color: #1a7f37; }
.rev-time { font-size: 11px; color: #5b716b; white-space: nowrap; }
.rev-meta-row {
  position: relative;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  min-height: 26px;
}
.rev-meta {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
  font-size: 12px;
  color: #5b716b;
}
.rev-sha { font-size: 11px; background: #f2f6f5; padding: 0 4px; border-radius: 3px; }
.rev-note {
  margin: 0;
  padding: 4px 6px;
  border-radius: 4px;
  background: #f6f9f8;
  font-size: 12px;
  color: #243832;
}
.rev-actions {
  position: absolute;
  right: 0;
  top: 50%;
  transform: translateY(-50%);
  display: inline-flex;
  align-items: center;
  gap: 2px;
  padding: 2px;
  border: 1px solid #d2ddd9;
  border-radius: 7px;
  background: rgba(255, 255, 255, 0.96);
  box-shadow: 0 2px 8px rgba(18, 30, 27, 0.1);
  opacity: 0;
  pointer-events: none;
  transition: opacity 0.14s ease;
}
.revision-card:hover .rev-actions,
.revision-card:focus-within .rev-actions {
  opacity: 1;
  pointer-events: auto;
}
.rev-icon-btn {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 24px;
  height: 24px;
  padding: 0;
  border: 1px solid transparent;
  border-radius: 5px;
  background: transparent;
  color: #466058;
  text-decoration: none;
  cursor: pointer;
}
.rev-icon-btn:hover:not(:disabled) {
  background: #eaf3ee;
  color: var(--accent, #0b6b5f);
}
.rev-icon-btn.active {
  border-color: #9dc5ef;
  background: #eaf3ff;
  color: #0550ae;
}
.rev-icon-btn.primary-tint:hover:not(:disabled) {
  background: #e6f4ed;
  color: #165e3b;
}
.rev-icon-btn:focus-visible { outline: 2px solid var(--control-focus, #0b6b5f); outline-offset: 2px; }
.rev-icon-btn:disabled { opacity: 0.4; cursor: not-allowed; }
.rev-icon-btn svg {
  width: 14px;
  height: 14px;
  stroke: currentColor;
  stroke-width: 1.85;
  stroke-linecap: round;
  stroke-linejoin: round;
}
.expand-group-btn,
.load-more-btn {
  min-height: 30px;
  border: 1px dashed #c0d0ca;
  border-radius: 6px;
  background: #f6f9f8;
  color: #384a45;
  font-size: 12px;
  cursor: pointer;
}
.compare-pane {
  display: flex;
  flex-direction: column;
  min-height: 0;
  overflow-y: auto;
  padding: 12px;
  gap: 10px;
}
.compare-header-bar {
  flex: none;
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}
.pair-selectors {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
}
.pair-select-label {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-size: 12px;
  color: #384a45;
}
.pair-select-label select {
  max-width: 240px;
  min-height: 32px;
  height: 32px;
  padding: 0 24px 0 8px;
  border: 1px solid #c9d6d2;
  border-radius: 6px;
  font-size: 12px;
}
.compare-header-right {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
}
.compare-summary-badges {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
  font-size: 12px;
  font-weight: 600;
}
.sum-pill { padding: 2px 8px; border-radius: 999px; }
.sum-pill.plus { background: #dafbe1; color: #1a7f37; }
.sum-pill.minus { background: #ffebe9; color: #cf222e; }
.sum-pill.delta { background: #eef4ff; color: #0550ae; }
.sum-pill.hunks { background: #f2f6f5; color: #384a45; }
.diff-mode-switch-bar {
  display: inline-flex;
  align-items: center;
  gap: 2px;
  padding: 2px;
  border: 1px solid #dce6e3;
  border-radius: 7px;
  background: #f6f9f8;
}
.compare-stage {
  flex: 1 1 auto;
  min-height: 320px;
}
.inline-action-card,
.compare-notice-card {
  border: 1px solid #d9e2df;
  border-radius: 8px;
  padding: 12px 14px;
  background: #f9fbfa;
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.compare-notice-card.warning { background: #fff8e6; border-color: #eed595; }
.inline-action-card h3,
.compare-notice-card h3 { margin: 0; font-size: 14px; }
.inline-action-card label { display: flex; flex-direction: column; gap: 4px; font-size: 12px; }
.inline-action-card input { padding: 6px 10px; border: 1px solid #c9d6d2; border-radius: 6px; }
.inline-card-actions { display: flex; flex-wrap: wrap; gap: 8px; justify-content: flex-end; }
.meta-compare-table { width: 100%; border-collapse: collapse; font-size: 12px; }
.meta-compare-table th,
.meta-compare-table td { border: 1px solid #dce6e3; padding: 6px 8px; text-align: left; }
.meta-compare-cards { display: grid; gap: 8px; }
.meta-compare-card {
  display: grid;
  gap: 6px;
  padding: 10px 12px;
  border: 1px solid #dce6e3;
  border-radius: 8px;
  background: #fff;
}
.meta-compare-field { font-size: 12px; font-weight: 700; color: #5b716b; }
.meta-compare-values { display: grid; gap: 4px; font-size: 13px; color: #18332d; overflow-wrap: anywhere; }
.timeline-loading,
.timeline-empty,
.compare-loading { padding: 16px; color: #5b716b; font-size: 13px; text-align: center; }

@media (hover: none), (pointer: coarse) {
  .rev-meta-row {
    flex-direction: column;
    align-items: flex-start;
  }
  .rev-actions {
    position: static;
    transform: none;
    opacity: 1;
    pointer-events: auto;
    flex-wrap: wrap;
  }
  .rev-icon-btn {
    width: var(--ctrl-btn-icon, 44px);
    height: var(--ctrl-btn-icon, 44px);
  }
}

@media (max-width: 760px) {
  .history-body { grid-template-columns: 1fr; }
  .hdr-btn, .expand-group-btn, .load-more-btn {
    min-height: var(--ctrl-h, 44px);
    padding: 8px 12px;
    font-size: 13px;
  }
  .hdr-icon-btn, .rev-icon-btn {
    width: var(--ctrl-btn-icon, 44px);
    height: var(--ctrl-btn-icon, 44px);
  }
  .rev-meta-row { flex-direction: column; align-items: flex-start; }
  .rev-actions {
    position: static;
    transform: none;
    opacity: 1;
    pointer-events: auto;
    flex-wrap: wrap;
  }
  .pair-selectors { width: 100%; }
  .pair-select-label { flex: 1 1 100%; }
  .pair-select-label select {
    min-height: var(--ctrl-h, 44px);
    max-width: 100%;
    width: 100%;
    font-size: var(--ctrl-font, 16px);
  }
}
.history-drawer.is-compact .hdr-btn,
.history-drawer.is-compact .expand-group-btn,
.history-drawer.is-compact .load-more-btn,
[data-layout="compact"] .hdr-btn,
[data-layout="compact"] .expand-group-btn,
[data-layout="compact"] .load-more-btn {
  min-height: var(--ctrl-h, 44px);
  padding: 8px 12px;
  font-size: 13px;
}
.history-drawer.is-compact .hdr-icon-btn,
.history-drawer.is-compact .rev-icon-btn,
[data-layout="compact"] .hdr-icon-btn,
[data-layout="compact"] .rev-icon-btn {
  width: var(--ctrl-btn-icon, 44px);
  height: var(--ctrl-btn-icon, 44px);
}
.history-drawer.is-compact .rev-meta-row,
[data-layout="compact"] .rev-meta-row { flex-direction: column; align-items: flex-start; }
.history-drawer.is-compact .rev-actions,
[data-layout="compact"] .rev-actions {
  position: static;
  transform: none;
  opacity: 1;
  pointer-events: auto;
  flex-wrap: wrap;
}
.history-drawer.is-compact .pair-selectors {
  width: 100%;
  flex-direction: column;
  align-items: stretch;
}
.history-drawer.is-compact .pair-select-label {
  width: 100%;
}
.history-drawer.is-compact .pair-select-label select,
[data-layout="compact"] .pair-select-label select {
  min-height: var(--ctrl-h, 44px);
  max-width: 100%;
  width: 100%;
  font-size: var(--ctrl-font, 16px);
}
.history-drawer.is-compact .inline-action-card input,
[data-layout="compact"] .inline-action-card input {
  min-height: var(--ctrl-h, 44px);
  font-size: var(--ctrl-font, 16px);
}
.history-drawer.is-compact .inline-card-actions a,
.history-drawer.is-compact .inline-card-actions button {
  min-height: var(--ctrl-h, 44px);
  display: inline-flex;
  align-items: center;
  justify-content: center;
}
</style>
