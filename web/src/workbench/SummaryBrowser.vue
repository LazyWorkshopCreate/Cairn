<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'
import type { FileNode } from '../api'
import type { SummaryNode } from './fileManifest'
import { isTextNodeKind } from './fileKind'
import UiIcon from '../shared/UiIcon.vue'
import type { KnowledgeBrowser } from './useKnowledgeBrowser'

const props = withDefaults(defineProps<{
  browser: KnowledgeBrowser
  selected?: string
  column: boolean
  compact: boolean
  visible?: boolean
  offline: boolean
  pending: boolean
  canManage: boolean
  hasRowMenu?: (node: FileNode) => boolean
}>(), { visible: true })
const emit = defineEmits<{
  open: [node: FileNode]
  menu: [event: MouseEvent | KeyboardEvent, node: FileNode]
}>()
const types = ['文件夹', 'Markdown 文档', 'HTML 文档', '图片', '附件']
const pageSize = 80
const page = ref(0)
const list = ref<HTMLElement>()
const input = ref<HTMLInputElement>()
let savedScroll = 0
const count = computed(() => props.browser.filtered.length)
const cached = computed(() => props.offline && !props.browser.failure && !props.browser.loading
  && (count.value > 0 || !!props.browser.filter.trim()))
const pageCount = computed(() => Math.ceil(count.value / pageSize))
const rows = computed(() => props.browser.filtered.slice(page.value * pageSize, (page.value + 1) * pageSize))
const parent = computed(() => props.browser.all ? null : props.browser.location)
const duplicates = computed(() => {
  const seen = new Set<string>()
  const result = new Set<string>()
  if (props.browser.all) {
    for (const row of props.browser.filtered) {
      const key = row.name.toLowerCase()
      if (seen.has(key)) result.add(key)
      seen.add(key)
    }
  }
  return result
})
const parentIsFile = computed(() => {
  const entry = props.browser.scopes.find(row => row.id === parent.value?.id)
  return isTextNodeKind(parent.value?.kind ?? entry?.kind)
})

function caption(row: SummaryNode) {
  const text = row.description?.trim() || row.generatedSummary
  if (text) return text
  const type = types[row.kind] ?? '文件'
  return duplicates.value.has(row.name.toLowerCase()) ? type : `${type} · ${row.path.split('/').slice(0, -1).join(' / ') || '根目录'}`
}
function open(row: FileNode) {
  if (row.kind === 0) props.browser.enter(row)
  else emit('open', row)
}
function clear() {
  props.browser.filter = ''
  input.value?.focus()
}
async function go(index: number, focus = false) {
  if (index < 0 || index >= count.value) return
  page.value = Math.floor(index / pageSize)
  await nextTick()
  const item = list.value?.querySelectorAll<HTMLButtonElement>('.summary-open')[index % pageSize]
  if (focus) item?.focus({ preventScroll: true })
  item?.scrollIntoView({ block: 'nearest' })
}
function move(event: KeyboardEvent, index: number) {
  const position = page.value * pageSize + index
  const next = { ArrowDown: position + 1, ArrowUp: position - 1, Home: 0, End: count.value - 1 }[event.key]
  if (next === undefined) return
  event.preventDefault()
  void go(next, true)
}
function canOpenRowMenu(row: FileNode) {
  return props.hasRowMenu ? props.hasRowMenu(row) : props.canManage
}
function revealSelected() {
  if (!props.visible || props.browser.loading || !props.selected) return
  const index = props.browser.filtered.findIndex(row => row.id === props.selected)
  if (index >= 0) void go(index)
}
watch([() => props.visible, () => props.browser.summary, () => props.column], ([shown, summary, column], [wasShown, wasSummary, wasColumn]) => {
  if ((wasShown && wasSummary) && list.value?.clientHeight) savedScroll = list.value.scrollTop
  if (shown && summary) {
    void nextTick(() => {
      if (list.value) list.value.scrollTop = savedScroll
      if (wasColumn && !column) revealSelected()
    })
  }
})
watch([() => props.browser.filter, () => props.browser.location, () => props.browser.all], () => {
  page.value = 0
  savedScroll = 0
  if (list.value) list.value.scrollTop = 0
})
watch(pageCount, value => { page.value = Math.min(page.value, Math.max(0, value - 1)) })
watch([() => props.browser.reveal, () => props.browser.loading], () => {
  revealSelected()
}, { flush: 'post', immediate: true })
</script>

<template>
  <section class="summary-browser" :class="{ 'summary-column': column }" aria-label="摘要列表">
    <div class="summary-head">
      <div class="summary-title">
        <button v-if="parent" type="button" aria-label="返回上一级" title="返回上一级" @click="browser.parent()"><UiIcon name="left" /></button>
        <h2 :title="parent?.path">{{ browser.title }}</h2>
        <button v-if="parentIsFile" type="button" title="打开父文档" aria-label="打开父文档"
          @click="browser.parent(node => emit('open', node))"><UiIcon name="open" :size="16" /></button>
        <span v-if="!browser.loading && !browser.failure && !browser.stale" class="summary-count">{{ count }}</span>
        <button v-if="compact && !offline" class="change-scope" type="button"
          @click="browser.all ? browser.enter(null) : browser.showAll()">
          {{ browser.all ? '根目录' : '全部文件' }}
        </button>
      </div>
      <div class="summary-search">
        <UiIcon name="search" :size="16" />
        <input ref="input" v-model="browser.filter" aria-label="按文件名筛选" placeholder="按文件名筛选" autocomplete="off"
          @keydown.down.prevent="go(0, true)" @keydown.esc.stop="clear" />
        <button v-if="browser.filter" type="button" aria-label="清除筛选" @click="clear"><UiIcon name="close" :size="16" /></button>
      </div>
      <div v-if="cached || browser.hidden || (browser.all && pending)" class="summary-hint">
        <span v-if="cached">本机已缓存</span>
        <span v-else-if="browser.all && pending">全部文件显示服务器版本</span>
        <button v-if="browser.hidden" type="button" @click="browser.locate">定位当前文件</button>
      </div>
    </div>
    <div ref="list" class="summary-rows" :aria-busy="browser.loading">
      <div v-if="browser.parentFailure" class="summary-banner" role="alert">
        <span>{{ browser.parentFailure }}</span>
        <div>
          <button type="button" @click="browser.retryParent">重试</button>
          <button type="button" @click="browser.clearParentFailure">关闭</button>
        </div>
      </div>
      <p v-if="browser.stale && rows.length" class="summary-banner" role="status">
        文件清单已更新，需重新读取。
        <button type="button" @click="browser.retry">刷新全部文件</button>
      </p>
      <p v-if="browser.loading" role="status">正在加载…</p>
      <p v-else-if="browser.stale && !rows.length" role="status">
        需要重新读取文件清单。
        <button type="button" @click="browser.retry">刷新全部文件</button>
      </p>
      <div v-else-if="browser.failure" role="alert">
        {{ offline ? '本机未缓存此目录，请联网后重试。' : browser.failure }}
        <button @click="browser.retry" type="button">重试</button>
      </div>
      <p v-else-if="!count" role="status">
        {{ browser.filter.trim() ? '没有匹配的文件' : offline ? '本机尚未缓存此处的文件' : browser.all ? '此空间还没有文件' : '此目录为空' }}
        <button v-if="browser.filter.trim()" type="button" @click="clear">清除筛选</button>
      </p>
      <template v-else>
        <div v-for="(row, index) in rows" :key="row.id" class="summary-row" :class="{ current: selected === row.id }"
          @contextmenu.prevent="canOpenRowMenu(row) && emit('menu', $event, row)">
          <button type="button" class="summary-open" :aria-label="row.kind === 0 ? `文件夹：${row.name}` : row.name"
            :aria-describedby="duplicates.has(row.name.toLowerCase()) ? `summary-desc-${row.id} summary-path-${row.id}` : `summary-desc-${row.id}`"
            :aria-current="selected === row.id ? 'page' : undefined"
            :title="row.path" @click="open(row)" @keydown="move($event, index)"
            @keydown.shift.f10.prevent="canOpenRowMenu(row) && emit('menu', $event, row)"
            @keydown.context-menu.prevent="canOpenRowMenu(row) && emit('menu', $event, row)">
            <strong><UiIcon v-if="row.kind === 0" name="folder" :size="15" />{{ row.name }}</strong>
            <span :id="`summary-desc-${row.id}`">{{ caption(row) }}</span>
            <small v-if="duplicates.has(row.name.toLowerCase())" :id="`summary-path-${row.id}`">{{ row.path }}</small>
          </button>
          <div class="summary-tools">
            <button v-if="!row.isLeaf && row.kind !== 0" type="button" :aria-label="'查看子页：' + row.name" title="查看子页"
              @click="browser.enter(row)"><UiIcon name="right" :size="16" /></button>
            <button v-if="canOpenRowMenu(row)" type="button" class="summary-more" :aria-label="'更多操作：' + row.name"
              title="更多操作" @click="emit('menu', $event, row)"><UiIcon name="dots" :size="16" /></button>
          </div>
        </div>
      </template>
    </div>
    <div v-if="pageCount > 1" class="summary-pager">
      <button type="button" :disabled="!page" @click="go((page - 1) * pageSize, true)">上一页</button>
      <span>{{ page + 1 }} / {{ pageCount }}</span>
      <button type="button" :disabled="page + 1 >= pageCount" @click="go((page + 1) * pageSize, true)">下一页</button>
    </div>
  </section>
</template>

<style scoped>
.summary-browser {
  display: flex; flex-direction: column; min-width: 0; min-height: 0; flex: 1; color: var(--ink);
  --pad: 14px; --icon: 28px; font-size: 13px;
}
.summary-browser.summary-column {
  width: clamp(246px, 21vw, 344px); flex: none; background: var(--surface); border-right: 1px solid var(--line);
  --pad: 19px;
}
.summary-browser button { border: 0; background: transparent; border-radius: 5px; color: var(--muted); padding: 0; }
.summary-browser button:hover { color: var(--accent); background: var(--accent-soft); }
.summary-head { padding: 0 calc(var(--pad) - 3px) 14px; border-bottom: 1px solid var(--line); }
.summary-title, .summary-pager, .summary-search, .summary-hint { display: flex; align-items: center; gap: 5px; }
.summary-title { min-height: 40px; margin-bottom: 4px; }
.summary-title h2 {
  font-size: 14px; margin: 0; font-weight: 650; overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
}
.summary-column .summary-title { min-height: 60px; }
.summary-column h2 { font-size: 15px; }
.summary-count { margin-left: auto; color: var(--muted); font-size: 12px; }
.summary-title .change-scope { width: auto; padding: 4px; color: var(--accent); }
.summary-title button, .summary-tools button, .summary-search button {
  width: var(--icon); min-height: var(--icon); display: grid; place-items: center; flex: none;
}
.summary-search { padding: 0 3px 0 10px; border: 1px solid var(--control-edge); border-radius: 6px; color: var(--muted); background: var(--surface); }
.summary-search:focus-within { border-color: var(--accent); outline: 2px solid var(--control-focus); outline-offset: 2px; }
.summary-search input {
  flex: 1; min-width: 0; min-height: 32px; background: transparent; border: 0; padding: 0 2px;
  font-size: 13px; color: var(--ink); outline: 0; box-shadow: none;
}
.summary-search input::placeholder { color: var(--muted); }
.summary-hint { padding-top: 8px; color: var(--muted); font-size: 12px; justify-content: space-between; }
.summary-rows { overflow: auto; min-height: 0; flex: 1; overscroll-behavior: contain; }
.summary-row { position: relative; border-bottom: 1px solid var(--line); }
.summary-row.current { background: var(--accent-soft); box-shadow: inset 2px 0 var(--accent); }
.summary-row button.summary-open { padding: 15px var(--pad); display: block; width: 100%; text-align: left; border-radius: 0; }
.summary-open:focus-visible { outline-offset: -3px; }
.summary-row:hover:not(.current), .summary-row button.summary-open:hover { background: color-mix(in srgb, var(--accent-soft) 45%, transparent); }
.summary-open strong {
  display: block; font-size: 13px; color: var(--ink); font-weight: 620; line-height: 20px;
  padding-right: var(--icon); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
}
.summary-open svg { vertical-align: middle; margin-right: 5px; }
.summary-open small { display: block; color: var(--muted); font-size: 12px; margin-top: 4px; overflow-wrap: anywhere; }
.summary-row:has(.summary-tools button + button) strong { padding-right: calc(var(--icon) * 2); }
.summary-open span {
  display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: 2; margin-top: 5px;
  color: var(--muted); font-size: 13px; line-height: 1.55; overflow: hidden; overflow-wrap: anywhere;
}
.current .summary-open strong { color: var(--accent); }
.current .summary-open span, .current .summary-open small { color: var(--ink-2); }
.summary-tools { position: absolute; right: 6px; top: calc(25px - var(--icon) / 2); display: flex; }
@media (hover: hover) and (pointer: fine) {
  .summary-row:not(:hover, :focus-within) .summary-more { opacity: 0; }
}
.summary-pager { justify-content: space-between; padding: 6px 10px; border-top: 1px solid var(--line); }
.summary-pager button { padding: 0 5px; min-height: var(--icon); }
.summary-banner {
  display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 6px;
  margin: 0; padding: 8px 12px; border-bottom: 1px solid var(--line);
  background: var(--warning-surface, #fff9e8); color: var(--warning-ink, #5a420d); font-size: 12px;
}
.summary-banner[role="alert"] { background: var(--error-surface, #fbeceb); color: var(--error-ink, #8c2424); }
.summary-banner > div { display: flex; gap: 6px; }
.summary-banner button { min-height: 28px; padding: 0 6px; color: inherit; font-weight: 600; text-decoration: underline; }
.summary-rows > [role]:not(.summary-banner) { text-align: center; line-height: 1.6; color: var(--muted); padding: 22px 12px; overflow-wrap: anywhere; }
.summary-rows > [role]:not(.summary-banner) button, .summary-hint button { display: block; min-height: var(--icon); color: var(--accent); margin: 0 auto; }
.summary-hint button { margin-right: 0; }
.is-compact .summary-browser { --icon: 44px; --pad: 20px; }
.is-compact .summary-search input { min-height: 42px; font-size: 16px; }
.is-compact .summary-open strong, .is-compact .summary-open span { font-size: 14px; }
@media (pointer: coarse) { .summary-browser { --icon: 44px; } }
</style>
