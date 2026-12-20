<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { ElDialog } from 'element-plus'
import { layoutState } from './mobile/layout'
import TaskRichPreview from './tasks/TaskRichPreview.vue'
import { applyAgentRuleTemplate, getAgentRuleTemplate, getAgentRuleTemplates, type AgentResourceKind,
  type AgentRuleTemplatePage } from './agentInstructionsApi'

const props = withDefaults(
  defineProps<{ kind: AgentResourceKind; resourceName: string; hasDraft: boolean; busy: boolean; inline?: boolean }>(),
  { inline: true },
)
const emit = defineEmits<{ close: []; apply: [content: string, append: boolean] }>()
const compact = computed(() => layoutState.level === 'compact')
const page = ref(1)
const category = ref('')
const categories = ref<string[]>([])
const result = ref<AgentRuleTemplatePage>()
const selectedId = ref('')
const selectedContent = ref<string>()
const loading = ref(false)
const loadingDetail = ref(false)
const error = ref('')
const current = computed(() => result.value?.items.find(item => item.id === selectedId.value))
const preview = computed(() => selectedContent.value === undefined ? undefined
  : applyAgentRuleTemplate(selectedContent.value, props.resourceName))

watch([() => props.kind, category, page], async ([kind, selectedCategory, number], _old, onCleanup) => {
  const request = new AbortController()
  onCleanup(() => request.abort())
  loading.value = true
  selectedId.value = ''
  error.value = ''
  const query = new URLSearchParams({ resourceKind: kind, page: String(number), pageSize: '30' })
  if (selectedCategory) query.set('category', selectedCategory)
  try {
    const response = await getAgentRuleTemplates(query, request.signal)
    if (request.signal.aborted) return
    result.value = response
    categories.value = [...new Set([...categories.value, ...response.items.map(item => item.category)])].sort()
    selectedId.value = response.items[0]?.id ?? ''
  } catch {
    if (!request.signal.aborted) error.value = '无法读取模板，请联网后重试。'
  } finally {
    if (!request.signal.aborted) loading.value = false
  }
}, { immediate: true })

watch(selectedId, async (id, _old, onCleanup) => {
  const request = new AbortController()
  onCleanup(() => request.abort())
  selectedContent.value = undefined
  loadingDetail.value = Boolean(id)
  error.value = ''
  if (!id) return
  try {
    const response = await getAgentRuleTemplate(id, request.signal)
    if (request.signal.aborted) return
    if (!response.isEnabled) {
      error.value = '该模板已停用，请选择其他模板。'
      return
    }
    selectedContent.value = response.content
  } catch {
    if (!request.signal.aborted) error.value = '无法读取该模板，请选择其他模板。'
  } finally {
    if (!request.signal.aborted) loadingDetail.value = false
  }
})

function filterCategory(event: Event) {
  category.value = (event.target as HTMLSelectElement).value
  page.value = 1
}
</script>

<template>
  <div v-if="inline" class="agent-template-picker-inline" role="region" aria-label="从模板套用">
    <div class="picker-inline-header">
      <button type="button" class="secondary-button picker-back-btn" @click="emit('close')">← 返回规则编辑</button>
      <h4>从模板套用</h4>
    </div>
    <div class="agent-template-picker">
      <div class="template-choice">
        <label class="category-label">分类
          <select :value="category" @change="filterCategory">
            <option value="">全部分类</option>
            <option v-for="option in categories" :key="option" :value="option">{{ option }}</option>
          </select>
        </label>
        <p v-if="loading" class="muted" role="status">正在读取模板…</p>
        <template v-else>
          <p v-if="!result?.items.length && !error" class="muted">没有可套用的模板</p>
          <button v-for="item in result?.items" :key="item.id" type="button" class="template-choice-button"
            :aria-pressed="selectedId === item.id" @click="selectedId = item.id">{{ item.name }}</button>
          <nav v-if="result && result.total > result.pageSize" class="picker-pager" aria-label="模板分页">
            <button type="button" class="secondary-button" :disabled="page <= 1" @click="page--">上一页</button>
            <button type="button" class="secondary-button" :disabled="page * result.pageSize >= result.total" @click="page++">下一页</button>
          </nav>
        </template>
      </div>
      <div class="template-preview">
        <p v-if="error" class="muted" role="alert">{{ error }}</p>
        <p v-else-if="loadingDetail" class="muted" role="status">正在读取模板正文…</p>
        <template v-else-if="preview">
          <h3>{{ current?.name }}</h3>
          <p v-if="current?.description" class="muted">{{ current.description }}</p>
          <TaskRichPreview :content="preview.content" format="markdown" />
          <p v-if="preview.unresolved.length" class="muted">请填写占位符 {{ preview.unresolved.join('、') }}</p>
        </template>
      </div>
    </div>
    <div class="template-picker-actions">
      <button type="button" class="secondary-button" @click="emit('close')">取消</button>
      <button v-if="hasDraft" type="button" class="secondary-button" :disabled="!preview || busy"
        @click="preview && emit('apply', preview.content, false)">替换当前内容</button>
      <button type="button" class="primary-button" :disabled="!preview || busy"
        @click="preview && emit('apply', preview.content, hasDraft)">{{ hasDraft ? '追加到末尾' : '套用模板' }}</button>
    </div>
  </div>
  <ElDialog v-else :model-value="true" title="从模板套用" width="min(95vw, 840px)" :fullscreen="compact"
    :class="{ 'mobile-fullscreen-dialog': compact, 'app-scroll-dialog': !compact }" :align-center="!compact"
    append-to-body :close-on-click-modal="false"
    @update:model-value="value => { if (!value) emit('close') }">
    <div class="agent-template-picker">
      <div class="template-choice">
        <label class="category-label">分类
          <select :value="category" @change="filterCategory">
            <option value="">全部分类</option>
            <option v-for="option in categories" :key="option" :value="option">{{ option }}</option>
          </select>
        </label>
        <p v-if="loading" class="muted" role="status">正在读取模板…</p>
        <template v-else>
          <p v-if="!result?.items.length && !error" class="muted">没有可套用的模板</p>
          <button v-for="item in result?.items" :key="item.id" type="button" class="template-choice-button"
            :aria-pressed="selectedId === item.id" @click="selectedId = item.id">{{ item.name }}</button>
          <nav v-if="result && result.total > result.pageSize" class="picker-pager" aria-label="模板分页">
            <button type="button" class="secondary-button" :disabled="page <= 1" @click="page--">上一页</button>
            <button type="button" class="secondary-button" :disabled="page * result.pageSize >= result.total" @click="page++">下一页</button>
          </nav>
        </template>
      </div>
      <div class="template-preview">
        <p v-if="error" class="muted" role="alert">{{ error }}</p>
        <p v-else-if="loadingDetail" class="muted" role="status">正在读取模板正文…</p>
        <template v-else-if="preview">
          <h3>{{ current?.name }}</h3>
          <p v-if="current?.description" class="muted">{{ current.description }}</p>
          <TaskRichPreview :content="preview.content" format="markdown" />
          <p v-if="preview.unresolved.length" class="muted">请填写占位符 {{ preview.unresolved.join('、') }}</p>
        </template>
      </div>
    </div>
    <template #footer>
      <div class="template-picker-actions">
        <button type="button" class="secondary-button" @click="emit('close')">取消</button>
        <button v-if="hasDraft" type="button" class="secondary-button" :disabled="!preview || busy"
          @click="preview && emit('apply', preview.content, false)">替换当前内容</button>
        <button type="button" class="primary-button" :disabled="!preview || busy"
          @click="preview && emit('apply', preview.content, hasDraft)">{{ hasDraft ? '追加到末尾' : '套用模板' }}</button>
      </div>
    </template>
  </ElDialog>
</template>

<style scoped>
.agent-template-picker-inline {
  display: flex;
  flex-direction: column;
  gap: 12px;
  flex: 1;
  min-height: 0;
  min-width: 0;
}
.picker-inline-header {
  flex: none;
  display: flex;
  align-items: center;
  gap: 10px;
  padding-bottom: 8px;
  border-bottom: 1px solid var(--line);
}
.picker-inline-header h4 { margin: 0; font-size: 14px; font-weight: 650; }
.agent-template-picker { display: grid; grid-template-columns: minmax(180px, 2fr) minmax(0, 3fr); gap: 16px; min-height: 0; }
.agent-template-picker-inline .agent-template-picker { flex: 1; min-height: 0; grid-template-rows: minmax(0, 1fr); }
.template-choice, .template-preview { min-width: 0; min-height: 0; max-height: 55vh; overflow: auto; scrollbar-gutter: stable; }
.agent-template-picker-inline .template-choice,
.agent-template-picker-inline .template-preview { max-height: none; height: 100%; }
.category-label { display: flex; align-items: center; gap: 8px; margin-bottom: 8px; }
.category-label select { min-width: 0; flex: 1; min-height: var(--control-height); }
.template-choice-button {
  display: block; width: 100%; min-height: var(--control-height); padding: 6px 10px; margin-bottom: 6px;
  text-align: start; overflow-wrap: anywhere; color: var(--ink); background: var(--surface);
  border: 1px solid var(--control-border); border-radius: var(--control-radius);
}
.template-choice-button[aria-pressed="true"] { color: var(--accent); border-color: var(--accent); background: var(--accent-wash); }
.template-preview { padding: 12px; border: 1px solid var(--control-border); border-radius: var(--control-radius); overflow-wrap: anywhere; }
.template-preview h3 { margin: 0; font-size: 15px; }
.picker-pager, .template-picker-actions { flex: none; display: flex; flex-wrap: wrap; gap: 8px; }
.template-picker-actions { justify-content: end; }
@media (max-width: 760px) {
  .agent-template-picker { grid-template-columns: minmax(0, 1fr); gap: 10px; }
  .agent-template-picker-inline .agent-template-picker { grid-template-rows: auto auto; }
  .template-choice { max-height: 32vh; height: auto; }
  .template-preview { max-height: none; height: auto; }
}
</style>
