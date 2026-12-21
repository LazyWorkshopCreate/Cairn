<script setup lang="ts">
import { computed, nextTick, reactive, ref } from 'vue'
import { ElDialog } from 'element-plus'
import { ApiError } from './api'
import { agentRuleTemplateLabels, agentRuleLimit, countAgentRuleRunes, getAgentRuleTemplate, saveAgentRuleTemplate,
  type AgentRuleTemplate, type AgentRuleTemplateDraft } from './agentInstructionsApi'
import { confirmAction } from './dialog'
import { layoutState } from './mobile/layout'
import TaskRichEditor from './tasks/TaskRichEditor.vue'
import TaskRichPreview from './tasks/TaskRichPreview.vue'

const props = defineProps<{ initial: AgentRuleTemplateDraft; existing?: AgentRuleTemplate; offline?: boolean }>()
const emit = defineEmits<{ close: []; saved: [] }>()
const compact = computed(() => layoutState.level === 'compact')
const draft = reactive({ ...props.initial })
const snapshot = ref(JSON.stringify(props.initial))
const existing = ref(props.existing)
const editor = ref<InstanceType<typeof TaskRichEditor>>()
const latest = ref<AgentRuleTemplate>()
const saving = ref(false)
const comparing = ref(false)
const conflict = ref(false)
const denied = ref(false)
const error = ref('')
const dirty = computed(() => snapshot.value !== JSON.stringify(draft))
const count = computed(() => countAgentRuleRunes(draft.content))
const tab = ref<'details' | 'content'>('details')
const form = ref<HTMLFormElement>()
const category = ref<HTMLInputElement>()
const name = ref<HTMLInputElement>()
const order = ref<HTMLInputElement>()

async function validateDraft() {
  error.value = ''
  const invalid = Array.from(form.value?.querySelectorAll<HTMLInputElement>('input, textarea, select') ?? [])
    .find(field => field.willValidate && !field.validity.valid)
  if (invalid) {
    tab.value = 'details'
    await nextTick()
    invalid.focus()
    invalid.reportValidity()
    return false
  }
  if (!draft.name.trim() || !draft.category.trim() || !Number.isInteger(draft.sortOrder)
    || draft.sortOrder < -2147483648 || draft.sortOrder > 2147483647) {
    tab.value = 'details'
    error.value = '请输入有效的模板名称、分类与排序。'
    await nextTick()
    const target = !draft.category.trim() ? category : !draft.name.trim() ? name : order
    target.value?.focus()
    return false
  }
  if (!draft.content.trim() || count.value > agentRuleLimit) {
    tab.value = 'content'
    error.value = '请输入正文并检查码位上限。'
    await nextTick()
    editor.value?.focus()
    return false
  }
  return true
}

async function close() {
  if (saving.value) return
  if (dirty.value && !(await confirmAction('模板修改尚未保存，确认关闭？', '关闭模板', false, '丢弃草稿'))) return
  emit('close')
}

async function save() {
  if (saving.value || conflict.value || denied.value || props.offline || !await validateDraft()) return
  saving.value = true
  error.value = ''
  try {
    await saveAgentRuleTemplate(draft, existing.value)
    emit('saved')
  } catch (cause) {
    const status = cause instanceof ApiError ? cause.status : 0
    conflict.value = status === 412
    denied.value = status === 403
    error.value = conflict.value ? '模板已被更新，草稿仍保留。请对照服务器版本。'
      : denied.value ? '模板管理权限已变更，草稿仍保留。'
        : status === 409 ? '该资源类型下已有同名模板，请更改名称。'
          : status === 422 ? '请检查模板字段与正文字符。'
            : '无法保存模板，请联网后重试。'
    if (status === 409) {
      tab.value = 'details'
      void nextTick(() => name.value?.focus())
    }
  } finally {
    saving.value = false
  }
}

async function compare() {
  if (!existing.value || comparing.value || props.offline) return
  comparing.value = true
  try {
    latest.value = await getAgentRuleTemplate(existing.value.id)
  } catch {
    error.value = '无法读取服务器版本，草稿仍保留。'
  } finally {
    comparing.value = false
  }
}

function compareDraft(item: AgentRuleTemplate): AgentRuleTemplateDraft {
  const { resourceKind, category, name, description, content, isEnabled, sortOrder } = item
  return { resourceKind, category, name, description, content: content ?? '', isEnabled, sortOrder }
}

async function reload() {
  const item = latest.value
  if (!item || (dirty.value && !(await confirmAction('加载服务器版本将替换当前草稿。', '加载模板版本')))) return
  existing.value = item
  Object.assign(draft, compareDraft(item))
  snapshot.value = JSON.stringify(draft)
  conflict.value = false
  error.value = ''
  latest.value = undefined
}

function insert(placeholder: string) {
  if (!editor.value?.insertText(placeholder)) draft.content += placeholder
}
</script>

<template>
  <ElDialog :model-value="true" :title="existing ? '编辑规则模板' : '新建模板'" width="min(96vw, 960px)" append-to-body
    :fullscreen="compact" :align-center="!compact" :class="compact ? 'mobile-fullscreen-dialog' : 'app-scroll-dialog'" :close-on-click-modal="false" :before-close="close">
    <form id="agent-template-edit-form" ref="form" class="template-editor" novalidate @submit.prevent="save">
      <div class="site-dialog-tabs" role="tablist" aria-label="模板设置">
        <button role="tab" type="button" :aria-selected="tab === 'details'" :class="{ active: tab === 'details' }" @click="tab = 'details'">基本信息</button>
        <button role="tab" type="button" :aria-selected="tab === 'content'" :class="{ active: tab === 'content' }" @click="tab = 'content'">规则正文</button>
      </div>
      <fieldset v-show="tab === 'details'" :disabled="saving || denied">
        <label>资源类型<select v-model="draft.resourceKind" :disabled="existing?.isBuiltIn">
          <option v-for="(label, kind) in agentRuleTemplateLabels" :key="kind" :value="kind">{{ label }}</option>
        </select></label>
        <label>分类<input ref="category" v-model="draft.category" required maxlength="60" /></label>
        <label>模板名称<input ref="name" v-model="draft.name" required maxlength="120" /></label>
        <label>排序权重<input ref="order" v-model.number="draft.sortOrder" required type="number" step="1" /></label>
        <label class="template-enable"><input v-model="draft.isEnabled" type="checkbox" /> 启用模板</label>
        <label class="wide">适用场景<textarea v-model="draft.description" rows="2" maxlength="500" /></label>
      </fieldset>
      <div v-show="tab === 'content'" class="template-insert">
          <button type="button" class="secondary-button" :disabled="saving || denied" @click="insert('{{resourceName}}')">插入资源名占位符</button>
          <button type="button" class="secondary-button" :disabled="saving || denied" @click="insert('{{date}}')">插入日期占位符</button>
        <span :class="{ 'template-error': count > agentRuleLimit }">{{ count.toLocaleString() }} / 20,000 码位</span>
      </div>
      <TaskRichEditor v-show="tab === 'content'" ref="editor" v-model="draft.content" format="markdown" lock-format="markdown" context-label="模板正文"
        :task-title="draft.name" :min-height="220" :disabled="saving || denied" />
      <p v-if="error" class="template-error" role="alert">{{ error }}</p>
      <button v-if="conflict" type="button" class="secondary-button compare-template" :disabled="comparing || offline"
        @click="compare">查看服务器版本</button>
      <div v-if="latest" class="template-compare">
        <p>服务器版本 {{ latest.version }} · {{ latest.name }}</p>
        <TaskRichPreview :content="latest.content" format="markdown" />
        <button type="button" class="secondary-button" @click="reload">加载此版本</button>
      </div>
    </form>
    <template #footer>
      <p v-if="offline" class="template-error" role="status">已离线，当前草稿仍保留。请联网后保存。</p>
      <div class="template-editor-actions">
        <button type="button" class="secondary-button" @click="close">取消</button>
        <button type="submit" form="agent-template-edit-form" class="primary-button" :disabled="saving || conflict || denied || offline">
          {{ saving ? '正在保存…' : '保存模板' }}
        </button>
      </div>
    </template>
  </ElDialog>
</template>

<style scoped>
.template-editor { display: grid; grid-template-columns: minmax(0, 1fr); min-width: 0; gap: 12px; }
fieldset { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 12px; padding: 0; margin: 0; border: 0; min-width: 0; }
label { display: grid; gap: 5px; min-width: 0; }
label input:not([type="checkbox"]), label select, label textarea { width: 100%; min-width: 0; border-color: #758781; }
.wide { grid-column: 1 / -1; }
.template-enable { display: flex; gap: 8px; align-items: center; min-height: var(--control-height); }
.template-enable input { margin: 0; }
.template-insert, .template-editor-actions { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; }
.template-editor-actions { justify-content: end; }
.template-error { color: var(--danger); }
.template-editor p { margin: 0; }
.template-compare { display: grid; grid-template-columns: minmax(0, 1fr); min-width: 0; gap: 8px; padding: 12px; border: 1px solid var(--control-border); border-radius: var(--control-radius); }
.compare-template, .template-compare button { justify-self: start; }
@media (max-width: 760px) {
  fieldset { grid-template-columns: minmax(0, 1fr); }
  .template-editor button, .template-editor select, .template-enable { min-height: var(--control-height); }
}
</style>
