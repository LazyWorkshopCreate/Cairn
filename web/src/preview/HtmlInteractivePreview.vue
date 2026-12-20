<script setup lang="ts">
import { onMounted, onUnmounted, ref, watch } from 'vue'
import { ApiError } from '../api'
import { createBridgeNonce, isValidSrcdocBridgeMessage, issueHtmlPreviewTicket, type HtmlPreviewMeta } from './htmlPreview'

const props = defineProps<{ workspaceId: string; nodeId: string; revisionId?: string | null;
  meta: HtmlPreviewMeta; theme: 'light' | 'dark'; fullscreen?: boolean }>()
const emit = defineEmits<{ fallbackToAnnotated: [reason?: string]; error: [message: string] }>()
const frame = ref<HTMLIFrameElement>()
const url = ref('')
const height = ref(420)
let nonce = ''
let readinessTimer: number | undefined

function clearReadinessTimer() {
  window.clearTimeout(readinessTimer)
  readinessTimer = undefined
}

function failDelivery() {
  if (!url.value) return
  clearReadinessTimer()
  url.value = ''
  emit('fallbackToAnnotated', 'delivery_failed')
}

function resize(event: MessageEvent) {
  const message = isValidSrcdocBridgeMessage(event, frame.value?.contentWindow, nonce)
  if (!url.value || !message) return
  clearReadinessTimer()
  height.value = message.height
}

watch(() => [props.workspaceId, props.nodeId, props.revisionId, props.meta.revisionId, props.theme], async (_, _old, cleanup) => {
  let stale = false
  cleanup(() => {
    stale = true
    clearReadinessTimer()
  })
  url.value = ''
  nonce = createBridgeNonce()
  try {
    const ticket = await issueHtmlPreviewTicket(props.workspaceId, props.nodeId, {
      revisionId: props.revisionId ?? props.meta.revisionId, bridgeNonce: nonce, theme: props.theme,
    })
    if (stale) return
    const preview = new URL(ticket.viewerEntryUrl)
    if (preview.origin !== location.origin || !preview.pathname.startsWith('/v1/viewer/html-preview/')) throw new Error('预览地址无效。')
    url.value = preview.href
    // Error responses can fire iframe load too. Only the authenticated bridge confirms delivery.
    readinessTimer = window.setTimeout(failDelivery, 8000)
  } catch (cause) {
    if (stale) return
    if (cause instanceof ApiError && [403, 409, 422].includes(cause.status)) {
      emit('fallbackToAnnotated', typeof cause.details?.reason === 'string' ? cause.details.reason : 'ticket_rejected')
    } else {
      emit('error', cause instanceof Error ? cause.message : '无法加载交互预览。')
      emit('fallbackToAnnotated', 'delivery_failed')
    }
  }
}, { immediate: true })

onMounted(() => window.addEventListener('message', resize))
onUnmounted(() => window.removeEventListener('message', resize))
</script>

<template>
  <div class="html-interactive-preview" :class="{ fullscreen }">
    <iframe v-if="url" ref="frame" :src="url" title="HTML 交互预览" sandbox="allow-scripts"
      :style="{ height: fullscreen ? undefined : height + 'px' }" referrerpolicy="no-referrer" @error="failDelivery" />
    <p v-else role="status">正在准备交互预览…</p>
  </div>
</template>

<style scoped>
.html-interactive-preview, iframe { min-height: 100%; width: 100%; }
iframe { display: block; border: 0; background: white; }
.fullscreen iframe { height: 100%; }
</style>
