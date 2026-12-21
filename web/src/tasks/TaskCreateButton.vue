<script setup lang="ts">
import { inject } from 'vue'
import { layoutState } from '../mobile/layout'
import UiIcon from '../shared/UiIcon.vue'
import { projectActionTarget } from './projectUi'

defineProps<{ label: string }>()
defineEmits<{ click: [] }>()
const target = inject(projectActionTarget, undefined)
</script>

<template>
  <Teleport :to="target ?? 'body'" :disabled="!target">
    <button type="button" class="primary-button create-btn"
      :class="{ 'compact-add': target && layoutState.level === 'compact' }"
      :title="label" :aria-label="label" @click="$emit('click')">
      <UiIcon name="add" :size="layoutState.level === 'compact' ? 22 : 16" />
      <span :class="{ 'sr-only': target && layoutState.level === 'compact' }">{{ label }}</span>
    </button>
  </Teleport>
</template>

<style scoped>
.create-btn {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
  min-height: 34px;
  padding: 0 12px;
  font-size: 13px;
  white-space: nowrap;
}
.create-btn.compact-add {
  width: var(--tap-primary);
  min-height: var(--tap-primary);
  padding: 0;
  color: var(--accent);
  background: transparent;
  border: 0;
}
.create-btn.compact-add:hover { background: var(--accent-soft); }
</style>
