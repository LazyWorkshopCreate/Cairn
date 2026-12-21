<script setup lang="ts">
import { computed, onUnmounted, ref, watch } from 'vue'
import { api, ApiError } from '../api'
import UiIcon from '../shared/UiIcon.vue'
import TaskStatusMark from './TaskStatusMark.vue'
import TaskCreateButton from './TaskCreateButton.vue'
import { layoutState } from '../mobile/layout'
import { isAbortError } from '../shared/searchHighlight'
import RequirementDetailDialog from './RequirementDetailDialog.vue'
import RequirementFormDialog from './RequirementFormDialog.vue'
import TaskFormDialog from './TaskFormDialog.vue'
import TaskPaginationBar from './TaskPaginationBar.vue'
import {
  listRequirements,
  requirementOwners,
  REQUIREMENT_PRIORITY_LABELS,
  REQUIREMENT_STATUS_LABELS,
  type RequirementDetail,
  type RequirementKey,
  type RequirementListResult,
  type RequirementSummary,
} from './requirementsApi'
import {
  avatarChar,
  avatarTone,
  formatPoints,
  search,
  statusLabel,
  taskError,
  taskPath,
  type Result,
  type Row,
  type Choice,
  type TaskPageSize,
} from './tasksApi'

const props = defineProps<{
  scope: string
  meId: string
  writableProjects: Choice[]
  detail?: RequirementKey | null
  overlayOnly?: boolean
  permissionRevision?: number
}>()

const emit = defineEmits<{
  'open-requirement': [projectId: string, requirementId: string]
  'close-requirement': []
  'open-task': [projectId: string, taskId: string]
  'tasks-changed': []
  'permission-error': []
}>()

const compact = computed(() => layoutState.level === 'compact')
const status = ref('open')
const priority = ref('')
const descendants = ref(true)
const q = ref('')
const keyword = ref('')
const page = ref(1)
const pageSize = ref<TaskPageSize>(20)

const data = ref<RequirementListResult | null>(null)
const loading = ref(false)
const error = ref('')
const detailRevision = ref(0)

const formState = ref<{ mode: 'create' | 'edit'; requirement?: RequirementDetail } | null>(null)
const splitTaskFor = ref<RequirementSummary | null>(null)

const writableIds = computed(() => props.writableProjects.map(p => p.id))
const canCreate = computed(() =>
  Boolean(
    data.value?.canCreateRequirement
      && (props.scope === 'all' ? writableIds.value.length > 0 : writableIds.value.includes(props.scope)),
  ),
)

watch(keyword, (value, _, onCleanup) => {
  const id = setTimeout(() => {
    const trimmed = value.trim()
    if (trimmed !== q.value) {
      page.value = 1
      q.value = trimmed
    }
  }, 200)
  onCleanup(() => clearTimeout(id))
})

function applySearchNow() {
  const trimmed = keyword.value.trim()
  page.value = 1
  q.value = trimmed
}

function onScopeOrFilterChange() {
  page.value = 1
}

function toggleDescendants() {
  descendants.value = !descendants.value
  page.value = 1
}

function onPageSizeChange(next: TaskPageSize) {
  if (next === pageSize.value) return
  pageSize.value = next
  page.value = 1
}

let seq = 0
let loadController: AbortController | null = null
async function load() {
  if (props.overlayOnly) {
    loadController?.abort()
    loadController = null
    return
  }
  loadController?.abort()
  const controller = new AbortController()
  loadController = controller
  const stamp = ++seq
  loading.value = true
  error.value = ''
  try {
    const res = await listRequirements(props.scope, {
      status: status.value,
      priority: priority.value || undefined,
      q: q.value || undefined,
      includeDescendants: props.scope === 'all' || descendants.value,
      page: page.value,
      pageSize: pageSize.value,
    }, controller.signal)
    if (stamp !== seq || controller.signal.aborted) return
    data.value = res
  } catch (cause) {
    if (stamp !== seq || controller.signal.aborted || isAbortError(cause)) return
    error.value = taskError(cause)
    if (cause instanceof ApiError && [401, 403, 404].includes(cause.status)) {
      data.value = null
      children.value = new Map()
      formState.value = null
      splitTaskFor.value = null
      emit('permission-error')
    }
  } finally {
    if (stamp === seq) {
      loading.value = false
      if (loadController === controller) loadController = null
    }
  }
}

onUnmounted(() => {
  seq += 1
  loadController?.abort()
  loadController = null
})

watch(
  [() => props.scope, () => props.permissionRevision],
  () => {
    data.value = null
    page.value = 1
    formState.value = null
    splitTaskFor.value = null
  },
)


watch(
  () => props.overlayOnly,
  hidden => {
    if (hidden) {
      formState.value = null
      splitTaskFor.value = null
    }
  },
)

watch(
  () => props.writableProjects,
  ps => {
    const ids = new Set(ps.map(p => p.id))
    if (formState.value?.requirement && !ids.has(formState.value.requirement.projectId)) formState.value = null
    if (splitTaskFor.value && !ids.has(splitTaskFor.value.projectId)) splitTaskFor.value = null
  },
)

watch(
  () => [
    props.scope,
    status.value,
    priority.value,
    descendants.value,
    q.value,
    page.value,
    pageSize.value,
    props.overlayOnly,
    props.permissionRevision,
  ] as const,
  () => { void load() },
  { immediate: true },
)

// Bound the preview to one page per scope, regardless of how many requirements are visible.
// The complete child list and permission-checked actions remain available in the detail view.
const children = ref(new Map<string, Row[]>())
const hasChildren = computed(() => data.value?.items.some(row => row.taskCount > 0))
watch(
  [hasChildren, () => props.scope, descendants, () => props.overlayOnly, () => props.permissionRevision, detailRevision],
  async (_, __, onCleanup) => {
    children.value = new Map()
    if (!hasChildren.value || props.overlayOnly) return
    const controller = new AbortController()
    onCleanup(() => controller.abort())
    try {
      const response = await api<Result>(taskPath(props.scope) + search({
        status: 'all', page: 1, pageSize: 100, includeDescendants: props.scope === 'all' || descendants.value,
      }), { networkOnly: true, signal: controller.signal })
      if (controller.signal.aborted) return
      const groups = new Map<string, Row[]>()
      for (const task of response.items ?? []) {
        if (!task.requirementId) continue
        const rows = groups.get(task.requirementId) ?? []
        if (rows.length < 5) rows.push(task)
        groups.set(task.requirementId, rows)
      }
      children.value = groups
    } catch {
      // Keep the explicit “查看全部” fallback when the optional preview is unavailable.
    }
  },
)

function openCreate() {
  formState.value = { mode: 'create' }
}

function openEdit(req: RequirementDetail) {
  formState.value = { mode: 'edit', requirement: req }
}

function onFormSaved(key: RequirementKey) {
  formState.value = null
  detailRevision.value++
  void load()
  emit('open-requirement', key.projectId, key.requirementId)
}

function refresh() {
  detailRevision.value++
  void load()
}

defineExpose({ refresh })

function onChildTaskCreated() {
  splitTaskFor.value = null
  onDetailChanged()
}

function onDetailChanged() {
  refresh()
  emit('tasks-changed')
}

const totalPages = computed(() => Math.max(1, Math.ceil((data.value?.totalCount ?? 0) / pageSize.value)))
</script>

<template>
  <section v-show="!overlayOnly" class="req-panel" :class="{ 'is-compact': compact }" aria-label="需求列表">
    <div class="req-toolbar" role="toolbar" aria-label="需求筛选工具栏">
      <div class="toolbar-left">
        <TaskCreateButton v-if="canCreate && !overlayOnly" label="新建需求" @click="openCreate" />

        <select
          v-model="status"
          class="filter-select"
          :class="{ active: status !== 'all' }"
          aria-label="需求状态"
          @change="onScopeOrFilterChange"
        >
          <option value="open">状态：未关闭</option>
          <option value="all">状态：全部状态</option>
          <option value="draft">状态：草稿</option>
          <option value="active">状态：进行中</option>
          <option value="completed">状态：已完成</option>
          <option value="canceled">状态：已取消</option>
        </select>

        <select
          v-model="priority"
          class="filter-select"
          :class="{ active: priority !== '' }"
          aria-label="优先级"
          @change="onScopeOrFilterChange"
        >
          <option value="">优先级：全部</option>
          <option v-for="(label, key) in REQUIREMENT_PRIORITY_LABELS" :key="key" :value="key">
            优先级：{{ label }}
          </option>
        </select>

        <div v-if="scope !== 'all'" class="quick-toggles" role="group" aria-label="快捷筛选">
          <button
            type="button"
            class="toggle-pill"
            :aria-pressed="descendants"
            @click="toggleDescendants"
          >
            含子项目
          </button>
        </div>
      </div>

      <div class="toolbar-right">
        <div class="toolbar-search">
          <svg class="search-icon" viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <circle cx="7.2" cy="7.2" r="4.8" stroke="currentColor" stroke-width="1.4" />
            <path d="M10.9 10.9L13.8 13.8" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" />
          </svg>
          <input
            v-model="keyword"
            type="search"
            aria-label="需求标题关键词"
            placeholder="搜索需求标题…"
            @keydown.enter.prevent="applySearchNow"
          />
        </div>
      </div>
    </div>

    <p v-if="error" class="panel-error" role="alert">
      {{ error }}
      <button v-if="!data" type="button" class="text-button" @click="load()">重试读取</button>
    </p>
    <p v-if="loading && !data" class="empty" role="status">正在读取需求…</p>
    <p v-else-if="data && !data.items.length" class="empty">当前筛选范围内没有需求。</p>

    <template v-else-if="data">
      <div class="req-list">
        <article v-for="r in data.items" :key="r.requirementId" class="req-row">
          <div class="title-line">
            <button type="button" class="title-link req-title-btn"
              @click="emit('open-requirement', r.projectId, r.requirementId)">
              {{ r.title }}
            </button>
            <span v-for="tag in r.tags" :key="tag" class="tag-pill"># {{ tag }}</span>
          </div>
          <div class="summary">
            <span class="status-pill" :class="'st-' + r.status">
              <span class="status-dot" aria-hidden="true" />{{ REQUIREMENT_STATUS_LABELS[r.status] }}
            </span>
            <span class="priority-pill" :class="'pr-' + r.priority">{{ REQUIREMENT_PRIORITY_LABELS[r.priority] }}优先级</span>
            <span v-if="r.projectId !== scope">{{ r.projectName }}</span>
            <div v-for="owner in requirementOwners(r)" :key="owner.id" class="assignee-cell">
              <span class="avatar-dot" :class="avatarTone(owner.id)" aria-hidden="true">
                {{ avatarChar(owner.displayName) }}
              </span>
              <span class="assignee-name">{{ owner.displayName }}</span>
            </div>
            <span v-if="!requirementOwners(r).length">未分配</span>
            <span v-if="r.targetDate">目标 {{ r.targetDate }}</span>
            <span :class="{ overdue: r.estimatedPoints > 0 && r.spentPoints > r.estimatedPoints }">
              消耗 {{ formatPoints(r.spentPoints) }} / {{ formatPoints(r.estimatedPoints) }} 点
            </span>
            <span v-if="r.overdueTaskCount > 0" class="overdue">逾期 {{ r.overdueTaskCount }}</span>
          </div>
          <div class="progress-cell">
            <progress :value="r.completionPercent" max="100" :aria-label="r.title + '完成进度'" />
            <span>已完成 {{ r.doneTaskCount }} / {{ Math.max(0, r.taskCount - r.canceledTaskCount) }}（{{ r.completionPercent }}%）</span>
            <button v-if="writableIds.includes(r.projectId)" type="button" class="add-child" @click="splitTaskFor = r">
              <UiIcon name="add" :size="16" /> 添加子任务
            </button>
          </div>
          <div v-if="r.taskCount" class="child-list">
            <button v-for="task in children.get(r.requirementId)" :key="task.taskId" type="button"
              class="child-link" @click="emit('open-task', task.projectId, task.taskId)">
              <TaskStatusMark :category="task.statusCategory ?? task.status" :color="task.statusColor" />
              <span class="sr-only">{{ statusLabel(task.status, task.statusName) }}</span>
              <span>{{ task.title }}</span>
              <span v-if="task.estimatedPoints != null" class="estimate">{{ formatPoints(task.estimatedPoints) }} 点</span>
            </button>
            <button v-if="r.taskCount > (children.get(r.requirementId)?.length ?? 0)"
              type="button" class="text-button" @click="emit('open-requirement', r.projectId, r.requirementId)">
              查看全部 {{ r.taskCount }} 项子任务
            </button>
          </div>
        </article>
      </div>

      <TaskPaginationBar
        v-if="data.totalCount > 0"
        :total-count="data.totalCount"
        :page="page"
        :page-size="pageSize"
        :total-pages="totalPages"
        :busy="loading"
        aria-label="需求列表分页"
        @update:page="page = $event"
        @update:page-size="onPageSizeChange"
      />
    </template>
  </section>

  <RequirementDetailDialog
    v-if="detail"
    :requirement-key="detail"
    :revision="detailRevision"
    :visible="!formState && !splitTaskFor"
    @close="emit('close-requirement')"
    @edit="openEdit"
    @create-child-task="splitTaskFor = $event"
    @open-task="(p, t) => emit('open-task', p, t)"
    @changed="onDetailChanged"
    @denied="emit('permission-error')"
  />

  <RequirementFormDialog
    v-if="formState"
    :mode="formState.mode"
    :scope="scope"
    :me-id="meId"
    :projects="writableProjects"
    :requirement="formState.requirement"
    @close="formState = null"
    @saved="onFormSaved"
    @denied="emit('permission-error')"
  />

  <TaskFormDialog
    v-if="splitTaskFor"
    mode="create"
    :scope="splitTaskFor.projectId"
    :me-id="meId"
    :projects="writableProjects"
    :default-requirement-id="splitTaskFor.requirementId"
    :default-requirement-title="splitTaskFor.title"
    @close="splitTaskFor = null"
    @saved="onChildTaskCreated"
  />
</template>

<style scoped>
.req-panel {
  min-width: 0;
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  align-content: start;
  gap: 12px;
}

.req-toolbar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 8px 10px;
}

.toolbar-left,
.toolbar-right,
.quick-toggles {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
}

.toolbar-right {
  margin-left: auto;
}

.filter-select {
  min-height: var(--ctrl-h, 30px);
  height: var(--ctrl-h, 30px);
  padding: 0 26px 0 10px;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background-color: var(--surface);
  color: var(--ink-2);
  font-size: var(--ctrl-font, 12px);
  font-weight: 550;
}

.filter-select.active {
  border-color: #b6d3cf;
  background-color: var(--accent-soft);
  background-image: url("data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='12' height='12' viewBox='0 0 12 12' fill='none'%3E%3Cpath d='M3 4.5L6 7.5L9 4.5' stroke='%230b6b5f' stroke-width='1.5' stroke-linecap='round' stroke-linejoin='round'/%3E%3C/svg%3E");
  color: var(--accent);
}

.toggle-pill {
  display: inline-flex;
  align-items: center;
  min-height: var(--ctrl-h, 30px);
  height: var(--ctrl-h, 30px);
  padding: 0 10px;
  border: 1px solid var(--line);
  border-radius: var(--control-radius);
  background: var(--canvas);
  color: var(--ink-2);
  font-size: var(--ctrl-font, 12px);
  font-weight: 550;
  white-space: nowrap;
  transition: background-color 0.14s ease, border-color 0.14s ease, color 0.14s ease;
}

.toggle-pill:hover {
  border-color: var(--line-strong);
}

.toggle-pill[aria-pressed='true'] {
  border-color: #b6d3cf;
  background: var(--accent-soft);
  color: var(--accent);
  font-weight: 600;
}

.toolbar-search {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-height: var(--ctrl-h, 30px);
  height: var(--ctrl-h, 30px);
  padding: 0 9px;
  border: 1px solid var(--control-edge);
  border-radius: var(--control-radius);
  background: var(--surface);
  color: var(--muted);
  width: 176px;
}

.toolbar-search:focus-within {
  border-color: var(--accent);
  outline: 2px solid var(--control-focus);
  outline-offset: 2px;
}

.search-icon {
  width: 13px;
  height: 13px;
  flex: none;
}

.toolbar-search input {
  width: 100%;
  min-width: 0;
  height: 100%;
  min-height: 0;
  border: 0;
  padding: 0;
  background: transparent;
  color: var(--ink);
  font-size: var(--ctrl-font, 12px);
}

.toolbar-search input:focus-visible {
  outline: none;
}

.panel-error {
  margin: 0;
  padding: 8px 12px;
  border-radius: var(--control-radius);
  background: #fbeceb;
  color: var(--danger);
  font-size: 12.5px;
}

.empty {
  margin: 0;
  color: var(--muted);
  padding: 20px 4px;
  font-size: 13px;
}

.req-list {
  max-width: 920px;
  overflow-wrap: anywhere;
}
.req-row {
  padding: 18px 0;
  border-bottom: 1px solid var(--line);
}
.title-line, .progress-cell, .summary, .assignee-cell, .status-pill, .add-child, .child-link {
  display: flex;
  align-items: center;
  gap: 8px;
}
.title-line, .progress-cell, .summary {
  flex-wrap: wrap;
}
.title-link, .child-link, .add-child {
  background: transparent;
  border: 0;
  color: var(--ink);
  text-align: left;
  padding: 0;
  min-height: 34px;
  font-size: 13px;
  overflow-wrap: anywhere;
}
.title-link {
  font-size: 16px;
  font-weight: 650;
}
.title-link:hover, .child-link:hover { color: var(--accent); }
.summary, .progress-cell, .tag-pill, .estimate {
  color: var(--muted);
  font-size: 12px;
  font-variant-numeric: tabular-nums;
}
.summary {
  margin: 7px 0;
  column-gap: 16px;
}
.assignee-cell, .status-pill { gap: 5px; }
.status-dot {
  height: 7px;
  width: 7px;
  background: currentColor;
  border-radius: 50%;
}
.st-active, .st-completed { color: var(--accent); }
.pr-high { color: #93590b; }
.pr-urgent, .overdue { color: var(--danger); }
.progress-cell { min-height: 34px; }
.progress-cell progress {
  height: 6px;
  width: 110px;
  accent-color: var(--accent);
}
.add-child, .estimate { margin-left: auto; flex: none; }
.add-child { color: var(--accent); gap: 5px; }
.child-link {
  width: 100%;
  padding: 5px 8px;
  border-radius: var(--control-radius);
}
.child-link:hover, .add-child:hover { background: var(--canvas); }
.req-panel.is-compact .req-row button { min-height: var(--tap-min, 44px); }
.req-panel.is-compact progress { width: 64px; }

.avatar-dot {
  display: inline-grid;
  place-items: center;
  width: 22px;
  height: 22px;
  border-radius: 999px;
  font-size: 11px;
  font-weight: 650;
  flex: none;
}

.tone-teal { background: #e3f2ee; color: #0b6b5f; }
.tone-blue { background: #e8f1fd; color: #1d4ed8; }
.tone-violet { background: #f1ebfe; color: #6d28d9; }
.tone-amber { background: #fef3c7; color: #b45309; }
.tone-emerald { background: #dcfce7; color: #15803d; }

.req-panel.is-compact .toolbar-right {
  margin-left: 0;
  width: 100%;
}

.req-panel.is-compact .toolbar-search {
  flex: 1 1 180px;
  width: auto;
  min-height: var(--tap-min, 44px);
}

.req-panel.is-compact .toolbar-search input {
  font-size: var(--mobile-font-body, 16px);
  min-height: 36px;
}

.req-panel.is-compact .filter-select,
.req-panel.is-compact .toggle-pill {
  min-height: var(--tap-min, 44px);
  height: auto;
  font-size: 14px;
}

.req-panel.is-compact .filter-select {
  font-size: var(--mobile-font-body, 16px);
}

</style>
