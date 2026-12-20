<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue'
import { useRoute } from 'vue-router'
import { advanceWebAuthBoundary, api, onSessionExpired, refreshWebSession, type BrowserAuthConfig, type Me, type Workspace } from './api'
import { defineLazyView } from './asyncView'
import { isDesktopShell } from './platform'
import { startLayoutTracking, stopLayoutTracking } from './mobile/layout'

import { getCurrentWindow } from '@tauri-apps/api/window'
import { flushEditorBuffers } from './desktop/editorRecovery'
import { listen, type UnlistenFn } from '@tauri-apps/api/event'
import DesktopPairing from './desktop/DesktopPairing.vue'
import DesktopRecovery from './desktop/DesktopRecovery.vue'
import UnsyncedGuardDialog from './desktop/UnsyncedGuardDialog.vue'
import { useUnsyncedGuard } from './desktop/unsyncedGuard'
import { desktopIpcAvailable, updateDesktopConnectivity } from './desktop/bridge'
import { desktopAccessStatus, exportAllUnsyncedDrafts, pendingPairing, reconnectDesktop, sessionLogout,
  sessionStatus, unsyncedSummary, type DesktopAccessStatus, type PairingPreview, type UnsyncedSummary } from './desktop/session'
import { errorText } from './desktop/errors'

const WorkbenchView = defineLazyView(() => import('./WorkbenchView.vue'))
const AssetViewerHost = defineLazyView(() => import('./AssetViewerHost.vue'))
const TaskAttachmentView = defineLazyView(() => import('./tasks/TaskAttachmentView.vue'))
const route = useRoute()
const me = ref<Me>()
const loading = ref(true)
const error = ref('')
const link = ref('')
const canBootstrap = ref(false)
const oidcEnabled = ref(false)
const oidcLoginPath = ref<string | null>(null)
const oidcPath = '/v1/auth/oidc/login'
const signedOutKey = 'cairn.browser.signedOut'

const oidcLoginUrl = computed(() => {
  if (!oidcEnabled.value || !oidcLoginPath.value) return null
  const destination = new URL(route.fullPath, location.origin)
  if (destination.origin !== location.origin) return oidcLoginPath.value
  destination.searchParams.delete('oidc_error')
  destination.searchParams.delete('oidcError')
  const returnTo = destination.pathname + destination.search + destination.hash
  if (returnTo === '/' || returnTo.startsWith('//') || returnTo.includes('\\')) return oidcLoginPath.value
  return oidcLoginPath.value + '?' + new URLSearchParams({ returnTo })
})

function validatedOidcLoginPath(config: BrowserAuthConfig) {
  if (config.oidcLoginUrl === oidcPath) return oidcPath
  if (config.oidcLoginUrl !== config.canonicalOrigin + oidcPath) return null
  try {
    const origin = new URL(config.canonicalOrigin)
    if ((origin.protocol === 'http:' || origin.protocol === 'https:') && origin.origin === config.canonicalOrigin)
      return config.oidcLoginUrl
  } catch {
    return null
  }
  return null
}

function oidcErrorText(value: unknown) {
  switch (value) {
    case 'access_denied': return 'OIDC 登录被拒绝。此身份无法登录 Cairn。'
    case 'provider_error': return 'OIDC 登录已取消或被身份提供方拒绝。'
    case 'provider_unavailable': return '暂时无法连接 OIDC 身份提供方，请稍后重试。'
    case 'invalid_callback': return 'OIDC 登录未完成，请重新登录。'
    default: return ''
  }
}

const shell = isDesktopShell()
const access = ref<DesktopAccessStatus>('unpaired')
const pending = ref<PairingPreview | null>(null)
const connected = ref(false)
const desktopInstance = ref('')
const recoveryBusy = ref(false)
const recoveryMessage = ref('')
const summary = ref<UnsyncedSummary | null>(null)
const resetGuard = useUnsyncedGuard()
const canOpenDesktop = computed(() => ['online', 'network_offline'].includes(access.value))
const listeners: UnlistenFn[] = []
let disposed = false

async function refreshPendingPairing() {
  const before = pending.value
  const current = await pendingPairing()
  if (pending.value === before) pending.value = current
}

async function applyAccess(next: DesktopAccessStatus) {
  const previous = access.value
  access.value = next
  updateDesktopConnectivity(next)
  if (next !== 'online' && next !== 'unpaired') void refreshRecoverySummary()
  else summary.value = null
  if (previous !== next && canOpenDesktop.value && connected.value && !me.value && !loading.value) void start()
}

let recoverySummaryRequest = 0
async function refreshRecoverySummary() {
  const request = ++recoverySummaryRequest
  try {
    await flushEditorBuffers()
    const value = await unsyncedSummary()
    if (request === recoverySummaryRequest && access.value !== 'online' && access.value !== 'unpaired') {
      summary.value = value
    }
  } catch (cause) {
    if (request === recoverySummaryRequest) recoveryMessage.value = errorText(cause)
  }
}

async function reconnect() {
  recoveryBusy.value = true
  recoveryMessage.value = ''
  try { await applyAccess(await reconnectDesktop()) }
  catch (cause) { recoveryMessage.value = errorText(cause) }
  finally { recoveryBusy.value = false }
}

async function exportDrafts() {
  recoveryBusy.value = true
  try {
    await flushEditorBuffers()
    const count = await exportAllUnsyncedDrafts()
    if (!count) throw new Error('草稿导出不完整，没有导出任何文件。')
    recoveryMessage.value = '已导出 ' + count + ' 份草稿。'
  }
  catch (cause) { recoveryMessage.value = errorText(cause) }
  finally { recoveryBusy.value = false }
}

async function resetDesktop() {
  if (!window.confirm('确定断开当前设备授权并清除本机离线缓存？')) return
  recoveryBusy.value = true
  try {
    if (await resetGuard.start(sessionLogout)) {
      await signedOut()
      await start()
    }
  } catch (cause) { recoveryMessage.value = errorText(cause) }
  finally { recoveryBusy.value = false }
}

async function registerDesktopEvents() {
  const handlers = await Promise.all([
    listen<PairingPreview>('desktop:pairing', event => { pending.value = event.payload }),
    listen<DesktopAccessStatus>('desktop:access', event => { void applyAccess(event.payload) }),
  ])
  if (desktopIpcAvailable()) {
    let flushingClose = false
    handlers.push(await getCurrentWindow().onCloseRequested(async event => {
      if (flushingClose) {
        event.preventDefault()
        return
      }
      flushingClose = true
      try {
        await flushEditorBuffers()
      } catch (cause) {
        event.preventDefault()
        recoveryMessage.value = errorText(cause)
        error.value = recoveryMessage.value
      } finally {
        flushingClose = false
      }
    }))
  }
  if (disposed) handlers.forEach(unlisten => unlisten())
  else listeners.push(...handlers)
  await refreshPendingPairing()
}

async function signedOut() {
  me.value = undefined
  if (shell) {
    await applyAccess('unpaired')
    try { await refreshPendingPairing() }
    catch (cause) { error.value = errorText(cause) }
    finally { connected.value = false }
  } else {
    advanceWebAuthBoundary()
    sessionStorage.setItem(signedOutKey, 'true')
  }
}

async function start(explicit = false) {
  error.value = ''
  loading.value = true
  try {
    if (shell) {
      const [session, status] = await Promise.all([sessionStatus(), desktopAccessStatus()])
      desktopInstance.value = session.instanceId
      connected.value = session.signedIn || status !== 'unpaired'
      await applyAccess(status)
      if (!connected.value || !canOpenDesktop.value) return
    } else {
      const config = await api<BrowserAuthConfig>('/v1/auth/config')
      canBootstrap.value = config.loopbackBootstrap
      oidcEnabled.value = config.oidcEnabled
      oidcLoginPath.value = validatedOidcLoginPath(config)
      if (!config.paired) {
        if (!explicit && config.oidcEnabled)
          error.value = oidcErrorText(route.query.oidc_error ?? route.query.oidcError)
        if (!explicit && sessionStorage.getItem(signedOutKey)) return
        const restored = config.refreshAvailable && await refreshWebSession() === 'refreshed'
        if (!restored) {
          if (!config.loopbackBootstrap || config.oidcEnabled && !explicit) return
          await api('/v1/auth/bootstrap')
        }
      }
    }
    const result = await api<{ defaultWorkspaceId: string; workspaces: Workspace[] }>('/v1/workspaces')
    const owner = result.workspaces.find(workspace => workspace.id === result.defaultWorkspaceId)
    if (!owner) throw new Error('无法找到默认知识库。')
    sessionStorage.removeItem(signedOutKey)
    me.value = { id: owner.ownerUserId, displayName: 'LocalOwner', defaultWorkspaceId: result.defaultWorkspaceId }
  } catch (cause) {
    error.value = cause instanceof Error ? cause.message : '无法连接 Cairn 服务端。'
  } finally { loading.value = false }
}

function openPairingLink() {
  try {
    const url = new URL(link.value.trim(), location.origin)
    if (url.origin !== location.origin || url.pathname !== '/pair-web' || url.search
      || url.username || url.password || !new URLSearchParams(url.hash.slice(1)).get('k')) throw new Error()
    link.value = ''
    location.assign('/pair-web' + url.hash)
  } catch {
    error.value = '请输入当前 Cairn 服务端的浏览器配对链接。'
  }
}

const stop = onSessionExpired(() => { if (me.value) void signedOut() })
onUnmounted(() => { disposed = true; listeners.forEach(unlisten => unlisten()); stop(); stopLayoutTracking() })
onMounted(() => {
  startLayoutTracking()
  if (shell) void registerDesktopEvents().catch(cause => { error.value = errorText(cause) })
  void start()
})
</script>

<template>
  <template v-if="shell">
    <DesktopRecovery :status="access" :summary="summary" :busy="recoveryBusy" :message="recoveryMessage"
      @reconnect="reconnect" @export="exportDrafts" @reset="resetDesktop" />
    <DesktopPairing v-if="pending || (!loading && !connected)" :pending="pending" :connected="connected"
      @pending="pending = $event" @paired="start()" />
    <p v-if="loading && !me" role="status">正在读取桌面会话…</p>
    <p v-if="error" class="form-error" role="alert">{{ error }}</p>
    <UnsyncedGuardDialog :open="resetGuard.open.value" title="断开设备授权" action-label="断开授权"
      :summary="resetGuard.summary.value" :busy="resetGuard.busy.value" :error="resetGuard.error.value"
      @cancel="resetGuard.cancel" @export-and-continue="resetGuard.exportAndContinue"
      @discard-and-continue="resetGuard.discardAndContinue" />
  </template>
  <div v-if="me" v-show="!shell || canOpenDesktop" class="app-view">
    <AssetViewerHost v-if="route.name === 'viewer'" :key="route.fullPath" />
    <TaskAttachmentView v-else-if="route.name === 'taskAttachment'"
      :project-id="String(route.params.projectId)" :attachment-id="String(route.params.attachmentId)" />
    <WorkbenchView v-else :me="me" :desktop-instance="desktopInstance" :desktop-access="access"
      @logout="signedOut" @desktop-access="applyAccess" @editor-buffer-changed="refreshRecoverySummary" />
  </div>
  <main v-else-if="!shell" class="pairing-guide">
    <h1>Cairn</h1>
    <p v-if="loading" role="status">正在检查浏览器会话…</p>
    <div v-else>
      <a v-if="oidcLoginUrl" :href="oidcLoginUrl" class="primary-button oidc-login">使用 OIDC 登录</a>
      <h2>配对此浏览器</h2>
      <p>在已配对浏览器的个人设置中生成一次性配对链接，或在服务端运行 <code>cairn-server pair web</code>。</p>
      <form @submit.prevent="openPairingLink">
        <label for="pairing-link">粘贴浏览器配对链接</label>
        <input id="pairing-link" v-model="link" autocomplete="off" autocapitalize="off" spellcheck="false" required />
        <button class="primary-button">继续配对</button>
      </form>
      <button v-if="canBootstrap" class="secondary-button" @click="start(true)">
        {{ oidcEnabled ? '使用本机恢复登录' : '进入本机工作台' }}
      </button>
      <p v-if="error" class="form-error" role="alert">{{ error }}</p>
    </div>
  </main>
</template>

<style scoped>
.app-view { display: contents; }
.pairing-guide { max-width: 32rem; margin: min(12vh, 6rem) auto; padding: 1.5rem; }
.pairing-guide h1 { font-size: 2.5rem; margin: 0 0 1rem; }
.oidc-login { display: inline-flex; text-decoration: none; }
.pairing-guide form { display: grid; gap: .6rem; margin: 1rem 0; }
.pairing-guide button { justify-self: start; }
</style>
