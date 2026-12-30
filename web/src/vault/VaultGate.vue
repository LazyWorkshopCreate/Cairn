<script setup lang="ts">
import { ref, watch } from 'vue'
import { displayDate, validPhrase, type Intent } from './contracts'
import type { Session } from './session'

const { session, note } = defineProps<{ session: Session; note: boolean }>()
const { phase, run, verify, busy, error } = session
const intent = ref<Intent>()
const code = ref('')
const phrase = ref('')
const repeat = ref('')
const input = ref<HTMLInputElement>()

function start() {
  void run(async () => {
    intent.value = await session.request<Intent>('/setup-intents', 'POST', {})
    phrase.value = repeat.value = code.value = ''
  })
}

function submit() {
  if (intent.value && (!validPhrase(phrase.value) || phrase.value !== repeat.value)) {
    error.value = '请两次输入相同的 15–128 字符独立口令。'
    input.value?.focus()
    return
  }
  void run(async () => {
    const action = session.authenticate(phrase.value, intent.value && { intentId: intent.value.intentId, code: code.value })
    phrase.value = repeat.value = code.value = ''
    await action
  })
}
watch(input, field => field?.focus(), { flush: 'post' })
</script>

<template>
  <div class="vault-stack">
    <p v-if="phase === 'loading'" role="status">正在检查机密库…</p>
    <button v-else-if="phase === 'blocked'" class="secondary-button" @click="session.connect">重新连接</button>
    <template v-else>
      <template v-if="phase !== 'enabled' && !verify">
        <h2>{{ phase === 'awaiting_setup' ? '等待可信主机确认' : '启用个人机密库' }}</h2>
        <p v-if="note">请先在「个人设置 → 机密库」完成启用。</p>
        <template v-else>
          <p>只在在线工作台使用。请将备份任务改用 --passphrase-stdin 或 --passphrase-env，先做加密备份并在隔离环境预检。启用后再备份一次。</p>
          <button class="secondary-button" :disabled="busy" @click="start">{{ intent ? '重新申请操作编号' : '申请操作编号' }}</button>
          <template v-if="intent">
            <p>在可信主机终端或 SSH 核对操作编号，将路径替换为独立加密介质上的新文件绝对路径。按提示读回验证，恢复文件仅受系统权限保护，须与备份分开保管，切勿复制到活动钥槽目录。</p>
            <code>cairn-server vault-setup {{ intent.intentId }} --recovery-file &lt;新文件绝对路径&gt;</code>
            <p>操作编号有效至 {{ displayDate(intent.expiresAt) }}。领取后 10 分钟内只在此页输入 32 位大写十六进制启用码。主机可用 cairn-server vault-cancel 撤销，重发须改用新文件路径。</p>
          </template>
        </template>
      </template>
      <form v-if="phase === 'enabled' || verify || intent" class="vault-stack" autocomplete="off" @submit.prevent="submit">
        <p v-if="verify">近期确认已过期。请重验口令，再点击原操作。</p>
        <p v-else-if="!intent">本页已锁。只解锁当前标签页，关闭、刷新、空闲 5 分钟或满 15 分钟后锁定。</p>
        <label v-if="intent">一次性启用码<input v-model="code" type="password" autocomplete="off" required /></label>
        <label>{{ intent ? '设置独立库口令（15–128 字符）' : '库口令' }}
          <input ref="input" v-model="phrase" type="password" autocomplete="off" required />
        </label>
        <label v-if="intent">重复库口令<input v-model="repeat" type="password" autocomplete="off" required /></label>
        <div class="settings-actions">
          <button class="primary-button" :disabled="busy">{{ intent ? '启用机密库' : verify ? '重验口令' : '解锁' }}</button>
          <button v-if="verify" type="button" class="secondary-button" :disabled="busy" @click="verify = false; error = ''">取消</button>
        </div>
      </form>
    </template>
    <button v-if="session.conflict.value" class="secondary-button" @click="session.connect">重新检查状态</button>
    <details v-if="!verify">
      <summary>忘记口令、设备丢失或主机恢复</summary>
      <p>忘记口令时，在可信主机核验独立恢复材料，停止后台并撤销旧会话，再配对、设置新口令。仅在主机终端运行 <code>cairn-server vault-reset --recovery-file &lt;当前恢复文件&gt;</code>。工作台登录不能重置库口令。</p>
      <p>设备丢失时，从可信主机或个人设置的「浏览器会话」「已配对设备」撤销访问。锁定本页不会停用后台，也收不回已复制的值。</p>
      <p>主机丢失时，先隔离所有公开入口，含库归档使用格式 2，请在主机使用专用恢复流程。用加密归档、归档口令和对应钥槽在隔离空目标停机预检、恢复并撤销全部会话。重新配对，核对快照后撤回的分享和站点，外部验证后再开放。</p>
      <p>活动钥槽默认位于数据目录旁的 &lt;data-dir&gt;.vault-keys，可用 CAIRN_VAULT_KEY_DIR 指定私有目录。恢复介质丢失时，趁可信主机钥槽可读重新备份并验证。库口令无法替代丢失的钥槽。</p>
    </details>
  </div>
</template>
