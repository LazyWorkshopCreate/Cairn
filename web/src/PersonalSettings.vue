<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { api } from './api'
import { confirmAction } from './dialog'
import { canToggleShare, shareStatus, useShareExpiry } from './shared/shareState'
import AgentRuleTemplatesManager from './AgentRuleTemplatesManager.vue'
import McpTokenPanel from './McpTokenPanel.vue'

type Tab = 'connection' | 'devices' | 'web-sessions' | 'tokens' | 'shares' | 'templates'
type Target = 'desktop' | 'cli' | 'web'
interface Authorization { id: string; name: string; clientId: string; revoked: boolean; expiresAt?: string; scopes: string[] }
interface Session { id: string; loginMethod: string; userAgent?: string; refreshExpiresAt: string; revokedAt?: string; current: boolean }
interface Share { id: string; url: string; workspaceId: string; fileNodeId: string; workspaceName: string; scope: 'workspace' | 'subtree' | 'page'; expiresAt?: string; pausedAt?: string; disabledAt?: string; requiresCode: boolean; includeSubpages: boolean }
interface Pairing { code: string; link?: string; expiresAt: string; setupUrl?: string }
const tabs: Record<Tab, string> = { connection: '连接与配对', devices: '已配对设备', 'web-sessions': '浏览器会话',
  tokens: 'MCP 令牌', shares: '分享链接', templates: 'Agent 规则模板' }
const emit = defineEmits<{ logout: [] }>()
const tab = ref<Tab>('connection')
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

async function copyText(value: string, message: string) {
  try { await navigator.clipboard.writeText(value); copied.value = message }
  catch { error.value = '无法复制，请手动选择文本。' }
}
const devices = ref<Authorization[]>([])
const sessions = ref<Session[]>([])
const shares = ref<Share[]>([])
const shareTime = useShareExpiry(() => tab.value === 'shares' ? shares.value : [])
const busy = ref(false)
const error = ref('')
const displayDate = (date?: string) => date ? new Date(date).toLocaleString() : '长期有效'

async function perform(action: () => Promise<void>) {
  if (busy.value) return
  busy.value = true; error.value = ''
  try { await action() }
  catch (cause) { error.value = cause instanceof Error ? cause.message : '操作失败。' }
  finally { busy.value = false }
}

watch(tab, async (value, _old, cleanup) => {
  const controller = new AbortController()
  cleanup(() => controller.abort())
  const options = { signal: controller.signal }
  pairing.value = undefined; error.value = ''
  try {
    if (value === 'connection') {
      const [config, state] = await Promise.all([
        api<{ canonicalOrigin: string }>('/v1/auth/config', options),
        api<LanSettings>('/v1/auth/lan-settings', options),
      ])
      if (controller.signal.aborted) return
      lan.value = state
      canonicalOrigin.value = config.canonicalOrigin
    }
    if (value === 'devices') devices.value = await api<Authorization[]>('/v1/auth/devices', options)
    if (value === 'web-sessions') sessions.value = await api<Session[]>('/v1/auth/web-sessions', options)
    if (value === 'shares') shares.value = await api<Share[]>('/v1/shares', options)
  } catch (cause) {
    if (!controller.signal.aborted) error.value = cause instanceof Error ? cause.message : '载入失败。'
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
</script>

<template>
  <main class="content-pane personal-settings">
    <h1>个人设置</h1>
    <div class="site-dialog-tabs" role="tablist" aria-label="个人设置">
      <button v-for="(label, value) in tabs" :key="value" type="button" role="tab"
        :aria-selected="tab === value" :class="{ active: tab === value }" @click="tab = value">{{ label }}</button>
    </div>
    <section v-if="tab === 'connection'" class="settings-pane">
      <h2>局域网 HTTP</h2>
      <template v-if="lan">
        <p>{{ lan.effectiveLanListening ? '正在监听局域网' : '仅监听本机回环地址' }}</p>
        <p>局域网明文 HTTP：{{ lan.effectiveLanHttpEnabled ? '已启用' : '已关闭' }}</p>
        <p v-if="lan.restartRequired" role="status">设置已保存，重启服务后生效。</p>
        <p v-if="lan.hostManaged" id="lan-host-managed">此设置由服务端配置管理，请在服务端更改后重启。</p>
        <button type="button" role="switch" aria-label="局域网访问" :aria-checked="lan.enabled"
          :aria-describedby="lan.hostManaged ? 'lan-host-managed' : undefined"
          class="secondary-button" :disabled="busy || lan.hostManaged" @click="toggleLan">
          {{ lan.enabled ? '关闭局域网访问' : '启用局域网访问' }}
        </button>
      </template>
      <h2>生成一次性配对</h2>
      <form @submit.prevent="issue()">
        <label for="pairing-target">配对目标</label>
        <select id="pairing-target" v-model="target">
          <option value="desktop">桌面客户端</option><option value="cli">CLI 与 Agent</option><option value="web">浏览器</option>
        </select>
        <label for="pairing-name">设备名称（可选）</label>
        <input id="pairing-name" v-model="deviceName" maxlength="80" />
        <template v-if="target === 'cli'">
          <label for="agent-keyless">无密钥 Agent 安装指引</label>
          <textarea id="agent-keyless" readonly rows="4" :value="keylessPrompt" />
          <button class="secondary-button" type="button" :disabled="!keylessPrompt"
            @click="copyText(keylessPrompt, '无密钥指引已复制。')">复制无密钥指引</button>
        </template>
        <button class="primary-button" type="submit" :disabled="busy">{{ target === 'cli' ? '生成一次性密钥' : '生成配对链接' }}</button>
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
        <a v-if="target === 'desktop'" :href="pairing.link">在 Cairn 桌面客户端中打开</a>
        <p>到期 {{ displayDate(pairing.expiresAt) }}</p>
        <button type="button" class="secondary-button" @click="pairing = undefined">收起</button>
      </div>
      <p v-if="copied" role="status">{{ copied }}</p>
    </section>
    <section v-else-if="tab === 'devices'" class="settings-pane">
      <h2>已配对设备</h2><p v-if="!devices.length">暂无配对设备。</p>
      <div v-for="item in devices" :key="item.id" class="settings-row">
        <div><strong>{{ item.name || item.clientId }}</strong><p>{{ item.clientId }} · {{ item.revoked ? '已撤销' : displayDate(item.expiresAt) }}</p></div>
        <button v-if="!item.revoked" class="secondary-button" :disabled="busy" @click="revoke('devices', item.id)">撤销设备</button>
      </div>
    </section>
    <section v-else-if="tab === 'web-sessions'" class="settings-pane">
      <h2>浏览器会话</h2><p v-if="!sessions.length">暂无浏览器会话。</p>
      <div v-for="item in sessions" :key="item.id" class="settings-row">
        <div><strong>{{ item.current
          ? (item.loginMethod === 'oidc' ? '当前浏览器 · OIDC 登录' : '当前浏览器')
          : (item.loginMethod === 'oidc' ? 'OIDC 登录' : item.loginMethod) }}</strong><p>{{ item.userAgent }} · {{ item.revokedAt ? '已撤销' : displayDate(item.refreshExpiresAt) }}</p></div>
        <button v-if="!item.revokedAt" class="secondary-button" :disabled="busy" @click="revoke('web-sessions', item.id, item.current)">撤销会话</button>
      </div>
    </section>
    <section v-else-if="tab === 'shares'" class="settings-pane">
      <h2>分享链接</h2><p v-if="!shares.length">暂无分享链接。</p>
      <div v-for="link in shares" :key="link.id" class="settings-row">
        <div><a :href="link.url" target="_blank" rel="noopener noreferrer">{{ link.url }}</a>
          <p><strong>{{ link.workspaceName }} · {{ scopeLabels[link.scope] }}</strong></p>
          <p>{{ shareStatus(link, shareTime) }} · {{ link.requiresCode ? '需要密码' : '无需密码' }} · {{ displayDate(link.expiresAt) }}</p>
        </div>
        <div v-if="!link.disabledAt" class="file-share-actions">
          <button class="secondary-button" :disabled="busy || !canToggleShare(link, shareTime)" @click="changeShare(link, link.pausedAt ? 'active' : 'paused')">{{ link.pausedAt ? '恢复' : '暂停' }}</button>
          <button class="text-button danger" :disabled="busy" @click="changeShare(link, 'disabled')">永久禁用</button>
        </div>
      </div>
    </section>
    <McpTokenPanel v-else-if="tab === 'tokens'" class="settings-pane" />
    <AgentRuleTemplatesManager v-else-if="tab === 'templates'" />
    <p v-if="error" class="form-error" role="alert">{{ error }}</p>
  </main>
</template>

<style scoped>
.personal-settings { overflow: auto; padding: clamp(.8rem, 3vw, 2rem); }
.personal-settings > * { flex-shrink: 0; }
.personal-settings h1 { margin-top: 0; }
.site-dialog-tabs { display: flex; flex-wrap: wrap; }
.settings-pane { display: grid; gap: 1rem; max-width: 52rem; padding: 1rem 0; }
.settings-pane h2, .settings-pane p { margin: 0; }
.settings-pane form, .settings-secret { display: grid; gap: .6rem; max-width: 34rem; }
.settings-pane button { justify-self: start; }
.settings-row { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: .75rem; padding: 1rem 0; border-bottom: 1px solid var(--line, #d9e2df); overflow-wrap: anywhere; }
</style>
