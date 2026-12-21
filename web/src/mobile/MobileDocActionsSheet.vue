<script setup lang="ts">
import type { FileNode } from '../api'
import BottomSheet from './BottomSheet.vue'

export interface DocIndexInfo {
  revisionId: string
  textIndexed: boolean
  generationState: string
  summary: string | null
  tags: string[]
  model: string | null
}

defineProps<{
  open: boolean
  selected: FileNode | null
  fileIsText: boolean
  canWrite: boolean
  offline?: boolean
  canShare: boolean
  canCreateTask?: boolean
  canEditMetadata: boolean
  fileIndex: DocIndexInfo | null
  indexError: string
  currentRevisionNumber: number | null
  previewTheme: 'light' | 'dark'
  openThreadCount: number
  isHistorical: boolean
}>()

const emit = defineEmits<{
  close: []
  'toggle-theme': []
  fullscreen: []
  'open-discussion': []
  history: []
  reload: []
  'edit-metadata': []
  'search-tag': [tag: string]
  download: []
  'create-task': []
  share: []
  'replace-image': []
  'copy-image-path': []
  rename: []
  remove: []
}>()

function stateLabel(index: DocIndexInfo | null): string {
  const indexed = index?.textIndexed ? '正文已索引' : '正文等待索引'
  const gen = index?.generationState === 'complete'
    ? '摘要已生成'
    : index?.generationState === 'retrying'
      ? '生成失败，正在重试'
      : index?.generationState === 'empty'
        ? '无可摘要文本'
        : '等待摘要生成'
  return `${indexed} · ${gen}`
}
</script>

<template>
  <BottomSheet
    :open="open"
    :title="selected?.name ?? '文档操作'"
    :description="selected?.path"
    @close="emit('close')"
  >
    <slot name="browse" />
    <div v-if="selected" class="mobile-doc-sheet">
      <section v-if="fileIsText || selected.description || selected.tags.length" class="mobile-doc-info-card" aria-label="文档信息与 AI 摘要">
        <p class="mobile-doc-info-status">{{ stateLabel(fileIndex) }}</p>
        <p class="mobile-doc-info-text">
          <strong>AI 摘要：</strong>{{ fileIndex?.summary || '暂无自动摘要' }}
        </p>
        <p v-if="selected.description" class="mobile-doc-info-text">
          <strong>人工简介：</strong>{{ selected.description }}
        </p>
        <div v-if="fileIndex?.tags.length || selected.tags.length" class="mobile-doc-tags">
          <button
            v-for="tag in [...new Set([...(fileIndex?.tags ?? []), ...selected.tags])]"
            :key="tag"
            type="button"
            class="mobile-doc-tag"
            @click="emit('search-tag', tag)"
          >
            # {{ tag }}
          </button>
        </div>
        <p v-if="indexError" class="form-error" role="alert">{{ indexError }}</p>
        <button
          v-if="canWrite && !offline && (fileIsText || canEditMetadata)"
          type="button"
          class="secondary-button mobile-doc-edit-btn"
          @click="emit('edit-metadata')"
        >
          编辑人工简介与标签
        </button>
      </section>

      <div v-if="fileIsText || selected.kind !== 0" class="mobile-doc-group" role="group" aria-label="阅读与协作">
        <span class="mobile-doc-group-title">阅读与协作</span>
        <div class="mobile-actions">
          <button v-if="fileIsText" type="button" class="mobile-action" @click="emit('toggle-theme')">
            切换预览主题：当前{{ previewTheme === 'dark' ? '深色' : '浅色' }}
          </button>
          <button v-if="fileIsText" type="button" class="mobile-action" @click="emit('fullscreen')">全屏阅读</button>
          <button v-if="fileIsText" type="button" class="mobile-action" @click="emit('open-discussion')">
            讨论与批注<template v-if="openThreadCount > 0"> ({{ openThreadCount }})</template>
          </button>
          <button v-if="selected.kind !== 0" type="button" class="mobile-action" @click="emit('history')">
            历史版本<template v-if="currentRevisionNumber !== null"> (v{{ currentRevisionNumber }})</template>
          </button>
          <button v-if="canWrite && !offline && fileIsText && !isHistorical" type="button" class="mobile-action" @click="emit('reload')">
            重新载入服务器版本
          </button>
        </div>
      </div>

      <div class="mobile-doc-group" role="group" aria-label="文件与维护">
        <span class="mobile-doc-group-title">文件与维护</span>
        <div class="mobile-actions">
          <button v-if="selected.kind !== 0 && !selected.previewOnly" type="button" class="mobile-action" @click="emit('download')">下载文件</button>
          <button v-if="canCreateTask" type="button" class="mobile-action" @click="emit('create-task')">从文档建任务</button>
          <button v-if="canShare" type="button" class="mobile-action" @click="emit('share')">分享…</button>
          <button v-if="canWrite && selected.kind === 3" type="button" class="mobile-action" @click="emit('replace-image')">替换图片</button>
          <button v-if="selected.kind === 3" type="button" class="mobile-action" @click="emit('copy-image-path')">复制图片路径</button>
          <button v-if="canWrite && !offline" type="button" class="mobile-action" @click="emit('rename')">重命名</button>
          <button v-if="canWrite && !offline" type="button" class="mobile-action danger" @click="emit('remove')">删除</button>
        </div>
      </div>
    </div>
  </BottomSheet>
</template>

<style scoped>
.mobile-doc-sheet {
  display: grid;
  gap: 14px;
}
.mobile-doc-info-card {
  display: grid;
  gap: 8px;
  padding: 12px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: #f8fbf9;
}
.mobile-doc-info-status {
  margin: 0;
  color: var(--accent, #0b6b5f);
  font-size: 12px;
  font-weight: 700;
}
.mobile-doc-info-text {
  margin: 0;
  color: var(--ink-2, #353b44);
  font-size: 14px;
  line-height: 1.55;
  overflow-wrap: anywhere;
}
.mobile-doc-tags {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
}
.mobile-doc-tag {
  min-height: var(--tap-min, 44px);
  padding: 6px 12px;
  border: 1px solid #c7dfd6;
  border-radius: 999px;
  background: #eef6f2;
  color: var(--accent, #0b6b5f);
  font-size: 14px;
  font-weight: 600;
}
.mobile-doc-edit-btn {
  min-height: var(--tap-min, 44px);
  width: 100%;
  font-size: 14px;
}
.mobile-doc-group {
  display: grid;
  gap: 6px;
}
.mobile-doc-group-title {
  color: var(--muted, #6b7280);
  font-size: 12px;
  font-weight: 700;
}
</style>
