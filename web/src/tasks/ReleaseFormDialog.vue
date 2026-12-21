<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { ElDialog } from 'element-plus'
import { api } from '../api'
import { confirmAction } from '../dialog'
import { layoutState } from '../mobile/layout'
import { focusFormControl, formField, FormFieldError, moveTabFocus } from '../shared/formValidation'
import { projectPath, useCommand, type ProjectNode, type ProjectResource } from './projectUi'
import {
  actions,
  modeNames,
  outcomes,
  releaseList,
  releasePath,
  type ReleaseEntry,
  type ReleaseKey,
  type ReleaseMode,
  type ReleaseSummary,
} from './releaseUi'
import { search, taskError, type Choice, type Page } from './tasksApi'

const props = defineProps<{
  mode: ReleaseMode
  scope: string
  projects: Choice[]
  release?: ReleaseSummary
  entry?: ReleaseEntry
}>()
const emit = defineEmits<{ close: []; saved: [key: ReleaseKey] }>()

const compact = computed(() => layoutState.level === 'compact')
const project = ref(
  props.release?.projectId
    ?? (props.scope === 'all' ? (props.projects.length === 1 ? props.projects[0]!.id : '') : props.scope),
)
const createTab = ref<'basic' | 'site'>('basic')
const createTabs = ['basic', 'site'] as const
const releaseForm = ref<HTMLFormElement>()
const component = ref('')
const version = ref('')
const site = ref('')
const sites = ref<ProjectResource[]>([])
const selected = props.entry
const action = ref(selected?.action || 'deploy')
const outcome = ref(selected?.outcome || 'succeeded')
const env = ref(selected?.environment || '')
const ciUrl = ref(selected?.ciUrl || '')
const note = ref(selected?.note || '')
const rollback = ref(selected?.rollbackToReleaseId || '')
const attempt = ref('')
const reason = ref('')
const shanghaiNow = new Intl.DateTimeFormat('sv-SE', {
  timeZone: 'Asia/Shanghai',
  year: 'numeric',
  month: '2-digit',
  day: '2-digit',
  hour: '2-digit',
  minute: '2-digit',
  hourCycle: 'h23',
})
  .format(new Date())
  .replace(' ', 'T')
const occurred = ref(shanghaiNow)
const targets = ref<ReleaseSummary[]>([])
const cursor = ref<string | null>(null)
const lookupError = ref('')
const targetLoading = ref(false)
const { busy, uncertain, error, errorField, send } = useCommand<ReleaseKey>()
const attemptMode = computed(() => props.mode === 'record' || props.mode === 'correct')

watch(
  project,
  async (id, _, onCleanup) => {
    let active = true
    onCleanup(() => { active = false })
    sites.value = []
    site.value = ''
    lookupError.value = ''
    if (!id || props.mode !== 'create') return
    try {
      const node = await api<ProjectNode>(projectPath(id))
      if (active) sites.value = node.effectiveSites.filter(s => s.accessible && s.id)
    } catch (e) {
      if (active) lookupError.value = taskError(e)
    }
  },
  { immediate: true },
)

let epoch = 0
async function loadTargets(more = false) {
  const seq = ++epoch
  if (!more) {
    targets.value = []
    cursor.value = null
  }
  if (action.value !== 'rollback' || !props.release) return
  targetLoading.value = true
  try {
    const p = await api<Page<ReleaseSummary>>(
      releaseList(project.value)
        + search({ component: props.release.component, includeDescendants: false, cursor: more ? cursor.value : null }),
    )
    if (seq === epoch) {
      targets.value = [...targets.value, ...p.items.filter(v => v.releaseId !== props.release!.releaseId)]
      cursor.value = p.nextCursor
    }
  } catch (e) {
    if (seq === epoch) lookupError.value = taskError(e)
  } finally {
    if (seq === epoch) targetLoading.value = false
  }
}

watch(action, () => void loadTargets(), { immediate: true })

function command() {
  if (!project.value || !props.projects.some(p => p.id === project.value)) throw new FormFieldError('projectId', '请选择有写权的项目。')
  const root = releaseList(project.value)
  const path = props.release ? releasePath(props.release) : root
  let body: Record<string, unknown>
  let url = path
  if (props.mode === 'create') {
    if (!component.value.trim()) throw new FormFieldError('component', '请填写组件。')
    if (!version.value.trim()) throw new FormFieldError('version', '请填写版本。')
    body = { component: component.value.trim(), version: version.value.trim(), ...(site.value ? { siteId: site.value } : {}) }
  } else if (attemptMode.value) {
    if (action.value === 'rollback' && !rollback.value && !note.value.trim()) throw new FormFieldError('rollbackToReleaseId', '请选择回滚目标版本或说明原因。')
    body = {
      action: action.value,
      outcome: outcome.value,
      ...(ciUrl.value ? { ciUrl: ciUrl.value } : {}),
      ...(note.value.trim() ? { note: note.value.trim() } : {}),
      ...(action.value === 'rollback' && rollback.value ? { rollbackToReleaseId: rollback.value } : {}),
    }
    if (props.mode === 'correct') {
      if (!reason.value.trim()) throw new FormFieldError('correctionReason', '请填写更正原因。')
      url += '/results/' + selected!.entryId + '/correct'
      body.correctionReason = reason.value.trim()
    } else {
      if (!env.value.trim()) throw new FormFieldError('environment', '请填写发布环境。')
      if (!occurred.value) throw new FormFieldError('occurredAt', '请填写实际发生时间。')
      url += '/results'
      body = {
        ...body,
        environment: env.value.trim(),
        occurredAt: occurred.value + (occurred.value.length === 16 ? ':00' : '') + '+08:00',
        ...(attempt.value.trim() ? { attemptKey: attempt.value.trim() } : {}),
      }
    }
  } else {
    if (!reason.value.trim()) throw new FormFieldError('reason', '请填写作废原因。')
    body = { reason: reason.value.trim() }
    url += props.mode === 'void-result' ? '/results/' + selected!.entryId + '/void' : '/void'
  }
  return { method: 'POST', path: url, body }
}

async function submit() {
  if (
    props.mode.startsWith('void')
    && !uncertain.value
    && !(await confirmAction('作废会永久留痕，统计将排除此记录。确认作废？', modeNames[props.mode], true, '确认作废'))
  ) {
    return
  }
  const result = await send(command)
  if (result) emit('saved', result)
  else if (errorField.value) {
    const control = formField(releaseForm.value, errorField.value)
    if (control) await focusFormControl(control, createTab)
  }
}

async function close() {
  if (!busy.value && (!uncertain.value || (await confirmAction('提交结果尚未确认。关闭后请在台账核对。', '关闭表单')))) {
    emit('close')
  }
}
</script>

<template>
  <ElDialog
    :model-value="true"
    :title="modeNames[mode]"
    append-to-body
    width="min(94vw, 620px)"
    :align-center="!compact"
    :fullscreen="compact"
    :class="compact ? 'mobile-fullscreen-dialog' : 'app-scroll-dialog task-form-dialog-medium'"
    :before-close="close"
    :close-on-click-modal="false"
  >
    <form id="release-form-main" ref="releaseForm" class="release-form" :novalidate="mode === 'create'" @submit.prevent="submit">
      <div v-if="mode === 'create'" class="site-dialog-tabs" role="tablist" aria-label="版本信息"
        @keydown="moveTabFocus($event, createTabs, createTab, next => { createTab = next })">
        <button type="button" role="tab" :tabindex="createTab === 'basic' ? 0 : -1"
          :aria-selected="createTab === 'basic'" :class="{ active: createTab === 'basic' }" @click="createTab = 'basic'">基本信息</button>
        <button type="button" role="tab" :tabindex="createTab === 'site' ? 0 : -1"
          :aria-selected="createTab === 'site'" :class="{ active: createTab === 'site' }" @click="createTab = 'site'">关联站点</button>
      </div>
      <fieldset :disabled="busy || uncertain">
        <template v-if="mode === 'create'">
          <label v-show="createTab === 'basic'" data-form-tab="basic">
            所属项目
            <select v-model="project" data-field="projectId" required>
              <option value="">选择项目</option>
              <option v-for="p in projects" :key="p.id" :value="p.id">{{ p.name }}</option>
            </select>
          </label>
          <div v-show="createTab === 'basic'" data-form-tab="basic" class="pair">
            <label>组件<input v-model="component" data-field="component" required /></label>
            <label>版本<input v-model="version" data-field="version" required /></label>
          </div>
          <label v-show="createTab === 'site'" data-form-tab="site">
            关联站点
            <select v-model="site" data-field="siteId">
              <option value="">无需站点</option>
              <option v-for="s in sites" :key="s.id!" :value="s.id">{{ s.name }}</option>
            </select>
          </label>
        </template>

        <div v-else class="context-bar">
          <span class="project-pill">{{ release?.projectName }}</span>
          <strong>{{ release?.component }} · {{ release?.version }}</strong>
        </div>

        <template v-if="attemptMode">
          <template v-if="mode === 'record'">
            <div class="pair">
              <label>发布环境<input v-model="env" data-field="environment" required placeholder="例如 production" /></label>
              <label>实际发生时间（北京时间）<input v-model="occurred" data-field="occurredAt" type="datetime-local" required /></label>
            </div>
            <label>作业标识（可选）<input v-model="attempt" data-field="attemptKey" placeholder="同一次作业使用同一标识" /></label>
          </template>
          <p v-else class="origin-note">原记录 · {{ entry?.environment }} · {{ entry?.occurredAt }}</p>

          <div class="pair">
            <label>
              动作
              <select v-model="action" data-field="action">
                <option v-for="(v, k) in actions" :key="k" :value="k">{{ v }}</option>
              </select>
            </label>
            <label>
              结果
              <select v-model="outcome" data-field="outcome">
                <option v-for="(v, k) in outcomes" :key="k" :value="k">{{ v }}</option>
              </select>
            </label>
          </div>

          <template v-if="action === 'rollback'">
            <label>
              回滚到版本
              <select v-model="rollback" data-field="rollbackToReleaseId">
                <option value="">在说明中注明</option>
                <option v-if="rollback && !targets.some(t => t.releaseId === rollback)" :value="rollback">
                  {{ rollback }}
                </option>
                <option v-for="t in targets" :key="t.releaseId" :value="t.releaseId">{{ t.version }}</option>
              </select>
            </label>
            <button v-if="cursor" type="button" class="text-button" :disabled="targetLoading" @click="loadTargets(true)">
              更多目标版本
            </button>
          </template>

          <label>流水线链接（可选）<input v-model.trim="ciUrl" data-field="ciUrl" type="url" placeholder="https://…" /></label>
          <label>发布说明<textarea v-model="note" data-field="note" rows="2" /></label>
        </template>

        <label v-if="mode === 'correct' || mode.startsWith('void')">
          {{ mode === 'correct' ? '更正原因' : '作废原因' }}
          <textarea v-model="reason" :data-field="mode === 'correct' ? 'correctionReason' : 'reason'" rows="2" required />
        </label>
      </fieldset>

      <p v-if="lookupError" class="form-error" role="alert">{{ lookupError }}</p>
      <p v-if="error" class="form-error" role="alert">{{ error }}</p>
    </form>

    <template #footer>
      <div class="actions">
        <button type="button" class="secondary-button" :disabled="busy" @click="close">取消</button>
        <button type="submit" form="release-form-main" class="primary-button" :disabled="busy || (mode === 'create' ? !projects.length : !project)">
          {{ uncertain ? '重试原请求' : modeNames[mode] }}
        </button>
      </div>
    </template>
  </ElDialog>
</template>

<style scoped>
.release-form,
fieldset,
label {
  display: grid;
  gap: 10px;
}

fieldset {
  border: 0;
  margin: 0;
  padding: 0;
  min-width: 0;
}

label {
  gap: 5px;
  margin: 0;
}

.pair {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(190px, 1fr));
  gap: 10px;
}

.context-bar {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
  padding: 9px 12px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--sidebar);
}

.project-pill {
  padding: 2px 8px;
  border-radius: 5px;
  background: #eceff2;
  color: var(--ink-2);
  font-size: 11.5px;
  font-weight: 550;
}

.origin-note {
  margin: 0;
  color: var(--muted);
  font-size: 12px;
}

select,
input,
textarea {
  width: 100%;
  min-height: var(--ctrl-h, var(--control-height));
}

.actions {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
  flex-wrap: wrap;
}
</style>
