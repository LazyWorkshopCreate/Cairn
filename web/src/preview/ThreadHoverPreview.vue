<script setup lang="ts">
import { computed } from 'vue'
import type { DiscussionThread } from '../discussions'
import type { ClientRectLike } from './annotationLayer'
import { computeFloatingPosition } from './floatingPosition'

const props = defineProps<{
  thread: DiscussionThread | null
  rect: ClientRectLike | null
}>()

const emit = defineEmits<{
  mouseenter: []
  mouseleave: []
  openPanel: [threadId: string]
}>()

const positionStyle = computed(() => {
  const pos = computeFloatingPosition(props.rect ?? undefined, { width: 300, height: 150 })
  return { left: `${pos.left}px`, top: `${pos.top}px` }
})

const previewComments = computed(() => (props.thread?.comments ?? []).slice(0, 3))
const hiddenCount = computed(() => {
  const total = props.thread?.commentCount ?? previewComments.value.length
  return Math.max(0, total - previewComments.value.length)
})
</script>

<template>
  <Teleport to="body">
    <div
      v-if="thread"
      class="thread-hover-preview"
      :style="positionStyle"
      role="button"
      tabindex="0"
      aria-label="批注内容预览，按回车打开讨论面板"
      @mouseenter="emit('mouseenter')"
      @mouseleave="emit('mouseleave')"
      @click="emit('openPanel', thread.id)"
      @keydown.enter.prevent="emit('openPanel', thread.id)"
      @keydown.space.prevent="emit('openPanel', thread.id)"
    >
      <div class="thread-hover-head">
        <span v-if="thread.quoteExcerpt" class="thread-hover-quote">“{{ thread.quoteExcerpt }}”</span>
        <span v-else class="thread-hover-quote">批注讨论</span>
        <span class="thread-hover-hint">点击打开面板</span>
      </div>
      <ul v-if="previewComments.length" class="thread-hover-list">
        <li v-for="comment in previewComments" :key="comment.id" :class="{ 'is-deleted': comment.deleted }">
          <div class="thread-hover-meta">
            <strong>{{ comment.authorDisplayName || '已移除' }}</strong>
            <time :datetime="comment.createdAt">{{ new Date(comment.createdAt).toLocaleString('zh-CN', { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit' }) }}</time>
          </div>
          <p class="thread-hover-body">{{ comment.body }}</p>
        </li>
      </ul>
      <p v-else class="thread-hover-empty">共 {{ thread.commentCount }} 条评论，点击查看详情</p>
      <p v-if="hiddenCount > 0" class="thread-hover-more">还有 {{ hiddenCount }} 条回复，点击查看全部</p>
    </div>
  </Teleport>
</template>

<style scoped>
.thread-hover-preview {
  position: fixed;
  z-index: 2050;
  width: min(300px, calc(100vw - 20px));
  border: 1px solid #d2ddd9;
  border-radius: 10px;
  padding: 9px 11px;
  background: #ffffff;
  color: #18332d;
  box-shadow: 0 10px 26px rgba(18, 30, 27, 0.16);
  cursor: pointer;
}
.thread-hover-preview:focus-visible {
  outline: 2px solid #0b6b5f;
  outline-offset: 2px;
}
.thread-hover-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding-bottom: 6px;
  border-bottom: 1px solid #e7eeec;
}
.thread-hover-quote {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-size: 11.5px;
  font-weight: 600;
  color: #6b4e08;
}
.thread-hover-hint {
  flex: none;
  font-size: 11px;
  color: #0b6b5f;
}
.thread-hover-list {
  list-style: none;
  margin: 6px 0 0;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 6px;
}
.thread-hover-list li + li {
  border-top: 1px dashed #e7eeec;
  padding-top: 6px;
}
.thread-hover-list li.is-deleted {
  color: var(--muted, #6b7280);
  font-style: italic;
}
.thread-hover-meta {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 6px;
  font-size: 11px;
  color: #5b716b;
}
.thread-hover-meta strong {
  color: #18332d;
  font-weight: 600;
}
.thread-hover-body {
  margin: 3px 0 0;
  font-size: 12.5px;
  line-height: 1.5;
  display: -webkit-box;
  -webkit-line-clamp: 3;
  -webkit-box-orient: vertical;
  overflow: hidden;
  white-space: pre-wrap;
  word-break: break-word;
}
.thread-hover-empty,
.thread-hover-more {
  margin: 6px 0 0;
  font-size: 11.5px;
  color: #5b716b;
}
</style>
