<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { ElDialog } from 'element-plus'
import { useRouter } from 'vue-router'
import { api, ApiError } from '../api'
import { openExternal } from '../desktop/bridge'
import { layoutState } from '../mobile/layout'
import { isDesktopShell } from '../platform'
import {
  actions,
  entries,
  envTone,
  outcomes,
  releasePath,
  type ReleaseDetail,
  type ReleaseEntry,
  type ReleaseKey,
  type ReleaseMode,
} from './releaseUi'
import {
  channelName,
  formatDateTime,
  search,
  shareableTaskUrl,
  statusLabel,
  taskError,
  timestamp,
  type Page,
} from './tasksApi'

const props = withDefaults(
  defineProps<{ detail: ReleaseKey; canWrite: boolean; revision: number; visible?: boolean }>(),
  { visible: true },
)
const emit = defineEmits<{
  close: []
  'open-task': [projectId: string, taskId: string]
  action: [mode: ReleaseMode, release: ReleaseDetail, entry?: ReleaseEntry]
  denied: []
}>()

const router = useRouter()
const compact = computed(() => layoutState.level === 'compact')
const record = ref<ReleaseDetail>()
const history = ref<ReleaseEntry[]>([])
const focused = ref<ReleaseEntry>()
const environment = ref('')
const next = ref<string | null>(null)
const error = ref('')
const logError = ref('')
const link = ref('')
const loading = ref(false)
const reading = ref(false)
const loadingTasks = ref(false)
let epoch = 0
let logs = 0
let deniedKey = ''

function problem(e: unknown) {
  if (e instanceof ApiError && [401, 403, 404].includes(e.status)) {
    record.value = undefined
    history.value = []
    focused.value = undefined
    next.value = null
    const key = props.detail.projectId + '/' + props.detail.releaseId + '/' + (props.detail.resultId ?? '')
    if (key !== deniedKey) {
      deniedKey = key
      emit('denied')
    }
  }
}

async function loadHistory(more = false) {
  const seq = ++logs
  const generation = epoch
  reading.value = true
  logError.value = ''
  if (!more) {
    history.value = []
    next.value = null
  }
  try {
    const page = await api<Page<ReleaseEntry>>(
      releasePath(props.detail) + '/results' + search({ environment: environment.value.trim(), cursor: more ? next.value : null }),
    )
    if (seq === logs && generation === epoch) {
      history.value = [...history.value, ...page.items]
      next.value = page.nextCursor
    }
  } catch (e) {
    if (seq === logs && generation === epoch) {
      logError.value = taskError(e)
      problem(e)
    }
  } finally {
    if (seq === logs) reading.value = false
  }
}

watch(
  () => [props.detail.projectId, props.detail.releaseId, props.detail.resultId, props.revision],
  async () => {
    const seq = ++epoch
    logs++
    record.value = undefined
    error.value = ''
    focused.value = undefined
    history.value = []
    link.value = ''
    next.value = null
    loading.value = true
    try {
      const url = releasePath(props.detail)
      const [item, entry] = await Promise.all([
        api<ReleaseDetail>(url),
        props.detail.resultId ? api<ReleaseEntry>(url + '/results/' + encodeURIComponent(props.detail.resultId)) : undefined,
      ])
      if (seq !== epoch) return
      record.value = item
      focused.value = entry
      deniedKey = ''
      await loadHistory()
    } catch (e) {
      if (seq === epoch) {
        error.value = taskError(e)
        problem(e)
      }
    } finally {
      if (seq === epoch) loading.value = false
    }
  },
  { immediate: true },
)

async function moreTasks() {
  const open = record.value
  if (!open?.nextTaskCursor || loadingTasks.value) return
  const seq = epoch
  loadingTasks.value = true
  try {
    const page = await api<ReleaseDetail>(releasePath(props.detail) + search({ taskCursor: open.nextTaskCursor }))
    if (seq === epoch) {
      record.value = { ...page, linkedTasks: [...open.linkedTasks, ...page.linkedTasks] }
    }
  } catch (e) {
    if (seq === epoch) {
      error.value = taskError(e)
      problem(e)
    }
  } finally {
    if (seq === epoch) loadingTasks.value = false
  }
}

async function copy(entry?: ReleaseEntry) {
  if (!record.value) return
  const seq = epoch
  const url = entry?.webUrl || record.value.webUrl
  try {
    const canonical = await shareableTaskUrl(url)
    if (seq !== epoch) return
    try {
      await navigator.clipboard.writeText(canonical)
      if (seq === epoch) link.value = '链接已复制。'
    } catch {
      if (seq === epoch) link.value = canonical
    }
  } catch (e) {
    if (seq === epoch) link.value = taskError(e)
  }
}

function follows(e: Event, url: string) {
  if (isDesktopShell()) {
    e.preventDefault()
    void openExternal(url)
  }
}

function describe(r: ReleaseEntry) {
  return [
    r.environment,
    r.action && actions[r.action],
    r.outcome && outcomes[r.outcome],
    r.supersedesId ? '更正' : entries[r.kind] || r.kind,
    r.isVoided ? '已作废' : r.isSuperseded ? '已被更正' : '',
  ]
    .filter(Boolean)
    .join(' · ')
}
</script>

<template>
  <ElDialog
    :model-value="visible"
    title="软件版本详情"
    append-to-body
    width="min(94vw, 800px)"
    :align-center="!compact"
    :fullscreen="compact"
    :class="compact ? 'mobile-fullscreen-dialog' : 'app-scroll-dialog task-detail-dialog'"
    :before-close="() => emit('close')"
  >
    <p v-if="error" class="alert-box" role="alert">{{ error }}</p>
    <p v-if="loading && !record" class="muted" role="status">正在读取版本…</p>

    <article v-if="record" class="release-detail" :class="{ 'is-compact': compact }">
      <header class="release-head">
        <div class="badge-row">
          <span class="project-pill">{{ record.projectName }}</span>
          <span v-if="record.siteRestricted" class="site-pill restricted">关联站点受限</span>
          <button
            v-else-if="record.siteId"
            type="button"
            class="site-pill"
            @click="router.push('/sites/' + record.siteId)"
          >
            关联站点：{{ record.siteTitle }}
          </button>
          <span v-if="record.voidedAt" class="void-pill">已作废</span>
        </div>

        <h2>{{ record.component }} · {{ record.version }}</h2>

        <p class="reg-meta">
          登记于 {{ formatDateTime(record.registeredAt) }} · {{ record.registeredByDisplayName || '未知用户' }} ·
          {{ channelName(record.channel) }}
        </p>

        <p v-if="record.voidedAt" class="void-meta">
          已作废 · {{ timestamp(record.voidedAt) }} · {{ record.voidedByDisplayName || '未知用户' }} ·
          {{ record.voidReason }}
        </p>
      </header>

      <div class="actions">
        <template v-if="canWrite && !record.voidedAt">
          <button type="button" class="primary-button action-btn" @click="emit('action', 'record', record)">
            登记发布结果
          </button>
          <button type="button" class="secondary-button danger-btn action-btn" @click="emit('action', 'void-release', record)">
            作废版本
          </button>
        </template>
        <button type="button" class="text-button action-btn" @click="copy()">复制版本链接</button>
      </div>

      <p v-if="link" class="copy-notice" role="status">{{ link }}</p>

      <section v-if="focused" class="focused-card">
        <h3>链接指向的发布记录</h3>
        <strong>{{ describe(focused) }}</strong>
        <p v-if="focused.occurredAt">实际发生 · {{ timestamp(focused.occurredAt) }}</p>
        <p>登记 · {{ timestamp(focused.recordedAt) }}</p>
        <p v-if="focused.correctionReason || focused.note">{{ focused.correctionReason || focused.note }}</p>
        <a
          v-if="focused.ciUrl"
          :href="focused.ciUrl"
          target="_blank"
          rel="noopener noreferrer"
          @click="follows($event, focused.ciUrl)"
        >
          流水线凭据
        </a>
      </section>

      <section class="env-section">
        <h3>各环境最近有效结果</h3>
        <p v-if="!record.latestResults.length" class="muted">暂无有效结果</p>
        <div v-else class="env-grid">
          <div v-for="r in record.latestResults" :key="r.entryId" class="env-card">
            <strong class="env-name">{{ r.environment }}</strong>
            <span class="env-pill" :class="'env-' + envTone(r.action, r.outcome)">
              <span class="env-dot" aria-hidden="true" />
              {{ (r.action && actions[r.action]) || r.action }}{{ (r.outcome && outcomes[r.outcome]) || r.outcome }}
            </span>
            <small v-if="r.occurredAt" class="tabular">{{ formatDateTime(r.occurredAt) }}</small>
          </div>
        </div>
      </section>

      <section class="history-section">
        <div class="section-head">
          <h3>发布历史</h3>
          <form class="env-filter" @submit.prevent="loadHistory()">
            <input v-model="environment" aria-label="筛选环境" placeholder="筛选环境…" />
            <button type="submit" class="secondary-button filter-btn">查询</button>
          </form>
        </div>

        <p v-if="logError" class="alert-box" role="alert">{{ logError }}</p>
        <p v-else-if="!reading && !history.length" class="muted">暂无发布记录</p>

        <ol v-if="history.length" class="history-list">
          <li v-for="r in history" :key="r.entryId" class="history-card">
            <div class="history-top">
              <strong>{{ describe(r) }}</strong>
              <div class="history-links">
                <a
                  v-if="r.ciUrl"
                  class="link-btn"
                  :href="r.ciUrl"
                  target="_blank"
                  rel="noopener noreferrer"
                  @click="follows($event, r.ciUrl)"
                >
                  打开流水线
                </a>
                <button type="button" class="link-btn" @click="copy(r)">复制记录链接</button>
                <template v-if="canWrite && r.kind === 'result' && !r.isVoided && !r.isSuperseded && !record.voidedAt">
                  <button type="button" class="link-btn" @click="emit('action', 'correct', record, r)">更正</button>
                  <button type="button" class="link-btn danger" @click="emit('action', 'void-result', record, r)">
                    作废结果
                  </button>
                </template>
              </div>
            </div>

            <p class="history-meta">
              <span v-if="r.occurredAt">实际发生 · {{ timestamp(r.occurredAt) }}</span>
              <span>登记 · {{ timestamp(r.recordedAt) }} · {{ r.actorDisplayName || '未知用户' }} · {{ channelName(r.channel) }}</span>
            </p>
            <p v-if="r.note" class="history-note">{{ r.note }}</p>
            <p v-if="r.correctionReason" class="history-extra">原因 · {{ r.correctionReason }}</p>
            <p v-if="r.attemptKey" class="history-extra">作业标识 · {{ r.attemptKey }}</p>
            <p v-if="r.supersedesId" class="history-extra">替代记录 · {{ r.supersedesId }}</p>
            <p v-if="r.replacesVoidId" class="history-extra">衔接作废记录 · {{ r.replacesVoidId }}</p>
          </li>
        </ol>

        <button v-if="next" type="button" class="text-button" :disabled="reading" @click="loadHistory(true)">
          更早记录
        </button>
      </section>
      <section class="linked-tasks-section">
        <h3>关联任务 ({{ record.totalLinkedTasks }})</h3>
        <p v-if="!record.totalLinkedTasks" class="muted">暂无可见关联任务</p>
        <ul v-else class="linked-task-list">
          <li v-for="t in record.linkedTasks" :key="t.taskId" class="linked-task-row">
            <div class="linked-task-main">
              <button type="button" class="task-link" @click="emit('open-task', t.projectId, t.taskId)">
                {{ t.title }}
              </button>
              <span class="project-pill">{{ t.projectName }}</span>
            </div>
            <div class="linked-task-meta">
              <small>
                {{ t.linksWholeRelease ? '关联版本 ' : '' }}
                {{ t.resultIds.length ? '关联 ' + t.resultIds.length + ' 条环境结果' : '' }}
              </small>
              <span class="status-pill" :class="'status-' + t.status">
                <span class="status-dot" aria-hidden="true" />
                {{ statusLabel(t.status) }}
              </span>
            </div>
          </li>
        </ul>

        <button v-if="record.nextTaskCursor" type="button" class="text-button" :disabled="loadingTasks" @click="moreTasks">
          更多关联任务
        </button>
      </section>
    </article>
  </ElDialog>
</template>

<style scoped>
.release-detail {
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  min-width: 0;
  gap: 14px;
  overflow-wrap: anywhere;
}

.release-detail:not(.is-compact) > .actions {
  position: sticky;
  top: -16px;
  z-index: 2;
  padding: 8px 0;
  background: var(--surface);
  border-bottom: 1px solid var(--line-soft);
}

.release-head {
  display: grid;
  gap: 8px;
}

.badge-row {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
}

.project-pill {
  padding: 2px 8px;
  border-radius: 5px;
  background: #f3f4f6;
  color: var(--ink-2);
  font-size: 11.5px;
  font-weight: 550;
}

.site-pill {
  padding: 2px 8px;
  min-height: 24px;
  border: 1px solid #cce2dc;
  border-radius: 999px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 11.5px;
  font-weight: 550;
}

.site-pill.restricted {
  border-color: var(--line);
  background: var(--canvas);
  color: var(--muted);
}

.void-pill {
  padding: 2px 7px;
  border-radius: 5px;
  background: #fef2f2;
  color: var(--danger);
  font-size: 11px;
  font-weight: 600;
}

.release-detail h2 {
  margin: 0;
  font-size: 18px;
  font-weight: 700;
  color: var(--ink);
}

.release-detail h3 {
  margin: 0;
  font-size: 13px;
  font-weight: 650;
  color: var(--ink);
}

.reg-meta,
.void-meta,
.muted {
  margin: 0;
  color: var(--muted);
  font-size: 12px;
}

.void-meta {
  color: var(--danger);
}

.actions {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
  margin-top: 2px;
}

.action-btn {
  min-height: var(--ctrl-h, 30px);
  padding: 0 12px;
  font-size: var(--ctrl-font, 12.5px);
}

.danger-btn {
  border-color: #f3c4c0;
  color: var(--danger);
}

.danger-btn:hover {
  background: #fef2f2;
}

.copy-notice {
  margin: 0;
  color: var(--accent);
  font-size: 12px;
}

.focused-card {
  padding: 12px 14px;
  border: 1px solid #b6d3cf;
  border-radius: 8px;
  background: var(--accent-soft);
  display: grid;
  gap: 4px;
  font-size: 12.5px;
}

.focused-card p {
  margin: 0;
}

.env-section {
  padding: 12px 14px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--sidebar);
  display: grid;
  gap: 10px;
}

.env-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(175px, 1fr));
  gap: 8px;
}

.env-card {
  display: grid;
  gap: 5px;
  justify-items: start;
  padding: 10px 12px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--surface);
}

.env-name {
  font-size: 12.5px;
  color: var(--ink);
}

.env-pill {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 2px 8px;
  border-radius: 999px;
  font-size: 11.5px;
  font-weight: 600;
}

.env-dot {
  width: 6px;
  height: 6px;
  border-radius: 999px;
}

.env-ok { background: #ecfdf3; color: #15803d; }
.env-ok .env-dot { background: #16a34a; }
.env-warn { background: #fef3c7; color: #b45309; }
.env-warn .env-dot { background: #d97706; }
.env-fail { background: #fef2f2; color: var(--danger); }
.env-fail .env-dot { background: var(--danger); }

.tabular {
  color: var(--muted);
  font-size: 11.5px;
  font-variant-numeric: tabular-nums;
}

.history-section,
.linked-tasks-section {
  display: grid;
  gap: 10px;
}

.section-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 8px;
}

.env-filter {
  display: flex;
  align-items: center;
  gap: 6px;
}

.env-filter input {
  width: 150px;
  min-height: var(--ctrl-h, 28px);
  font-size: var(--ctrl-font, 12px);
}

.filter-btn {
  min-height: var(--ctrl-h, 28px);
  padding: 0 10px;
  font-size: 12px;
}

.history-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: grid;
  gap: 8px;
}

.history-card {
  padding: 10px 12px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--surface);
  display: grid;
  gap: 4px;
}

.history-top {
  display: flex;
  align-items: baseline;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 6px 12px;
}

.history-top strong {
  color: var(--ink);
  font-size: 13px;
}

.history-links {
  display: inline-flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
}

.link-btn {
  border: 0;
  padding: 2px 4px;
  background: transparent;
  color: var(--accent);
  font-size: 12px;
  font-weight: 550;
  text-decoration: none;
  min-height: 24px;
}

.link-btn:hover {
  text-decoration: underline;
}

.link-btn.danger {
  color: var(--danger);
}

.history-meta {
  margin: 0;
  display: flex;
  flex-wrap: wrap;
  gap: 4px 12px;
  color: var(--muted);
  font-size: 11.5px;
}

.history-note {
  margin: 2px 0 0;
  color: var(--ink-2);
  font-size: 12.5px;
}

.history-extra {
  margin: 0;
  color: var(--muted);
  font-size: 12px;
}

.linked-task-list {
  list-style: none;
  margin: 0;
  padding: 0;
  border: 1px solid var(--line);
  border-radius: 8px;
  overflow: hidden;
}

.linked-task-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 8px;
  padding: 9px 12px;
  border-bottom: 1px solid var(--line-soft);
  background: var(--surface);
}

.linked-task-row:last-child {
  border-bottom: 0;
}

.linked-task-main,
.linked-task-meta {
  display: inline-flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
}

.task-link {
  border: 0;
  padding: 0;
  background: transparent;
  color: var(--accent);
  font-size: 13px;
  font-weight: 600;
  text-align: left;
}

.task-link:hover {
  text-decoration: underline;
}

.linked-task-meta small {
  color: var(--muted);
  font-size: 11.5px;
}

.status-pill {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 2px 8px;
  border-radius: 999px;
  font-size: 11px;
  font-weight: 600;
}

.status-dot {
  width: 6px;
  height: 6px;
  border-radius: 999px;
}

.status-todo { background: #f3f4f6; color: #4b5563; }
.status-todo .status-dot { background: #9ca3af; }
.status-in_progress { background: var(--accent-soft); color: var(--accent); }
.status-in_progress .status-dot { background: var(--accent); }
.status-done { background: #ecfdf3; color: #15803d; }
.status-done .status-dot { background: #16a34a; }
.status-canceled { background: #f4f4f5; color: #71717a; }
.status-canceled .status-dot { background: #a1a1aa; }

.alert-box {
  margin: 0;
  padding: 8px 12px;
  border-radius: 6px;
  background: #fbeceb;
  color: var(--danger);
  font-size: 12.5px;
}

.release-detail.is-compact .action-btn,
.release-detail.is-compact .filter-btn,
.release-detail.is-compact .link-btn,
.release-detail.is-compact .task-link {
  min-height: var(--tap-min, 44px);
}
</style>
