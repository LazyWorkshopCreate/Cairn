<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { api } from './api'
import { confirmAction } from './dialog'

interface CreatedMcpToken { authorizationId: string; name: string; scopeMode: string; scopes: string[]; token: string; expiresAt: string }
interface Token { id: string; name: string; expiresAt?: string; revoked: boolean; scopes: string[] }
const tokens = ref<Token[]>([])
const selected = ref<Token>()
async function load() {
  try { tokens.value = await api('/v1/auth/mcp-tokens') }
  catch (cause) { error.value = cause instanceof Error ? cause.message : '无法载入令牌。' }
}
async function revoke(item: Token) {
  if (!await confirmAction('撤销后使用此令牌的客户端将无法继续连接。', '撤销令牌', true)) return
  try {
    await api('/v1/auth/mcp-tokens/' + item.id, { method: 'DELETE' })
    if (createdToken.value?.authorizationId === item.id) dismissCreated()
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

async function createToken() {
  const trimmed = name.value.trim()
  if (!trimmed) {
    error.value = '请填写令牌名称，便于后续识别和撤销。'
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
  try {
    await navigator.clipboard.writeText(createdToken.value.token)
    copied.value = true
  } catch {
    copied.value = false
  }
}

function dismissCreated() {
  createdToken.value = null
  copied.value = false
}
</script>

<template>
  <section class="mcp-token-box" aria-labelledby="mcp-token-create-title">
    <div class="mcp-token-header">
      <div>
        <h3 id="mcp-token-create-title">个人 MCP 访问令牌</h3>

      </div>
    </div>

    <form class="mcp-token-form" @submit.prevent="createToken">
      <label>
        <span>令牌名称</span>
        <input
          v-model="name"
          type="text"
          maxlength="80"
          :disabled="creating"
          placeholder="例如：Cursor 只读 / CI 文档同步"
        />
      </label>
      <label>
        <span>权限范围</span>
        <select v-model="scopeMode" :disabled="creating">
          <option value="read">仅只读 (cairn.read)</option>
          <option value="read_write">读写 (cairn.read + cairn.write)</option>
        </select>
      </label>
      <label>
        <span>有效期（天）</span>
        <select v-model.number="expiresInDays" :disabled="creating">
          <option :value="7">7 天</option>
          <option :value="30">30 天</option>
          <option :value="90">90 天</option>
          <option :value="180">180 天</option>
          <option :value="365">365 天</option>
        </select>
      </label>
      <button type="submit" class="primary-button" :disabled="creating || !name.trim()">
        {{ creating ? '签发中...' : selected ? '确认轮换' : '生成个人 MCP 令牌' }}
      </button>
    </form>

    <button v-if="selected" type="button" class="secondary-button" @click="selected = undefined; name = ''">取消轮换</button>
    <div v-for="item in tokens" :key="item.id" class="settings-row">
      <span>{{ item.name }} · {{ item.scopes.join(' / ') }} · {{ item.revoked ? '已撤销' : item.expiresAt ? new Date(item.expiresAt).toLocaleString() : '' }}</span>
      <button v-if="!item.revoked" type="button" class="text-button" :disabled="creating"
        @click="selected = item; name = item.name; scopeMode = item.scopes.includes('cairn.write') ? 'read_write' : 'read'">轮换</button>
      <button v-if="!item.revoked" type="button" class="text-button danger" :disabled="creating" @click="revoke(item)">撤销</button>
    </div>
    <p v-if="error" class="form-error" role="alert">{{ error }}</p>

    <div v-if="createdToken" class="mcp-token-secret" role="status">
      <div class="mcp-token-secret-head">
        <strong>请立即复制并保存你的 MCP 令牌「{{ createdToken.name }}」</strong>
        <button type="button" class="secondary-button" @click="dismissCreated">我已保存，收起</button>
      </div>
      <p class="form-hint">
        出于安全原因，该明文令牌<strong>仅此展示一次</strong>；刷新或关闭后将无法再次查看完整令牌，仅可在下方列表中撤销。有效期至 {{ new Date(createdToken.expiresAt).toLocaleString() }}。
      </p>
      <div class="mcp-token-value-row">
        <input type="text" readonly :value="createdToken.token" aria-label="一次性个人 MCP 令牌" @focus="($event.target as HTMLInputElement).select()" />
        <button type="button" class="secondary-button" @click="copyToken">
          {{ copied ? '已复制' : '复制令牌' }}
        </button>
      </div>
    </div>
  </section>
</template>

<style scoped>
.mcp-token-box {
  margin-top: 16px;
  padding: 14px 16px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: #f9fbfa;
}

.mcp-token-header h3 {
  margin: 0 0 4px;
  font-size: 14px;
}

.mcp-token-header .form-hint {
  margin: 0;
}

.mcp-token-form {
  display: grid;
  grid-template-columns: minmax(180px, 1.4fr) minmax(170px, 1fr) 140px auto;
  align-items: end;
  gap: 8px;
  margin-top: 12px;
}

.mcp-token-form label {
  display: grid;
  gap: 4px;
  margin: 0;
  color: #465a54;
  font-size: var(--ctrl-meta-font, 11px);
}

.mcp-token-form input {
  display: block;
  width: 100%;
  min-height: var(--ctrl-h, 32px);
  height: var(--ctrl-h, 32px);
  margin-top: 0;
  padding: 5px 8px;
  font-size: var(--ctrl-font, 12px);
}

.mcp-token-form select {
  width: 100%;
  min-height: var(--ctrl-h, 32px);
  height: var(--ctrl-h, 32px);
  margin-top: 0;
  padding: 0 26px 0 9px;
  font-size: var(--ctrl-font, 12px);
}

.mcp-token-form button {
  min-height: var(--ctrl-h, 32px);
  height: auto;
  padding: 5px 14px;
  font-size: var(--ctrl-font, 12px);
}

.mcp-token-secret-head button,
.mcp-token-value-row button {
  min-height: var(--ctrl-h, 32px);
  height: auto;
  font-size: var(--ctrl-font, 12px);
}

.mcp-token-secret {
  margin-top: 12px;
  padding: 12px 14px;
  border: 1px solid #9ad3c5;
  border-radius: 8px;
  background: #edf8f4;
}

.mcp-token-secret-head {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
}

.mcp-token-secret .form-hint {
  margin: 6px 0 8px;
}

.mcp-token-value-row {
  display: flex;
  gap: 8px;
}

.mcp-token-value-row input {
  flex: 1;
  min-width: 0;
  min-height: var(--ctrl-h, 32px);
  font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
  font-size: var(--ctrl-font, 12px);
  padding: 6px 10px;
  margin-top: 0;
}

[data-layout="compact"] .mcp-token-form {
  grid-template-columns: 1fr;
}

[data-layout="compact"] .mcp-token-value-row {
  flex-direction: column;
}

[data-layout="compact"] .mcp-token-form button,
[data-layout="compact"] .mcp-token-secret-head button,
[data-layout="compact"] .mcp-token-value-row button {
  width: 100%;
  min-height: var(--tap-primary, 48px);
}

@media (max-width: 720px) {
  .mcp-token-form {
    grid-template-columns: 1fr;
  }

  .mcp-token-value-row {
    flex-direction: column;
  }
}
</style>
