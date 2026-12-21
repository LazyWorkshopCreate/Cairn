<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { bootstrapLocalServer, cancelPairing, confirmPairing, pendingPairing, preparePairing, type PairingPreview } from './session'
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
watch(() => props.pending?.id, () => { consent.value = false; deviceName.value = defaultDeviceName })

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
      <p>服务端运行在这台电脑上时，可以直接连接。连接其他设备时，请在已配对浏览器的设置里获取一次性配对链接，或运行 <code>cairn-server pair desktop</code>。</p>
      <button class="secondary-button connect-local" :disabled="busy" @click="connectLocal">连接本机服务端</button>
      <form @submit.prevent="prepare">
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
.pairing-actions { display: flex; gap: 12px; margin-top: 20px; }
.pairing-actions button { flex: 1; }
.desktop-pairing > .form-error { margin-top: 12px; }
</style>
