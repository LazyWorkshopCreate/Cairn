<script setup lang="ts">
import { ElMessage } from 'element-plus'
import { openExternal } from '../desktop/bridge'
import { sessionStatus } from '../desktop/session'
import { isDesktopShell } from '../platform'

const props = defineProps<{ path: string }>()

async function openInDesktopBrowser(event: MouseEvent) {
  if (!isDesktopShell()) return
  event.preventDefault()
  const path = props.path
  try {
    const { server } = await sessionStatus()
    await openExternal(new URL(path, server).href)
  } catch {
    ElMessage.error('无法打开浏览器，请检查管理地址后重试。')
  }
}
</script>

<template>
  <a
    :href="path"
    target="_blank"
    rel="noopener noreferrer"
    @click="openInDesktopBrowser"
    @auxclick.middle="openInDesktopBrowser"
  ><slot /></a>
</template>
