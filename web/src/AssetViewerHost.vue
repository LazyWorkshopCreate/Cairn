<script setup lang="ts">
import { onMounted, onUnmounted, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { raw, fileUrl } from './api'
import { revisionContentUrl } from './revisions'
import { isDesktopShell } from './platform'

const route = useRoute()
const router = useRouter()
const shell = isDesktopShell()
const viewerPath = shell ? '/_viewer/pdf/index.html' : '/_viewer/pdf/'
const frame = ref<HTMLIFrameElement>()
const ready = ref(false)
const error = ref('')
const status = ref('正在读取文档…')
const request = new AbortController()
let bytes: ArrayBuffer | undefined
let channel: MessageChannel | undefined
let timeout: number | undefined

onMounted(async () => {
  const workspace = typeof route.query.workspaceId === 'string' ? route.query.workspaceId : ''
  const fileId = typeof route.query.fileId === 'string' ? route.query.fileId : ''
  const path = typeof route.query.path === 'string' ? route.query.path : ''
  const revision = typeof route.query.revisionId === 'string' ? route.query.revisionId : ''
  if (!workspace || (!fileId && !path)) { error.value = '缺少文档参数。'; return }
  const url = revision ? revisionContentUrl(workspace, revision)
    : fileId ? `/v1/workspaces/${encodeURIComponent(workspace)}/files/nodes/${encodeURIComponent(fileId)}/content`
      : fileUrl(encodeURIComponent(workspace), path)
  try {
    const response = await raw(url, { signal: request.signal })
    if (!response.ok || response.headers.get('Content-Type')?.split(';')[0] !== 'application/pdf')
      throw new Error('无法读取 PDF 文档。')
    bytes = await response.arrayBuffer()
    request.signal.throwIfAborted()
    ready.value = true
    status.value = '正在启动 PDF 查看器…'
  } catch (cause) {
    if (!request.signal.aborted) error.value = cause instanceof Error ? cause.message : '查看器初始化失败。'
  }
})

function onFrameLoad() {
  if (!frame.value?.contentWindow || !bytes || channel) return
  const transfer = new MessageChannel()
  channel = transfer
  timeout = window.setTimeout(() => { error.value = '无法连接 PDF 查看器。'; transfer.port1.close() }, 15_000)
  transfer.port1.onmessage = ({ data }) => {
    if (data?.type === 'kb:ready' && bytes) {
      window.clearTimeout(timeout)
      const payload = bytes
      bytes = undefined
      transfer.port1.postMessage({ type: 'kb:document', data: payload }, [payload])
      status.value = '正在渲染…'
    } else if (data?.type === 'kb:rendered') status.value = `第 ${data.page} / ${data.pages} 页`
    else if (data?.type === 'kb:error') error.value = 'PDF 查看器无法读取此文件。'
  }
  frame.value.contentWindow.postMessage({ type: 'kb:init', version: 1, source: 'cairn-shell' },
    location.protocol === 'tauri:' ? '*' : location.origin, [transfer.port2])
}

onUnmounted(() => {
  request.abort()
  window.clearTimeout(timeout)
  channel?.port1.close()
  bytes = undefined
})
</script>

<template>
  <main class="viewer-host">
    <header>
      <button v-if="shell" type="button" class="secondary-button" @click="router.back()">返回</button>
      <h1>PDF 查看器</h1><span role="status">{{ status }}</span>
    </header>
    <p v-if="error" class="form-error" role="alert">{{ error }}</p>
    <iframe v-if="ready" ref="frame" :src="viewerPath" title="PDF 查看器"
      sandbox="allow-scripts allow-same-origin" referrerpolicy="no-referrer" @load="onFrameLoad" />
  </main>
</template>

<style scoped>
.viewer-host { display: flex; flex-direction: column; height: 100dvh; padding-bottom: env(safe-area-inset-bottom, 0px); }
header { display: flex; align-items: center; justify-content: space-between; padding: .6rem 1rem; gap: .5rem; }
h1 { font-size: 1.05rem; margin: 0; }
iframe { flex: 1; width: 100%; min-height: 0; border: 0; }
</style>
