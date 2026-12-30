<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { RouterLink, useRoute, useRouter } from 'vue-router'
import { advanceWebAuthBoundary, api, onSessionExpired, refreshWebSession, type BrowserAuthConfig, type BrowserAuthProvider, type Me, type Workspace } from './api'
import { defineLazyView } from './asyncView'
import {
  externalAuthErrorText,
  externalAuthIcon,
  externalProviderButtonLabel,
  filterValidProviders,
  validatedProviderLoginUrl,
} from './ExternalAuthIcons'
import { isDesktopShell } from './platform'
import { startLayoutTracking, stopLayoutTracking } from './mobile/layout'
import CairnLogo from './shared/CairnLogo.vue'
import UiIcon from './shared/UiIcon.vue'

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
const LandingView = defineLazyView(() => import('./landing/LandingView.vue'))
const WorkspaceStudioView = defineLazyView(() => import('./demo-studio/WorkspaceStudioView.vue'))
const route = useRoute()
const router = useRouter()
const me = ref<Me>()
const loading = ref(true)
const error = ref('')
const configError = ref('')
const link = ref('')
const canBootstrap = ref(false)
const configPaired = ref(false)
const canonicalOrigin = ref('')
const oidcEnabled = ref(false)
const externalAuthEnabled = ref(false)
const autoBootstrapAllowed = ref(false)
const oidcLoginPath = ref<string | null>(null)
const authProviders = ref<BrowserAuthProvider[]>([])
const demoStudioEnvEnabled = import.meta.env.VITE_DEMO_STUDIO_ENABLED === 'true'
const serverDemoStudioEnabled = ref(false)
const demoStudioEnabled = computed(() => demoStudioEnvEnabled || serverDemoStudioEnabled.value)
const signedOutKey = 'cairn.browser.signedOut'

function appendReturnTo(baseUrl: string) {
  const destination = new URL(route.fullPath, location.origin)
  if (destination.origin !== location.origin) return baseUrl
  destination.searchParams.delete('oidc_error')
  destination.searchParams.delete('oidcError')
  const returnTo = destination.pathname + destination.search + destination.hash
  if (returnTo === '/' || returnTo === '/login' || returnTo === '/welcome'
    || returnTo === '/demo/studio' || returnTo.startsWith('/demo/studio/')
    || returnTo.startsWith('//') || returnTo.includes('\\')) return baseUrl
  return baseUrl + '?' + new URLSearchParams({ returnTo })
}

const providerLinks = computed(() =>
  authProviders.value.map(provider => ({
    ...provider,
    href: appendReturnTo(provider.loginUrl),
    label: externalProviderButtonLabel(provider),
    icon: externalAuthIcon(provider.kind),
  })),
)

const oidcLoginUrl = computed(() => {
  if (!oidcEnabled.value || !oidcLoginPath.value) return null
  return appendReturnTo(oidcLoginPath.value)
})

const hasAnyExternalAuth = computed(() => externalAuthEnabled.value || oidcEnabled.value || providerLinks.value.length > 0)

function resolveProviders(config: BrowserAuthConfig): BrowserAuthProvider[] {
  const origin = config.canonicalOrigin || ''
  if (Array.isArray(config.providers)) {
    return filterValidProviders(config.providers, origin)
  }
  const legacyUrl = config.oidcEnabled ? validatedProviderLoginUrl(config.oidcLoginUrl, origin) : null
  return legacyUrl ? [{ slug: 'legacy-env', kind: 'oidc', displayName: 'OIDC', loginUrl: legacyUrl }] : []
}

function oidcErrorText(value: unknown) {
  return externalAuthErrorText(value)
}

const shell = isDesktopShell()
const hasOidcError = computed(() => Boolean(oidcErrorText(route.query.oidc_error ?? route.query.oidcError)))
const isWelcomeRoute = computed(() => !shell && route.name === 'welcome')
const isDemoStudioRoute = computed(() => !shell && route.name === 'demoStudio')
const showLanding = computed(() => !shell && !hasOidcError.value && (
  isWelcomeRoute.value
  || (route.name === 'home' && !loading.value && !me.value && !configError.value)
))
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
  configPaired.value = false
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
  configError.value = ''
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
      serverDemoStudioEnabled.value = Boolean(config.demoStudioEnabled)
      if (route.name === 'demoStudio') return
      configPaired.value = config.paired
      canBootstrap.value = config.loopbackBootstrap
      oidcEnabled.value = config.oidcEnabled
      externalAuthEnabled.value = Boolean(config.externalAuthEnabled)
      const autoAllowed = typeof config.autoLoopbackBootstrap === 'boolean'
        ? config.autoLoopbackBootstrap
        : (!config.externalAuthEnabled && !config.oidcEnabled && config.loopbackBootstrap)
      autoBootstrapAllowed.value = autoAllowed
      canonicalOrigin.value = config.canonicalOrigin || ''
      authProviders.value = resolveProviders(config)
      oidcLoginPath.value = config.oidcEnabled ? validatedProviderLoginUrl(config.oidcLoginUrl, canonicalOrigin.value) : null
      if (route.name === 'welcome' && !explicit && !hasOidcError.value) return
      if (!config.paired) {
        if (!explicit && (config.externalAuthEnabled || config.oidcEnabled || hasOidcError.value))
          error.value = oidcErrorText(route.query.oidc_error ?? route.query.oidcError)
        if (!explicit && sessionStorage.getItem(signedOutKey)) return
        const restored = config.refreshAvailable && await refreshWebSession() === 'refreshed'
        if (!restored) {
          if (!explicit && !autoAllowed) return
          if (explicit && !config.loopbackBootstrap) return
          await api('/v1/auth/bootstrap')
          configPaired.value = true
        }
      }
    }
    const result = await api<{ defaultWorkspaceId: string; workspaces: Workspace[] }>('/v1/workspaces')
    const owner = result.workspaces.find(workspace => workspace.id === result.defaultWorkspaceId)
    if (!owner) throw new Error('无法找到默认知识库。')
    sessionStorage.removeItem(signedOutKey)
    me.value = { id: owner.ownerUserId, displayName: 'LocalOwner', defaultWorkspaceId: result.defaultWorkspaceId }
    if (shell) {
      if (['home', 'welcome', 'login'].includes(String(route.name))) await router.replace('/knowledge')
    } else if (route.name === 'home' || route.name === 'login' || (route.name === 'welcome' && explicit)) {
      await router.replace('/knowledge')
    }
  } catch (cause) {
    const message = cause instanceof Error ? cause.message : '无法连接 Cairn 服务端。'
    if (shell) error.value = message
    else configError.value = message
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

async function enterWorkbench() {
  await router.push('/knowledge')
  if (!me.value && !loading.value) void start()
}

async function openLogin() {
  await router.push('/login')
}

async function bootstrapFromLanding() {
  await start(true)
}

watch(() => route.name, name => {
  if (shell) {
    if (me.value && ['home', 'welcome', 'login'].includes(String(name))) void router.replace('/knowledge')
    return
  }
  if (me.value && (name === 'home' || name === 'login')) {
    void router.replace('/knowledge')
    return
  }
  if (!me.value && !loading.value && name !== 'welcome' && name !== 'demoStudio' && name !== 'login' && name !== 'home') {
    if (!sessionStorage.getItem(signedOutKey) && (configPaired.value || autoBootstrapAllowed.value)) {
      void start()
    }
  }
})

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
  <WorkspaceStudioView v-if="isDemoStudioRoute && demoStudioEnabled" />
  <main v-else-if="isDemoStudioRoute" class="pairing-guide">
    <section>
      <CairnLogo />
      <p v-if="loading" role="status">正在检查演示工作台开关…</p>
      <template v-else>
        <h1>交互式演示工作台未启用</h1>
        <p v-if="configError" class="form-error" role="alert">{{ configError }}</p>
        <p>该演示工作台默认关闭。如需开启，请在服务端设置环境变量 <code>CAIRN_DEMO_STUDIO_ENABLED=true</code> 后重启服务。</p>
        <p class="pairing-welcome-link">
          <RouterLink to="/welcome">返回产品介绍 <UiIcon name="right" :size="15" /></RouterLink>
        </p>
      </template>
    </section>
  </main>
  <LandingView
    v-else-if="showLanding"
    :signed-in="Boolean(me) || configPaired"
    :oidc-enabled="oidcEnabled"
    :oidc-login-url="oidcLoginUrl"
    :providers="providerLinks.map(p => ({ slug: p.slug, kind: p.kind, displayName: p.displayName, loginUrl: p.loginUrl }))"
    :can-bootstrap="canBootstrap"
    :canonical-origin="canonicalOrigin"
    :demo-studio-enabled="demoStudioEnabled"
    @enter-workbench="enterWorkbench"
    @open-login="openLogin"
    @open-demo-studio="router.push('/demo/studio')"
    @bootstrap="bootstrapFromLanding"
  />
  <div v-else-if="me && (!shell || canOpenDesktop)" class="app-view">
    <AssetViewerHost v-if="route.name === 'viewer'" :key="route.fullPath" />
    <TaskAttachmentView v-else-if="route.name === 'taskAttachment'"
      :project-id="String(route.params.projectId)" :attachment-id="String(route.params.attachmentId)" />
    <WorkbenchView v-else :me="me" :desktop-instance="desktopInstance" :desktop-access="access"
      @logout="signedOut" @desktop-access="applyAccess" @editor-buffer-changed="refreshRecoverySummary" />
  </div>
  <main v-else-if="!shell" class="pairing-guide">
    <section>
      <CairnLogo />
      <p v-if="loading" role="status">正在检查浏览器会话…</p>
      <template v-else>
        <h1>配对此浏览器</h1>
        <div v-if="configError" class="pairing-config-error" role="alert">
          <p class="form-error">{{ configError }}</p>
          <button type="button" class="secondary-button" @click="start()">重试</button>
        </div>
        <div v-if="providerLinks.length" class="provider-login-list">
          <a v-for="item in providerLinks" :key="item.slug" :href="item.href"
            class="primary-button oidc-login" :data-provider="item.slug"><svg width="18" height="18"
              :viewBox="item.icon.viewBox" fill="currentColor" aria-hidden="true" focusable="false"><path
              v-for="(d, idx) in item.icon.paths" :key="idx" :d="d" /></svg><span>{{ item.label }}</span></a>
        </div>
        <p>在已连接的浏览器中打开「设置 → 连接与配对」，选择「浏览器」，生成一次性配对链接。</p>
        <p>用此浏览器打开链接，或粘贴到下方，确认后即可连接。</p>
        <form @submit.prevent="openPairingLink">
          <label for="pairing-link">粘贴浏览器配对链接</label>
          <input id="pairing-link" v-model="link" autocomplete="off" autocapitalize="off" spellcheck="false"
            :aria-describedby="error ? 'pairing-error' : undefined" required />
          <p v-if="error" id="pairing-error" class="form-error" role="alert">{{ error }}</p>
          <button :class="providerLinks.length ? 'text-button' : 'primary-button'">继续配对 <UiIcon name="right" :size="16" /></button>
        </form>
        <button v-if="canBootstrap" class="secondary-button" @click="start(true)">
          {{ hasAnyExternalAuth ? '使用本机恢复登录' : '进入本机工作台' }}
        </button>
        <details>
          <summary>没有链接或链接已失效？</summary>
          每个链接只能使用一次。请在已连接的浏览器中重新生成，或在服务端运行 <code>cairn-server pair web</code>。
        </details>
        <p class="pairing-welcome-link">
          <RouterLink to="/welcome">了解 Cairn 产品介绍 <UiIcon name="right" :size="15" /></RouterLink>
        </p>
      </template>
    </section>
  </main>
</template>

<style scoped>
.app-view { display: contents; }
.pairing-guide {
  min-height: var(--app-height, 100dvh);
  padding: max(var(--safe-top), clamp(36px, 12vh, 112px)) max(24px, var(--safe-right))
    max(32px, var(--safe-bottom)) max(24px, var(--safe-left));
  background: var(--surface);
  color: var(--ink-2);
  font-size: 16px;
  line-height: 1.8;
  overflow-wrap: anywhere;
}
.pairing-guide section { max-width: 432px; margin: auto; }
.pairing-guide h1 { margin: 32px 0 20px; color: var(--ink); font-size: 26px; letter-spacing: -.02em; line-height: 1.3; }
.pairing-guide p { margin: 12px 0 0; }
.pairing-guide form { display: grid; grid-template-columns: minmax(0, 1fr); gap: 8px; margin-top: 24px; }
.pairing-guide label, .pairing-guide details, .pairing-guide .form-error { margin: 0; font-size: 14px; }
.pairing-guide input { width: 100%; min-height: 44px; border-color: #758781; font-size: 16px; }
.pairing-guide button, .oidc-login {
  display: flex; align-items: center; justify-content: center; gap: 6px;
  min-height: var(--tap-primary); width: 100%; font-size: 16px; text-decoration: none;
}
.pairing-guide button { margin-top: 8px; }
.pairing-guide details { margin-top: 24px; }
.pairing-guide summary { cursor: pointer; color: var(--accent); min-height: var(--tap-min); }
.pairing-guide summary:hover { color: var(--accent-hover); }
.pairing-welcome-link { margin: 20px 0 0; font-size: 14px; }
.pairing-welcome-link a { display: inline-flex; align-items: center; gap: 4px; color: var(--accent); font-weight: 600; text-decoration: none; }
.pairing-welcome-link a:hover { color: var(--accent-hover); text-decoration: underline; text-underline-offset: 4px; }
.pairing-config-error { display: grid; gap: 8px; margin-top: 16px; }
.pairing-config-error .form-error { margin: 0; }
.provider-login-list { display: grid; gap: 10px; margin-top: 16px; }
.provider-login-list .oidc-login svg { flex: none; }
.pairing-guide :focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
</style>
