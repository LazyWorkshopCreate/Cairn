<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue'
import { api, type Workspace } from '../api'
import type { Site } from '../sites/siteReleases'
import { displayDate, type Challenge, type Consumer, type Item } from './contracts'
import { Rejection, type Session } from './session'

type Intent = { generation: number } & (
  { action: 'source'; source: 'Legacy' } |
  { action: 'grant'; itemId: string; version: number; durationMinutes: number; uses: number }
    & ({ workspaceId: string } | { siteId: string })
)
const { session, token } = defineProps<{ session: Session; token?: Item }>()
defineEmits<{ back: [] }>()
const { busy, error, notice, run, isolated } = session
const state = ref<Consumer>()
const sources = { Disabled: '已停用', Legacy: '原有配置', VaultManaged: '机密库' }
const statuses = { active: '有效', revoked: '已撤销', exhausted: '次数用尽', expired: '已到期' }
const now = ref(Date.now())
const grant = computed(() => state.value?.grant)
const status = computed(() => {
  const g = grant.value
  if (!g) return '无授权'
  if (g.status !== 'active') return statuses[g.status]
  if (Date.parse(g.expiresAt) <= now.value) return statuses.expired
  return g.remaining > 0 ? statuses.active : statuses.exhausted
})
const choices = ref<{ id: string; kind: 'workspace' | 'site'; name: string }[]>([])
const index = ref<number | ''>('')
const minutes = ref(60)
const uses = ref(1)
const proof = shallowRef<{ intent: Intent; challenge: Challenge; scope: string }>()
const phrase = ref('')
const stopping = ref(false)
const confirmationInput = ref<HTMLInputElement>()
watch(confirmationInput, field => field?.focus(), { flush: 'post' })
watch(isolated, cancel)
const controller = new AbortController()
const { signal } = controller
let clock: number

function cancel() {
  phrase.value = ''
  proof.value = undefined
  stopping.value = false
}
async function refresh() {
  cancel()
  state.value = undefined
  state.value = await session.consumerStatus()
  now.value = Date.now()
}
function load() {
  void run(async () => {
    await refresh()
    if (!token || isolated.value) return
    index.value = ''
    choices.value = []
    const [spaces, sites] = await Promise.all([
      api<{ workspaces: Workspace[] }>('/v1/workspaces', { signal, networkOnly: true }),
      api<Site[]>('/v1/sites', { signal, networkOnly: true }),
    ])
    signal.throwIfAborted()
    choices.value = [
      ...spaces.workspaces.map(w => ({ id: w.id, kind: 'workspace' as const, name: '空间 · ' + w.name })),
      ...sites.map(s => ({ id: s.id, kind: 'site' as const, name: '站点 · ' + s.title })),
    ]
  })
}

async function handleConflict(cause: unknown) {
  signal.throwIfAborted()
  if (cause instanceof Rejection && [409, 428].includes(cause.status)) {
    await refresh()
    error.value = '状态已变化或确认已失效，已刷新来源。请核对最新状态和版本，再申请确认。'
    return
  }
  throw cause
}
function prepare(intent: Intent, scope = '') {
  void run(async () => {
    try {
      const challenge = await session.request<Challenge>('/challenges', 'POST', intent)
      proof.value = { intent, challenge, scope }
    } catch (cause) { await handleConflict(cause) }
  })
}
function authorize() {
  if (!token || !state.value || index.value === '') return
  const scope = choices.value[index.value]
  if (!scope || !Number.isInteger(minutes.value) || minutes.value < 1 || minutes.value > 1440 ||
    !Number.isInteger(uses.value) || uses.value < 1 || uses.value > 500) {
    error.value = '请选择范围，填写 1–1440 分钟和 1–500 次的整数。'
    return
  }
  prepare({
    action: 'grant', generation: state.value.generation, itemId: token.id, version: token.version,
    durationMinutes: minutes.value, uses: uses.value,
    ...(scope.kind === 'workspace' ? { workspaceId: scope.id } : { siteId: scope.id }),
  }, scope.name + ' · ' + scope.id)
}
function commit() {
  if (busy.value) return
  const pending = proof.value
  if (!pending && !stopping.value) return
  if (pending && Date.parse(pending.challenge.expiresAt) <= Date.now()) {
    cancel()
    error.value = '确认已过期，请重新申请。'
    return
  }
  const path = !pending ? '/consumers/stop' : '/consumers/deepseek/' + (pending.intent.action === 'grant' ? 'grants' : 'source')
  const body = pending ? { ...pending.intent, challengeId: pending.challenge.challengeId, passphrase: phrase.value } : {}
  cancel()
  void run(async () => {
    try {
      await session.consumerWrite(path, body)
    } catch (cause) {
      signal.throwIfAborted()
      if (cause instanceof TypeError && navigator.onLine) {
        await refresh()
        error.value = '未收到操作结果，已重新读取当前来源和授权。请核对后再操作。'
        return
      }
      return handleConflict(cause)
    }
    await refresh()
    notice.value = '后台状态已刷新。'
  })
}
onMounted(() => {
  load()
  clock = window.setInterval(() => {
    now.value = Date.now()
    if (proof.value && Date.parse(proof.value.challenge.expiresAt) <= now.value) {
      cancel()
      error.value = '确认已过期，请重新申请。'
    }
  }, 1000)
})
onBeforeUnmount(() => {
  controller.abort()
  window.clearInterval(clock)
  cancel()
})
</script>

<template>
  <section class="vault-stack">
    <div class="vault-line">
      <button class="text-button" :disabled="busy" @click="$emit('back')">{{ token ? '返回令牌' : '返回列表' }}</button>
      <strong>DeepSeek 后台摘要</strong>
      <button class="secondary-button" :disabled="busy" @click="load">刷新状态</button>
    </div>
    <template v-if="state">
      <div class="vault-line">
        <strong>来源 · {{ sources[state.source] }}（{{ state.source }}）</strong>
        <button v-if="state.source !== 'Disabled' && !stopping" class="text-button danger" :disabled="busy"
          @click="cancel(); stopping = true">撤销并停用</button>
      </div>
      <div v-if="grant" class="vault-field">
        <strong>库授权 · {{ status }} · 剩余 {{ grant.remaining }} 次</strong>
        <span>{{ grant.workspaceId ? '空间' : '站点' }} · {{ grant.workspaceId || grant.siteId }}</span>
        <span>令牌 {{ grant.itemId }} · 第 {{ grant.version }} 版</span>
        <small>到期时间 {{ displayDate(grant.expiresAt) }}</small>
      </div>
      <p v-else-if="state.source === 'VaultManaged'">暂无授权，后台不会调用模型。</p>
      <small>锁定标签页或会话自然过期不会停用后台。撤销和停用会阻断新调用，尽力取消在途请求并丢弃迟到结果。已外发内容无法撤回。</small>
      <template v-if="stopping">
        <p class="settings-notice">立即撤销所有后台授权并持续关闭 DeepSeek 摘要？本地词法索引继续运行，不会自动切回原有配置。</p>
        <div class="settings-actions">
          <button class="secondary-button" @click="cancel">取消</button>
          <button class="primary-button vault-danger" :disabled="busy" @click="commit">确认停用后台</button>
        </div>
      </template>
      <template v-else-if="!isolated">
        <p>向 DeepSeek 发送正文摘录，用于生成摘要、标签和内容安全判定。正文可能包含手写的个人信息。</p>
        <code>POST https://api.deepseek.com/chat/completions</code>
        <template v-if="token && proof?.intent.action !== 'source'">
          <strong>令牌 · {{ token.title }} · 第 {{ token.version }} 版</strong>
          <p>授权或续签会切换到机密库并替代旧授权。只发送所选空间或站点后续通过安全检查的新版本正文，最多 20,000 字符，不补发旧任务。每次发送或重试均扣一次。</p>
          <small>到期、次数耗尽、令牌换版或删除、显式注销或撤销签发会话后授权失效。恢复条目不会恢复授权，也不会自动回退。</small>
        </template>
        <form v-if="proof" class="vault-stack" autocomplete="off" @submit.prevent="commit">
          <p v-if="proof.intent.action === 'grant'" class="settings-notice">
            {{ proof.scope }} · 授权 {{ proof.intent.durationMinutes }} 分钟，最多 {{ proof.intent.uses }} 次。
          </p>
          <p v-else class="settings-notice">确认切回 Legacy？现有库授权将失效，常规索引将重新使用主机原有配置，不受库授权范围、时间和次数限制。</p>
          <label>重验库口令（确认有效至 {{ displayDate(proof.challenge.expiresAt) }}）
            <input ref="confirmationInput" v-model="phrase" autocomplete="off" type="password" required />
          </label>
          <div class="settings-actions">
            <button class="primary-button" :disabled="busy">{{ proof.intent.action === 'grant' ? '确认授权并切换来源' : '确认切回 Legacy' }}</button>
            <button type="button" class="secondary-button" @click="cancel">取消</button>
          </div>
        </form>
        <template v-else>
          <form v-if="token" class="vault-stack" autocomplete="off" @submit.prevent="authorize">
            <label>授权范围<select v-model="index" required :disabled="busy">
              <option disabled value="">选择一个空间或站点</option>
              <option v-for="(scope, i) in choices" :key="scope.kind + scope.id" :value="i">{{ scope.name }} · {{ scope.id }}</option>
            </select></label>
            <small v-if="!busy && !choices.length">没有可用范围，请检查空间与站点后刷新。</small>
            <div class="vault-line">
              <label>分钟（1–1440）<input v-model.number="minutes" type="number" min="1" max="1440" required :disabled="busy" /></label>
              <label>次数（1–500）<input v-model.number="uses" type="number" min="1" max="500" required :disabled="busy" /></label>
            </div>
            <button class="primary-button" :disabled="busy || index === ''">核对授权</button>
          </form>
          <p v-else>要授权或续签，请从「全部条目」打开 API 令牌，选择「授权后台摘要」。已有授权到期或撤销后不会自动回退。</p>
          <button v-if="state.source !== 'Legacy' && state.legacyConfigured" class="text-button" :disabled="busy"
            @click="prepare({ action: 'source', source: 'Legacy', generation: state.generation })">切回主机原有配置（Legacy）</button>
          <small v-if="state.source === 'Legacy' && state.legacyConfigured">常规索引使用主机配置，不受库授权限制。</small>
          <small v-if="!state.legacyConfigured">主机未配置原有凭据。</small>
        </template>
      </template>
      <p v-else>恢复隔离期间，请保持后台停用。</p>
    </template>
  </section>
</template>
