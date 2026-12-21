<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'
import { ElDialog } from 'element-plus'
import { ApiError } from './api'
import { agentRuleTemplateLabels, deleteAgentRuleTemplate, getAgentRuleTemplate, getAgentRuleTemplates,
  resetAgentRuleTemplate, restoreAgentRuleTemplate, saveAgentRuleTemplate, type AgentRuleTemplateKind, type AgentRuleTemplate,
  type AgentRuleTemplateDraft, type DeletedAgentRuleTemplate } from './agentInstructionsApi'
import AgentRuleTemplateEditor from './AgentRuleTemplateEditor.vue'
import UiIcon from './shared/UiIcon.vue'
import { desktopOffline } from './desktop/bridge'
import { confirmAction } from './dialog'
import { layoutState } from './mobile/layout'
import { isDesktopShell } from './platform'
import TaskRichPreview from './tasks/TaskRichPreview.vue'

const emit = defineEmits<{ settingsAccessChanged: [] }>()

const compact = computed(() => layoutState.level === 'compact')
const offline = computed(() => isDesktopShell() && desktopOffline())
const kind = ref<AgentRuleTemplateKind | ''>('')
const category = ref('')
const state = ref<'all' | 'enabled' | 'disabled'>('all')
const searchText = ref('')
const search = ref('')
const categories = ref<string[]>([])
const page = ref(1)
const pageSize = 20
const revision = ref(0)
const rows = ref<AgentRuleTemplate[]>([])
const tombstones = ref<DeletedAgentRuleTemplate[]>([])
const total = ref(0)
const loading = ref(false)
const busy = ref(false)
const listError = ref('')
const actionError = ref('')
const managementLost = ref(false)
const notice = ref('')
const preview = ref<AgentRuleTemplate>()
const editor = ref<{ draft: AgentRuleTemplateDraft; existing?: AgentRuleTemplate }>()
let editorTrigger: HTMLElement | null = null
const restoring = ref(false)
const dateFormat = new Intl.DateTimeFormat('zh-CN', { dateStyle: 'medium', timeStyle: 'short' })

function queryForFilters() {
  const query = new URLSearchParams()
  if (kind.value) query.set('resourceKind', kind.value)
  if (category.value) query.set('category', category.value)
  if (search.value) query.set('q', search.value)
  return query
}

watch([kind, revision, offline], async ([resourceKind], _old, onCleanup) => {
  if (offline.value) return
  const request = new AbortController()
  onCleanup(() => request.abort())
  const query = new URLSearchParams({ pageSize: '100', includeDisabled: 'true' })
  if (resourceKind) query.set('resourceKind', resourceKind)
  try {
    // Tombstones remain discoverable under any search or enabled-state filter.
    const unfiltered = await getAgentRuleTemplates(new URLSearchParams({
      pageSize: '1', includeDeletedBuiltIns: 'true',
    }), request.signal)
    if (request.signal.aborted) return
    if (!unfiltered.canManage) {
      loseManagement()
      return
    }
    tombstones.value = unfiltered.deletedBuiltIns ?? []
    const distinct = new Set<string>()
    for (let number = 1; ; number++) {
      query.set('page', String(number))
      const result = await getAgentRuleTemplates(query, request.signal)
      if (request.signal.aborted) return
      for (const item of result.items) distinct.add(item.category)
      if (number * result.pageSize >= result.total) break
    }
    categories.value = [...distinct].sort()
  } catch {
    // The main list reports access and connectivity errors.
  }
}, { immediate: true })

watch([kind, category, state, search, page, revision, offline], async (_values, _old, onCleanup) => {
  if (offline.value) return
  const request = new AbortController()
  onCleanup(() => request.abort())
  loading.value = true
  listError.value = ''
  const query = queryForFilters()
  const start = (page.value - 1) * pageSize
  const disabled = state.value === 'disabled'
  if (state.value !== 'enabled') query.set('includeDisabled', 'true')
  try {
    if (disabled) {
      // The catalog endpoint includes enabled and disabled templates together.
      const matches: AgentRuleTemplate[] = []
      query.set('pageSize', '100')
      for (let number = 1; ; number++) {
        query.set('page', String(number))
        const result = await getAgentRuleTemplates(query, request.signal)
        if (request.signal.aborted) return
        if (!result.canManage) { loseManagement(); return }
        matches.push(...result.items.filter(item => !item.isEnabled))
        if (number * result.pageSize >= result.total) break
      }
      total.value = matches.length
      rows.value = matches.slice(start, start + pageSize)
    } else {
      query.set('pageSize', String(pageSize))
      query.set('page', String(page.value))
      const result = await getAgentRuleTemplates(query, request.signal)
      if (request.signal.aborted) return
      if (!result.canManage) { loseManagement(); return }
      total.value = result.total
      rows.value = result.items
    }
    if (page.value > 1 && start >= total.value) page.value = Math.max(1, Math.ceil(total.value / pageSize))
  } catch (cause) {
    if (request.signal.aborted) return
    rows.value = []
    total.value = 0
    if (cause instanceof ApiError && cause.status === 403) {
      loseManagement()
    } else {
      listError.value = isDesktopShell() && desktopOffline() ? '请联网后查看或管理规则模板。' : '无法读取规则模板，请重试。'
    }
  } finally {
    if (!request.signal.aborted) loading.value = false
  }
}, { immediate: true })

function loseManagement() {
  if (managementLost.value) return
  managementLost.value = true
  rows.value = []
  tombstones.value = []
  total.value = 0
  listError.value = '当前账号已无模板管理权限。'
  emit('settingsAccessChanged')
}

function filterKind(next: AgentRuleTemplateKind | '') {
  if (next === kind.value) return
  categories.value = []
  kind.value = next
  category.value = ''
  page.value = 1
}

function applySearch() {
  search.value = searchText.value.trim()
  page.value = 1
  revision.value++
}

function clearFilters() {
  filterKind('')
  category.value = ''
  state.value = 'all'
  searchText.value = ''
  applySearch()
}

function statusLabel(item: AgentRuleTemplate) {
  if (!item.isBuiltIn) return '自定义'
  if (item.hasBaselineUpdate) return '系统内置 · 有新版默认内容'
  return item.isCustomized ? '系统内置 · 已定制' : '系统内置'
}

function draftFor(item?: AgentRuleTemplate): AgentRuleTemplateDraft {
  return {
    resourceKind: item?.resourceKind ?? (kind.value || 'workspace'),
    category: item?.category ?? '',
    name: item?.name ?? '',
    description: item?.description ?? '',
    sortOrder: item?.sortOrder ?? 100,
    isEnabled: item?.isEnabled ?? true,
    content: item?.content ?? '',
  }
}

async function perform(action: () => Promise<void>, success = '') {
  if (busy.value || offline.value) return
  busy.value = true
  actionError.value = ''
  notice.value = ''
  try {
    await action()
    if (success) {
      notice.value = success
      revision.value++
    }
  } catch (cause) {
    if (cause instanceof ApiError && cause.status === 412) {
      actionError.value = '模板状态已变化，已读取最新列表，请核对后再操作。'
      revision.value++
    } else {
      actionError.value = cause instanceof ApiError && cause.status === 409 ? '模板状态或名称冲突，请核对后再试。'
        : cause instanceof ApiError && cause.status === 403 ? '当前账号已无模板管理权限。' : '模板操作未完成，请联网后重试。'
    }
  } finally {
    busy.value = false
  }
}

function startNew() {
  editorTrigger = document.activeElement instanceof HTMLElement ? document.activeElement : null
  editor.value = { draft: draftFor() }
}

function openDetail(item: AgentRuleTemplate, mode: 'preview' | 'edit' | 'copy') {
  if (mode !== 'preview') {
    editorTrigger = document.activeElement instanceof HTMLElement ? document.activeElement : null
  }
  void perform(async () => {
    const detail = await getAgentRuleTemplate(item.id)
    if (mode === 'preview') {
      preview.value = detail
      return
    }
    const draft = draftFor(detail)
    if (mode === 'copy') {
      const suffix = '（副本）'
      let name = ''
      for (const character of draft.name) {
        if (name.length + character.length + suffix.length > 120) break
        name += character
      }
      draft.name = name + suffix
    }
    editor.value = { draft, existing: mode === 'edit' ? detail : undefined }
  })
}

function toggle(item: AgentRuleTemplate) {
  void perform(async () => {
    const detail = await getAgentRuleTemplate(item.id)
    await saveAgentRuleTemplate({ ...draftFor(detail), isEnabled: !item.isEnabled }, item)
  }, item.isEnabled ? '模板已停用。' : '模板已启用。')
}

async function reset(item: AgentRuleTemplate) {
  if (!(await confirmAction(`将「${item.name}」恢复为系统内置默认模板？`, '恢复默认'))) return
  void perform(async () => { await resetAgentRuleTemplate(item) }, '已恢复默认模板。')
}

async function remove(item: AgentRuleTemplate) {
  if (!(await confirmAction(`确认删除「${item.name}」？`, '删除模板', true))) return
  void perform(() => deleteAgentRuleTemplate(item), '模板已删除。')
}

function restore(item: DeletedAgentRuleTemplate) {
  void perform(async () => { await restoreAgentRuleTemplate(item) }, '已恢复内置模板。')
}

function closeEditor() {
  editor.value = undefined
  const trigger = editorTrigger
  editorTrigger = null
  if (trigger) void nextTick(() => { if (trigger.isConnected) trigger.focus() })
}

function editorSaved() {
  closeEditor()
  notice.value = '模板已保存。'
  revision.value++
}
</script>

<template>
  <section v-show="!offline" class="agent-template-manager settings-pane" aria-label="规则模板管理">
    <div class="settings-heading">
      <h2>规则模板<span v-if="!loading && !listError"> · {{ total }}</span></h2>
      <div v-if="!managementLost" class="template-actions">
        <button v-if="tombstones.length" type="button" class="secondary-button" @click="restoring = true">恢复已删除内置模板</button>
        <button type="button" class="primary-button" :disabled="busy" @click="startNew"><UiIcon name="add" :size="16" />新建模板</button>
      </div>
    </div>
    <div class="template-kinds" role="group" aria-label="资源类型">
      <button type="button" class="secondary-button" :aria-pressed="kind === ''" @click="filterKind('')">全部</button>
      <button v-for="(label, key) in agentRuleTemplateLabels" :key="key" type="button" class="secondary-button"
        :aria-pressed="kind === key" @click="filterKind(key)">{{ label }}</button>
    </div>
    <form class="template-filters" @submit.prevent="applySearch">
      <label>分类<select v-model="category" @change="page = 1">
        <option value="">全部分类</option><option v-for="option in categories" :key="option" :value="option">{{ option }}</option>
      </select></label>
      <label>启用状态<select v-model="state" @change="page = 1">
        <option value="all">全部状态</option><option value="enabled">已启用</option><option value="disabled">已停用</option>
      </select></label>
      <label class="template-search">关键词<input v-model="searchText" placeholder="搜索模板名称或说明" maxlength="120" /></label>
      <button type="submit" class="secondary-button"><UiIcon name="search" :size="16" />搜索</button>
    </form>
    <p v-if="actionError || listError" class="template-error" role="alert">{{ actionError || listError }}</p>
    <button v-if="listError && !managementLost" type="button" class="secondary-button" @click="revision++">重试</button>
    <p v-if="notice" class="muted" role="status">{{ notice }}</p>
    <p v-if="loading" class="muted" role="status">正在读取模板…</p>
    <div v-else-if="!rows.length && !listError" class="settings-message">
      <template v-if="search || kind || category || state !== 'all'">
        没有符合条件的模板。<button type="button" class="text-button" @click="clearFilters">清除筛选</button>
      </template>
      <template v-else>还没有规则模板。</template>
    </div>
    <ul v-else-if="rows.length" class="catalog-rows" aria-label="规则模板列表">
      <li v-for="item in rows" :key="item.id" class="catalog-row">
        <UiIcon name="rules" :size="20" />
        <div class="catalog-meta">
          <h3>{{ item.name }}</h3>
          <p v-if="item.description">{{ item.description }}</p>
          <div class="template-badges">
            <span>{{ agentRuleTemplateLabels[item.resourceKind] }}</span><span>{{ item.category }}</span>
            <span>{{ statusLabel(item) }}</span><span>{{ item.isEnabled ? '已启用' : '已停用' }}</span>
          </div>
          <p class="muted">排序 {{ item.sortOrder }} · {{ item.updatedByDisplayName || '系统' }} · {{ dateFormat.format(new Date(item.updatedAt)) }}</p>
        </div>
        <div class="template-actions catalog-actions">
          <button type="button" class="secondary-button" :disabled="busy" @click="openDetail(item, 'edit')"><UiIcon name="edit" :size="16" />编辑</button>
          <button type="button" class="text-button" :disabled="busy" @click="openDetail(item, 'preview')">预览</button>
          <button type="button" class="text-button" :disabled="busy" @click="openDetail(item, 'copy')">复制为新模板</button>
          <button type="button" class="text-button" :disabled="busy" @click="toggle(item)">{{ item.isEnabled ? '停用' : '启用' }}</button>
          <button v-if="item.isBuiltIn && (item.isCustomized || item.hasBaselineUpdate)" type="button" class="text-button"
            :disabled="busy" @click="reset(item)">恢复默认</button>
          <button type="button" class="text-button danger" :disabled="busy" @click="remove(item)">删除</button>
        </div>
      </li>
    </ul>
    <nav v-if="total > pageSize" class="template-actions" aria-label="模板列表分页">
      <button type="button" class="secondary-button" :disabled="page <= 1 || loading" @click="page--">上一页</button>
      <span>第 {{ page }} / {{ Math.ceil(total / pageSize) }} 页</span>
      <button type="button" class="secondary-button" :disabled="page * pageSize >= total || loading" @click="page++">下一页</button>
    </nav>

    <AgentRuleTemplateEditor v-if="editor" :initial="editor.draft" :existing="editor.existing" :offline="offline" @close="closeEditor" @saved="editorSaved" />
    <ElDialog v-if="preview" :model-value="true" :title="preview.name" width="min(94vw, 760px)" append-to-body
      :fullscreen="compact" :align-center="!compact" :class="compact ? 'mobile-fullscreen-dialog' : 'app-scroll-dialog'"
      @update:model-value="value => { if (!value) preview = undefined }">
      <TaskRichPreview :content="preview.content" format="markdown" />
    </ElDialog>
    <ElDialog v-if="restoring" :model-value="true" title="恢复已删除内置模板" width="min(94vw, 700px)" append-to-body
      :fullscreen="compact" :align-center="!compact" :class="compact ? 'mobile-fullscreen-dialog' : 'app-scroll-dialog'"
      @update:model-value="value => { if (!value) restoring = false }">
      <p v-if="offline" class="template-error" role="alert">当前离线，请联网后恢复模板。</p>
      <p v-else-if="actionError" class="template-error" role="alert">{{ actionError }}</p>
      <p v-if="notice" class="muted" role="status">{{ notice }}</p>
      <p v-if="!tombstones.length" class="muted">没有可恢复的内置模板。</p>
      <ul v-else class="catalog-rows">
        <li v-for="item in tombstones" :key="item.id" class="catalog-row">
          <div class="catalog-meta"><h3>{{ item.name }}</h3><p>{{ agentRuleTemplateLabels[item.resourceKind] }} · {{ item.category }}</p></div>
          <button type="button" class="secondary-button" :disabled="busy || offline" @click="restore(item)">恢复</button>
        </li>
      </ul>
    </ElDialog>
  </section>
</template>

<style scoped>
.agent-template-manager, .catalog-rows { min-width: 0; }
.agent-template-manager p, .catalog-meta h3 { margin: 0; }
.template-kinds, .template-actions, .template-filters { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; }
.template-kinds button[aria-pressed="true"] { color: var(--accent); border-color: var(--accent); background: var(--accent-soft); box-shadow: inset 0 -2px var(--accent); }
.template-filters { align-items: end; padding-block: 16px; border-bottom: 1px solid var(--line); margin-bottom: 8px; }
.template-filters label { min-width: 0; flex: 1 1 124px; }
.template-filters .template-search { flex: 2 1 184px; }
.catalog-rows { list-style: none; margin: 0; padding: 0; }
.catalog-row { display: flex; align-items: start; gap: 16px; padding: 16px 0; min-width: 0; }
.catalog-row + .catalog-row { border-top: 1px solid var(--line); }
.catalog-row > svg { flex: none; color: var(--muted); }
.catalog-meta { flex: 1; display: grid; gap: 6px; min-width: 0; overflow-wrap: anywhere; color: var(--ink-2); }
.catalog-meta h3 { font-size: 14px; font-weight: 650; }
.catalog-meta .muted { color: var(--muted); font-size: 12px; }
.template-badges { display: flex; flex-wrap: wrap; gap: 6px; }
.template-badges span { font-size: 12px; color: #505c69; background: var(--canvas); padding: 2px 6px; border-radius: 4px; }
.catalog-actions { justify-content: end; flex: 0 1 36%; gap: 4px; }
.template-error { color: var(--danger); }
[data-layout="compact"] .catalog-row { display: grid; gap: 8px 12px; grid-template-columns: 20px minmax(0,1fr); }
[data-layout="compact"] .catalog-meta h3 { font-size: 16px; }
[data-layout="compact"] .catalog-meta p, [data-layout="compact"] .catalog-actions button { font-size: 14px; }
[data-layout="compact"] .catalog-actions { grid-column: 2; justify-content: start; }
[data-layout="compact"] .template-error { grid-column: 1 / -1; }
[data-layout="compact"] .template-kinds { gap: 4px; }
[data-layout="compact"] .template-kinds button { padding-inline: 8px; font-size: 14px; }
</style>
