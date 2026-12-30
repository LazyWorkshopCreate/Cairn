<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import UiIcon from '../shared/UiIcon.vue'
import { TREND_METRICS, TREND_RANGES, type TrendMetric, type TrendPoint, type TrendRange } from './studioData'

const props = defineProps<{
  points: TrendPoint[]
  range: TrendRange
  metric: TrendMetric
  unit: string
  empty?: boolean
}>()

const emit = defineEmits<{
  'update:range': [value: TrendRange]
  'update:metric': [value: TrendMetric]
  select: [point: TrendPoint]
}>()

const WIDTH = 640
const HEIGHT = 196
const LEFT = 40
const RIGHT = 624
const TOP = 16
const BOTTOM = 166

const hovered = ref<number | null>(null)
const selected = ref<number | null>(null)
const activeIndex = computed(() => hovered.value ?? selected.value)

watch(() => [props.range, props.metric, props.points] as const, () => {
  hovered.value = null
  selected.value = null
})

const positiveMax = computed(() => {
  const max = Math.max(1, ...props.points.map(point => point.value))
  return Math.ceil(max / 5) * 5
})
const negativeMax = computed(() => Math.max(1, ...props.points.map(point => -point.reversal)))
const hasNegative = computed(() => props.points.some(point => point.reversal < 0))
const negativeBand = computed(() => hasNegative.value ? 34 : 0)
const zeroY = computed(() => BOTTOM - negativeBand.value)
const positiveHeight = computed(() => zeroY.value - TOP)

function xAt(index: number) {
  return LEFT + (index * (RIGHT - LEFT)) / Math.max(1, props.points.length - 1)
}
function yAt(value: number) {
  return zeroY.value - (value / positiveMax.value) * positiveHeight.value
}
function yBar(reversal: number) {
  return zeroY.value + (Math.abs(reversal) / negativeMax.value) * negativeBand.value
}

const coords = computed(() => props.points.map((point, index) => ({
  x: xAt(index),
  y: yAt(point.value),
  point,
  index,
})))

function clamp(value: number, min: number, max: number) {
  return Math.min(max, Math.max(min, value))
}

const linePath = computed(() => {
  const items = coords.value
  if (!items.length) return ''
  if (items.length === 1) return `M ${items[0].x} ${items[0].y}`
  let path = `M ${items[0].x.toFixed(1)} ${items[0].y.toFixed(1)}`
  for (let i = 0; i < items.length - 1; i++) {
    const p0 = items[Math.max(0, i - 1)]
    const p1 = items[i]
    const p2 = items[i + 1]
    const p3 = items[Math.min(items.length - 1, i + 2)]
    const c1x = clamp(p1.x + (p2.x - p0.x) / 6, LEFT, RIGHT)
    const c1y = clamp(p1.y + (p2.y - p0.y) / 6, TOP, zeroY.value)
    const c2x = clamp(p2.x - (p3.x - p1.x) / 6, LEFT, RIGHT)
    const c2y = clamp(p2.y - (p3.y - p1.y) / 6, TOP, zeroY.value)
    path += ` C ${c1x.toFixed(1)} ${c1y.toFixed(1)}, ${c2x.toFixed(1)} ${c2y.toFixed(1)}, ${p2.x.toFixed(1)} ${p2.y.toFixed(1)}`
  }
  return path
})

const areaPath = computed(() => {
  if (!coords.value.length) return ''
  const first = coords.value[0]
  const last = coords.value[coords.value.length - 1]
  return `${linePath.value} L ${last.x.toFixed(1)} ${zeroY.value.toFixed(1)} L ${first.x.toFixed(1)} ${zeroY.value.toFixed(1)} Z`
})

const bars = computed(() => props.points
  .map((point, index) => ({ point, index, x: xAt(index), y: yBar(point.reversal) }))
  .filter(bar => bar.point.reversal < 0))

const gridLines = computed(() => [
  { value: positiveMax.value, y: TOP },
  { value: Math.round(positiveMax.value / 2), y: TOP + positiveHeight.value / 2 },
  { value: 0, y: zeroY.value },
])

const activePoint = computed(() => activeIndex.value == null ? null : props.points[activeIndex.value] ?? null)
const selectedPoint = computed(() => selected.value == null ? null : props.points[selected.value] ?? null)

const tooltipStyle = computed(() => {
  if (activeIndex.value == null) return {}
  const item = coords.value[activeIndex.value]
  if (!item) return {}
  const xPct = (item.x / WIDTH) * 100
  const yPct = (item.y / HEIGHT) * 100
  const below = item.y < 62
  return {
    '--tooltip-left': `${xPct.toFixed(2)}%`,
    top: below ? `calc(${yPct.toFixed(2)}% + 10px)` : `calc(${yPct.toFixed(2)}% - 8px)`,
    transform: below ? 'translate(-50%, 0)' : 'translate(-50%, -100%)',
  }
})

function focusPoint(index: number) {
  hovered.value = index
}
function blurPoint() {
  hovered.value = null
}
function pickPoint(index: number) {
  selected.value = index
  const point = props.points[index]
  if (point) emit('select', point)
}
function handleKey(event: KeyboardEvent, index: number) {
  if (event.key === 'Enter' || event.key === ' ') {
    event.preventDefault()
    pickPoint(index)
  } else if (event.key === 'ArrowRight' || event.key === 'ArrowLeft') {
    event.preventDefault()
    const next = clamp(index + (event.key === 'ArrowRight' ? 1 : -1), 0, props.points.length - 1)
    pickPoint(next)
    const target = document.querySelector<SVGGElement>(`[data-testid="trend-point"][data-index="${next}"]`)
    target?.focus()
  }
}

function tickLabel(index: number) {
  if (props.points.length <= 1) return props.points[index]?.date ?? ''
  if (index === 0 || index === props.points.length - 1 || index === Math.floor(props.points.length / 2)) {
    return props.points[index]?.date ?? ''
  }
  return ''
}
</script>

<template>
  <section class="trend-card" aria-label="态势趋势图">
    <header class="chart-head">
      <div class="chart-title">
        <span class="eyebrow">态势趋势</span>
        <h2>活动与冲正基准</h2>
      </div>
      <div class="chart-controls">
        <div class="segmented" role="group" aria-label="时间范围">
          <button v-for="item in TREND_RANGES" :key="item.key" type="button"
            :class="{ active: range === item.key }" :aria-pressed="range === item.key"
            @click="emit('update:range', item.key)">{{ item.label }}</button>
        </div>
        <div class="segmented metric-switch" role="group" aria-label="指标层">
          <button v-for="item in TREND_METRICS" :key="item.key" type="button"
            :class="{ active: metric === item.key }" :aria-pressed="metric === item.key"
            @click="emit('update:metric', item.key)">{{ item.label }}</button>
        </div>
      </div>
    </header>

    <div class="chart-surface">
      <svg :viewBox="`0 0 ${WIDTH} ${HEIGHT}`" role="group"
        :aria-label="`${TREND_METRICS.find(m => m.key === metric)?.label}趋势，可聚焦数据点查看读数`">
        <defs>
          <linearGradient id="studio-trend-fill" x1="0" y1="0" x2="0" y2="1">
            <stop offset="0%" stop-color="#0B6B5F" stop-opacity=".20" />
            <stop offset="100%" stop-color="#0B6B5F" stop-opacity=".01" />
          </linearGradient>
        </defs>

        <g class="grid">
          <line v-for="line in gridLines" :key="line.value" :x1="LEFT" :x2="RIGHT"
            :y1="line.y" :y2="line.y" :class="{ 'zero-line': line.value === 0 }" />
          <text v-for="line in gridLines" :key="`t-${line.value}`" :x="LEFT - 8"
            :y="line.y + 3.5" text-anchor="end" class="axis-value">{{ line.value }}</text>
        </g>

        <g class="reversal-bars">
          <rect v-for="bar in bars" :key="`bar-${bar.index}`"
            :x="bar.x - 7" :y="zeroY" width="14" :height="Math.max(2, bar.y - zeroY)"
            rx="2" class="reversal-bar">
            <title>{{ bar.point.date }} · {{ bar.point.note }}</title>
          </rect>
        </g>

        <path v-if="areaPath" :d="areaPath" fill="url(#studio-trend-fill)" />
        <path v-if="linePath" :d="linePath" fill="none" stroke="#0B6B5F" stroke-width="2.2"
          stroke-linecap="round" stroke-linejoin="round" />

        <g v-for="item in coords" :key="item.point.key" class="point-group"
          :class="{ active: activeIndex === item.index, selected: selected === item.index }"
          data-testid="trend-point" :data-index="item.index" tabindex="0" role="button"
          :aria-label="`${item.point.date}，${TREND_METRICS.find(m => m.key === metric)?.label} ${item.point.value} ${unit}，${item.point.note}`"
          @mouseenter="focusPoint(item.index)" @mouseleave="blurPoint"
          @focus="focusPoint(item.index)" @blur="blurPoint"
          @click="pickPoint(item.index)" @keydown="handleKey($event, item.index)">
          <circle :cx="item.x" :cy="item.y" r="11" fill="transparent" class="hit-area" />
          <circle :cx="item.x" :cy="item.y" :r="activeIndex === item.index ? 5 : 3.5" class="dot" />
          <title>{{ item.point.date }} · {{ item.point.value }} {{ unit }}</title>
        </g>

        <text v-for="(point, index) in points" :key="`x-${point.key}`" :x="xAt(index)"
          :y="HEIGHT - 8" text-anchor="middle" class="axis-label">{{ tickLabel(index) }}</text>
      </svg>

      <div v-if="activePoint" class="tooltip" :style="tooltipStyle" data-testid="trend-tooltip" role="status">
        <strong>{{ activePoint.date }}</strong>
        <span class="tooltip-value">{{ activePoint.value }} {{ unit }}</span>
        <small>{{ activePoint.note }}</small>
      </div>
      <p v-if="empty" class="chart-empty">当前演示状态没有趋势读数，切换回「正常」即可查看。</p>
    </div>

    <footer class="readout" aria-live="polite">
      <template v-if="selectedPoint">
        <span class="readout-date">{{ selectedPoint.date }}</span>
        <span class="readout-main">{{ selectedPoint.value }} {{ unit }}</span>
        <span class="readout-note">{{ selectedPoint.note }}</span>
      </template>
      <template v-else>
        <UiIcon name="info" :size="15" />
        <span>悬停、聚焦或点击数据点读取精确数值；红色柱为负向冲正 / 回滚基准。</span>
      </template>
    </footer>
  </section>
</template>

<style scoped>
.trend-card {
  min-width: 0;
  display: flex;
  flex-direction: column;
  background: var(--surface);
  border: 1px solid var(--line);
  border-radius: 10px;
  padding: 12px 14px 10px;
}

.chart-head {
  display: flex;
  flex-wrap: wrap;
  align-items: flex-end;
  justify-content: space-between;
  gap: 8px 12px;
}

.chart-title h2 {
  margin: 2px 0 0;
  font-size: 14px;
  font-weight: 650;
  color: var(--ink);
}

.chart-controls {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}

.segmented {
  display: inline-flex;
  padding: 2px;
  border: 1px solid var(--line);
  border-radius: 6px;
  background: var(--canvas);
}

.segmented button {
  min-height: 26px;
  padding: 2px 8px;
  border: 0;
  border-radius: 4px;
  background: transparent;
  color: var(--ink-2);
  font-size: 11.5px;
  transition: background-color var(--ease-control, 160ms ease), color var(--ease-control, 160ms ease);
}

.segmented button:hover { color: var(--accent); }
.segmented button.active {
  background: var(--surface);
  color: var(--accent);
  font-weight: 650;
  box-shadow: var(--refined-shadow, 0 1px 2px rgba(16, 24, 40, .05));
}

.chart-surface {
  position: relative;
  margin-top: 8px;
}

.chart-surface svg {
  display: block;
  width: 100%;
  height: auto;
  max-height: 196px;
  overflow: visible;
}

.grid line {
  stroke: var(--line);
  stroke-width: 1;
}

.grid line.zero-line {
  stroke: var(--control-edge);
  stroke-dasharray: 4 3;
}

.axis-value,
.axis-label {
  fill: var(--muted);
  font-size: 10px;
  font-variant-numeric: tabular-nums;
}

.reversal-bar {
  fill: var(--danger);
  opacity: .72;
}

.point-group {
  cursor: pointer;
}

.point-group .dot {
  fill: var(--surface);
  stroke: var(--accent);
  stroke-width: 2;
  transition: r var(--ease-control, 160ms ease), fill var(--ease-control, 160ms ease);
}

.point-group.active .dot,
.point-group.selected .dot {
  fill: var(--accent);
  stroke: var(--surface);
  stroke-width: 1.5;
}

.point-group:focus-visible {
  outline: none;
}

.point-group:focus-visible .dot {
  stroke: var(--accent);
  stroke-width: 3;
}

.tooltip {
  position: absolute;
  z-index: 4;
  left: clamp(80px, var(--tooltip-left, 50%), calc(100% - 80px));
  width: 156px;
  max-width: calc(100% - 8px);
  display: grid;
  gap: 2px;
  padding: 7px 9px;
  border: 1px solid var(--line-strong, #d5dade);
  border-radius: 6px;
  background: var(--surface);
  box-shadow: var(--refined-shadow-pop, 0 8px 24px rgba(16, 24, 40, .10));
  pointer-events: none;
  color: var(--ink);
  font-size: 11.5px;
}

.tooltip-value {
  font-weight: 700;
  font-variant-numeric: tabular-nums;
  color: var(--accent);
}

.tooltip small {
  color: var(--ink-2);
  font-size: 10.5px;
  line-height: 1.4;
}

.chart-empty {
  margin: 8px 0 0;
  color: var(--muted);
  font-size: 12px;
}

.readout {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px 8px;
  margin-top: 8px;
  padding-top: 8px;
  border-top: 1px solid var(--line-soft, #eff1f2);
  color: var(--muted);
  font-size: 11.5px;
}

.readout-date,
.readout-main {
  font-variant-numeric: tabular-nums;
  font-weight: 650;
  color: var(--ink-2);
}

.readout-main { color: var(--accent); }
.readout-note { color: var(--ink-2); }

@media (max-width: 760px) {
  .segmented button { min-height: 44px; padding: 4px 10px; font-size: 14px; }
  .chart-head { align-items: flex-start; }
}
</style>
