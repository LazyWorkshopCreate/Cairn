<script setup lang="ts">
import { computed, nextTick, onMounted, ref, watch } from 'vue'
import { api } from './api'
import { confirmAction } from './dialog'
import { isDesktopShell, resolveServerUrl } from './platform'
import { desktopOffline, openExternal } from './desktop/bridge'
import { sessionStatus } from './desktop/session'
import { isCompactLayout } from './mobile/layout'
import DesktopVersionPanel from './desktop/DesktopVersionPanel.vue'
import UiIcon, { type UiIconName } from './shared/UiIcon.vue'
import { canToggleShare, shareStatus, useShareExpiry } from './shared/shareState'
import AgentRuleTemplatesManager from './AgentRuleTemplatesManager.vue'
import ExternalAuthSettingsPanel from './ExternalAuthSettingsPanel.vue'
import { authSourceBadgeLabel } from './ExternalAuthIcons'
import McpTokenPanel from './McpTokenPanel.vue'
import ShareEditDialog from './ShareEditDialog.vue'
import type { ShareLinkRecord } from './shared/shareTypes'
import { defineLazyView } from './asyncView'
import { trustedOrigin } from './vault/session'
import './settings.css'

const VaultPanel = defineLazyView(() => import('./vault/VaultPanel.vue'))
type Tab = 'connection' | 'auth' | 'devices' | 'web-sessions' | 'tokens' | 'shares' | 'templates' | 'vault'
type Target = 'desktop' | 'cli' | 'web'
interface Authorization {
  id: string; name: string; clientId: string; revoked: boolean; expiresAt?: string; scopes: string[]
  authSource?: string | null; providerSlug?: string | null; providerDisplayName?: string | null
}
interface Session {
  id: string; loginMethod: string; userAgent?: string; refreshExpiresAt: string; revokedAt?: string; current: boolean
  authSource?: string | null; providerSlug?: string | null; providerDisplayName?: string | null; externalIdentityId?: string | null
}
interface Share extends ShareLinkRecord {
  workspaceId: string
  fileNodeId: string
  workspaceName: string
  scope: 'workspace' | 'subtree' | 'page'
}
type ShareFilter = 'all' | 'active' | 'paused' | 'expired' | 'disabled'
interface Pairing { code: string; link?: string; expiresAt: string; setupUrl?: string }
const props = defineProps<{ railCollapsed?: boolean }>()
const desktop = isDesktopShell()
const offline = computed(() => desktop && desktopOffline())
const compact = computed(isCompactLayout)
const hasRail = ref(false)
const inRail = computed(() => hasRail.value && !compact.value && !props.railCollapsed)
const desktopServerOrigin = ref('')
const vaultOrigin = computed(() => {
  try {
    const url = new URL(desktopServerOrigin.value)
    return trustedOrigin(url) ? url.origin : ''
  } catch { return '' }
})
const initialQuery = (!desktop && typeof window !== 'undefined')
  ? new URLSearchParams(window.location.search)
  : null
const bindStatus = ref<string | null>(initialQuery?.get('bind') ?? null)
const bindError = ref<string | null>(initialQuery?.get('bind_error') ?? null)
const currentSessionIsLoopback = computed(() =>
  sessions.value.some(s => s.current && s.loginMethod === 'loopback'),
)
const currentSessionIdentityId = computed(() =>
  sessions.value.find(s => s.current)?.externalIdentityId ?? null,
)

function clearBindQueryParams() {
  bindStatus.value = null
  bindError.value = null
  if (typeof window === 'undefined') return
  const url = new URL(window.location.href)
  if (!url.searchParams.has('bind') && !url.searchParams.has('bind_error')) return
  url.searchParams.delete('bind')
  url.searchParams.delete('bind_error')
  window.history.replaceState(null, '', url.pathname + url.search + url.hash)
}

onMounted(async () => {
  hasRail.value = !!document.getElementById('module-navigation')
  if (!desktop) return
  try { desktopServerOrigin.value = (await sessionStatus()).server || '' }
  catch { /* ignore when offline */ }
})
const allTabs: Record<Tab, string> = { connection: '连接与配对', auth: '登录与认证', devices: '已配对设备', 'web-sessions': '浏览器会话',
  vault: '机密库', tokens: 'MCP 令牌', shares: '分享链接', templates: 'Agent 规则模板' }
const tabIcons: Record<Tab, UiIconName> = { connection: 'link', auth: 'lock', devices: 'monitor', 'web-sessions': 'globe',
  vault: 'lock', tokens: 'key', shares: 'share', templates: 'rules' }
const tabs: Tab[] = desktop ? ['shares', 'templates'] : Object.keys(allTabs) as Tab[]
const emit = defineEmits<{ logout: [] }>()
const requestedTab = initialQuery?.get('tab')
const tab = ref<Tab>(desktop ? 'shares' : requestedTab === 'auth' || requestedTab === 'vault' ? requestedTab : 'connection')
const tabList = ref<HTMLElement>()
const panel = ref<HTMLElement>()

function moveTabFocus(event: KeyboardEvent, current: Tab) {
  const previous = inRail.value ? 'ArrowUp' : 'ArrowLeft'
  const next = inRail.value ? 'ArrowDown' : 'ArrowRight'
  if (![previous, next, 'Home', 'End'].includes(event.key)) return
  event.preventDefault()
  const index = event.key === 'Home' ? 0 : event.key === 'End' ? tabs.length - 1
    : (tabs.indexOf(current) + (event.key === previous ? -1 : 1) + tabs.length) % tabs.length
  tabList.value?.querySelectorAll<HTMLButtonElement>('[role=tab]')[index]?.focus()
}

function revealTab() {
  const list = tabList.value
  const selected = list?.querySelector<HTMLElement>('[aria-selected=true]')
  // Only move the navigation scroller. scrollIntoView can also move the page.
  const scroller = inRail.value ? list?.parentElement : list
  if (!selected || !scroller) return
  const bounds = scroller.getBoundingClientRect()
  const button = selected.getBoundingClientRect()
  if (inRail.value) {
    if (button.top < bounds.top) scroller.scrollTop += button.top - bounds.top
    else if (button.bottom > bounds.bottom) scroller.scrollTop += button.bottom - bounds.bottom
    return
  }
  const inset = parseFloat(getComputedStyle(scroller).paddingLeft) || 0
  if (button.left < bounds.left) scroller.scrollLeft += Math.floor(button.left - bounds.left - inset)
  else if (button.right > bounds.right) scroller.scrollLeft += Math.ceil(button.right - bounds.right + inset)
}
watch([tabList, inRail], ([list, vertical], _, cleanup) => {
  const scroller = vertical ? list?.parentElement : list
  if (!scroller) return
  revealTab()
  const observer = new ResizeObserver(revealTab)
  observer.observe(scroller)
  cleanup(() => observer.disconnect())
}, { flush: 'post' })
watch(tab, revealTab, { flush: 'post' })
watch(tab, () => { if (panel.value) panel.value.scrollTop = 0 })

async function openPairing(kind: Target) {
  target.value = kind
  tab.value = 'connection'
  await nextTick()
  panel.value?.focus()
}
function resolvedShareUrl(url: string): string {
  return resolveServerUrl(url, desktop ? desktopServerOrigin.value : null)
}
async function openInBrowser(pathOrUrl: string) {
  let origin = desktopServerOrigin.value
  if (desktop && !origin) {
    try { origin = (await sessionStatus()).server || ''; desktopServerOrigin.value = origin } catch { /* ignore */ }
  }
  await openExternal(resolveServerUrl(pathOrUrl, origin))
}
const target = ref<Target>('desktop')
const deviceName = ref('')
const pairing = ref<Pairing>()
interface LanSettings {
  enabled: boolean
  effectiveLanListening: boolean
  effectiveLanHttpEnabled: boolean
  restartRequired: boolean
  hostManaged: boolean
}
const lan = ref<LanSettings>()
const canonicalOrigin = ref('')
const combinedPrompt = ref(false)
const copied = ref('')
const keylessPrompt = computed(() => {
  const origin = canonicalOrigin.value
  return origin ? '请阅读 ' + origin + '/agent-setup.md 安装 Cairn CLI 与 Skill。配对时运行 cairn auth pair --server '
    + origin + ' --code-stdin，请我在终端通过标准输入提供一次性密钥。请勿把密钥写入聊天、文件、命令参数或日志。' : ''
})
const scopeLabels = { workspace: '整库', subtree: '子树', page: '单页' }

function sessionName(item: Session) {
  if (item.loginMethod === 'oauth' || item.providerSlug === 'github') {
    return item.current ? '当前浏览器 · GitHub 登录' : 'GitHub 登录'
  }
  if (item.providerSlug === 'google') {
    return item.current ? '当前浏览器 · Google 登录' : 'Google 登录'
  }
  if (item.loginMethod === 'oidc') {
    const label = item.providerDisplayName && item.providerDisplayName !== 'OIDC'
      ? `OIDC · ${item.providerDisplayName}`
      : 'OIDC 登录'
    return item.current ? `当前浏览器 · ${label}` : label
  }
  if (item.current) return '当前浏览器'
  return item.loginMethod === 'loopback' ? '本机浏览器' : '已配对浏览器'
}

function deviceSourceLabel(item: Authorization) {
  return authSourceBadgeLabel(item.authSource ?? 'pairing_code', item.providerSlug, item.providerDisplayName)
}

async function copyText(value: string, message: string) {
  try { await navigator.clipboard.writeText(value); copied.value = message }
  catch { error.value = '无法复制，请手动选择文本。' }
}
const devices = ref<Authorization[]>([])
const sessions = ref<Session[]>([])
const shares = ref<Share[]>([])
const shareTime = useShareExpiry(() => tab.value === 'shares' ? shares.value : [])
const shareFilter = ref<ShareFilter>('all')
const shareSearch = ref('')
const editingShare = ref<Share | null>(null)
const shareFilterKeys: ShareFilter[] = ['all', 'active', 'paused', 'expired', 'disabled']
const shareFilterLabels: Record<ShareFilter, string> = {
  all: '全部', active: '生效中', paused: '已暂停', expired: '已过期', disabled: '已禁用',
}
function shareFilterState(link: Share): Exclude<ShareFilter, 'all'> {
  const status = shareStatus(link, shareTime.value)
  if (status === '已暂停') return 'paused'
  if (status === '已过期') return 'expired'
  if (status === '已禁用') return 'disabled'
  return 'active'
}
const shareCounts = computed<Record<ShareFilter, number>>(() => {
  const counts: Record<ShareFilter, number> = { all: shares.value.length, active: 0, paused: 0, expired: 0, disabled: 0 }
  for (const link of shares.value) counts[shareFilterState(link)] += 1
  return counts
})
const filteredShares = computed(() => {
  const keyword = shareSearch.value.trim().toLowerCase()
  return shares.value.filter(link => {
    if (shareFilter.value !== 'all' && shareFilterState(link) !== shareFilter.value) return false
    if (!keyword) return true
    return [link.workspaceName, link.nodeName ?? '', link.label ?? '', link.url]
      .some(value => value.toLowerCase().includes(keyword))
  })
})
const busy = ref(false)
const error = ref('')
const loading = ref(false)
const loadError = ref('')
const reload = ref(0)
const displayDate = (date?: string | null) => date ? new Date(date).toLocaleString() : '长期有效'

async function perform(action: () => Promise<void>) {
  if (busy.value) return
  busy.value = true; error.value = ''
  try { await action() }
  catch (cause) { error.value = cause instanceof Error ? cause.message : '操作失败。' }
  finally { busy.value = false }
}

watch([tab, reload, offline], async ([value], _old, cleanup) => {
  const controller = new AbortController()
  cleanup(() => controller.abort())
  const options = { signal: controller.signal }
  pairing.value = undefined
  copied.value = ''
  error.value = ''
  loadError.value = ''
  loading.value = false
  if (offline.value || value === 'vault' || value === 'templates' || value === 'tokens') return
  if (value === 'auth') {
    if (!desktop && !sessions.value.length) {
      try {
        const rows = await api<Session[]>('/v1/auth/web-sessions', options)
        if (!controller.signal.aborted) sessions.value = rows
      } catch { /* panel renders its own auth errors */ }
    }
    return
  }
  loading.value = true
  try {
    if (!desktop && value === 'connection') {
      const [config, state] = await Promise.all([
        api<{ canonicalOrigin: string }>('/v1/auth/config', options),
        api<LanSettings>('/v1/auth/lan-settings', options),
      ])
      if (controller.signal.aborted) return
      lan.value = state
      canonicalOrigin.value = config.canonicalOrigin
    }
    if (!desktop && value === 'devices') {
      const rows = await api<Authorization[]>('/v1/auth/devices', options)
      if (!controller.signal.aborted) devices.value = rows
    }
    if (!desktop && value === 'web-sessions') {
      const rows = await api<Session[]>('/v1/auth/web-sessions', options)
      if (!controller.signal.aborted) sessions.value = rows
    }
    if (value === 'shares') {
      const rows = await api<Share[]>('/v1/shares', options)
      if (!controller.signal.aborted) shares.value = rows
    }
  } catch (cause) {
    if (!controller.signal.aborted) loadError.value = cause instanceof Error ? cause.message : '载入失败。'
  } finally {
    if (!controller.signal.aborted) loading.value = false
  }
}, { immediate: true })
watch(target, () => { pairing.value = undefined; combinedPrompt.value = false; copied.value = '' })

async function toggleLan() {
  if (!lan.value || lan.value.hostManaged || busy.value) return
  const enabled = !lan.value.enabled
  await perform(async () => {
    if (enabled && !await confirmAction(
      '重启后，服务将监听局域网并允许可信私有网络通过明文 HTTP 访问。请确认当前网络可信。',
      '启用局域网访问', true, '启用并等待重启')) return
    lan.value = await api<LanSettings>('/v1/auth/lan-settings', {
      method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ enabled }),
    })
  })
}

async function issue(withPrompt = false) {
  if (busy.value) return
  const requested = target.value
  if (withPrompt) { pairing.value = undefined; combinedPrompt.value = false }
  if (withPrompt && !await confirmAction(
    '包含一次性密钥的指令可能留在 Agent 聊天记录中。请优先用上面的无密钥安装指引，只在可信会话中展示密钥。',
    '显示一次性 CLI 密钥', true, '生成并显示')) return
  if (target.value !== requested || tab.value !== 'connection') return
  await perform(async () => {
    copied.value = ''
    const value = await api<Pairing>('/v1/auth/pairing-codes', {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ targetKind: requested, deviceName: deviceName.value.trim() })
    })
    if (tab.value === 'connection' && target.value === requested) {
      pairing.value = value
      combinedPrompt.value = withPrompt
    }
  })
}

async function revoke(kind: 'devices' | 'web-sessions', id: string, current = false) {
  if (!await confirmAction('撤销后需重新配对才能连接。', '撤销授权', true)) return
  await perform(async () => {
    await api(`/v1/auth/${kind}/${id}`, { method: 'DELETE' })
    if (current) emit('logout')
    else if (kind === 'devices') devices.value = await api('/v1/auth/devices')
    else sessions.value = await api('/v1/auth/web-sessions')
  })
}

async function changeShare(link: Share, state: 'active' | 'paused' | 'disabled') {
  if (state !== 'disabled' && !canToggleShare(link)) return
  if (state === 'disabled' && !await confirmAction('禁用后无法恢复此链接。', '永久禁用分享链接', true)) return
  await perform(async () => {
    const updated = await api<Share>(`/v1/shares/${link.id}/state`, { method: 'PUT',
      headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ state }) })
    shares.value = shares.value.map(row => row.id === updated.id ? { ...updated, workspaceName: row.workspaceName, scope: row.scope } : row)
  })
}

async function copyShare(link: Share) {
  await copyText(resolvedShareUrl(link.url), '链接已复制。')
}

function editShare(link: Share) {
  editingShare.value = link
}

function onShareUpdated(updated: ShareLinkRecord) {
  shares.value = shares.value.map(row => {
    if (row.id !== updated.id) return row
    const merged = { ...row, ...updated } as Share
    if (!updated.workspaceName) merged.workspaceName = row.workspaceName
    if (!updated.scope) merged.scope = row.scope
    if (updated.nodeName === undefined) merged.nodeName = row.nodeName
    if (updated.label === undefined) merged.label = row.label
    return merged
  })
}
</script>

<template>
  <main class="content-pane personal-settings">
    <header v-if="!compact" class="settings-header">
      <h1>{{ allTabs[tab] }}</h1>
      <span>LocalOwner</span>
      <span class="settings-badge">{{ desktop ? '桌面端' : '网页端' }}</span>
    </header>
    <Teleport to="#module-navigation" :disabled="!inRail">
      <div class="settings-nav" :class="{ 'in-rail': inRail }">
        <h2 v-if="inRail">个人设置</h2>
        <div ref="tabList" role="tablist" aria-label="个人设置" :aria-orientation="inRail ? 'vertical' : 'horizontal'">
          <button v-for="value in tabs" :id="'settings-tab-' + value" :key="value" type="button" role="tab"
            :aria-selected="tab === value" aria-controls="settings-panel" :tabindex="tab === value ? 0 : -1"
            @keydown="moveTabFocus($event, value)" @click="tab = value">
            <UiIcon :name="tabIcons[value]" :size="17" />{{ allTabs[value] }}
          </button>
        </div>
      </div>
    </Teleport>
    <div id="settings-panel" ref="panel" class="settings-content" role="tabpanel" tabindex="0"
      :aria-labelledby="'settings-tab-' + tab" :aria-busy="loading">
      <div class="settings-page">
        <section v-if="desktop" class="settings-pane desktop-settings-hint">
          <DesktopVersionPanel />
          <p>桌面端仅支持管理分享链接和规则模板。连接、配对、浏览器会话和 MCP 令牌需要在浏览器中管理。</p>
          <button type="button" class="text-button" :disabled="offline" @click="openInBrowser('/settings')">
            在浏览器中管理连接与设备 <UiIcon name="open" :size="16" />
          </button>
          <button v-if="vaultOrigin" type="button"
            class="text-button" :disabled="offline" @click="openExternal(vaultOrigin + '/settings?tab=vault')">在浏览器中单独登录并打开机密库</button>
          <p v-else>机密库请在浏览器通过管理 HTTPS 或本机回环地址另行登录。</p>
        </section>
        <div v-if="offline" class="settings-message" role="status">
          <UiIcon name="cloud" :size="22" />当前离线，请联网后管理{{ allTabs[tab] }}。
        </div>
        <div v-else-if="loading" class="settings-message" role="status">正在读取{{ allTabs[tab] }}…</div>
        <div v-else-if="loadError" class="settings-message">
          <p class="form-error" role="alert">{{ loadError }}</p>
          <button type="button" class="secondary-button" @click="reload++"><UiIcon name="reload" :size="16" />重试</button>
        </div>
        <template v-else-if="tab === 'connection'">
          <section v-if="lan" class="settings-pane">
            <div class="settings-heading">
              <h2>本机连接</h2>
              <span class="settings-badge active">{{ lan.effectiveLanListening ? '正在监听局域网' : '仅监听本机回环地址' }}</span>
            </div>
            <div class="settings-row">
              <UiIcon name="monitor" :size="20" />
              <div class="settings-copy">
                <strong>局域网访问</strong>
                <p>局域网明文 HTTP：{{ lan.effectiveLanHttpEnabled ? '已启用' : '已关闭' }}</p>
                <p v-if="lan.restartRequired" role="status" class="settings-notice">设置已保存，重启服务后生效。</p>
                <p v-if="lan.hostManaged" id="lan-host-managed">此设置由服务端配置管理，请在服务端更改后重启。</p>
              </div>
              <button type="button" role="switch" aria-label="局域网访问" :aria-checked="lan.enabled"
                :aria-describedby="lan.hostManaged ? 'lan-host-managed' : undefined"
                class="secondary-button" :disabled="busy || lan.hostManaged" @click="toggleLan">
                {{ lan.enabled ? '关闭局域网访问' : '启用局域网访问' }}
              </button>
            </div>
          </section>
          <section class="settings-pane">
            <div class="settings-heading"><h2>一次性配对</h2></div>
            <p class="settings-hint">{{ target === 'cli'
              ? '先复制无密钥指引安装 CLI 与 Skill，再通过终端标准输入提供一次性密钥。'
              : '在要连接的设备上打开配对链接，确认后完成连接。每个链接只能使用一次。' }}</p>
            <form class="pairing-form" @submit.prevent="issue()">
              <label>配对目标
                <select id="pairing-target" v-model="target">
                  <option value="desktop">桌面客户端</option><option value="cli">CLI 与 Agent</option><option value="web">浏览器</option>
                </select>
              </label>
              <label>设备名称（可选）<input id="pairing-name" v-model="deviceName" maxlength="80" /></label>
              <div v-if="target === 'cli'" class="settings-instructions">
                <label for="agent-keyless">无密钥 Agent 安装指引</label>
                <textarea id="agent-keyless" readonly rows="4" :value="keylessPrompt" />
                <button class="secondary-button" type="button" :disabled="!keylessPrompt"
                  @click="copyText(keylessPrompt, '无密钥指引已复制。')">复制无密钥指引</button>
              </div>
              <button class="primary-button" type="submit" :disabled="busy">
                <UiIcon name="add" :size="16" />{{ target === 'cli' ? '生成一次性密钥' : '生成配对链接' }}
              </button>
              <button v-if="target === 'cli'" class="text-button" type="button" :disabled="busy || !keylessPrompt"
                @click="issue(true)">生成含密钥的 Agent 指令…</button>
            </form>
            <div v-if="pairing" class="settings-secret">
              <template v-if="target === 'cli' && combinedPrompt">
                <label for="agent-prompt">含一次性密钥的 Agent 指令</label>
                <textarea id="agent-prompt" readonly rows="4"
                  :value="keylessPrompt + ' 仅在可信会话中使用此一次性密钥 ' + pairing.code" />
                <button type="button" class="secondary-button"
                  @click="copyText(keylessPrompt + ' 仅在可信会话中使用此一次性密钥 ' + pairing.code, '指令已复制。')">复制含密钥的指令</button>
              </template>
              <template v-else-if="target === 'cli'">
                <label for="cli-pairing-code">终端一次性配对密钥</label>
                <input id="cli-pairing-code" :value="pairing.code" readonly @focus="($event.target as HTMLInputElement).select()" />
                <button type="button" class="secondary-button" @click="copyText(pairing.code, '一次性密钥已复制。')">复制一次性密钥</button>
              </template>
              <label v-else for="generated-link">一次性配对链接</label>
              <input v-if="target !== 'cli'" id="generated-link" :value="pairing.link" readonly @focus="($event.target as HTMLInputElement).select()" />
              <button v-if="target !== 'cli' && pairing.link" type="button" class="secondary-button"
                @click="copyText(pairing.link, '配对链接已复制。')">复制配对链接</button>
              <a v-if="target === 'desktop'" :href="pairing.link">在 Cairn 桌面客户端中打开</a>
              <p>到期 {{ displayDate(pairing.expiresAt) }}</p>
              <button type="button" class="secondary-button" @click="pairing = undefined">收起</button>
            </div>
            <p v-if="copied" role="status">{{ copied }}</p>
            <div class="settings-row">
              <UiIcon name="monitor" :size="20" />
              <div class="settings-copy"><strong>桌面客户端与命令行</strong><p>查看或撤销已配对的设备。</p></div>
              <button class="text-button" type="button" @click="tab = 'devices'"><UiIcon name="right" :size="16" />查看设备</button>
            </div>
            <div class="settings-row">
              <UiIcon name="globe" :size="20" />
              <div class="settings-copy"><strong>浏览器</strong><p>管理当前浏览器和其他已连接的会话。</p></div>
              <button class="text-button" type="button" @click="tab = 'web-sessions'"><UiIcon name="right" :size="16" />查看会话</button>
            </div>
          </section>
        </template>
        <section v-else-if="tab === 'devices'" class="settings-pane">
          <div class="settings-heading">
            <h2>设备 · {{ devices.length }}</h2>
            <button type="button" class="primary-button" @click="openPairing('desktop')"><UiIcon name="add" :size="16" />新建配对</button>
          </div>
          <p v-if="!devices.length" class="settings-message">暂无配对设备。</p>
          <div v-for="item in devices" :key="item.id" class="settings-row">
            <UiIcon name="monitor" :size="20" />
            <div class="settings-copy">
              <strong>{{ item.name || item.clientId }}</strong>
              <p>{{ item.clientId }} · {{ deviceSourceLabel(item) }} · {{ item.revoked ? '已撤销' : displayDate(item.expiresAt) }}</p>
            </div>
            <button v-if="!item.revoked" class="text-button danger" :disabled="busy" @click="revoke('devices', item.id)">撤销设备</button>
          </div>
        </section>
        <section v-else-if="tab === 'web-sessions'" class="settings-pane">
          <div class="settings-heading">
            <h2>会话 · {{ sessions.length }}</h2>
            <button type="button" class="primary-button" @click="openPairing('web')"><UiIcon name="add" :size="16" />新建配对</button>
          </div>
          <p v-if="!sessions.length" class="settings-message">暂无浏览器会话。</p>
          <div v-for="item in sessions" :key="item.id" class="settings-row">
            <UiIcon name="globe" :size="20" />
            <div class="settings-copy">
              <strong>{{ sessionName(item) }}</strong>
              <p>{{ [item.userAgent?.trim(), item.revokedAt ? '已撤销' : displayDate(item.refreshExpiresAt)].filter(Boolean).join(' · ') }}</p>
            </div>
            <button v-if="!item.revokedAt" class="text-button danger" :disabled="busy" @click="revoke('web-sessions', item.id, item.current)">撤销会话</button>
          </div>
        </section>
        <section v-else-if="tab === 'shares'" class="settings-pane">
          <div class="settings-heading"><h2>知识分享 · {{ shares.length }}</h2></div>
          <div class="share-toolbar">
            <div class="share-filters" role="group" aria-label="按状态筛选分享链接">
              <button v-for="key in shareFilterKeys" :key="key" type="button" class="share-filter"
                :class="{ active: shareFilter === key }" :aria-pressed="shareFilter === key" @click="shareFilter = key">
                {{ shareFilterLabels[key] }} ({{ shareCounts[key] }})
              </button>
            </div>
            <input v-model="shareSearch" type="search" class="share-search" aria-label="搜索分享链接"
              placeholder="搜索工作空间、节点、标签或链接" />
          </div>
          <p v-if="!shares.length" class="settings-message">暂无分享链接。可在知识库中分享空间或文档。</p>
          <p v-else-if="!filteredShares.length" class="settings-message">没有匹配当前筛选条件或搜索关键字的分享链接。</p>
          <div v-for="link in filteredShares" :key="link.id" class="settings-row">
            <UiIcon name="share" :size="20" />
            <div class="settings-copy">
              <strong>{{ link.workspaceName }}<template v-if="link.nodeName"> · {{ link.nodeName }}</template> · {{ scopeLabels[link.scope] }}</strong>
              <p v-if="link.label" class="share-label">{{ link.label }}</p>
              <p>{{ shareStatus(link, shareTime) }} · {{ link.requiresCode ? '需要密码' : '无需密码' }} · {{ displayDate(link.expiresAt) }}</p>
              <a v-if="!desktop" :href="link.url" target="_blank" rel="noopener noreferrer">{{ link.url }}</a>
              <a v-else :href="resolvedShareUrl(link.url)" @click.prevent="openInBrowser(link.url)">{{ resolvedShareUrl(link.url) }}</a>
            </div>
            <div class="settings-actions">
              <button class="secondary-button" :disabled="busy" @click="copyShare(link)">复制链接</button>
              <button v-if="!link.disabledAt" class="secondary-button" :disabled="busy" @click="editShare(link)">编辑</button>
              <button v-if="!link.disabledAt" class="secondary-button" :disabled="busy || !canToggleShare(link, shareTime)" @click="changeShare(link, link.pausedAt ? 'active' : 'paused')">{{ link.pausedAt ? '恢复' : '暂停' }}</button>
              <button v-if="!link.disabledAt" class="text-button danger" :disabled="busy" @click="changeShare(link, 'disabled')">永久禁用</button>
            </div>
          </div>
          <p v-if="copied" role="status">{{ copied }}</p>
          <ShareEditDialog v-if="editingShare !== null" :open="true" :link="editingShare"
            @close="editingShare = null" @updated="onShareUpdated" />
        </section>
        <ExternalAuthSettingsPanel v-else-if="tab === 'auth' && !desktop"
          :bind-status="bindStatus"
          :bind-error="bindError"
          :is-loopback-session="currentSessionIsLoopback"
          :current-session-identity-id="currentSessionIdentityId"
          @bind-handled="clearBindQueryParams"
          @logout="emit('logout')" />
        <VaultPanel v-else-if="tab === 'vault' && !desktop" />
        <McpTokenPanel v-else-if="tab === 'tokens'" class="settings-pane" />
        <AgentRuleTemplatesManager v-if="tab === 'templates'" />
        <p v-if="error" class="form-error" role="alert">{{ error }}</p>
      </div>
    </div>
  </main>
</template>
