<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { api, ApiError, onSessionExpired } from '../api'
import BottomSheet from '../mobile/BottomSheet.vue'
import { layoutState } from '../mobile/layout'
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

const views = { list: '列表', status: '按状态分桶', gantt: '甘特图' } as const
type ViewKind = keyof typeof views

const compact = computed(() => layoutState.level === 'compact')
const view = ref<ViewKind>('list')
const viewMenuOpen = ref(false)
const viewMenuRoot = ref<HTMLElement>()

const mineOnly = ref(false)
const status = ref('open')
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
const tagPopoverOpen = ref(false)
const tagPopoverRoot = ref<HTMLElement>()
const tagQuery = ref('')
const tagSuggestions = ref<TagSuggestion[]>([])
const tagLoading = ref(false)
const tagHint = ref('')
let tagReqSeq = 0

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
const form = ref<{ mode: Mode; row?: Row | Detail; source?: SourceDoc } | null>(null)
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

const tagButtonLabel = computed(() => {
  if (!selectedTags.value.length) return '标签：全部'
  if (selectedTags.value.length === 1) return `标签：#${selectedTags.value[0]}`
  return `标签：${selectedTags.value.length} 项`
})

const activeFilterCount = computed(() => {
  let count = 0
  if (status.value !== 'all') count++
  if (props.scope !== 'all' && descendants.value) count++
  if (requirementFilter.value) count++
  if (assignee.value) count++
  if (selectedTags.value.length > 0) count++
  if (mineOnly.value) count++
  if (overdue.value) count++
  if (needsReassignment.value) count++
  return count
})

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
  void fetchDraftTagSuggestions()
}

function closeFilterSheet() {
  filterSheetOpen.value = false
}

function resetFilterDraft() {
  filterDraft.value = {
    status: 'open',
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

watch(
  [draftTagQuery, () => filterDraft.value.descendants],
  (_, __, onCleanup) => {
    if (!filterSheetOpen.value) return
    const id = setTimeout(() => {
      void fetchDraftTagSuggestions()
    }, 180)
    onCleanup(() => clearTimeout(id))
  },
)

watch(compact, next => {
  if (!next) {
    filterSheetOpen.value = false
    columnsSheetOpen.value = false
  }
})

watch(view, next => {
  if (next !== 'list') columnsSheetOpen.value = false
})

let seq = 0
let timer: ReturnType<typeof setTimeout> | undefined
let mounted = false
let loadedQuery = ''
let refreshedAt = 0
let paged = false

watch(keyword, (value, _, onCleanup) => {
  const id = setTimeout(() => {
    q.value = value.trim()
  }, 220)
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
  const request = ++seq
  if (props.overlayOnly) {
    loadedQuery = ''
    loading.value = false
    paging.value = false
    return
  }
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
    const first = await api<Result>(requestedQuery)
    if (request !== seq) return
    page.value = first
    if (view.value === 'list' && typeof first.page === 'number' && first.page >= 1) {
      currentPage.value = first.page
    }
    loadedQuery = requestedQuery
    refreshedAt = Date.now()
    schedule(first.nextBusinessDayAt)
  } catch (e) {
    if (request === seq) {
      error.value = taskError(e)
      if (isDenied(e)) {
        page.value = null
        permissionError()
      }
    }
  } finally {
    if (request === seq) loading.value = false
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

// Tag filter interactions
async function fetchTagSuggestions() {
  const req = ++tagReqSeq
  tagLoading.value = true
  try {
    const items = await readTaskTags(props.scope, {
      q: tagQuery.value.trim() || undefined,
      includeDescendants: props.scope === 'all' || descendants.value,
      limit: 30,
    })
    if (req !== tagReqSeq) return
    tagSuggestions.value = items
  } catch {
    if (req === tagReqSeq) tagSuggestions.value = []
  } finally {
    if (req === tagReqSeq) tagLoading.value = false
  }
}

function toggleTagPopover() {
  tagPopoverOpen.value = !tagPopoverOpen.value
  tagHint.value = ''
  if (tagPopoverOpen.value) {
    void fetchTagSuggestions()
  }
}

watch(tagQuery, (_, __, onCleanup) => {
  if (!tagPopoverOpen.value) return
  const id = setTimeout(() => {
    void fetchTagSuggestions()
  }, 180)
  onCleanup(() => clearTimeout(id))
})

function isTagSelected(tag: string) {
  const key = normalizeTagKey(tag)
  return selectedTags.value.some(item => normalizeTagKey(item) === key)
}

function toggleTag(raw: string) {
  tagHint.value = ''
  const clean = normalizeTagInput(raw)
  const key = normalizeTagKey(clean)
  if (!clean || !key) return
  const existingIdx = selectedTags.value.findIndex(item => normalizeTagKey(item) === key)
  if (existingIdx >= 0) {
    selectedTags.value = selectedTags.value.filter((_, idx) => idx !== existingIdx)
    return
  }
  if (selectedTags.value.length >= 5) {
    tagHint.value = '最多同时筛选 5 个标签。'
    return
  }
  if (Array.from(clean).length > 32 || /[\r\n,]/.test(clean)) {
    tagHint.value = '标签长度须为 1–32 个字符，且不能包含逗号或换行。'
    return
  }
  selectedTags.value = [...selectedTags.value, clean]
}

function submitCustomTag() {
  const clean = normalizeTagInput(tagQuery.value)
  if (!clean) return
  toggleTag(clean)
  if (!tagHint.value) tagQuery.value = ''
}

function clearTags() {
  selectedTags.value = []
  tagHint.value = ''
}

function selectView(nextView: ViewKind) {
  view.value = nextView
  viewMenuOpen.value = false
}

function onDocumentClick(event: MouseEvent) {
  const target = event.target as Node | null
  if (!target) return
  if (viewMenuOpen.value && viewMenuRoot.value && !viewMenuRoot.value.contains(target)) {
    viewMenuOpen.value = false
  }
  if (tagPopoverOpen.value && tagPopoverRoot.value && !tagPopoverRoot.value.contains(target)) {
    tagPopoverOpen.value = false
  }
}

function onDocumentKeydown(event: KeyboardEvent) {
  if (event.key === 'Escape') {
    if (viewMenuOpen.value) {
      viewMenuOpen.value = false
      event.stopPropagation()
    } else if (tagPopoverOpen.value) {
      tagPopoverOpen.value = false
      event.stopPropagation()
    }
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
    reqChoicesLoadedFor = ''
    selectedTags.value = []
    tagSuggestions.value = []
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
    page.value = null
    seq++
    void reload()
  },
)

watch(
  () => props.overlayOnly,
  hidden => {
    if (hidden) return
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

function operate(mode: Mode, row: Row | Detail) {
  form.value = { mode, row }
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
  error.value = ''
  paging.value = true
  try {
    const result = await api<Result>(
      query.value + '&' + new URLSearchParams({ cursor, ...(bucket ? { bucketStatus: bucket } : {}) }),
    )
    if (request !== seq) return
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
    if (request !== seq) return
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
    if (request === seq) paging.value = false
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
      <div v-if="compact" class="task-toolbar is-compact-bar" role="toolbar" aria-label="任务筛选与视图工具栏">
        <div class="compact-primary-row">
          <button
            v-if="createAllowed"
            type="button"
            class="primary-button create-btn"
            @click="form = { mode: 'create' }"
          >
            新建任务
          </button>

          <button
            type="button"
            class="filter-pill-btn filter-sheet-trigger"
            :class="{ active: activeFilterCount > 0 || filterSheetOpen }"
            :aria-expanded="filterSheetOpen"
            aria-haspopup="dialog"
            @click="openFilterSheet"
          >
            <span>{{ activeFilterCount > 0 ? `筛选 · ${activeFilterCount}` : '筛选' }}</span>
          </button>

          <div ref="viewMenuRoot" class="view-switcher">
            <button
              type="button"
              class="filter-pill-btn view-trigger"
              :class="{ active: viewMenuOpen }"
              :aria-expanded="viewMenuOpen"
              aria-haspopup="menu"
              @click="viewMenuOpen = !viewMenuOpen"
            >
              <span>视图 · {{ views[view] }}</span>
              <span class="caret" aria-hidden="true">▾</span>
            </button>

            <div v-if="viewMenuOpen" class="view-menu" role="menu" aria-label="任务视图">
              <button
                v-for="(name, key) in views"
                :key="key"
                type="button"
                role="menuitemradio"
                class="view-menu-item"
                :class="{ active: view === key }"
                :aria-checked="view === key"
                @click="selectView(key)"
              >
                <span>{{ name }}</span>
                <span v-if="view === key" class="view-check" aria-hidden="true">✓</span>
              </button>
              <template v-if="view === 'list'">
                <div class="view-menu-divider" role="separator" />
                <button
                  type="button"
                  role="menuitem"
                  class="view-menu-item view-menu-columns-item"
                  @click="openColumnsSheet"
                >
                  <span>列设置</span>
                </button>
              </template>
            </div>
          </div>
        </div>

        <div class="compact-search-row">
          <div class="toolbar-search">
            <svg class="search-icon" viewBox="0 0 16 16" fill="none" aria-hidden="true">
              <circle cx="7.2" cy="7.2" r="4.8" stroke="currentColor" stroke-width="1.4" />
              <path d="M10.9 10.9L13.8 13.8" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" />
            </svg>
            <input
              v-model="keyword"
              type="search"
              aria-label="标题关键词"
              placeholder="搜索任务标题…"
            />
          </div>
        </div>
      </div>

      <div v-else class="task-toolbar" role="toolbar" aria-label="任务筛选与视图工具栏">
        <div class="toolbar-left">
          <button
            v-if="createAllowed"
            type="button"
            class="primary-button create-btn"
            @click="form = { mode: 'create' }"
          >
            新建任务
          </button>

          <select
            v-model="status"
            class="filter-select"
            :class="{ active: status !== 'all' }"
            aria-label="状态"
          >
            <option value="open">状态：未结事项</option>
            <option value="all">状态：全部状态</option>
            <option v-for="(s, k) in statusNames" :key="k" :value="k">状态：{{ s }}</option>
          </select>

          <select
            v-if="scope !== 'all' || requirementChoices.length"
            v-model="requirementFilter"
            class="filter-select"
            :class="{ active: requirementFilter !== '' }"
            aria-label="按需求筛选"
            @focus="ensureRequirementChoices"
            @mousedown="ensureRequirementChoices"
          >
            <option value="">需求：全部</option>
            <option value="__ungrouped__">需求：未归属</option>
            <option v-for="req in requirementChoices" :key="req.requirementId" :value="req.requirementId">
              需求：{{ req.title }}
            </option>
          </select>

          <select v-model="assignee" aria-label="按安排筛选" class="filter-select"><option value="">全部安排</option><option :value="meId">已安排给自己</option></select>

          <div ref="tagPopoverRoot" class="tag-filter-wrap">
            <button
              type="button"
              class="filter-pill-btn"
              :class="{ active: selectedTags.length > 0 || tagPopoverOpen }"
              :aria-expanded="tagPopoverOpen"
              aria-haspopup="dialog"
              @click="toggleTagPopover"
            >
              <span>{{ tagButtonLabel }}</span>
              <span class="caret" aria-hidden="true">▾</span>
            </button>

            <div
              v-if="tagPopoverOpen"
              class="tag-popover"
              role="dialog"
              aria-label="按标签筛选"
            >
              <div class="tag-popover-search">
                <input
                  v-model="tagQuery"
                  type="search"
                  aria-label="搜索或输入标签"
                  placeholder="搜索或输入标签回车…"
                  @keydown.enter.prevent="submitCustomTag"
                />
                <button
                  v-if="selectedTags.length"
                  type="button"
                  class="tag-clear-btn"
                  @click="clearTags"
                >
                  清除
                </button>
              </div>

              <div v-if="selectedTags.length" class="tag-selected-list">
                <button
                  v-for="tag in selectedTags"
                  :key="tag"
                  type="button"
                  class="tag-selected-chip"
                  @click="toggleTag(tag)"
                >
                  <span># {{ tag }}</span>
                  <span aria-hidden="true">×</span>
                </button>
              </div>

              <p v-if="tagHint" class="tag-hint" role="alert">{{ tagHint }}</p>

              <p v-if="tagLoading" class="tag-empty">正在读取标签…</p>
              <ul v-else-if="tagSuggestions.length" class="tag-option-list">
                <li v-for="item in tagSuggestions" :key="item.tag">
                  <button
                    type="button"
                    class="tag-option-btn"
                    :class="{ selected: isTagSelected(item.tag) }"
                    :aria-pressed="isTagSelected(item.tag)"
                    @click="toggleTag(item.tag)"
                  >
                    <span class="tag-option-name"># {{ item.tag }}</span>
                    <span class="tag-option-count">{{ item.count }}</span>
                  </button>
                </li>
              </ul>
              <p v-else class="tag-empty">暂无匹配标签</p>
            </div>
          </div>

          <div class="quick-toggles" role="group" aria-label="快捷筛选">
            <button
              v-if="scope !== 'all'"
              type="button"
              class="toggle-pill"
              :aria-pressed="descendants"
              @click="descendants = !descendants"
            >
              含子项目
            </button>
            <button
              type="button"
              class="toggle-pill"
              :aria-pressed="mineOnly"
              @click="mineOnly = !mineOnly"
            >
              我负责的
            </button>
            <button
              type="button"
              class="toggle-pill"
              :aria-pressed="overdue"
              @click="overdue = !overdue"
            >
              仅逾期
            </button>
            <button
              type="button"
              class="toggle-pill"
              :aria-pressed="needsReassignment"
              @click="needsReassignment = !needsReassignment"
            >
              需改派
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
              aria-label="标题关键词"
              placeholder="搜索任务标题…"
            />
          </div>

          <div ref="viewMenuRoot" class="view-switcher">
            <button
              type="button"
              class="filter-pill-btn view-trigger"
              :class="{ active: viewMenuOpen }"
              :aria-expanded="viewMenuOpen"
              aria-haspopup="menu"
              @click="viewMenuOpen = !viewMenuOpen"
            >
              <span>视图：{{ views[view] }}</span>
              <span class="caret" aria-hidden="true">▾</span>
            </button>

            <div v-if="viewMenuOpen" class="view-menu" role="menu" aria-label="任务视图">
              <button
                v-for="(name, key) in views"
                :key="key"
                type="button"
                role="menuitemradio"
                class="view-menu-item"
                :class="{ active: view === key }"
                :aria-checked="view === key"
                @click="selectView(key)"
              >
                <span>{{ name }}</span>
                <span v-if="view === key" class="view-check" aria-hidden="true">✓</span>
              </button>
            </div>
          </div>

          <TaskColumnsPopover
            v-if="view === 'list'"
            :columns="columns"
            :saving="prefsSaving"
            @change="onColumnsChange"
            @reset="onColumnsReset"
          />
        </div>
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
          :writable-project-ids="writableIds"
          :busy="paging"
          @open="open"
          @transition="r => operate('transition', r)"
          @more="more"
        />
        <TaskGanttView
          v-else-if="view === 'gantt' && page.from && page.to"
          :rows="page.items || []"
          :groups="page.groups || []"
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
            :columns="columns"
            @open="open"
            @open-requirement="(p, r) => emit('open-requirement', p, r)"
          />
          <p v-else class="empty">当前筛选范围内没有任务。</p>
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

      <BottomSheet
        :open="filterSheetOpen"
        title="筛选任务"
        snap="half"
        expandable
        @close="closeFilterSheet"
      >
        <div class="filter-sheet-form">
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
              <option v-for="(s, k) in statusNames" :key="k" :value="k">{{ s }}</option>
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
          <button type="button" class="secondary-button sheet-footer-btn" @click="resetFilterDraft">
            重置
          </button>
          <button type="button" class="primary-button sheet-footer-btn sheet-apply-btn" @click="applyFilterDraft">
            应用筛选
          </button>
        </template>
      </BottomSheet>

      <BottomSheet
        :open="columnsSheetOpen"
        title="自定义显示列"
        snap="auto"
        @close="columnsSheetOpen = false"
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
.task-panel {
  min-width: 0;
  display: grid;
  align-content: start;
  gap: 12px;
}

.task-toolbar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 8px;
}

.toolbar-left,
.toolbar-right,
.quick-toggles {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 5px;
}

.toolbar-right {
  margin-left: auto;
}

.create-btn {
  min-height: var(--ctrl-h, 30px);
  height: var(--ctrl-h, 30px);
  padding: 0 11px;
  font-size: var(--ctrl-font, 12.5px);
  font-weight: 600;
  white-space: nowrap;
}

.filter-select {
  min-height: var(--ctrl-h, 30px);
  height: var(--ctrl-h, 30px);
  padding: 0 24px 0 8px;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background-color: var(--surface);
  color: var(--ink-2);
  font-size: var(--ctrl-font, 12px);
  font-weight: 550;
  max-width: 180px;
}

.filter-select.active {
  border-color: #b6d3cf;
  background-color: var(--accent-soft);
  background-image: url("data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='12' height='12' viewBox='0 0 12 12' fill='none'%3E%3Cpath d='M3 4.5L6 7.5L9 4.5' stroke='%230b6b5f' stroke-width='1.5' stroke-linecap='round' stroke-linejoin='round'/%3E%3C/svg%3E");
  color: var(--accent);
}

.filter-pill-btn {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  min-height: var(--ctrl-h, 30px);
  height: var(--ctrl-h, 30px);
  padding: 0 9px;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background: var(--surface);
  color: var(--ink-2);
  font-size: var(--ctrl-font, 12px);
  font-weight: 550;
  white-space: nowrap;
}

.filter-pill-btn:hover {
  border-color: var(--line-strong);
  background: var(--canvas);
}

.filter-pill-btn.active {
  border-color: #b6d3cf;
  background: var(--accent-soft);
  color: var(--accent);
}

.caret {
  font-size: 10px;
  opacity: 0.7;
}

.toggle-pill {
  display: inline-flex;
  align-items: center;
  min-height: var(--ctrl-h, 30px);
  height: var(--ctrl-h, 30px);
  padding: 0 8px;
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
  padding: 0 8px;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background: var(--surface);
  color: var(--muted);
  width: 152px;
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

.tag-filter-wrap,
.view-switcher {
  position: relative;
}

.tag-popover {
  position: absolute;
  top: calc(100% + 6px);
  left: 0;
  z-index: 40;
  width: 268px;
  max-width: min(300px, calc(100vw - 24px));
  padding: 10px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface);
  box-shadow: var(--refined-shadow-pop);
  display: grid;
  gap: 8px;
}

.tag-popover-search {
  display: flex;
  align-items: center;
  gap: 6px;
}

.tag-popover-search input {
  flex: 1;
  min-width: 0;
  min-height: var(--ctrl-h, 30px);
  font-size: var(--ctrl-font, 12px);
}

.tag-clear-btn {
  border: 0;
  background: transparent;
  color: var(--accent);
  font-size: 12px;
  font-weight: 600;
  padding: 4px 6px;
  min-height: 28px;
  border-radius: 4px;
  white-space: nowrap;
}

.tag-clear-btn:hover {
  background: var(--accent-soft);
}

.tag-selected-list {
  display: flex;
  flex-wrap: wrap;
  gap: 5px;
}

.tag-selected-chip {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  min-height: 24px;
  padding: 1px 8px;
  border: 1px solid #c7d9fa;
  border-radius: 999px;
  background: #eef4ff;
  color: #2f5fb3;
  font-size: 11.5px;
  font-weight: 550;
}

.tag-hint {
  margin: 0;
  color: var(--danger);
  font-size: 11.5px;
}

.tag-option-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: grid;
  gap: 2px;
  max-height: 210px;
  overflow-y: auto;
}

.tag-option-btn {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  width: 100%;
  min-height: 28px;
  padding: 4px 8px;
  border: 0;
  border-radius: 6px;
  background: transparent;
  color: var(--ink-2);
  font-size: 12px;
  text-align: left;
}

.tag-option-btn:hover {
  background: var(--canvas);
}

.tag-option-btn.selected {
  background: var(--accent-soft);
  color: var(--accent);
  font-weight: 600;
}

.tag-option-name {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.tag-option-count {
  color: var(--muted);
  font-size: 11px;
  font-variant-numeric: tabular-nums;
  flex: none;
}

.tag-empty {
  margin: 0;
  padding: 8px 4px;
  color: var(--muted);
  font-size: 12px;
  text-align: center;
}

.view-menu {
  position: absolute;
  top: calc(100% + 6px);
  right: 0;
  z-index: 40;
  min-width: 148px;
  padding: 4px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--surface);
  box-shadow: var(--refined-shadow-pop);
  display: grid;
  gap: 2px;
}

.view-menu-item {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  width: 100%;
  min-height: 30px;
  padding: 4px 10px;
  border: 0;
  border-radius: 5px;
  background: transparent;
  color: var(--ink-2);
  font-size: 12.5px;
  text-align: left;
}

.view-menu-item:hover {
  background: var(--canvas);
}

.view-menu-item.active {
  background: var(--accent-soft);
  color: var(--accent);
  font-weight: 650;
}

.view-check {
  font-size: 12px;
}

.panel-notice {
  margin: 0;
  padding: 8px 12px;
  border-radius: var(--control-radius);
  background: var(--accent-wash);
  color: var(--accent);
  font-size: 12.5px;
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

.more {
  justify-self: center;
}

.task-panel.is-compact {
  gap: 10px;
}

.task-toolbar.is-compact-bar {
  display: flex;
  flex-direction: column;
  align-items: stretch;
  gap: 8px;
}

.compact-primary-row {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
}

.compact-primary-row .create-btn {
  padding: 0 12px;
}

.compact-primary-row .filter-sheet-trigger,
.compact-primary-row .view-trigger {
  padding: 0 10px;
}

.compact-primary-row .view-switcher {
  margin-left: auto;
}

.compact-search-row {
  display: flex;
  width: 100%;
}

.compact-search-row .toolbar-search {
  flex: 1 1 auto;
  width: 100%;
  min-height: var(--tap-min, 44px);
  height: var(--tap-min, 44px);
}

.view-menu-divider {
  height: 1px;
  margin: 4px 2px;
  background: var(--line);
}

.filter-sheet-form {
  display: flex;
  flex-direction: column;
  gap: 14px;
  padding: 4px 0 8px;
}

.filter-sheet-field {
  display: flex;
  flex-direction: column;
  gap: 6px;
  margin: 0;
}

.filter-sheet-label-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}

.filter-sheet-label {
  font-size: 13px;
  font-weight: 600;
  color: var(--ink-2);
}

.sheet-select {
  width: 100%;
  max-width: none;
  min-height: var(--tap-min, 44px);
  height: auto;
  font-size: var(--mobile-font-body, 16px);
}

.sheet-quick-toggles {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
}

.sheet-quick-toggles .toggle-pill {
  min-height: var(--tap-min, 44px);
  height: auto;
  padding: 0 12px;
  font-size: 14px;
}

.sheet-tag-list {
  max-height: 180px;
}

.filter-sheet-form .tag-popover-search input {
  min-height: var(--tap-min, 44px);
  font-size: var(--mobile-font-body, 16px);
  padding: 0 10px;
}

.filter-sheet-form .tag-option-btn,
.filter-sheet-form .tag-selected-chip,
.filter-sheet-form .tag-clear-btn {
  min-height: var(--tap-min, 44px);
  font-size: 14px;
}

.sheet-footer-btn {
  min-height: var(--tap-min, 44px);
  font-size: 15px;
  font-weight: 600;
  padding: 0 16px;
}

.sheet-apply-btn {
  flex: 1;
}

.task-panel.is-compact .toolbar-right {
  margin-left: 0;
  width: 100%;
}

.task-panel.is-compact .toolbar-search {
  flex: 1 1 180px;
  width: auto;
  min-height: var(--tap-min, 44px);
}

.task-panel.is-compact .toolbar-search input {
  font-size: var(--mobile-font-body, 16px);
  min-height: 36px;
}

.task-panel.is-compact .create-btn,
.task-panel.is-compact .filter-select,
.task-panel.is-compact .filter-pill-btn,
.task-panel.is-compact .toggle-pill,
.task-panel.is-compact .view-menu-item,
.task-panel.is-compact .tag-option-btn,
.task-panel.is-compact .tag-selected-chip,
.task-panel.is-compact .tag-clear-btn {
  min-height: var(--tap-min, 44px);
  height: auto;
  font-size: 14px;
}

.task-panel.is-compact .tag-selected-chip {
  padding: 0 12px;
}

.task-panel.is-compact .filter-select,
.task-panel.is-compact .tag-popover-search input {
  font-size: var(--mobile-font-body, 16px);
}

.task-panel.is-compact .tag-popover {
  position: fixed;
  left: 12px;
  right: 12px;
  top: auto;
  bottom: calc(12px + var(--safe-bottom, 0px));
  width: auto;
  max-width: none;
}
</style>
