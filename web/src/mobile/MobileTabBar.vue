<script setup lang="ts">
import UiIcon from '../shared/UiIcon.vue'
import type { Area } from '../workbench/WorkbenchRail.vue'
defineProps<{ active: Area; hidden?: boolean }>()
const emit = defineEmits<{ navigate: [area: Area] }>()
const areas: Record<Area, string> = { knowledge: '知识库', tasks: '任务', sites: '站点', settings: '设置' }
</script>

<template>
  <nav v-if="!hidden" class="mobile-tab-bar" aria-label="工作台">
    <button v-for="(label, area) in areas" :key="area" type="button" class="mobile-tab-item"
      :class="{ active: active === area }" :aria-current="active === area ? 'page' : undefined"
      @click="emit('navigate', area)"><UiIcon :name="area" /><span>{{ label }}</span></button>
  </nav>
</template>

<style scoped>
.mobile-tab-bar { flex: none; display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); align-items: stretch;
  padding: 0 var(--safe-right) var(--safe-bottom) var(--safe-left); border-top: 1px solid var(--line); background: var(--surface); }
.mobile-tab-item { display: grid; gap: 4px; place-items: center; align-content: center; font-size: 12px; min-height: 58px; border: 0; border-radius: 0; background: none; color: var(--muted); font-weight: 550; }
.mobile-tab-item.active { color: var(--accent); font-weight: 700; }
.mobile-tab-item svg { width: 20px; height: 20px; }
.mobile-tab-bar .mobile-tab-item { min-height: 60px; }
@media (max-height: 519px) {
  .mobile-tab-bar .mobile-tab-item { min-height: 44px; grid-auto-flow: column; gap: 6px; }
}
</style>
