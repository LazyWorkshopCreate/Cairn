<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { ApiError } from '../api'
import { layoutState } from '../mobile/layout'
import AttachmentThumbnail from '../shared/AttachmentThumbnail.vue'
import TaskNewTabLink from './TaskNewTabLink.vue'
import {
  deleteStagedTaskAttachment,
  uploadStagedTaskAttachment,
} from './taskAttachments'
import { formatFileSize, taskError, type AttachmentView } from './tasksApi'

const props = withDefaults(
  defineProps<{
    title?: string
    projectId: string
    existing?: AttachmentView[]
    staged?: AttachmentView[]
    removedIds?: string[]
    editable?: boolean
    disabled?: boolean
    defaultExpanded?: boolean
    maxCount?: number
  }>(),
  {
    title: '任务附件',
    existing: () => [],
    staged: () => [],
    removedIds: () => [],
    editable: false,
    disabled: false,
    defaultExpanded: true,
    maxCount: 20,
  },
)

const emit = defineEmits<{
  'update:staged': [items: AttachmentView[]]
  'update:removedIds': [ids: string[]]
  'uploading-change': [uploading: boolean]
  download: [attachment: AttachmentView]
  preview: [attachment: AttachmentView]
}>()

const compact = computed(() => layoutState.level === 'compact')
const expanded = ref(props.defaultExpanded)
const fileInput = ref<HTMLInputElement | null>(null)
const uploadingFiles = ref<string[]>([])
const deletingIds = ref<string[]>([])
const error = ref('')
const dragDepth = ref(0)
let scopeToken = 0
let disposed = false
let uploadQueue: Promise<void> = Promise.resolve()
let stagedMirror: AttachmentView[] = [...props.staged]
watch(() => props.staged, next => { stagedMirror = [...next] })
watch(() => props.projectId, () => { scopeToken += 1 })
onBeforeUnmount(() => {
  disposed = true
  scopeToken += 1
})

const activeExistingCount = computed(() =>
  props.existing.filter(item => !props.removedIds.includes(item.attachmentId)).length,
)
const totalCount = computed(() => activeExistingCount.value + props.staged.length)
const isUploading = computed(() => uploadingFiles.value.length > 0 || deletingIds.value.length > 0)
const canAcceptMore = computed(() => props.editable && !props.disabled && !!props.projectId && totalCount.value < props.maxCount)
const dropActive = computed(() => dragDepth.value > 0 && props.editable && canAcceptMore.value)

watch(isUploading, val => {
  emit('uploading-change', val)
})

function triggerUpload() {
  if (!props.editable || props.disabled || !props.projectId) return
  expanded.value = true
  error.value = ''
  fileInput.value?.click()
}

async function onFilesSelected(event: Event) {
  const input = event.target as HTMLInputElement
  const files = Array.from(input.files ?? [])
  input.value = ''
  await uploadFiles(files)
}

async function uploadFiles(files: File[]) {
  if (!files.length || !props.editable || !props.projectId || props.disabled) return

  error.value = ''
  expanded.value = true
  const originProjectId = props.projectId
  const token = scopeToken
  const run = async () => {
    for (const file of files) {
      if (disposed || token !== scopeToken || props.projectId !== originProjectId) return
      if (activeExistingCount.value + stagedMirror.length >= props.maxCount) {
        error.value = `附件数量不能超过 ${props.maxCount} 个。`
        break
      }
      uploadingFiles.value = [...uploadingFiles.value, file.name]
      try {
        const uploaded = await uploadStagedTaskAttachment(originProjectId, file)
        if (disposed || token !== scopeToken || props.projectId !== originProjectId) {
          await deleteStagedTaskAttachment(originProjectId, uploaded.attachmentId).catch(() => {})
          continue
        }
        // Read the authoritative mirror after the await so overlapping batches never clobber.
        stagedMirror = [...stagedMirror, uploaded]
        emit('update:staged', stagedMirror)
      } catch (e) {
        if (!disposed && token === scopeToken) {
          error.value = e instanceof Error && !(e instanceof ApiError) ? e.message : taskError(e)
        }
      } finally {
        uploadingFiles.value = uploadingFiles.value.filter(name => name !== file.name)
      }
    }
  }
  const batch = uploadQueue.then(run, run)
  uploadQueue = batch.catch(() => {})
  await batch
}

function pad(value: number) {
  return String(value).padStart(2, '0')
}

function screenshotName(file: File) {
  const now = new Date()
  const stamp = `${now.getFullYear()}${pad(now.getMonth() + 1)}${pad(now.getDate())}-`
    + `${pad(now.getHours())}${pad(now.getMinutes())}${pad(now.getSeconds())}`
  const subtype = (file.type.split('/')[1] || 'png').replace('jpeg', 'jpg').replace(/[^a-z0-9]/gi, '') || 'png'
  return `screenshot-${stamp}.${subtype}`
}

function clipboardFiles(event: ClipboardEvent): File[] {
  const clipboard = event.clipboardData
  if (!clipboard) return []
  const files: File[] = []
  for (const item of Array.from(clipboard.items ?? [])) {
    if (item.kind !== 'file') continue
    const file = item.getAsFile()
    if (file) files.push(file)
  }
  if (!files.length) files.push(...Array.from(clipboard.files ?? []))
  return files.map(file => {
    const named = file.name.trim()
    if (named || !file.type.startsWith('image/')) return file
    return new File([file], screenshotName(file), { type: file.type })
  })
}

function handlePaste(event: ClipboardEvent): boolean {
  if (!props.editable || props.disabled || !props.projectId) return false
  const files = clipboardFiles(event)
  if (!files.length) return false
  if (activeExistingCount.value + props.staged.length >= props.maxCount) {
    error.value = `附件数量不能超过 ${props.maxCount} 个。`
    event.preventDefault()
    return true
  }
  event.preventDefault()
  void uploadFiles(files)
  return true
}

function hasDraggedFiles(event: DragEvent) {
  return Array.from(event.dataTransfer?.types ?? []).includes('Files')
}

function rejectionMessage() {
  if (!props.editable) return '当前附件区域为只读。'
  if (props.disabled) return '当前附件区域不可编辑。'
  if (!props.projectId) return '请先选择项目。'
  if (totalCount.value >= props.maxCount) return `附件数量不能超过 ${props.maxCount} 个。`
  return ''
}

function onDragEnter(event: DragEvent) {
  if (!hasDraggedFiles(event)) return
  // Always block browser navigation to the dropped file, even when the zone rejects it.
  event.preventDefault()
  if (!canAcceptMore.value) {
    error.value = rejectionMessage()
    return
  }
  dragDepth.value += 1
}

function onDragOver(event: DragEvent) {
  if (!hasDraggedFiles(event)) return
  event.preventDefault()
  if (event.dataTransfer) event.dataTransfer.dropEffect = canAcceptMore.value ? 'copy' : 'none'
}

function onDragLeave(event: DragEvent) {
  if (!dragDepth.value) return
  event.preventDefault()
  dragDepth.value = Math.max(0, dragDepth.value - 1)
}

function onDrop(event: DragEvent) {
  if (!hasDraggedFiles(event)) return
  event.preventDefault()
  dragDepth.value = 0
  if (!canAcceptMore.value) {
    error.value = rejectionMessage()
    return
  }
  const files = Array.from(event.dataTransfer?.files ?? [])
  if (files.length) void uploadFiles(files)
}

function invalidatePendingUploads() {
  scopeToken += 1
  stagedMirror = [...props.staged]
}

defineExpose({ handlePaste, uploadFiles, invalidatePendingUploads })

async function removeStaged(att: AttachmentView) {
  if (!props.editable || props.disabled || !props.projectId || deletingIds.value.includes(att.attachmentId)) return
  const originProjectId = props.projectId
  const token = scopeToken
  error.value = ''
  deletingIds.value = [...deletingIds.value, att.attachmentId]
  try {
    await deleteStagedTaskAttachment(originProjectId, att.attachmentId)
    if (!disposed && token === scopeToken && props.projectId === originProjectId) {
      stagedMirror = stagedMirror.filter(item => item.attachmentId !== att.attachmentId)
      emit('update:staged', stagedMirror)
    }
  } catch (e) {
    if (!disposed && token === scopeToken) error.value = taskError(e)
  } finally {
    deletingIds.value = deletingIds.value.filter(id => id !== att.attachmentId)
  }
}

function toggleRemoveExisting(att: AttachmentView) {
  if (!props.editable || props.disabled) return
  const exists = props.removedIds.includes(att.attachmentId)
  emit(
    'update:removedIds',
    exists
      ? props.removedIds.filter(id => id !== att.attachmentId)
      : [...props.removedIds, att.attachmentId],
  )
}

function attachmentPath(att: AttachmentView) {
  return `/tasks/${encodeURIComponent(att.projectId)}/attachments/${encodeURIComponent(att.attachmentId)}`
}
</script>

<template>
  <section
    class="attachments-box"
    :class="{ 'is-compact': compact, 'is-dragging': dropActive }"
    @dragenter="onDragEnter"
    @dragover="onDragOver"
    @dragleave="onDragLeave"
    @drop="onDrop"
  >
    <header class="attachments-head">
      <button
        type="button"
        class="collapse-toggle"
        :aria-expanded="expanded"
        @click="expanded = !expanded"
      >
        <span class="chevron" :class="{ expanded }" aria-hidden="true">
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
        <span class="section-title">{{ title }}</span>
        <span class="count-badge">{{ totalCount }}</span>
      </button>

      <div v-if="editable" class="head-actions">
        <button
          type="button"
          class="secondary-button upload-btn"
          :disabled="disabled || !projectId || totalCount >= maxCount"
          @click="triggerUpload"
        >
          + 上传附件
        </button>
        <input
          ref="fileInput"
          type="file"
          class="sr-only"
          multiple
          :disabled="disabled"
          @change="onFilesSelected"
        />
      </div>
    </header>

    <p v-if="error" class="att-error" role="alert">{{ error }}</p>
    <p v-if="dropActive" class="att-drop-hint" role="status">松开以上传附件</p>

    <div v-if="expanded" class="attachments-body">
      <ul v-if="existing.length || staged.length || uploadingFiles.length" class="attachment-list">
        <li
          v-for="att in existing"
          :key="'e-' + att.attachmentId"
          class="attachment-row"
          :class="{ removed: removedIds.includes(att.attachmentId) }"
        >
          <div class="att-main">
            <AttachmentThumbnail
              :file-name="att.fileName"
              :content-type="att.contentType"
              :content-path="att.contentPath"
              :size-bytes="att.sizeBytes"
            />
            <button
              type="button"
              class="att-name att-name-btn"
              :title="att.fileName"
              :disabled="removedIds.includes(att.attachmentId)"
              @click="emit('preview', att)"
            >{{ att.fileName }}</button>
            <span class="att-size">{{ formatFileSize(att.sizeBytes) }}</span>
          </div>

          <div class="att-actions">
            <button
              v-if="!removedIds.includes(att.attachmentId)"
              type="button"
              class="att-link-btn"
              @click="emit('preview', att)"
            >
              {{ att.previewable ? '预览' : '打开' }}
            </button>
            <TaskNewTabLink
              v-if="!removedIds.includes(att.attachmentId)"
              :path="attachmentPath(att)"
              class="att-link-btn att-newtab"
              title="在新标签页打开"
            >↗</TaskNewTabLink>
            <button
              v-if="!editable"
              type="button"
              class="att-link-btn"
              @click="emit('download', att)"
            >
              下载
            </button>
            <button
              v-if="editable"
              type="button"
              class="att-link-btn"
              :class="{ danger: !removedIds.includes(att.attachmentId) }"
              :disabled="disabled"
              @click="toggleRemoveExisting(att)"
            >
              {{ removedIds.includes(att.attachmentId) ? '撤销移除' : '移除' }}
            </button>
          </div>
        </li>

        <li v-for="att in staged" :key="'s-' + att.attachmentId" class="attachment-row">
          <div class="att-main">
            <AttachmentThumbnail
              :file-name="att.fileName"
              :content-type="att.contentType"
              :content-path="att.contentPath"
              :size-bytes="att.sizeBytes"
            />
            <button
              type="button"
              class="att-name att-name-btn"
              :title="att.fileName"
              @click="emit('preview', att)"
            >{{ att.fileName }}</button>
            <span class="att-size">{{ formatFileSize(att.sizeBytes) }}</span>
          </div>

          <div class="att-actions">
            <button
              type="button"
              class="att-link-btn"
              @click="emit('preview', att)"
            >
              {{ att.previewable ? '预览' : '打开' }}
            </button>
            <TaskNewTabLink
              :path="attachmentPath(att)"
              class="att-link-btn att-newtab"
              title="在新标签页打开"
            >↗</TaskNewTabLink>
            <button
              v-if="editable"
              type="button"
              class="att-link-btn danger"
              :disabled="disabled || deletingIds.includes(att.attachmentId)"
              @click="removeStaged(att)"
            >
              {{ deletingIds.includes(att.attachmentId) ? '移除中…' : '移除' }}
            </button>
          </div>
        </li>

        <li v-for="name in uploadingFiles" :key="'u-' + name" class="attachment-row is-uploading">
          <div class="att-main">
            <span class="att-name">{{ name }}</span>
            <span class="att-size">上传中…</span>
          </div>
        </li>
      </ul>

      <p v-else class="att-empty">暂无附件</p>
    </div>
  </section>
</template>

<style scoped>
.attachments-box {
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--sidebar);
  overflow: hidden;
  min-width: 0;
}

.attachments-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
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
  text-align: left;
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

.upload-btn {
  min-height: var(--ctrl-h, 28px);
  padding: 0 10px;
  font-size: 12px;
}

.att-error {
  margin: 0 10px 8px;
  padding: 6px 10px;
  border-radius: 6px;
  background: #fbeceb;
  color: var(--danger);
  font-size: 12px;
}

.attachments-body {
  border-top: 1px solid var(--line);
  background: var(--surface);
}

.attachment-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: grid;
}

.attachment-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  padding: 8px 12px;
  border-bottom: 1px solid var(--line-soft);
  min-width: 0;
}

.attachment-row:last-child {
  border-bottom: 0;
}

.attachment-row.removed .att-name {
  text-decoration: line-through;
  color: var(--muted);
}

.attachment-row.is-uploading {
  opacity: 0.72;
}

.att-main {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
  flex: 1;
}

.clip-icon {
  width: 14px;
  height: 14px;
  flex: none;
  color: var(--muted);
}

.att-name {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  color: var(--ink);
  font-size: 12.5px;
  font-weight: 550;
}

.att-name-btn {
  padding: 2px 4px;
  border: 0;
  background: transparent;
  text-align: left;
  border-radius: 4px;
}

.att-name-btn:hover:not(:disabled) {
  background: var(--accent-soft);
}

.att-name-btn:disabled {
  cursor: default;
}

.att-size {
  flex: none;
  color: var(--muted);
  font-size: 11.5px;
  font-variant-numeric: tabular-nums;
}

.att-actions {
  display: inline-flex;
  align-items: center;
  gap: 8px;
  flex: none;
}

.att-link-btn {
  display: inline-flex;
  align-items: center;
  border: 0;
  background: transparent;
  color: var(--accent);
  font-size: 12px;
  font-weight: 600;
  padding: 2px 6px;
  min-height: 24px;
  border-radius: 4px;
  text-decoration: none;
}

.att-link-btn:hover:not(:disabled) {
  background: var(--accent-soft);
}

.att-link-btn.danger {
  color: var(--danger);
}

.att-link-btn.danger:hover:not(:disabled) {
  background: #fef2f2;
}

.att-empty {
  margin: 0;
  padding: 10px 12px;
  color: var(--muted);
  font-size: 12px;
}

.attachments-box.is-compact .collapse-toggle,
.attachments-box.is-compact .upload-btn,
.attachments-box.is-compact .att-link-btn,
.attachments-box.is-compact .att-name-btn {
  min-height: var(--tap-min, 44px);
  font-size: 14px;
}

.attachments-box.is-dragging {
  border-color: var(--accent);
  box-shadow: inset 0 0 0 1px var(--accent);
}

.att-drop-hint {
  margin: 0 10px 8px;
  padding: 10px 12px;
  border: 1px dashed var(--accent);
  border-radius: 6px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 12px;
  text-align: center;
}

.att-newtab {
  min-width: 24px;
  justify-content: center;
}
</style>
