<script setup lang="ts">
defineProps<{
  quote: string
  disabled?: boolean
}>()

const emit = defineEmits<{
  annotate: []
  dismiss: []
}>()
</script>

<template>
  <div class="mobile-selection-bar" role="region" aria-label="选中文字批注操作">
    <p class="mobile-selection-quote">“{{ quote }}”</p>
    <div class="mobile-selection-actions">
      <button
        type="button"
        class="primary-button mobile-selection-annotate"
        :disabled="disabled"
        @click="emit('annotate')"
      >
        对选中添加批注
      </button>
      <button
        type="button"
        class="secondary-button mobile-selection-dismiss"
        aria-label="取消选中批注"
        @click="emit('dismiss')"
      >
        取消
      </button>
    </div>
  </div>
</template>

<style scoped>
.mobile-selection-bar {
  position: fixed;
  left: max(12px, var(--safe-left));
  right: max(12px, var(--safe-right));
  bottom: calc(58px + var(--safe-bottom) + 12px);
  z-index: 44;
  display: grid;
  gap: 8px;
  padding: 10px 12px;
  border: 1px solid #c7dfd6;
  border-radius: 12px;
  background: rgba(255, 255, 255, 0.98);
  backdrop-filter: blur(8px);
  box-shadow: 0 12px 28px rgba(18, 30, 27, 0.18);
}
.mobile-selection-quote {
  margin: 0;
  color: var(--ink-2, #353b44);
  font-size: 13px;
  line-height: 1.4;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.mobile-selection-actions {
  display: flex;
  align-items: center;
  gap: 8px;
}
.mobile-selection-annotate {
  flex: 1;
  min-height: var(--ctrl-h, var(--tap-min, 44px));
  font-size: 14px;
}
.mobile-selection-dismiss {
  flex: none;
  min-width: 64px;
  min-height: var(--ctrl-h, var(--tap-min, 44px));
  padding: 0 12px;
  font-size: 14px;
}
</style>
