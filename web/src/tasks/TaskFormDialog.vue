<script setup lang="ts">
import { computed, onUnmounted, ref, watch } from 'vue'
import { ElDialog } from 'element-plus'
import { api, ApiError } from '../api'
import { confirmAction } from '../dialog'
import { layoutState } from '../mobile/layout'
import { focusFormControl, formField, FormFieldError, fieldName, moveTabFocus } from '../shared/formValidation'
import AttachmentPreviewModal from '../shared/AttachmentPreviewModal.vue'
import { fromTaskAttachment, type PreviewAttachmentItem } from '../shared/attachmentPreview'
import TaskAttachmentsSection from './TaskAttachmentsSection.vue'
import TaskReferencesEditor from './TaskReferencesEditor.vue'
import TaskRichEditor from './TaskRichEditor.vue'
import TaskTagInput from './TaskTagInput.vue'
import { listRequirements, type RequirementSummary } from './requirementsApi'
import { deleteStagedTaskAttachment } from './taskAttachments'
import {
  commandKeys,
  detailPath,
  formatPoints,
  formatWorkloadSummary,
  nextStatuses,
  parsePointsText,
  readTask,
  referenceName,
  search,
  statusColorClass,
  statusLabel,
  STORY_POINT_PRESETS,
  taskError,
  taskPath,
  type AllowedTransition,
  type AttachmentView,
  type Choice,
  type Detail,
  type Mode,
  type PendingReference,
  type RichTextFormat,
  type Row,
  type SourceDoc,
  type Status,
  type TaskKey,
} from './tasksApi'

const props = defineProps<{
  mode: Mode
  task?: Row | Detail
  scope: string
  meId: string
  projects: Choice[]
  source?: SourceDoc | null
  verifiedDetail?: Detail
  suggestedTransition?: Status
  defaultRequirementId?: string | null
  defaultRequirementTitle?: string | null
}>()

const emit = defineEmits<{
  close: []
  saved: [key: TaskKey]
  denied: []
}>()

const modes: Record<Mode, string> = {
  create: '新建任务',
  edit: '编辑任务',
  transition: '更新状态',
  progress: '追加任务动态',
  references: '维护关联',
}

const compact = computed(() => layoutState.level === 'compact')
const original = props.task
const initial = {
  title: original?.title ?? '',
  description: original && 'description' in original ? original.description : '',
  descriptionFormat: (original && 'descriptionFormat' in original && original.descriptionFormat === 'html'
    ? 'html'
    : 'markdown') as RichTextFormat,
  dueDate: original?.dueDate ?? '',
  plannedStartDate: original?.plannedStartDate ?? '',
  assigneeId: original?.assigneeId ?? '',
  tags: original?.tags ? [...original.tags] : [],
  estimatedPoints: original?.estimatedPoints != null ? formatPoints(original.estimatedPoints) : '',
  requirementId: original?.requirementId ?? props.defaultRequirementId ?? '',
}

const projects = ref<(Choice & { recommended?: boolean })[]>(props.projects)
const project = ref(
  original?.projectId
    ?? (props.scope === 'all' ? (props.projects.length === 1 ? props.projects[0]!.id : '') : props.scope),
)
const fields = ref({
  ...initial,
  tags: [...initial.tags],
})
const pointsDeltaInput = ref('')
const note = ref('')
const noteFormat = ref<RichTextFormat>('markdown')
const target = ref<Status | ''>(props.suggestedTransition ?? nextStatuses(original?.status ?? 'todo')[0] ?? '')
const add = ref<PendingReference[]>(
  props.source
    ? [{ input: { kind: 'document', workspaceId: props.source.workspaceId, nodeId: props.source.nodeId }, label: props.source.name }]
    : [],
)
const remove = ref<string[]>([])

const stagedAttachments = ref<AttachmentView[]>([])
const removedAttachmentIds = ref<string[]>([])
const stagedEventAttachments = ref<AttachmentView[]>([])
const uploadingAttachments = ref(false)
const hydratedDetail = ref<Detail | null>(null)
const editAttachmentsSection = ref<InstanceType<typeof TaskAttachmentsSection> | null>(null)
const eventAttachmentsSection = ref<InstanceType<typeof TaskAttachmentsSection> | null>(null)
const previewVisible = ref(false)
const previewKey = ref('')
const previewItems = ref<PreviewAttachmentItem[]>([])
const previewAllItems = ref<PreviewAttachmentItem[]>([])

const existing = computed(() => {
  const version = latest.value?.version ?? original?.version ?? 0
  if (props.verifiedDetail && props.verifiedDetail.version >= version) return props.verifiedDetail.references
  if (latest.value) return latest.value.references
  if (original && 'references' in original) return original.references
  return hydratedDetail.value?.references ?? []
})

const existingAttachments = computed<AttachmentView[]>(() => {
  const version = latest.value?.version ?? original?.version ?? 0
  if (props.verifiedDetail && props.verifiedDetail.version >= version && props.verifiedDetail.attachments) {
    return props.verifiedDetail.attachments
  }
  if (latest.value?.attachments) return latest.value.attachments
  if (original && 'attachments' in original && original.attachments) return original.attachments
  return hydratedDetail.value?.attachments ?? []
})

const busy = ref(false)
const error = ref('')
const conflict = ref(false)
const uncertain = ref(false)
const latest = ref<Detail | null>(null)
const confirmedTag = ref(original?.etag ?? '')
const getKey = commandKeys()
const findingTargets = ref(!!props.source)

const latestStatus = computed(() => latest.value?.status ?? original?.status ?? 'todo')
const latestStatusName = computed(() =>
  statusLabel(latestStatus.value, latest.value?.statusName ?? original?.statusName ?? hydratedDetail.value?.statusName),
)
const latestStatusCategory = computed(
  () => latest.value?.statusCategory ?? original?.statusCategory ?? hydratedDetail.value?.statusCategory ?? latestStatus.value,
)
const latestStatusColor = computed(
  () => latest.value?.statusColor ?? original?.statusColor ?? hydratedDetail.value?.statusColor,
)
const needsTransitionDetail = computed(() =>
  props.mode === 'transition' && original && !('references' in original) && !hydratedDetail.value && !latest.value,
)
const transitionOptions = computed<AllowedTransition[]>(() => {
  if (needsTransitionDetail.value) return []
  const fromDetail = latest.value?.allowedTransitions
    ?? (original && 'allowedTransitions' in original ? original.allowedTransitions : undefined)
    ?? hydratedDetail.value?.allowedTransitions
  if (fromDetail) return fromDetail
  return nextStatuses(latestStatus.value).map(s => ({
    to: s,
    name: statusLabel(s),
    category: s,
    color: s === 'in_progress' ? 'blue' : s === 'done' ? 'green' : 'gray',
    requireNote: s === 'canceled',
  }))
})
const statuses = computed(() => transitionOptions.value.map(o => o.to))
const selectedTransition = computed(() => transitionOptions.value.find(o => o.to === target.value) ?? null)
const transitionNoteRequired = computed(() => props.mode === 'transition' && Boolean(selectedTransition.value?.requireNote))
const closedForEditing = computed(
  () => ['edit', 'progress'].includes(props.mode) && ['done', 'canceled'].includes(latestStatusCategory.value),
)

watch(
  transitionOptions,
  options => {
    if (props.mode !== 'transition' || needsTransitionDetail.value) return
    if (!options.some(o => o.to === target.value)) {
      target.value = props.suggestedTransition || latest.value ? '' : options[0]?.to ?? ''
    }
  },
  { immediate: true },
)
type FormTab = 'basic' | 'schedule' | 'description' | 'resources'
const tab = ref<FormTab>('basic')
const tabs: Record<FormTab, string> = { basic: '基本信息', schedule: '安排与点数', description: '任务说明', resources: '附件与关联' }
const tabKeys = Object.keys(tabs) as FormTab[]
const editorForm = ref<HTMLFormElement>()
const blankForm = computed(() => props.mode === 'create' || props.mode === 'edit')
const isActivityForm = computed(() => props.mode === 'progress' || props.mode === 'transition')
const currentProjectName = computed(
  () => original?.projectName ?? projects.value.find(p => p.id === project.value)?.name ?? '',
)
const currentSpentPoints = computed(
  () => latest.value?.spentPoints ?? hydratedDetail.value?.spentPoints ?? original?.spentPoints ?? 0,
)
const currentEstimatedPoints = computed(
  () => latest.value?.estimatedPoints ?? hydratedDetail.value?.estimatedPoints ?? original?.estimatedPoints ?? null,
)
const settlement = computed(() => {
  if (props.mode !== 'transition' || !selectedTransition.value) return ''
  const next = selectedTransition.value.category
  if (next === 'done' && currentEstimatedPoints.value != null && currentEstimatedPoints.value > currentSpentPoints.value) {
    return '完成时将补记 ' + formatPoints(currentEstimatedPoints.value - currentSpentPoints.value) + ' 点，累计消耗 ' + formatPoints(currentEstimatedPoints.value) + ' 点。'
  }
  if (['done', 'canceled'].includes(latestStatusCategory.value) && ['todo', 'in_progress'].includes(next) && currentSpentPoints.value > 0) {
    return '重新打开会保留已消耗的 ' + formatPoints(currentSpentPoints.value) + ' 点。需要冲正时，请在追加进展中填写负数点数。'
  }
  return ''
})
const progressPointPresets: readonly number[] = [0.5, 1, 2, 3, 5]
const requirementOptions = ref<RequirementSummary[]>([])
// The selected requirement can be outside the first page of choices.
const initialRequirementTitle = computed(() => {
  if (!initial.requirementId || fields.value.requirementId !== initial.requirementId) return ''
  if (requirementOptions.value.some(req => req.requirementId === initial.requirementId)) return ''
  return original?.requirementTitle || props.defaultRequirementTitle
})
let reqLoadSeq = 0
watch(
  project,
  async pid => {
    const seq = ++reqLoadSeq
    requirementOptions.value = []
    if (!blankForm.value || !pid || pid === 'all') return
    try {
      const res = await listRequirements(pid, { status: 'all', includeDescendants: false, page: 1, pageSize: 100 })
      if (seq === reqLoadSeq) requirementOptions.value = res.items
    } catch {
      if (seq === reqLoadSeq) requirementOptions.value = []
    }
  },
  { immediate: true },
)

const dialogWidth = computed(() => (blankForm.value ? 'min(94vw, 720px)' : 'min(94vw, 620px)'))
const dialogClass = computed(() => {
  if (compact.value) return 'mobile-fullscreen-dialog'
  return blankForm.value
    ? 'app-scroll-dialog task-form-dialog-wide'
    : 'app-scroll-dialog task-form-dialog-medium'
})

const availableProjects = computed(() => (props.source ? projects.value : props.projects))
const hasNoWritableProjects = computed(() => props.mode === 'create' && !findingTargets.value && availableProjects.value.length === 0)
const canSubmit = computed(
  () =>
    (props.mode === 'create'
      ? availableProjects.value.length > 0
      : availableProjects.value.some(p => p.id === project.value))
    && !findingTargets.value
    && !busy.value
    && !uploadingAttachments.value
    && !conflict.value
    && !needsTransitionDetail.value
    && (!original || !('canWrite' in original) || original.canWrite)
    && (!props.verifiedDetail || props.verifiedDetail.canWrite)
    && (!hydratedDetail.value || hydratedDetail.value.canWrite)
    && (!latest.value || latest.value.canWrite)
    && (uncertain.value || (!closedForEditing.value && (props.mode !== 'transition' || !!target.value))),
)

const submitLabel = computed(() => {
  if (busy.value) return '处理中…'
  if (uploadingAttachments.value) return '附件上传中…'
  if (uncertain.value) return '重试原请求'
  if (latest.value) return '确认后提交'
  if (props.mode === 'create') return '创建任务'
  if (props.mode === 'progress') return '提交动态'
  return '保存'
})

const refsDefaultExpanded = computed(() => {
  if (props.mode === 'references') return true
  if (blankForm.value) return add.value.length > 0
  return existing.value.length > 0 || add.value.length > 0
})

let savedIntent: { path: string; body: Record<string, unknown>; key: string; tag: string } | undefined

watch(
  () => props.projects,
  p => {
    if (!props.source) projects.value = p
  },
)

watch(
  () => props.source,
  async (source, _, onCleanup) => {
    if (!source) return
    let active = true
    onCleanup(() => { active = false })
    findingTargets.value = true
    try {
      const candidates = await api<(Choice & { recommended: boolean })[]>(
        '/v1/tasks/from-document-targets' + search({ workspaceId: source.workspaceId }),
      )
      if (!active) return
      projects.value = candidates
      project.value =
        candidates.find(p => p.id === props.scope)?.id
        ?? candidates.find(p => p.recommended)?.id
        ?? (candidates.length === 1 ? candidates[0]!.id : '')
    } catch (e) {
      if (active) {
        error.value = taskError(e)
        projects.value = []
        project.value = ''
      }
    } finally {
      if (active) findingTargets.value = false
    }
  },
  { immediate: true },
)

// Hydrate existing references (and attachments) when opened from a list/board summary row.
// Never overwrite confirmedTag or latest here so TT-08/A15 optimistic concurrency (If-Match) remains intact.
if (props.mode !== 'create' && original && !('references' in original)) {
  let active = true
  onUnmounted(() => {
    active = false
  })
  void readTask(original)
    .then(detail => {
      if (!active) return
      hydratedDetail.value = detail
    })
    .catch(e => {
      if (!active) return
      if (e instanceof ApiError && [401, 403, 404].includes(e.status)) {
        error.value = taskError(e)
        emit('denied')
      } else if (props.mode === 'transition') {
        error.value = '无法读取可用状态，请重试。'
      }
    })
}

// Requirements and staged attachments are bound to their original project.
watch(project, (nextProject, prevProject) => {
  if (props.mode !== 'create' || !prevProject || nextProject === prevProject) return
  fields.value.requirementId = ''
  editAttachmentsSection.value?.invalidatePendingUploads()
  eventAttachmentsSection.value?.invalidatePendingUploads()
  const stale = [...stagedAttachments.value, ...stagedEventAttachments.value]
  stagedAttachments.value = []
  stagedEventAttachments.value = []
  removedAttachmentIds.value = []
  for (const att of stale) {
    void deleteStagedTaskAttachment(prevProject, att.attachmentId).catch(() => {})
  }
})

function tagsEqual(a: string[], b: string[]): boolean {
  return a.length === b.length && a.every((v, idx) => v === b[idx])
}

function build() {
  if (!project.value) throw new FormFieldError('projectId', '请选择有写权的项目。')
  const refs = { add: add.value.map(r => r.input), remove: remove.value }
  const changes = refs.add.length || refs.remove.length ? { references: refs } : {}
  let body: Record<string, unknown>

  if (blankForm.value) {
    if (!fields.value.title.trim()) {
      throw new FormFieldError('title', '请填写标题。')
    }
    if (fields.value.plannedStartDate && fields.value.dueDate && fields.value.plannedStartDate > fields.value.dueDate) {
      throw new FormFieldError('dueDate', '计划开始日不能晚于截止日期。')
    }
    if (Array.from(fields.value.description).length > 20000) {
      throw new FormFieldError('description', '任务说明不能超过 20,000 个字符。')
    }
    const parsedEst = parsePointsText(fields.value.estimatedPoints, {
      allowNegative: false,
      allowZero: true,
      fieldLabel: '预估点数',
    })
    if (parsedEst.error) throw new FormFieldError('estimatedPoints', parsedEst.error)
    const initialEst = parsePointsText(initial.estimatedPoints, {
      allowNegative: false,
      allowZero: true,
      fieldLabel: '预估点数',
    }).value

    if (props.mode === 'create') {
      const attachmentIds = stagedAttachments.value.map(a => a.attachmentId)
      body = {
        title: fields.value.title,
        description: fields.value.description,
        descriptionFormat: fields.value.descriptionFormat,
        assigneeId: fields.value.assigneeId || null,
        plannedStartDate: fields.value.plannedStartDate || null,
        dueDate: fields.value.dueDate || null,
        ...(parsedEst.value !== null ? { estimatedPoints: parsedEst.value } : {}),
        ...(fields.value.requirementId ? { requirementId: fields.value.requirementId } : {}),
        ...(fields.value.tags.length ? { tags: fields.value.tags } : {}),
        ...(attachmentIds.length ? { attachmentIds } : {}),
        ...changes,
      }
    } else {
      const edited: Record<string, unknown> = {}
      if (fields.value.title !== initial.title) edited.title = fields.value.title
      if (fields.value.description !== initial.description) edited.description = fields.value.description
      if (fields.value.descriptionFormat !== initial.descriptionFormat || 'description' in edited) {
        if (fields.value.descriptionFormat !== initial.descriptionFormat) {
          edited.descriptionFormat = fields.value.descriptionFormat
        }
      }
      if (fields.value.assigneeId !== initial.assigneeId) edited.assigneeId = fields.value.assigneeId || null
      if (fields.value.plannedStartDate !== initial.plannedStartDate) {
        edited.plannedStartDate = fields.value.plannedStartDate || null
      }
      if (fields.value.dueDate !== initial.dueDate) edited.dueDate = fields.value.dueDate || null
      if (parsedEst.value !== initialEst) edited.estimatedPoints = parsedEst.value
      if ((fields.value.requirementId || '') !== (initial.requirementId || '')) {
        edited.requirementId = fields.value.requirementId || null
      }
      if (!tagsEqual(fields.value.tags, initial.tags)) edited.tags = [...fields.value.tags]

      const attAdd = stagedAttachments.value.map(a => a.attachmentId)
      const attRemove = removedAttachmentIds.value
      const hasAttChanges = attAdd.length > 0 || attRemove.length > 0
      const attPayload = hasAttChanges ? { attachments: { add: attAdd, remove: attRemove } } : {}

      if (Object.keys(edited).length) {
        body = { kind: 'edit', fields: edited, ...attPayload, ...changes }
      } else if (hasAttChanges) {
        body = { kind: 'attachments', ...attPayload, ...changes }
      } else if (changes.references) {
        body = { kind: 'references', ...changes }
      } else {
        throw new Error('请先修改任务字段、附件或关联。')
      }
    }
  } else if (props.mode === 'transition') {
    if (!target.value || !statuses.value.includes(target.value)) {
      throw new Error('请按最新状态重新选择目标状态。')
    }
    if (transitionNoteRequired.value && !note.value.trim()) {
      throw new Error(selectedTransition.value?.category === 'canceled' ? '请填写取消原因。' : '此状态流转要求填写附言。')
    }
    if (Array.from(note.value).length > 10000) {
      throw new Error('附言内容不能超过 10,000 个字符。')
    }
    const eventAttachmentIds = stagedEventAttachments.value.map(a => a.attachmentId)
    body = {
      kind: 'transition',
      to: target.value,
      ...(note.value.trim() ? { note: note.value.trim(), noteFormat: noteFormat.value } : {}),
      ...(eventAttachmentIds.length ? { eventAttachmentIds } : {}),
      ...changes,
    }
  } else if (props.mode === 'progress') {
    if (!note.value.trim()) throw new Error('请填写进展内容。')
    if (Array.from(note.value).length > 10000) {
      throw new Error('动态内容不能超过 10,000 个字符。')
    }
    const parsedDelta = parsePointsText(pointsDeltaInput.value, {
      allowNegative: true,
      allowZero: false,
      fieldLabel: '消耗点数',
    })
    if (parsedDelta.error) throw new Error(parsedDelta.error)
    if (parsedDelta.value !== null && Math.round((currentSpentPoints.value + parsedDelta.value) * 10) / 10 < 0) {
      throw new Error(`冲正点数不能超过当前已消耗点数（${formatPoints(currentSpentPoints.value)} 点）。`)
    }
    const eventAttachmentIds = stagedEventAttachments.value.map(a => a.attachmentId)
    body = {
      kind: 'progress',
      note: note.value.trim(),
      noteFormat: noteFormat.value,
      ...(parsedDelta.value !== null ? { pointsDelta: parsedDelta.value } : {}),
      ...(eventAttachmentIds.length ? { eventAttachmentIds } : {}),
      ...changes,
    }
  } else {
    if (!changes.references) throw new Error('请选择要添加或解除的关联。')
    body = { kind: 'references', ...changes }
  }

  const path = original ? detailPath(original) + '/state' : taskPath(project.value)
  return { path, body, key: getKey(path, body), tag: confirmedTag.value }
}

const referencesEditor = ref<InstanceType<typeof TaskReferencesEditor>>()
const referenceFields = new Set(['references', 'addreferences', 'removereferences', 'url', 'permalink',
  'linestart', 'lineend', 'targetid', 'label', 'refkind', 'kind', 'repositoryurl', 'commit', 'path',
  'nodeid', 'releaseid', 'resultid', 'workspaceid', 'referenceid'])

async function showTaskFieldError(field: string) {
  if (!blankForm.value) return
  const name = fieldName(field) ?? ''
  if (referenceFields.has(name)) {
    const index = field.match(/\[(\d+)\]/)?.[1]
    const nestedField = field.match(/\]\.(\w+)$/)?.[1]?.toLowerCase()
    tab.value = 'resources'
    await referencesEditor.value?.revealField(nestedField ?? name, index === undefined ? undefined : Number(index))
    return
  }
  const aliases: Record<string, string> = { descriptionformat: 'description', attachmentids: 'attachments', addattachmentids: 'attachments',
    removeattachmentids: 'attachments' }
  const control = formField(editorForm.value, aliases[name] ?? name)
  if (control) await focusFormControl(control, tab)
}

async function submit() {
  error.value = ''
  if (!uncertain.value) {
    const invalid = Array.from(editorForm.value?.querySelectorAll<HTMLInputElement | HTMLSelectElement | HTMLTextAreaElement>('input, select, textarea') ?? [])
      .find(control => control.willValidate && !control.validity.valid)
    if (invalid) {
      if (invalid.closest('[data-field="references"]')) referencesEditor.value?.revealNativeField()
      await focusFormControl(invalid, tab)
      invalid.reportValidity()
      return
    }
  }
  if (!canSubmit.value) return
  try {
    savedIntent = uncertain.value && savedIntent ? savedIntent : build()
  } catch (e) {
    error.value = e instanceof Error ? e.message : '请核对输入。'
    if (e instanceof FormFieldError) await showTaskFieldError(e.field)
    return
  }
  busy.value = true
  try {
    const { path, body, key, tag } = savedIntent
    const result = await api<TaskKey>(path, {
      method: original ? 'PATCH' : 'POST',
      headers: {
        'Content-Type': 'application/json',
        ...(original ? { 'If-Match': tag } : {}),
      },
      body: JSON.stringify({ ...body, clientRequestId: key }),
    })
    uncertain.value = false
    emit('saved', result)
  } catch (e) {
    uncertain.value = !(e instanceof ApiError) || e.status >= 500 || e.status === 0
    conflict.value = e instanceof ApiError && e.status === 412
    error.value = uncertain.value ? '提交结果待核对。恢复连接后可按原请求重试。' : taskError(e)
    if (e instanceof ApiError && e.field && !uncertain.value) {
      busy.value = false
      await showTaskFieldError(e.field)
    }
    if (e instanceof ApiError && [401, 403, 404].includes(e.status)) {
      emit('denied')
    }
  } finally {
    busy.value = false
  }
}

async function reread() {
  if (!original) return
  busy.value = true
  try {
    latest.value = await readTask(original)
    confirmedTag.value = latest.value.etag
    conflict.value = false
    error.value = ''
    if (target.value && !statuses.value.includes(target.value)) target.value = ''
    if (closedForEditing.value) error.value = '任务已结项。重新打开任务后可以编辑或追加进展。'
    remove.value = remove.value.filter(id => latest.value?.references.some(r => r.referenceId === id))
    removedAttachmentIds.value = removedAttachmentIds.value.filter(id =>
      latest.value?.attachments?.some(a => a.attachmentId === id),
    )
  } catch (e) {
    error.value = taskError(e)
    if (e instanceof ApiError && [401, 403, 404].includes(e.status)) {
      emit('denied')
    }
  } finally {
    busy.value = false
  }
}

async function close() {
  if (busy.value) return
  editAttachmentsSection.value?.invalidatePendingUploads()
  eventAttachmentsSection.value?.invalidatePendingUploads()
  if (uncertain.value) {
    const ok = await confirmAction('这次提交的结果还未确认。关闭后请在任务列表核对是否已生效。', '关闭任务表单')
    if (!ok) return
  } else if (project.value) {
    // Best-effort cleanup of uncommitted staged attachments when user cancels.
    const toCleanup = [...stagedAttachments.value, ...stagedEventAttachments.value]
    for (const att of toCleanup) {
      void deleteStagedTaskAttachment(project.value, att.attachmentId).catch(() => {})
    }
  }
  emit('close')
}

const previewableAttachments = computed<PreviewAttachmentItem[]>(() => {
  if (isActivityForm.value) {
    return stagedEventAttachments.value.map(att => fromTaskAttachment(att, '动态附件'))
  }
  const existingItems = existingAttachments.value
    .filter(att => !removedAttachmentIds.value.includes(att.attachmentId))
    .map(att => fromTaskAttachment(att, '任务附件'))
  return [...existingItems, ...stagedAttachments.value.map(att => fromTaskAttachment(att, '任务附件'))]
})

function openAttachmentPreview(att: AttachmentView) {
  previewItems.value = previewableAttachments.value
  previewAllItems.value = previewableAttachments.value
  previewKey.value = att.attachmentId
  previewVisible.value = true
}

function forwardAttachmentPaste(event: ClipboardEvent) {
  const section = isActivityForm.value ? eventAttachmentsSection.value : editAttachmentsSection.value
  section?.handlePaste(event)
}
</script>

<template>
  <ElDialog
    :model-value="true"
    :title="modes[mode]"
    :width="dialogWidth"
    append-to-body
    :fullscreen="compact"
    :align-center="!compact"
    :class="dialogClass"
    :before-close="close"
    :close-on-click-modal="false"
  >
    <form
      id="task-form-main"
      ref="editorForm"
      novalidate
      class="task-form"
      :class="{ 'is-compact': compact }"
      @submit.prevent="submit"
      @paste="forwardAttachmentPaste"
    >
      <div v-if="blankForm" role="tablist" aria-label="任务设置" class="site-dialog-tabs"
        @keydown="moveTabFocus($event, tabKeys, tab, next => { tab = next })">
        <button v-for="(label, value) in tabs" :key="value" type="button" role="tab"
          :id="`task-tab-${value}`" :aria-controls="`task-panel-${value}`"
          :tabindex="tab === value ? 0 : -1"
          :aria-selected="tab === value" :class="{ active: tab === value }" @click="tab = value">{{ label }}</button>
      </div>
      <p v-if="hasNoWritableProjects" class="form-hint" role="status">当前没有可写入的项目，无法创建任务。</p>
      <fieldset :disabled="busy || uncertain">
        <template v-if="blankForm">
          <div v-show="tab === 'basic'" id="task-panel-basic" role="tabpanel" aria-labelledby="task-tab-basic" class="meta-row-1" data-form-tab="basic">
            <label v-if="mode === 'create'" class="field-project">
              <span>所属项目 <em class="req">*</em></span>
              <select v-model="project" data-field="projectId" required>
                <option value="">请选择项目</option>
                <option v-for="p in projects" :key="p.id" :value="p.id">
                  {{ p.name }}{{ p.recommended ? ' · 推荐' : '' }}
                </option>
              </select>
            </label>
            <div v-else class="field-project readonly-project">
              <span class="field-label">所属项目</span>
              <div class="readonly-value">{{ original?.projectName }}</div>
            </div>

            <label class="field-title">
              <span>任务标题 <em class="req">*</em></span>
              <input v-model="fields.title" data-field="title" required autofocus placeholder="输入清晰具体的任务标题" />
            </label>
          </div>

          <div v-show="tab === 'schedule'" id="task-panel-schedule" role="tabpanel" aria-labelledby="task-tab-schedule" class="meta-row-2" data-form-tab="schedule">
            <div class="field-assignee">
              <label>安排<select v-model="fields.assigneeId" data-field="assigneeId"><option value="">待安排</option><option :value="meId">已安排给自己</option></select></label>
            </div>

            <label class="field-date">
              <span>计划开始日</span>
              <input v-model="fields.plannedStartDate" name="plannedStartDate" type="date" min="2000-01-01" max="2100-12-31" />
            </label>

            <label class="field-date">
              <span>截止日期</span>
              <input v-model="fields.dueDate" name="dueDate" type="date" min="2000-01-01" max="2100-12-31" />
            </label>

            <div class="field-tags" data-field="tags">
              <span class="field-label">标签</span>
              <TaskTagInput
                v-model="fields.tags"
                :scope="project || scope"
                :disabled="busy || uncertain"
              />
            </div>
          </div>

          <div v-show="tab === 'schedule'" class="points-row" data-form-tab="schedule">
            <label class="field-points">
              <span>预估工作量（Story Points）</span>
              <input
                v-model="fields.estimatedPoints" data-field="estimatedPoints"
                type="number"
                inputmode="decimal"
                step="any"
                min="0"
                max="10000"
                placeholder="未预估"
              />
            </label>
            <div class="points-presets" role="group" aria-label="快捷预估点数">
              <button
                v-for="pt in STORY_POINT_PRESETS"
                :key="pt"
                type="button"
                class="pt-chip"
                :class="{ active: String(fields.estimatedPoints) === String(pt) }"
                @click="fields.estimatedPoints = String(pt)"
              >
                {{ pt }}
              </button>
              <button
                v-if="String(fields.estimatedPoints).trim() !== ''"
                type="button"
                class="pt-chip pt-clear"
                @click="fields.estimatedPoints = ''"
              >
                清空
              </button>
            </div>
            <span v-if="mode === 'edit'" class="points-spent-badge">
              已消耗 {{ formatPoints(currentSpentPoints) }} 点
            </span>
          </div>

          <div v-if="project" v-show="tab === 'basic'" class="requirement-row" data-form-tab="basic">
            <label class="field-requirement">
              <span>所属需求（可选）</span>
              <select v-model="fields.requirementId" data-field="requirementId" :disabled="busy || uncertain">
                <option value="">无（独立任务）</option>
                <option v-if="initialRequirementTitle" :value="initial.requirementId">{{ initialRequirementTitle }}</option>
                <option
                  v-for="req in requirementOptions"
                  :key="req.requirementId"
                  :value="req.requirementId"
                >
                  {{ req.title }}
                </option>
              </select>
            </label>
          </div>

          <div v-show="tab === 'description'" id="task-panel-description" role="tabpanel" aria-labelledby="task-tab-description" class="editor-field" data-form-tab="description" data-field="description">
            <span class="field-label">任务说明</span>
            <TaskRichEditor
              v-model="fields.description"
              v-model:format="fields.descriptionFormat"
              context-label="任务说明"
              :project-name="currentProjectName"
              :task-title="fields.title"
              :min-height="300"
              :disabled="busy || uncertain"
              default-mode="split"
            />
          </div>

          <TaskAttachmentsSection
            v-if="project"
            v-show="tab === 'resources'"
            ref="editAttachmentsSection"
            data-form-tab="resources" data-field="attachments"
            title="任务附件"
            :project-id="project"
            :existing="mode === 'edit' ? existingAttachments : []"
            v-model:staged="stagedAttachments"
            v-model:removed-ids="removedAttachmentIds"
            :editable="true"
            :disabled="busy || uncertain"
            :default-expanded="true"
            :max-count="20"
            @uploading-change="uploadingAttachments = $event"
            @preview="openAttachmentPreview"
          />
        </template>

        <template v-else>
          <div v-if="original" class="context-bar">
            <span class="context-project-pill">{{ original.projectName }}</span>
            <strong class="context-task-title">{{ original.title }}</strong>
            <span
              class="context-status-pill"
              :class="['status-' + latestStatus, statusColorClass(latestStatus, latestStatusColor, latestStatusCategory)]"
            >
              <span class="status-dot" aria-hidden="true" />
              {{ latestStatusName }}
            </span>
          </div>

          <label v-if="mode === 'transition'" class="transition-target">
            <span>目标状态 <em class="req">*</em></span>
            <select v-model="target" :disabled="needsTransitionDetail || !transitionOptions.length" required>
              <option value="" disabled>请选择目标状态</option>
              <option v-for="opt in transitionOptions" :key="opt.to" :value="opt.to">{{ opt.name }}</option>
            </select>
          </label>

          <template v-if="mode === 'transition'">
            <p v-if="needsTransitionDetail && !error" role="status">正在读取可用状态…</p>
            <p v-else-if="!error && !transitionOptions.length" class="form-hint">当前工作流没有可用的状态变更。</p>
            <p v-else-if="!error && suggestedTransition && !target" class="form-hint">无法直接移至该状态，请选择可用状态。</p>
            <p v-if="settlement" class="form-hint" role="status">{{ settlement }}</p>
          </template>

          <div v-if="mode === 'progress'" class="points-row progress-points-row">
            <label class="field-points">
              <span>本次消耗点数（可选，负数用于冲正）</span>
              <input
                v-model="pointsDeltaInput"
                type="number"
                inputmode="decimal"
                step="any"
                min="-10000"
                max="10000"
                placeholder="例如 2 或 -1"
              />
            </label>
            <div class="points-presets" role="group" aria-label="快捷消耗点数">
              <button
                v-for="pt in progressPointPresets"
                :key="pt"
                type="button"
                class="pt-chip"
                :class="{ active: String(pointsDeltaInput) === String(pt) }"
                @click="pointsDeltaInput = String(pt)"
              >
                +{{ pt }}
              </button>
              <button
                v-if="currentSpentPoints > 0"
                type="button"
                class="pt-chip pt-reversal"
                :class="{ active: String(pointsDeltaInput) === String(-Math.min(1, currentSpentPoints)) }"
                @click="pointsDeltaInput = String(-Math.min(1, currentSpentPoints))"
              >
                -{{ formatPoints(Math.min(1, currentSpentPoints)) }} 冲正
              </button>
              <button
                v-if="String(pointsDeltaInput).trim() !== ''"
                type="button"
                class="pt-chip pt-clear"
                @click="pointsDeltaInput = ''"
              >
                清空
              </button>
            </div>
            <span class="points-spent-badge">
              当前工作量：{{ formatWorkloadSummary(currentEstimatedPoints, currentSpentPoints) }}
            </span>
          </div>

          <div v-if="isActivityForm" class="editor-field">
            <span class="field-label">
              {{
                mode === 'progress'
                  ? '动态内容'
                  : selectedTransition?.category === 'canceled'
                    ? '取消原因'
                    : transitionNoteRequired
                      ? '流转附言'
                      : '动态内容（可选）'
              }}
              <em v-if="mode === 'progress' || transitionNoteRequired" class="req">*</em>
            </span>
            <TaskRichEditor
              v-model="note"
              v-model:format="noteFormat"
              :context-label="mode === 'progress' ? '动态内容' : selectedTransition?.category === 'canceled' ? '取消原因' : '状态附言'"
              :project-name="original?.projectName"
              :task-title="original?.title"
              :min-height="220"
              :disabled="busy || uncertain"
              default-mode="split"
            />
          </div>

          <TaskAttachmentsSection
            v-if="isActivityForm && project"
            ref="eventAttachmentsSection"
            title="动态附件"
            :project-id="project"
            v-model:staged="stagedEventAttachments"
            :editable="true"
            :disabled="busy || uncertain"
            :default-expanded="true"
            :max-count="10"
            @uploading-change="uploadingAttachments = $event"
            @preview="openAttachmentPreview"
          />
        </template>

        <TaskReferencesEditor
          v-if="project"
          v-show="!blankForm || tab === 'resources'"
          ref="referencesEditor"
          :data-form-tab="blankForm ? 'resources' : undefined"
          :data-field="blankForm ? 'references' : undefined"
          v-model:add="add"
          v-model:remove="remove"
          :existing="existing"
          :project-id="project"
          :default-expanded="refsDefaultExpanded"
          :disabled="busy || uncertain"
        />
      </fieldset>

      <aside v-if="latest" class="comparison">
        <strong>请核对最新版本 {{ latest.version }}</strong>
        <p>{{ latest.title }} · {{ latest.assigneeDisplayName }} · {{ statusLabel(latest.status, latest.statusName) }}</p>
        <p>{{ latest.plannedStartDate || '未设计划开始日' }} → {{ latest.dueDate || '未设截止日期' }}</p>
        <p v-if="latest.estimatedPoints != null || (latest.spentPoints ?? 0) > 0">
          工作量 · {{ formatWorkloadSummary(latest.estimatedPoints, latest.spentPoints) }}
        </p>
        <p v-if="latest.tags?.length">标签 · {{ latest.tags.map(t => '#' + t).join(' ') }}</p>
        <p v-if="latest.description">说明 · {{ latest.description }}</p>
        <p v-if="latest.latestProgress">进展 · {{ latest.latestProgress }}</p>
        <p v-for="r in existing" :key="r.referenceId">关联 · {{ referenceName(r) }}</p>
      </aside>

      <p v-if="error" class="form-error" role="alert">{{ error }}</p>
    </form>

    <AttachmentPreviewModal
      v-model:visible="previewVisible"
      v-model:active-key="previewKey"
      :items="previewItems"
      :all-items="previewAllItems"
      :context-title="original?.title || fields.title"
    />

    <template #footer>
      <div class="actions">
        <button v-if="needsTransitionDetail && error" type="button" class="secondary-button" :disabled="busy" @click="reread">重试读取</button>
        <button v-if="conflict" type="button" class="secondary-button" :disabled="busy" @click="reread">
          读取最新版本以核对
        </button>
        <button type="button" class="secondary-button" :disabled="busy" @click="close">取消</button>
        <button type="submit" form="task-form-main" class="primary-button" :disabled="!canSubmit">
          {{ submitLabel }}
        </button>
      </div>
    </template>

  </ElDialog>
</template>

<style scoped>
:global(.el-dialog.app-scroll-dialog.task-form-dialog-wide),
:global(.el-dialog.app-scroll-dialog.task-form-dialog-medium),
:global(.el-dialog.app-scroll-dialog.task-detail-dialog) {
  height: 100dvh;
  max-height: 100dvh;
  margin: 0 0 0 auto;
  border-radius: 0;
}
.form-hint { margin: 0; }
.task-form {
  display: grid;
  gap: 14px;
}

fieldset {
  border: 0;
  padding: 0;
  margin: 0;
  display: grid;
  gap: 14px;
  min-width: 0;
}

.meta-row-1 {
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: 12px;
  align-items: start;
}

.meta-row-2 {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 12px;
  align-items: start;
}

label,
.field-tags,
.readonly-project,
.editor-field {
  display: grid;
  gap: 5px;
  margin: 0;
  min-width: 0;
}

.field-label {
  display: block;
  font-weight: 600;
  color: var(--ink-2);
  font-size: 12px;
}

.req {
  color: var(--danger);
  font-style: normal;
}

.readonly-value {
  display: flex;
  align-items: center;
  min-height: var(--ctrl-h, var(--control-height));
  padding: 0 10px;
  border: 1px solid var(--line);
  border-radius: var(--control-radius);
  background: var(--canvas);
  color: var(--ink-2);
  font-size: 13px;
}

.field-assignee :deep(label) {
  gap: 5px;
}

select,
input {
  min-height: var(--ctrl-h, var(--control-height));
  width: 100%;
}

.context-bar {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px 10px;
  padding: 10px 12px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--sidebar);
}

.context-project-pill {
  padding: 2px 8px;
  border-radius: 5px;
  background: #eceff2;
  color: var(--ink-2);
  font-size: 11.5px;
  font-weight: 550;
}

.context-task-title {
  flex: 1;
  min-width: 0;
  color: var(--ink);
  font-size: 13.5px;
  font-weight: 650;
  overflow-wrap: anywhere;
}

.context-status-pill {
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

.transition-target {
  max-width: 280px;
}

.points-row {
  display: flex;
  align-items: flex-end;
  flex-wrap: wrap;
  gap: 8px 12px;
}

.field-points {
  width: 220px;
  max-width: 100%;
}

.points-presets {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
}

.pt-chip {
  min-height: 28px;
  padding: 0 9px;
  border: 1px solid var(--line);
  border-radius: 999px;
  background: var(--surface);
  color: var(--ink-2);
  font-size: 12px;
  font-weight: 550;
  font-variant-numeric: tabular-nums;
}

.pt-chip:hover {
  border-color: var(--accent);
  color: var(--accent);
}

.pt-chip.active {
  border-color: var(--accent);
  background: var(--accent-soft);
  color: var(--accent);
  font-weight: 650;
}

.pt-chip.pt-reversal {
  border-color: #f3c4c0;
  color: var(--danger);
}

.pt-chip.pt-reversal.active {
  background: #fef2f2;
  border-color: var(--danger);
}

.pt-chip.pt-clear {
  color: var(--muted);
}

.points-spent-badge {
  margin-left: auto;
  padding: 4px 10px;
  border-radius: 6px;
  background: var(--canvas);
  color: var(--ink-2);
  font-size: 12px;
  font-weight: 550;
  font-variant-numeric: tabular-nums;
}

.comparison {
  background: var(--accent-soft);
  border: 1px solid #cce2dc;
  padding: 10px 12px;
  border-radius: 8px;
  font-size: 12.5px;
}

.comparison p {
  margin: 4px 0;
  overflow-wrap: anywhere;
}

.actions {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
  flex-wrap: wrap;
}

.task-form.is-compact .meta-row-1,
.task-form.is-compact .meta-row-2 {
  grid-template-columns: 1fr;
}

.task-form.is-compact .transition-target {
  max-width: none;
}

.task-form.is-compact .pt-chip {
  min-height: var(--tap-min, 44px);
}

.task-form.is-compact .field-requirement select {
  min-height: var(--tap-min, 44px);
  height: auto;
  font-size: var(--mobile-font-body, 16px);
}

@media (max-width: 960px) {
  .meta-row-1,
  .meta-row-2 {
    grid-template-columns: 1fr;
  }
}
.requirement-row { display: flex; flex-direction: column; }
.field-requirement { display: flex; flex-direction: column; gap: 6px; font-size: 13px; }
.field-requirement select { height: 34px; padding: 0 26px 0 10px; border: 1px solid var(--line); border-radius: 7px; background-color: var(--surface); color: var(--ink); font-size: 13px; }
</style>
