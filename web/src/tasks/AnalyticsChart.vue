<script setup lang="ts">
import { computed, ref } from 'vue'
import UiIcon from '../shared/UiIcon.vue'
import TaskStatusMark from './TaskStatusMark.vue'
import { formatted, groupLabel, label, timeText, type Group, type Run } from './analyticsApi'

const props = defineProps<{ run: Run; embedded?: boolean }>()
const emit = defineEmits<{ drill: [group: Group] }>()

const showTable = ref(false)
const ratio = computed(() => props.run.metric === 'deploymentSuccessRate')
const numericValues = computed(() => props.run.groups.map(g => g.value ?? 0))
const minValue = computed(() => (ratio.value ? 0 : Math.min(0, ...numericValues.value)))
const maxValue = computed(() => (ratio.value ? 1 : Math.max(0, ...numericValues.value)))
const maxAbs = computed(() => (ratio.value ? 1 : Math.max(1, ...numericValues.value.map(v => Math.abs(v)))))
const valueSpan = computed(() => Math.max(1, maxValue.value - minValue.value))
const zeroY = computed(() => 146 - (132 * (0 - minValue.value)) / valueSpan.value)
const dateKey = computed(() => props.run.groupBy.find(dim => dim.grain)?.field ?? '')
const category = computed(() => props.run.groupBy.find(dim => !dim.grain)?.field)
const dates = computed(() =>
  Array.from(new Set(props.run.groups.map(group => group.groupKey[dateKey.value]))).sort(),
)
const palette = ['#0b6b5f', '#2563eb', '#d97706', '#7c3aed', '#16a34a', '#dc2626']

const lines = computed(() => {
  if (props.run.presentation !== 'line') return []
  const grouped = new Map<string, { name: string; data: Map<string, Group> }>()
  for (const group of props.run.groups) {
    const key = category.value ? group.groupKey[category.value] : props.run.metric
    const name = category.value ? group.labels[category.value] : label(props.run.metric)
    if (!grouped.has(key)) grouped.set(key, { name, data: new Map() })
    grouped.get(key)!.data.set(group.groupKey[dateKey.value], group)
  }
  return Array.from(grouped, ([key, { name, data }], index) => {
    let previous = false
    let path = ''
    const points: { x: number; y: number; group: Group }[] = []
    dates.value.forEach((date, i) => {
      const group = data.get(date)
      if (group?.value == null) {
        previous = false
        return
      }
      const x = dates.value.length === 1 ? 300 : 16 + (568 * i) / (dates.value.length - 1)
      const y = 146 - (132 * (group.value - minValue.value)) / valueSpan.value
      path += (previous ? ' L' : ' M') + x + ' ' + y
      points.push({ x, y, group })
      previous = true
    })
    return { key, name, path, points, color: palette[index % palette.length] }
  })
})
</script>

<template>
  <section class="chart" :class="{ 'is-embedded': embedded }" :aria-label="label(run.metric)">
    <div class="kpi-card">
      <div class="metric">
        <span class="metric-label">{{ label(run.metric) }}</span>
        <button type="button" class="metric-value" @click="emit('drill', run.totals)">
          {{ formatted(run.totals, ratio) }}
        </button>
        <small v-if="ratio" class="metric-sub">
          成功 {{ run.totals.numerator }} / 部署 {{ run.totals.denominator }}
        </small>
      </div>
      <p class="time">
        统计于 {{ timeText(run.asOf) }} · 上海时间
        <span v-if="run.resolvedRange">· {{ run.resolvedRange.from }} 至 {{ run.resolvedRange.to }}</span>
      </p>
    </div>

    <template v-if="run.presentation !== 'number' && run.groupBy.length">
      <p v-if="!run.groups.length" class="empty-data">当前条件下暂无数据</p>

      <div v-if="run.presentation === 'bar' && run.groups.length" class="chart-card bars">
        <button
          v-for="group in run.groups"
          :key="JSON.stringify(group.groupKey)"
          type="button"
          class="bar-row"
          @click="emit('drill', group)"
        >
          <span class="bar-name">
            <TaskStatusMark v-if="category === 'status' && group.groupKey.status"
              :category="group.groupKey.status" />
            <span>{{ groupLabel(run, group) }}</span>
          </span>
          <span class="track">
            <i
              :class="{ negative: (group.value ?? 0) < 0 }"
              :style="{ width: (Math.abs(group.value ?? 0) / maxAbs) * 100 + '%' }"
            />
          </span>
          <b class="bar-val" :class="{ negative: (group.value ?? 0) < 0 }">{{ formatted(group, ratio) }}</b>
          <UiIcon name="right" :size="14" />
        </button>
      </div>

      <figure v-if="run.presentation === 'line' && dates.length" class="chart-card line-card">
        <svg viewBox="0 0 600 154" role="group" :aria-label="label(run.metric) + '趋势'">
          <line
            v-for="y in [14, 80, 146]"
            :key="y"
            x1="16"
            x2="584"
            :y1="y"
            :y2="y"
            stroke="currentColor"
            opacity=".12"
          />
          <line
            v-if="minValue < 0"
            x1="16"
            x2="584"
            :y1="zeroY"
            :y2="zeroY"
            stroke="var(--danger, #b91c1c)"
            stroke-dasharray="4 3"
            opacity=".45"
          />
          <g v-for="line in lines" :key="line.key">
            <path :d="line.path" fill="none" :stroke="line.color" stroke-width="2.2" />
            <circle
              v-for="p in line.points"
              :key="p.x"
              :cx="p.x"
              :cy="p.y"
              r="3.5"
              :fill="line.color"
              role="button"
              tabindex="0"
              class="point"
              :aria-label="groupLabel(run, p.group) + ' · ' + formatted(p.group, ratio)"
              @click="emit('drill', p.group)"
              @keydown.enter.prevent="emit('drill', p.group)"
              @keydown.space.prevent="emit('drill', p.group)"
            >
              <title>{{ groupLabel(run, p.group) }} · {{ formatted(p.group, ratio) }}</title>
            </circle>
          </g>
        </svg>
        <div class="axis">
          <span>{{ dates[0] }}</span>
          <span>{{ dates.at(-1) }}</span>
        </div>
        <figcaption>
          <span v-for="line in lines" :key="line.key" class="legend-item">
            <i :style="{ background: line.color }" />
            {{ line.name }}
          </span>
        </figcaption>
      </figure>

      <div v-if="run.presentation !== 'table' && run.groups.length" class="table-toggle-row">
        <button
          type="button"
          class="secondary-button toggle-table-btn"
          :aria-expanded="showTable"
          @click="showTable = !showTable"
        >
          {{ showTable ? '收起' : '查看' }}数据表
        </button>
      </div>

      <div v-if="run.presentation === 'table' || showTable" class="scroll">
        <table class="summary-table">
          <thead>
            <tr>
              <th v-for="dim in run.groupBy" :key="dim.field">{{ label(dim.field) }}</th>
              <th>{{ label(run.metric) }}</th>
              <th v-if="ratio">成功 / 部署</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="group in run.groups" :key="JSON.stringify(group.groupKey)">
              <td v-for="dim in run.groupBy" :key="dim.field">
                {{
                  group.labels[dim.field] === group.groupKey[dim.field]
                    && ['status', 'outcome', 'action'].includes(dim.field)
                    ? label(group.labels[dim.field])
                    : group.labels[dim.field]
                }}
              </td>
              <td>
                <button type="button" class="table-drill-btn" @click="emit('drill', group)">
                  {{ formatted(group, ratio) }}
                </button>
              </td>
              <td v-if="ratio" class="tabular">{{ group.numerator }} / {{ group.denominator }}</td>
            </tr>
          </tbody>
        </table>
      </div>
    </template>
  </section>
</template>

<style scoped>
.chart {
  display: grid;
  gap: 12px;
  min-width: 0;
}

.chart.is-embedded {
  gap: 10px;
}

.chart.is-embedded .kpi-card {
  padding: 0 0 8px;
  border: 0;
  border-bottom: 1px solid var(--line-soft);
  border-radius: 0;
  background: transparent;
}

.chart.is-embedded .metric-value {
  font-size: 22px;
}

.chart.is-embedded .chart-card {
  padding: 0;
  border: 0;
  border-radius: 0;
  background: transparent;
}

.kpi-card {
  display: flex;
  align-items: flex-end;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 8px 16px;
  padding: 12px 14px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--sidebar);
}

.metric {
  display: flex;
  align-items: baseline;
  gap: 10px;
  flex-wrap: wrap;
}

.metric-label {
  color: var(--muted);
  font-size: 12px;
  font-weight: 600;
}

.metric-value {
  line-height: 1.15;
  font-size: 28px;
  font-weight: 700;
  font-variant-numeric: tabular-nums;
  background: transparent;
  border: 0;
  padding: 0;
  color: var(--ink);
  cursor: pointer;
}

.metric-value:hover {
  color: var(--accent);
}

.metric-sub,
.time,
.axis {
  margin: 0;
  color: var(--muted);
  font-size: 11.5px;
  font-variant-numeric: tabular-nums;
}

.chart-card {
  padding: 12px 14px;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface);
}

.bars {
  display: grid;
  gap: 4px;
  max-height: 24rem;
  overflow: auto;
}

.bar-row {
  width: 100%;
  display: grid;
  align-items: center;
  grid-template-columns: minmax(82px, 1fr) 2.2fr auto 14px;
  min-height: var(--tap-min, 40px);
  gap: 10px;
  text-align: left;
  background: transparent;
  border: 0;
  border-radius: 6px;
  padding: 7px 8px;
  color: var(--ink);
  font-size: 12.5px;
}

.bar-row:hover {
  background: var(--accent-wash);
}

.bar-name {
  display: flex;
  align-items: center;
  gap: 7px;
}
.bar-name > span:last-child {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.track {
  background: var(--canvas);
  height: 12px;
  border-radius: 3px;
  overflow: hidden;
}

.track i {
  display: block;
  background: var(--accent);
  height: 100%;
  border-radius: 3px;
}

.track i.negative {
  background: var(--danger, #b91c1c);
}

.bar-val {
  font-size: 12.5px;
  font-weight: 650;
  font-variant-numeric: tabular-nums;
  color: var(--ink);
}

.bar-val.negative {
  color: var(--danger, #b91c1c);
}

.line-card {
  margin: 0;
  max-width: 52rem;
}

.chart svg {
  width: 100%;
  max-height: 15rem;
}

.point {
  cursor: pointer;
}

.point:focus-visible {
  stroke: currentColor;
  stroke-width: 3;
}

.axis,
figcaption {
  display: flex;
  justify-content: space-between;
  margin-top: 6px;
}

figcaption {
  justify-content: flex-start;
  gap: 12px;
  flex-wrap: wrap;
}

.legend-item {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  color: var(--ink-2);
  font-size: 11.5px;
}

.legend-item i {
  display: inline-block;
  width: 8px;
  height: 8px;
  border-radius: 999px;
}

.table-toggle-row {
  display: flex;
}

.toggle-table-btn {
  min-height: var(--ctrl-h, 28px);
  padding: 0 10px;
  font-size: 12px;
}

.scroll {
  max-height: 24rem;
  overflow: auto;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--surface);
}

.summary-table {
  border-collapse: collapse;
  width: 100%;
  text-align: left;
  font-size: 12.5px;
}

.summary-table th {
  padding: 8px 12px;
  border-bottom: 1px solid var(--line);
  background: var(--sidebar);
  color: var(--muted);
  font-size: 11.5px;
  font-weight: 600;
}

.summary-table td {
  padding: 9px 12px;
  border-bottom: 1px solid var(--line-soft);
}

.summary-table tbody tr:last-child td {
  border-bottom: 0;
}

.summary-table tbody tr:hover {
  background: #fafcfb;
}

.table-drill-btn {
  color: var(--accent);
  font-weight: 650;
  font-variant-numeric: tabular-nums;
  border: 0;
  padding: 0;
  background: transparent;
}

.table-drill-btn:hover {
  text-decoration: underline;
}

.tabular {
  font-variant-numeric: tabular-nums;
}

.empty-data {
  margin: 0;
  color: var(--muted);
  font-size: 12.5px;
}

@media (max-width: 760px) {
  .metric-value,
  .table-drill-btn {
    min-height: var(--tap-min, 44px);
    display: inline-flex;
    align-items: center;
  }
}
</style>
