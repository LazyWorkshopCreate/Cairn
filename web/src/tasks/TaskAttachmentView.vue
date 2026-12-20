<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { ApiError } from '../api'
import AttachmentPreviewStage from '../shared/AttachmentPreviewStage.vue'
import { fromTaskAttachment } from '../shared/attachmentPreview'
import { downloadTaskAttachment, readTaskAttachment } from './taskAttachments'
import { formatFileSize, taskError, type AttachmentView } from './tasksApi'

const props = defineProps<{
  projectId: string
  attachmentId: string
}>()

const attachment = ref<AttachmentView | null>(null)
const loading = ref(false)
const downloading = ref(false)
const error = ref('')
const stage = ref<InstanceType<typeof AttachmentPreviewStage> | null>(null)
let loadSeq = 0

const previewItem = computed(() => attachment.value ? fromTaskAttachment(attachment.value) : null)

async function loadPreview() {
  const seq = ++loadSeq
  attachment.value = null
  error.value = ''
  loading.value = true
  try {
    const file = await readTaskAttachment(props.projectId, props.attachmentId)
    if (seq !== loadSeq) return
    attachment.value = file
  } catch (caught) {
    if (seq !== loadSeq) return
    if (caught instanceof ApiError && [401, 403, 404].includes(caught.status)) attachment.value = null
    error.value = caught instanceof Error && !(caught instanceof ApiError) ? caught.message : taskError(caught)
  } finally {
    if (seq === loadSeq) loading.value = false
  }
}

watch(() => [props.projectId, props.attachmentId], loadPreview, { immediate: true })

async function verifyWhenVisible() {
  if (document.hidden || loading.value || !attachment.value) return
  const seq = loadSeq
  try {
    await readTaskAttachment(props.projectId, props.attachmentId)
  } catch (caught) {
    if (seq !== loadSeq || !(caught instanceof ApiError) || ![401, 403, 404].includes(caught.status)) return
    attachment.value = null
    error.value = taskError(caught)
  }
}

onMounted(() => document.addEventListener('visibilitychange', verifyWhenVisible))
onBeforeUnmount(() => {
  document.removeEventListener('visibilitychange', verifyWhenVisible)
  loadSeq++
})

async function handleDownload() {
  if (!attachment.value || downloading.value) return
  const seq = loadSeq
  downloading.value = true
  error.value = ''
  try {
    await downloadTaskAttachment(attachment.value)
  } catch (caught) {
    if (seq === loadSeq) {
      error.value = caught instanceof Error && !(caught instanceof ApiError) ? caught.message : taskError(caught)
    }
  } finally {
    downloading.value = false
  }
}
</script>

<template>
  <main class="attachment-page">
    <h1>{{ attachment?.fileName ?? '任务附件' }}</h1>
    <div v-if="attachment" class="preview-toolbar">
      <span>{{ formatFileSize(attachment.sizeBytes) }}</span>
      <button
        v-if="attachment.previewKind === 'image'"
        type="button"
        class="secondary-button"
        @click="stage?.toggleActualSize()"
      >
        原始比例
      </button>
      <button type="button" class="primary-button" :disabled="downloading" @click="handleDownload">
        {{ downloading ? '正在下载…' : '下载附件' }}
      </button>
    </div>
    <p v-if="error" class="preview-error" role="alert">{{ error }}</p>
    <p v-else-if="loading" class="preview-loading" role="status">正在加载附件预览…</p>
    <AttachmentPreviewStage v-else ref="stage" :item="previewItem" class="standalone-stage" />
  </main>
</template>

<style scoped>
.attachment-page {
  width: min(100%, 1040px);
  height: 100dvh;
  display: flex;
  flex-direction: column;
  margin: 0 auto;
  padding: clamp(16px, 4vw, 32px);
  box-sizing: border-box;
}

.attachment-page h1 {
  margin: 0 0 12px;
  font-size: 22px;
  overflow-wrap: anywhere;
}

.preview-toolbar {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
  margin-bottom: 12px;
}

.preview-toolbar span {
  margin-inline-end: auto;
  color: var(--muted);
}

.preview-stage {
  flex: 1;
  min-height: 0;
}

.standalone-stage {
  flex: 1;
  min-height: 0;
  border-radius: 8px;
  overflow: hidden;
}

.preview-error {
  margin: 0;
  padding: 10px 12px;
  border-radius: var(--control-radius);
  background: #fbeceb;
  color: var(--danger);
  font-size: 13px;
}

.preview-loading {
  margin: auto;
  padding: 40px 12px;
  color: var(--muted);
}

@media (max-width: 760px) {
  .preview-toolbar .primary-button,
  .preview-toolbar .secondary-button {
    min-height: var(--tap-min, 44px);
  }
}
</style>
