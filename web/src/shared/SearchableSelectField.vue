<script setup lang="ts" generic="T extends string | string[]">
import './admin-console.css'
import { computed, ref, useId } from 'vue'
import { ElOption, ElSelect } from 'element-plus'
import type { Choice } from '../tasks/tasksApi'

const props = defineProps<{
  label: string
  options: readonly Choice[]
  placeholder?: string
  noDataText?: string
  loading?: boolean
  disabled?: boolean
  required?: boolean
  multiple?: boolean
  minimum?: number
  limit?: number
  clearable?: boolean
  remote?: boolean
}>()
const emit = defineEmits<{ search: [term: string] }>()
const value = defineModel<T>({ required: true })
const selectId = useId()
const query = ref('')
const selectedIds = computed(() => Array.isArray(value.value) ? value.value : value.value ? [value.value] : [])
const invalid = computed(() => !props.disabled && selectedIds.value.length < (props.minimum ?? (props.required ? 1 : 0)))
const optionsShown = computed(() => {
  const term = query.value.trim().toLowerCase()
  const known = new Set(props.options.map(option => option.id))
  const previous = selectedIds.value.filter(id => !known.has(id)).map(id => ({ id, name: '已选项（' + id + '）' }))
  const all = [...props.options, ...previous]
  return term ? all.filter(option => option.name.toLowerCase().includes(term) || option.id.toLowerCase().includes(term)) : all
})
function filter(term: string) { query.value = term }
function remoteSearch(term: string) { emit('search', term) }
function visibilityChanged(open: boolean) {
  if (open && props.remote) remoteSearch('')
  if (!open) query.value = ''
}
</script>

<template>
  <div class="searchable-select-field" :data-managed-invalid="invalid ? '' : undefined">
    <label :for="selectId">{{ label }}</label>
    <ElSelect :id="selectId" v-model="value" :aria-label="label" :aria-describedby="invalid ? `${selectId}-error` : undefined"
      :placeholder="placeholder ?? `搜索并选择${label}`" :no-data-text="noDataText ?? '暂无可选项'"
      no-match-text="找不到匹配项" loading-text="正在载入…" :loading="loading" :disabled="disabled"
      filterable :remote="remote" :remote-method="remote ? remoteSearch : undefined"
      :filter-method="remote ? undefined : filter" @visible-change="visibilityChanged"
      :clearable="clearable" value-on-clear="" :multiple="multiple" :multiple-limit="limit ?? 0"
      :collapse-tags="multiple" :collapse-tags-tooltip="multiple" :max-collapse-tags="2">
      <ElOption v-for="option in optionsShown" :key="option.id" :value="option.id" :label="option.name" />
    </ElSelect>
    <p v-if="invalid" :id="`${selectId}-error`" class="form-error searchable-select-error" role="alert">
      {{ minimum ? `请至少选择 ${minimum} 个${label}。` : `请选择${label}。` }}
    </p>
  </div>
</template>

<style scoped>
.searchable-select-field { display: grid; align-content: start; gap: 6px; min-width: 0; }
.searchable-select-field > label { margin-block-end: 0; }
.searchable-select-field :deep(.el-select__wrapper) { min-height: var(--control-height); border-radius: var(--control-radius); }
.searchable-select-error { display: none; margin: 0; }
.managed-validation-attempted .searchable-select-error { display: block; }
</style>
