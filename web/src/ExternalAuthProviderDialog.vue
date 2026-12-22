<script setup lang="ts">
import { computed, nextTick, reactive, ref, watch } from 'vue'
import { api, type ExternalAuthProviderDto, type ExternalAuthTestResult } from './api'
import { confirmAction } from './dialog'

type DialogTab = 'credentials' | 'rules' | 'diagnostics'

const props = defineProps<{
  open: boolean
  mode: 'create' | 'edit'
  initialKind: 'google' | 'github' | 'oidc'
  provider: ExternalAuthProviderDto | null
  canonicalOrigin: string
  isLoopbackSession: boolean
  allowLocalLoopbackWithoutLogin: boolean
  hasAnyOtherReadyProvider: boolean
}>()

const emit = defineEmits<{
  close: []
  saved: [provider: ExternalAuthProviderDto]
  'request-bind': [provider: ExternalAuthProviderDto]
}>()

const activeTab = ref<DialogTab>('credentials')
const saving = ref(false)
const testing = ref(false)
const copied = ref('')
const submitError = ref('')
const testResult = ref<ExternalAuthTestResult | null>(null)
const fieldErrors = reactive<Record<string, string>>({})

const draft = reactive({
  kind: 'oidc' as 'google' | 'github' | 'oidc',
  slug: '',
  gitHubAppType: 'classic_oauth_app' as 'classic_oauth_app' | 'github_app',
  displayName: '',
  authority: '',
  clientId: '',
  clientSecret: '',
  scopes: '',
  allowedOwnerSubject: '',
  allowedOwnerEmail: '',
  allowedGoogleHostedDomain: '',
  googleSelectAccount: true,
  gitHubSelectAccount: false,
  displayOrder: 100,
  enabled: false,
})

const isEdit = computed(() => props.mode === 'edit' && Boolean(props.provider?.id))
const originalClientId = computed(() => isEdit.value ? (props.provider?.clientId ?? '') : '')
const clientIdChanged = computed(() => isEdit.value && draft.clientId.trim() !== originalClientId.value)
const secretRequired = computed(() => {
  if (draft.kind === 'google' || draft.kind === 'github') {
    if (!isEdit.value) return true
    if (clientIdChanged.value) return true
    if (props.provider?.secretNeedsReentry) return true
    return !props.provider?.hasSecret
  }
  return clientIdChanged.value && Boolean(props.provider?.hasSecret || props.provider?.secretNeedsReentry)
})

const previewCallbackUri = computed(() => {
  if (isEdit.value && props.provider?.callbackUri) return props.provider.callbackUri
  const slug = draft.kind === 'google' ? 'google' : draft.kind === 'github' ? 'github' : (draft.slug.trim() || '<slug>')
  const path = `/v1/auth/oidc/providers/${slug}/callback`
  return props.canonicalOrigin ? props.canonicalOrigin + path : path
})

const hasPreauth = computed(() =>
  Boolean(draft.allowedOwnerSubject.trim()) || Boolean(draft.allowedOwnerEmail.trim()),
)
const isReadyToEnable = computed(() => Boolean(props.provider?.isBound) || hasPreauth.value)

function clearErrors() {
  submitError.value = ''
  for (const key of Object.keys(fieldErrors)) delete fieldErrors[key]
}

function resetDraft() {
  clearErrors()
  copied.value = ''
  testResult.value = null
  activeTab.value = 'credentials'
  if (props.mode === 'edit' && props.provider) {
    const p = props.provider
    draft.kind = p.kind
    draft.slug = p.slug
    draft.gitHubAppType = p.gitHubAppType ?? 'classic_oauth_app'
    draft.displayName = p.displayName
    draft.authority = p.authority
    draft.clientId = p.clientId
    draft.clientSecret = ''
    draft.scopes = p.scopes
    draft.allowedOwnerSubject = p.allowedOwnerSubject ?? ''
    draft.allowedOwnerEmail = p.allowedOwnerEmail ?? ''
    draft.allowedGoogleHostedDomain = p.allowedGoogleHostedDomain ?? ''
    draft.googleSelectAccount = p.googleSelectAccount
    draft.gitHubSelectAccount = p.gitHubSelectAccount
    draft.displayOrder = p.displayOrder
    draft.enabled = p.enabled
  } else {
    const kind = props.initialKind
    draft.kind = kind
    draft.slug = kind === 'google' ? 'google' : kind === 'github' ? 'github' : ''
    draft.gitHubAppType = 'classic_oauth_app'
    draft.displayName = kind === 'google' ? 'Google' : kind === 'github' ? 'GitHub' : ''
    draft.authority = kind === 'google' ? 'https://accounts.google.com' : kind === 'github' ? 'https://github.com' : ''
    draft.clientId = ''
    draft.clientSecret = ''
    draft.scopes = kind === 'google'
      ? 'openid email profile'
      : kind === 'github'
        ? 'read:user user:email'
        : 'openid profile email'
    draft.allowedOwnerSubject = ''
    draft.allowedOwnerEmail = ''
    draft.allowedGoogleHostedDomain = ''
    draft.googleSelectAccount = kind === 'google'
    draft.gitHubSelectAccount = false
    draft.displayOrder = kind === 'google' ? 10 : kind === 'github' ? 20 : 100
    draft.enabled = false
  }
}

watch(() => [props.open, props.provider?.id, props.initialKind, props.mode], () => {
  if (props.open) resetDraft()
}, { immediate: true })

watch(() => draft.gitHubAppType, next => {
  if (draft.kind !== 'github') return
  if (next === 'github_app') {
    draft.scopes = ''
  } else if (!draft.scopes.trim()) {
    draft.scopes = 'read:user user:email'
  }
})

function validate(): boolean {
  clearErrors()
  const slugPattern = /^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$/
  const reserved = new Set(['google', 'github', 'legacy-env', 'default', 'local', 'oidc', 'bind', 'login', 'callback', 'device-authorize'])

  if (!draft.displayName.trim() || draft.displayName.trim().length > 80) {
    fieldErrors.displayName = '显示名称长度须为 1–80 个字符。'
  }
  if (!isEdit.value && draft.kind === 'oidc') {
    const slug = draft.slug.trim()
    if (!slugPattern.test(slug) || reserved.has(slug)) {
      fieldErrors.slug = 'Slug 须为小写字母、数字与连字符（首尾不能为连字符），且不可使用保留名称。'
    }
    const auth = draft.authority.trim()
    if (!auth) {
      fieldErrors.authority = '请填写 OIDC Authority 地址。'
    }
  }
  if (!draft.clientId.trim() || draft.clientId.trim().length > 256) {
    fieldErrors.clientId = '请填写有效的 ClientId（1–256 个字符）。'
  }
  if (secretRequired.value && !draft.clientSecret.trim()) {
    fieldErrors.clientSecret = clientIdChanged.value
      ? '修改 ClientId 时必须同时重新录入 ClientSecret。'
      : '请填写 ClientSecret。'
  }
  if (draft.kind === 'github' && draft.allowedOwnerSubject.trim() && !/^[1-9][0-9]*$/.test(draft.allowedOwnerSubject.trim())) {
    fieldErrors.allowedOwnerSubject = 'GitHub 用户 ID 必须为正整数。'
  }
  if (draft.enabled && !isReadyToEnable.value) {
    fieldErrors.enabled = '启用前必须先绑定账号或配置预授权规则（Subject 或已验证邮箱）。'
  }

  const keys = Object.keys(fieldErrors)
  if (!keys.length) return true

  const tab1Keys = ['displayName', 'slug', 'authority', 'clientId', 'clientSecret', 'scopes']
  const firstTab1 = keys.find(k => tab1Keys.includes(k))
  const firstInvalidKey = firstTab1 ?? keys[0]
  activeTab.value = firstTab1 ? 'credentials' : 'rules'
  const fieldIdMap: Record<string, string> = {
    displayName: 'ext-display-name',
    slug: 'ext-slug',
    authority: 'ext-authority',
    clientId: 'ext-client-id',
    clientSecret: 'ext-client-secret',
    scopes: 'ext-scopes',
    allowedOwnerSubject: 'ext-allowed-subject',
    enabled: 'ext-enabled',
  }
  const targetId = firstInvalidKey ? fieldIdMap[firstInvalidKey] : undefined
  if (targetId) {
    void nextTick(() => {
      document.getElementById(targetId)?.focus()
    })
  }
  return false
}

function normalizedDisplayOrder(): number {
  const raw = draft.displayOrder as unknown
  if (raw === '' || raw === null || raw === undefined) return 100
  const parsed = Number(raw)
  return Number.isFinite(parsed) && parsed >= 0 ? Math.trunc(parsed) : 100
}

async function save() {
  if (saving.value) return
  if (!validate()) return

  if (draft.enabled && props.isLoopbackSession && !props.allowLocalLoopbackWithoutLogin && !props.hasAnyOtherReadyProvider) {
    const ok = await confirmAction(
      '当前会话为本机回环免登，且未开启「允许本机回环恢复登录」。启用外部登录后本机自动免登将立即关闭，请确认预授权或绑定信息准确无误。',
      '确认首次启用外部登录',
      true,
      '确认保存并启用',
    )
    if (!ok) return
  }

  saving.value = true
  submitError.value = ''
  try {
    const payload = isEdit.value
      ? {
          version: props.provider!.version,
          gitHubAppType: draft.kind === 'github' ? draft.gitHubAppType : null,
          displayName: draft.displayName.trim(),
          clientId: draft.clientId.trim(),
          clientSecret: draft.clientSecret.trim() || null,
          scopes: draft.scopes.trim(),
          allowedOwnerSubject: draft.allowedOwnerSubject.trim() || null,
          allowedOwnerEmail: draft.allowedOwnerEmail.trim() || null,
          allowedGoogleHostedDomain: draft.kind === 'google' ? (draft.allowedGoogleHostedDomain.trim() || null) : null,
          googleSelectAccount: draft.kind === 'google' ? draft.googleSelectAccount : false,
          gitHubSelectAccount: draft.kind === 'github' ? draft.gitHubSelectAccount : false,
          displayOrder: normalizedDisplayOrder(),
          enabled: draft.enabled,
        }
      : {
          kind: draft.kind,
          slug: draft.kind === 'oidc' ? draft.slug.trim() : null,
          gitHubAppType: draft.kind === 'github' ? draft.gitHubAppType : null,
          displayName: draft.displayName.trim(),
          authority: draft.kind === 'oidc' ? draft.authority.trim() : null,
          clientId: draft.clientId.trim(),
          clientSecret: draft.clientSecret.trim() || null,
          scopes: draft.scopes.trim(),
          allowedOwnerSubject: draft.allowedOwnerSubject.trim() || null,
          allowedOwnerEmail: draft.allowedOwnerEmail.trim() || null,
          allowedGoogleHostedDomain: draft.kind === 'google' ? (draft.allowedGoogleHostedDomain.trim() || null) : null,
          googleSelectAccount: draft.kind === 'google' ? draft.googleSelectAccount : false,
          gitHubSelectAccount: draft.kind === 'github' ? draft.gitHubSelectAccount : false,
          displayOrder: normalizedDisplayOrder(),
          enabled: draft.enabled,
        }

    const saved = await api<ExternalAuthProviderDto>(
      isEdit.value
        ? `/v1/auth/external-settings/providers/${props.provider!.id}`
        : '/v1/auth/external-settings/providers',
      {
        method: isEdit.value ? 'PUT' : 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(payload),
      },
    )
    emit('saved', saved)
  } catch (cause) {
    submitError.value = cause instanceof Error ? cause.message : '保存失败。'
  } finally {
    saving.value = false
  }
}

async function runTest() {
  if (!isEdit.value || !props.provider?.id || testing.value) return
  testing.value = true
  submitError.value = ''
  try {
    testResult.value = await api<ExternalAuthTestResult>(
      `/v1/auth/external-settings/providers/${props.provider.id}/test`,
      { method: 'POST' },
    )
  } catch (cause) {
    submitError.value = cause instanceof Error ? cause.message : '连通性测试失败。'
  } finally {
    testing.value = false
  }
}

async function copyCallback() {
  try {
    await navigator.clipboard.writeText(previewCallbackUri.value)
    copied.value = '回调地址已复制。'
  } catch {
    submitError.value = '无法复制回调地址，请手动选择。'
  }
}
</script>

<template>
  <div v-if="open" class="auth-dialog-backdrop" role="presentation" @click.self="emit('close')">
    <section class="auth-dialog" role="dialog" aria-modal="true" :aria-label="isEdit ? '编辑外部登录提供商' : '添加外部登录提供商'">
      <header class="auth-dialog-header">
        <h2>{{ isEdit ? `编辑：${provider?.displayName}` : draft.kind === 'google' ? '添加 Google 登录' : draft.kind === 'github' ? '添加 GitHub 登录' : '添加自定义 OIDC' }}</h2>
        <button type="button" class="text-button" aria-label="关闭" @click="emit('close')">关闭</button>
      </header>

      <div class="auth-dialog-tabs" role="tablist" aria-label="提供商配置分类">
        <button type="button" role="tab" :aria-selected="activeTab === 'credentials'"
          :tabindex="activeTab === 'credentials' ? 0 : -1" @click="activeTab = 'credentials'">基础与凭据</button>
        <button type="button" role="tab" :aria-selected="activeTab === 'rules'"
          :tabindex="activeTab === 'rules' ? 0 : -1" @click="activeTab = 'rules'">授权与绑定规则</button>
        <button type="button" role="tab" :aria-selected="activeTab === 'diagnostics'"
          :tabindex="activeTab === 'diagnostics' ? 0 : -1" @click="activeTab = 'diagnostics'">连通性与诊断</button>
      </div>

      <form class="auth-dialog-body" novalidate @submit.prevent="save">
        <div v-if="activeTab === 'credentials'" class="auth-tab-panel" role="tabpanel">
          <div class="auth-field">
            <label for="ext-display-name">显示名称</label>
            <input id="ext-display-name" v-model="draft.displayName" maxlength="80" required />
            <p v-if="fieldErrors.displayName" class="form-error" role="alert">{{ fieldErrors.displayName }}</p>
          </div>

          <div class="auth-field-row">
            <div class="auth-field">
              <label for="ext-kind">协议类型</label>
              <input id="ext-kind" :value="draft.kind" readonly disabled />
            </div>
            <div class="auth-field">
              <label for="ext-slug">Slug</label>
              <input id="ext-slug" v-model="draft.slug" :readonly="isEdit || draft.kind !== 'oidc'"
                :disabled="isEdit || draft.kind !== 'oidc'" placeholder="例如 authentik" />
              <p v-if="fieldErrors.slug" class="form-error" role="alert">{{ fieldErrors.slug }}</p>
            </div>
          </div>

          <div v-if="draft.kind === 'github'" class="auth-field">
            <label for="ext-gh-type">GitHub 应用类型</label>
            <select id="ext-gh-type" v-model="draft.gitHubAppType">
              <option value="classic_oauth_app">GitHub Classic OAuth App（默认 scope：read:user user:email）</option>
              <option value="github_app">GitHub App User-to-Server（推荐，默认不传 Classic scope）</option>
            </select>
          </div>

          <div class="auth-field">
            <label for="ext-authority">Authority / Issuer</label>
            <input id="ext-authority" v-model="draft.authority" :readonly="isEdit || draft.kind !== 'oidc'"
              :disabled="isEdit || draft.kind !== 'oidc'" placeholder="https://idp.example.com" />
            <p v-if="isEdit" class="auth-help">Kind、Slug 与 Authority 创建后不可修改。</p>
            <p v-if="fieldErrors.authority" class="form-error" role="alert">{{ fieldErrors.authority }}</p>
          </div>

          <div class="auth-field">
            <label for="ext-client-id">ClientId</label>
            <input id="ext-client-id" v-model="draft.clientId" autocomplete="off" required />
            <p v-if="clientIdChanged" class="settings-notice" role="status">检测到 ClientId 已修改，保存时必须同时重新录入新的 ClientSecret。</p>
            <p v-if="fieldErrors.clientId" class="form-error" role="alert">{{ fieldErrors.clientId }}</p>
          </div>

          <div class="auth-field">
            <label for="ext-client-secret">ClientSecret</label>
            <input id="ext-client-secret" v-model="draft.clientSecret" type="password" autocomplete="new-password"
              :placeholder="isEdit && provider?.hasSecret && !clientIdChanged ? '留空保持当前密钥不变' : '请输入 ClientSecret'" />
            <p v-if="isEdit && provider?.secretNeedsReentry" class="form-error" role="alert">当前密钥无法解密，请重新录入后保存。</p>
            <p v-if="fieldErrors.clientSecret" class="form-error" role="alert">{{ fieldErrors.clientSecret }}</p>
          </div>

          <div class="auth-field">
            <label for="ext-scopes">Scopes</label>
            <input id="ext-scopes" v-model="draft.scopes"
              :placeholder="draft.kind === 'github' && draft.gitHubAppType === 'github_app' ? 'GitHub App 可留空' : 'openid profile email'" />
          </div>

          <div class="auth-field">
            <label for="ext-callback-uri">规范回调地址（只读）</label>
            <div class="auth-copy-row">
              <input id="ext-callback-uri" :value="previewCallbackUri" readonly @focus="($event.target as HTMLInputElement).select()" />
              <button type="button" class="secondary-button" @click="copyCallback">复制</button>
            </div>
            <p v-if="copied" class="auth-help" role="status">{{ copied }}</p>
          </div>

          <details v-if="draft.kind === 'google'" class="auth-guide">
            <summary>Google Cloud Console 创建指引</summary>
            <ol>
              <li>创建 OAuth 客户端 ID（应用类型选择「Web 应用」）。</li>
              <li>在「已获授权的重定向 URI」中填入上方规范回调地址。</li>
              <li>将生成的客户端 ID 与客户端密钥填回本弹窗。</li>
            </ol>
          </details>
          <details v-else-if="draft.kind === 'github'" class="auth-guide">
            <summary>GitHub 控制台创建指引（Classic OAuth App vs GitHub App）</summary>
            <p><strong>推荐 GitHub App：</strong>细粒度账户权限（开启 Email addresses 只读），支持最多 10 条回调地址。</p>
            <p><strong>兼容 Classic OAuth App：</strong>每个应用仅支持 1 条回调地址，Cairn 的服务端 BFF 架构已将 Web/桌面/CLI 统一收敛至上方同一条回调 URI。</p>
          </details>
        </div>

        <div v-else-if="activeTab === 'rules'" class="auth-tab-panel" role="tabpanel">
          <div class="auth-check-field">
            <label>
              <input id="ext-enabled" v-model="draft.enabled" type="checkbox" />
              <span>启用此登录提供商</span>
            </label>
            <p class="auth-help">未绑定且未配置预授权规则时不可启用。可先保持关闭并保存，再执行连通性测试与主动绑定。</p>
            <p v-if="fieldErrors.enabled" class="form-error" role="alert">{{ fieldErrors.enabled }}</p>
          </div>

          <div v-if="draft.kind === 'google'" class="auth-check-field">
            <label>
              <input v-model="draft.googleSelectAccount" type="checkbox" />
              <span>登录时始终显示账号选择器（prompt=select_account）</span>
            </label>
          </div>
          <div v-if="draft.kind === 'github'" class="auth-check-field">
            <label>
              <input v-model="draft.gitHubSelectAccount" type="checkbox" />
              <span>尝试提示选择账号（prompt=select_account）</span>
            </label>
          </div>

          <div class="auth-field">
            <label for="ext-allowed-subject">预授权 Subject（可选）</label>
            <input id="ext-allowed-subject" v-model="draft.allowedOwnerSubject"
              :placeholder="draft.kind === 'github' ? 'GitHub 不可变数字用户 ID' : 'IdP 返回的 sub'" />
            <p v-if="fieldErrors.allowedOwnerSubject" class="form-error" role="alert">{{ fieldErrors.allowedOwnerSubject }}</p>
          </div>

          <div class="auth-field">
            <label for="ext-allowed-email">预授权已验证邮箱（可选）</label>
            <input id="ext-allowed-email" v-model="draft.allowedOwnerEmail" type="email" placeholder="owner@gmail.com" />
          </div>

          <div v-if="draft.kind === 'google'" class="auth-field">
            <label for="ext-allowed-hd">Google Workspace 托管域名（hd，可选）</label>
            <input id="ext-allowed-hd" v-model="draft.allowedGoogleHostedDomain" placeholder="example.com" />
            <p class="auth-help">Google 仅凭邮箱首绑时，仅接受 @gmail.com/@googlemail.com 或与 hd 精确匹配的 Google Workspace 域名。</p>
          </div>

          <div class="auth-field">
            <label for="ext-order">显示排序权重</label>
            <input id="ext-order" v-model.number="draft.displayOrder" type="number" min="0" max="9999" />
          </div>
        </div>

        <div v-else class="auth-tab-panel" role="tabpanel">
          <p class="settings-notice">请先保存配置（可暂不启用），保存后再执行连通性测试与主动绑定。</p>
          <div class="auth-diag-row">
            <span><strong>Issuer：</strong>{{ draft.authority || '未填写' }}</span>
            <span><strong>回调地址：</strong>{{ previewCallbackUri }}</span>
            <span v-if="isEdit && provider?.binding">
              <strong>当前绑定：</strong>{{ provider.binding.externalLogin ? `@${provider.binding.externalLogin} (#${provider.binding.subject})` : (provider.binding.externalEmail || provider.binding.subject) }}
            </span>
          </div>
          <div v-if="isEdit && provider?.id" class="auth-diag-actions">
            <button type="button" class="secondary-button" :disabled="testing" @click="runTest">
              {{ testing ? '测试中…' : '测试连通性' }}
            </button>
            <button v-if="!provider.isBound" type="button" class="secondary-button" @click="emit('request-bind', provider)">
              绑定当前账号
            </button>
          </div>
          <div v-if="testResult" class="auth-test-result" role="status">
            <p><strong>{{ testResult.ok ? '测试通过' : '测试未通过' }}</strong>（{{ testResult.durationMs }} ms）</p>
            <ul>
              <li v-for="chk in testResult.checks" :key="chk.name">
                {{ chk.ok ? '通过' : '失败' }} · {{ chk.detail }}
              </li>
            </ul>
            <p v-for="warn in testResult.warnings" :key="warn" class="settings-notice">{{ warn }}</p>
          </div>
        </div>

        <p v-if="submitError" class="form-error" role="alert">{{ submitError }}</p>

        <footer class="auth-dialog-footer">
          <button type="button" class="secondary-button" @click="emit('close')">取消</button>
          <button type="submit" class="primary-button" :disabled="saving">{{ saving ? '保存中…' : '保存' }}</button>
        </footer>
      </form>
    </section>
  </div>
</template>

<style scoped>
.auth-dialog-backdrop {
  position: fixed;
  inset: 0;
  z-index: 60;
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 16px;
  background: rgba(16, 24, 24, 0.45);
}
.auth-dialog {
  width: min(620px, 100%);
  max-height: min(90dvh, 760px);
  display: flex;
  flex-direction: column;
  background: var(--surface);
  border: 1px solid var(--line);
  border-radius: 10px;
  overflow: hidden;
}
.auth-dialog-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 14px 20px;
  border-bottom: 1px solid var(--line);
}
.auth-dialog-header h2 { margin: 0; font-size: 16px; color: var(--ink); }
.auth-dialog-tabs {
  display: flex;
  gap: 4px;
  padding: 8px 20px 0;
  border-bottom: 1px solid var(--line);
  overflow-x: auto;
}
.auth-dialog-tabs button {
  border: 0;
  background: transparent;
  padding: 8px 12px;
  font-size: 13px;
  color: var(--ink-2);
  border-bottom: 2px solid transparent;
  cursor: pointer;
  white-space: nowrap;
}
.auth-dialog-tabs [aria-selected=true] {
  color: var(--accent);
  border-bottom-color: var(--accent);
  font-weight: 600;
}
.auth-dialog-body {
  display: flex;
  flex-direction: column;
  min-height: 0;
  flex: 1;
}
.auth-tab-panel {
  overflow-y: auto;
  padding: 18px 20px;
  display: grid;
  gap: 14px;
}
.auth-field { display: grid; gap: 6px; }
.auth-field-row { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 12px; }
.auth-check-field label { display: flex; align-items: center; gap: 8px; }
.auth-check-field input[type=checkbox] { width: auto; }
.auth-copy-row { display: flex; gap: 8px; align-items: center; }
.auth-help { margin: 0; font-size: 12px; color: var(--muted); }
.auth-guide { border: 1px solid var(--line); border-radius: 6px; padding: 10px 12px; font-size: 13px; }
.auth-guide summary { cursor: pointer; font-weight: 600; color: var(--accent); }
.auth-guide ol { margin: 8px 0 0; padding-left: 18px; display: grid; gap: 4px; }
.auth-diag-row { display: grid; gap: 6px; font-size: 13px; overflow-wrap: anywhere; }
.auth-diag-actions { display: flex; gap: 8px; flex-wrap: wrap; }
.auth-test-result { border: 1px solid var(--line); border-radius: 6px; padding: 12px; font-size: 13px; display: grid; gap: 6px; }
.auth-test-result ul { margin: 0; padding-left: 18px; display: grid; gap: 4px; }
.auth-dialog-footer {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
  padding: 12px 20px;
  border-top: 1px solid var(--line);
  background: var(--surface);
}
@media (max-width: 520px) {
  .auth-field-row { grid-template-columns: minmax(0, 1fr); }
}
</style>
