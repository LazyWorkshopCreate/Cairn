<script setup lang="ts">
import { computed, defineComponent, h, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { confirmAction } from './dialog'
import { errorText } from './desktop/errors'
import BottomSheet from './mobile/BottomSheet.vue'
import { AbortableGeneration } from './workbench/requestGuards'
import {
  anchorStateLabel, createDiscussion, deleteComment, editComment, listDiscussions,
  reanchorThread, replyDiscussion, setThreadState,
  type AnchorRequest, type DiscussionThread
} from './discussions'

const props = defineProps<{
  workspaceId: string
  nodeId: string
  revision: string
  compact: boolean
  canModerate: boolean
  offline: boolean
  readonly?: boolean
  interactiveHtmlMode?: boolean
  viewedRevisionId?: string | null
  viewedRevisionNumber?: number | null
  pendingSelection: { quote: string; anchor: AnchorRequest } | null
  activeThreadId: string | null
}>()

const emit = defineEmits<{
  changed: []
  close: []
  clearSelection: []
  activate: [threadId: string]
  jumpToCurrent: [threadId?: string]
  requestAnnotatedView: [threadId?: string]
}>()

function onThreadSelect(threadId: string): void {
  emit('activate', threadId)
  if (props.interactiveHtmlMode) {
    emit('requestAnnotatedView', threadId)
  }
}

/**
 * 卡片只在自身获得焦点时响应 Enter/Space。回复输入框、删除/回复按钮等子控件
 * 的键盘事件会冒泡到卡片，必须放行原生行为（空格输入、按钮激活）。
 */
function onThreadKeydown(event: KeyboardEvent, threadId: string): void {
  if (event.target !== event.currentTarget) return
  if (event.key !== 'Enter' && event.key !== ' ' && event.key !== 'Spacebar') return
  event.preventDefault()
  onThreadSelect(threadId)
}

const threads = ref<DiscussionThread[]>([])
const filter = ref<'open' | 'resolved' | 'all'>('open')
const error = ref('')
const reads = new AbortableGeneration()
const loading = ref(false)
const sending = ref(false)
const busy = computed(() => loading.value || sending.value)
let disposed = false
const composer = ref('')
const replyDrafts = new Map<string, string>()
const replyText = ref('')
const replyTarget = ref<string | null>(null)
const editTarget = ref<{ threadId: string; commentId: string; version: number; body: string } | null>(null)
const reanchorTarget = ref<string | null>(null)
const unresolvedCount = ref(0)
const orphanedCount = ref(0)

const listRef = ref<HTMLElement | null>(null)
const sheetSnap = ref<'auto' | 'half' | 'full'>('half')

const visible = computed(() => threads.value.filter(thread =>
  filter.value === 'all' || thread.state === filter.value))
const canSubmit = computed(() => composer.value.trim().length > 0 && !busy.value && !props.offline && !props.readonly)
const statusSummary = computed(() => `未解决 ${unresolvedCount.value} · 原文已改动 ${orphanedCount.value}`)

const activeThreadIndex = computed(() => {
  if (!visible.value.length) return -1
  if (!props.activeThreadId) return 0
  const idx = visible.value.findIndex(thread => thread.id === props.activeThreadId)
  return idx >= 0 ? idx : 0
})

function stepThread(delta: -1 | 1): void {
  if (!visible.value.length) return
  const base = activeThreadIndex.value >= 0 ? activeThreadIndex.value : 0
  const nextIndex = (base + delta + visible.value.length) % visible.value.length
  const nextThread = visible.value[nextIndex]
  if (nextThread) emit('activate', nextThread.id)
}

const PanelFrame = defineComponent({
  name: 'DiscussionPanelFrame',
  setup(_, { slots }) {
    return () => props.compact
      ? h(
          BottomSheet,
          {
            open: true,
            title: '讨论与批注',
            description: statusSummary.value,
            snap: sheetSnap.value,
            expandable: true,
            'onUpdate:snap': (value: 'auto' | 'half' | 'full') => {
              sheetSnap.value = value
            },
            onClose: () => emit('close'),
          },
          {
            default: () => h('div', { class: 'discussion-panel is-compact', 'aria-label': '文档讨论' }, slots.default?.()),
          },
        )
      : h('aside', { class: 'discussion-panel', 'aria-label': '文档讨论' }, slots.default?.())
  },
})

async function load(): Promise<void> {
  if (disposed) return
  const { generation, signal } = reads.begin()
  error.value = ''
  if (props.offline || !props.nodeId || !props.revision) {
    threads.value = []
    unresolvedCount.value = orphanedCount.value = 0
    loading.value = false
    return
  }
  loading.value = true
  try {
    const result = await listDiscussions(
      props.workspaceId,
      props.nodeId,
      props.revision,
      filter.value,
      { signal, sourceRevisionId: props.readonly ? props.viewedRevisionId : undefined },
    )
    if (!reads.isCurrent(generation)) return
    threads.value = result.items
    unresolvedCount.value = result.unresolvedCount
    orphanedCount.value = result.orphanedCount
    if (result.partial) error.value = '部分批注状态仍在更新，请稍后刷新。'
  } catch (cause) {
    if (!reads.isCurrent(generation)) return
    threads.value = []
    unresolvedCount.value = orphanedCount.value = 0
    error.value = errorText(cause, '无法加载讨论。')
  } finally {
    if (reads.isCurrent(generation)) loading.value = false
  }
}

async function run(task: () => Promise<unknown>): Promise<boolean> {
  if (disposed || busy.value || props.readonly || props.offline) return false
  const revision = props.revision
  const current = () => !disposed && revision === props.revision && !props.readonly && !props.offline
  sending.value = true
  error.value = ''
  try {
    await task()
    if (!current()) return false
    emit('changed')
    await load()
    return current()
  } catch (cause) {
    if (current()) error.value = errorText(cause, '操作失败，请重试。')
    return false
  } finally { sending.value = false }
}

async function submitComposer(): Promise<void> {
  const body = composer.value.trim()
  if (!body) return
  const selection = props.pendingSelection
  const sent = await run(() => createDiscussion(props.workspaceId, props.nodeId, props.revision, body,
    selection?.anchor ?? null))
  if (!sent) return
  if (composer.value.trim() === body) composer.value = ''
  if (props.pendingSelection === selection) emit('clearSelection')
}

async function submitReply(threadId: string): Promise<void> {
  const body = replyText.value.trim()
  if (!body) return
  const sent = await run(() => replyDiscussion(props.workspaceId, props.nodeId, threadId, body))
  if (!sent || replyTarget.value !== threadId || replyText.value.trim() !== body) return
  replyText.value = ''
  replyTarget.value = null
  replyDrafts.delete(threadId)
}

async function submitEdit(): Promise<void> {
  const target = editTarget.value
  if (!target) return
  const body = composer.value.trim()
  if (!body) return
  const sent = await run(() => editComment(props.workspaceId, props.nodeId,
    target.threadId, target.commentId, body, target.version))
  if (!sent || editTarget.value !== target || composer.value.trim() !== body) return
  composer.value = ''
  editTarget.value = null
}

function beginEdit(threadId: string, commentId: string, version: number, body: string): void {
  editTarget.value = { threadId, commentId, version, body }
  composer.value = body
  replyTarget.value = null
}

async function removeComment(threadId: string, commentId: string, version: number,
  own: boolean): Promise<void> {
  if (!own && !await confirmAction('确定移除这条评论？内容会保留占位与审计记录。', '移除评论')) return
  await run(() => deleteComment(props.workspaceId, props.nodeId, threadId,
    commentId, version, !own))
}

async function changeState(thread: DiscussionThread, action: 'resolve' | 'reopen'): Promise<void> {
  await run(() => setThreadState(props.workspaceId, props.nodeId, thread.id, action, thread.version))
}

function startReanchor(threadId: string): void {
  reanchorTarget.value = threadId
  error.value = '请在预览中选中新的位置。'
}

function commentsFor(thread: DiscussionThread) {
  return thread.comments ?? []
}

watch(() => [props.workspaceId, props.nodeId, props.revision, filter.value, props.offline, props.readonly, props.viewedRevisionId], load)
watch(() => props.pendingSelection, async selection => {
  if (!selection || !reanchorTarget.value) return
  const thread = threads.value.find(item => item.id === reanchorTarget.value)
  const target = reanchorTarget.value
  reanchorTarget.value = null
  error.value = ''
  if (!thread) return
  const sent = await run(() => reanchorThread(props.workspaceId, props.nodeId, target,
    props.revision, selection.anchor, thread.version))
  if (sent && props.pendingSelection === selection) emit('clearSelection')
})
watch(
  () => [props.activeThreadId, threads.value.length] as const,
  async ([id]) => {
    if (!id) return
    const thread = threads.value.find(item => item.id === id)
    if (thread && filter.value !== 'all' && thread.state !== filter.value) filter.value = 'all'
    await nextTick()
    const targetEl = listRef.value?.querySelector<HTMLElement>(`[data-thread-id="${id}"]`)
    targetEl?.scrollIntoView?.({ block: 'nearest' })
  },
  { immediate: true },
)

const isReanchoring = computed(() => reanchorTarget.value !== null)

onMounted(load)
onBeforeUnmount(() => {
  disposed = true
  reads.cancel()
})

defineExpose({ load, startReanchor, isReanchoring })
</script>

<template>
  <PanelFrame>
    <header v-if="!compact" class="discussion-header">
      <div>
        <strong>讨论与批注</strong>
        <span class="discussion-counts">{{ statusSummary }}</span>
      </div>
      <button type="button" class="toolbar-icon-button discussion-close-btn" aria-label="关闭讨论" title="关闭讨论" @click="emit('close')">
        <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M18 6 6 18M6 6l12 12" /></svg>
      </button>
    </header>

    <div v-if="offline" class="discussion-offline" role="status">
      需联网查看讨论。桌面客户端离线时不缓存、不排队评论，请联网后重试。
    </div>
    <template v-else>
      <div class="discussion-filters" role="tablist" aria-label="讨论筛选">
        <button type="button" role="tab" :aria-selected="filter === 'open'" :class="{ active: filter === 'open' }" @click="filter = 'open'">未解决</button>
        <button type="button" role="tab" :aria-selected="filter === 'resolved'" :class="{ active: filter === 'resolved' }" @click="filter = 'resolved'">已解决</button>
        <button type="button" role="tab" :aria-selected="filter === 'all'" :class="{ active: filter === 'all' }" @click="filter = 'all'">全部</button>
      </div>

      <div v-if="compact && visible.length" class="discussion-stepper" role="region" aria-label="定位切换">
        <button
          type="button"
          class="discussion-stepper-btn"
          aria-label="上一条讨论"
          :disabled="visible.length <= 1"
          @click="stepThread(-1)"
        >
          ‹
        </button>
        <span class="discussion-stepper-count">{{ activeThreadIndex + 1 }} / {{ visible.length }}</span>
        <button
          type="button"
          class="discussion-stepper-btn"
          aria-label="下一条讨论"
          :disabled="visible.length <= 1"
          @click="stepThread(1)"
        >
          ›
        </button>
      </div>

      <div v-if="interactiveHtmlMode" class="discussion-interactive-banner" role="status">
        <span>当前为交互预览</span>
        <button type="button" class="text-button" @click="emit('requestAnnotatedView', activeThreadId ?? undefined)">
          切回批注视图
        </button>
      </div>

      <div v-if="readonly && viewedRevisionNumber" class="discussion-historical-banner" role="status">
        <span>正在只读查看创建于 <strong>v{{ viewedRevisionNumber }}</strong> 的讨论（可切换“全部”查看已解决）。</span>
        <button type="button" class="text-button" @click="emit('jumpToCurrent')">跳回当前版本</button>
      </div>

      <div v-if="error" class="status-banner error discussion-error" role="alert">{{ error }}</div>

      <div ref="listRef" class="discussion-list" role="list">
        <p v-if="!visible.length && !busy" class="discussion-empty">
          {{ readonly && viewedRevisionNumber ? `该历史版本（v${viewedRevisionNumber}）下暂无匹配的讨论。` : '暂无讨论。可在预览中选中文字添加批注，或直接发表整篇评论。' }}
        </p>
        <article v-for="thread in visible" :key="thread.id" :data-thread-id="thread.id" class="discussion-thread"
          :class="{ 'is-active': activeThreadId === thread.id, 'is-orphaned': thread.anchorState === 'orphaned' }"
          role="listitem" tabindex="0" :aria-current="activeThreadId === thread.id ? 'true' : undefined"
          @click="onThreadSelect(thread.id)"
          @keydown.enter="onThreadKeydown($event, thread.id)"
          @keydown.space="onThreadKeydown($event, thread.id)">
          <div class="discussion-thread-head">
            <span class="discussion-state" :class="`state-${thread.anchorState}`">{{ anchorStateLabel(thread.anchorState) }}</span>
            <span v-if="viewedRevisionNumber && thread.sourceRevisionId === viewedRevisionId" class="discussion-rev-tag">创建于 v{{ viewedRevisionNumber }}</span>
            <span v-if="thread.state === 'resolved'" class="discussion-resolved">已解决</span>
          </div>
          <p v-if="thread.quoteExcerpt" class="discussion-quote">“{{ thread.quoteExcerpt }}”</p>
          <p v-else class="discussion-quote muted">整篇讨论（无定位）</p>
          <ul class="discussion-comments">
            <li v-for="comment in commentsFor(thread)" :key="comment.id" :class="{ 'is-deleted': comment.deleted }">
              <div class="discussion-comment-meta">
                <span>{{ comment.authorDisplayName || '已移除' }}</span>
                <time :datetime="comment.createdAt">{{ new Date(comment.createdAt).toLocaleString('zh-CN') }}</time>
                <span v-if="comment.editedAt">已编辑</span>
              </div>
              <p class="discussion-body">{{ comment.body }}</p>
              <div v-if="!readonly && !comment.deleted && (comment.isOwn || canModerate)" class="discussion-comment-actions">
                <button v-if="comment.isOwn" type="button" class="text-button" @click.stop="beginEdit(thread.id, comment.id, comment.version, comment.body)">编辑</button>
                <button type="button" class="text-button danger-text" @click.stop="removeComment(thread.id, comment.id, comment.version, comment.isOwn)">删除</button>
              </div>
            </li>
          </ul>
          <div v-if="!readonly && replyTarget === thread.id" class="discussion-reply">
            <textarea v-model="replyText" rows="2" maxlength="2000" aria-label="回复内容" placeholder="写下回复…" />
            <div class="discussion-actions">
              <button type="button" class="primary-button" :disabled="busy || !replyText.trim()" @click.stop="submitReply(thread.id)">发送回复</button>
              <button type="button" class="text-button" @click.stop="replyTarget = null; replyText = ''">取消</button>
            </div>
          </div>
          <div v-else-if="!readonly" class="discussion-actions">
            <button type="button" class="text-button" @click.stop="replyTarget = thread.id; replyText = ''; editTarget = null; composer = ''">回复</button>
            <button v-if="thread.state === 'open'" type="button" class="text-button" :disabled="busy" @click.stop="changeState(thread, 'resolve')">标记已解决</button>
            <button v-else-if="thread.state === 'resolved'" type="button" class="text-button" :disabled="busy" @click.stop="changeState(thread, 'reopen')">重新打开</button>
            <button v-if="thread.anchorState === 'orphaned' || thread.anchorState === 'moved'" type="button" class="text-button" @click.stop="startReanchor(thread.id)">重新定位</button>
            <span class="discussion-comment-count">{{ thread.commentCount }} 条</span>
          </div>
          <div v-else class="discussion-actions">
            <button type="button" class="text-button" @click.stop="emit('jumpToCurrent', thread.id)">跳回当前版本定位 →</button>
            <span class="discussion-comment-count">{{ thread.commentCount }} 条</span>
          </div>
        </article>
      </div>

      <p v-if="readonly" class="discussion-offline" role="status">
        当前正在查看历史版本快照，讨论与批注处于只读模式。
      </p>
      <div v-else class="discussion-composer">
        <p v-if="pendingSelection" class="discussion-selection">
          将批注到：“{{ pendingSelection.quote.slice(0, 80) }}”
          <button type="button" class="text-button" @click="emit('clearSelection')">取消选区</button>
        </p>
        <p v-if="reanchorTarget" class="discussion-selection">请在预览中选中新的位置，或先取消操作。</p>
        <textarea v-model="composer" rows="3" maxlength="2000" :aria-label="editTarget ? '编辑评论' : '新建讨论'" :placeholder="editTarget ? '编辑这条评论…' : '写下评论或批注…'" />
        <div class="discussion-actions">
          <button v-if="editTarget" type="button" class="primary-button" :disabled="!canSubmit" @click="submitEdit">保存修改</button>
          <button v-else-if="pendingSelection" type="button" class="primary-button" :disabled="!canSubmit" @click="submitComposer">添加批注</button>
          <button v-else type="button" class="primary-button" :disabled="!canSubmit" @click="submitComposer">添加评论</button>
          <button v-if="editTarget" type="button" class="text-button" @click="editTarget = null; composer = ''">取消编辑</button>
          <button v-if="reanchorTarget" type="button" class="text-button" @click="reanchorTarget = null; error = ''">取消重新定位</button>
        </div>
      </div>
    </template>
  </PanelFrame>
</template>

<style scoped>
.discussion-panel { display: flex; flex-direction: column; min-height: 0; background: var(--surface, #fff); border-left: 1px solid var(--line, #dbe4e1); }
.discussion-panel.is-compact { border-left: 0; }
.discussion-header { display: flex; align-items: center; justify-content: space-between; gap: 8px; padding: 10px 12px; border-bottom: 1px solid var(--line, #dbe4e1); }
.discussion-counts { display: block; font-size: 11px; color: #5b716b; margin-top: 2px; }
.discussion-filters { display: flex; gap: 4px; padding: 8px 12px 0; }
.discussion-panel.is-compact .discussion-filters { padding: 0 0 8px; }
.discussion-filters button { flex: 1; min-height: var(--ctrl-h, 28px); border: 1px solid var(--line, #dbe4e1); background: transparent; border-radius: 6px; font-size: 13px; cursor: pointer; }
.discussion-filters button.active { background: var(--accent-soft, #eaf4f1); border-color: var(--accent, #0b6b5f); color: #0b3d36; }
.discussion-stepper { display: flex; align-items: center; justify-content: space-between; gap: 8px; padding: 0 0 8px; border-bottom: 1px solid var(--line, #dbe4e1); }
.discussion-stepper-btn { min-width: var(--ctrl-btn-icon, 44px); min-height: var(--ctrl-btn-icon, 44px); border: 1px solid var(--line, #dbe4e1); border-radius: 8px; background: #f8faf9; color: var(--ink-2, #353b44); font-size: 18px; line-height: 1; }
.discussion-stepper-btn:disabled { opacity: .4; }
.discussion-stepper-count { font-size: 13px; font-weight: 650; color: var(--muted, #5b716b); }
.discussion-list { flex: 1; overflow: auto; padding: 10px 12px; }
.discussion-panel.is-compact .discussion-list { padding: 10px 0; }
.discussion-empty, .discussion-offline { font-size: 12px; color: #5b716b; line-height: 1.6; padding: 12px; }
.discussion-thread { border: 1px solid var(--line, #dbe4e1); border-radius: 8px; padding: 10px; margin-bottom: 10px; cursor: pointer; }
.discussion-thread:focus-visible { outline: 2px solid var(--control-focus, #0b6b5f); outline-offset: 2px; }
.discussion-thread.is-active { border-color: var(--accent, #0b6b5f); box-shadow: 0 0 0 2px var(--accent-soft, #eaf4f1); }
.discussion-thread.is-orphaned { border-left: 3px solid #c98a2b; }
.discussion-thread-head { display: flex; gap: 8px; align-items: center; font-size: 11px; }
.discussion-state { padding: 1px 6px; border-radius: 4px; background: #eef2f1; color: #3c5a52; }
.discussion-state.state-orphaned { background: #fff2d8; color: #8a5a00; }
.discussion-state.state-moved { background: #e8f0fb; color: #2a5b96; }
.discussion-resolved { color: #5b716b; }
.discussion-quote { font-size: 12px; color: #304b43; margin: 8px 0; line-height: 1.5; word-break: break-word; }
.discussion-quote.muted { color: var(--muted); }
.discussion-comments { list-style: none; padding: 0; margin: 0 0 8px; }
.discussion-comments li { border-top: 1px dashed var(--line, #dbe4e1); padding: 8px 0 4px; }
.discussion-comments li.is-deleted { color: var(--muted); font-style: italic; }
.discussion-comment-meta { display: flex; gap: 8px; align-items: center; font-size: 11px; color: #5b716b; }
.discussion-body { font-size: 13px; line-height: 1.6; white-space: pre-wrap; word-break: break-word; margin: 4px 0; }
.discussion-comment-actions, .discussion-actions { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.discussion-comment-count { margin-left: auto; font-size: 11px; color: var(--muted); }
.discussion-composer { border-top: 1px solid var(--line, #dbe4e1); padding: 10px 12px; }
.discussion-panel.is-compact .discussion-composer { padding: 10px 0 0; }
.discussion-composer textarea, .discussion-reply textarea { width: 100%; box-sizing: border-box; resize: vertical; border: 1px solid var(--control-edge); border-radius: 6px; padding: 8px; font: inherit; font-size: var(--ctrl-font, 13px); }
.discussion-reply { margin-top: 8px; }
.discussion-selection { font-size: 12px; color: #304b43; background: #fff8e6; border: 1px solid #e6c86a; border-radius: 6px; padding: 6px 8px; margin: 0 0 8px; }
.discussion-error { margin: 8px 12px 0; }
.discussion-historical-banner { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 6px; margin: 8px 12px 0; padding: 8px 10px; border-radius: 6px; background: #fff8e6; border: 1px solid #e6c86a; font-size: 12px; color: #5c4600; line-height: 1.5; }
.discussion-interactive-banner { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 6px; margin: 8px 12px 0; padding: 8px 10px; border-radius: 6px; background: #eff6ff; border: 1px solid #bfdbfe; font-size: 12px; color: #1e40af; line-height: 1.5; }
.discussion-rev-tag { padding: 1px 6px; border-radius: 4px; background: #eaf4f1; color: #0b6b5f; font-weight: 600; }
.discussion-panel.is-compact .discussion-historical-banner button,
.discussion-panel.is-compact .discussion-interactive-banner button,
.discussion-panel.is-compact .discussion-actions button,
.discussion-panel.is-compact .discussion-comment-actions button,
.discussion-panel.is-compact .discussion-selection button { min-height: 44px; padding: 6px 10px; }
.discussion-panel.is-compact .discussion-body { font-size: 14px; }
.discussion-panel.is-compact .discussion-quote { font-size: 13px; }
.discussion-close-btn {
  display: grid;
  place-items: center;
  width: 28px;
  height: 28px;
  padding: 0;
  border: 1px solid transparent;
  border-radius: 6px;
  background: transparent;
  color: #536a61;
  cursor: pointer;
}
.discussion-close-btn:hover { background: #eaf3ee; color: var(--accent, #0b6b5f); }
.discussion-close-btn svg { width: 15px; height: 15px; stroke: currentColor; stroke-width: 1.85; stroke-linecap: round; stroke-linejoin: round; }
.discussion-panel.is-compact .discussion-close-btn { width: 40px; height: 40px; }
.danger-text { color: #a33; }
</style>
