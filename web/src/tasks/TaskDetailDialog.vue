<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { ElDialog } from 'element-plus'
import { api, ApiError, raw } from '../api'
import { openExternal } from '../desktop/bridge'
import { layoutState } from '../mobile/layout'
import { isDesktopShell } from '../platform'
import { documentReferencePath } from '../taskRoutes'
import AttachmentPreviewModal from '../shared/AttachmentPreviewModal.vue'
import { fromTaskAttachment, type PreviewAttachmentItem } from '../shared/attachmentPreview'
import TaskAttachmentsSection from './TaskAttachmentsSection.vue'
import TaskNewTabLink from './TaskNewTabLink.vue'
import TaskRichPreview from './TaskRichPreview.vue'
import { downloadTaskAttachment } from './taskAttachments'
import {
  channelName,
  detailPath,
  formatDateTime,
  formatPoints,
  gitReferenceExternalUrl,
  readTask,
  referenceName,
  search,
  shareableTaskUrl,
  statusColorClass,
  statusLabel,
  statusNames,
  taskError,
  timestamp,
  type AttachmentView,
  type Detail,
  type Mode,
  type ReferenceView,
  type Status,
  type TaskEvent,
  type TaskKey,
} from './tasksApi'

const props = withDefaults(
  defineProps<{
    taskKey: TaskKey
    revision: number
    meId: string
    verification?: number
    visible?: boolean
  }>(),
  { visible: true },
)

const emit = defineEmits<{
  close: []
  action: [mode: Mode, row: Detail]
  'open-release': [projectId: string, releaseId: string, resultId?: string]
  'open-requirement': [projectId: string, requirementId: string]
  verified: [Detail]
  denied: []
}>()

const compact = computed(() => layoutState.level === 'compact')
const row = ref<Detail | null>(null)
const events = ref<TaskEvent[]>([])
const older = ref<number | null>(null)
const loading = ref(false)
const historyBusy = ref(false)
const verifyingEpoch = ref<number>()
const error = ref('')
const historyError = ref('')
const historyVerificationFailed = ref(false)
const copyNotice = ref('')
const manualLink = ref('')
const downloadError = ref('')
const refsExpanded = ref(true)
const previewVisible = ref(false)
const previewKey = ref('')
const previewItems = ref<PreviewAttachmentItem[]>([])
const previewAllItems = ref<PreviewAttachmentItem[]>([])
const previewTitle = ref('')

let epoch = 0
let deniedKey = ''

type HistoryPage = { items: TaskEvent[]; nextBeforeVersion: number | null }
type VerifiedResponse<T> = { tag: string | null; value: T }
let verifiedDetail: VerifiedResponse<Detail> | undefined
let verifiedHistory = new Map<string, VerifiedResponse<HistoryPage>>()

const kinds: Record<string, string> = {
  created: '创建任务',
  edited: '编辑任务',
  progress: '追加进展',
  transitioned: '更新状态',
  workflow_migrated: '工作流迁移',
  references_changed: '维护关联',
  attachments_changed: '更新附件',
  requirement_linked: '归属需求',
  requirement_unlinked: '解绑需求',
}

const fieldNames: Record<string, string> = {
  title: '标题',
  description: '说明',
  descriptionFormat: '说明格式',
  assigneeId: '负责人',
  plannedStartDate: '计划开始日',
  dueDate: '截止日期',
  estimatedPoints: '预估点数',
  spentPoints: '累计消耗点数',
  requirementId: '所属需求',
  status: '状态',
  tags: '标签',
}

function person(id: string, displayName?: string) {
  if (displayName === '已删除用户') return displayName
  return id === props.meId ? '本人' : displayName || (id === row.value?.assigneeId ? row.value.assigneeDisplayName : '未知用户')
}

function valueText(key: string, value: unknown, people?: Record<string, string>) {
  if (Array.isArray(value)) {
    return value.length ? value.map(item => '#' + String(item)).join('、') : '空'
  }
  if (value == null || value === '') return '空'
  if (key === 'estimatedPoints' || key === 'spentPoints') {
    const num = Number(value)
    return Number.isFinite(num) ? `${formatPoints(num)} 点` : String(value)
  }
  const text = String(value)
  if (key === 'assigneeId') return person(text, people?.[text])
  if (key === 'status') return statusNames[text as Status] || text
  if (key === 'descriptionFormat') return text === 'html' ? 'HTML' : 'Markdown'
  return text
}

const workloadProgress = computed(() => {
  const est = row.value?.estimatedPoints
  const spent = row.value?.spentPoints ?? 0
  if (est == null) return null
  if (est === 0) return { percent: spent > 0 ? 100 : 0, overrun: spent > 0, overrunBy: spent }
  const ratio = (spent / est) * 100
  return {
    percent: Math.min(100, Math.max(0, ratio)),
    overrun: spent > est,
    overrunBy: Math.round((spent - est) * 10) / 10,
  }
})

function refKindLabel(kind: ReferenceView['kind']): string {
  if (kind === 'document') return '知识库文档'
  if (kind === 'release') return '软件发布'
  return 'Git 代码'
}

function denied(e: unknown) {
  if (!(e instanceof ApiError) || ![401, 403, 404].includes(e.status)) return false
  epoch++
  row.value = null
  events.value = []
  older.value = null
  verifiedDetail = undefined
  verifiedHistory.clear()
  loading.value = false
  historyBusy.value = false
  verifyingEpoch.value = undefined
  historyVerificationFailed.value = false
  historyError.value = ''
  const key = props.meId + '/' + props.taskKey.projectId + '/' + props.taskKey.taskId
  if (deniedKey !== key) {
    deniedKey = key
    emit('denied')
  }
  return true
}

async function loadEvents(seq: number, more = false) {
  if (verifyingEpoch.value === seq || historyBusy.value) return
  historyVerificationFailed.value = false
  historyBusy.value = true
  historyError.value = ''
  try {
    const page = await api<HistoryPage>(
      detailPath(props.taskKey) + '/events' + search({ beforeVersion: more ? older.value : null }),
    )
    if (seq !== epoch) return
    events.value = more ? [...events.value, ...page.items] : page.items
    older.value = page.nextBeforeVersion
  } catch (e) {
    if (seq !== epoch) return
    if (denied(e)) error.value = taskError(e)
    else historyError.value = taskError(e)
  } finally {
    if (seq === epoch) historyBusy.value = false
  }
}

watch(
  () => [props.taskKey.projectId, props.taskKey.taskId, props.revision, props.meId] as const,
  async () => {
    const seq = ++epoch
    verifiedDetail = undefined
    verifiedHistory.clear()
    verifyingEpoch.value = undefined
    historyBusy.value = false
    row.value = null
    events.value = []
    older.value = null
    error.value = ''
    historyError.value = ''
    copyNotice.value = ''
    manualLink.value = ''
    downloadError.value = ''
    loading.value = true
    try {
      const nextDetail = await readTask(props.taskKey)
      if (seq !== epoch) return
      row.value = nextDetail
      deniedKey = ''
      emit('verified', nextDetail)
      await loadEvents(seq)
    } catch (e) {
      if (seq === epoch) {
        error.value = taskError(e)
        denied(e)
      }
    } finally {
      if (seq === epoch) loading.value = false
    }
  },
  { immediate: true },
)

function maskHistory(current: Detail, hideUnverified: boolean) {
  const checked = new Map(current.references.map(reference => [reference.referenceId, reference]))
  const mask = (reference: ReferenceView): ReferenceView => {
    const updated = checked.get(reference.referenceId)
    if (updated) return updated
    if (hideUnverified && reference.accessible && reference.kind !== 'git') {
      return { referenceId: reference.referenceId, kind: reference.kind, accessible: false, label: '暂无法核对关联资料' }
    }
    return reference
  }
  events.value = events.value.map(event => ({
    ...event,
    changes: {
      ...event.changes,
      addedReferences: event.changes.addedReferences.map(mask),
      removedReferences: event.changes.removedReferences.map(mask),
    },
  }))
}

async function revalidate<T>(path: string, previous?: VerifiedResponse<T>): Promise<VerifiedResponse<T>> {
  if (isDesktopShell()) return { tag: null, value: await api<T>(path) }
  const response = await raw(path, previous?.tag ? { headers: { 'If-None-Match': previous.tag } } : undefined)
  if (response.status === 304 && previous?.tag) return previous
  if (!response.ok) throw await ApiError.from(response)
  return { tag: response.headers.get('ETag'), value: await response.json() as T }
}

async function verifyExisting() {
  if (verifyingEpoch.value === epoch || loading.value || historyBusy.value || !row.value) return
  const seq = epoch
  const count = events.value.length
  const key = props.taskKey
  const path = detailPath(key)
  verifyingEpoch.value = seq
  let current: Detail | undefined
  try {
    const verification = await revalidate<Detail>(path, verifiedDetail)
    if (seq !== epoch) return
    verifiedDetail = verification
    current = verification.value
    row.value = current
    emit('verified', current)
    maskHistory(current, false)
    const refreshed: TaskEvent[] = []
    const nextHistory = new Map<string, VerifiedResponse<HistoryPage>>()
    let before: number | null = null
    do {
      const limit = Math.min(100, Math.max(30, count - refreshed.length))
      const historyPath: string = path + '/events' + search({ beforeVersion: before, limit })
      const response: VerifiedResponse<HistoryPage> = await revalidate(historyPath, verifiedHistory.get(historyPath))
      if (seq !== epoch) return
      if (response.tag) nextHistory.set(historyPath, response)
      refreshed.push(...response.value.items)
      before = response.value.nextBeforeVersion
    } while (before !== null && refreshed.length < count)
    verifiedHistory = nextHistory
    events.value = refreshed
    older.value = before
    historyVerificationFailed.value = false
    historyError.value = ''
  } catch (cause) {
    if (seq !== epoch) return
    if (denied(cause)) error.value = taskError(cause)
    else if (current) {
      maskHistory(current, true)
      historyVerificationFailed.value = true
      historyError.value = taskError(cause)
    }
  } finally {
    if (verifyingEpoch.value === seq) verifyingEpoch.value = undefined
  }
}

watch(() => props.verification, verifyExisting)

async function copyLink() {
  if (!row.value) return
  const seq = epoch
  const current = row.value
  try {
    const link = await shareableTaskUrl(current.webUrl)
    if (seq !== epoch) return
    try {
      await navigator.clipboard.writeText(link)
      if (seq === epoch) copyNotice.value = '任务链接已复制。'
    } catch {
      if (seq === epoch) {
        manualLink.value = link
        copyNotice.value = '请选择并复制任务链接。'
      }
    }
  } catch (e) {
    if (seq === epoch) copyNotice.value = taskError(e)
  }
}

function external(r: ReferenceView) {
  return gitReferenceExternalUrl(r)
}

async function handleDownloadAttachment(att: AttachmentView) {
  downloadError.value = ''
  try {
    await downloadTaskAttachment(att)
  } catch (e) {
    downloadError.value = e instanceof Error && !(e instanceof ApiError) ? e.message : taskError(e)
  }
}

function taskAttachmentGroup(): PreviewAttachmentItem[] {
  return (row.value?.attachments ?? []).map(att => fromTaskAttachment(att, '任务附件'))
}

const allTaskAttachments = computed<PreviewAttachmentItem[]>(() => {
  const items: PreviewAttachmentItem[] = []
  const seen = new Set<string>()
  for (const att of row.value?.attachments ?? []) {
    if (seen.has(att.attachmentId)) continue
    seen.add(att.attachmentId)
    items.push(fromTaskAttachment(att, '任务附件'))
  }
  for (const event of events.value) {
    for (const att of event.eventAttachments ?? []) {
      if (seen.has(att.attachmentId)) continue
      seen.add(att.attachmentId)
      items.push(fromTaskAttachment(att, `动态 v${event.version}`))
    }
  }
  return items
})

function eventAttachmentGroup(event: TaskEvent): PreviewAttachmentItem[] {
  return (event.eventAttachments ?? []).map(att => fromTaskAttachment(att, `动态 v${event.version}`))
}

function openPreview(items: PreviewAttachmentItem[], key: string) {
  previewItems.value = items
  previewAllItems.value = allTaskAttachments.value
  previewKey.value = key
  previewTitle.value = row.value?.title ?? ''
  previewVisible.value = true
}

function openTaskAttachment(att: AttachmentView) {
  openPreview(taskAttachmentGroup(), att.attachmentId)
}

function openEventAttachment(event: TaskEvent, att: AttachmentView) {
  openPreview(eventAttachmentGroup(event), att.attachmentId)
}

function attachmentGroupFor(attachmentId: string): PreviewAttachmentItem[] | null {
  if (row.value?.attachments?.some(att => att.attachmentId === attachmentId)) {
    return taskAttachmentGroup()
  }
  for (const event of events.value) {
    if (event.eventAttachments?.some(att => att.attachmentId === attachmentId)) {
      return eventAttachmentGroup(event)
    }
  }
  return null
}

function openChangeAttachment(attachmentId: string) {
  const items = attachmentGroupFor(attachmentId)
  if (items) openPreview(items, attachmentId)
}
</script>

<template>
  <ElDialog
    :model-value="props.visible"
    title="任务详情"
    width="min(94vw, 720px)"
    append-to-body
    :fullscreen="compact"
    :align-center="!compact"
    :class="compact ? 'mobile-fullscreen-dialog' : 'app-scroll-dialog task-detail-dialog'"
    :before-close="() => emit('close')"
  >
    <p v-if="error" class="detail-alert" role="alert">{{ error }}</p>
    <p v-else-if="loading && !row" class="detail-loading" role="status">正在读取任务…</p>

    <article v-if="row" class="detail" :class="{ 'is-compact': compact }">
      <header class="detail-head">
        <div class="badge-row">
          <span class="project-pill">{{ row.projectName }}</span>
          <span
            class="status-pill"
            :class="['status-' + row.status, statusColorClass(row.status, row.statusColor, row.statusCategory)]"
          >
            <span class="status-dot" aria-hidden="true" />
            {{ statusLabel(row.status, row.statusName) }}
          </span>
          <span v-if="row.isOverdue" class="warn-pill warn-red">已逾期</span>
          <span v-if="row.needsReassignment" class="warn-pill warn-amber">需改派</span>
          <span v-for="tag in row.tags || []" :key="tag" class="tag-pill"># {{ tag }}</span>
        </div>

        <h2>{{ row.title }}</h2>
      </header>

      <div class="actions">
        <template v-if="row.canWrite">
          <button
            v-if="row.allowedTransitions == null || row.allowedTransitions.length > 0"
            type="button"
            class="primary-button action-btn"
            @click="emit('action', 'transition', row)"
          >
            {{ row.closedAt ? '重新打开' : '更新状态' }}
          </button>
          <template v-if="!row.closedAt">
            <button type="button" class="secondary-button action-btn" @click="emit('action', 'progress', row)">
              追加进展
            </button>
            <button type="button" class="secondary-button action-btn" @click="emit('action', 'edit', row)">
              编辑任务
            </button>
          </template>
          <button type="button" class="secondary-button action-btn" @click="emit('action', 'references', row)">
            维护关联
          </button>
        </template>
        <button type="button" class="text-button action-btn" @click="copyLink">复制链接</button>
      </div>

      <p v-if="copyNotice" class="copy-notice" role="status">{{ copyNotice }}</p>
      <input
        v-if="manualLink"
        :value="manualLink"
        readonly
        aria-label="任务链接"
        @focus="($event.target as HTMLInputElement).select()"
      />

      <section class="meta-card" aria-label="任务属性">
        <div class="meta-grid">
          <div class="meta-item">
            <span class="meta-label">负责人</span>
            <strong class="meta-value">{{ row.assigneeDisplayName }}</strong>
          </div>
          <div class="meta-item">
            <span class="meta-label">计划开始日</span>
            <strong class="meta-value tabular">{{ row.plannedStartDate || '—' }}</strong>
          </div>
          <div class="meta-item">
            <span class="meta-label">截止日期</span>
            <strong class="meta-value tabular" :class="{ overdue: row.isOverdue }">
              {{ row.dueDate || '—' }}<template v-if="row.isOverdue">（已逾期）</template>
            </strong>
          </div>
          <div class="meta-item">
            <span class="meta-label">创建信息</span>
            <strong class="meta-value tabular">
              {{ formatDateTime(row.createdAt) }} · {{ person(row.createdBy, row.createdByDisplayName) }}
            </strong>
          </div>
          <div v-if="row.requirementId" class="meta-item meta-item-full">
            <span class="meta-label">所属需求</span>
            <button
              type="button"
              class="meta-req-link"
              @click="emit('open-requirement', row.projectId, row.requirementId)"
            >
              {{ row.requirementTitle || row.requirementId }}
            </button>
          </div>
        </div>

        <div class="workload-bar-row" aria-label="任务工作量">
          <div class="workload-numbers">
            <span class="meta-label">工作量（Story Points）</span>
            <strong class="workload-val tabular">
              已消耗 {{ formatPoints(row.spentPoints ?? 0) }} 点
              <template v-if="row.estimatedPoints != null">
                / 预估 {{ formatPoints(row.estimatedPoints) }} 点
                <span v-if="workloadProgress?.overrun" class="warn-pill warn-red">
                  超出 {{ formatPoints(workloadProgress.overrunBy) }} 点
                </span>
                <span v-else class="workload-rem">
                  （剩余 {{ formatPoints(row.remainingPoints ?? 0) }} 点）
                </span>
              </template>
              <template v-else>
                <span class="workload-rem">（未预估）</span>
              </template>
            </strong>
          </div>
          <div v-if="workloadProgress" class="workload-track" aria-hidden="true">
            <span
              class="workload-fill"
              :class="{ overrun: workloadProgress.overrun }"
              :style="{ width: workloadProgress.percent + '%' }"
            />
          </div>
        </div>

        <div v-if="row.closedAt || row.latestProgress" class="meta-extra">
          <p v-if="row.closedAt" class="meta-extra-line">
            <span class="meta-label">结项信息</span>
            <span>
              {{ timestamp(row.closedAt) }} · {{ row.closedBy && person(row.closedBy, row.closedByDisplayName) }} ·
              {{ row.closedChannel && channelName(row.closedChannel) }}
            </span>
          </p>
          <p v-if="row.latestProgress" class="meta-extra-line">
            <span class="meta-label">最近进展</span>
            <span>{{ row.latestProgress }}</span>
          </p>
        </div>
      </section>

      <section v-if="row.cancelReason" class="detail-card cancel-card">
        <h3>取消原因</h3>
        <TaskRichPreview
          :content="row.cancelReason"
          :format="row.cancelReasonFormat ?? 'markdown'"
        />
      </section>

      <section class="detail-card">
        <h3>任务说明</h3>
        <TaskRichPreview
          :content="row.description"
          :format="row.descriptionFormat ?? 'markdown'"
          empty-text="暂无任务说明"
        />
      </section>

      <p v-if="downloadError" class="detail-alert" role="alert">{{ downloadError }}</p>

      <TaskAttachmentsSection
        v-if="row.attachments?.length"
        title="任务附件"
        :project-id="row.projectId"
        :existing="row.attachments"
        :editable="false"
        :default-expanded="true"
        @download="handleDownloadAttachment"
        @preview="openTaskAttachment"
      />

      <section class="collapsible-card">
        <header class="collapsible-head">
          <button
            type="button"
            class="collapse-toggle"
            :aria-expanded="refsExpanded"
            @click="refsExpanded = !refsExpanded"
          >
            <span class="chevron" :class="{ expanded: refsExpanded }" aria-hidden="true">
              <svg viewBox="0 0 12 12" fill="none">
                <path
                  d="M4.25 2.75L7.75 6L4.25 9.25"
                  stroke="currentColor"
                  stroke-width="1.5"
                  stroke-linecap="round"
                  stroke-linejoin="round"
                />
              </svg>
            </span>
            <span>关联资料</span>
            <span class="count-badge">{{ row.references.length }}</span>
          </button>
        </header>

        <div v-if="refsExpanded" class="collapsible-body">
          <ul v-if="row.references.length" class="ref-list">
            <li v-for="r in row.references" :key="r.referenceId" class="ref-row">
              <span class="ref-kind-pill">{{ refKindLabel(r.kind) }}</span>
              <span v-if="!r.accessible" class="ref-restricted">{{ referenceName(r) }}</span>
              <TaskNewTabLink
                v-else-if="r.kind === 'document' && documentReferencePath(r.workspaceId, r.nodeId)"
                class="ref-link"
                :path="documentReferencePath(r.workspaceId, r.nodeId)"
              >
                {{ referenceName(r) }}
              </TaskNewTabLink>
              <a
                v-else-if="r.kind === 'git' && external(r)"
                class="ref-link"
                :href="external(r)"
                target="_blank"
                rel="noopener noreferrer"
                @click="e => { if (isDesktopShell()) { e.preventDefault(); void openExternal(external(r)!) } }"
              >
                {{ referenceName(r) }}
              </a>
              <button
                v-else-if="r.kind === 'release' && r.projectId && r.releaseId"
                type="button"
                class="ref-link-btn"
                @click="emit('open-release', r.projectId, r.releaseId, r.resultId)"
              >
                {{ referenceName(r) }}
              </button>
              <span v-else>{{ referenceName(r) }}</span>
            </li>
          </ul>
          <p v-else class="empty-note">暂无关联资料</p>
        </div>
      </section>

      <section class="timeline-section">
        <h3>变更动态</h3>
        <ol v-if="events.length" class="history">
          <li v-for="e in events" :key="e.version" class="history-item">
            <div class="history-head">
              <div class="history-title-group">
                <strong>{{ person(e.actorId, e.actorDisplayName) }} · {{ kinds[e.kind] || e.kind }}</strong>
                <span
                  v-if="e.pointsDelta != null"
                  class="points-delta-pill tabular"
                  :class="e.pointsDelta > 0 ? 'delta-spend' : 'delta-reversal'"
                >
                  {{ e.pointsDelta > 0 ? '+' + formatPoints(e.pointsDelta) + ' 点' : formatPoints(e.pointsDelta) + ' 点（冲正）' }}
                </span>
              </div>
              <small class="tabular">
                v{{ e.version }} · {{ timestamp(e.at) }} · {{ channelName(e.channel) }}
              </small>
            </div>

            <div v-if="e.note" class="history-note">
              <TaskRichPreview :content="e.note" :format="e.noteFormat ?? 'markdown'" />
            </div>

            <ul
              v-if="
                Object.keys(e.changes.fields || {}).length
                  || e.changes.addedReferences.length
                  || e.changes.removedReferences.length
                  || (e.changes.addedAttachments?.length ?? 0)
                  || (e.changes.removedAttachments?.length ?? 0)
              "
              class="history-changes"
            >
              <li v-for="(change, field) in e.changes.fields" :key="field">
                {{ fieldNames[field] || field }}：{{ valueText(field, change.from, e.people) }} →
                {{ valueText(field, change.to, e.people) }}
              </li>
              <li v-for="r in e.changes.addedReferences" :key="'add-' + r.referenceId">
                添加关联：{{ referenceName(r) }}
              </li>
              <li v-for="r in e.changes.removedReferences" :key="'rm-' + r.referenceId">
                解除关联：{{ referenceName(r) }}
              </li>
              <li v-for="a in e.changes.addedAttachments || []" :key="'att-add-' + a.attachmentId">
                添加附件：
                <button
                  v-if="attachmentGroupFor(a.attachmentId)"
                  type="button"
                  class="history-attachment-btn"
                  @click="openChangeAttachment(a.attachmentId)"
                >{{ a.fileName }}</button>
                <span v-else>{{ a.fileName }}</span>
              </li>
              <li v-for="a in e.changes.removedAttachments || []" :key="'att-rm-' + a.attachmentId">
                移除附件：{{ a.fileName }}
              </li>
            </ul>

            <div v-if="e.eventAttachments?.length" class="history-attachments">
              <TaskAttachmentsSection
                title="附件"
                :project-id="row.projectId"
                :existing="e.eventAttachments"
                :editable="false"
                :default-expanded="true"
                @download="handleDownloadAttachment"
                @preview="openEventAttachment(e, $event)"
              />
            </div>
          </li>
        </ol>

        <p v-if="historyError" class="detail-alert" role="alert">{{ historyError }}</p>
        <p v-if="historyBusy" class="detail-loading" role="status">正在读取动态…</p>
        <button
          v-else-if="older || historyError"
          type="button"
          :disabled="verifyingEpoch !== undefined"
          class="text-button"
          @click="historyVerificationFailed ? verifyExisting() : loadEvents(epoch, !!older)"
        >
          {{ historyError ? '重试读取动态' : '更早动态' }}
        </button>
      </section>
    </article>

    <AttachmentPreviewModal
      v-model:visible="previewVisible"
      v-model:active-key="previewKey"
      :items="previewItems"
      :all-items="previewAllItems"
      :context-title="previewTitle"
    />

  </ElDialog>
</template>

<style scoped>
.detail {
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  min-width: 0;
  gap: 14px;
  overflow-wrap: anywhere;
}

.detail:not(.is-compact) > .actions {
  position: sticky;
  top: -16px;
  z-index: 2;
  padding: 8px 0;
  background: var(--surface);
  border-bottom: 1px solid var(--line-soft);
}

.detail-head {
  display: grid;
  gap: 10px;
}

.badge-row {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
}

.project-pill {
  padding: 2px 8px;
  border-radius: 5px;
  background: #f3f4f6;
  color: var(--ink-2);
  font-size: 11.5px;
  font-weight: 550;
}

.status-pill {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 2px 9px;
  border-radius: 999px;
  font-size: 11.5px;
  font-weight: 600;
}

.status-dot {
  width: 6px;
  height: 6px;
  border-radius: 999px;
}

.status-todo { background: #f3f4f6; color: #4b5563; }
.status-todo .status-dot { background: #9ca3af; }
.status-in_progress { background: var(--accent-soft); color: var(--accent); }
.status-in_progress .status-dot { background: var(--accent); }
.status-done { background: #ecfdf3; color: #15803d; }
.status-done .status-dot { background: #16a34a; }
.status-canceled,
.status-color-gray { background: #f4f4f5; color: #52525b; }
.status-canceled .status-dot,
.status-color-gray .status-dot { background: #a1a1aa; }
.status-color-blue { background: var(--accent-soft); color: var(--accent); }
.status-color-blue .status-dot { background: var(--accent); }
.status-color-amber { background: #fef3c7; color: #b45309; }
.status-color-amber .status-dot { background: #d97706; }
.status-color-purple { background: #f3e8ff; color: #7e22ce; }
.status-color-purple .status-dot { background: #9333ea; }
.status-color-green { background: #ecfdf3; color: #15803d; }
.status-color-green .status-dot { background: #16a34a; }
.status-color-red { background: #fef2f2; color: var(--danger); }
.status-color-red .status-dot { background: var(--danger); }

.warn-pill {
  padding: 2px 7px;
  border-radius: 5px;
  font-size: 11px;
  font-weight: 600;
}

.warn-red { background: #fef2f2; color: var(--danger); }
.warn-amber { background: #fef3c7; color: #b45309; }

.tag-pill {
  padding: 2px 7px;
  border-radius: 5px;
  background: #eef4ff;
  color: #2f5fb3;
  font-size: 11px;
  font-weight: 550;
}

.detail h2 {
  margin: 0;
  font-size: 18px;
  font-weight: 700;
  line-height: 1.35;
  color: var(--ink);
}

.actions {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
}

.action-btn {
  min-height: var(--ctrl-h, 30px);
  padding: 0 12px;
  font-size: var(--ctrl-font, 12.5px);
}

.copy-notice {
  margin: 0;
  color: var(--accent);
  font-size: 12px;
}

.meta-card {
  padding: 12px 14px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--sidebar);
  display: grid;
  gap: 10px;
}

.meta-grid {
  display: grid;
  grid-template-columns: repeat(4, minmax(0, 1fr));
  gap: 10px 14px;
}

.meta-item {
  display: grid;
  gap: 3px;
  min-width: 0;
}

.meta-item-full {
  grid-column: 1 / -1;
}

.meta-label {
  color: var(--muted);
  font-size: 11.5px;
}

.meta-value {
  color: var(--ink);
  font-size: 13px;
  font-weight: 600;
  overflow-wrap: anywhere;
}

.meta-value.overdue {
  color: var(--danger);
}

.tabular {
  font-variant-numeric: tabular-nums;
}

.workload-bar-row {
  display: grid;
  gap: 6px;
  padding-top: 8px;
  border-top: 1px solid var(--line-soft);
}

.workload-numbers {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 6px 12px;
}

.workload-val {
  display: inline-flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
  color: var(--ink);
  font-size: 13px;
  font-weight: 600;
}

.workload-rem {
  color: var(--muted);
  font-weight: 500;
  font-size: 12px;
}

.workload-track {
  height: 6px;
  border-radius: 999px;
  background: #e5eaee;
  overflow: hidden;
}

.workload-fill {
  display: block;
  height: 100%;
  border-radius: 999px;
  background: var(--accent);
}

.workload-fill.overrun {
  background: var(--danger);
}

.history-title-group {
  display: inline-flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
}

.points-delta-pill {
  display: inline-flex;
  align-items: center;
  padding: 1px 7px;
  border-radius: 999px;
  font-size: 11px;
  font-weight: 650;
}

.points-delta-pill.delta-spend {
  background: #ecfdf3;
  color: #15803d;
}

.points-delta-pill.delta-reversal {
  background: #fef2f2;
  color: var(--danger);
}

.meta-extra {
  display: grid;
  gap: 6px;
  padding-top: 8px;
  border-top: 1px solid var(--line-soft);
}

.meta-extra-line {
  margin: 0;
  display: flex;
  align-items: baseline;
  gap: 10px;
  font-size: 12.5px;
  color: var(--ink-2);
}

.detail-card {
  padding: 12px 14px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--surface);
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  min-width: 0;
  gap: 8px;
}

.cancel-card {
  border-color: #f3d1ce;
  background: #fffafa;
}

.detail-card h3,
.timeline-section h3 {
  margin: 0;
  color: var(--ink);
  font-size: 13px;
  font-weight: 650;
}

.collapsible-card {
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--sidebar);
  overflow: hidden;
}

.collapsible-head {
  padding: 6px 10px;
}

.collapse-toggle {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-height: 28px;
  padding: 2px 4px;
  border: 0;
  background: transparent;
  color: var(--ink);
  font-size: 12.5px;
  font-weight: 650;
}

.chevron {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 14px;
  height: 14px;
  flex: none;
  color: var(--muted);
}

.chevron svg {
  display: block;
  width: 12px;
  height: 12px;
  transition: transform 0.14s ease;
}

.chevron.expanded svg {
  transform: rotate(90deg);
}

.count-badge {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-width: 18px;
  height: 18px;
  padding: 0 6px;
  border-radius: 999px;
  background: #e9ecef;
  color: var(--ink-2);
  font-size: 11px;
  font-weight: 650;
  font-variant-numeric: tabular-nums;
}

.collapsible-body {
  border-top: 1px solid var(--line);
  background: var(--surface);
}

.ref-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: grid;
}

.ref-row {
  display: flex;
  align-items: center;
  gap: 8px;
  padding: 8px 12px;
  border-bottom: 1px solid var(--line-soft);
  min-width: 0;
}

.ref-row:last-child {
  border-bottom: 0;
}

.ref-kind-pill {
  flex: none;
  padding: 1px 7px;
  border-radius: 5px;
  background: #f3f4f6;
  color: var(--ink-2);
  font-size: 11px;
  font-weight: 550;
}

.ref-restricted {
  color: var(--muted);
  font-size: 12.5px;
}

.ref-link,
.ref-link-btn {
  min-width: 0;
  border: 0;
  padding: 0;
  background: transparent;
  color: var(--accent);
  font-size: 12.5px;
  font-weight: 550;
  text-align: left;
  text-decoration: none;
  overflow-wrap: anywhere;
}

.ref-link:hover,
.ref-link-btn:hover {
  text-decoration: underline;
}

.empty-note {
  margin: 0;
  padding: 10px 12px;
  color: var(--muted);
  font-size: 12px;
}

.timeline-section {
  display: grid;
  gap: 10px;
}

.history {
  list-style: none;
  margin: 0;
  padding: 0;
  display: grid;
  gap: 10px;
}

.history-item {
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  min-width: 0;
  gap: 8px;
  padding: 4px 0 4px 12px;
  border-left: 2px solid var(--accent);
}

.history-head {
  display: flex;
  align-items: baseline;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 4px 12px;
}

.history-head strong {
  color: var(--ink);
  font-size: 12.5px;
  font-weight: 650;
}

.history-head small {
  color: var(--muted);
  font-size: 11.5px;
}

.history-note {
  font-size: 13px;
}

.history-changes {
  margin: 0;
  padding-left: 16px;
  color: var(--muted);
  font-size: 12px;
  display: grid;
  gap: 3px;
}

.history-attachments {
  margin-top: 8px;
}

.history-attachment-btn {
  padding: 0 2px;
  border: 0;
  background: transparent;
  color: var(--accent);
  font-size: inherit;
  text-decoration: underline;
  text-underline-offset: 2px;
}

.detail-alert {
  margin: 0;
  padding: 8px 12px;
  border-radius: 6px;
  background: #fbeceb;
  color: var(--danger);
  font-size: 12.5px;
}

.detail-loading {
  margin: 0;
  color: var(--muted);
  font-size: 12.5px;
}

.detail.is-compact .meta-grid {
  grid-template-columns: repeat(2, minmax(0, 1fr));
}

.detail.is-compact .action-btn,
.detail.is-compact .collapse-toggle,
.detail.is-compact .ref-link,
.detail.is-compact .ref-link-btn,
.detail.is-compact .meta-req-link,
.detail.is-compact .history-attachment-btn {
  min-height: var(--tap-min, 44px);
  display: inline-flex;
  align-items: center;
}

@media (max-width: 680px) {
  .meta-grid {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }
}
.meta-req-link {
  display: block;
  width: 100%;
  min-width: 0;
  border: 0;
  background: transparent;
  padding: 0;
  color: var(--accent, #0f766e);
  font-size: 13px;
  font-weight: 600;
  cursor: pointer;
  text-align: left;
  overflow-wrap: anywhere;
}
.meta-req-link:hover { text-decoration: underline; }
</style>
