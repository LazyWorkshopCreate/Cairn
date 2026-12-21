<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { api } from './api'
import { confirmAction } from './dialog'
import UiIcon from './shared/UiIcon.vue'

interface CreatedMcpToken { authorizationId: string; name: string; scopeMode: string; scopes: string[]; token: string; expiresAt: string }
interface Token { id: string; name: string; expiresAt?: string; revoked: boolean; scopes: string[] }
const tokens = ref<Token[]>([])
const selected = ref<Token>()
const loading = ref(false)
const loadError = ref('')
const nameField = ref<HTMLInputElement>()
async function load() {
  loading.value = true
  loadError.value = ''
  try { tokens.value = await api('/v1/auth/mcp-tokens') }
  catch (cause) { loadError.value = cause instanceof Error ? cause.message : '无法载入令牌。' }
  finally { loading.value = false }
}
async function revoke(item: Token) {
  if (!await confirmAction('撤销后使用此令牌的客户端将无法继续连接。', '撤销令牌', true)) return
  error.value = ''
  try {
    await api('/v1/auth/mcp-tokens/' + item.id, { method: 'DELETE' })
    if (createdToken.value?.authorizationId === item.id) dismissCreated()
    if (selected.value?.id === item.id) editToken()
    await load()
  } catch (cause) { error.value = cause instanceof Error ? cause.message : '无法撤销令牌。' }
}
onMounted(() => { void load() })

const emit = defineEmits<{ created: [token: CreatedMcpToken] }>()

const name = ref('')
const scopeMode = ref<'read' | 'read_write'>('read')
const expiresInDays = ref(30)
const creating = ref(false)
const error = ref('')
const createdToken = ref<CreatedMcpToken | null>(null)
const copied = ref(false)
function editToken(item?: Token) {
  selected.value = item
  name.value = item?.name ?? ''
  scopeMode.value = item?.scopes.includes('cairn.write') ? 'read_write' : 'read'
  error.value = ''
  nameField.value?.focus()
}

async function createToken() {
  const trimmed = name.value.trim()
  if (!trimmed) {
    error.value = '请填写令牌名称，便于后续识别和撤销。'
    nameField.value?.focus()
    return
  }
  const days = Math.trunc(Number(expiresInDays.value))
  if (!Number.isFinite(days) || days < 1 || days > 365) {
    error.value = '有效期需在 1 到 365 天之间。'
    return
  }
  creating.value = true
  error.value = ''
  copied.value = false
  try {
    const previous = selected.value
    if (previous && !await confirmAction('签发新令牌后，原令牌会立即撤销。', '轮换令牌', true)) return
    const res = await api<CreatedMcpToken>(previous ? '/v1/auth/mcp-tokens/' + previous.id + '/rotate' : '/v1/auth/mcp-tokens', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        name: trimmed,
        scopeMode: scopeMode.value,
        expiresInDays: days
      })
    })
    createdToken.value = res
    name.value = ''
    selected.value = undefined
    await load()
    emit('created', res)
  } catch (err) {
    error.value = err instanceof Error ? err.message : '创建个人 MCP 令牌失败，请稍后重试。'
  } finally {
    creating.value = false
  }
}

async function copyToken() {
  if (!createdToken.value?.token) return
  error.value = ''
  try {
    await navigator.clipboard.writeText(createdToken.value.token)
    copied.value = true
  } catch {
    copied.value = false
    error.value = '无法复制，请手动选择令牌。'
  }
}

function dismissCreated() {
  createdToken.value = null
  copied.value = false
}
</script>

<template>
  <section class="mcp-token-box" aria-labelledby="mcp-token-create-title">
    <div class="settings-heading">
      <h2 id="mcp-token-create-title">{{ selected ? '轮换令牌 · ' + selected.name : '个人 MCP 访问令牌' }}</h2>
    </div>
    <p class="settings-hint">仅授予客户端需要的权限。令牌签发后只显示一次。</p>
    <form class="mcp-token-form" @submit.prevent="createToken">
      <label>令牌名称
        <input ref="nameField" v-model="name" type="text" maxlength="80" :disabled="creating" placeholder="例如，文档同步" />
      </label>
      <label>权限范围
        <select v-model="scopeMode" :disabled="creating">
          <option value="read">只读 (cairn.read)</option>
          <option value="read_write">读写 (cairn.read + cairn.write)</option>
        </select>
      </label>
      <label>有效期（天）
        <select v-model.number="expiresInDays" :disabled="creating">
          <option v-for="days in [7, 30, 90, 180, 365]" :key="days" :value="days">{{ days }} 天</option>
        </select>
      </label>
      <button type="submit" class="primary-button" :disabled="creating || !name.trim()">
        <UiIcon :name="selected ? 'reload' : 'add'" :size="16" />
        {{ creating ? '签发中…' : selected ? '确认轮换' : '生成个人 MCP 令牌' }}
      </button>
      <button v-if="selected" type="button" class="secondary-button" :disabled="creating" @click="editToken()">取消轮换</button>
    </form>
    <p v-if="error" class="form-error" role="alert">{{ error }}</p>
    <div v-if="createdToken" class="settings-secret">
      <strong role="status">请立即复制并保存你的 MCP 令牌「{{ createdToken.name }}」</strong>
      <p>收起或刷新后无法再次查看完整令牌。有效期至 {{ new Date(createdToken.expiresAt).toLocaleString() }}。</p>
      <input type="text" readonly :value="createdToken.token" aria-label="一次性个人 MCP 令牌" @focus="($event.target as HTMLInputElement).select()" />
      <div class="settings-actions">
        <button type="button" class="secondary-button" @click="copyToken">{{ copied ? '已复制' : '复制令牌' }}</button>
        <button type="button" class="text-button" @click="dismissCreated">我已保存，收起</button>
      </div>
    </div>
    <div v-if="loadError" class="settings-message">
      <p class="form-error" role="alert">{{ loadError }}</p>
      <button type="button" class="secondary-button" @click="load">重试</button>
    </div>
    <p v-else-if="loading" class="settings-message" role="status">正在读取令牌…</p>
    <p v-else-if="!tokens.length" class="settings-message">暂无个人令牌。</p>
    <template v-else>
      <div v-for="item in tokens" :key="item.id" class="settings-row">
        <UiIcon name="key" :size="20" />
        <div class="settings-copy">
          <strong>{{ item.name }}</strong>
          <p>{{ item.scopes.join(' / ') }} · {{ item.revoked ? '已撤销' : item.expiresAt ? new Date(item.expiresAt).toLocaleString() : '长期有效' }}</p>
        </div>
        <div v-if="!item.revoked" class="settings-actions">
          <button type="button" class="secondary-button" :disabled="creating" @click="editToken(item)">轮换</button>
          <button type="button" class="text-button danger" :disabled="creating" @click="revoke(item)">撤销</button>
        </div>
      </div>
    </template>
  </section>
</template>

<style scoped>
.mcp-token-form select { min-width: 0; width: 100%; }
.mcp-token-form label:nth-child(2) { flex-basis: 218px; }
.mcp-token-form label:nth-child(3) { flex: 0 1 104px; }
</style>
