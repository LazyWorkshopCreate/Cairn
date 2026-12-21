<script setup lang="ts">
import { computed } from 'vue'
import UiIcon from '../shared/UiIcon.vue'
import { siteAccess, type Site } from './siteReleases'

const props = defineProps<{ site: Site }>()
const access = computed(() => siteAccess(props.site))
</script>

<template>
  <button type="button" class="visibility" :title="'访问范围 · ' + access.label" :aria-label="'访问范围 · ' + access.label">
    <UiIcon :name="access.icon" :size="14" /><span>{{ access.label }}</span>
  </button>
</template>

<style scoped>
.visibility {
  display: inline-flex;
  flex: none;
  align-items: center;
  justify-content: center;
  gap: 4px;
  padding: 0 8px;
  min-height: 28px;
  font-size: 12px;
  color: var(--accent);
  background: var(--accent-soft);
  border: none;
  border-radius: var(--control-radius);
}
.visibility:hover { color: var(--accent-hover); }
[data-layout="compact"] .visibility { min-width: var(--tap-min); min-height: var(--tap-min); }
@media (max-width: 360px) {
  .visibility span { display: none; }
  .visibility svg { width: 18px; height: 18px; }
}
</style>
