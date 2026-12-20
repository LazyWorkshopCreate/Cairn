<script setup lang="ts">
import type { DesktopAccessStatus, UnsyncedSummary } from './session'

defineProps<{ status: DesktopAccessStatus; summary: UnsyncedSummary | null; busy: boolean; message: string }>()
defineEmits<{ reconnect: []; export: []; reset: [] }>()
</script>

<template>
  <section v-if="status !== 'online' && status !== 'unpaired'" class="desktop-recovery"
    :role="status === 'network_offline' ? 'status' : 'alert'">
    <p v-if="status === 'network_offline'">当前离线。已缓存的知识库仍可阅读、搜索和编辑。任务、报表及站点管理需要联网。</p>
    <p v-else-if="status === 'lease_expired'">离线租约已到期。缓存和待同步草稿已保留，请重新连接服务器。</p>
    <p v-else-if="status === 'instance_mismatch'">此地址的 Cairn 实例已变更。请核对服务器地址。本地草稿已保留。</p>
    <p v-else>设备授权已撤销。同步已停止，未同步草稿已保留。</p>
    <p v-if="summary">待同步 {{ summary.pendingOps }} 项，未解决冲突 {{ summary.conflicts }} 项，未保存编辑 {{ summary.editorBuffers ?? 0 }} 份</p>
    <button v-if="status !== 'device_revoked'" class="secondary-button" :disabled="busy" @click="$emit('reconnect')">重新连接</button>
    <button v-if="summary?.hasUnsynced" class="secondary-button" :disabled="busy" @click="$emit('export')">导出草稿</button>
    <button v-if="status === 'device_revoked' || status === 'instance_mismatch'" class="secondary-button"
      :disabled="busy" @click="$emit('reset')">断开授权</button>
    <p v-if="message" role="status">{{ message }}</p>
  </section>
</template>

<style scoped>
.desktop-recovery { padding: .75rem 1rem; color: var(--text-primary); border-bottom: 1px solid currentColor; }
.desktop-recovery p { margin: 0 0 .4rem; }
.desktop-recovery button { margin-right: .5rem; }
</style>
