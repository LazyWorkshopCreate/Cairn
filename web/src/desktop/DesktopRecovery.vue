<script setup lang="ts">
import CairnLogo from '../shared/CairnLogo.vue'
import type { DesktopAccessStatus, UnsyncedSummary } from './session'

defineProps<{ status: DesktopAccessStatus; summary: UnsyncedSummary | null; busy: boolean; message: string }>()
defineEmits<{ reconnect: []; export: []; reset: [] }>()
</script>

<template>
  <section v-if="status !== 'online' && status !== 'unpaired'" class="desktop-recovery"
    :class="{ 'is-locked': status !== 'network_offline' }"
    :role="status === 'network_offline' ? 'status' : 'alert'">
    <CairnLogo v-if="status !== 'network_offline'" class="recovery-logo" />
    <div class="recovery-copy">
      <p v-if="status === 'network_offline'"><strong>当前离线</strong> · 可阅读、搜索和编辑已缓存的文档。任务、报表及站点管理需要联网。</p>
      <p v-else-if="status === 'lease_expired'"><strong>离线租约已到期。</strong>缓存和待同步草稿已保留，请重新连接服务器。</p>
      <p v-else-if="status === 'instance_mismatch'"><strong>此地址的 Cairn 实例已变更。</strong>请核对服务器地址。本地草稿已保留。</p>
      <p v-else><strong>设备授权已撤销。</strong>同步已停止，未同步草稿已保留。</p>
      <p v-if="summary" class="recovery-counts">待同步 {{ summary.pendingOps }} 项，未解决冲突 {{ summary.conflicts }} 项，未保存编辑 {{ summary.editorBuffers ?? 0 }} 份</p>
      <p v-if="message" role="status">{{ message }}</p>
    </div>
    <div class="recovery-actions">
      <button v-if="status !== 'device_revoked'" class="secondary-button" :disabled="busy" @click="$emit('reconnect')">重新连接</button>
      <button v-if="summary?.hasUnsynced" class="secondary-button" :disabled="busy" @click="$emit('export')">导出草稿</button>
      <button v-if="status !== 'network_offline'" class="secondary-button" :disabled="busy" @click="$emit('reset')">断开授权</button>
    </div>
  </section>
</template>

<style scoped>
.desktop-recovery {
  display: flex; align-items: center; gap: 8px 16px; flex: none;
  padding: 9px 18px; color: var(--ink-2); background: #fff8e9; border-bottom: 1px solid #eedfc4;
}
.recovery-copy { flex: 1; min-width: 0; line-height: 1.6; overflow-wrap: anywhere; }
.desktop-recovery p { margin: 0; }
.desktop-recovery strong { color: #82510c; }
.recovery-counts { color: #685b47; font-size: 12px; }
.recovery-actions { display: flex; flex-wrap: wrap; gap: 8px; }
.desktop-recovery.is-locked {
  margin: 12vh auto 0; padding: 28px; width: min(480px, 92vw); align-items: stretch;
  gap: 18px; flex-direction: column; border: 1px solid var(--line); border-radius: 12px; background: var(--surface);
}
.is-locked strong { display: block; font-size: 18px; color: var(--ink); margin-bottom: 8px; }
.recovery-logo { flex: none; align-self: flex-start; }
.is-locked .recovery-counts { margin-top: 6px; color: var(--muted); }
@media (max-width: 680px) {
  .desktop-recovery { flex-direction: column; align-items: stretch; }
}
</style>
