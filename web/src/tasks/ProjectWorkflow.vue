<script setup lang="ts">
import { onMounted, ref, watch } from 'vue'
import { api, ApiError } from '../api'
import ManagedEditorDialog from '../shared/ManagedEditorDialog.vue'
import { commandKeys, taskError } from './tasksApi'

type Category = 'todo' | 'in_progress' | 'done' | 'canceled'
interface State { key: string; name: string; category: Category; color: string; sortOrder: number }
interface Transition { from: string; to: string; requireNote: boolean; allowedRoles: string[]; label?: string }
interface Definition { schemaVersion: number; initialStatus: string; states: State[]; transitions: Transition[] }
interface Workflow { mode: string; presetKey?: string; effectiveDefinition: Definition; etag: string }
interface Preset { key: string; name: string; definition: Definition }
interface Validation {
  valid: boolean
  graphErrors: string[]
  taskConflicts: { status: string; taskCount: number }[]
  plannedMigrations: { fromStatus: string; toStatus: string; taskCount: number }[]
  targetDefinition: Definition | null
}
const props = defineProps<{ projectId: string }>()
const emit = defineEmits<{ close: []; saved: [] }>()
const endpoint = `/v1/projects/${props.projectId}/workflow`
const tabs = [{ id: 'states', label: '状态' }, { id: 'transitions', label: '流转' }, { id: 'migration', label: '任务迁移' }]
const categories: Record<Category, string> = { todo: '待办', in_progress: '进行中', done: '已完成', canceled: '已取消' }
const colors = ['gray', 'blue', 'amber', 'purple', 'green', 'red']
const editor = ref<InstanceType<typeof ManagedEditorDialog>>()
const current = ref<Workflow>()
const definition = ref<Definition>()
const presets = ref<Preset[]>([])
const mode = ref('custom')
const presetKey = ref('')
const migration = ref<Record<string, string>>({})
const conflicts = ref<Validation['taskConflicts']>([])
const targetDefinition = ref<Definition>()
const busy = ref(false)
const error = ref('')
const keyFor = commandKeys()

watch(() => JSON.stringify([mode.value, presetKey.value, definition.value?.states.map(state => state.key)]), () => {
  migration.value = {}
  conflicts.value = []
  targetDefinition.value = undefined
})

function copy(value: Definition) {
  return JSON.parse(JSON.stringify(value)) as Definition
}

onMounted(async () => {
  busy.value = true
  try {
    const [workflow, catalog] = await Promise.all([
      api<Workflow>(endpoint),
      api<{ items: Preset[] }>('/v1/admin/workflow-presets'),
    ])
    current.value = workflow
    mode.value = workflow.mode === 'custom' && workflow.presetKey ? 'preset' : workflow.mode
    presetKey.value = workflow.presetKey ?? catalog.items[0]?.key ?? ''
    definition.value = copy(workflow.effectiveDefinition)
    presets.value = catalog.items
  } catch (cause) { error.value = taskError(cause) }
  finally { busy.value = false }
})

function renameState(state: State, key: string) {
  const workflow = definition.value
  if (!workflow || key === state.key) return
  if (workflow.initialStatus === state.key) workflow.initialStatus = key
  for (const transition of workflow.transitions) {
    if (transition.from === state.key) transition.from = key
    if (transition.to === state.key) transition.to = key
  }
  state.key = key
}

function applyPreset() {
  const preset = presets.value.find(item => item.key === presetKey.value)
  if (preset) definition.value = copy(preset.definition)
}

async function save() {
  if (!current.value || !definition.value || busy.value) return
  busy.value = true
  error.value = ''
  const body = { mode: mode.value === 'preset' ? 'custom' : mode.value, presetKey: mode.value === 'preset' ? presetKey.value : null,
    definition: mode.value === 'custom' ? copy(definition.value) : null,
    statusMigrationMap: Object.fromEntries(Object.entries(migration.value).filter(([, target]) => target)) }
  const headers = { 'Content-Type': 'application/json' }
  try {
    const result = await api<Validation>(endpoint + '/validate', { method: 'POST', headers, body: JSON.stringify(body) })
    targetDefinition.value = result.targetDefinition ?? undefined
    const targetKeys = new Set(targetDefinition.value?.states.map(state => state.key))
    conflicts.value = [...result.taskConflicts, ...result.plannedMigrations
      .filter(item => !targetKeys.has(item.fromStatus))
      .map(item => ({ status: item.fromStatus, taskCount: item.taskCount }))]
    migration.value = Object.fromEntries(Object.entries(migration.value)
      .filter(([from, to]) => !targetKeys.has(from) && targetKeys.has(to)))
    if (!result.valid) {
      const first = result.graphErrors[0]
      const field = targetDefinition.value && (conflicts.value.length || first?.includes('Migration'))
        ? 'migration' : first?.startsWith('transition') ? 'transitions' : 'states'
      error.value = first ?? '请为旧状态中的现有任务选择迁移目标。'
      busy.value = false
      await editor.value?.showFieldError(field, error.value)
      return
    }
    await api(endpoint, { method: 'PUT', headers: { ...headers, 'If-Match': current.value.etag },
      body: JSON.stringify({ ...body, clientRequestId: keyFor(endpoint, body) }) })
    emit('saved')
  } catch (cause) {
    error.value = taskError(cause)
    if (cause instanceof ApiError && (cause.field === 'statusMigrationMap' || cause.error === 'workflow_status_in_use')) {
      busy.value = false
      await editor.value?.showFieldError('migration', error.value)
    }
  }
  finally { busy.value = false }
}
</script>

<template>
  <ManagedEditorDialog ref="editor" title="项目工作流" :tabs="tabs" :busy="busy" :error="error"
    :submit-disabled="!definition" @submit="save" @close="emit('close')">
    <template #states>
      <fieldset class="workflow-fields" :disabled="busy">
        <label>配置方式<select v-model="mode" data-field="states" :disabled="!definition">
          <option value="inherit">继承</option><option value="preset">使用预设</option><option value="custom">自定义</option>
        </select></label>
        <label v-if="mode === 'preset'">工作流预设<select v-model="presetKey" @change="applyPreset">
          <option v-for="preset in presets" :key="preset.key" :value="preset.key">{{ preset.name }}</option>
        </select></label>
        <template v-if="definition && mode === 'custom'">
          <label>初始状态<select v-model="definition.initialStatus" required>
            <option v-for="state in definition.states" :key="state.key" :value="state.key">{{ state.name }}</option>
          </select></label>
          <fieldset v-for="(state, index) in definition.states" :key="index" class="workflow-row">
            <legend>状态 {{ index + 1 }}</legend>
            <label>标识<input :value="state.key" required pattern="[a-z][a-z0-9_]{1,31}" @change="renameState(state, ($event.target as HTMLInputElement).value)" /></label>
            <label>名称<input v-model="state.name" required maxlength="24" /></label>
            <label>类别<select v-model="state.category"><option v-for="(label, key) in categories" :key="key" :value="key">{{ label }}</option></select></label>
            <label>颜色<select v-model="state.color"><option v-for="color in colors" :key="color">{{ color }}</option></select></label>
            <label>排序<input v-model.number="state.sortOrder" type="number" required /></label>
            <button type="button" class="text-button danger" @click="definition.states.splice(index, 1)">移除状态</button>
          </fieldset>
          <button type="button" class="secondary-button" @click="definition.states.push({ key: '', name: '', category: 'todo', color: 'gray', sortOrder: definition.states.length })">添加状态</button>
        </template>
      </fieldset>
    </template>
    <template #transitions>
      <fieldset v-if="definition && mode === 'custom'" class="workflow-fields" :disabled="busy"
        data-field="transitions" tabindex="-1">
        <fieldset v-for="(transition, index) in definition.transitions" :key="index" class="workflow-row">
          <legend>流转 {{ index + 1 }}</legend>
          <label>从<select v-model="transition.from" required><option v-for="state in definition.states" :key="state.key" :value="state.key">{{ state.name }}</option></select></label>
          <label>到<select v-model="transition.to" required><option v-for="state in definition.states" :key="state.key" :value="state.key">{{ state.name }}</option></select></label>
          <label>按钮名称<input v-model="transition.label" maxlength="24" /></label>
          <label><input v-model="transition.requireNote" type="checkbox" /> 要求填写说明</label>
          <button type="button" class="text-button danger" @click="definition.transitions.splice(index, 1)">移除流转</button>
        </fieldset>
        <button type="button" class="secondary-button" @click="definition.transitions.push({ from: '', to: '', requireNote: false, allowedRoles: ['any_writer'] })">添加流转</button>
      </fieldset>
      <p v-else>所选工作流使用已有流转配置。</p>
    </template>
    <template #migration>
      <fieldset class="workflow-fields" :disabled="busy" data-field="migration" tabindex="-1">
        <p v-if="!conflicts.length">如需迁移现有任务，首次保存校验会列出受影响的状态。</p>
        <label v-for="conflict in conflicts" :key="conflict.status">
          {{ conflict.status }} · {{ conflict.taskCount }} 个任务
          <select v-model="migration[conflict.status]">
            <option value="">选择目标状态</option>
            <option v-for="state in targetDefinition?.states" :key="state.key" :value="state.key">{{ state.name }}</option>
          </select>
        </label>
      </fieldset>
    </template>
  </ManagedEditorDialog>
</template>

<style scoped>
.workflow-fields { border: 0; margin: 0; padding: 0; min-width: 0; }
.workflow-row { display: grid; grid-template-columns: repeat(auto-fit, minmax(8rem, 1fr)); gap: .6rem; margin: .6rem 0; }
.workflow-row label { min-width: 0; }
</style>
