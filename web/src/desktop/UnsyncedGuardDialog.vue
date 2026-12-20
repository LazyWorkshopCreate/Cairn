<script setup lang="ts">
import { ElDialog } from 'element-plus'
import type { UnsyncedSummary } from './session'

defineProps<{
  open: boolean
  title: string
  actionLabel: string
  summary: UnsyncedSummary | null
  busy: boolean
  error: string
}>()

const emit = defineEmits<{
  cancel: []
  exportAndContinue: []
  discardAndContinue: []
}>()
</script>

<template>
  <ElDialog
    :model-value="open"
    :title="title"
    width="min(92vw, 480px)"
    :close-on-click-modal="false"
    :show-close="false"
  >
    <div v-if="summary" class="unsynced-guard-body">
      <p>
        当前仍有 <strong>{{ summary.pendingOps }}</strong> 项待同步修改、
        <strong>{{ summary.conflicts }}</strong> 个未解决冲突、
        <strong>{{ summary.editorBuffers ?? 0 }}</strong> 份未保存编辑。继续{{ actionLabel }}将清除本机离线缓存与未同步草稿。
      </p>
      <ul v-if="summary.workspaces.length" class="unsynced-guard-list">
        <li v-for="ws in summary.workspaces" :key="ws.workspaceId">
          <span>{{ ws.workspaceName }}</span>
          <small>待同步 {{ ws.pendingOps }} · 冲突 {{ ws.conflicts }} · 未保存 {{ ws.editorBuffers ?? 0 }}</small>
        </li>
      </ul>
      <p v-if="error" class="form-error" role="alert">{{ error }}</p>
    </div>
    <template #footer>
      <div class="dialog-actions">
        <button type="button" class="secondary-button" :disabled="busy" @click="emit('cancel')">取消</button>
        <button type="button" class="secondary-button" :disabled="busy" @click="emit('exportAndContinue')">
          {{ busy ? '处理中…' : `导出草稿后${actionLabel}` }}
        </button>
        <button type="button" class="danger-button" :disabled="busy" @click="emit('discardAndContinue')">
          {{ busy ? '处理中…' : `放弃未同步内容并${actionLabel}` }}
        </button>
      </div>
    </template>
  </ElDialog>
</template>
