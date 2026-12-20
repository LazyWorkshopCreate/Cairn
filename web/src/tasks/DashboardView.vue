<script setup lang="ts">
import { randomUuid } from '../shared/uuid'
import { onBeforeUnmount, ref, watch } from 'vue'
import {
  errorText,
  getCatalog,
  label,
  listDefinitions,
  statusOf,
  type Card,
  type Catalog,
  type DashboardRun,
  type DrillTarget,
  type Summary,
} from './analyticsApi'
import AnalyticsChart from './AnalyticsChart.vue'
import ReportSpecEditor from './ReportSpecEditor.vue'

const props = defineProps<{
  scope: string
  editing: boolean
  result?: DashboardRun
  permissionRevision?: number
}>()
const cards = defineModel<Card[]>({ required: true })
const emit = defineEmits<{ drill: [value: DrillTarget]; 'permission-error': [] }>()

const catalog = ref<Catalog>()
const options = ref<Summary[]>([])
const cursor = ref('')
const search = ref('')
const applied = ref('')
const error = ref('')
const busy = ref(false)
let sequence = 0

async function lookup(more = false) {
  const seq = ++sequence
  busy.value = true
  error.value = ''
  if (!more) {
    options.value = []
    cursor.value = ''
  }
  try {
    const [result, metrics] = await Promise.all([
      listDefinitions(props.scope, 'reports', applied.value, more ? cursor.value : ''),
      catalog.value ?? getCatalog(props.scope),
    ])
    if (seq !== sequence) return
    catalog.value = metrics
    options.value = more ? options.value.concat(result.items) : result.items
    cursor.value = result.nextCursor ?? ''
  } catch (err) {
    if (seq !== sequence) return
    error.value = errorText(err)
    if ([403, 404].includes(statusOf(err) ?? 0)) emit('permission-error')
  } finally {
    if (seq === sequence) busy.value = false
  }
}

function move(i: number, by: number) {
  const next = [...cards.value]
  const entry = next.splice(i, 1)[0]!
  next.splice(i + by, 0, entry)
  cards.value = next
}

function reportName(id: string) {
  return props.result?.cards.find(c => c.result.reportId === id)?.reportName ?? id
}

function searchReports() {
  applied.value = search.value.trim()
  void lookup()
}

function addInlineReport() {
  cards.value.push({
    clientKey: randomUuid(),
    newReport: {
      name: '',
      spec: {
        schemaVersion: 1,
        source: 'tasksCurrent',
        metric: 'taskCount',
        presentation: 'number',
        groupBy: [],
        filters: [],
      },
    },
  })
}

watch(
  () => [props.scope, props.editing],
  () => {
    search.value = ''
    applied.value = ''
    if (props.editing) void lookup()
  },
  { immediate: true },
)

onBeforeUnmount(() => {
  sequence++
})
</script>

<template>
  <div v-if="editing" class="dashboard-editor">
    <fieldset class="cards-fieldset">
      <legend>仪表盘卡片（{{ cards.length }} / 12）</legend>
      <p v-if="!cards.length" class="muted">暂无卡片，请从下方选择已有报表或添加新报表。</p>

      <ol v-if="cards.length" class="card-edit-list">
        <li v-for="(c, i) in cards" :key="c.cardId ?? c.clientKey ?? i" class="card-edit-item">
          <strong v-if="c.reportId" class="card-report-name">
            {{ options.find(o => o.id === c.reportId)?.name ?? reportName(c.reportId) }}
          </strong>
          <template v-if="c.newReport && catalog">
            <label>
              新报表名称
              <input v-model="c.newReport.name" required maxlength="120" />
            </label>
            <ReportSpecEditor
              v-model="c.newReport.spec"
              :catalog="catalog"
              :scope="scope"
              :permission-revision="permissionRevision"
            />
          </template>
          <label>
            卡片标题
            <input v-model="c.title" maxlength="120" placeholder="默认使用报表名称" />
          </label>
          <div class="actions">
            <button type="button" class="secondary-button small-btn" :disabled="i === 0" @click="move(i, -1)">上移</button>
            <button type="button" class="secondary-button small-btn" :disabled="i === cards.length - 1" @click="move(i, 1)">下移</button>
            <button type="button" class="text-button danger-text" @click="cards.splice(i, 1)">移除卡片</button>
          </div>
        </li>
      </ol>

      <div class="picker-bar">
        <label class="picker-search">
          选择报表
          <input v-model="search" type="search" @keydown.enter.prevent="searchReports" />
        </label>
        <button type="button" class="secondary-button small-btn" @click="searchReports">搜索报表</button>
        <button type="button" class="secondary-button small-btn" :disabled="!catalog || cards.length >= 12" @click="addInlineReport">
          添加新报表
        </button>
      </div>

      <p v-if="busy" class="muted" role="status">正在读取报表…</p>
      <p v-if="error" class="alert-text" role="alert">{{ error }}</p>
      <p v-if="!error && !busy && !options.length" class="muted">没有可添加的报表</p>

      <div v-if="options.length" class="choices">
        <button
          v-for="o in options"
          :key="o.id"
          type="button"
          class="choice-pill"
          :disabled="cards.length >= 12"
          @click="cards.push({ reportId: o.id })"
        >
          添加 · {{ o.name }}
        </button>
      </div>

      <button v-if="cursor" type="button" class="text-button" :disabled="busy" @click="lookup(true)">更多报表</button>
    </fieldset>
  </div>

  <div v-else-if="result" class="grid">
    <article v-for="card in result.cards" :key="card.cardId" class="dash-card">
      <header class="dash-card-head">
        <h3>{{ card.title || card.reportName }}</h3>
        <span class="card-metric-pill">{{ label(card.result.metric) }}</span>
      </header>
      <div class="dash-card-body">
        <AnalyticsChart embedded :run="card.result" @drill="emit('drill', { run: card.result, group: $event })" />
      </div>
    </article>
  </div>
</template>

<style scoped>
.cards-fieldset {
  padding: 12px 14px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--sidebar);
  display: grid;
  gap: 10px;
  min-width: 0;
}

legend {
  padding: 0 6px;
  font-size: 12.5px;
  font-weight: 650;
  color: var(--ink);
}

.card-edit-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: grid;
  gap: 10px;
}

.card-edit-item {
  padding: 12px;
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--surface);
  display: grid;
  gap: 8px;
}

.card-report-name {
  color: var(--ink);
  font-size: 13px;
}

.card-edit-item label,
.picker-search {
  display: grid;
  gap: 4px;
  margin: 0;
}

.picker-bar,
.actions,
.choices {
  display: flex;
  flex-wrap: wrap;
  align-items: end;
  gap: 8px;
}

.small-btn {
  min-height: var(--ctrl-h, 30px);
  padding: 0 10px;
  font-size: 12px;
}

.choice-pill {
  min-height: var(--ctrl-h, 28px);
  padding: 0 10px;
  border: 1px solid #cce2dc;
  border-radius: 999px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 12px;
  font-weight: 550;
}

.choice-pill:hover:not(:disabled) {
  border-color: var(--accent);
}

.danger-text {
  color: var(--danger);
}

.muted {
  margin: 0;
  color: var(--muted);
  font-size: 12px;
}

.alert-text {
  margin: 0;
  color: var(--danger);
  font-size: 12px;
}

.grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 12px;
}

.dash-card {
  min-width: 0;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface);
  display: flex;
  flex-direction: column;
  overflow: hidden;
}

.dash-card-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 10px 14px;
  border-bottom: 1px solid var(--line-soft);
  background: var(--sidebar);
}

.dash-card-head h3 {
  margin: 0;
  font-size: 13px;
  font-weight: 650;
  color: var(--ink);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.card-metric-pill {
  flex: none;
  padding: 1px 7px;
  border-radius: 5px;
  background: var(--surface);
  border: 1px solid var(--line);
  color: var(--muted);
  font-size: 11px;
  font-weight: 550;
}

.dash-card-body {
  padding: 12px 14px;
  min-width: 0;
}

@media (max-width: 900px) {
  .grid {
    grid-template-columns: minmax(0, 1fr);
  }
}
</style>
