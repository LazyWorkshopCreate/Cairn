<script setup lang="ts">
import { computed, nextTick, reactive, ref, watch } from 'vue'
import { ElDialog } from 'element-plus'
import UiIcon from '../shared/UiIcon.vue'
import { MODULE_LABELS, type StudioModule } from './studioData'

export interface StudioPlanSubmission {
  title: string
  module: StudioModule
  summary: string
  targetDate: string
  scope: string
  boundaries: string[]
  inspector: string
  points: number
  notes: string
}

type TabKey = 'basic' | 'boundary' | 'inspect'
type FieldKey = 'title' | 'module' | 'targetDate' | 'scope' | 'points'

const TABS: { key: TabKey; label: string; fields: FieldKey[] }[] = [
  { key: 'basic', label: '基本信息', fields: ['title', 'module'] },
  { key: 'boundary', label: '边界与校验', fields: ['targetDate', 'scope'] },
  { key: 'inspect', label: '巡检与备注', fields: ['points'] },
]

const props = defineProps<{ open: boolean }>()
const emit = defineEmits<{
  'update:open': [value: boolean]
  submit: [plan: StudioPlanSubmission]
  done: []
}>()

function emptyDraft() {
  return {
    title: '',
    module: 'site' as StudioModule,
    summary: '',
    targetDate: '',
    scope: '单页',
    passcode: false,
    ttl: true,
    sandbox: true,
    inspector: 'LocalOwner',
    points: '2',
    notes: '',
  }
}

const draft = reactive(emptyDraft())
const activeTab = ref<TabKey>('basic')
const errors = reactive<Partial<Record<FieldKey, string>>>({})

watch(() => props.open, isOpen => {
  if (isOpen) {
    Object.assign(draft, emptyDraft())
    activeTab.value = 'basic'
    clearErrors()
  }
})

const visible = computed({
  get: () => props.open,
  set: (value: boolean) => {
    if (!value) cancel()
  },
})

function inputId(field: FieldKey) {
  return `studio-plan-${field}`
}
function errorId(field: FieldKey) {
  return `studio-plan-${field}-error`
}
function clearErrors() {
  for (const key of Object.keys(errors) as FieldKey[]) delete errors[key]
}
function clearError(field: FieldKey) {
  delete errors[field]
}

function isValidDate(value: string) {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(value)) return false
  const [year, month, day] = value.split('-').map(Number)
  const date = new Date(Date.UTC(year, month - 1, day))
  return date.getUTCFullYear() === year && date.getUTCMonth() === month - 1 && date.getUTCDate() === day
}

function validate(): Partial<Record<FieldKey, string>> {
  const result: Partial<Record<FieldKey, string>> = {}
  const title = draft.title.trim()
  if (!title) result.title = '请输入巡检计划标题，例如「溪谷路线手册 r15 发布巡检」。'
  else if (title.length > 48) result.title = '标题请控制在 48 个字以内。'
  if (!MODULE_LABELS[draft.module]) result.module = '请选择巡检所属模块。'
  if (!draft.targetDate.trim()) result.targetDate = '请选择目标日期，格式 YYYY-MM-DD。'
  else if (!isValidDate(draft.targetDate.trim())) result.targetDate = '目标日期无效，请使用 YYYY-MM-DD 格式的有效日期。'
  if (!draft.scope.trim()) result.scope = '请选择边界与校验范围。'
  const points = draft.points.trim()
  if (points && (!/^\d+$/.test(points) || Number(points) > 21)) {
    result.points = '计划点数须为 0 到 21 的整数。'
  }
  return result
}

function focusField(field: FieldKey) {
  const element = document.getElementById(inputId(field))
  element?.focus()
}

async function save() {
  const found = validate()
  const firstTab = TABS.find(tab => tab.fields.some(field => found[field]))
  clearErrors()
  if (firstTab) {
    Object.assign(errors, found)
    activeTab.value = firstTab.key
    await nextTick()
    const firstField = firstTab.fields.find(field => found[field])
    if (firstField) focusField(firstField)
    return
  }
  const boundaries: string[] = []
  if (draft.passcode) boundaries.push('PBKDF2 口令')
  if (draft.ttl) boundaries.push('TTL 保护')
  if (draft.sandbox) boundaries.push('CSP 沙箱隔离')
  emit('submit', {
    title: draft.title.trim(),
    module: draft.module,
    summary: draft.summary.trim() || '按既定边界执行发布巡检，结果记录到本机台账。',
    targetDate: draft.targetDate.trim(),
    scope: draft.scope,
    boundaries,
    inspector: draft.inspector,
    points: draft.points.trim() ? Number(draft.points.trim()) : 0,
    notes: draft.notes.trim(),
  })
  emit('update:open', false)
  emit('done')
}

function cancel() {
  emit('update:open', false)
  emit('done')
}
</script>

<template>
  <ElDialog :model-value="open" title="新建发布巡检" width="min(560px, calc(100vw - 24px))"
    align-center append-to-body :close-on-click-modal="false"
    class="studio-plan-dialog" @update:model-value="visible = $event">
    <form class="plan-form" novalidate @submit.prevent="save">
      <div class="plan-tabs" role="tablist" aria-label="新建发布巡检字段分组">
        <button v-for="tab in TABS" :key="tab.key" type="button" role="tab"
          :id="`studio-tab-${tab.key}`" :aria-selected="activeTab === tab.key"
          :aria-controls="activeTab === tab.key ? `studio-panel-${tab.key}` : undefined"
          :class="{ active: activeTab === tab.key }"
          @click="activeTab = tab.key">
          {{ tab.label }}
          <span v-if="tab.fields.some(field => errors[field])" class="tab-error-dot" aria-hidden="true" />
        </button>
      </div>

      <div class="plan-body">
        <section v-if="activeTab === 'basic'" :id="'studio-panel-basic'" role="tabpanel"
          aria-labelledby="studio-tab-basic" class="tab-panel">
          <div class="field">
            <label :for="inputId('title')">巡检计划标题 <em aria-hidden="true">*</em></label>
            <input :id="inputId('title')" v-model="draft.title" type="text" autocomplete="off"
              placeholder="例如：溪谷路线手册 r15 发布巡检"
              :aria-invalid="errors.title ? 'true' : undefined"
              :aria-describedby="errors.title ? errorId('title') : undefined"
              @input="clearError('title')" />
            <p v-if="errors.title" :id="errorId('title')" class="field-error" role="alert">{{ errors.title }}</p>
          </div>

          <div class="field">
            <label :for="inputId('module')">所属模块</label>
            <select :id="inputId('module')" v-model="draft.module"
              :aria-invalid="errors.module ? 'true' : undefined"
              :aria-describedby="errors.module ? errorId('module') : undefined"
              @change="clearError('module')">
              <option v-for="(label, key) in MODULE_LABELS" :key="key" :value="key">{{ label }}</option>
            </select>
            <p v-if="errors.module" :id="errorId('module')" class="field-error" role="alert">{{ errors.module }}</p>
          </div>

          <div class="field">
            <label :for="'studio-plan-summary'">巡检目标摘要</label>
            <textarea id="studio-plan-summary" v-model="draft.summary" rows="3"
              placeholder="说明本次巡检覆盖的对象与预期结果，仅保存在本机示例数据中。" />
          </div>
        </section>

        <section v-else-if="activeTab === 'boundary'" :id="'studio-panel-boundary'" role="tabpanel"
          aria-labelledby="studio-tab-boundary" class="tab-panel">
          <div class="field">
            <label :for="inputId('targetDate')">目标日期 <em aria-hidden="true">*</em></label>
            <input :id="inputId('targetDate')" v-model="draft.targetDate" type="text" inputmode="numeric"
              autocomplete="off" placeholder="2026-06-30"
              :aria-invalid="errors.targetDate ? 'true' : undefined"
              :aria-describedby="errors.targetDate ? errorId('targetDate') : undefined"
              @input="clearError('targetDate')" />
            <p v-if="errors.targetDate" :id="errorId('targetDate')" class="field-error" role="alert">
              {{ errors.targetDate }}
            </p>
            <p v-else class="form-hint">按 YYYY-MM-DD 填写；日期决定巡检到期提醒与 TTL 核对基线。</p>
          </div>

          <div class="field">
            <label :for="inputId('scope')">边界与校验范围</label>
            <select :id="inputId('scope')" v-model="draft.scope"
              :aria-invalid="errors.scope ? 'true' : undefined"
              :aria-describedby="errors.scope ? errorId('scope') : undefined"
              @change="clearError('scope')">
              <option value="单页">单页</option>
              <option value="子树与子页">子树与子页</option>
              <option value="全工作空间">全工作空间</option>
              <option value="站点发布包">站点发布包</option>
            </select>
            <p v-if="errors.scope" :id="errorId('scope')" class="field-error" role="alert">{{ errors.scope }}</p>
          </div>

          <fieldset class="boundary-checks">
            <legend>启用的安全边界</legend>
            <label><input v-model="draft.passcode" type="checkbox" /> PBKDF2 口令保护</label>
            <label><input v-model="draft.ttl" type="checkbox" /> TTL 有效期限制</label>
            <label><input v-model="draft.sandbox" type="checkbox" /> CSP 沙箱隔离</label>
          </fieldset>
        </section>

        <section v-else :id="'studio-panel-inspect'" role="tabpanel"
          aria-labelledby="studio-tab-inspect" class="tab-panel">
          <div class="two-col">
            <div class="field">
              <label for="studio-plan-inspector">巡检执行</label>
              <select id="studio-plan-inspector" v-model="draft.inspector">
                <option value="LocalOwner">LocalOwner</option>
                <option value="本机自动巡检">本机自动巡检</option>
              </select>
            </div>
            <div class="field">
              <label :for="inputId('points')">计划 Story Points</label>
              <input :id="inputId('points')" v-model="draft.points" type="text" inputmode="numeric"
                :aria-invalid="errors.points ? 'true' : undefined"
                :aria-describedby="errors.points ? errorId('points') : undefined"
                @input="clearError('points')" />
              <p v-if="errors.points" :id="errorId('points')" class="field-error" role="alert">{{ errors.points }}</p>
            </div>
          </div>

          <div class="field">
            <label for="studio-plan-notes">巡检备注</label>
            <textarea id="studio-plan-notes" v-model="draft.notes" rows="4"
              placeholder="记录回滚包核对、访问边界与待确认事项。" />
          </div>
        </section>
      </div>

      <footer class="plan-footer">
        <span class="footer-note"><UiIcon name="lock" :size="14" /> 仅本机示例数据，不发起网络请求</span>
        <div class="footer-actions">
          <button type="button" class="secondary-button" data-testid="plan-cancel" @click="cancel">取消</button>
          <button type="submit" class="primary-button" data-testid="plan-save">保存</button>
        </div>
      </footer>
    </form>
  </ElDialog>
</template>

<style scoped>
.plan-form {
  display: flex;
  flex-direction: column;
  min-width: 0;
}

.plan-tabs {
  display: flex;
  gap: 4px;
  overflow-x: auto;
  border-bottom: 1px solid var(--line);
}

.plan-tabs button {
  position: relative;
  flex: none;
  min-height: 36px;
  padding: 6px 12px;
  border: 0;
  border-bottom: 2px solid transparent;
  background: transparent;
  color: var(--muted);
  font-size: 12.5px;
}

.plan-tabs button:hover { color: var(--accent); }
.plan-tabs button.active {
  border-bottom-color: var(--accent);
  color: var(--accent);
  font-weight: 700;
}

.tab-error-dot {
  display: inline-block;
  width: 6px;
  height: 6px;
  margin-left: 5px;
  border-radius: 50%;
  background: var(--danger);
  vertical-align: middle;
}

.plan-body {
  padding: 16px 2px 12px;
  min-height: 218px;
  max-height: min(52dvh, 380px);
  overflow-y: auto;
}

.tab-panel {
  display: grid;
  gap: 12px;
}

.two-col {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 12px;
}

.field {
  min-width: 0;
}

.field label {
  margin: 0 0 5px;
  font-size: 12px;
}

.field label em {
  color: var(--danger);
  font-style: normal;
}

.field input,
.field select,
.field textarea {
  width: 100%;
}

.field input[aria-invalid="true"],
.field select[aria-invalid="true"] {
  border-color: var(--danger);
  background: #fffafa;
}

.field-error {
  margin: 5px 0 0;
  color: var(--error-ink);
  font-size: 11.5px;
  font-weight: 600;
  line-height: 1.5;
}

.boundary-checks {
  margin: 0;
  padding: 10px 12px;
  border: 1px solid var(--line);
  border-radius: 6px;
  background: var(--sidebar);
  display: grid;
  gap: 8px;
}

.boundary-checks legend {
  padding: 0 4px;
  color: var(--ink-2);
  font-size: 11.5px;
  font-weight: 650;
}

.boundary-checks label {
  display: inline-flex;
  align-items: center;
  gap: 7px;
  margin: 0;
  color: var(--ink-2);
  font-size: 12.5px;
  font-weight: 400;
  cursor: pointer;
}

.boundary-checks input {
  width: auto;
  min-height: auto;
  margin: 0;
}

.plan-footer {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding-top: 12px;
  border-top: 1px solid var(--line);
}

.footer-note {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  color: var(--muted);
  font-size: 11px;
  min-width: 0;
}

.footer-note svg { color: var(--accent); flex: none; }

.footer-actions {
  display: flex;
  gap: 8px;
  flex: none;
}

.footer-actions button {
  min-height: 34px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
}

@media (max-width: 760px) {
  .plan-tabs button { min-height: 44px; font-size: 14px; }
  .plan-footer { flex-direction: column; align-items: stretch; }
  .footer-actions button { flex: 1; min-height: 48px; font-size: 15px; }
  .two-col { grid-template-columns: 1fr; }
  .field input,
  .field select,
  .field textarea { font-size: 16px; }
}
</style>
