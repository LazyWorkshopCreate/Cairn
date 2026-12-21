<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue'
import { ElDialog } from 'element-plus'
import { api, ApiError, onSessionExpired } from '../api'
import BottomSheet from '../mobile/BottomSheet.vue'
import { layoutState } from '../mobile/layout'
import { isAbortError } from '../shared/searchHighlight'
import UiIcon from '../shared/UiIcon.vue'
import TaskCreateButton from './TaskCreateButton.vue'
import TaskColumnsPopover from './TaskColumnsPopover.vue'
import TaskDetailDialog from './TaskDetailDialog.vue'
import TaskFormDialog from './TaskFormDialog.vue'
import TaskGanttView from './TaskGanttView.vue'
import TaskListView from './TaskListView.vue'
import TaskPaginationBar from './TaskPaginationBar.vue'
import TaskStatusBoard from './TaskStatusBoard.vue'
import { listRequirements, type RequirementSummary } from './requirementsApi'
import {
  clearTaskListPreferencesCache,
  defaultTaskListPreferences,
  getCachedTaskListPreferences,
  normalizeTagInput,
  normalizeTagKey,
  readTaskListPreferences,
  readTaskTags,
  saveTaskListPreferences,
  search,
  setCachedTaskListPreferences,
  statusNames,
  statusLabel,
  type TaskStatusCount,
  taskError,
  taskPath,
  windowFor,
  type Choice,
  type Detail,
  type Mode,
  type Result,
  type Row,
  type SourceDoc,
  type Status,
  type TagSuggestion,
  type TaskColumnPreference,
  type TaskKey,
  type TaskPageSize,
} from './tasksApi'

const props = defineProps<{
  scope: string
  statusCounts?: TaskStatusCount[]
  meId: string
  writableProjects: Choice[]
  detail?: TaskKey | null
  sourceDocument?: SourceDoc | null
  permissionRevision?: number
  overlayOnly?: boolean
  detailRevision?: number
  taskVerification?: number
}>()

const emit = defineEmits<{
  'open-task': [projectId: string, taskId: string]
  'close-task': []
  'close-create': []
  'open-release': [projectId: string, releaseId: string, resultId?: string]
  'open-requirement': [projectId: string, requirementId: string]
  'permission-error': []
  'tasks-changed': []
}>()

const views = { list: '列表', status: '看板', gantt: '甘特图' } as const
const viewIcons = { list: 'list', status: 'board', gantt: 'gantt' } as const
type ViewKind = keyof typeof views

const compact = computed(() => layoutState.level === 'compact')
const view = ref<ViewKind>('list')
const viewMenuOpen = ref(false)
const viewMenuRoot = ref<HTMLElement>()

const mineOnly = ref(false)
const status = defineModel<string>('status', { default: 'all' })
const assignee = ref('')
const descendants = ref(true)
const overdue = ref(false)
const needsReassignment = ref(false)
const requirementFilter = ref('')
const requirementChoices = ref<RequirementSummary[]>([])
const keyword = ref('')
const q = ref('')

// Tag multi-select filter (1..5 AND)
const selectedTags = ref<string[]>([])

// List pagination & user-persisted columns (isolated by meId)
const initialPreferences = (props.meId ? getCachedTaskListPreferences(props.meId) : undefined) ?? defaultTaskListPreferences()
const columns = ref<TaskColumnPreference[]>(initialPreferences.columns)
const pageSize = ref<TaskPageSize>(initialPreferences.pageSize)
const currentPage = ref(1)
const prefsSaving = ref(false)
let prefsSeq = 0
let prefsSaveTimer: ReturnType<typeof setTimeout> | undefined

// Gantt window state
const unit = ref<'week' | 'month'>('month')
const range = ref<{ from: string; to: string }>()
const ganttGroupBy = ref<'task' | 'assignee'>('task')

const page = ref<Result | null>(null)
const loading = ref(false)
const paging = ref(false)
const error = ref('')
const notice = ref('')
const form = ref<{ mode: Mode; row?: Row | Detail; source?: SourceDoc; target?: Status } | null>(null)
const revision = ref(0)

const writableIds = computed(() => props.writableProjects.map(p => p.id))
const createAllowed = computed(() =>
  Boolean(
    page.value?.canCreateTask
      && (props.scope === 'all' ? writableIds.value.length : writableIds.value.includes(props.scope)),
  ),
)

const tagsParam = computed(() => (selectedTags.value.length ? selectedTags.value.join(',') : undefined))
const rangeKey = computed(() => (range.value ? `${range.value.from}:${range.value.to}` : ''))

const filterSignature = computed(() =>
  JSON.stringify([
    props.meId,
    props.scope,
    view.value,
    status.value,
    mineOnly.value,
    assignee.value,
    tagsParam.value ?? '',
    props.scope === 'all' || descendants.value,
    overdue.value,
    needsReassignment.value,
    requirementFilter.value,
    q.value,
    view.value === 'gantt' ? rangeKey.value : '',
    view.value === 'gantt' ? ganttGroupBy.value : '',
  ]),
)

const query = computed(() =>
  taskPath(props.scope)
    + search({
      presentation: view.value,
      status: status.value,
      mineOnly: mineOnly.value,
      assigneeId: assignee.value,
      tags: tagsParam.value,
      overdue: overdue.value,
      needsReassignment: needsReassignment.value,
      requirementId: requirementFilter.value && requirementFilter.value !== '__ungrouped__' ? requirementFilter.value : undefined,
      ungrouped: requirementFilter.value === '__ungrouped__' ? true : undefined,
      q: q.value,
      includeDescendants: props.scope === 'all' || descendants.value,
      ...(view.value === 'list' ? { page: currentPage.value, pageSize: pageSize.value } : {}),
      ...(view.value === 'gantt' ? { groupBy: ganttGroupBy.value } : {}),
      ...(view.value === 'gantt' && range.value ? range.value : {}),
    }),
)

const listTotalCount = computed(() => page.value?.totalCount ?? page.value?.items?.length ?? 0)
const listTotalPages = computed(() =>
  page.value?.totalPages ?? Math.max(1, Math.ceil(listTotalCount.value / pageSize.value)),
)

const statusOptions = computed<Record<string, string>>(() =>
  props.statusCounts?.length
    ? Object.fromEntries(props.statusCounts.map(item => [item.status, statusLabel(item.status, item.statusName)]))
    : statusNames,
)
const activeFilters = computed(() => {
  const labels: string[] = []
  if (status.value !== 'all') labels.push(status.value === 'open' ? '未结事项' : statusOptions.value[status.value] || status.value)
  if (props.scope !== 'all' && !descendants.value) labels.push('仅本项目')
  if (requirementFilter.value) {
    const requirement = requirementChoices.value.find(req => req.requirementId === requirementFilter.value)
    labels.push(requirementFilter.value === '__ungrouped__' ? '独立任务' : requirement?.title ?? '指定需求')
  }
  if (assignee.value) labels.push('已安排给自己')
  if (selectedTags.value.length) labels.push(selectedTags.value.map(tag => '#' + tag).join('、'))
  if (mineOnly.value) labels.push('我负责的')
  if (overdue.value) labels.push('仅逾期')
  if (needsReassignment.value) labels.push('需改派')
  return labels
})
const activeFilterCount = computed(() => activeFilters.value.length)

interface FilterDraft {
  status: string
  requirementFilter: string
  assignee: string
  selectedTags: string[]
  descendants: boolean
  mineOnly: boolean
  overdue: boolean
  needsReassignment: boolean
}

function snapshotFilters(): FilterDraft {
  return {
    status: status.value,
    requirementFilter: requirementFilter.value,
    assignee: assignee.value,
    selectedTags: [...selectedTags.value],
    descendants: descendants.value,
    mineOnly: mineOnly.value,
    overdue: overdue.value,
    needsReassignment: needsReassignment.value,
  }
}

const filterSheetOpen = ref(false)
const columnsSheetOpen = ref(false)
const viewTrigger = ref<HTMLButtonElement>()
const filterDraft = ref<FilterDraft>(snapshotFilters())
const draftTagQuery = ref('')
const draftTagSuggestions = ref<TagSuggestion[]>([])
const draftTagLoading = ref(false)
const draftTagHint = ref('')
let draftTagReqSeq = 0

async function fetchDraftTagSuggestions() {
  const req = ++draftTagReqSeq
  draftTagLoading.value = true
  try {
    const items = await readTaskTags(props.scope, {
      q: draftTagQuery.value.trim() || undefined,
      includeDescendants: props.scope === 'all' || filterDraft.value.descendants,
      limit: 30,
    })
    if (req !== draftTagReqSeq) return
    draftTagSuggestions.value = items
  } catch {
    if (req === draftTagReqSeq) draftTagSuggestions.value = []
  } finally {
    if (req === draftTagReqSeq) draftTagLoading.value = false
  }
}

function openFilterSheet() {
  viewMenuOpen.value = false
  filterDraft.value = snapshotFilters()
  draftTagQuery.value = ''
  draftTagHint.value = ''
  filterSheetOpen.value = true
  void ensureRequirementChoices()
}

function closeFilterSheet() {
  filterSheetOpen.value = false
}

function resetFilterDraft() {
  filterDraft.value = {
    status: 'all',
    requirementFilter: '',
    assignee: '',
    selectedTags: [],
    descendants: true,
    mineOnly: false,
    overdue: false,
    needsReassignment: false,
  }
  draftTagQuery.value = ''
  draftTagHint.value = ''
}

function applyFilterDraft() {
  const d = filterDraft.value
  status.value = d.status
  requirementFilter.value = d.requirementFilter
  assignee.value = d.assignee
  selectedTags.value = [...d.selectedTags]
  descendants.value = d.descendants
  mineOnly.value = d.mineOnly
  overdue.value = d.overdue
  needsReassignment.value = d.needsReassignment
  filterSheetOpen.value = false
}

function clearFilters(nextStatus = 'all') {
  resetFilterDraft()
  filterDraft.value.status = nextStatus
  applyFilterDraft()
  keyword.value = ''
  q.value = ''
}

function showStatus(nextStatus: string) {
  clearFilters(nextStatus)
  selectView('list')
}

defineExpose({ showStatus, reload })

function isDraftTagSelected(tag: string) {
  const key = normalizeTagKey(tag)
  return filterDraft.value.selectedTags.some(item => normalizeTagKey(item) === key)
}

function toggleDraftTag(raw: string) {
  draftTagHint.value = ''
  const clean = normalizeTagInput(raw)
  const key = normalizeTagKey(clean)
  if (!clean || !key) return
  const existingIdx = filterDraft.value.selectedTags.findIndex(item => normalizeTagKey(item) === key)
  if (existingIdx >= 0) {
    filterDraft.value.selectedTags = filterDraft.value.selectedTags.filter((_, idx) => idx !== existingIdx)
    return
  }
  if (filterDraft.value.selectedTags.length >= 5) {
    draftTagHint.value = '最多同时筛选 5 个标签。'
    return
  }
  if (Array.from(clean).length > 32 || /[\r\n,]/.test(clean)) {
    draftTagHint.value = '标签长度须为 1–32 个字符，且不能包含逗号或换行。'
    return
  }
  filterDraft.value.selectedTags = [...filterDraft.value.selectedTags, clean]
}

function submitDraftCustomTag() {
  const clean = normalizeTagInput(draftTagQuery.value)
  if (!clean) return
  toggleDraftTag(clean)
  if (!draftTagHint.value) draftTagQuery.value = ''
}

function clearDraftTags() {
  filterDraft.value.selectedTags = []
  draftTagHint.value = ''
}

function openColumnsSheet() {
  viewMenuOpen.value = false
  columnsSheetOpen.value = true
}

function closeColumnsSheet() {
  columnsSheetOpen.value = false
  if (compact.value) void nextTick(() => viewTrigger.value?.focus())
}

watch(
  [filterSheetOpen, draftTagQuery, () => filterDraft.value.descendants],
  ([open], [wasOpen], onCleanup) => {
    draftTagReqSeq++
    if (!open) {
      draftTagSuggestions.value = []
      draftTagLoading.value = false
      return
    }
    if (!wasOpen) {
      void fetchDraftTagSuggestions()
      return
    }
    const id = setTimeout(() => void fetchDraftTagSuggestions(), 180)
    onCleanup(() => clearTimeout(id))
  },
)

watch(compact, next => {
  viewMenuOpen.value = false
  if (!next) {
    columnsSheetOpen.value = false
  }
})

watch(view, next => {
  if (next !== 'list') columnsSheetOpen.value = false
})

let seq = 0
let reloadController: AbortController | null = null
let moreController: AbortController | null = null
let timer: ReturnType<typeof setTimeout> | undefined
let mounted = false
let loadedQuery = ''
let refreshedAt = 0
let paged = false

watch(keyword, (value, _, onCleanup) => {
  const id = setTimeout(() => {
    q.value = value.trim()
  }, 200)
  onCleanup(() => clearTimeout(id))
})

function schedule(next: string) {
  clearTimeout(timer)
  const remaining = Date.parse(next) - Date.now()
  if (!Number.isFinite(remaining) || remaining <= 0) return
  timer = setTimeout(() => {
    void reload()
    revision.value++
  }, Math.min(remaining + 100, 2147483647))
}

const verifiedDetail = ref<Detail>()
const formVerification = computed(() => {
  const edited = form.value?.row
  const verified = verifiedDetail.value
  return edited && verified?.taskId === edited.taskId && verified.projectId === edited.projectId
    ? verified
    : undefined
})

function permissionError() {
  emit('permission-error')
}

function denyDetail() {
  verifiedDetail.value = undefined
  if (props.detail && form.value?.row?.taskId === props.detail.taskId) form.value = null
  permissionError()
}

function isDenied(e: unknown) {
  return e instanceof ApiError && [401, 403, 404].includes(e.status)
}

async function reload(silent = false) {
  reloadController?.abort()
  reloadController = null
  moreController?.abort()
  moreController = null
  const request = ++seq
  if (props.overlayOnly) {
    loadedQuery = ''
    loading.value = false
    paging.value = false
    return
  }
  const controller = new AbortController()
  reloadController = controller
  const requestedQuery = query.value
  if (!silent) {
    page.value = null
    paged = false
  }
  error.value = ''
  loading.value = true
  paging.value = false
  clearTimeout(timer)
  try {
    const first = await api<Result>(requestedQuery, { signal: controller.signal })
    if (request !== seq || controller.signal.aborted) return
    page.value = first
    if (view.value === 'list' && typeof first.page === 'number' && first.page >= 1) {
      currentPage.value = first.page
    }
    loadedQuery = requestedQuery
    refreshedAt = Date.now()
    schedule(first.nextBusinessDayAt)
  } catch (e) {
    if (request === seq && !controller.signal.aborted && !isAbortError(e)) {
      error.value = taskError(e)
      if (isDenied(e)) {
        page.value = null
        permissionError()
      }
    }
  } finally {
    if (request === seq) {
      loading.value = false
      if (reloadController === controller) reloadController = null
    }
  }
}

// Per-meId preferences lifecycle
function applyCachedOrDefaultPreferences(targetMeId: string) {
  clearTimeout(prefsSaveTimer)
  prefsSaveTimer = undefined
  const cached = targetMeId ? getCachedTaskListPreferences(targetMeId) : undefined
  const next = cached ?? defaultTaskListPreferences()
  columns.value = next.columns
  pageSize.value = next.pageSize
}

async function loadUserPreferences(targetMeId: string) {
  const req = ++prefsSeq
  if (!targetMeId) return
  try {
    const prefs = await readTaskListPreferences()
    if (req !== prefsSeq || props.meId !== targetMeId) return
    setCachedTaskListPreferences(targetMeId, prefs)
    columns.value = prefs.columns
    if (prefs.pageSize !== pageSize.value) {
      pageSize.value = prefs.pageSize
      currentPage.value = 1
      if (view.value === 'list' && !props.overlayOnly) {
        refreshedAt = 0
        void reload()
      }
    }
  } catch {
    // Non-blocking fallback to defaults when preference endpoint is unavailable.
  }
}

function scheduleSavePreferences(nextColumns: TaskColumnPreference[], nextPageSize: TaskPageSize) {
  clearTimeout(prefsSaveTimer)
  const targetMeId = props.meId
  const saveGen = prefsSeq
  prefsSaveTimer = setTimeout(() => {
    void persistPreferences(targetMeId, saveGen, nextColumns, nextPageSize)
  }, 200)
}

async function persistPreferences(
  targetMeId: string,
  saveGen: number,
  nextColumns: TaskColumnPreference[],
  nextPageSize: TaskPageSize,
) {
  if (!targetMeId || saveGen !== prefsSeq || props.meId !== targetMeId) return
  prefsSaving.value = true
  try {
    const saved = await saveTaskListPreferences({
      columns: nextColumns.map(col => ({ key: col.key, visible: col.visible })),
      pageSize: nextPageSize,
    })
    if (saveGen !== prefsSeq || props.meId !== targetMeId) return
    columns.value = saved.columns
    pageSize.value = saved.pageSize
    setCachedTaskListPreferences(targetMeId, saved)
  } catch (e) {
    if (saveGen === prefsSeq && props.meId === targetMeId) {
      error.value = taskError(e)
    }
  } finally {
    if (saveGen === prefsSeq) prefsSaving.value = false
  }
}

function onColumnsChange(nextColumns: TaskColumnPreference[]) {
  columns.value = nextColumns
  setCachedTaskListPreferences(props.meId, {
    columns: nextColumns,
    pageSize: pageSize.value,
    updatedAt: null,
  })
  scheduleSavePreferences(nextColumns, pageSize.value)
}

async function onColumnsReset() {
  clearTimeout(prefsSaveTimer)
  prefsSaveTimer = undefined
  const targetMeId = props.meId
  const saveGen = prefsSeq
  prefsSaving.value = true
  try {
    const reset = await saveTaskListPreferences({ reset: true })
    if (saveGen !== prefsSeq || props.meId !== targetMeId) return
    const pageSizeChanged = reset.pageSize !== pageSize.value
    columns.value = reset.columns
    pageSize.value = reset.pageSize
    setCachedTaskListPreferences(targetMeId, reset)
    if (pageSizeChanged && view.value === 'list') {
      currentPage.value = 1
      refreshedAt = 0
      void reload()
    }
  } catch (e) {
    if (saveGen === prefsSeq && props.meId === targetMeId) {
      error.value = taskError(e)
    }
  } finally {
    if (saveGen === prefsSeq) prefsSaving.value = false
  }
}

function onPageChange(nextPage: number) {
  if (nextPage === currentPage.value) return
  currentPage.value = nextPage
  refreshedAt = 0
  void reload()
}

function onPageSizeChange(nextSize: TaskPageSize) {
  if (nextSize === pageSize.value) return
  pageSize.value = nextSize
  currentPage.value = 1
  setCachedTaskListPreferences(props.meId, {
    columns: columns.value,
    pageSize: nextSize,
    updatedAt: null,
  })
  clearTimeout(prefsSaveTimer)
  void persistPreferences(props.meId, prefsSeq, columns.value, nextSize)
  refreshedAt = 0
  void reload()
}

function selectView(nextView: ViewKind) {
  view.value = nextView
  viewMenuOpen.value = false
  viewMenuRoot.value?.querySelector('button')?.focus()
}

function moveInMenu(event: KeyboardEvent) {
  if (!['ArrowDown', 'ArrowUp', 'Home', 'End'].includes(event.key)) return
  event.preventDefault()
  const items = Array.from(viewMenuRoot.value?.querySelectorAll<HTMLButtonElement>('.view-menu-item') ?? [])
  const index = items.findIndex(item => item === document.activeElement)
  if (event.key === 'Home') items[0]?.focus()
  else if (event.key === 'End') items.at(-1)?.focus()
  else if (event.key === 'ArrowUp') items[index > 0 ? index - 1 : items.length - 1]?.focus()
  else items[(index + 1) % items.length]?.focus()
}

function onDocumentClick(event: MouseEvent) {
  const target = event.target as Node | null
  if (!target) return
  if (viewMenuOpen.value && viewMenuRoot.value && !viewMenuRoot.value.contains(target)) {
    viewMenuOpen.value = false
  }
}

function onDocumentKeydown(event: KeyboardEvent) {
  if (event.key === 'Escape' && viewMenuOpen.value) {
    viewMenuOpen.value = false
    event.stopPropagation()
    viewMenuRoot.value?.querySelector('button')?.focus()
  }
}

// Reset account-scoped state immediately when meId changes, then reload preferences & tasks.
watch(
  () => props.meId,
  nextMeId => {
    filterSheetOpen.value = false
    columnsSheetOpen.value = false
    applyCachedOrDefaultPreferences(nextMeId)
    form.value = null
    assignee.value = ''
    selectedTags.value = []
    notice.value = ''
    void loadUserPreferences(nextMeId)
  },
  { immediate: true },
)

// Reset scope-local filters when project scope changes.
let reqChoicesSeq = 0
let reqChoicesLoadedFor = ''
async function ensureRequirementChoices() {
  if (!props.scope || props.scope === 'all' || reqChoicesLoadedFor === props.scope) return
  const targetScope = props.scope
  const s = ++reqChoicesSeq
  try {
    const res = await listRequirements(targetScope, { status: 'all', includeDescendants: true, page: 1, pageSize: 100 })
    if (s === reqChoicesSeq && props.scope === targetScope) {
      requirementChoices.value = res.items
      reqChoicesLoadedFor = targetScope
    }
  } catch {
    if (s === reqChoicesSeq) requirementChoices.value = []
  }
}

watch(
  () => props.scope,
  () => {
    filterSheetOpen.value = false
    columnsSheetOpen.value = false
    form.value = null
    assignee.value = ''
    requirementFilter.value = ''
    requirementChoices.value = []
    reqChoicesSeq++
    reqChoicesLoadedFor = ''
    selectedTags.value = []
    draftTagReqSeq++
    draftTagSuggestions.value = []
    notice.value = ''
  },
)

// Any scope/account/filter/view change resets list page to 1 and runs a single fetch.
watch(
  filterSignature,
  () => {
    currentPage.value = 1
    refreshedAt = 0
    void reload()
  },
  { immediate: true },
)

watch(
  () => props.permissionRevision,
  () => {
    revision.value++
    filterSheetOpen.value = false
    requirementChoices.value = []
    reqChoicesLoadedFor = ''
    reqChoicesSeq++
    page.value = null
    seq++
    void reload()
  },
)

watch(
  () => props.overlayOnly,
  hidden => {
    if (hidden) {
      filterSheetOpen.value = false
      viewMenuOpen.value = false
      columnsSheetOpen.value = false
      reloadController?.abort()
      reloadController = null
      moreController?.abort()
      moreController = null
      seq++
      loading.value = false
      paging.value = false
      return
    }
    if (!page.value || loadedQuery !== query.value) void reload()
    else regain()
  },
)

watch(
  () => props.writableProjects,
  () => {
    const open = form.value
    if (open?.row && !writableIds.value.includes(open.row.projectId)) form.value = null
    if (open?.mode === 'create' && !writableIds.value.length) closeForm()
  },
)

watch(
  () => props.sourceDocument,
  source => {
    if (source) form.value = { mode: 'create', source }
    else if (form.value?.source) form.value = null
  },
  { immediate: true },
)

function open(row: TaskKey) {
  emit('open-task', row.projectId, row.taskId)
}

function operate(mode: Mode, row: Row | Detail, target?: Status) {
  form.value = { mode, row, target }
}

function closeForm() {
  const fromDocument = form.value?.source
  form.value = null
  if (fromDocument) emit('close-create')
}

function saved(key: TaskKey) {
  const create = form.value?.mode === 'create'
  closeForm()
  revision.value++
  emit('tasks-changed')
  void reload()
  if (create) open(key)
}

function release(projectId: string, releaseId: string, resultId?: string) {
  emit('open-release', projectId, releaseId, resultId)
}

function moveRange(nextUnit: 'week' | 'month', movement: 'switch' | 'previous' | 'next' | 'today') {
  if (!page.value) return
  const today = page.value.businessDate
  const from = page.value.from ?? today
  const anchor =
    movement === 'today' || (movement === 'switch' && from <= today && today <= (page.value.to ?? today))
      ? today
      : from
  unit.value = nextUnit
  range.value = windowFor(anchor, nextUnit, movement === 'previous' ? -1 : movement === 'next' ? 1 : 0)
}

const mergeRows = (before: Row[], after: Row[]) => {
  const seen = new Set(before.map(r => r.taskId))
  return [...before, ...after.filter(r => !seen.has(r.taskId))]
}

async function more(bucket?: Status) {
  const current = page.value
  if (!current || paging.value) return
  const previous = bucket ? current.buckets?.find(b => b.status === bucket) : undefined
  const cursor = bucket ? previous?.nextCursor : current.nextCursor
  if (!cursor) return
  const request = seq
  moreController?.abort()
  const controller = new AbortController()
  moreController = controller
  error.value = ''
  paging.value = true
  try {
    const result = await api<Result>(
      query.value + '&' + new URLSearchParams({ cursor, ...(bucket ? { bucketStatus: bucket } : {}) }),
      { signal: controller.signal },
    )
    if (request !== seq || controller.signal.aborted) return
    if (bucket && previous) {
      const updated = result.buckets?.find(b => b.status === bucket)
      if (updated) {
        current.buckets = current.buckets?.map(b =>
          b.status === bucket ? { ...updated, items: mergeRows(b.items, updated.items) } : b,
        )
      }
    } else if (view.value === 'gantt' && ganttGroupBy.value === 'assignee') {
      const existing = current.groups || []
      const seen = new Set(existing.map(g => g.assigneeId))
      current.groups = [...existing, ...(result.groups || []).filter(g => !seen.has(g.assigneeId))]
      current.nextCursor = result.nextCursor
      current.totalCount = result.totalCount
      current.assigneeCount = result.assigneeCount
    } else {
      current.items = mergeRows(current.items || [], result.items || [])
      current.nextCursor = result.nextCursor
      current.totalCount = result.totalCount
    }
    paged = true
    current.businessDate = result.businessDate
    current.canCreateTask = result.canCreateTask
    schedule(result.nextBusinessDayAt)
  } catch (e) {
    if (request !== seq || controller.signal.aborted || isAbortError(e)) return
    if (isDenied(e)) {
      page.value = null
      permissionError()
    }
    if (e instanceof ApiError && (e as ApiError & { error?: string }).error === 'cursor_expired') {
      notice.value = '日期已变更，已重新读取任务。'
      await reload()
    } else {
      error.value = taskError(e)
    }
  } finally {
    if (request === seq) {
      paging.value = false
      if (moreController === controller) moreController = null
    }
  }
}

function regain() {
  if (!mounted || document.hidden || props.overlayOnly || props.detail || form.value || paged || loading.value || paging.value) return
  if (!page.value || Date.now() - refreshedAt >= 30_000) void reload(true)
}

let unsubscribeSession: (() => void) | undefined

onMounted(() => {
  mounted = true
  window.addEventListener('online', regain)
  window.addEventListener('focus', regain)
  document.addEventListener('click', onDocumentClick)
  document.addEventListener('keydown', onDocumentKeydown)
  unsubscribeSession = onSessionExpired(() => {
    prefsSeq++
    clearTaskListPreferencesCache()
    applyCachedOrDefaultPreferences('')
  })
})

onUnmounted(() => {
  mounted = false
  seq++
  prefsSeq++
  reloadController?.abort()
  reloadController = null
  moreController?.abort()
  moreController = null
  clearTimeout(timer)
  clearTimeout(prefsSaveTimer)
  unsubscribeSession?.()
  window.removeEventListener('online', regain)
  window.removeEventListener('focus', regain)
  document.removeEventListener('click', onDocumentClick)
  document.removeEventListener('keydown', onDocumentKeydown)
})
</script>

<template>
  <section class="task-panel" :class="{ 'is-compact': compact }" aria-label="任务追踪">
    <template v-if="!overlayOnly">
      <div class="task-toolbar" :class="{ 'is-compact-bar': compact }" role="toolbar" aria-label="任务筛选与视图工具栏">
        <TaskCreateButton v-if="createAllowed" label="新建任务" @click="form = { mode: 'create' }" />
        <div v-if="compact" ref="viewMenuRoot" class="view-switcher"
          @keydown="viewMenuOpen && moveInMenu($event)"
          @focusout="!viewMenuRoot?.contains($event.relatedTarget as Node) && (viewMenuOpen = false)">
          <button ref="viewTrigger" type="button" class="view-trigger" :aria-expanded="viewMenuOpen" aria-haspopup="menu"
            @click="viewMenuOpen = !viewMenuOpen">
            <UiIcon :name="viewIcons[view]" :size="16" />
            {{ views[view] }}
            <UiIcon name="down" :size="13" />
          </button>
          <div v-if="viewMenuOpen" class="view-menu" role="menu" aria-label="任务视图">
            <button v-for="(name, key) in views" :key="key" type="button" role="menuitemradio"
              class="view-menu-item" :aria-checked="view === key" @click="selectView(key)">
              <UiIcon :name="viewIcons[key]" :size="17" />
              {{ name }}
              <UiIcon v-if="view === key" class="view-check" name="check" :size="16" />
            </button>
            <button v-if="view === 'list'" type="button" role="menuitem"
              class="view-menu-item view-menu-columns-item" @click="openColumnsSheet">
              <UiIcon name="settings" :size="17" /> 列设置
            </button>
          </div>
        </div>
        <div v-else class="view-segment" role="group" aria-label="任务布局">
          <button v-for="(name, key) in views" :key="key" type="button"
            :aria-pressed="view === key" @click="selectView(key)">
            <UiIcon :name="viewIcons[key]" :size="16" /> {{ name }}
          </button>
        </div>
        <div class="task-controls">
          <div class="toolbar-search">
            <UiIcon name="search" :size="16" />
            <input v-model="keyword" type="search" aria-label="标题关键词" placeholder="搜索任务" />
          </div>
          <button type="button" class="filter-sheet-trigger"
            :class="{ active: activeFilterCount || filterSheetOpen }"
            :aria-expanded="filterSheetOpen" aria-haspopup="dialog" @click="openFilterSheet">
            <UiIcon name="filter" :size="16" />
            <span>{{ activeFilterCount > 0 ? `筛选 · ${activeFilterCount}` : '筛选' }}</span>
          </button>
          <TaskColumnsPopover v-if="view === 'list' && !compact"
            :columns="columns" :saving="prefsSaving" @change="onColumnsChange" @reset="onColumnsReset" />
        </div>
      </div>
      <div v-if="activeFilterCount" class="active-filters">
        <span v-for="(label, index) in activeFilters" :key="index">{{ label }}</span>
        <button type="button" class="text-button" @click="clearFilters()">
          <UiIcon name="close" :size="15" /> 清除筛选
        </button>
      </div>

      <p v-if="notice" class="panel-notice" role="status">{{ notice }}</p>
      <p v-if="error" class="panel-error" role="alert">
        {{ error }}
        <button v-if="!page" type="button" class="text-button" @click="reload()">重试读取</button>
      </p>
      <p v-if="loading && !page" class="empty" role="status">正在读取任务…</p>

      <template v-if="page">
        <TaskStatusBoard
          v-if="view === 'status'"
          :buckets="page.buckets || []"
          :scope="scope" :me-id="meId"
          :writable-project-ids="writableIds"
          :busy="paging"
          :mixed-workflows="page.bucketMode === 'category'"
          @open="open"
          @transition="(row, target) => operate('transition', row, target)"
          @more="more"
        />
        <TaskGanttView
          v-else-if="view === 'gantt' && page.from && page.to"
          :rows="page.items || []"
          :groups="page.groups || []"
          :scope="scope" :me-id="meId"
          :group-by="ganttGroupBy"
          :from="page.from"
          :to="page.to"
          :unit="unit"
          :total="page.totalCount || 0"
          :assignee-count="page.assigneeCount"
          :business-date="page.businessDate"
          @open="open"
          @range="moveRange"
          @update:group-by="ganttGroupBy = $event"
        />
        <template v-else-if="view === 'list'">
          <TaskListView
            v-if="page.items?.length"
            :rows="page.items"
            :scope="scope" :me-id="meId"
            :writable-project-ids="writableIds"
            @transition="row => operate('transition', row)"
            :columns="columns"
            @open="open"
            @open-requirement="(p, r) => emit('open-requirement', p, r)"
          />
          <div v-else class="empty">
            <UiIcon name="tasks" :size="30" />
            <template v-if="activeFilterCount || q">
              <p>未找到符合条件的任务</p>
              <button v-if="!activeFilterCount" type="button" class="secondary-button" @click="clearFilters()">清除筛选</button>
            </template>
            <p v-else>{{ scope === 'all' ? '还没有任务' : '这个项目还没有任务' }}</p>
          </div>
          <TaskPaginationBar
            v-if="listTotalCount > 0"
            :total-count="listTotalCount"
            :page="currentPage"
            :page-size="pageSize"
            :total-pages="listTotalPages"
            :busy="loading"
            @update:page="onPageChange"
            @update:page-size="onPageSizeChange"
          />
        </template>

        <button
          v-if="view === 'gantt' && page.nextCursor"
          type="button"
          class="secondary-button more"
          :disabled="paging"
          @click="more()"
        >
          {{ paging ? '正在读取…' : ganttGroupBy === 'assignee' ? '加载更多负责人' : '加载更多任务' }}
        </button>
      </template>

      <component :is="compact ? BottomSheet : ElDialog" v-if="filterSheetOpen"
        title="筛选任务"
        v-bind="compact
          ? { open: true, snap: 'half', expandable: true }
          : { modelValue: true, alignCenter: true, appendToBody: true, width: 'min(92vw, 460px)', class: 'app-scroll-dialog' }"
        @close="closeFilterSheet">
        <div class="filter-sheet-form" :class="{ 'is-compact': compact }">
          <label class="filter-sheet-field">
            <span class="filter-sheet-label">状态</span>
            <select
              v-model="filterDraft.status"
              class="filter-select sheet-select"
              :class="{ active: filterDraft.status !== 'all' }"
              aria-label="筛选状态"
            >
              <option value="open">未结事项</option>
              <option value="all">全部状态</option>
              <option v-for="(s, k) in statusOptions" :key="k" :value="k">{{ s }}</option>
            </select>
          </label>

          <label v-if="scope !== 'all' || requirementChoices.length" class="filter-sheet-field">
            <span class="filter-sheet-label">需求</span>
            <select
              v-model="filterDraft.requirementFilter"
              class="filter-select sheet-select"
              :class="{ active: filterDraft.requirementFilter !== '' }"
              aria-label="筛选需求"
              @focus="ensureRequirementChoices"
            >
              <option value="">全部需求</option>
              <option value="__ungrouped__">未归属</option>
              <option v-for="req in requirementChoices" :key="req.requirementId" :value="req.requirementId">
                {{ req.title }}
              </option>
            </select>
          </label>

          <div class="filter-sheet-field">
            <span class="filter-sheet-label">负责人</span>
            <select v-model="filterDraft.assignee" aria-label="按安排筛选" class="filter-select"><option value="">全部安排</option><option :value="meId">已安排给自己</option></select>
          </div>

          <div class="filter-sheet-field">
            <span class="filter-sheet-label">快捷筛选</span>
            <div class="sheet-quick-toggles" role="group" aria-label="快捷筛选">
              <button
                v-if="scope !== 'all'"
                type="button"
                class="toggle-pill"
                :aria-pressed="filterDraft.descendants"
                @click="filterDraft.descendants = !filterDraft.descendants"
              >
                含子项目
              </button>
              <button
                type="button"
                class="toggle-pill"
                :aria-pressed="filterDraft.mineOnly"
                @click="filterDraft.mineOnly = !filterDraft.mineOnly"
              >
                我负责的
              </button>
              <button
                type="button"
                class="toggle-pill"
                :aria-pressed="filterDraft.overdue"
                @click="filterDraft.overdue = !filterDraft.overdue"
              >
                仅逾期
              </button>
              <button
                type="button"
                class="toggle-pill"
                :aria-pressed="filterDraft.needsReassignment"
                @click="filterDraft.needsReassignment = !filterDraft.needsReassignment"
              >
                需改派
              </button>
            </div>
          </div>

          <div class="filter-sheet-field">
            <div class="filter-sheet-label-row">
              <span class="filter-sheet-label">标签</span>
              <button
                v-if="filterDraft.selectedTags.length"
                type="button"
                class="tag-clear-btn"
                @click="clearDraftTags"
              >
                清除标签
              </button>
            </div>
            <div class="tag-popover-search">
              <input
                v-model="draftTagQuery"
                type="search"
                aria-label="搜索或输入标签"
                placeholder="搜索或输入标签回车…"
                @keydown.enter.prevent="submitDraftCustomTag"
              />
            </div>
            <div v-if="filterDraft.selectedTags.length" class="tag-selected-list">
              <button
                v-for="tag in filterDraft.selectedTags"
                :key="tag"
                type="button"
                class="tag-selected-chip"
                @click="toggleDraftTag(tag)"
              >
                <span># {{ tag }}</span>
                <span aria-hidden="true">×</span>
              </button>
            </div>
            <p v-if="draftTagHint" class="tag-hint" role="alert">{{ draftTagHint }}</p>
            <p v-if="draftTagLoading" class="tag-empty">正在读取标签…</p>
            <ul v-else-if="draftTagSuggestions.length" class="tag-option-list sheet-tag-list">
              <li v-for="item in draftTagSuggestions" :key="item.tag">
                <button
                  type="button"
                  class="tag-option-btn"
                  :class="{ selected: isDraftTagSelected(item.tag) }"
                  :aria-pressed="isDraftTagSelected(item.tag)"
                  @click="toggleDraftTag(item.tag)"
                >
                  <span class="tag-option-name"># {{ item.tag }}</span>
                  <span class="tag-option-count">{{ item.count }}</span>
                </button>
              </li>
            </ul>
            <p v-else class="tag-empty">暂无匹配标签</p>
          </div>
        </div>

        <template #footer>
          <button v-if="!compact" type="button" class="secondary-button sheet-footer-btn" @click="closeFilterSheet">取消</button>
          <button type="button" class="secondary-button sheet-footer-btn" @click="resetFilterDraft">
            重置
          </button>
          <button type="button" class="primary-button sheet-footer-btn sheet-apply-btn" @click="applyFilterDraft">
            应用筛选
          </button>
        </template>
      </component>

      <BottomSheet
        :open="columnsSheetOpen"
        title="自定义显示列"
        snap="auto"
        @close="closeColumnsSheet"
      >
        <TaskColumnsPopover
          inline
          :columns="columns"
          :saving="prefsSaving"
          @change="onColumnsChange"
          @reset="onColumnsReset"
        />
      </BottomSheet>
    </template>

    <TaskDetailDialog
      v-if="detail"
      :visible="!form"
      :task-key="detail"
      :me-id="meId"
      :revision="revision + (detailRevision ?? 0)"
      :verification="taskVerification"
      @action="operate"
      @open-release="release"
      @open-requirement="(p, r) => emit('open-requirement', p, r)"
      @close="emit('close-task')"
      @verified="verifiedDetail = $event"
      @denied="denyDetail"
    />
    <TaskFormDialog
      v-if="form"
      :mode="form.mode"
      :task="form.row"
      :suggested-transition="form.target"
      :verified-detail="formVerification"
      :scope="scope"
      :source="form.source"
      :projects="writableProjects"
      :me-id="meId"
      @saved="saved"
      @close="closeForm"
      @denied="permissionError"
    />
  </section>
</template>

<style scoped>
.task-panel { min-width: 0; container-type: inline-size; }
.task-toolbar, .task-controls, .view-segment, .toolbar-search, .active-filters,
.view-trigger, .filter-sheet-trigger, .view-segment button, .view-menu-item, .active-filters button {
  display: flex;
  align-items: center;
  gap: 6px;
}
.task-toolbar { gap: 12px; margin-bottom: 18px; }
.task-controls { margin-left: auto; gap: 10px; min-width: 0; }
.view-segment {
  flex: none;
  padding: 3px;
  gap: 2px;
  background: var(--canvas);
  border-radius: 8px;
}
.view-trigger, .view-segment button, .view-menu-item, .filter-sheet-trigger {
  flex: none;
  border: 0;
  border-radius: var(--control-radius);
  min-height: 28px;
  padding: 0 10px;
  background: transparent;
  color: var(--task-quiet, #5a6572);
  white-space: nowrap;
}
.view-segment button:hover, .view-menu-item:hover, .filter-sheet-trigger:hover {
  color: var(--ink);
  background: var(--line-soft);
}
.view-segment button[aria-pressed="true"] {
  background: var(--surface);
  color: var(--accent);
  font-weight: 650;
  box-shadow: 0 1px 3px #16181d24;
}
.toolbar-search {
  border-radius: var(--control-radius);
  color: var(--task-quiet, #5a6572);
  min-width: 0;
  width: 204px;
  position: relative;
}
.toolbar-search svg { position: absolute; left: 10px; pointer-events: none; }
.toolbar-search input {
  width: 100%;
  min-width: 0;
  min-height: 34px;
  padding: 0 6px 0 33px;
  border-color: var(--control-edge, #758781);
  font-size: 13px;
}
.toolbar-search input::placeholder { color: var(--task-quiet, #5a6572); }
.filter-sheet-trigger {
  border: 1px solid var(--control-border);
  color: var(--ink-2);
  min-height: 34px;
  padding: 0 10px;
}
.filter-sheet-trigger.active, .view-menu-item[aria-checked="true"], .toggle-pill[aria-pressed="true"],
.tag-option-btn.selected, .tag-selected-chip, .active-filters span {
  background: var(--accent-soft);
  color: var(--accent);
  font-weight: 600;
}
.active-filters { flex-wrap: wrap; gap: 8px; margin: -6px 0 12px; }
.active-filters span { max-width: 100%; overflow-wrap: anywhere; font-size: 12px; font-weight: 500; padding: 3px 7px; border-radius: 5px; }
.active-filters button { font-size: 12px; padding: 0 6px; min-height: 28px; }
.view-switcher { position: relative; }
.view-menu {
  position: absolute;
  top: calc(100% + 4px);
  left: 0;
  z-index: 5;
  min-width: 152px;
  padding: 4px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--surface);
  box-shadow: var(--refined-shadow-pop);
  display: grid;
  gap: 2px;
}
.view-check { margin-left: auto; }
.panel-notice, .panel-error {
  margin: 0 0 12px;
  padding: 8px 12px;
  background: var(--accent-wash);
  color: var(--accent);
  border-radius: var(--control-radius);
}
.panel-error { background: #fbeceb; color: #8c2424; }
.empty {
  display: grid;
  place-items: center;
  justify-content: center;
  gap: 10px;
  padding-block: clamp(32px, 10dvh, 96px);
  color: var(--muted);
}
.empty p { margin: 0; color: var(--ink-2); }
.more { margin-top: 12px; }
.filter-sheet-form, .filter-sheet-field, .tag-option-list {
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: 14px;
  margin: 0;
}
.filter-sheet-field { gap: 6px; }
.filter-sheet-label-row, .sheet-quick-toggles, .tag-selected-list, .tag-option-btn {
  display: flex;
  gap: 6px;
  align-items: center;
}
.sheet-quick-toggles, .tag-selected-list { flex-wrap: wrap; }
.filter-sheet-label-row, .tag-option-btn { justify-content: space-between; }
.filter-sheet-label { font-size: 13px; color: var(--ink-2); font-weight: 600; }
.filter-sheet-form :is(input, select) { width: 100%; min-height: 34px; border-color: var(--control-edge, #758781); }
.toggle-pill, .tag-clear-btn, .tag-option-btn, .tag-selected-chip {
  padding: 4px 9px;
  border-radius: var(--control-radius);
  border: 0;
  background: transparent;
  color: var(--ink-2);
  text-align: left;
  min-height: 30px;
}
.toggle-pill { border: 1px solid var(--control-border); }
.tag-clear-btn { color: var(--accent); }
.tag-option-btn { width: 100%; overflow-wrap: anywhere; }
.tag-option-btn:hover, .toggle-pill:hover { background: var(--canvas); }
.tag-option-list { list-style: none; padding: 0; gap: 2px; max-height: 180px; overflow-y: auto; }
.tag-selected-chip { overflow-wrap: anywhere; }
.tag-empty, .tag-hint { margin: 0; color: var(--muted); font-size: 12px; }
.tag-hint { color: var(--danger); }
.sheet-footer-btn + .sheet-footer-btn { margin-left: 8px; }
.sheet-apply-btn { flex: 1; }
.task-panel.is-compact .task-toolbar { gap: 8px; margin-bottom: 10px; }
.is-compact .task-controls { flex: 1; gap: 8px; }
.is-compact .toolbar-search { width: auto; flex: 1; }
.is-compact :is(.view-trigger, .view-menu-item, .filter-sheet-trigger, .active-filters button, .more) {
  min-height: var(--tap-min, 44px);
  font-size: 14px;
}
.is-compact .view-trigger { padding-inline: 4px; gap: 3px; color: var(--ink); }
.is-compact .filter-sheet-trigger { padding-inline: 7px; gap: 3px; }
.is-compact .toolbar-search input, .filter-sheet-form.is-compact :is(input, select) {
  min-height: var(--tap-min, 44px);
  font-size: var(--mobile-font-body, 16px);
}
.filter-sheet-form.is-compact button, .filter-sheet-form.is-compact .tag-selected-chip {
  min-height: var(--tap-min, 44px);
  font-size: var(--mobile-font-support, 14px);
}
@container (max-width: 580px) {
  .task-panel:not(.is-compact) .task-toolbar { flex-wrap: wrap; }
  .task-panel:not(.is-compact) .task-controls { width: 100%; }
  .task-panel:not(.is-compact) .toolbar-search { flex: 1; }
}
@container (max-width: 315px) {
  .view-trigger svg:first-child, .filter-sheet-trigger svg { display: none; }
  .is-compact .toolbar-search input { padding-left: 28px; }
  .toolbar-search svg { left: 6px; }
}
</style>
