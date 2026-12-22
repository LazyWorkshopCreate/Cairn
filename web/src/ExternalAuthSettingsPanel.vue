<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { api, ApiError, type ExternalAuthProviderDto, type ExternalAuthSettingsResponse, type OwnerExternalIdentityDto } from './api'
import { confirmAction } from './dialog'
import { externalAuthErrorText, externalAuthIcon } from './ExternalAuthIcons'
import ExternalAuthProviderDialog from './ExternalAuthProviderDialog.vue'

const props = defineProps<{
  bindStatus?: string | null
  bindError?: string | null
  isLoopbackSession?: boolean
  currentSessionIdentityId?: string | null
}>()

const emit = defineEmits<{
  'bind-handled': []
  logout: []
}>()

const loading = ref(true)
const busy = ref(false)
const error = ref('')
const notice = ref('')
const settings = ref<ExternalAuthSettingsResponse | null>(null)
const dialogOpen = ref(false)
const dialogMode = ref<'create' | 'edit'>('create')
const dialogKind = ref<'google' | 'github' | 'oidc'>('google')
const editingProvider = ref<ExternalAuthProviderDto | null>(null)
const unbinding = ref<OwnerExternalIdentityDto | null>(null)
const revokeSessionsOnUnbind = ref(false)
const deletingProvider = ref<ExternalAuthProviderDto | null>(null)
const deleteBindingWithProvider = ref(false)
const canonicalOriginLink = ref<string | null>(null)

function safeCanonicalSettingsUrl(raw?: string): string | null {
  if (!raw) return null
  try {
    const parsed = new URL(raw)
    if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') return null
    return `${parsed.origin}/settings?tab=auth`
  } catch {
    return null
  }
}

const needsReentryProviders = computed(() =>
  settings.value?.providers.filter(p => p.secretNeedsReentry) ?? [],
)
const dbDisabled = computed(() => Boolean(settings.value?.disableDbExternalAuth))
const existingGoogle = computed(() => settings.value?.providers.find(p => p.kind === 'google' && !p.hostManaged) ?? null)
const existingGitHub = computed(() => settings.value?.providers.find(p => p.kind === 'github' && !p.hostManaged) ?? null)
const hasAnyOtherReadyProvider = computed(() =>
  (settings.value?.providers.filter(p => p.enabled && p.readyToEnable && !p.secretNeedsReentry).length ?? 0) > 0,
)

async function load(): Promise<boolean> {
  loading.value = true
  error.value = ''
  try {
    settings.value = await api<ExternalAuthSettingsResponse>('/v1/auth/external-settings')
    return true
  } catch (cause) {
    if (cause instanceof ApiError && cause.status === 401) {
      emit('logout')
      return false
    }
    error.value = cause instanceof Error ? cause.message : '无法读取登录与认证设置。'
    return false
  } finally {
    loading.value = false
  }
}

async function handleBindQuery() {
  if (props.bindError) {
    error.value = externalAuthErrorText(props.bindError) || `绑定失败：${props.bindError}`
    emit('bind-handled')
    return
  }
  if (props.bindStatus === 'pending') {
    busy.value = true
    error.value = ''
    try {
      await api('/v1/auth/external-settings/bind/complete', { method: 'POST' })
      notice.value = '外部身份绑定已完成。'
      await load()
    } catch (cause) {
      error.value = cause instanceof Error ? cause.message : '完成绑定失败。'
    } finally {
      busy.value = false
      emit('bind-handled')
    }
  }
}

onMounted(async () => {
  await load()
  await handleBindQuery()
})

async function toggleLoopbackRecovery() {
  if (!settings.value || dbDisabled.value || settings.value.hostManagedPolicy || settings.value.loopbackRequirePairing || busy.value) return
  const next = !settings.value.allowLocalLoopbackWithoutLogin
  busy.value = true
  error.value = ''
  try {
    settings.value = await api<ExternalAuthSettingsResponse>('/v1/auth/external-settings/policy', {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ allowLocalLoopbackWithoutLogin: next }),
    })
  } catch (cause) {
    error.value = cause instanceof Error ? cause.message : '更新策略失败。'
  } finally {
    busy.value = false
  }
}

function openCreate(kind: 'google' | 'github' | 'oidc') {
  if (kind === 'google' && existingGoogle.value) return openEdit(existingGoogle.value)
  if (kind === 'github' && existingGitHub.value) return openEdit(existingGitHub.value)
  dialogMode.value = 'create'
  dialogKind.value = kind
  editingProvider.value = null
  dialogOpen.value = true
}

function openEdit(provider: ExternalAuthProviderDto) {
  dialogMode.value = 'edit'
  dialogKind.value = provider.kind
  editingProvider.value = provider
  dialogOpen.value = true
}

async function onSaved() {
  dialogOpen.value = false
  notice.value = '提供商配置已保存。'
  await load()
}

async function startBind(provider: ExternalAuthProviderDto) {
  if (!provider.id || provider.secretNeedsReentry || busy.value) return
  busy.value = true
  error.value = ''
  canonicalOriginLink.value = null
  try {
    const res = await api<{ authorizeUrl: string }>(
      `/v1/auth/external-settings/providers/${provider.id}/bind/start`,
      { method: 'POST' },
    )
    location.assign(res.authorizeUrl)
  } catch (cause) {
    if (cause instanceof ApiError && cause.error === 'canonical_origin_required') {
      canonicalOriginLink.value = safeCanonicalSettingsUrl(cause.canonicalOrigin)
    }
    error.value = cause instanceof Error ? cause.message : '发起绑定失败。'
  } finally {
    busy.value = false
  }
}

async function testProvider(provider: ExternalAuthProviderDto) {
  if (!provider.id || busy.value) return
  busy.value = true
  error.value = ''
  notice.value = ''
  try {
    const result = await api<{ ok: boolean; durationMs: number; warnings: string[] }>(
      `/v1/auth/external-settings/providers/${provider.id}/test`,
      { method: 'POST' },
    )
    notice.value = result.ok
      ? `${provider.displayName} 连通性测试通过（${result.durationMs} ms）。${result.warnings[0] ?? ''}`
      : `${provider.displayName} 连通性测试未通过，请打开编辑弹窗查看详情。`
  } catch (cause) {
    error.value = cause instanceof Error ? cause.message : '连通性测试失败。'
  } finally {
    busy.value = false
  }
}

function requestDeleteProvider(provider: ExternalAuthProviderDto) {
  if (!provider.id || provider.hostManaged || busy.value) return
  deletingProvider.value = provider
  deleteBindingWithProvider.value = false
}

async function confirmDeleteProvider() {
  const provider = deletingProvider.value
  if (!provider?.id || provider.hostManaged || busy.value) return
  busy.value = true
  error.value = ''
  try {
    const extra = deleteBindingWithProvider.value ? '&deleteBinding=true' : ''
    await api(`/v1/auth/external-settings/providers/${provider.id}?version=${provider.version}${extra}`, {
      method: 'DELETE',
    })
    deletingProvider.value = null
    notice.value = '提供商已删除。'
    await load()
  } catch (cause) {
    error.value = cause instanceof Error ? cause.message : '删除提供商失败。'
  } finally {
    busy.value = false
  }
}

function openUnbind(binding: OwnerExternalIdentityDto) {
  unbinding.value = binding
  revokeSessionsOnUnbind.value = false
}

async function confirmUnbind() {
  const target = unbinding.value
  if (!target || target.originKind === 'host_managed' || busy.value) return
  const isLast = (settings.value?.bindings.length ?? 0) <= 1
  if (isLast && !await confirmAction(
    '这是最后一个已绑定的外部身份，解绑后将清空对应预授权规则并停用该提供商。请确认仍可通过配对链接或本机恢复登录。',
    '解绑最后外部身份',
    true,
    '确认解绑',
  )) return

  const revokingCurrent = revokeSessionsOnUnbind.value
    && Boolean(props.currentSessionIdentityId)
    && props.currentSessionIdentityId === target.id

  busy.value = true
  error.value = ''
  try {
    const query = revokeSessionsOnUnbind.value ? '?revokeSessions=true' : ''
    await api(`/v1/auth/external-settings/bindings/${target.id}${query}`, { method: 'DELETE' })
    unbinding.value = null
    if (revokingCurrent) {
      emit('logout')
      return
    }
    notice.value = '外部身份已解绑。'
    await load()
  } catch (cause) {
    error.value = cause instanceof Error ? cause.message : '解绑失败。'
  } finally {
    busy.value = false
  }
}

function bindingSummary(b: OwnerExternalIdentityDto) {
  if (b.providerKind === 'github') {
    return b.externalLogin ? `@${b.externalLogin} (#${b.subject})` : `#${b.subject}`
  }
  return b.externalEmail || b.displayName || b.subject
}
</script>

<template>
  <div class="external-auth-settings">
    <p v-if="loading" class="settings-message" role="status">正在读取登录与认证设置…</p>
    <template v-else-if="settings">
      <div v-if="dbDisabled" class="settings-notice auth-reentry-banner" role="alert">
        <strong>已启用应急开关 CAIRN_DISABLE_DB_EXTERNAL_AUTH=true。</strong>
        <p>数据库外部认证提供商与绑定操作当前处于只读/禁用状态，请移除环境变量并重启服务后再进行管理修改。</p>
      </div>
      <div v-if="needsReentryProviders.length" class="settings-notice auth-reentry-banner" role="alert">
        <strong>有 {{ needsReentryProviders.length }} 个登录提供商的密钥需要重新录入。</strong>
        <p>密钥环已变更（例如执行了 --revoke-all-sessions 恢复）。在重新录入前这些登录按钮已自动隐藏，且不会退回本机自动免登。</p>
      </div>

      <section class="settings-pane">
        <div class="settings-heading">
          <h2>全局策略</h2>
          <span class="settings-badge" :class="{ active: settings.publicOriginIsHttps }">
            {{ settings.publicOriginIsHttps ? 'HTTPS 规范域名' : '本地 / HTTP 域名' }}
          </span>
        </div>
        <div class="settings-row">
          <div class="settings-copy">
            <strong>规范管理域名（CanonicalOrigin）</strong>
            <p>{{ settings.canonicalOrigin || '未配置（仅本地验证回环）' }} · 出站代理：{{ settings.outboundProxyConfigured ? '已通过服务端环境变量启用' : '未启用' }}</p>
          </div>
        </div>
        <div class="settings-row">
          <div class="settings-copy">
            <strong>启用本机直连回环恢复登录</strong>
            <p v-if="settings.loopbackRequirePairing">已被 CAIRN_LOOPBACK_REQUIRE_PAIRING=true 硬覆盖禁用。</p>
            <p v-else-if="settings.hostManagedPolicy">由服务端环境变量托管（只读）。</p>
            <p v-else>启用外部登录后默认关闭本机自动免登；开启此开关仅允许直连本机浏览器手动点击「使用本机恢复登录」。</p>
          </div>
          <button type="button" role="switch" aria-label="启用本机直连回环恢复登录"
            :aria-checked="settings.allowLocalLoopbackWithoutLogin"
            class="secondary-button"
            :disabled="busy || dbDisabled || settings.hostManagedPolicy || settings.loopbackRequirePairing"
            @click="toggleLoopbackRecovery">
            {{ settings.allowLocalLoopbackWithoutLogin ? '已允许恢复' : '已关闭恢复' }}
          </button>
        </div>
      </section>

      <section class="settings-pane">
        <div class="settings-heading">
          <h2>外部登录提供商</h2>
          <div class="settings-actions">
            <button type="button" class="secondary-button" :disabled="busy || dbDisabled" @click="openCreate('google')">
              {{ existingGoogle ? '编辑 Google' : '添加 Google 登录' }}
            </button>
            <button type="button" class="secondary-button" :disabled="busy || dbDisabled" @click="openCreate('github')">
              {{ existingGitHub ? '编辑 GitHub' : '添加 GitHub 登录' }}
            </button>
            <button type="button" class="primary-button" :disabled="busy || dbDisabled" @click="openCreate('oidc')">添加自定义 OIDC</button>
          </div>
        </div>

        <p v-if="!settings.providers.length" class="settings-message">尚未配置任何外部登录提供商。</p>
        <div v-for="item in settings.providers" :key="item.slug" class="settings-row auth-provider-row">
          <svg class="auth-provider-icon" width="20" height="20" :viewBox="externalAuthIcon(item.kind).viewBox"
            fill="currentColor" aria-hidden="true" focusable="false">
            <path v-for="(d, idx) in externalAuthIcon(item.kind).paths" :key="idx" :d="d" />
          </svg>
          <div class="settings-copy">
            <div class="auth-provider-title">
              <strong>{{ item.displayName }}</strong>
              <span class="settings-badge" :class="{ active: item.enabled && !item.secretNeedsReentry }">
                {{ item.secretNeedsReentry ? '密钥待重录' : item.hostManaged ? '宿主托管' : item.enabled ? '已启用' : '未启用' }}
              </span>
            </div>
            <p>{{ item.kind }} · {{ item.slug }} · {{ item.binding ? `已绑定：${bindingSummary(item.binding)}` : '未绑定' }}</p>
          </div>
          <div v-if="!item.hostManaged" class="settings-actions">
            <button type="button" class="text-button" :disabled="busy || dbDisabled" @click="testProvider(item)">测试</button>
            <button v-if="!item.isBound" type="button" class="text-button" :disabled="busy || dbDisabled || item.secretNeedsReentry" @click="startBind(item)">绑定账号</button>
            <button v-if="item.binding && item.binding.originKind !== 'host_managed'" type="button"
              class="text-button danger" :disabled="busy || dbDisabled" @click="openUnbind(item.binding)">解绑…</button>
            <button type="button" class="secondary-button" :disabled="busy || dbDisabled" @click="openEdit(item)">编辑</button>
            <button type="button" class="text-button danger" :disabled="busy || dbDisabled" @click="requestDeleteProvider(item)">删除</button>
          </div>
        </div>
      </section>

      <section v-if="deletingProvider" class="settings-pane auth-unbind-box" role="region" aria-label="确认删除登录提供商">
        <h3>删除登录提供商：{{ deletingProvider.displayName }}</h3>
        <p>删除后该提供商将从登录入口移除。</p>
        <label v-if="deletingProvider.binding && deletingProvider.binding.originKind === 'database'" class="auth-unbind-check">
          <input v-model="deleteBindingWithProvider" type="checkbox" />
          <span>同时删除已绑定的外部身份（{{ bindingSummary(deletingProvider.binding) }}）</span>
        </label>
        <div class="settings-actions">
          <button type="button" class="secondary-button" @click="deletingProvider = null">取消</button>
          <button type="button" class="primary-button" :disabled="busy" @click="confirmDeleteProvider">确认删除</button>
        </div>
      </section>

      <section v-if="unbinding" class="settings-pane auth-unbind-box" role="region" aria-label="确认解绑外部身份">
        <h3>解绑外部身份：{{ bindingSummary(unbinding) }}</h3>
        <p>解绑后将清空对应提供商的预授权规则并将其置为未启用。</p>
        <label class="auth-unbind-check">
          <input v-model="revokeSessionsOnUnbind" type="checkbox" />
          <span>同时撤销使用此提供商登录的浏览器会话</span>
        </label>
        <div class="settings-actions">
          <button type="button" class="secondary-button" @click="unbinding = null">取消</button>
          <button type="button" class="primary-button" :disabled="busy" @click="confirmUnbind">确认解绑</button>
        </div>
      </section>
    </template>

    <p v-if="notice" class="settings-notice" role="status">{{ notice }}</p>
    <p v-if="error" class="form-error" role="alert">
      {{ error }}
      <a v-if="canonicalOriginLink" :href="canonicalOriginLink" class="auth-canonical-link">前往规范管理域名继续绑定</a>
    </p>

    <ExternalAuthProviderDialog
      :open="dialogOpen"
      :mode="dialogMode"
      :initial-kind="dialogKind"
      :provider="editingProvider"
      :canonical-origin="settings?.canonicalOrigin ?? ''"
      :is-loopback-session="Boolean(isLoopbackSession)"
      :allow-local-loopback-without-login="Boolean(settings?.allowLocalLoopbackWithoutLogin)"
      :has-any-other-ready-provider="hasAnyOtherReadyProvider"
      @close="dialogOpen = false"
      @saved="onSaved"
      @request-bind="startBind"
    />
  </div>
</template>

<style scoped>
.external-auth-settings { display: grid; gap: 8px; }
.auth-reentry-banner { margin-top: 16px; display: grid; gap: 4px; border: 1px solid #d4a72c; }
.auth-provider-icon { flex: none; color: var(--ink-2); }
.auth-provider-title { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.auth-unbind-box { border: 1px solid var(--line); border-radius: 8px; padding: 16px; display: grid; gap: 10px; }
.auth-unbind-check { display: flex; align-items: center; gap: 8px; }
.auth-unbind-check input[type=checkbox] { width: auto; }
</style>
