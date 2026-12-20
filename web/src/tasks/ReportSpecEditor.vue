<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { api } from '../api'
import { projectsInScope } from './projectUi'
import { useProjectTreeReader } from './projectTreeReader'
import { search, taskError, taskPath, type Page } from './tasksApi'
import { label, type Catalog, type Dimension, type Filter, type Spec } from './analyticsApi'
const props = defineProps<{ catalog: Catalog; scope: string; permissionRevision?: number }>()
const projectTree = useProjectTreeReader()
const spec = defineModel<Spec>({ required: true })
const metric = computed(() => props.catalog.metrics.find((m) => m.metric === spec.value.metric))
const modes = computed(
  () =>
    metric.value?.presentations.filter((mode) => {
      const date = spec.value.groupBy.some((d) => d.grain)
      return (
        mode === 'table' ||
        (mode === 'number' && !spec.value.groupBy.length) ||
        (mode === 'bar' && spec.value.groupBy.length === 1 && !date) ||
        (mode === 'line' && date)
      )
    }) ?? []
)
const rangeType = computed(() => {
  const range = spec.value.timeRange
  return range ? ('from' in range ? 'from/to' : Object.keys(range)[0]) : ''
})
const valueOf = (e: Event) => (e.target as HTMLInputElement).value
function selectMetric(id: string) {
  const selected = props.catalog.metrics.find((m) => m.metric === id)
  if (selected)
    spec.value = {
      schemaVersion: 1,
      source: selected.source,
      metric: id,
      groupBy: [],
      filters: [],
      presentation: 'number'
    }
}
function dimension(index: number, field: string) {
  const dims = [...spec.value.groupBy]
  if (!field) dims.splice(index, 1)
  else dims[index] = field === metric.value?.dateField ? { field, grain: 'week' } : { field }
  spec.value.groupBy = dims
  if (!modes.value.includes(spec.value.presentation))
    spec.value.presentation = dims.length ? 'table' : 'number'
  if (dims.some((d) => d.grain) && !spec.value.timeRange) setRange('lastNDays')
}
function available(index: number) {
  return (metric.value?.groupBy ?? []).filter(
    (field) => !spec.value.groupBy.some((d: Dimension, i: number) => i !== index && d.field === field)
  )
}
function setRange(type: string) {
  if (!type) delete spec.value.timeRange
  else if (type === 'from/to') spec.value.timeRange = { from: '', to: '' }
  else spec.value.timeRange = { [type]: type === 'lastCompleteWeeks' ? 4 : 30 }
}
function changeFilter(index: number, field: string, op: Filter['op']) {
  spec.value.filters[index] = op === 'eq' ? { field, op, value: '' } : { field, op, values: [] }
}
const filterChoices: Record<string, string[]> = {
  status: ['todo', 'in_progress', 'done', 'canceled'],
  action: ['deploy', 'rollback'],
  outcome: ['succeeded', 'failed']
}
type FilterChoice = { id: string; name: string }
const projects = ref<FilterChoice[]>([])
const assignees = ref<FilterChoice[]>([])
const nextAssignee = ref<string | null>(null)
const optionsError = ref('')
const assigneesBusy = ref(false)
const needsProjects = computed(() => spec.value.filters.some(filter => filter.field === 'projectId'))
const needsAssignees = computed(() =>
  spec.value.filters.some(filter => filter.field === 'assigneeId' || filter.field === 'actorId')
)
let choiceRequest = 0
async function readAssignees(more = false) {
  if (assigneesBusy.value) return
  const request = choiceRequest
  assigneesBusy.value = true
  try {
    const page = await api<Page<{ id: string; displayName: string }>>(taskPath(props.scope) + '/assignee-filter' +
      search({ includeDescendants: true, limit: 100, cursor: more ? nextAssignee.value : null }))
    if (request !== choiceRequest) return
    const found = page.items.map(person => ({ id: person.id, name: person.displayName }))
    assignees.value = more ? [...assignees.value, ...found] : found
    nextAssignee.value = page.nextCursor
  } catch (error) {
    if (request === choiceRequest) optionsError.value = taskError(error)
  } finally {
    if (request === choiceRequest) assigneesBusy.value = false
  }
}
watch([() => props.scope, () => props.permissionRevision, needsProjects, needsAssignees], async () => {
  const request = ++choiceRequest
  projects.value = []
  assignees.value = []
  nextAssignee.value = null
  optionsError.value = ''
  assigneesBusy.value = false
  if (needsAssignees.value) void readAssignees()
  if (!needsProjects.value) return
  try {
    const useTree = await projectTree.read()
    if (request === choiceRequest) projects.value = projectsInScope(useTree().nodes, props.scope)
  } catch (error) {
    if (request === choiceRequest) optionsError.value = taskError(error)
  }
}, { immediate: true })
function choiceOptions(filter: Filter) {
  const selected = filter.op === 'eq' ? [filter.value] : filter.values ?? []
  const current = filter.field === 'projectId' ? projects.value
    : (filter.field === 'assigneeId' || filter.field === 'actorId') ? assignees.value
    : filterChoices[filter.field]?.map(id => ({ id, name: label(id) }))
  if (!current) return undefined
  const unavailable = selected.filter((id): id is string => !!id && !current.some(option => option.id === id))
    .map((id, index) => ({ id, name: `原有筛选项 ${index + 1}` }))
  return [...current, ...unavailable]
}
const rangeLabels: Record<string, string> = {
  'from/to': '指定日期',
  lastNDays: '最近若干天',
  nextNDays: '未来若干天',
  lastCompleteWeeks: '最近完整周'
}
</script>
<template>
  <div class="spec">
    <label>
      统计指标
      <select :value="spec.metric" @change="selectMetric(valueOf($event))">
        <option v-for="m in catalog.metrics" :key="m.metric" :value="m.metric">
          {{ label(m.source) }} · {{ label(m.metric) }}
        </option>
      </select>
    </label>
    <p v-if="metric?.limitation" class="hint">{{ metric.limitation }}</p>
    <div class="pair" v-for="index in Math.min(2, spec.groupBy.length + 1)" :key="index">
      <label>
        {{ index === 1 ? '分组维度' : '第二维度' }}
        <select :value="spec.groupBy[index - 1]?.field ?? ''" @change="dimension(index - 1, valueOf($event))">
          <option value="">无</option>
          <option v-for="field in available(index - 1)" :key="field" :value="field">
            {{ label(field) }}
          </option>
        </select>
      </label>
      <label v-if="spec.groupBy[index - 1]?.grain">
        日期粒度
        <select v-model="spec.groupBy[index - 1].grain">
          <option value="day">按天</option>
          <option value="week">按周</option>
        </select>
      </label>
    </div>
    <div class="pair">
      <label>
        展示方式
        <select v-model="spec.presentation">
          <option v-for="mode in modes" :key="mode" :value="mode">{{ label(mode) }}</option>
        </select>
      </label>
      <label>
        统计时段
        <select :value="rangeType" @change="setRange(valueOf($event))">
          <option value="" :disabled="spec.groupBy.some((d) => d.grain)">不限日期</option>
          <option v-for="r in metric?.timeRanges" :key="r" :value="r">{{ rangeLabels[r] }}</option>
        </select>
      </label>
    </div>
    <div v-if="rangeType === 'from/to' && spec.timeRange" class="pair">
      <label>
        起始日期
        <input v-model="spec.timeRange.from" type="date" min="2000-01-01" max="2100-12-31" required />
      </label>
      <label>
        结束日期
        <input v-model="spec.timeRange.to" type="date" min="2000-01-01" max="2100-12-31" required />
      </label>
    </div>
    <label v-else-if="rangeType && spec.timeRange">
      {{ rangeType === 'lastCompleteWeeks' ? '周数' : '天数' }}
      <input
        type="number"
        v-model.number="spec.timeRange[rangeType]"
        required
        min="1"
        :max="rangeType === 'lastCompleteWeeks' ? 52 : 366"
      />
    </label>
    <fieldset>
      <legend>筛选条件</legend>
      <div v-for="(f, i) in spec.filters" :key="i" class="pair conditions">
        <label>
          字段
          <select :value="f.field" @change="changeFilter(i, valueOf($event), 'eq')">
            <option v-for="field in metric?.filters" :key="field" :value="field">{{ label(field) }}</option>
          </select>
        </label>
        <label>
          匹配
          <select :value="f.op" @change="changeFilter(i, f.field, valueOf($event) as Filter['op'])">
            <option value="eq">等于</option>
            <option value="in">属于</option>
          </select>
        </label>
        <label v-if="choiceOptions(f) && f.op === 'eq'">
          值
          <select v-model="f.value" required>
            <option value="" disabled>请选择</option>
            <option v-for="choice in choiceOptions(f)" :key="choice.id" :value="choice.id">{{ choice.name }}</option>
          </select>
        </label>
        <label v-else-if="choiceOptions(f)">
          值（可多选）
          <select multiple required v-model="f.values">
            <option v-for="choice in choiceOptions(f)" :key="choice.id" :value="choice.id">{{ choice.name }}</option>
          </select>
        </label>
        <label v-else-if="f.op === 'eq'">
          值
          <input v-model="f.value" required />
        </label>
        <label v-else>
          值（每行一个）
          <textarea
            :value="f.values?.join('\n')"
            required
            @change="f.values = valueOf($event).split(/\r?\n/).map(value => value.trim()).filter(Boolean)"
          />
        </label>
        <button type="button" class="text-button danger-text" @click="spec.filters.splice(i, 1)">移除条件</button>
      </div>
      <button v-if="nextAssignee" type="button" class="secondary-button small-btn" :disabled="assigneesBusy" @click="readAssignees(true)">更多负责人</button>
      <p v-if="optionsError" class="alert-text" role="alert">{{ optionsError }}</p>
      <button
        type="button"
        class="secondary-button small-btn"
        v-if="metric && spec.filters.length < 8"
        @click="changeFilter(spec.filters.length, metric.filters[0], 'eq')"
      >
        添加条件
      </button>
    </fieldset>
  </div>
</template>
<style scoped>
.spec {
  display: grid;
  gap: 10px;
}
.spec label {
  display: grid;
  gap: 4px;
  min-width: 0;
  margin: 0;
  font-size: 12px;
  font-weight: 600;
  color: var(--ink-2);
}
.spec select,
.spec input:not([type='checkbox']):not([type='radio']) {
  min-height: var(--ctrl-h, 30px);
  height: var(--ctrl-h, 30px);
  padding: 0 9px;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background-color: var(--surface);
  color: var(--ink);
  font-size: var(--ctrl-font, 12.5px);
}
.spec select:not([multiple]) {
  padding: 0 26px 0 9px;
}
.spec select[multiple] {
  height: auto;
  min-height: 84px;
  padding: 4px;
  background-image: none;
}
.spec textarea {
  min-height: 72px;
  padding: 6px 9px;
  font-size: 12.5px;
}
.hint {
  margin: 0;
  font-size: 12px;
  color: var(--muted);
}
.alert-text {
  margin: 0;
  font-size: 12px;
  color: var(--danger);
}
.pair {
  display: flex;
  gap: 10px;
  align-items: end;
  flex-wrap: wrap;
}
.pair > label {
  flex: 1;
  min-width: 140px;
}
.spec fieldset {
  padding: 10px 12px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--sidebar);
  display: grid;
  gap: 8px;
}
.conditions {
  margin-bottom: 4px;
}
.spec legend {
  padding: 0 6px;
  font-size: 12px;
  font-weight: 650;
  color: var(--ink);
}
.small-btn {
  justify-self: start;
  min-height: var(--ctrl-h, 28px);
  padding: 0 10px;
  font-size: 12px;
}
.danger-text {
  color: var(--danger);
}
</style>
