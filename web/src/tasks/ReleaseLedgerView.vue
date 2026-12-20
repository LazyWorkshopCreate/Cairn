<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { api, ApiError } from '../api'
import { layoutState } from '../mobile/layout'
import ReleaseDetailDialog from './ReleaseDetailDialog.vue'
import ReleaseFormDialog from './ReleaseFormDialog.vue'
import {
  envSummaryText,
  envTone,
  releaseList,
  type ReleaseEntry,
  type ReleaseKey,
  type ReleaseMode,
  type ReleaseSummary,
} from './releaseUi'
import {
  avatarChar,
  avatarTone,
  channelName,
  formatDateTime,
  search,
  taskError,
  type Choice,
  type Page,
} from './tasksApi'

const props = defineProps<{
  scope: string
  writableProjects: Choice[]
  detail?: ReleaseKey | null
  permissionRevision?: number
  overlayOnly?: boolean
  detailRevision?: number
}>()

const emit = defineEmits<{
  'open-release': [projectId: string, releaseId: string, resultId?: string]
  'close-release': []
  'open-task': [projectId: string, taskId: string]
  'permission-error': []
}>()

const compact = computed(() => layoutState.level === 'compact')
const component = ref('')
const version = ref('')
const includeVoided = ref(false)
const descendants = ref(true)
const filters = ref({ component: '', version: '' })
const rows = ref<ReleaseSummary[]>([])
const next = ref<string | null>(null)
const busy = ref(false)
const error = ref('')
const revision = ref(0)
const form = ref<{ mode: ReleaseMode; release?: ReleaseSummary; entry?: ReleaseEntry }>()

const createAllowed = computed(() =>
  props.scope === 'all'
    ? props.writableProjects.length > 0
    : props.writableProjects.some(p => p.id === props.scope),
)

let seq = 0
let loadedQuery = ''
let refreshedAt = 0
let paged = false

const base = computed(
  () =>
    releaseList(props.scope)
    + search({
      ...filters.value,
      includeVoided: includeVoided.value,
      includeDescendants: props.scope === 'all' || descendants.value,
    }),
)

async function load(more = false, silent = false) {
  if (props.overlayOnly) {
    seq++
    loadedQuery = ''
    busy.value = false
    return
  }
  if (more && (!next.value || busy.value)) return
  const requestedBase = base.value
  const request = ++seq
  busy.value = true
  error.value = ''
  const cursor = more ? next.value : null
  if (!more && !silent) {
    rows.value = []
    next.value = null
    paged = false
  }
  try {
    const p = await api<Page<ReleaseSummary>>(requestedBase + (cursor ? '&' + new URLSearchParams({ cursor }) : ''))
    if (seq === request) {
      rows.value = more ? [...rows.value, ...p.items] : p.items
      next.value = p.nextCursor
      paged = more
      loadedQuery = requestedBase
      refreshedAt = Date.now()
    }
  } catch (e) {
    if (seq === request) {
      error.value = taskError(e)
      if (e instanceof ApiError && [401, 403, 404].includes(e.status)) {
        rows.value = []
        next.value = null
        emit('permission-error')
      }
    }
  } finally {
    if (seq === request) busy.value = false
  }
}

function query() {
  const changed = component.value.trim() !== filters.value.component || version.value.trim() !== filters.value.version
  filters.value = { component: component.value.trim(), version: version.value.trim() }
  if (!changed) void load()
}

function open(r: ReleaseKey) {
  emit('open-release', r.projectId, r.releaseId, r.resultId)
}

function saved(key: ReleaseKey) {
  const creating = form.value?.mode === 'create'
  form.value = undefined
  revision.value++
  void load()
  if (creating) open(key)
}

function write(mode: ReleaseMode, release: ReleaseSummary, entry?: ReleaseEntry) {
  form.value = { mode, release, entry }
}

watch(base, () => {
  refreshedAt = 0
  void load()
}, { immediate: true })

watch(() => props.permissionRevision, () => {
  rows.value = []
  next.value = null
  refreshedAt = 0
  seq++
  void load()
})

watch(() => props.overlayOnly, hidden => {
  if (hidden) return
  if (loadedQuery !== base.value || !refreshedAt) void load()
  else regain()
})

watch(() => props.scope, () => { form.value = undefined })

watch(() => props.writableProjects, ps => {
  if (form.value?.release && !ps.some(p => p.id === form.value!.release!.projectId)) form.value = undefined
})

function regain() {
  if (document.hidden || props.overlayOnly || props.detail || form.value || paged || busy.value) return
  if (Date.now() - refreshedAt >= 30_000) void load(false, true)
}

onMounted(() => {
  window.addEventListener('online', regain)
  window.addEventListener('focus', regain)
})

onUnmounted(() => {
  seq++
  window.removeEventListener('online', regain)
  window.removeEventListener('focus', regain)
})
</script>

<template>
  <section class="ledger" :class="{ 'is-compact': compact }" aria-label="软件发布台账">
    <div v-if="!overlayOnly" class="ledger-content">

      <div key="releases" class="ledger-releases-pane">
      <form class="ledger-toolbar" @submit.prevent="query">
        <div class="toolbar-left">
          <button
            v-if="createAllowed"
            type="button"
            class="primary-button create-btn"
            @click="form = { mode: 'create' }"
          >
            登记版本
          </button>

          <input
            v-model="component"
            type="search"
            class="toolbar-input"
            aria-label="组件名称"
            placeholder="组件名称…"
          />
          <input
            v-model="version"
            type="search"
            class="toolbar-input version-input"
            aria-label="版本号"
            placeholder="版本号…"
          />

          <button
            v-if="scope !== 'all'"
            type="button"
            class="toggle-pill"
            :aria-pressed="descendants"
            @click="descendants = !descendants"
          >
            含子项目
          </button>
          <button
            type="button"
            class="toggle-pill"
            :aria-pressed="includeVoided"
            @click="includeVoided = !includeVoided"
          >
            含已作废版本
          </button>

          <button type="submit" class="secondary-button query-btn">查询</button>
        </div>
      </form>

      <p v-if="error" class="ledger-alert" role="alert">{{ error }}</p>
      <p v-else-if="busy && !rows.length" class="empty" role="status">正在读取台账…</p>
      <p v-else-if="!rows.length" class="empty">当前范围内没有软件版本。</p>

      <div v-if="rows.length" class="table-wrap">
        <table class="ledger-table">
          <thead>
            <tr>
              <th>组件 / 版本</th>
              <th>所属项目</th>
              <th>关联站点</th>
              <th>最近环境结果</th>
              <th>登记人</th>
              <th>登记时间</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="r in rows" :key="r.releaseId" class="ledger-row">
              <td class="cell-primary">
                <div class="release-title-row">
                  <button type="button" class="release-link" @click="open(r)">
                    {{ r.component }} · {{ r.version }}
                  </button>
                  <span v-if="r.voidedAt" class="void-pill">已作废</span>
                </div>
                <small class="release-sub">{{ channelName(r.channel) }}</small>
              </td>

              <td data-label="所属项目">
                <span class="project-pill">{{ r.projectName }}</span>
              </td>

              <td data-label="关联站点">
                <span v-if="r.siteRestricted" class="muted-text">受限站点</span>
                <span v-else-if="r.siteTitle" class="site-text">{{ r.siteTitle }}</span>
                <span v-else class="muted-text">—</span>
              </td>

              <td data-label="最近环境结果">
                <div v-if="r.latestEnvironments?.length" class="env-list">
                  <span
                    v-for="env in r.latestEnvironments"
                    :key="env.environment"
                    class="env-pill"
                    :class="'env-' + envTone(env.action, env.outcome)"
                    :title="formatDateTime(env.occurredAt)"
                  >
                    <span class="env-dot" aria-hidden="true" />
                    {{ envSummaryText(env) }}
                  </span>
                </div>
                <span v-else class="muted-text">—</span>
              </td>

              <td data-label="登记人">
                <div class="person-cell">
                  <span
                    class="avatar-dot"
                    :class="avatarTone(r.registeredBy || r.registeredByDisplayName)"
                    aria-hidden="true"
                  >
                    {{ avatarChar(r.registeredByDisplayName || '未') }}
                  </span>
                  <span>{{ r.registeredByDisplayName || '未知用户' }}</span>
                </div>
              </td>

              <td data-label="登记时间">
                <span class="time-text">{{ formatDateTime(r.registeredAt) }}</span>
              </td>
            </tr>
          </tbody>
        </table>
      </div>

      <button v-if="next" type="button" class="secondary-button more" :disabled="busy" @click="load(true)">
        加载更多版本
      </button>
      </div>
    </div>

    <ReleaseDetailDialog
      v-if="detail"
      :detail="detail"
      :visible="!form"
      :revision="revision + (permissionRevision ?? 0) + (detailRevision ?? 0)"
      :can-write="writableProjects.some(p => p.id === detail!.projectId)"
      @close="emit('close-release')"
      @action="write"
      @open-task="(p, t) => emit('open-task', p, t)"
      @denied="emit('permission-error')"
    />
    <ReleaseFormDialog
      v-if="form"
      :mode="form.mode"
      :projects="writableProjects"
      :scope="scope"
      :release="form.release"
      :entry="form.entry"
      @saved="saved"
      @close="form = undefined"
    />
  </section>
</template>

<style scoped>
.ledger,
.ledger-content,
.ledger-releases-pane {
  display: grid;
  align-content: start;
  min-width: 0;
  gap: 12px;
}

.ledger-sub-tabs {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
  border-bottom: 1px solid var(--line);
}

.ledger-sub-tabs button {
  flex: none;
  border: 0;
  border-bottom: 2px solid transparent;
  background: transparent;
  padding: 7px 11px;
  color: var(--muted);
  font-size: 12.5px;
  font-weight: 600;
  white-space: nowrap;
  cursor: pointer;
}

.ledger-sub-tabs button.active {
  border-bottom-color: var(--accent);
  color: var(--accent);
  font-weight: 700;
}

.ledger-sub-tabs button:focus-visible {
  outline: 2px solid var(--focus-ring, #55ada5);
  outline-offset: -2px;
  border-radius: 4px;
}

.ledger-toolbar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 8px;
}

.toolbar-left {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
}

.create-btn,
.query-btn {
  min-height: var(--ctrl-h, 30px);
  height: var(--ctrl-h, 30px);
  padding: 0 12px;
  font-size: var(--ctrl-font, 12px);
}

.toolbar-input {
  min-height: var(--ctrl-h, 30px);
  height: var(--ctrl-h, 30px);
  padding: 0 9px;
  width: 152px;
  font-size: var(--ctrl-font, 12px);
}

.version-input {
  width: 120px;
}

.toggle-pill {
  display: inline-flex;
  align-items: center;
  min-height: var(--ctrl-h, 30px);
  height: var(--ctrl-h, 30px);
  padding: 0 10px;
  border: 1px solid var(--line);
  border-radius: var(--control-radius);
  background: var(--canvas);
  color: var(--ink-2);
  font-size: var(--ctrl-font, 12px);
  font-weight: 550;
  white-space: nowrap;
}

.toggle-pill[aria-pressed='true'] {
  border-color: #b6d3cf;
  background: var(--accent-soft);
  color: var(--accent);
  font-weight: 600;
}

.table-wrap {
  width: 100%;
  overflow-x: auto;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface);
}

.ledger-table {
  width: 100%;
  border-collapse: collapse;
  text-align: left;
  font-size: 13px;
}

.ledger-table thead th {
  padding: 9px 12px;
  border-bottom: 1px solid var(--line);
  background: var(--sidebar);
  color: var(--muted);
  font-size: 11.5px;
  font-weight: 600;
  white-space: nowrap;
}

.ledger-table tbody td {
  padding: 11px 12px;
  border-bottom: 1px solid var(--line-soft);
  vertical-align: middle;
}

.ledger-table tbody tr:last-child td {
  border-bottom: 0;
}

.ledger-row:hover {
  background: #fafcfb;
}

.release-title-row {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
}

.release-link {
  border: 0;
  padding: 0;
  background: transparent;
  color: var(--ink);
  font-size: 13.5px;
  font-weight: 650;
  text-align: left;
  min-height: 24px;
}

.release-link:hover {
  color: var(--accent);
}

.void-pill {
  padding: 1px 6px;
  border-radius: 5px;
  background: #fef2f2;
  color: var(--danger);
  font-size: 11px;
  font-weight: 600;
}

.release-sub {
  display: block;
  margin-top: 2px;
  color: var(--muted);
  font-size: 11.5px;
}

.project-pill {
  display: inline-flex;
  align-items: center;
  padding: 2px 8px;
  border-radius: 6px;
  background: #f3f4f6;
  color: var(--ink-2);
  font-size: 11.5px;
  font-weight: 550;
  white-space: nowrap;
}

.site-text {
  color: var(--accent);
  font-size: 12.5px;
  font-weight: 550;
}

.muted-text {
  color: var(--muted);
  font-size: 12.5px;
}

.env-list {
  display: flex;
  flex-wrap: wrap;
  gap: 5px;
}

.env-pill {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  padding: 2px 8px;
  border-radius: 999px;
  font-size: 11.5px;
  font-weight: 600;
  white-space: nowrap;
}

.env-dot {
  width: 6px;
  height: 6px;
  border-radius: 999px;
  flex: none;
}

.env-ok {
  background: #ecfdf3;
  color: #15803d;
}
.env-ok .env-dot { background: #16a34a; }

.env-warn {
  background: #fef3c7;
  color: #b45309;
}
.env-warn .env-dot { background: #d97706; }

.env-fail {
  background: #fef2f2;
  color: var(--danger);
}
.env-fail .env-dot { background: var(--danger); }

.person-cell {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  white-space: nowrap;
  font-size: 12.5px;
  color: var(--ink);
}

.avatar-dot {
  display: inline-grid;
  place-items: center;
  width: 22px;
  height: 22px;
  border-radius: 999px;
  font-size: 11px;
  font-weight: 650;
  flex: none;
}

.tone-teal { background: #e3f2ee; color: #0b6b5f; }
.tone-blue { background: #e8f1fd; color: #1d4ed8; }
.tone-violet { background: #f1ebfe; color: #6d28d9; }
.tone-amber { background: #fef3c7; color: #b45309; }
.tone-emerald { background: #dcfce7; color: #15803d; }

.time-text {
  color: var(--muted);
  font-size: 12px;
  font-variant-numeric: tabular-nums;
  white-space: nowrap;
}

.ledger-alert {
  margin: 0;
  padding: 8px 12px;
  border-radius: 6px;
  background: #fbeceb;
  color: var(--danger);
  font-size: 12.5px;
}

.empty {
  margin: 0;
  padding: 20px 4px;
  color: var(--muted);
  font-size: 13px;
}

.more {
  justify-self: center;
}

.ledger.is-compact .toolbar-input {
  flex: 1 1 140px;
  min-height: var(--tap-min, 44px);
  font-size: var(--mobile-font-body, 16px);
}

.ledger.is-compact .create-btn,
.ledger.is-compact .query-btn,
.ledger.is-compact .toggle-pill,
.ledger.is-compact .release-link {
  min-height: var(--tap-min, 44px);
  font-size: 14px;
}

.ledger.is-compact .table-wrap {
  border: 0;
  background: transparent;
  overflow: visible;
}

.ledger.is-compact .ledger-table thead {
  display: none;
}

.ledger.is-compact .ledger-table,
.ledger.is-compact .ledger-table tbody {
  display: grid;
  gap: 10px;
}

.ledger.is-compact .ledger-row {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 8px 10px;
  padding: 12px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface);
}

.ledger.is-compact .ledger-table tbody td {
  padding: 0;
  border: 0;
}

.ledger.is-compact .cell-primary {
  grid-column: 1 / -1;
}

.ledger.is-compact td[data-label] {
  display: flex;
  flex-direction: column;
  gap: 2px;
}

.ledger.is-compact td[data-label]::before {
  content: attr(data-label);
  color: var(--muted);
  font-size: 11px;
}

@media (max-width: 760px) {
  .table-wrap {
    border: 0;
    background: transparent;
    overflow: visible;
  }
  .ledger-table thead { display: none; }
  .ledger-table, .ledger-table tbody { display: grid; gap: 10px; }
  .ledger-row {
    display: grid;
    grid-template-columns: repeat(2, minmax(0, 1fr));
    gap: 8px 10px;
    padding: 12px;
    border: 1px solid var(--line);
    border-radius: 10px;
    background: var(--surface);
  }
  .ledger-table tbody td { padding: 0; border: 0; }
  .cell-primary { grid-column: 1 / -1; }
}
</style>
