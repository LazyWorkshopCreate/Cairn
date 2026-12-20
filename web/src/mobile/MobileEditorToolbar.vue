<script setup lang="ts">
export type EditorToolbarAction =
  | 'h2'
  | 'bold'
  | 'italic'
  | 'code'
  | 'list'
  | 'link'
  | 'math'
  | 'undo'
  | 'redo'

defineProps<{
  language: 'markdown' | 'html'
  disabled?: boolean
}>()

const emit = defineEmits<{
  action: [kind: EditorToolbarAction]
}>()

const markdownButtons: { kind: EditorToolbarAction; label: string; title: string }[] = [
  { kind: 'h2', label: 'H2', title: '二级标题' },
  { kind: 'bold', label: 'B', title: '加粗' },
  { kind: 'italic', label: 'I', title: '斜体' },
  { kind: 'code', label: '</>', title: '行内代码' },
  { kind: 'list', label: '• 列表', title: '无序列表' },
  { kind: 'link', label: '链接', title: '插入链接' },
  { kind: 'math', label: '∑ 公式', title: '插入公式' },
  { kind: 'undo', label: '撤销', title: '撤销' },
  { kind: 'redo', label: '重做', title: '重做' },
]

const htmlButtons: { kind: EditorToolbarAction; label: string; title: string }[] = [
  { kind: 'h2', label: '<h2>', title: '插入二级标题' },
  { kind: 'bold', label: '<strong>', title: '插入加粗标签' },
  { kind: 'code', label: '<code>', title: '插入代码标签' },
  { kind: 'undo', label: '撤销', title: '撤销' },
  { kind: 'redo', label: '重做', title: '重做' },
]
</script>

<template>
  <div class="mobile-editor-toolbar" role="toolbar" aria-label="源码快捷格式栏">
    <div class="mobile-editor-toolbar-track">
      <button
        v-for="item in (language === 'markdown' ? markdownButtons : htmlButtons)"
        :key="item.kind"
        type="button"
        class="mobile-editor-toolbar-btn"
        :title="item.title"
        :aria-label="item.title"
        :disabled="disabled"
        @mousedown.prevent
        @pointerdown.prevent
        @click="emit('action', item.kind)"
      >
        {{ item.label }}
      </button>
    </div>
  </div>
</template>

<style scoped>
.mobile-editor-toolbar {
  flex: none;
  min-height: 48px;
  border-top: 1px solid var(--line);
  background: var(--surface, #fff);
  padding: 4px max(8px, var(--safe-right)) calc(4px + var(--safe-bottom)) max(8px, var(--safe-left));
  z-index: 45;
}
.mobile-editor-toolbar-track {
  display: flex;
  align-items: center;
  gap: 6px;
  overflow-x: auto;
  scrollbar-width: none;
}
.mobile-editor-toolbar-track::-webkit-scrollbar {
  display: none;
}
.mobile-editor-toolbar-btn {
  flex: none;
  min-width: var(--tap-min, 44px);
  min-height: var(--tap-min, 44px);
  padding: 0 11px;
  border: 1px solid var(--line);
  border-radius: var(--control-radius, 6px);
  background: #f8faf9;
  color: var(--ink-2, #353b44);
  font-size: 13px;
  font-weight: 650;
  white-space: nowrap;
}
.mobile-editor-toolbar-btn:active:not(:disabled),
.mobile-editor-toolbar-btn:hover:not(:disabled) {
  background: var(--accent-soft, #edf4f1);
  border-color: var(--accent, #0b6b5f);
  color: var(--accent, #0b6b5f);
}
</style>
