<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import {
  bootstrapLocalServer,
  cancelExternalLogin,
  cancelPairing,
  confirmPairing,
  fetchServerAuthProviders,
  pendingPairing,
  preparePairing,
  startExternalLogin,
  type DesktopAuthProvider,
  type PairingPreview,
  type ServerAuthProvidersInfo,
} from './session'
import { externalAuthIcon, externalProviderButtonLabel } from '../ExternalAuthIcons'
import { errorText } from './errors'
import CairnLogo from '../shared/CairnLogo.vue'

const props = defineProps<{ pending: PairingPreview | null; connected: boolean }>()
const emit = defineEmits<{ pending: [value: PairingPreview | null]; paired: [] }>()
const link = ref('')
const server = ref('')
const code = ref('')
const linkInput = ref<HTMLInputElement>()
const codeInput = ref<HTMLInputElement>()
const defaultDeviceName = 'Cairn Desktop'
const deviceName = ref(defaultDeviceName)
const validDeviceName = computed(() => deviceName.value.length <= 80)
const consent = ref(false)
const busy = ref(false)
const error = ref('')
const loginServer = ref('')
const loginAllowPrivateHttp = ref(false)
const loginDeviceName = ref(defaultDeviceName)
const loginLoadingProviders = ref(false)
const loginWaiting = ref(false)
const loginInfo = ref<ServerAuthProvidersInfo | null>(null)
const hasGoogleOrGitHubOnPrivateHttp = computed(() =>
  Boolean(loginInfo.value?.privateHttp)
  && Array.isArray(loginInfo.value?.providers)
  && loginInfo.value.providers.some(p => p.kind === 'google' || p.kind === 'github'),
)
watch(() => props.pending?.id, () => { consent.value = false; deviceName.value = defaultDeviceName })
watch([loginServer, loginAllowPrivateHttp], () => { loginInfo.value = null })

async function loadProviders() {
  if (!loginServer.value.trim() || loginLoadingProviders.value || loginWaiting.value) return
  loginLoadingProviders.value = true
  error.value = ''
  loginInfo.value = null
  try {
    loginInfo.value = await fetchServerAuthProviders(loginServer.value.trim(), loginAllowPrivateHttp.value)
    if (!loginInfo.value.deviceBrowserLoginEnabled) {
      error.value = '该服务端当前未启用第三方浏览器登录。'
    }
  } catch (cause) {
    error.value = errorText(cause)
  } finally {
    loginLoadingProviders.value = false
  }
}

async function beginBrowserLogin(provider: DesktopAuthProvider) {
  if (loginWaiting.value || busy.value || props.connected) return
  loginWaiting.value = true
  busy.value = true
  error.value = ''
  try {
    await startExternalLogin(
      loginServer.value.trim(),
      provider.slug,
      loginDeviceName.value.trim() || defaultDeviceName,
      loginAllowPrivateHttp.value,
    )
    emit('paired')
  } catch (cause) {
    error.value = errorText(cause)
  } finally {
    loginWaiting.value = false
    busy.value = false
  }
}

async function abortBrowserLogin() {
  try { await cancelExternalLogin() }
  catch { /* ignore */ }
}

async function connectLocal() {
  if (busy.value || props.connected || props.pending) return
  busy.value = true
  error.value = ''
  try {
    if (await bootstrapLocalServer()) emit('paired')
    else error.value = '当前无法自动配对。可使用一次性配对链接继续。'
  } catch (cause) { error.value = errorText(cause) }
  finally { busy.value = false }
}

async function prepare() {
  if (busy.value) return
  busy.value = true
  error.value = ''
  const operation = link.value.trim()
    ? preparePairing({ link: link.value })
    : preparePairing({ server: server.value, code: code.value })
  link.value = ''
  code.value = ''
  if (linkInput.value) linkInput.value.value = ''
  if (codeInput.value) codeInput.value.value = ''
  try { emit('pending', await operation) }
  catch (cause) { error.value = errorText(cause) }
  finally { busy.value = false }
}

async function confirm() {
  const request = props.pending
  if (busy.value || !request || props.connected || !validDeviceName.value || (request.privateHttp && !consent.value)) return
  busy.value = true
  error.value = ''
  try {
    await confirmPairing(request.id, consent.value, deviceName.value.trim() || defaultDeviceName)
    if (props.pending?.id === request.id) emit('pending', null)
    emit('paired')
  } catch (cause) {
    error.value = errorText(cause)
    if (props.pending?.id === request.id) {
      try {
        const current = await pendingPairing()
        if (props.pending?.id === request.id) emit('pending', current)
      } catch { /* Keep the preview available for retry if IPC is unavailable. */ }
    }
  } finally { busy.value = false }
}

async function cancel() {
  const request = props.pending
  if (!request || busy.value) return
  busy.value = true
  error.value = ''
  try {
    await cancelPairing(request.id)
    if (props.pending?.id === request.id) emit('pending', null)
  } catch (cause) { error.value = errorText(cause) }
  finally { busy.value = false }
}
</script>

<template>
  <section class="desktop-pairing" :class="{ standalone: !connected }" aria-label="配对 Cairn 桌面端">
    <CairnLogo v-if="!connected" />
    <div v-if="pending">
      <h2>确认配对</h2>
      <p>服务器 <strong>{{ pending.server }}</strong></p>
      <label>设备名称<input v-model="deviceName" type="text" maxlength="80" :disabled="busy || connected"></label>
      <p v-if="!validDeviceName" class="form-error" role="alert">设备名称最多 80 个 UTF-16 代码单元。</p>
      <p v-if="connected">请先断开当前授权，再配对此服务器。</p>
      <p v-if="pending.fingerprint">此版本使用系统信任验证 HTTPS。链接中的指纹预留给后续版本。</p>
      <label v-if="pending.privateHttp">
        <input v-model="consent" type="checkbox" :disabled="busy">
        我允许通过局域网 HTTP 连接此地址。配对码及传输数据将未经加密。
      </label>
      <div class="pairing-actions">
        <button class="secondary-button" :disabled="busy" @click="cancel">取消</button>
        <button class="primary-button" :disabled="busy || connected || !validDeviceName || (pending.privateHttp && !consent)" @click="confirm">确认配对</button>
      </div>
    </div>
    <div v-else-if="!connected">
      <h2>配对此桌面客户端</h2>
      <div class="browser-login-section">
        <h3>使用浏览器登录</h3>
        <form class="provider-probe-form" @submit.prevent="loadProviders">
          <label>服务器地址
            <input v-model="loginServer" type="url" placeholder="https://cairn.example.com" :disabled="busy || loginWaiting">
          </label>
          <label class="private-http-check">
            <input v-model="loginAllowPrivateHttp" type="checkbox" :disabled="busy || loginWaiting">
            允许连接可信局域网 HTTP 地址
          </label>
          <button type="submit" class="secondary-button" :disabled="loginLoadingProviders || loginWaiting || !loginServer.trim()">
            {{ loginLoadingProviders ? '正在查询…' : '获取可用登录方式' }}
          </button>
        </form>
        <p v-if="hasGoogleOrGitHubOnPrivateHttp" class="provider-hint" role="status">
          第三方登录（Google / GitHub）要求服务端使用 HTTPS 或 localhost。
        </p>
        <div v-if="loginInfo?.deviceBrowserLoginEnabled && Array.isArray(loginInfo.providers) && loginInfo.providers.length" class="browser-provider-list">
          <button v-for="item in loginInfo.providers" :key="item.slug" type="button"
            class="primary-button browser-provider-btn" :disabled="busy || loginWaiting"
            @click="beginBrowserLogin(item)">
            <svg width="16" height="16" :viewBox="externalAuthIcon(item.kind).viewBox" fill="currentColor" aria-hidden="true">
              <path v-for="(d, idx) in externalAuthIcon(item.kind).paths" :key="idx" :d="d" />
            </svg>
            <span>{{ externalProviderButtonLabel(item) }}</span>
          </button>
        </div>
        <div v-if="loginWaiting" class="browser-login-waiting" role="status">
          <p>已在系统浏览器中打开授权页面，请在浏览器中登录并点击「批准授权」。</p>
          <button type="button" class="secondary-button" @click="abortBrowserLogin">取消</button>
        </div>
      </div>
      <p>服务端运行在这台电脑上时，可以直接连接。连接其他设备时，请在已配对浏览器的设置里获取一次性配对链接，或运行 <code>cairn-server pair desktop</code>。</p>
      <button class="secondary-button connect-local" :disabled="busy" @click="connectLocal">连接本机服务端</button>
      <form class="pairing-form" @submit.prevent="prepare">
        <label>配对链接<input ref="linkInput" v-model="link" type="password" autocomplete="off" spellcheck="false"></label>
        <details>
          <summary>手动输入</summary>
          <label>服务器地址<input v-model="server" type="url" placeholder="http://127.0.0.1:18760"></label>
          <label>一次性配对码<input ref="codeInput" v-model="code" type="password" autocomplete="off" spellcheck="false"></label>
        </details>
        <button class="primary-button" :disabled="busy || (!link.trim() && (!server.trim() || !code.trim()))">继续</button>
      </form>
    </div>
    <p v-if="error" class="form-error" role="alert">{{ error }}</p>
  </section>
</template>

<style scoped>
.desktop-pairing {
  background: var(--surface); color: var(--ink-2); padding: 16px; line-height: 1.65;
  max-height: 45dvh; overflow: auto; flex: none; overflow-wrap: anywhere; border-bottom: 1px solid var(--line);
}
.desktop-pairing > div, .desktop-pairing > p, .desktop-pairing > svg { display: block; max-width: 432px; margin: auto; }
.desktop-pairing.standalone { min-height: 100dvh; max-height: none; padding: clamp(26px, 9vh, 96px) 24px 32px; font-size: 15px; border: 0; }
.standalone > svg { margin: 0 auto 26px max(0px, calc(50% - 216px)); }
h2 { color: var(--ink); margin: 0 0 16px; font-size: 25px; line-height: 1.35; }
form { display: grid; gap: 12px; margin-top: 22px; }
label, summary { font-size: 14px; }
label { display: block; margin: 0; }
input:not([type=checkbox]) { display: block; width: 100%; margin-top: 6px; min-height: 44px; font-size: 16px; }
summary { cursor: pointer; color: var(--accent); min-height: 34px; }
details label { margin-bottom: 12px; }
button { min-height: 44px; font-size: 15px; }
.connect-local { width: 100%; }
.browser-login-section { display: grid; gap: 10px; margin-bottom: 18px; padding-bottom: 18px; border-bottom: 1px solid var(--line); }
.browser-login-section h3 { margin: 0; font-size: 16px; color: var(--ink); }
.provider-probe-form { margin-top: 0; }
.private-http-check { display: flex; align-items: center; gap: 8px; }
.browser-provider-list { display: grid; gap: 8px; }
.browser-provider-btn { display: flex; align-items: center; justify-content: center; gap: 8px; width: 100%; }
.browser-login-waiting { display: grid; gap: 8px; padding: 10px 12px; border: 1px solid var(--line); border-radius: 6px; font-size: 13px; }
.provider-hint { margin: 0; font-size: 13px; color: #5a420d; background: #fff9e8; padding: 8px 10px; border-radius: 6px; }
.pairing-actions { display: flex; gap: 12px; margin-top: 20px; }
.pairing-actions button { flex: 1; }
.desktop-pairing > .form-error { margin-top: 12px; }
</style>
