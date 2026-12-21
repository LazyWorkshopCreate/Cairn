<script setup lang="ts">
import UiIcon from '../shared/UiIcon.vue'

defineProps<{ category: string; color?: string }>()
</script>

<template>
  <span class="phase-mark" :class="['phase-' + category, 'tone-' + color]" aria-hidden="true">
    <UiIcon v-if="category === 'done'" name="check" :size="13" />
    <UiIcon v-else-if="category === 'canceled'" name="close" :size="12" />
  </span>
</template>

<style scoped>
.phase-mark {
  --phase: var(--accent);
  display: inline-grid;
  place-items: center;
  width: 15px;
  height: 15px;
  flex: none;
  border-radius: 50%;
  border: 1.5px solid var(--phase);
  color: var(--phase);
}
.phase-todo, .phase-canceled, .tone-gray { --phase: #647670; }
.tone-blue { --phase: var(--accent); }
.tone-green { --phase: #15803d; }
.tone-amber { --phase: #93590b; }
.tone-purple { --phase: #7e22ce; }
.tone-red { --phase: var(--danger); }
.phase-in_progress::before {
  content: '';
  width: 9px;
  height: 9px;
  background: var(--phase);
  clip-path: inset(0 0 0 50%);
  border-radius: 50%;
}
.phase-done { background: var(--phase); color: var(--surface); }
.phase-mark svg { stroke-width: 2.4; }
</style>
