<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { ElDialog } from 'element-plus'
import { api, ApiError } from '../api'
import { useContainerWidth } from '../composables/useContainerMetrics'
import { confirmAction } from '../dialog'
import { layoutState } from '../mobile/layout'
import { documentReferencePath } from '../taskRoutes'
import AttachmentPreviewModal from '../shared/AttachmentPreviewModal.vue'
import { fromTaskAttachment, type PreviewAttachmentItem } from '../shared/attachmentPreview'
import TaskAttachmentsSection from './TaskAttachmentsSection.vue'
import TaskNewTabLink from './TaskNewTabLink.vue'
import TaskRichPreview from './TaskRichPreview.vue'
import {
  attachRequirementTasks,
  deleteRequirement,
  detachRequirementTasks,
  readRequirement,
  requirementOwners,
  REQUIREMENT_PRIORITY_LABELS,
  REQUIREMENT_STATUS_LABELS,
  type RequirementDetail,
  type RequirementKey,
} from './requirementsApi'
import {
  formatPoints,
  formatWorkloadSummary,
  search,
  shareableTaskUrl,
  statusColorClass,
  statusLabel,
  taskError,
  taskPath,
  type AttachmentView,
  type Result,
  type Row,
} from './tasksApi'

const props = withDefaults(
  defineProps<{
    requirementKey: RequirementKey
    revision: number
    visible?: boolean
  }>(),
  {
    visible: true,
  },
)

const emit = defineEmits<{
  close: []
  edit: [detail: RequirementDetail]
  'create-child-task': [detail: RequirementDetail]
  'open-task': [projectId: string, taskId: string]
  changed: []
  denied: []
}>()

const compact = computed(() => layoutState.level === 'compact')
const detailRootRef = ref<HTMLElement | null>(null)
const { width: detailWidth, isNarrow: detailNarrow } = useContainerWidth(detailRootRef, { threshold: 680, hysteresis: 12 })
const useCardList = computed(() => compact.value || detailNarrow.value)
const singleColumnMeta = computed(() => (detailWidth.value > 0 ? detailWidth.value < 420 : compact.value))
const detail = ref<RequirementDetail | null>(null)
const loading = ref(false)
const busy = ref(false)
const error = ref('')
const copyNotice = ref('')
const manualLink = ref('')
const previewVisible = ref(false)
const previewKey = ref('')
const previewItems = ref<PreviewAttachmentItem[]>([])

// Inline attach existing ungrouped tasks picker
const attachOpen = ref(false)
const ungroupedLoading = ref(false)
const ungroupedTasks = ref<Row[]>([])
const selectedAttachIds = ref<string[]>([])

async function load() {
  loading.value = true
  error.value = ''
  try {
    detail.value = await readRequirement(props.requirementKey)
  } catch (cause) {
    error.value = taskError(cause)
    detail.value = null
    if (cause instanceof ApiError && [401, 403, 404].includes(cause.status)) emit('denied')
  } finally {
    loading.value = false
  }
}

watch(
  () => [props.requirementKey.projectId, props.requirementKey.requirementId, props.revision] as const,
  () => { void load() },
  { immediate: true },
)

async function openAttachPicker() {
  if (!detail.value) return
  attachOpen.value = true
  selectedAttachIds.value = []
  ungroupedLoading.value = true
  try {
    const res = await api<Result>(
      taskPath(detail.value.projectId) + search({ status: 'all', ungrouped: true, page: 1, pageSize: 100 }),
      { networkOnly: true },
    )
    ungroupedTasks.value = res.items ?? []
  } catch (cause) {
    error.value = taskError(cause)
    if (cause instanceof ApiError && [401, 403, 404].includes(cause.status)) emit('denied')
  } finally {
    ungroupedLoading.value = false
  }
}

async function confirmAttach() {
  if (!detail.value || !selectedAttachIds.value.length || busy.value) return
  busy.value = true
  error.value = ''
  try {
    await attachRequirementTasks(props.requirementKey, selectedAttachIds.value)
    attachOpen.value = false
    await load()
    emit('changed')
  } catch (cause) {
    error.value = taskError(cause)
    if (cause instanceof ApiError && [401, 403, 404].includes(cause.status)) emit('denied')
  } finally {
    busy.value = false
  }
}

async function detachTask(task: Row) {
  if (!detail.value || busy.value) return
  if (!await confirmAction(`确定将任务「${task.title}」从此需求解绑吗？`, '解绑任务')) return
  busy.value = true
  error.value = ''
  try {
    await detachRequirementTasks(props.requirementKey, [task.taskId])
    await load()
    emit('changed')
  } catch (cause) {
    error.value = taskError(cause)
    if (cause instanceof ApiError && [401, 403, 404].includes(cause.status)) emit('denied')
  } finally {
    busy.value = false
  }
}

async function removeRequirement() {
  if (!detail.value || busy.value) return
  if (!await confirmAction(`确定删除空需求「${detail.value.title}」吗？`, '删除需求', true)) return
  busy.value = true
  error.value = ''
  try {
    await deleteRequirement(props.requirementKey, detail.value.etag)
    emit('changed')
    emit('close')
  } catch (cause) {
    error.value = taskError(cause)
    if (cause instanceof ApiError && [401, 403, 404].includes(cause.status)) emit('denied')
  } finally {
    busy.value = false
  }
}

async function copyLink() {
  if (!detail.value) return
  try {
    const link = await shareableTaskUrl(detail.value.webUrl)
    try {
      await navigator.clipboard.writeText(link)
      copyNotice.value = '需求链接已复制。'
    } catch {
      manualLink.value = link
      copyNotice.value = '请选择并复制需求链接。'
    }
  } catch (cause) {
    copyNotice.value = taskError(cause)
  }
}

function attachmentItems(): PreviewAttachmentItem[] {
  return (detail.value?.attachments ?? []).map(att => fromTaskAttachment(att, '需求附件'))
}

function openAttachmentPreview(attachmentId: string) {
  previewItems.value = attachmentItems()
  previewKey.value = attachmentId
  previewVisible.value = true
}

async function handleDownloadAttachment(att: AttachmentView) {
  const item = previewItems.value.find(entry => entry.key === att.attachmentId)
    ?? attachmentItems().find(entry => entry.key === att.attachmentId)
  if (!item) return
  try { await item.download() } catch (cause) { error.value = taskError(cause) }
}
</script>

<template>
  <ElDialog
    :model-value="visible"
    :title="detail ? detail.title : '需求详情'"
    :width="compact ? '100%' : 'min(94vw, 980px)'"
    :align-center="!compact"
    :fullscreen="compact"
    :class="compact ? 'mobile-fullscreen-dialog' : 'app-scroll-dialog'"
    append-to-body
    :before-close="() => emit('close')"
  >
    <p v-if="error" class="req-error" role="alert">{{ error }}</p>
    <p v-if="loading && !detail" class="muted">正在读取需求详情…</p>

    <div v-else-if="detail" ref="detailRootRef" class="req-detail" :class="{ 'is-narrow': useCardList, 'is-compact': compact }">
      <div class="req-meta-bar">
        <div class="meta-pills">
          <span class="req-status" :class="'st-' + detail.status">{{ REQUIREMENT_STATUS_LABELS[detail.status] }}</span>
          <span class="req-priority" :class="'pr-' + detail.priority">优先级：{{ REQUIREMENT_PRIORITY_LABELS[detail.priority] }}</span>
          <span class="meta-item">项目：{{ detail.projectName }}</span>
          <span class="meta-item">负责人：{{ requirementOwners(detail).map(owner => owner.displayName).join('、') || '未分配' }}</span>
          <span v-if="detail.targetDate" class="meta-item">目标日：{{ detail.targetDate }}</span>
        </div>
        <div class="meta-actions">
          <button type="button" class="secondary-button" @click="copyLink">复制链接</button>
          <template v-if="detail.canWrite">
            <button type="button" class="secondary-button" @click="emit('edit', detail)">编辑</button>
            <button
              v-if="detail.taskCount === 0"
              type="button"
              class="secondary-button danger"
              :disabled="busy"
              @click="removeRequirement"
            >
              删除
            </button>
          </template>
        </div>
      </div>

      <p v-if="copyNotice" class="copy-notice" role="status">{{ copyNotice }}</p>
      <input
        v-if="manualLink"
        :value="manualLink"
        readonly
        aria-label="需求链接"
        @focus="($event.target as HTMLInputElement).select()"
      />

      <div v-if="detail.tags?.length" class="tag-row">
        <span v-for="tag in detail.tags" :key="tag" class="tag-pill"># {{ tag }}</span>
      </div>

      <section class="rollup-card">
        <div class="rollup-head">
          <div>
            <strong>子任务完成进度</strong>
            <span class="rollup-nums">
              已完成 {{ detail.doneTaskCount }} / {{ detail.taskCount - detail.canceledTaskCount }}（{{ detail.completionPercent }}%）
              <template v-if="detail.overdueTaskCount > 0">
                · <span class="overdue-text">逾期 {{ detail.overdueTaskCount }}</span>
              </template>
            </span>
          </div>
          <div class="rollup-points">
            工作量：已消耗 <strong>{{ formatPoints(detail.spentPoints) }}</strong> / 预估 <strong>{{ formatPoints(detail.estimatedPoints) }}</strong> 点（剩余 {{ formatPoints(detail.remainingPoints) }} 点）
          </div>
        </div>
        <div class="progress-track">
          <div class="progress-fill" :style="{ width: detail.completionPercent + '%' }" />
        </div>
      </section>

      <section v-if="detail.description" class="section-block">
        <h3>需求说明</h3>
        <TaskRichPreview :content="detail.description" :format="detail.descriptionFormat" />
      </section>

      <TaskAttachmentsSection
        v-if="detail.attachments?.length"
        title="需求附件"
        :project-id="detail.projectId"
        :existing="detail.attachments"
        :editable="false"
        :default-expanded="true"
        @download="handleDownloadAttachment"
        @preview="openAttachmentPreview($event.attachmentId)"
      />

      <section v-if="detail.documentReferences?.length" class="section-block">
        <h3>关联文档（{{ detail.documentReferences.length }}）</h3>
        <div class="doc-links">
          <template v-for="doc in detail.documentReferences" :key="doc.referenceId || doc.nodeId">
            <TaskNewTabLink
              v-if="doc.accessible && documentReferencePath(doc.workspaceId, doc.nodeId)"
              class="doc-link"
              :path="documentReferencePath(doc.workspaceId, doc.nodeId)"
            >
              {{ doc.name || doc.nodeId }}
            </TaskNewTabLink>
            <span v-else class="doc-link muted">受限文档</span>
          </template>
        </div>
      </section>

      <section class="section-block">
        <div class="section-head">
          <h3>拆分任务（{{ detail.tasks.length }}）</h3>
          <div v-if="detail.canWrite" class="child-actions">
            <button type="button" class="secondary-button" @click="openAttachPicker">关联已有任务</button>
            <button type="button" class="primary-button" @click="emit('create-child-task', detail)">+ 拆分子任务</button>
          </div>
        </div>

        <div v-if="attachOpen" class="attach-box">
          <div class="attach-head">
            <strong>选择本项目内未归属需求的任务</strong>
            <button type="button" class="text-btn attach-close-btn" @click="attachOpen = false">收起</button>
          </div>
          <p v-if="ungroupedLoading" class="muted">加载中…</p>
          <p v-else-if="!ungroupedTasks.length" class="muted">本项目下暂无未归属需求的任务。</p>
          <div v-else class="attach-list">
            <label v-for="t in ungroupedTasks" :key="t.taskId" class="attach-item">
              <input v-model="selectedAttachIds" type="checkbox" :value="t.taskId" />
              <span class="attach-item-copy">
                <span class="attach-item-title">{{ t.title }}</span>
                <span class="muted attach-item-status">（{{ statusLabel(t.status, t.statusName) }}）</span>
              </span>
            </label>
          </div>
          <div v-if="ungroupedTasks.length" class="attach-footer">
            <button type="button" class="primary-button" :disabled="!selectedAttachIds.length || busy" @click="confirmAttach">
              关联选中（{{ selectedAttachIds.length }}）
            </button>
          </div>
        </div>

        <p v-if="!detail.tasks.length" class="empty-hint">暂未拆分任务。</p>
        <ul v-else-if="useCardList" class="child-card-list" aria-label="拆分任务列表">
          <li v-for="t in detail.tasks" :key="t.taskId" class="child-card">
            <div class="child-card-head">
              <button type="button" class="task-link child-card-title" @click="emit('open-task', t.projectId, t.taskId)">
                {{ t.title }}
              </button>
              <span v-if="(t.attachmentCount ?? 0) > 0" class="attachment-count-badge">{{ t.attachmentCount }} 附件</span>
              <span class="status-pill child-card-status" :class="statusColorClass(t.status, t.statusColor, t.statusCategory)">
                {{ statusLabel(t.status, t.statusName) }}
              </span>
            </div>
            <dl class="child-card-meta" :class="{ 'is-single-col': singleColumnMeta }">
              <div class="child-meta-pair">
                <dt>负责人</dt>
                <dd>{{ t.assigneeDisplayName || '未分配' }}</dd>
              </div>
              <div class="child-meta-pair">
                <dt>工作量</dt>
                <dd class="tabular-nums">{{ formatWorkloadSummary(t.estimatedPoints, t.spentPoints) }}</dd>
              </div>
              <div class="child-meta-pair">
                <dt>截止日期</dt>
                <dd class="meta-date" :class="{ 'overdue-text': t.isOverdue }">{{ t.dueDate || '未设置' }}</dd>
              </div>
            </dl>
            <div v-if="detail.canWrite" class="child-card-actions">
              <button type="button" class="text-btn muted-btn child-card-detach" :disabled="busy" @click="detachTask(t)">
                解绑
              </button>
            </div>
          </li>
        </ul>
        <table v-else class="child-table">
          <thead>
            <tr>
              <th>任务名称</th>
              <th>状态</th>
              <th>负责人</th>
              <th>工作量</th>
              <th>截止日期</th>
              <th v-if="detail.canWrite">操作</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="t in detail.tasks" :key="t.taskId">
              <td class="col-title">
                <button type="button" class="task-link" @click="emit('open-task', t.projectId, t.taskId)">
                  {{ t.title }}
                </button>
                <span v-if="(t.attachmentCount ?? 0) > 0" class="attachment-count-badge">{{ t.attachmentCount }} 附件</span>
              </td>
              <td class="col-nowrap">
                <span class="status-pill" :class="statusColorClass(t.status, t.statusColor, t.statusCategory)">
                  {{ statusLabel(t.status, t.statusName) }}
                </span>
              </td>
              <td class="col-nowrap">{{ t.assigneeDisplayName || '未分配' }}</td>
              <td class="col-nowrap tabular-nums">{{ formatWorkloadSummary(t.estimatedPoints, t.spentPoints) }}</td>
              <td class="col-nowrap tabular-nums" :class="{ 'overdue-text': t.isOverdue }">{{ t.dueDate || '未设置' }}</td>
              <td v-if="detail.canWrite" class="col-nowrap">
                <button type="button" class="text-btn muted-btn" :disabled="busy" @click="detachTask(t)">解绑</button>
              </td>
            </tr>
          </tbody>
        </table>
      </section>
    </div>

    <AttachmentPreviewModal
      v-model:visible="previewVisible"
      v-model:active-key="previewKey"
      :items="previewItems"
      :all-items="previewItems"
      :context-title="detail?.title ?? ''"
    />
  </ElDialog>
</template>

<style scoped>
.req-detail { display: flex; flex-direction: column; gap: 16px; min-width: 0; }
.req-error { margin: 0 0 10px; padding: 8px 10px; border-radius: 7px; background: #fef2f2; color: #b91c1c; font-size: 13px; }
.req-meta-bar { display: flex; flex-wrap: wrap; justify-content: space-between; align-items: center; gap: 10px; }
.req-detail:not(.is-compact) .req-meta-bar {
  position: sticky;
  top: -16px;
  z-index: 2;
  margin-top: -8px;
  padding: 10px 0;
  background: var(--surface);
  border-bottom: 1px solid var(--line-soft);
}
.meta-pills { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; font-size: 12.5px; }
.meta-actions { display: flex; flex-wrap: wrap; gap: 8px; }
.meta-actions button { white-space: nowrap; }
.copy-notice { margin: 0; color: var(--muted); font-size: 12.5px; }
.attachment-count-badge {
  flex: none;
  display: inline-flex;
  align-items: center;
  padding: 1px 6px;
  border-radius: 999px;
  background: var(--sidebar);
  color: var(--muted);
  font-size: 10.5px;
  font-weight: 600;
  white-space: nowrap;
}
.meta-item { color: var(--muted); }
.req-status { display: inline-flex; align-items: center; gap: 5px; padding: 2px 9px; border-radius: 999px; font-size: 11.5px; font-weight: 600; }
.req-priority { display: inline-flex; align-items: center; padding: 1px 7px; border-radius: 5px; font-size: 11.5px; font-weight: 600; }
.st-draft { background: #f3f4f6; color: #4b5563; }
.st-active { background: var(--accent-soft); color: var(--accent); }
.st-completed { background: #ecfdf3; color: #15803d; }
.st-canceled { background: #f4f4f5; color: #52525b; }
.pr-low { background: #f3f4f6; color: #4b5563; }
.pr-medium { background: #eef4ff; color: #2f5fb3; }
.pr-high { background: #fef3c7; color: #b45309; }
.pr-urgent { background: #fef2f2; color: var(--danger); }
.tag-row { display: flex; flex-wrap: wrap; gap: 6px; }
.tag-pill { display: inline-flex; align-items: center; padding: 1px 7px; border-radius: 5px; background: #eef4ff; font-size: 11px; font-weight: 550; color: #2f5fb3; }
.rollup-card { padding: 12px 14px; border: 1px solid var(--line); border-radius: 10px; background: var(--sidebar); display: flex; flex-direction: column; gap: 8px; }
.rollup-head { display: flex; flex-wrap: wrap; justify-content: space-between; gap: 8px; font-size: 13px; }
.rollup-nums { margin-left: 10px; color: var(--muted); }
.rollup-points { font-size: 13px; color: var(--ink); font-variant-numeric: tabular-nums; }
.progress-track { height: 6px; border-radius: 999px; background: #edf1f2; overflow: hidden; }
.progress-fill { height: 100%; border-radius: 999px; background: var(--accent); transition: width 0.2s ease; }
.section-block { display: flex; flex-direction: column; gap: 8px; min-width: 0; }
.section-block h3 { margin: 0; font-size: 14px; font-weight: 600; }
.section-head { display: flex; flex-wrap: wrap; justify-content: space-between; align-items: center; gap: 8px; }
.child-actions { display: flex; flex-wrap: wrap; gap: 8px; }
.child-actions button { white-space: nowrap; }
.doc-links { display: flex; flex-wrap: wrap; gap: 8px; }
.doc-link { padding: 4px 10px; border-radius: 6px; border: 1px solid var(--line); background: var(--surface); color: var(--accent, #0f766e); text-decoration: none; font-size: 12.5px; }
.attach-box { padding: 10px 12px; border: 1px dashed var(--line); border-radius: 8px; background: var(--sidebar); display: flex; flex-direction: column; gap: 8px; }
.attach-head { display: flex; justify-content: space-between; align-items: center; gap: 8px; font-size: 13px; }
.attach-list { max-height: 220px; overflow: auto; display: flex; flex-direction: column; gap: 4px; }
.attach-item { display: flex; align-items: flex-start; gap: 10px; padding: 6px 4px; border-radius: 6px; font-size: 13px; line-height: 1.45; cursor: pointer; }
.attach-item input { margin-top: 3px; flex: none; }
.attach-item-copy { min-width: 0; flex: 1; overflow-wrap: anywhere; }
.attach-item-status { white-space: nowrap; }
.attach-footer { display: flex; justify-content: flex-end; }
.child-table { width: 100%; border-collapse: collapse; font-size: 13px; }
.child-table th, .child-table td { padding: 8px 10px; border-bottom: 1px solid var(--line-soft); text-align: left; }
.child-table th { background: var(--sidebar); color: var(--muted); font-size: 12px; font-weight: 600; white-space: nowrap; }
.child-table .col-title { min-width: 180px; }
.child-table .col-nowrap { white-space: nowrap; }
.tabular-nums { font-variant-numeric: tabular-nums; }
.child-card-list { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 10px; }
.child-card { display: flex; flex-direction: column; gap: 10px; padding: 12px; border: 1px solid var(--line); border-radius: 8px; background: var(--surface, #fff); }
.child-card-head { display: flex; flex-wrap: wrap; align-items: flex-start; justify-content: space-between; gap: 8px; }
.child-card-title { flex: 1 1 200px; min-width: 0; font-size: 14px; line-height: 1.45; overflow-wrap: anywhere; }
.child-card-status { flex: none; white-space: nowrap; }
.child-card-meta { margin: 0; display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 8px 12px; }
.child-card-meta.is-single-col { grid-template-columns: minmax(0, 1fr); }
.child-meta-pair { display: flex; flex-direction: column; gap: 2px; min-width: 0; }
.child-meta-pair dt { margin: 0; color: var(--muted); font-size: 11.5px; line-height: 1.3; white-space: nowrap; }
.child-meta-pair dd { margin: 0; color: var(--ink); font-size: 13px; line-height: 1.4; overflow-wrap: anywhere; }
.child-meta-pair .meta-date { white-space: nowrap; font-variant-numeric: tabular-nums; }
.child-card-actions { display: flex; justify-content: flex-end; border-top: 1px solid var(--line-soft); padding-top: 4px; margin-top: -2px; }
.req-detail.is-narrow .section-head { flex-direction: column; align-items: stretch; }
.req-detail.is-narrow .child-actions { width: 100%; }
.req-detail.is-narrow .child-actions button,
.req-detail.is-narrow .meta-actions button,
.req-detail.is-narrow .attach-close-btn,
.req-detail.is-narrow .child-card-detach { min-height: var(--tap-min, 44px); min-width: var(--tap-min, 44px); padding: 8px 12px; }
.req-detail.is-narrow .child-card-title { min-height: var(--tap-min, 44px); display: inline-flex; align-items: center; }
.req-detail.is-narrow .attach-item { min-height: var(--tap-min, 44px); align-items: center; padding: 8px 6px; }
.req-detail.is-narrow .attach-item input { width: 18px; height: 18px; margin-top: 0; }
.task-link { border: 0; background: transparent; color: var(--ink); font-weight: 500; cursor: pointer; text-align: left; padding: 0; }
.task-link:hover { color: var(--accent, #0f766e); text-decoration: underline; }
.task-link:focus-visible, .text-btn:focus-visible { outline: 2px solid var(--control-focus, #0b6b5f); outline-offset: 2px; border-radius: 4px; }
.overdue-text { color: #b91c1c; font-weight: 600; }
.text-btn { border: 0; background: transparent; color: var(--accent, #0f766e); cursor: pointer; font-size: 12.5px; white-space: nowrap; }
.muted-btn { color: var(--muted); }
.danger { color: #b91c1c; }
.muted, .empty-hint { color: var(--muted); font-size: 13px; margin: 0; }
</style>
