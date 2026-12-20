<script setup lang="ts">
import './admin-console.css'
defineProps<{ label: string; placeholder: string; action: string; busy: boolean; disabled?: boolean }>()
const query = defineModel<string>({ required: true })
const emit = defineEmits<{ add: [] }>()
</script>

<template>
  <div class="console-controls managed-list-toolbar">
    <input v-model="query" type="search" :aria-label="label" :placeholder="placeholder" />
    <button class="primary-button" type="button" :disabled="busy || disabled" @click="emit('add')">{{ action }}</button>
  </div>
</template>

<style scoped>
.managed-list-toolbar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 8px;
}
.managed-list-toolbar input { flex: 1 1 220px; max-width: 420px; }
</style>
