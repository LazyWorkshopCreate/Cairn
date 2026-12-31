<script setup lang="ts">
import { nextTick, onBeforeUnmount, onMounted, ref, shallowRef } from 'vue'
import { displayDate, type Challenge, type CliDevice } from './contracts'
import type { Session } from './session'

const { session } = defineProps<{ session: Session }>()
defineEmits<{ back: [] }>()
const { busy, error, notice, run, isolated, request } = session
const durations = [
  { minutes: 60, label: '1 小时' }, { minutes: 480, label: '8 小时' }, { minutes: 1440, label: '24 小时' },
  { minutes: 10080, label: '7 天' }, { minutes: 43200, label: '30 天' },
]
const devices = ref<CliDevice[]>()
const minutes = ref(480)
const proof = shallowRef<{ device: CliDevice; minutes: number; challenge: Challenge }>()
const phrase = ref('')
const input = ref<HTMLInputElement>()
let clock: number

function cancel() {
  phrase.value = ''
  proof.value = undefined
}
async function refresh() {
  cancel()
  devices.value = await request<CliDevice[]>('/cli-grants')
}
function load() { void run(refresh) }
function prepare(device: CliDevice) {
  void run(async () => {
    const challenge = await request<Challenge>('/challenges', 'POST',
      { action: 'cli_grant', device: device.authorizationId, durationMinutes: minutes.value })
    proof.value = { device, minutes: minutes.value, challenge }
    await nextTick()
    input.value?.focus()
  })
}
function commit() {
  const pending = proof.value
  if (!pending || busy.value) return
  if (Date.parse(pending.challenge.expiresAt) <= Date.now()) {
    cancel()
    error.value = '确认已过期，请重新申请。'
    return
  }
  const body = { device: pending.device.authorizationId, durationMinutes: pending.minutes,
    challengeId: pending.challenge.challengeId, passphrase: phrase.value }
  cancel()
  void run(async () => {
    await request('/cli-grants', 'POST', body)
    await refresh()
    notice.value = '已授权。该 CLI 设备可整理、写入、导入和比对条目，但读不到任何值。'
  })
}
function revoke(device: CliDevice) {
  const grant = device.grant
  if (!grant) return
  void run(async () => {
    await request('/cli-grants/' + grant.id, 'DELETE')
    await refresh()
    notice.value = '已撤销，该设备的下一次机密库请求将被拒绝。'
  })
}
onMounted(() => {
  load()
  clock = window.setInterval(() => {
    if (proof.value && Date.parse(proof.value.challenge.expiresAt) <= Date.now()) {
      cancel()
      error.value = '确认已过期，请重新申请。'
    }
  }, 1000)
})
onBeforeUnmount(() => {
  window.clearInterval(clock)
  cancel()
})
</script>

<template>
  <section class="vault-stack">
    <div class="vault-line">
      <button class="text-button" :disabled="busy" @click="$emit('back')">返回列表</button>
      <strong>Agent 与 CLI 管理</strong>
      <button class="secondary-button" :disabled="busy" @click="load">刷新</button>
    </div>
    <p>授权一台已配对的 <code>cairn</code> CLI 设备在限定时间内批量整理机密：新建、编辑、停用、回收、从 <code>.env</code> 导入，以及比对本地值是否与库中一致。</p>
    <small>CLI 永远读不到明文、长度或摘要，也不能永久清除、前滚版本、关联笔记、授权后台摘要或管理授权。比对连续不一致 5 次后，该条目冷却 15 分钟。授权在到期、撤销、更换库口令、撤销设备或主机停用机密库时失效。</small>
    <p v-if="isolated">恢复隔离期间不能授权 CLI。</p>
    <form v-else-if="proof" class="vault-stack" autocomplete="off" @submit.prevent="commit">
      <p class="settings-notice">授权「{{ proof.device.name || proof.device.authorizationId }}」管理机密库 {{ durations.find(d => d.minutes === proof!.minutes)?.label }}，旧授权将被替代。</p>
      <label>重验库口令（确认有效至 {{ displayDate(proof.challenge.expiresAt) }}）
        <input ref="input" v-model="phrase" autocomplete="off" type="password" required />
      </label>
      <div class="settings-actions">
        <button class="primary-button" :disabled="busy">确认授权</button>
        <button type="button" class="secondary-button" @click="cancel">取消</button>
      </div>
    </form>
    <template v-else-if="devices">
      <label>授权时长<select v-model.number="minutes" :disabled="busy">
        <option v-for="d in durations" :key="d.minutes" :value="d.minutes">{{ d.label }}</option>
      </select></label>
      <p v-if="!devices.length">没有已配对的 CLI 设备。请先在「设备」中生成 CLI 配对码，并运行 <code>cairn auth pair --code-stdin</code>。</p>
      <div v-for="device in devices" :key="device.authorizationId" class="vault-entry vault-stack">
        <div class="vault-line">
          <strong>{{ device.name || 'cairn CLI' }}</strong>
          <span>{{ device.grant ? '已授权' : '未授权' }}</span>
        </div>
        <small>{{ device.authorizationId }}<template v-if="device.authorizedAt"> · 配对于 {{ displayDate(device.authorizedAt) }}</template></small>
        <small v-if="device.grant">有效至 {{ displayDate(device.grant.expiresAt) }}<template v-if="device.grant.lastUsedAt"> · 最近使用 {{ displayDate(device.grant.lastUsedAt) }}</template></small>
        <div class="settings-actions">
          <button class="secondary-button vault-cli-grant" :disabled="busy" @click="prepare(device)">{{ device.grant ? '续期' : '授权' }}</button>
          <button v-if="device.grant" class="text-button danger" :disabled="busy" @click="revoke(device)">撤销</button>
        </div>
      </div>
    </template>
  </section>
</template>
