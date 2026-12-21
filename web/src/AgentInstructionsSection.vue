<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import { ApiError } from './api'
import AgentRuleTemplatePicker from './AgentRuleTemplatePicker.vue'
import { agentRuleLimit, countAgentRuleRunes, getAgentInstructions, putAgentInstructions,
  type AgentResourceKind, type ResourceAgentInstructions } from './agentInstructionsApi'
import { desktopOffline } from './desktop/bridge'
import { confirmAction } from './dialog'
import { hasVisibleMessageBox } from './fullscreen'
import { isDesktopShell } from './platform'
import TaskRichEditor from './tasks/TaskRichEditor.vue'
import TaskRichPreview from './tasks/TaskRichPreview.vue'

const props = withDefaults(
  defineProps<{ kind: AgentResourceKind; resourceId: string; readOnly?: boolean; fillHeight?: boolean }>(),
  { readOnly: false, fillHeight: false },
)
const emit = defineEmits<{ saved: [value: ResourceAgentInstructions] }>()
const data = ref<ResourceAgentInstructions>()
const latest = ref<ResourceAgentInstructions>()
const draft = ref('')
const loading = ref(false)
const reviewing = ref(false)
const saving = ref(false)
const loadError = ref('')
const error = ref('')
const notice = ref('')
const conflict = ref(false)
const permissionLost = ref(false)
const picker = ref(false)
const sectionRoot = ref<HTMLElement | null>(null)
const applyTemplateBtnRef = ref<HTMLButtonElement | null>(null)
const inherited = ref<Record<string, string>>({})
const ancestorLoading = ref('')
const ancestorError = ref('')
const reload = ref(0)
const isDirty = computed(() => draft.value !== (data.value?.content ?? ''))
const canEdit = computed(() => !props.readOnly && data.value?.canEdit === true && !permissionLost.value)
const runeCount = computed(() => countAgentRuleRunes(draft.value))
const hasDraft = computed(() => Boolean(draft.value.length) || isDirty.value)
const dateFormat = new Intl.DateTimeFormat('zh-CN', { dateStyle: 'medium', timeStyle: 'short' })

function onPickerEscape(event: KeyboardEvent) {
  if (event.key !== 'Escape' || !picker.value) return
  if (hasVisibleMessageBox()) return
  event.preventDefault()
  event.stopPropagation()
  event.stopImmediatePropagation()
  void closePicker()
}

async function closePicker() {
  if (!picker.value) return
  picker.value = false
  await nextTick()
  applyTemplateBtnRef.value?.focus()
}

watch(picker, active => {
  if (typeof document === 'undefined') return
  if (active) document.addEventListener('keydown', onPickerEscape, true)
  else document.removeEventListener('keydown', onPickerEscape, true)
})

onBeforeUnmount(() => {
  if (typeof document !== 'undefined') {
    document.removeEventListener('keydown', onPickerEscape, true)
  }
})

watch([() => props.kind, () => props.resourceId, reload], async ([kind, id], _old, onCleanup) => {
  const request = new AbortController()
  onCleanup(() => request.abort())
  loading.value = true
  loadError.value = ''
  try {
    const rule = await getAgentInstructions(kind, id, request.signal)
    if (request.signal.aborted) return
    accept(rule)
  } catch (failure) {
    if (request.signal.aborted) return
    loadError.value = failure instanceof ApiError && failure.status === 404
      ? '当前账号无法查看这项资源的规则。' : requestError('读取规则')
  } finally {
    if (!request.signal.aborted) loading.value = false
  }
}, { immediate: true })

function accept(rule: ResourceAgentInstructions) {
  data.value = rule
  draft.value = rule.content
  latest.value = undefined
  inherited.value = {}
  ancestorError.value = ''
  conflict.value = false
  permissionLost.value = false
  error.value = ''
}

function requestError(action: string) {
  return isDesktopShell() && desktopOffline() ? '请联网后查看或编辑 Agent 规则。' : `无法${action}，请重试。`
}

async function confirmLeave() {
  if (saving.value) return false
  return !isDirty.value || await confirmAction('规则草稿尚未保存，离开后将丢弃本次修改。', '离开 Agent 规则', false, '丢弃草稿')
}

function validateDraft(): boolean {
  if (!canEdit.value || !isDirty.value) return true
  if (countAgentRuleRunes(draft.value) > agentRuleLimit) {
    error.value = `规则正文不能超过 ${agentRuleLimit.toLocaleString()} 码位。`
    return false
  }
  return true
}

function focusEditor() {
  const target = sectionRoot.value?.querySelector<HTMLElement>('[contenteditable="true"], textarea, button')
  target?.focus()
}

async function save(content: string) {
  if (!canEdit.value || !data.value || saving.value || conflict.value) return
  if (countAgentRuleRunes(content) > agentRuleLimit) {
    error.value = `规则正文不能超过 ${agentRuleLimit.toLocaleString()} 码位。`
    return
  }
  const previous = data.value
  saving.value = true
  error.value = ''
  notice.value = ''
  try {
    const rule = await putAgentInstructions(props.kind, props.resourceId, content, previous.etag)
    accept(rule)
    notice.value = content.trim() ? '规则已保存。' : '规则已清空。'
    emit('saved', rule)
  } catch (failure) {
    if (failure instanceof ApiError && failure.status === 412) {
      conflict.value = true
      error.value = '规则已被更新。你的草稿仍在，可以对照服务器版本。'
    } else if (failure instanceof ApiError && (failure.status === 403 || failure.status === 404)) {
      permissionLost.value = true
      error.value = '当前权限已变更，无法保存。你仍可复制草稿。'
    } else if (failure instanceof ApiError && failure.status === 422) {
      error.value = '规则含无效字符或超过码位上限，请检查正文。'
    } else if (failure instanceof ApiError && failure.status === 409) {
      error.value = '当前资源已归档，无法保存。你仍可复制草稿。'
    } else {
      error.value = requestError('保存规则')
    }
  } finally {
    saving.value = false
  }
}

async function clear() {
  if (!(await confirmAction('确认清空当前资源保存的规则？', '清空规则', true, '确认清空'))) return
  await save('')
}

async function applyTemplate(content: string, append: boolean) {
  if (!canEdit.value || saving.value) return
  if (hasDraft.value && !append && !(await confirmAction('用此模板替换当前规则草稿？', '替换当前内容'))) return
  draft.value = append && draft.value ? draft.value + '\n\n' + content : content
  notice.value = ''
  await closePicker()
}

async function compareLatest() {
  if (reviewing.value) return
  reviewing.value = true
  try {
    latest.value = await getAgentInstructions(props.kind, props.resourceId)
    if (!latest.value.canEdit) permissionLost.value = true
  } catch {
    error.value = requestError('读取服务器版本')
  } finally {
    reviewing.value = false
  }
}

async function loadLatest() {
  const rule = latest.value
  if (!rule || !(await confirmLeave())) return
  accept(rule)
}

async function copyDraft() {
  try {
    await navigator.clipboard.writeText(draft.value)
    notice.value = '草稿已复制。'
  } catch {
    const file = new Blob([draft.value], { type: 'text/markdown;charset=utf-8' })
    const url = URL.createObjectURL(file)
    const download = document.createElement('a')
    download.href = url
    download.download = 'agent-instructions.md'
    download.click()
    setTimeout(() => URL.revokeObjectURL(url), 1000)
    notice.value = '草稿已导出。'
  }
}

async function readAncestor(id: string) {
  if (ancestorLoading.value) return
  ancestorLoading.value = id
  ancestorError.value = ''
  try {
    const rule = await getAgentInstructions('project', id)
    inherited.value[id] = rule.content
  } catch {
    ancestorError.value = '无法读取该上级项目的规则。'
  } finally {
    ancestorLoading.value = ''
  }
}

async function saveDraft() {
  if (!validateDraft()) return false
  if (isDirty.value) await save(draft.value)
  return !isDirty.value
}

defineExpose({ confirmLeave, saveDraft, validateDraft, focusEditor, isDirty })
</script>

<template>
  <section ref="sectionRoot" class="agent-instructions-section" :class="{ 'is-fill': fillHeight }" aria-label="Agent 规则">
    <p v-if="loading" class="muted" role="status">正在读取规则…</p>
    <div v-else-if="loadError" class="agent-rules-state">
      <p role="status">{{ loadError }}</p>
      <button type="button" class="secondary-button" @click="reload++">重新读取规则</button>
    </div>
    <template v-else-if="data">
      <AgentRuleTemplatePicker v-if="picker && canEdit" inline :kind="kind" :resource-name="data.resourceName"
        :has-draft="hasDraft" :busy="saving" @apply="applyTemplate" @close="closePicker" />

      <div v-show="!(picker && canEdit)" class="agent-instructions-body">
        <details v-if="data.inherited.length || data.truncatedAncestors.length" class="agent-rules-card agent-inherited-panel">
          <summary>上级项目继承规则</summary>
          <div class="agent-ancestor-list">
            <article v-for="ancestor in data.inherited" :key="ancestor.projectId" class="agent-rules-card">
              <h4>{{ ancestor.projectName }}</h4>
              <TaskRichPreview :content="ancestor.content" format="markdown" />
            </article>
            <article v-for="ancestor in data.truncatedAncestors" :key="ancestor.projectId" class="agent-rules-card">
              <h4>{{ ancestor.projectName }}</h4>
              <TaskRichPreview v-if="ancestor.projectId in inherited" :content="inherited[ancestor.projectId]"
                format="markdown" empty-text="暂未设置规则" />
              <button v-else type="button" class="secondary-button" :disabled="Boolean(ancestorLoading)"
                @click="readAncestor(ancestor.projectId)">按需读取（{{ ancestor.runeLength.toLocaleString() }} 码位）</button>
            </article>
            <p v-if="ancestorError" role="alert">{{ ancestorError }}</p>
          </div>
        </details>

        <div class="agent-rules-heading">
          <h3>{{ kind === 'project' ? '当前项目规则（优先）' : 'Agent 规则' }}</h3>
          <span v-if="data.version" class="muted agent-rule-version">
            版本 {{ data.version }}
            <template v-if="data.updatedByDisplayName"> · {{ data.updatedByDisplayName }}</template>
            <template v-if="data.updatedAt"> · {{ dateFormat.format(new Date(data.updatedAt)) }}</template>
          </span>
        </div>

        <template v-if="canEdit">
          <div class="agent-rule-actions">
            <button ref="applyTemplateBtnRef" type="button" class="secondary-button" :disabled="saving"
              @click="picker = true">从模板套用</button>
            <span :class="runeCount > agentRuleLimit ? 'rule-error' : 'muted'">{{ runeCount.toLocaleString() }} / 20,000 码位</span>
          </div>
          <TaskRichEditor v-model="draft" format="markdown" lock-format="markdown" context-label="Agent 规则"
            :task-title="data.resourceName" :min-height="200" :fill-height="fillHeight" :disabled="saving"
            default-mode="preview" />
          <p v-if="draft.includes('[请填写')" class="muted agent-rule-hint">草稿中还有待填写的内容，请在执行或发布前补全。</p>
          <div class="agent-rule-actions agent-save-actions">
            <button type="button" class="secondary-button" :disabled="saving || conflict || !data.hasContent" @click="clear">清空规则</button>
            <button type="button" class="primary-button" :disabled="saving || conflict || !isDirty || runeCount > agentRuleLimit"
              @click="save(draft)">{{ saving ? '正在保存…' : '保存规则' }}</button>
          </div>
        </template>
        <div v-else class="agent-rules-card is-readonly-card">
          <TaskRichPreview :content="isDirty ? draft : data.content" format="markdown" empty-text="暂未设置规则" />
        </div>

        <p v-if="error" class="rule-error" role="alert">{{ error }}</p>
        <p v-if="notice" class="muted" role="status">{{ notice }}</p>
        <div v-if="isDirty && (conflict || !canEdit || error)" class="agent-rule-actions">
          <button type="button" class="secondary-button" @click="copyDraft">复制草稿</button>
          <button v-if="conflict" type="button" class="secondary-button" :disabled="reviewing" @click="compareLatest">查看服务器版本</button>
        </div>
        <div v-if="latest" class="agent-rules-card latest-version">
          <h4>服务器版本 {{ latest.version }}</h4>
          <TaskRichPreview :content="latest.content" format="markdown" empty-text="暂未设置规则" />
          <button type="button" class="secondary-button" @click="loadLatest">加载此版本</button>
        </div>
      </div>
    </template>
  </section>
</template>

<style scoped>
.agent-instructions-section, .agent-instructions-body, .agent-ancestor-list { display: grid; gap: 10px; min-width: 0; }
.agent-instructions-section.is-fill {
  flex: 1;
  min-height: 0;
  height: 100%;
  display: flex;
  flex-direction: column;
  overflow-y: auto;
}
.agent-instructions-section.is-fill .agent-instructions-body {
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
  gap: 10px;
}
.agent-instructions-section p { margin: 0; }
.agent-rules-card {
  min-width: 0; padding: 12px; border: 1px solid var(--control-border);
  border-radius: var(--control-radius); overflow-wrap: anywhere;
}
.agent-instructions-section.is-fill .agent-inherited-panel,
.agent-instructions-section.is-fill .latest-version {
  max-height: 28%;
  overflow: auto;
  flex: none;
}
.agent-instructions-section.is-fill .is-readonly-card {
  flex: 1;
  min-height: 0;
  overflow: auto;
}
.agent-rules-card h4 { margin: 0 0 8px; font-size: 13px; }
.agent-rules-card summary { cursor: pointer; font-weight: 600; align-content: center; min-height: var(--control-height); }
.agent-rules-card details, .agent-ancestor-list { margin-top: 8px; }
.agent-ancestor-list button, .latest-version button, .agent-rules-state button { margin-top: 8px; }
.agent-rules-heading, .agent-rule-actions { display: flex; align-items: center; flex-wrap: wrap; gap: 8px; flex: none; }
.agent-rules-heading { justify-content: space-between; }
.agent-rules-heading h3 { margin: 0; font-size: 15px; }
.agent-rule-version { overflow-wrap: anywhere; }
.agent-rule-hint { flex: none; }
.agent-save-actions { flex: none; justify-content: end; }
.rule-error { flex: none; color: var(--danger); }
</style>
