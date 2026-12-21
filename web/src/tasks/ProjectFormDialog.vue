<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { ElDialog } from 'element-plus'
import { api } from '../api'
import { confirmAction } from '../dialog'
import { layoutState } from '../mobile/layout'
import AgentInstructionsSection from '../AgentInstructionsSection.vue'
import ManagedEditorDialog from '../shared/ManagedEditorDialog.vue'
import ProjectWorkflow from './ProjectWorkflow.vue'
import { projectError, projectPath, useCommand, type ProjectFormMode, type ProjectNode, type ResourceChoices } from './projectUi'

const props = defineProps<{ mode: ProjectFormMode; project?: ProjectNode; parent?: ProjectNode; meId: string }>()
const emit = defineEmits<{ close: []; changed: []; denied: []; mode: [mode: ProjectFormMode, project: ProjectNode] }>()
const compact = computed(() => layoutState.level === 'compact')
const create = computed(() => props.mode === 'create')
const edit = computed(() => create.value || props.mode === 'edit')
const editor = ref<InstanceType<typeof ManagedEditorDialog>>()
const rules = ref<InstanceType<typeof AgentInstructionsSection>>()
const workflow = ref(false)
const name = ref('')
const description = ref('')
const workspaceIds = ref<string[]>([])
const siteIds = ref<string[]>([])
const baseline = ref<ProjectNode>()
const options = ref<ResourceChoices>()
const loading = ref(false)
const loadError = ref('')
const { busy, uncertain, conflict, error, errorField, send, reset } = useCommand<{ projectId: string }>()
const fieldsLocked = computed(() => loading.value || !options.value || busy.value || uncertain.value || conflict.value)
const tabs = [{ id: 'basic', label: '基本信息' }, { id: 'workspaces', label: '关联知识库' }, { id: 'sites', label: '关联站点' }]
const ids = (resources: ProjectNode['effectiveSites'] | undefined) => (resources ?? []).flatMap(resource => resource.id ? [resource.id] : [])

watch(() => [props.mode, props.project?.id, props.parent?.id] as const, async ([mode, projectId, parentId], _, cleanup) => {
  const controller = new AbortController()
  cleanup(() => controller.abort())
  reset(); loadError.value = ''; options.value = undefined
  name.value = ''; description.value = ''; workspaceIds.value = []; siteIds.value = []; baseline.value = undefined
  if (mode !== 'create' && mode !== 'edit') return
  loading.value = true
  try {
    const params = new URLSearchParams()
    if (projectId) params.set('projectId', projectId)
    if (parentId) params.set('parentId', parentId)
    const config = { signal: controller.signal, networkOnly: true }
    const [resources, current] = await Promise.all([
      api<ResourceChoices>('/v1/projects/linkable-resources?' + params, config),
      projectId ? api<ProjectNode>(projectPath(projectId), config) : Promise.resolve(undefined)
    ])
    if (controller.signal.aborted) return
    baseline.value = current
    options.value = resources
    name.value = current?.name ?? ''
    description.value = current?.description ?? ''
    workspaceIds.value = ids(current?.effectiveWorkspaces).filter(id => !resources.inheritedWorkspaceIds.includes(id))
    siteIds.value = ids(current?.effectiveSites).filter(id => !resources.inheritedSiteIds.includes(id))
  } catch (cause) {
    if (!controller.signal.aborted) loadError.value = projectError(cause)
  } finally {
    if (!controller.signal.aborted) loading.value = false
  }
}, { immediate: true })

async function save() {
  const previous = baseline.value
  const resources = options.value
  if (!resources || loading.value || busy.value || conflict.value) return
  const meta = { name: name.value.trim(), description: description.value }
  if (!meta.name) { await editor.value?.showFieldError('name', '请输入项目名称。'); return }
  const delta = (old: string[], draft: string[]) => draft.filter(id => !old.includes(id))
  const oldWorkspaces = ids(previous?.effectiveWorkspaces).filter(id => !resources.inheritedWorkspaceIds.includes(id))
  const oldSites = ids(previous?.effectiveSites).filter(id => !resources.inheritedSiteIds.includes(id))
  const result = await send(() => previous ? {
    path: projectPath(previous.id), method: 'PATCH', tag: previous.etag,
    body: { ...meta, addWorkspaceIds: delta(oldWorkspaces, workspaceIds.value), removeWorkspaceIds: delta(workspaceIds.value, oldWorkspaces),
      addSiteIds: delta(oldSites, siteIds.value), removeSiteIds: delta(siteIds.value, oldSites) }
  } : {
    path: '/v1/projects', method: 'POST', body: { ...meta, parentId: props.parent?.id ?? null, workspaceIds: workspaceIds.value, siteIds: siteIds.value }
  })
  if (result) { emit('changed'); emit('close'); return }
  if (errorField.value) {
    const field = /workspace/i.test(errorField.value) ? 'workspaces' : /site/i.test(errorField.value) ? 'sites' : errorField.value
    await editor.value?.showFieldError(field, error.value)
  }
}

async function archive() {
  const project = props.project
  if (!project || !await confirmAction('归档项目后，项目及其记录将从当前工作台移除。', '归档项目', true)) return
  const result = await send(() => ({ path: projectPath(project.id) + '/archive', method: 'POST', tag: project.etag, body: {} }))
  if (result) { emit('changed'); emit('close') }
}

async function close() {
  if (rules.value && !await rules.value.confirmLeave()) return
  emit('close')
}
</script>

<template>
  <ManagedEditorDialog v-if="edit" ref="editor" :title="create ? '新建项目' : '编辑项目'" :tabs="tabs"
    :busy="busy" :error="loadError || error" :submit-disabled="loading || !options || conflict"
    :submit-label="uncertain && !busy ? '按原请求重试' : undefined"
    close-while-busy @submit="save" @close="reset(); emit('close')">
    <template #basic>
      <label>项目名称<input :disabled="fieldsLocked" v-model="name" required maxlength="160" data-field="name" /></label>
      <label>简介<textarea :disabled="fieldsLocked" v-model="description" rows="4" maxlength="1000" data-field="description" /></label>
    </template>
    <template #workspaces>
      <fieldset :disabled="fieldsLocked" data-field="workspaces"><legend>关联知识库</legend>
        <label v-for="resource in options?.workspaces" :key="resource.id!">
          <input v-if="resource.id && options?.inheritedWorkspaceIds.includes(resource.id)" type="checkbox" checked disabled />
          <input v-else-if="resource.id" v-model="workspaceIds" type="checkbox" :value="resource.id" />
          {{ resource.name }}
        </label>
      </fieldset>
    </template>
    <template #sites>
      <fieldset :disabled="fieldsLocked" data-field="sites"><legend>关联站点</legend>
        <label v-for="resource in options?.sites" :key="resource.id!">
          <input v-if="resource.id && options?.inheritedSiteIds.includes(resource.id)" type="checkbox" checked disabled />
          <input v-else-if="resource.id" v-model="siteIds" type="checkbox" :value="resource.id" />
          {{ resource.name }}
        </label>
      </fieldset>
    </template>
  </ManagedEditorDialog>
  <ProjectWorkflow v-else-if="workflow && project" :project-id="project.id" @close="workflow = false" @saved="emit('changed'); workflow = false" />
  <ElDialog v-else-if="project" :model-value="true" :title="project.name" width="min(92vw, 680px)"
    :fullscreen="compact" :align-center="!compact" :class="compact ? 'mobile-fullscreen-dialog' : 'app-scroll-dialog'"
    append-to-body :before-close="close">
    <AgentInstructionsSection v-if="mode === 'agent-rules'" ref="rules" kind="project" :resource-id="project.id" />
    <template v-else>
      <p>{{ project.description }}</p>
      <p v-if="project.effectiveWorkspaces?.length">知识库 · {{ project.effectiveWorkspaces.map(resource => resource.name).join('、') }}</p>
      <p v-if="project.effectiveSites?.length">站点 · {{ project.effectiveSites.map(resource => resource.name).join('、') }}</p>
      <div class="dialog-actions">
        <button type="button" class="secondary-button" @click="emit('mode', 'edit', project)">编辑项目</button>
        <button type="button" class="secondary-button" @click="emit('mode', 'agent-rules', project)">Agent 规则</button>
        <button type="button" class="secondary-button" @click="workflow = true">项目工作流</button>
        <button v-if="project.canArchive" type="button" class="text-button danger" :disabled="busy" @click="archive">归档项目</button>
      </div>
    </template>
    <p v-if="error" class="form-error" role="alert">{{ error }}</p>
  </ElDialog>
</template>
