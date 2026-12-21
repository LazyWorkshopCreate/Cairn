<script setup lang="ts">
import { randomUuid } from '../shared/uuid'
import { documentReferencePath } from '../taskRoutes'
import TaskNewTabLink from './TaskNewTabLink.vue'
import { computed, reactive, ref, shallowRef, toRefs, watch } from 'vue'
import { ApiError } from '../api'
import ManagedEditorDialog from '../shared/ManagedEditorDialog.vue'
import AttachmentPreviewModal from '../shared/AttachmentPreviewModal.vue'
import { fromTaskAttachment, type PreviewAttachmentItem } from '../shared/attachmentPreview'
import TaskAttachmentsSection from './TaskAttachmentsSection.vue'
import TaskDocPicker from './TaskDocPicker.vue'
import TaskRichEditor from './TaskRichEditor.vue'
import TaskTagInput from './TaskTagInput.vue'
import {
  createRequirement,
  readRequirement,
  REQUIREMENT_PRIORITY_LABELS,
  REQUIREMENT_STATUS_LABELS,
  updateRequirement,
  type RequirementDetail,
  type RequirementDocRef,
  type RequirementKey,
} from './requirementsApi'
import { deleteStagedTaskAttachment } from './taskAttachments'
import { taskError, type AttachmentView, type Choice, type RichTextFormat } from './tasksApi'

const props = defineProps<{
  mode: 'create' | 'edit'
  scope: string
  meId: string
  projects: Choice[]
  requirement?: RequirementDetail | null
}>()

const emit = defineEmits<{
  close: []
  saved: [key: RequirementKey]
  denied: []
}>()

const original = props.requirement ?? null
const baseline = shallowRef(original)
const tabs = [
  { id: 'basic', label: '基本信息' },
  { id: 'relations', label: '关联资料' },
  { id: 'description', label: '需求说明' },
] as const
const dialog = ref<InstanceType<typeof ManagedEditorDialog>>()

const projectId = ref(
  original?.projectId
    ?? (props.scope === 'all' ? (props.projects.length === 1 ? props.projects[0]!.id : '') : props.scope),
)
function draftFrom(detail: RequirementDetail | null) {
  return {
    title: detail?.title ?? '', description: detail?.description ?? '',
    descriptionFormat: (detail?.descriptionFormat === 'html' ? 'html' : 'markdown') as RichTextFormat,
    status: detail?.status ?? 'active', priority: detail?.priority ?? 'medium',
    targetDate: detail?.targetDate ?? '', tags: [...(detail?.tags ?? [])], docRefs: [...(detail?.documentReferences ?? [])],
    attachments: [...(detail?.attachments ?? [])], stagedAttachments: [] as AttachmentView[],
    removedAttachmentIds: [] as string[],
  }
}
type Draft = ReturnType<typeof draftFrom>
type DraftKey = keyof Draft
const draft = reactive(draftFrom(original))
const {
  title, description, descriptionFormat, status, priority, targetDate, tags, docRefs,
  stagedAttachments, removedAttachmentIds,
} = toRefs(draft)
const attachmentsUploading = ref(false)
const hasAttachmentConflict = computed(() => conflicts.value.some(conflict => isAttachmentGroup(conflict.keys)))
const attachmentsSection = ref<InstanceType<typeof TaskAttachmentsSection> | null>(null)
const previewVisible = ref(false)
const previewKey = ref('')
const previewItems = ref<PreviewAttachmentItem[]>([])
watch(projectId, (nextProject, prevProject) => {
  if (props.mode !== 'create' || !prevProject || nextProject === prevProject) return
  attachmentsSection.value?.invalidatePendingUploads()
  const stale = [...stagedAttachments.value]
  stagedAttachments.value = []
  removedAttachmentIds.value = []
  for (const att of stale) {
    void deleteStagedTaskAttachment(prevProject, att.attachmentId).catch(() => {})
  }
})
const docPickerOpen = ref(false)
const conflictGroups = [
  ['需求标题', ['title']], ['状态', ['status']], ['优先级', ['priority']],
  ['目标交付日期', ['targetDate']], ['标签', ['tags']],
  ['关联文档', ['docRefs']], ['需求说明', ['description', 'descriptionFormat']],
  ['附件', ['attachments', 'stagedAttachments', 'removedAttachmentIds']],
] as const
type DraftConflict = { label: string; keys: readonly [DraftKey, ...DraftKey[]]; remote: Draft; remoteText: string }
const conflicts = shallowRef<DraftConflict[]>([])

const busy = ref(false)
const error = ref('')
let intent: { key: string; id: string } | undefined
const submitLabel = computed(() => busy.value ? '保存中…' : props.mode === 'create' ? '创建需求' : '保存修改')

function withRequestId(body: Record<string, unknown>) {
  const key = JSON.stringify([projectId.value, baseline.value?.etag, body])
  if (intent?.key !== key) intent = { key, id: randomUuid() }
  return { ...body, clientRequestId: intent.id }
}

function addDocument(doc: { workspaceId: string; nodeId: string; name: string }) {
  if (!docRefs.value.some(r => r.workspaceId === doc.workspaceId && r.nodeId === doc.nodeId)) {
    docRefs.value = [...docRefs.value, { workspaceId: doc.workspaceId, nodeId: doc.nodeId, name: doc.name, accessible: true }]
  }
  docPickerOpen.value = false
}

function removeDocument(idx: number) {
  docRefs.value = docRefs.value.filter((_, i) => i !== idx)
}

const activeAttachmentItems = computed<PreviewAttachmentItem[]>(() => [
  ...draft.attachments
    .filter(att => !draft.removedAttachmentIds.includes(att.attachmentId))
    .map(att => fromTaskAttachment(att, '需求附件')),
  ...draft.stagedAttachments.map(att => fromTaskAttachment(att, '需求附件')),
])

function openAttachmentPreview(att: AttachmentView) {
  previewItems.value = activeAttachmentItems.value
  previewKey.value = att.attachmentId
  previewVisible.value = true
}

function forwardAttachmentPaste(event: ClipboardEvent) {
  if (busy.value || hasAttachmentConflict.value) return false
  return attachmentsSection.value?.handlePaste(event) ?? false
}

function close() {
  attachmentsSection.value?.invalidatePendingUploads()
  const staged = [...draft.stagedAttachments]
  const project = projectId.value
  if (project) {
    for (const att of staged) {
      void deleteStagedTaskAttachment(project, att.attachmentId).catch(() => {})
    }
  }
  emit('close')
}

const docKey = (doc: RequirementDocRef) => `${doc.workspaceId}:${doc.nodeId}`
const sameList = (left: readonly string[], right: readonly string[]) =>
  left.length === right.length && left.every((value, index) => value === right[index])

function differs(key: DraftKey, left: Draft, right: Draft) {
  if (key === 'docRefs') return !sameList(left.docRefs.map(docKey).sort(), right.docRefs.map(docKey).sort())
  if (key === 'tags') return !sameList(left.tags, right.tags)
  if (key === 'attachments') return !sameList(left.attachments.map(att => att.attachmentId).sort(),
    right.attachments.map(att => att.attachmentId).sort())
  if (key === 'stagedAttachments') return !sameList(left.stagedAttachments.map(att => att.attachmentId).sort(),
    right.stagedAttachments.map(att => att.attachmentId).sort())
  if (key === 'removedAttachmentIds') return !sameList([...left.removedAttachmentIds].sort(), [...right.removedAttachmentIds].sort())
  if (key === 'title') return left.title.trim() !== right.title.trim()
  return left[key] !== right[key]
}

function copyField<K extends DraftKey>(target: Draft, source: Draft, key: K) {
  target[key] = source[key]
}

function displayConflict(key: DraftKey, values: Draft) {
  switch (key) {
    case 'docRefs': return values.docRefs.map(doc => doc.name || '受限文档').join('、') || '未关联'
    case 'attachments': return values.attachments.map(att => att.fileName).join('、') || '无附件'
    case 'stagedAttachments': return values.stagedAttachments.map(att => att.fileName).join('、') || '无附件'
    case 'removedAttachmentIds': return values.removedAttachmentIds.length ? '移除 ' + values.removedAttachmentIds.length + ' 个附件' : '无移除'
    case 'tags': return values.tags.join('、') || '无标签'
    case 'description': return `（${values.descriptionFormat === 'html' ? '富文本' : 'Markdown'}）\n${values.description || '空'}`
    case 'status': return REQUIREMENT_STATUS_LABELS[values.status]
    case 'priority': return REQUIREMENT_PRIORITY_LABELS[values.priority]
    default: return values[key] || '空'
  }
}

function isAttachmentGroup(keys: readonly DraftKey[]) {
  return keys.includes('attachments')
}

function attachmentRebase(latest: RequirementDetail, local: Draft): Pick<Draft, 'attachments' | 'stagedAttachments' | 'removedAttachmentIds'> {
  const latestIds = new Set((latest.attachments ?? []).map(att => att.attachmentId))
  return {
    attachments: [...(latest.attachments ?? [])],
    stagedAttachments: [...local.stagedAttachments],
    removedAttachmentIds: local.removedAttachmentIds.filter(id => latestIds.has(id)),
  }
}

function attachmentConflictText(latest: RequirementDetail, local: Draft) {
  const latestNames = (latest.attachments ?? []).map(att => att.fileName).join('、') || '无附件'
  const stagedNames = local.stagedAttachments.map(att => att.fileName).join('、')
  const baseNames = new Map((baseline.value?.attachments ?? []).map(att => [att.attachmentId, att.fileName]))
  const removedNames = local.removedAttachmentIds
    .filter(id => baseNames.has(id))
    .map(id => baseNames.get(id))
    .join('、')
  const additions = stagedNames ? `本地新增：${stagedNames}` : '本地无新增'
  const removals = removedNames ? `本地移除：${removedNames}` : '本地无移除'
  return `服务端附件：${latestNames}；${additions}；${removals}`
}

function reconcile(previous: RequirementDetail, latest: RequirementDetail) {
  const base = draftFrom(previous)
  const remote = draftFrom(latest)
  const local: Draft = { ...draft }
  const rebased = { ...remote }
  const nextConflicts: DraftConflict[] = []
  for (const [label, keys] of conflictGroups) {
    if (!keys.some(key => differs(key, base, local))) continue
    if (isAttachmentGroup(keys)) {
      // Rebase the local attachment delta onto the latest server attachment set instead of
      // discarding either side.
      Object.assign(rebased, attachmentRebase(latest, local))
    } else {
      for (const key of keys) copyField(rebased, local, key)
    }
    if (keys.some(key => differs(key, base, remote)) && keys.some(key => differs(key, local, remote))) {
      nextConflicts.push({
        label, keys, remote,
        remoteText: isAttachmentGroup(keys)
          ? attachmentConflictText(latest, local)
          : displayConflict(keys[0], remote),
      })
    }
  }
  baseline.value = latest
  Object.assign(draft, rebased)
  conflicts.value = nextConflicts
}

function chooseConflict(conflict: DraftConflict, source: 'local' | 'remote') {
  if (source === 'remote') {
    if (isAttachmentGroup(conflict.keys)) {
      attachmentsSection.value?.invalidatePendingUploads()
      const discarded = [...draft.stagedAttachments]
      draft.stagedAttachments = []
      draft.removedAttachmentIds = []
      draft.attachments = [...conflict.remote.attachments]
      for (const att of discarded) {
        if (projectId.value) void deleteStagedTaskAttachment(projectId.value, att.attachmentId).catch(() => {})
      }
    } else {
      for (const key of conflict.keys) copyField(draft, conflict.remote, key)
    }
  }
  conflicts.value = conflicts.value.filter(item => item !== conflict)
  if (!conflicts.value.length) error.value = ''
}

async function submit() {
  if (busy.value || attachmentsUploading.value || !projectId.value || conflicts.value.length) return
  if (!title.value.trim()) {
    await dialog.value?.showFieldError('title', '请填写需求标题。')
    return
  }
  busy.value = true
  error.value = ''
  const editBase = baseline.value
  try {
    if (props.mode === 'create') {
      const res = await createRequirement(projectId.value, withRequestId({
        title: title.value.trim(),
        description: description.value,
        descriptionFormat: descriptionFormat.value,
        status: status.value,
        priority: priority.value,
        targetDate: targetDate.value || null,
        tags: tags.value,
        documentReferences: docRefs.value.map(r => ({ workspaceId: r.workspaceId, nodeId: r.nodeId })),
        attachmentIds: stagedAttachments.value.map(att => att.attachmentId),
      }))
      emit('saved', { projectId: res.projectId, requirementId: res.requirementId })
      return
    }

    if (!editBase) return
    const base = draftFrom(editBase)
    const payload: Record<string, unknown> = {}
    for (const field of ['title', 'description', 'descriptionFormat', 'status', 'priority', 'tags'] as const) {
      if (differs(field, draft, base)) payload[field] = field === 'title' ? draft.title.trim() : draft[field]
    }
    for (const field of ['targetDate'] as const) {
      if (differs(field, draft, base)) payload[field] = draft[field] || null
    }
    if (stagedAttachments.value.length)
      payload.addAttachmentIds = stagedAttachments.value.map(att => att.attachmentId)
    if (removedAttachmentIds.value.length)
      payload.removeAttachmentIds = [...removedAttachmentIds.value]

    const origKeys = new Set(base.docRefs.map(docKey))
    const nextKeys = new Set(docRefs.value.map(docKey))
    const addRefs = docRefs.value
      .filter(r => !origKeys.has(docKey(r)))
      .map(r => ({ workspaceId: r.workspaceId, nodeId: r.nodeId }))
    const removeRefs = base.docRefs
      .filter(r => !nextKeys.has(docKey(r)))
      .map(r => ({ workspaceId: r.workspaceId, nodeId: r.nodeId }))
    if (addRefs.length) payload.addDocumentReferences = addRefs
    if (removeRefs.length) payload.removeDocumentReferences = removeRefs

    if (!Object.keys(payload).length) {
      error.value = '没有需要保存的变更。'
      return
    }

    const res = await updateRequirement(
      { projectId: editBase.projectId, requirementId: editBase.requirementId },
      editBase.etag,
      withRequestId(payload),
    )
    emit('saved', { projectId: res.projectId, requirementId: res.requirementId })
  } catch (cause) {
    const message = taskError(cause)
    if (cause instanceof ApiError && cause.status === 412 && editBase) {
      try {
        reconcile(editBase, await readRequirement(editBase))
        error.value = conflicts.value.length ? '请确认冲突字段后保存。' : '已合并其他编辑者的更新。请核对后再次保存。'
      } catch { error.value = message }
    } else {
      if (cause instanceof ApiError && [401, 403, 404].includes(cause.status)) emit('denied')
      const field = cause instanceof ApiError ? cause.field : undefined
      const target = field === 'addDocumentReferences' || field === 'removeDocumentReferences' ? 'documentReferences'
        : field === 'attachmentIds' || field === 'addAttachmentIds' || field === 'removeAttachmentIds' || field === 'attachments'
          ? 'attachments'
          : field
      if (!(target && await dialog.value?.showFieldError(target, message))) error.value = message
    }
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <ManagedEditorDialog ref="dialog" :title="mode === 'create' ? '新建需求' : '编辑需求'" form-label="需求资料"
    :tabs="tabs" :busy="busy" :error="error" :submit-label="submitLabel"
    :submit-disabled="conflicts.length > 0 || attachmentsUploading"
    @submit="submit" @close="close">
    <template #notice>
      <div v-if="conflicts.length" class="requirement-conflicts" aria-label="需求编辑冲突">
        <fieldset v-for="conflict in conflicts" :key="conflict.label">
          <legend>{{ conflict.label }}</legend>
          <div><p>{{ displayConflict(conflict.keys[0], draft) }}</p><button type="button" class="secondary-button" :disabled="attachmentsUploading" @click="chooseConflict(conflict, 'local')">使用草稿</button></div>
          <div><p>{{ conflict.remoteText }}</p><button type="button" class="secondary-button" :disabled="attachmentsUploading" @click="chooseConflict(conflict, 'remote')">使用服务端</button></div>
        </fieldset>
      </div>
    </template>
    <template #basic><div class="req-form-grid">
      <label v-if="mode === 'create' && scope === 'all'" class="field full">
        <span>所属项目</span>
        <select v-model="projectId" class="input" required data-field="projectId">
          <option value="" disabled>请选择项目…</option>
          <option v-for="p in projects" :key="p.id" :value="p.id">{{ p.name }}</option>
        </select>
      </label>

      <label class="field full">
        <span>需求标题</span>
        <input v-model="title" class="input" maxlength="160" required data-field="title" placeholder="输入清晰的需求目标标题" />
      </label>

      <label class="field">
        <span>状态</span>
        <select v-model="status" class="input" data-field="status">
          <option v-for="(label, key) in REQUIREMENT_STATUS_LABELS" :key="key" :value="key">{{ label }}</option>
        </select>
      </label>

      <label class="field">
        <span>优先级</span>
        <select v-model="priority" class="input" data-field="priority">
          <option v-for="(label, key) in REQUIREMENT_PRIORITY_LABELS" :key="key" :value="key">{{ label }}</option>
        </select>
      </label>

      <label class="field">
        <span>目标交付日期（可选）</span>
        <input v-model="targetDate" type="date" class="input" data-field="targetDate" />
      </label>

      <div class="field full" data-field="tags">
        <span>标签</span>
        <TaskTagInput v-model="tags" :scope="projectId || scope" />
      </div>
    </div></template>

    <template #relations><div class="req-form-grid">
      <div class="field full">
        <div class="label-row">
          <span>关联文档</span>
          <button
            v-if="projectId"
            data-field="documentReferences"
            type="button"
            class="text-btn"
            @click="docPickerOpen = !docPickerOpen"
          >
            {{ docPickerOpen ? '收起文档选择器' : '+ 关联知识库文档' }}
          </button>
        </div>
        <div v-if="docRefs.length" class="doc-list">
          <span v-for="(d, idx) in docRefs" :key="`${d.workspaceId}:${d.nodeId}`" class="doc-chip">
            <TaskNewTabLink
              v-if="d.accessible && documentReferencePath(d.workspaceId, d.nodeId)"
              :path="documentReferencePath(d.workspaceId, d.nodeId)"
            >{{ d.name || d.nodeId.slice(0, 8) }}</TaskNewTabLink>
            <span v-else>{{ d.name || '受限文档' }}</span>
            <button type="button" class="chip-x" :aria-label="`移除文档引用：${d.name || d.nodeId.slice(0, 8)}`" @click="removeDocument(idx)">×</button>
          </span>
        </div>
        <div v-if="docPickerOpen && projectId" class="inline-picker">
          <TaskDocPicker :project-id="projectId" @pick="addDocument" />
        </div>
      </div>
    </div></template>

    <template #description>
      <div class="field full attachment-editor-field" data-field="attachments" @paste="forwardAttachmentPaste">
        <div data-field="description">
          <TaskRichEditor
            v-model="description"
            v-model:format="descriptionFormat"
            context-label="需求说明"
            :min-height="220"
          />
        </div>
        <TaskAttachmentsSection
          ref="attachmentsSection"
          title="需求附件"
          :project-id="projectId"
          :existing="draft.attachments"
          v-model:staged="stagedAttachments"
          v-model:removed-ids="removedAttachmentIds"
          :editable="true"
          :disabled="busy || hasAttachmentConflict"
          :default-expanded="true"
          :max-count="20"
          @uploading-change="attachmentsUploading = $event"
          @preview="openAttachmentPreview"
        />
      </div>
    </template>
  </ManagedEditorDialog>

  <AttachmentPreviewModal
    v-model:visible="previewVisible"
    v-model:active-key="previewKey"
    :items="previewItems"
    :all-items="previewItems"
    :context-title="title"
  />
</template>

<style scoped>
.req-form-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 12px 16px; }
.field { display: flex; flex-direction: column; gap: 6px; font-size: 13px; }
.full { grid-column: 1 / -1; }
.field > span, .label-row > span { color: var(--muted); font-weight: 500; }
.label-row { display: flex; align-items: center; justify-content: space-between; }
.input { min-height: var(--control-height); padding: 0 10px; border: 1px solid var(--control-border); border-radius: var(--control-radius); background-color: var(--surface); color: var(--ink); font-size: 13px; }
select.input { padding: 0 26px 0 10px; }
.doc-list { display: flex; flex-wrap: wrap; gap: 6px; }
.doc-chip { display: inline-flex; align-items: center; gap: 6px; padding: 3px 8px; border-radius: 6px; background: var(--sidebar); border: 1px solid var(--line); font-size: 12px; }
.chip-x { border: 0; background: transparent; cursor: pointer; color: var(--muted); padding: 0 2px; }
.text-btn { border: 0; background: transparent; color: var(--accent, #0f766e); cursor: pointer; font-size: 12.5px; }
.muted { color: var(--muted); font-size: 12.5px; }
.requirement-conflicts { overflow: auto; max-height: min(26vh, 240px); margin-block: 4px; }
.requirement-conflicts fieldset { min-width: 0; display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 8px; border: 1px solid var(--line); }
.requirement-conflicts p { margin-block: 0 6px; white-space: pre-wrap; overflow-wrap: anywhere; }
@media (max-width: 760px) {
  .req-form-grid { grid-template-columns: minmax(0, 1fr); }
  .chip-x, .text-btn { min-height: var(--tap-min, 44px); min-width: var(--tap-min, 44px); display: inline-flex; align-items: center; justify-content: center; }
}
</style>
