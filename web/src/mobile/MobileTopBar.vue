<script setup lang="ts">
defineProps<{ title: string; subtitle?: string; backLabel?: string; backText?: string; showBack?: boolean }>()
const emit = defineEmits<{ back: [] }>()
</script>

<template>
  <header class="mobile-top-bar">
    <button
      v-if="showBack"
      type="button"
      class="mobile-top-back"
      :aria-label="backLabel ?? '返回'"
      @click="emit('back')"
    >
      <svg viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M15 5l-7 7 7 7"/></svg>
      <span v-if="backText !== ''">{{ backText ?? backLabel ?? '返回' }}</span>
    </button>
    <div class="mobile-top-copy">
      <slot name="title"><span v-if="title" class="mobile-top-title">{{ title }}</span></slot>
      <span v-if="subtitle" class="mobile-top-subtitle">{{ subtitle }}</span>
    </div>
    <div class="mobile-top-actions"><slot name="actions" /></div>
  </header>
</template>

<style scoped>
.mobile-top-bar {
  flex: none;
  display: flex;
  align-items: center;
  gap: 4px;
  min-height: calc(56px + var(--safe-top));
  padding: var(--safe-top) max(8px, var(--safe-right)) 0 max(8px, var(--safe-left));
  border-bottom: 1px solid var(--line);
  background: #fff;
  z-index: 30;
}
.mobile-top-back {
  display: inline-flex;
  align-items: center;
  gap: 2px;
  flex: none;
  min-height: var(--tap-min);
  padding: 6px 8px 6px 4px;
  border: 0;
  border-radius: var(--control-radius);
  background: transparent;
  color: var(--accent);
  font-size: 14px;
  font-weight: 650;
}
.mobile-top-back:hover { background: var(--accent-soft); }
.mobile-top-back:not(:has(span)) { width: var(--tap-min); padding: 0; justify-content: center; }
.mobile-top-back svg { width: 20px; height: 20px; stroke: currentColor; stroke-width: 2; stroke-linecap: round; stroke-linejoin: round; }
.mobile-top-copy { display: grid; gap: 1px; min-width: 0; flex: 1; padding: 2px 4px; }
.mobile-top-title { overflow: hidden; color: var(--ink, #1d2c29); font-size: 16px; font-weight: 700; line-height: 1.25; text-overflow: ellipsis; white-space: nowrap; }
.mobile-top-subtitle { overflow: hidden; color: var(--muted); font-size: 12px; line-height: 1.3; text-overflow: ellipsis; white-space: nowrap; }
.mobile-top-actions { display: flex; align-items: center; gap: 2px; flex: none; }
.mobile-top-actions :deep(.mobile-top-action) {
  display: grid;
  place-items: center;
  width: var(--tap-min);
  height: var(--tap-min);
  padding: 0;
  border: 0;
  border-radius: var(--control-radius);
  background: transparent;
  color: var(--ink-2, #353b44);
}
.mobile-top-actions :deep(.mobile-top-action:hover) { background: var(--accent-soft); }
.mobile-top-actions :deep(.mobile-top-action svg) { width: 22px; height: 22px; stroke: currentColor; stroke-width: 1.8; stroke-linecap: round; stroke-linejoin: round; }
.mobile-top-actions :deep(.mobile-top-text) {
  min-height: var(--tap-min);
  padding: 0 10px;
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
  background: #fff;
  color: var(--ink-2, #353b44);
  font-size: 13px;
  font-weight: 650;
  white-space: nowrap;
}
</style>
