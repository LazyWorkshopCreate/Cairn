<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { RouterLink } from 'vue-router'
import UiIcon from '../shared/UiIcon.vue'
import TaskCreateButton from './TaskCreateButton.vue'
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
      <form class="ledger-toolbar" @submit.prevent="query">
        <div class="toolbar-left">
          <TaskCreateButton v-if="createAllowed" label="登记版本" @click="form = { mode: 'create' }" />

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

      <div v-if="rows.length" class="ledger-list">
        <article v-for="r in rows" :key="r.releaseId" class="ledger-row">
          <div class="release-title-row">
            <button type="button" class="release-link" @click="open(r)">
              {{ r.component }} · {{ r.version }}
            </button>
            <span v-if="r.voidedAt" class="void-pill">已作废</span>
            <small class="release-sub">{{ channelName(r.channel) }}</small>
          </div>
          <dl class="release-info">
            <dt>所属项目</dt>
            <dd>{{ r.projectName }}</dd>
            <dt>登记信息</dt>
            <dd class="person-cell">
              <span class="avatar-dot" :class="avatarTone(r.registeredBy || r.registeredByDisplayName)" aria-hidden="true">
                {{ avatarChar(r.registeredByDisplayName || '未') }}
              </span>
              <span>{{ r.registeredByDisplayName || '未知用户' }}</span>
              <time :datetime="r.registeredAt" class="time-text">{{ formatDateTime(r.registeredAt) }}</time>
            </dd>
            <template v-if="r.latestEnvironments?.length">
              <dt>最近环境结果</dt>
              <dd class="env-list">
                <span v-for="env in r.latestEnvironments" :key="env.environment" class="env-pill"
                  :class="'env-' + envTone(env.action, env.outcome)" :title="formatDateTime(env.occurredAt)">
                  <span class="env-dot" aria-hidden="true" />
                  {{ envSummaryText(env) }}
                </span>
              </dd>
            </template>
          </dl>
          <span v-if="r.siteRestricted" class="muted-text">受限站点</span>
          <RouterLink v-else-if="r.siteId" class="site-link" :to="'/sites/' + encodeURIComponent(r.siteId)">
            <UiIcon name="sites" :size="16" /> 查看站点 · {{ r.siteTitle }}
          </RouterLink>
          <span v-else-if="r.siteTitle" class="muted-text">{{ r.siteTitle }}</span>
        </article>
      </div>

      <button v-if="next" type="button" class="secondary-button more" :disabled="busy" @click="load(true)">
        加载更多版本
      </button>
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
.ledger-content {
  grid-template-columns: minmax(0, 1fr);
  display: grid;
  align-content: start;
  min-width: 0;
  gap: 12px;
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

.ledger-list {
  max-width: 920px;
  overflow-wrap: anywhere;
}
.ledger-row {
  padding: 14px 0;
  border-bottom: 1px solid var(--line);
}
.release-info {
  display: grid;
  grid-template-columns: auto minmax(0, 1fr);
  align-items: center;
  gap: 10px;
  font-size: 13px;
  margin: 10px 0;
}
.release-info dt { color: var(--muted); }
.release-info dd { text-align: right; margin: 0; }
.site-link {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-size: 13px;
  color: var(--accent);
  min-height: 34px;
  text-decoration: none;
}
.site-link:hover { text-decoration: underline; }
.site-link svg { flex: none; }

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
  font-size: 16px;
  font-weight: 650;
  text-align: left;
  min-height: 34px;
  overflow-wrap: anywhere;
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

.muted-text {
  color: var(--muted);
  font-size: 12.5px;
}

.env-list {
  display: flex;
  justify-content: end;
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
  display: flex;
  flex-wrap: wrap;
  justify-content: end;
  align-items: center;
  gap: 6px;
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

.ledger.is-compact .site-link,
.ledger.is-compact .query-btn,
.ledger.is-compact .toggle-pill,
.ledger.is-compact .release-link {
  min-height: var(--tap-min, 44px);
  font-size: 14px;
}

</style>
