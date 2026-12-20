<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { layoutState } from '../mobile/layout'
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
} from './requirementsApi'
import {
  avatarChar,
  avatarTone,
  formatPoints,
  taskError,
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
const splitTaskFor = ref<RequirementDetail | null>(null)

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
  }, 220)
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
async function load() {
  if (props.overlayOnly) return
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
    })
    if (stamp !== seq) return
    data.value = res
  } catch (cause) {
    if (stamp !== seq) return
    error.value = taskError(cause)
  } finally {
    if (stamp === seq) loading.value = false
  }
}

watch(
  () => props.scope,
  () => {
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

function onChildTaskCreated() {
  splitTaskFor.value = null
  detailRevision.value++
  void load()
  emit('tasks-changed')
}

function onDetailChanged() {
  detailRevision.value++
  void load()
  emit('tasks-changed')
}

const totalPages = computed(() => Math.max(1, Math.ceil((data.value?.totalCount ?? 0) / pageSize.value)))
</script>

<template>
  <section v-show="!overlayOnly" class="req-panel" :class="{ 'is-compact': compact }" aria-label="需求列表">
    <div class="req-toolbar" role="toolbar" aria-label="需求筛选工具栏">
      <div class="toolbar-left">
        <button
          v-if="canCreate"
          type="button"
          class="primary-button create-btn"
          @click="openCreate"
        >
          新建需求
        </button>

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
      <div class="req-table-wrap" :class="{ 'is-compact': compact }">
        <table class="req-table">
          <thead>
            <tr>
              <th class="col-title">需求名称</th>
              <th>所属项目</th>
              <th>状态</th>
              <th>优先级</th>
              <th>负责人</th>
              <th>任务进度</th>
              <th>工作量汇总</th>
              <th>目标日期</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="r in data.items" :key="r.requirementId" class="req-row">
              <td class="cell-title">
                <div class="title-line">
                  <button
                    type="button"
                    class="title-link req-title-btn"
                    @click="emit('open-requirement', r.projectId, r.requirementId)"
                  >
                    {{ r.title }}
                  </button>
                  <template v-if="r.tags?.length">
                    <span v-for="tag in r.tags" :key="tag" class="tag-pill"># {{ tag }}</span>
                  </template>
                </div>
              </td>
              <td data-label="所属项目">
                <span class="project-pill">{{ r.projectName }}</span>
              </td>
              <td data-label="状态">
                <span class="status-pill" :class="'st-' + r.status">
                  <span class="status-dot" aria-hidden="true" />
                  {{ REQUIREMENT_STATUS_LABELS[r.status] }}
                </span>
              </td>
              <td data-label="优先级">
                <span class="priority-pill" :class="'pr-' + r.priority">
                  {{ REQUIREMENT_PRIORITY_LABELS[r.priority] }}
                </span>
              </td>
              <td data-label="负责人">
                <div v-if="requirementOwners(r).length" class="requirement-owners">
                  <div v-for="owner in requirementOwners(r)" :key="owner.id" class="assignee-cell">
                    <span class="avatar-dot" :class="avatarTone(owner.id)" aria-hidden="true">
                      {{ avatarChar(owner.displayName) }}
                    </span>
                    <span class="assignee-name">{{ owner.displayName }}</span>
                  </div>
                </div>
                <span v-else class="date-text muted">未分配</span>
              </td>
              <td data-label="任务进度">
                <div class="progress-cell">
                  <div class="progress-head">
                    <span class="date-text">
                      {{ r.doneTaskCount }} / {{ Math.max(0, r.taskCount - r.canceledTaskCount) }}（{{ r.completionPercent }}%）
                    </span>
                    <span v-if="r.overdueTaskCount > 0" class="warn-pill warn-red">
                      逾期 {{ r.overdueTaskCount }}
                    </span>
                  </div>
                  <div class="mini-bar">
                    <div class="mini-fill" :style="{ width: r.completionPercent + '%' }" />
                  </div>
                </div>
              </td>
              <td data-label="工作量汇总">
                <span
                  class="date-text"
                  :class="{
                    muted: !r.estimatedPoints && !r.spentPoints,
                    overdue: r.estimatedPoints > 0 && r.spentPoints > r.estimatedPoints,
                  }"
                >
                  {{ formatPoints(r.spentPoints) }} / {{ formatPoints(r.estimatedPoints) }} 点
                </span>
              </td>
              <td data-label="目标日期">
                <span class="date-text" :class="{ muted: !r.targetDate }">
                  {{ r.targetDate || '—' }}
                </span>
              </td>
            </tr>
          </tbody>
        </table>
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
  />

  <TaskFormDialog
    v-if="splitTaskFor"
    mode="create"
    :scope="splitTaskFor.projectId"
    :me-id="meId"
    :projects="writableProjects"
    :default-requirement-id="splitTaskFor.requirementId"
    @close="splitTaskFor = null"
    @saved="onChildTaskCreated"
  />
</template>

<style scoped>
.req-panel {
  min-width: 0;
  display: grid;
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

.create-btn {
  min-height: var(--ctrl-h, 30px);
  height: var(--ctrl-h, 30px);
  padding: 0 12px;
  font-size: var(--ctrl-font, 12.5px);
  font-weight: 600;
  white-space: nowrap;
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
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background: var(--surface);
  color: var(--muted);
  width: 176px;
}

.toolbar-search:focus-within {
  border-color: var(--accent);
  box-shadow: 0 0 0 2px rgba(11, 107, 95, 0.14);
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

.req-table-wrap {
  width: 100%;
  overflow-x: auto;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface);
}

.req-table {
  width: 100%;
  border-collapse: collapse;
  text-align: left;
  font-size: 13px;
}

.req-table thead th {
  padding: 9px 12px;
  border-bottom: 1px solid var(--line);
  background: var(--sidebar);
  color: var(--muted);
  font-size: 11.5px;
  font-weight: 600;
  white-space: nowrap;
}

.req-table tbody td {
  padding: 11px 12px;
  border-bottom: 1px solid var(--line-soft);
  vertical-align: middle;
}

.req-table tbody tr:last-child td {
  border-bottom: 0;
}

.req-row:hover {
  background: #fafcfb;
}

.col-title,
.cell-title {
  min-width: 260px;
}

.title-line {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 5px 6px;
}

.title-link {
  border: 0;
  background: transparent;
  color: var(--ink);
  font-size: 13.5px;
  font-weight: 600;
  line-height: 1.35;
  text-align: left;
  padding: 0;
  min-height: 24px;
  overflow-wrap: anywhere;
}

.title-link:hover {
  color: var(--accent);
}

.tag-pill {
  display: inline-flex;
  align-items: center;
  padding: 1px 7px;
  border-radius: 5px;
  background: #eef4ff;
  color: #2f5fb3;
  font-size: 11px;
  font-weight: 550;
  line-height: 1.5;
  white-space: nowrap;
}

.project-pill {
  display: inline-flex;
  align-items: center;
  padding: 2px 8px;
  border-radius: 6px;
  background: #f3f4f6;
  color: var(--ink-2);
  font-size: 11.5px;
  font-weight: 550;
  white-space: nowrap;
}

.status-pill {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 2px 9px;
  border-radius: 999px;
  font-size: 11.5px;
  font-weight: 600;
  white-space: nowrap;
}

.status-dot {
  width: 6px;
  height: 6px;
  border-radius: 999px;
  flex: none;
}

.st-draft {
  background: #f3f4f6;
  color: #4b5563;
}
.st-draft .status-dot {
  background: #9ca3af;
}

.st-active {
  background: var(--accent-soft);
  color: var(--accent);
}
.st-active .status-dot {
  background: var(--accent);
}

.st-completed {
  background: #ecfdf3;
  color: #15803d;
}
.st-completed .status-dot {
  background: #16a34a;
}

.st-canceled {
  background: #f4f4f5;
  color: #52525b;
}
.st-canceled .status-dot {
  background: #a1a1aa;
}

.priority-pill {
  display: inline-flex;
  align-items: center;
  padding: 1px 7px;
  border-radius: 5px;
  font-size: 11.5px;
  font-weight: 600;
  white-space: nowrap;
}

.pr-low {
  background: #f3f4f6;
  color: #4b5563;
}
.pr-medium {
  background: #eef4ff;
  color: #2f5fb3;
}
.pr-high {
  background: #fef3c7;
  color: #b45309;
}
.pr-urgent {
  background: #fef2f2;
  color: var(--danger);
}

.requirement-owners { display: flex; flex-wrap: wrap; gap: 4px 8px; }

.assignee-cell {
  display: inline-flex;
  align-items: center;
  gap: 7px;
  white-space: nowrap;
}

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

.assignee-name {
  color: var(--ink);
  font-size: 12.5px;
}

.progress-cell {
  display: flex;
  flex-direction: column;
  gap: 5px;
  min-width: 120px;
}

.progress-head {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  white-space: nowrap;
}

.mini-bar {
  height: 5px;
  border-radius: 999px;
  background: #edf1f2;
  overflow: hidden;
}

.mini-fill {
  height: 100%;
  border-radius: 999px;
  background: var(--accent);
  transition: width 0.2s ease;
}

.date-text {
  color: var(--ink-2);
  font-size: 12.5px;
  font-variant-numeric: tabular-nums;
  white-space: nowrap;
}

.date-text.muted {
  color: var(--muted);
}

.date-text.overdue {
  color: var(--danger);
  font-weight: 650;
}

.warn-pill {
  display: inline-flex;
  align-items: center;
  padding: 1px 6px;
  border-radius: 5px;
  font-size: 11px;
  font-weight: 600;
  white-space: nowrap;
}

.warn-red {
  background: #fef2f2;
  color: var(--danger);
}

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

.req-panel.is-compact .create-btn,
.req-panel.is-compact .filter-select,
.req-panel.is-compact .toggle-pill {
  min-height: var(--tap-min, 44px);
  height: auto;
  font-size: 14px;
}

.req-panel.is-compact .filter-select {
  font-size: var(--mobile-font-body, 16px);
}

.req-table-wrap.is-compact {
  border: 0;
  border-radius: 0;
  background: transparent;
  overflow: visible;
}

.req-table-wrap.is-compact .req-table,
.req-table-wrap.is-compact .req-table tbody {
  display: grid;
  gap: 10px;
}

.req-table-wrap.is-compact .req-table thead {
  display: none;
}

.req-table-wrap.is-compact .req-row {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 8px 10px;
  padding: 12px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface);
}

.req-table-wrap.is-compact .req-table tbody td {
  padding: 0;
  border: 0;
  min-width: 0;
}

.req-table-wrap.is-compact .cell-title {
  grid-column: 1 / -1;
  min-width: 0;
}

.req-table-wrap.is-compact .title-link {
  min-height: var(--tap-min, 44px);
  display: inline-flex;
  align-items: center;
  font-size: 15px;
}

.req-table-wrap.is-compact td[data-label] {
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.req-table-wrap.is-compact td[data-label]::before {
  content: attr(data-label);
  color: var(--muted);
  font-size: 11px;
}

@media (max-width: 760px) {
  .req-table-wrap {
    border: 0;
    background: transparent;
    overflow: visible;
  }

  .req-table thead {
    display: none;
  }

  .req-table,
  .req-table tbody {
    display: grid;
    gap: 10px;
  }

  .req-row {
    display: grid;
    grid-template-columns: repeat(2, minmax(0, 1fr));
    gap: 8px 10px;
    padding: 12px;
    border: 1px solid var(--line);
    border-radius: 10px;
    background: var(--surface);
  }

  .req-table tbody td {
    padding: 0;
    border: 0;
    min-width: 0;
  }

  .cell-title {
    grid-column: 1 / -1;
    min-width: 0;
  }
}
</style>
