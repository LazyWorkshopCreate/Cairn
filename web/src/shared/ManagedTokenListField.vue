<script setup lang="ts">
import './admin-console.css'
import { ref } from 'vue'

const props = defineProps<{ label: string; type?: 'guid' | 'text'; limit?: number }>()
const values = defineModel<string[] | null>({ required: true })
const entry = ref('')
const error = ref('')
const guid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i

function add() {
  const value = entry.value.trim()
  if (!value || !values.value) return
  const normalized = props.type === 'text' ? value : value.toLowerCase()
  if (props.type !== 'text' && (!guid.test(normalized) || normalized === '00000000-0000-0000-0000-000000000000')) {
    error.value = '请输入有效的资源 ID。'
    return
  }
  if (values.value.includes(normalized)) { error.value = '该项已添加。'; return }
  if (values.value.length >= (props.limit ?? 64)) { error.value = '已达到允许的条目上限。'; return }
  values.value = [...values.value, normalized]
  entry.value = ''
  error.value = ''
}
</script>

<template>
  <fieldset class="console-group managed-token-list">
    <legend>{{ label }}</legend>
    <template v-if="values !== null">
      <div class="managed-token-input">
        <input v-model="entry" :aria-label="`${label}的新条目`" maxlength="128" @keydown.enter.prevent="add" />
        <button type="button" class="secondary-button" @click="add">添加</button>
      </div>
      <p v-if="error" role="alert" class="form-error">{{ error }}</p>
      <ul v-if="values.length" class="console-list">
        <li v-for="value in values" :key="value" class="console-row">
          <code>{{ value }}</code><button type="button" class="text-button console-compact" :aria-label="`移除 ${value}`" @click="values = values?.filter(item => item !== value) ?? []">移除</button>
        </li>
      </ul>
    </template>
  </fieldset>
</template>

<style scoped>
.managed-token-list { display: grid; gap: 8px; }
.managed-token-input { display: grid; grid-template-columns: minmax(0, 1fr) auto; gap: 8px; }
</style>
