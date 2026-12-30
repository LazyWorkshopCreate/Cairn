<script setup lang="ts">
import { computed, nextTick, reactive, ref, watch } from 'vue'
import { ElDialog } from 'element-plus'
import { ApiError, api } from './api'
import { errorText } from './desktop/errors'
import { sessionStatus } from './desktop/session'
import { layoutState } from './mobile/layout'
import { isDesktopShell, resolveServerUrl } from './platform'
import { moveTabFocus } from './shared/formValidation'
import type { ShareLinkRecord } from './shared/shareTypes'

type EditTab = 'basic' | 'security'
type ExpiryMode = 'keep' | 'set_duration' | 'never'
type AccessCodeMode = 'keep' | 'set' | 'clear'
type ErrorField = 'label' | 'durationHours' | 'accessCode'

const props = defineProps<{
  open: boolean
  link: ShareLinkRecord | null
  workspaceName?: string | null
}>()

const emit = defineEmits<{
  close: []
  updated: [link: ShareLinkRecord]
}>()

const isCompact = computed(() => layoutState.level === 'compact')
const desktop = isDesktopShell()
const desktopServerOrigin = ref('')
const activeTab = ref<EditTab>('basic')
const tabKeys = ['basic', 'security'] as const
const tabs: { id: EditTab; label: string }[] = [
  { id: 'basic', label: '基本信息' },
  { id: 'security', label: '访问与有效期' },
]

const busy = ref(false)
const error = ref('')
const labelError = ref('')
const durationError = ref('')
const accessCodeError = ref('')
const labelInput = ref<HTMLInputElement | null>(null)
const durationInput = ref<HTMLInputElement | null>(null)
const accessCodeInput = ref<HTMLInputElement | null>(null)

const draft = reactive({
  label: '',
  expiryMode: 'keep' as ExpiryMode,
  durationHours: '168',
  accessCodeMode: 'keep' as AccessCodeMode,
  accessCode: '',
})

const scopeLabel = computed(() => {
  const link = props.link
  if (!link) return ''
  if (link.scope === 'workspace') return '整个知识空间'
  if (link.scope === 'subtree') return '当前页面和子页面'
  return link.includeSubpages ? '包含子页面' : '仅当前页面'
})

const displayWorkspace = computed(() => props.link?.workspaceName || props.workspaceName || '当前知识空间')
const targetUrl = computed(() => {
  if (!props.link) return ''
  return resolveServerUrl(props.link.url, desktop ? desktopServerOrigin.value : null)
})

const serverErrorMap: Record<string, string> = {
  invalid_label: '备注标签不能超过 80 个字符，且不能包含控制字符。',
  invalid_expiry_mode: '有效期策略无效。',
  invalid_duration: '有效期需为 1 至 720 小时。',
  invalid_access_code_mode: '访问密码策略无效。',
  invalid_access_code: '访问密码需为 6 至 64 个字符。',
  disabled_link: '该分享链接已永久禁用，无法继续编辑。',
}

watch(() => [props.open, props.link?.id] as const, async ([visible]) => {
  if (!visible) return
  activeTab.value = 'basic'
  error.value = ''
  labelError.value = ''
  durationError.value = ''
  accessCodeError.value = ''
  draft.label = props.link?.label ?? ''
  draft.expiryMode = 'keep'
  draft.durationHours = '168'
  draft.accessCodeMode = 'keep'
  draft.accessCode = ''
  if (desktop && !desktopServerOrigin.value) {
    try { desktopServerOrigin.value = (await sessionStatus()).server || '' }
    catch { /* ignore when session status is unavailable */ }
  }
}, { immediate: true })

function clearFieldError(field: ErrorField) {
  if (field === 'label') labelError.value = ''
  if (field === 'durationHours') durationError.value = ''
  if (field === 'accessCode') accessCodeError.value = ''
}

function hasControlChars(value: string) {
  // Match C# char.IsControl (C0, DEL, and C1 controls).
  return /[\u0000-\u001f\u007f-\u009f]/.test(value)
}

async function focusField(field: ErrorField) {
  await nextTick()
  const el = field === 'label'
    ? labelInput.value
    : field === 'durationHours'
      ? durationInput.value
      : accessCodeInput.value
  el?.focus()
}

async function validateAndFocus(): Promise<boolean> {
  labelError.value = ''
  durationError.value = ''
  accessCodeError.value = ''
  const label = draft.label.trim()
  if (label.length > 80) labelError.value = '备注标签不能超过 80 个字符。'
  else if (hasControlChars(label)) labelError.value = '备注标签不能包含控制字符。'

  if (draft.expiryMode === 'set_duration') {
    const rawHours = String(draft.durationHours).trim()
    const hours = Number(rawHours)
    if (!/^\d+$/.test(rawHours) || !Number.isInteger(hours) || hours < 1 || hours > 720)
      durationError.value = '有效期需为 1 至 720 小时。'
  }
  if (draft.accessCodeMode === 'set') {
    if (draft.accessCode.length < 6 || draft.accessCode.length > 64)
      accessCodeError.value = '访问密码需为 6 至 64 个字符。'
  }

  if (labelError.value) {
    activeTab.value = 'basic'
    await focusField('label')
    return false
  }
  if (durationError.value) {
    activeTab.value = 'security'
    await focusField('durationHours')
    return false
  }
  if (accessCodeError.value) {
    activeTab.value = 'security'
    await focusField('accessCode')
    return false
  }
  return true
}

function localizedSaveError(cause: unknown): string {
  if (cause instanceof ApiError && cause.error && serverErrorMap[cause.error]) {
    return serverErrorMap[cause.error]!
  }
  return errorText(cause, '保存分享设置失败。')
}

async function save() {
  if (!props.link || busy.value || !(await validateAndFocus())) return
  busy.value = true
  error.value = ''
  try {
    const updated = await api<ShareLinkRecord>(`/v1/shares/${props.link.id}`, {
      method: 'PATCH',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        label: draft.label.trim(),
        expiryMode: draft.expiryMode,
        durationHours: draft.expiryMode === 'set_duration' ? Number(draft.durationHours) : null,
        accessCodeMode: draft.accessCodeMode,
        accessCode: draft.accessCodeMode === 'set' ? draft.accessCode : null,
      }),
    })
    emit('updated', updated)
    emit('close')
  } catch (cause) {
    error.value = localizedSaveError(cause)
  } finally {
    busy.value = false
  }
}

function cancel() {
  if (busy.value) return
  emit('close')
}
</script>

<template>
  <ElDialog
    :model-value="open"
    title="编辑分享"
    width="min(94vw, 640px)"
    :fullscreen="isCompact"
    :align-center="!isCompact"
    :class="isCompact ? 'mobile-fullscreen-dialog' : 'app-scroll-dialog'"
    append-to-body
    destroy-on-close
    :close-on-click-modal="false"
    @update:model-value="value => { if (!value) cancel() }"
  >
    <div class="share-edit-dialog">
      <div
        class="site-dialog-tabs"
        role="tablist"
        aria-label="编辑分享分类"
        @keydown="moveTabFocus($event, tabKeys, activeTab, next => { activeTab = next })"
      >
        <button
          v-for="tab in tabs"
          :id="`share-edit-tab-${tab.id}`"
          :key="tab.id"
          type="button"
          role="tab"
          :class="{ active: activeTab === tab.id }"
          :aria-selected="activeTab === tab.id"
          :aria-controls="`share-edit-panel-${tab.id}`"
          :tabindex="activeTab === tab.id ? 0 : -1"
          :data-testid="`share-edit-tab-${tab.id}`"
          @click="activeTab = tab.id"
        >
          {{ tab.label }}
        </button>
      </div>

      <div
        v-show="activeTab === 'basic'"
        id="share-edit-panel-basic"
        class="share-edit-panel"
        role="tabpanel"
        aria-labelledby="share-edit-tab-basic"
      >
        <label class="share-edit-field">
          <span>备注标签（可选）</span>
          <input
            ref="labelInput"
            v-model="draft.label"
            maxlength="80"
            placeholder="例如：项目周报外部预览"
            :aria-invalid="labelError ? 'true' : undefined"
            :aria-describedby="labelError ? 'share-edit-label-error' : undefined"
            data-testid="share-edit-label"
            @input="clearFieldError('label')"
          />
          <small class="share-edit-counter">{{ draft.label.trim().length }} / 80</small>
          <small v-if="labelError" id="share-edit-label-error" class="form-error" role="alert">{{ labelError }}</small>
        </label>
        <dl class="share-edit-target">
          <div><dt>工作空间</dt><dd>{{ displayWorkspace }}</dd></div>
          <div><dt>节点 / 作用域</dt><dd>{{ [link?.nodeName, scopeLabel].filter(Boolean).join(' · ') || scopeLabel || '—' }}</dd></div>
          <div><dt>分享 URL</dt><dd>{{ targetUrl }}</dd></div>
        </dl>
      </div>

      <div
        v-show="activeTab === 'security'"
        id="share-edit-panel-security"
        class="share-edit-panel"
        role="tabpanel"
        aria-labelledby="share-edit-tab-security"
      >
        <fieldset class="share-edit-group">
          <legend>有效期策略</legend>
          <label><input v-model="draft.expiryMode" type="radio" value="keep" />保持不变</label>
          <label><input v-model="draft.expiryMode" type="radio" value="set_duration" />重设有效期</label>
          <div v-if="draft.expiryMode === 'set_duration'" class="share-edit-nested">
            <div class="share-edit-quick">
              <button type="button" class="secondary-button" @click="draft.durationHours = '1'">1 小时</button>
              <button type="button" class="secondary-button" @click="draft.durationHours = '24'">1 天</button>
              <button type="button" class="secondary-button" @click="draft.durationHours = '168'">7 天</button>
              <button type="button" class="secondary-button" @click="draft.durationHours = '720'">30 天</button>
            </div>
            <label>
              <span>自定义小时（1–720）</span>
              <input
                ref="durationInput"
                v-model="draft.durationHours"
                type="number"
                min="1"
                max="720"
                step="1"
                :aria-invalid="durationError ? 'true' : undefined"
                :aria-describedby="durationError ? 'share-edit-duration-error' : undefined"
                data-testid="share-edit-duration"
                @input="clearFieldError('durationHours')"
              />
              <small v-if="durationError" id="share-edit-duration-error" class="form-error" role="alert">{{ durationError }}</small>
            </label>
          </div>
          <label><input v-model="draft.expiryMode" type="radio" value="never" />长期有效</label>
        </fieldset>

        <fieldset class="share-edit-group">
          <legend>访问密码策略</legend>
          <label><input v-model="draft.accessCodeMode" type="radio" value="keep" />保持不变</label>
          <label><input v-model="draft.accessCodeMode" type="radio" value="set" />设置或轮换密码</label>
          <div v-if="draft.accessCodeMode === 'set'" class="share-edit-nested">
            <label>
              <span>新访问密码（6–64 个字符）</span>
              <input
                ref="accessCodeInput"
                v-model="draft.accessCode"
                type="password"
                minlength="6"
                maxlength="64"
                autocomplete="new-password"
                placeholder="请输入新密码"
                :aria-invalid="accessCodeError ? 'true' : undefined"
                :aria-describedby="accessCodeError ? 'share-edit-code-error' : 'share-edit-code-hint'"
                data-testid="share-edit-code"
                @input="clearFieldError('accessCode')"
              />
              <small v-if="accessCodeError" id="share-edit-code-error" class="form-error" role="alert">{{ accessCodeError }}</small>
              <small id="share-edit-code-hint" class="form-hint">设置或轮换密码后，旧访客需重新输入密码，已打开的页面和资源访问会立即失效。</small>
            </label>
          </div>
          <label><input v-model="draft.accessCodeMode" type="radio" value="clear" />清除访问密码</label>
        </fieldset>
      </div>
    </div>

    <template #footer>
      <p v-if="error" class="form-error share-edit-error" role="alert">{{ error }}</p>
      <div class="dialog-actions">
        <button type="button" class="secondary-button" :disabled="busy" @click="cancel">取消</button>
        <button type="button" class="primary-button" :disabled="busy" @click="save">{{ busy ? '正在保存…' : '保存' }}</button>
      </div>
    </template>
  </ElDialog>
</template>

<style scoped>
.share-edit-dialog :deep(.el-dialog__body) { padding-top: 8px; }
.share-edit-panel { display: grid; gap: 16px; padding: 18px 0 4px; }
.share-edit-field { display: grid; gap: 6px; margin: 0; }
.share-edit-counter { color: var(--muted); font-variant-numeric: tabular-nums; }
.share-edit-target { display: grid; gap: 8px; margin: 0; padding: 12px; background: var(--canvas); border-radius: var(--control-radius); overflow-wrap: anywhere; }
.share-edit-target div { display: grid; grid-template-columns: 110px minmax(0, 1fr); gap: 8px; }
.share-edit-target dt { color: var(--muted); }
.share-edit-target dd { margin: 0; }
.share-edit-group { display: grid; gap: 10px; margin: 0; padding: 12px 14px; border: 1px solid var(--line); border-radius: var(--control-radius); }
.share-edit-group legend { padding: 0 6px; font-weight: 600; }
.share-edit-group label { display: inline-flex; align-items: center; gap: 8px; margin: 0; }
.share-edit-nested { display: grid; gap: 10px; padding: 8px 0 8px 22px; }
.share-edit-nested > label { display: grid; justify-items: start; gap: 6px; margin: 0; }
.share-edit-quick { display: flex; flex-wrap: wrap; gap: 6px; }
.share-edit-quick button { min-height: 28px; padding: 4px 10px; font-size: 12px; }
.share-edit-error { margin: 0 0 8px; text-align: left; }
</style>
