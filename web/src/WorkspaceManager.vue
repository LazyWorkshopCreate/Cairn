<script setup lang="ts">
import { nextTick, ref } from 'vue'
import { ElDialog } from 'element-plus'
import { api, ApiError, type Workspace } from './api'
import AgentInstructionsSection from './AgentInstructionsSection.vue'
import { confirmAction } from './dialog'
import { layoutState } from './mobile/layout'
import { isDesktopShell } from './platform'
import { moveTabFocus } from './shared/formValidation'

const props = defineProps<{ workspace?: Workspace | null; defaultId: string; archive: (id: string) => Promise<boolean> }>()
const emit = defineEmits<{ created: [id: string]; refresh: []; share: []; 'link-audit': [] }>()
const open = ref(false)
const record = ref<Workspace>()
const tab = ref<'metadata' | 'rules'>('metadata')
const tabKeys = ['metadata', 'rules'] as const
const name = ref('')
const description = ref('')
const tags = ref('')
const error = ref('')
const saving = ref(false)
const nameInput = ref<HTMLInputElement>()
const rules = ref<InstanceType<typeof AgentInstructionsSection>>()

defineExpose({ show })

function show(create = false) {
  record.value = create ? undefined : props.workspace ?? undefined
  name.value = record.value?.name ?? ''
  description.value = record.value?.description ?? ''
  tags.value = record.value?.tags.join('，') ?? ''
  tab.value = 'metadata'
  error.value = ''
  open.value = true
}

async function save() {
  if (saving.value) return
  if (!name.value.trim()) {
    tab.value = 'metadata'
    error.value = '请输入知识库名称。'
    await nextTick()
    nameInput.value?.focus()
    return
  }
  const existing = record.value
  if (existing && rules.value && !rules.value.validateDraft()) {
    tab.value = 'rules'
    await nextTick()
    rules.value.focusEditor()
    return
  }
  saving.value = true
  error.value = ''
  try {
    const value = await api<Workspace>(existing ? `/v1/workspaces/${existing.id}/metadata` : '/v1/workspaces', {
      method: existing ? 'PUT' : 'POST',
      headers: { 'Content-Type': 'application/json', ...(existing ? { 'If-Match': `"m${existing.metadataVersion}"` } : {}) },
      body: JSON.stringify({ name: name.value.trim(), description: description.value,
        tags: tags.value.split(/[,，]/).map(tag => tag.trim()).filter(Boolean) })
    })
    if (existing) {
      record.value = { ...existing, ...value }
      emit('refresh')
      if (rules.value && !await rules.value.saveDraft()) {
        tab.value = 'rules'
        await nextTick()
        rules.value.focusEditor()
        return
      }
    } else emit('created', value.id)
    open.value = false
  } catch (cause) {
    tab.value = 'metadata'
    error.value = cause instanceof ApiError && cause.status === 412
      ? '知识库已在其他窗口更新，请重新打开编辑。'
      : cause instanceof Error ? cause.message : '保存失败。'
  } finally { saving.value = false }
}

async function workspaceAction(action: 'default' | 'archive') {
  const workspace = record.value
  if (!workspace || saving.value) return
  if (action === 'archive' && !await confirmAction('归档后此知识库的分享链接将停止访问。', '归档知识库')) return
  saving.value = true
  try {
    if (action === 'archive') {
      if (rules.value && !await rules.value.confirmLeave()) return
      if (!await props.archive(workspace.id)) return
    } else {
      await api(`/v1/workspaces/${workspace.id}/default`, { method: 'PUT' })
      emit('refresh')
    }
    open.value = false
  } catch (cause) {
    error.value = cause instanceof Error ? cause.message : '操作失败。'
  } finally { saving.value = false }
}

async function shareWorkspace() {
  if (saving.value || (rules.value && !await rules.value.confirmLeave())) return
  open.value = false
  emit('share')
}

async function auditWorkspaceLinks() {
  if (saving.value || (rules.value && !await rules.value.confirmLeave())) return
  open.value = false
  emit('link-audit')
}

async function close() {
  if (saving.value || (rules.value && !await rules.value.confirmLeave())) return
  open.value = false
}
</script>

<template>
  <ElDialog v-model="open" :title="record ? '编辑知识库' : '新建知识库'" width="min(92vw, 640px)"
    :fullscreen="layoutState.level === 'compact'" :align-center="layoutState.level !== 'compact'"
    :class="layoutState.level === 'compact' ? 'mobile-fullscreen-dialog' : 'app-scroll-dialog'"
    append-to-body destroy-on-close :before-close="close">
    <div v-if="record" class="site-dialog-tabs" role="tablist" aria-label="知识库设置"
      @keydown="moveTabFocus($event, tabKeys, tab, next => { tab = next })">
      <button type="button" role="tab" :tabindex="tab === 'metadata' ? 0 : -1"
        :aria-selected="tab === 'metadata'" :class="{ active: tab === 'metadata' }" @click="tab = 'metadata'">基本信息</button>
      <button type="button" role="tab" :tabindex="tab === 'rules' ? 0 : -1"
        :aria-selected="tab === 'rules'" :class="{ active: tab === 'rules' }" @click="tab = 'rules'">Agent 规则</button>
    </div>
    <form v-show="tab === 'metadata'" id="workspace-metadata" novalidate @submit.prevent="save">
      <label for="workspace-name">名称</label><input id="workspace-name" ref="nameInput" v-model="name" required maxlength="200" />
      <label for="workspace-description">简介</label><textarea id="workspace-description" v-model="description" rows="3" maxlength="1000" />
      <label for="workspace-tags">标签</label><input id="workspace-tags" v-model="tags" placeholder="用逗号分隔" />
      <div v-if="record && !isDesktopShell()" class="dialog-actions">
        <button type="button" class="secondary-button" @click="shareWorkspace">分享知识库</button>
        <button type="button" class="secondary-button" @click="auditWorkspaceLinks">链接审计</button>
        <button type="button" class="secondary-button" :disabled="saving || record.id === defaultId" @click="workspaceAction('default')">
          {{ record.id === defaultId ? '当前默认' : '设为默认' }}
        </button>
        <button v-if="record.id !== defaultId" type="button" class="text-button danger" :disabled="saving" @click="workspaceAction('archive')">归档</button>
      </div>
    </form>
    <div v-if="record" v-show="tab === 'rules'">
      <AgentInstructionsSection ref="rules" kind="workspace" :resource-id="record.id" />
    </div>
    <p v-if="error" class="form-error" role="alert">{{ error }}</p>
    <template #footer>
      <button type="button" class="secondary-button" :disabled="saving" @click="close">取消</button>
      <button type="submit" form="workspace-metadata" class="primary-button" :disabled="saving">保存</button>
    </template>
  </ElDialog>
</template>
