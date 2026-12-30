<script setup lang="ts">
import { inject, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import VaultGate from './VaultGate.vue'
import VaultBrowser from './VaultBrowser.vue'
import { useVaultSession, vaultKey } from './session'
import '../settings.css'
import './vault.css'

const props = defineProps<{ noteId?: string }>()
const emit = defineEmits<{ close: [] }>()
const session = inject(vaultKey, null) ?? useVaultSession()
const { phase, busy, error, notice, verify, generation } = session
const dialog = ref<HTMLDialogElement>()
const alert = ref<HTMLElement>()
const recovery = ref<HTMLElement>()
watch(phase, current => {
  if (current !== 'open' || props.noteId || !recovery.value) return
  const scroller = recovery.value.closest<HTMLElement>('.settings-content')
  if (scroller) scroller.scrollTop = 0
  recovery.value.focus({ preventScroll: true })
}, { flush: 'post' })
watch(error, () => alert.value?.scrollIntoView({ block: 'nearest' }), { flush: 'post' })
onMounted(() => {
  if (props.noteId) dialog.value?.showModal()
  if (!props.noteId || session.valid()) session.connect()
})
onBeforeUnmount(() => {
  if (props.noteId) dialog.value?.close()
  session.detach()
})
</script>

<template>
  <component :is="noteId ? 'dialog' : 'section'" ref="dialog"
    class="vault" :class="{ 'settings-page': noteId }" :aria-label="noteId ? '关联机密' : '机密库'"
    :aria-modal="noteId ? true : undefined" spellcheck="false" autocapitalize="off" @cancel.prevent="emit('close')">
    <header class="vault-line vault-top">
      <h2>{{ noteId ? '关联机密' : phase === 'open' ? '个人机密库' : '机密库' }}</h2>
      <button v-if="phase === 'open'" class="secondary-button" @click="session.lock">锁定此标签页</button>
      <button v-if="noteId" class="text-button" @click="emit('close')">关闭</button>
    </header>
    <aside v-if="session.isolated.value" ref="recovery" tabindex="-1" class="settings-notice" role="status">
      <strong>恢复隔离中 · 暂勿开放公开入口</strong>
      <p>先在可信主机重新配对，已有库按启用流程重设口令。恢复默认停用后台摘要，请核查旧凭据并在签发方轮换。</p>
      <p>对照快照时间，逐项检查并重新关闭之后撤回的知识分享、站点短链和直接公开站点。核对旧缓存和站点域名，从访客侧验证后由主机管理员确认开放。无法核实的入口保持隔离。</p>
    </aside>
    <p v-if="error" ref="alert" role="alert" class="form-error">{{ error }}</p>
    <p v-if="notice" role="status" class="vault-notice">{{ notice }}</p>
    <button v-if="noteId && phase === 'loading' && !busy" class="primary-button" @click="session.connect">解锁</button>
    <VaultGate v-else-if="phase !== 'open' || verify" :key="generation + phase" :session="session" :note="!!noteId" />
    <VaultBrowser v-if="phase === 'open'" v-show="!verify" :session="session" :note-id="noteId" />
  </component>
</template>
