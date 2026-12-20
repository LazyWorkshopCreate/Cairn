<script setup lang="ts">
type Area = 'knowledge' | 'tasks' | 'sites' | 'settings'
defineProps<{ active: Area; hidden?: boolean }>()
const emit = defineEmits<{ navigate: [area: Area] }>()
const areas: Record<Area, string> = { knowledge: '知识库', tasks: '任务', sites: '站点', settings: '设置' }
</script>

<template>
  <nav v-if="!hidden" class="mobile-tab-bar" aria-label="工作台">
    <button v-for="(label, area) in areas" :key="area" type="button" class="mobile-tab-item"
      :class="{ active: active === area }" :aria-current="active === area ? 'page' : undefined"
      @click="emit('navigate', area)">{{ label }}</button>
  </nav>
</template>

<style scoped>
.mobile-tab-bar { flex: none; display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); align-items: stretch;
  padding: 0 var(--safe-right) var(--safe-bottom) var(--safe-left); border-top: 1px solid var(--line); background: var(--panel, white); }
.mobile-tab-item { min-height: 54px; border: 0; border-radius: 0; background: none; color: var(--muted); font-weight: 650; }
.mobile-tab-item.active { color: var(--accent); box-shadow: inset 0 2px var(--accent); }
</style>
