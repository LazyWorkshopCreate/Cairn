<script setup lang="ts">
import { computed, nextTick, onMounted, ref, watch } from 'vue'
import 'katex/dist/katex.min.css'
import { openExternal } from '../desktop/bridge'
import { isDesktopShell } from '../platform'
import { renderMathInElement } from '../preview/mathRenderer'
import { renderTaskRichHtml } from './taskRichContent'
import type { RichTextFormat } from './tasksApi'

const props = withDefaults(
  defineProps<{
    content?: string | null
    format?: RichTextFormat | null
    emptyText?: string
  }>(),
  {
    content: '',
    format: 'markdown',
    emptyText: '',
  },
)

const containerRef = ref<HTMLElement | null>(null)
const safeHtml = computed(() =>
  renderTaskRichHtml(props.content, props.format === 'html' ? 'html' : 'markdown'),
)

function wrapTables(root: HTMLElement): void {
  const tables = Array.from(root.querySelectorAll('table'))
  for (const table of tables) {
    if (table.parentElement?.classList.contains('rich-table-scroll')) continue
    const wrapper = document.createElement('div')
    wrapper.className = 'rich-table-scroll'
    wrapper.tabIndex = 0
    wrapper.setAttribute('role', 'region')
    wrapper.setAttribute('aria-label', '表格横向滚动区')
    table.replaceWith(wrapper)
    wrapper.appendChild(table)
  }
}

let renderSeq = 0
async function enhanceContent() {
  const seq = ++renderSeq
  await nextTick()
  if (seq !== renderSeq || !containerRef.value || !safeHtml.value) return
  wrapTables(containerRef.value)
  await renderMathInElement(containerRef.value)
}

onMounted(() => {
  void enhanceContent()
})

watch(safeHtml, () => {
  void enhanceContent()
})

function onClick(event: MouseEvent) {
  if (!isDesktopShell()) return
  const target = event.target as HTMLElement | null
  const anchor = target?.closest('a[href]') as HTMLAnchorElement | null
  if (!anchor) return
  const href = anchor.getAttribute('href')
  if (href && /^https:\/\//i.test(href)) {
    event.preventDefault()
    void openExternal(href)
  }
}
</script>

<template>
  <div
    v-if="safeHtml"
    ref="containerRef"
    class="task-rich-preview"
    @click="onClick"
    v-html="safeHtml"
  />
  <p v-else-if="emptyText" class="task-rich-empty">{{ emptyText }}</p>
</template>

<style scoped>
.task-rich-preview {
  width: 100%;
  max-width: 100%;
  min-width: 0;
  color: var(--ink);
  font-size: 13px;
  line-height: 1.65;
  overflow-wrap: anywhere;
  word-break: break-word;
}

.task-rich-preview :deep(*:first-child) {
  margin-top: 0;
}

.task-rich-preview :deep(*:last-child) {
  margin-bottom: 0;
}

.task-rich-preview :deep(h1),
.task-rich-preview :deep(h2),
.task-rich-preview :deep(h3),
.task-rich-preview :deep(h4),
.task-rich-preview :deep(h5),
.task-rich-preview :deep(h6) {
  margin: 0.9em 0 0.45em;
  color: var(--ink);
  font-weight: 700;
  line-height: 1.35;
}

.task-rich-preview :deep(h1) { font-size: 17px; }
.task-rich-preview :deep(h2) { font-size: 15.5px; }
.task-rich-preview :deep(h3) { font-size: 14px; }
.task-rich-preview :deep(h4),
.task-rich-preview :deep(h5),
.task-rich-preview :deep(h6) { font-size: 13px; }

.task-rich-preview :deep(p) {
  margin: 0.45em 0;
}

.task-rich-preview :deep(ul),
.task-rich-preview :deep(ol) {
  margin: 0.45em 0;
  padding-left: 1.4em;
}

.task-rich-preview :deep(li) {
  margin: 0.2em 0;
}

.task-rich-preview :deep(blockquote) {
  margin: 0.6em 0;
  padding: 4px 12px;
  border-left: 3px solid var(--accent);
  background: var(--accent-wash);
  color: var(--ink-2);
  border-radius: 0 4px 4px 0;
}

.task-rich-preview :deep(code) {
  padding: 1px 5px;
  border-radius: 4px;
  background: #f1f4f6;
  color: #1e293b;
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
  font-size: 0.9em;
}

.task-rich-preview :deep(pre) {
  margin: 0.6em 0;
  padding: 10px 12px;
  max-width: 100%;
  border: 1px solid var(--line);
  border-radius: 6px;
  background: #f7f9fa;
  overflow-x: auto;
  white-space: pre;
}

.task-rich-preview :deep(pre code) {
  padding: 0;
  background: transparent;
  font-size: 12px;
  white-space: pre;
  word-break: normal;
  overflow-wrap: normal;
}

.task-rich-preview :deep(.rich-table-scroll) {
  width: 100%;
  max-width: 100%;
  overflow-x: auto;
  margin: 0.6em 0;
}

.task-rich-preview :deep(.rich-table-scroll table) {
  width: max-content;
  min-width: 100%;
  margin: 0;
}

.task-rich-preview :deep(table) {
  width: 100%;
  margin: 0.6em 0;
  border-collapse: collapse;
  font-size: 12.5px;
}

.task-rich-preview :deep(th),
.task-rich-preview :deep(td) {
  padding: 6px 9px;
  border: 1px solid var(--line);
  text-align: left;
}

.task-rich-preview :deep(th) {
  background: var(--sidebar);
  font-weight: 650;
  white-space: nowrap;
}

.task-rich-preview :deep(td) {
  min-width: 88px;
  max-width: 320px;
  white-space: normal;
  overflow-wrap: break-word;
}

.task-rich-preview :deep(a) {
  color: var(--accent);
  text-decoration: underline;
  text-underline-offset: 2px;
}

.task-rich-preview :deep(hr) {
  border: 0;
  border-top: 1px solid var(--line);
  margin: 0.8em 0;
}

.task-rich-preview :deep(.knowledge-math-block),
.task-rich-preview :deep(.katex-display) {
  margin: 0.6em 0;
  max-width: 100%;
  overflow-x: auto;
}

.task-rich-empty {
  margin: 0;
  color: var(--muted);
  font-size: 12.5px;
}
</style>
