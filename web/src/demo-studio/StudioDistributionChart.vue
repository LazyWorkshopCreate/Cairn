<script setup lang="ts">
import { computed } from 'vue'
import type { StudioModule } from './studioData'

export interface DistributionSlice {
  module: StudioModule
  label: string
  count: number
  color: string
}

const props = defineProps<{
  slices: DistributionSlice[]
  active: StudioModule | null
}>()

const emit = defineEmits<{ select: [module: StudioModule | null] }>()

const RADIUS = 58
const CIRCUMFERENCE = 2 * Math.PI * RADIUS
const GAP = 4

const total = computed(() => props.slices.reduce((sum, slice) => sum + slice.count, 0))

const arcs = computed(() => {
  let offset = 0
  return props.slices.map(slice => {
    const length = total.value ? (slice.count / total.value) * CIRCUMFERENCE : 0
    const visible = Math.max(0, length - (slice.count > 0 ? GAP : 0))
    const arc = {
      ...slice,
      dasharray: `${visible.toFixed(2)} ${(CIRCUMFERENCE - visible).toFixed(2)}`,
      dashoffset: (-offset).toFixed(2),
      percent: total.value ? Math.round((slice.count / total.value) * 100) : 0,
    }
    offset += length
    return arc
  })
})

function toggle(module: StudioModule) {
  emit('select', props.active === module ? null : module)
}
function onKey(event: KeyboardEvent, module: StudioModule) {
  if (event.key === 'Enter' || event.key === ' ') {
    event.preventDefault()
    toggle(module)
  }
}
</script>

<template>
  <section class="distribution-card" aria-label="模块分布图">
    <header class="chart-head">
      <div>
        <span class="eyebrow">结构分布</span>
        <h2>台账构成</h2>
      </div>
      <span class="hint">点选扇区或图例联动筛选</span>
    </header>

    <div class="donut-layout">
      <div class="donut-wrap">
        <svg viewBox="0 0 160 160" role="group" aria-label="按模块统计的环形图">
          <circle cx="80" cy="80" :r="RADIUS" fill="none" stroke="var(--line)" stroke-width="18" />
          <circle
            v-for="arc in arcs" :key="arc.module"
            :cx="80" :cy="80" :r="RADIUS" fill="none"
            :stroke="arc.color" stroke-width="18"
            :stroke-dasharray="arc.dasharray" :stroke-dashoffset="arc.dashoffset"
            transform="rotate(-90 80 80)"
            :class="['donut-segment', { dimmed: active !== null && active !== arc.module, active: active === arc.module }]"
            :data-testid="'distribution-segment'" :data-module="arc.module"
            :aria-label="`${arc.label} ${arc.count} 项，占比 ${arc.percent}%`"
            :aria-pressed="active === arc.module"
            tabindex="0" role="button"
            @click="toggle(arc.module)" @keydown="onKey($event, arc.module)">
            <title>{{ arc.label }} · {{ arc.count }} 项（{{ arc.percent }}%）</title>
          </circle>
          <text x="80" y="77" text-anchor="middle" class="donut-total">{{ total }}</text>
          <text x="80" y="94" text-anchor="middle" class="donut-caption">台账条目</text>
        </svg>
      </div>

      <ul class="legend">
        <li v-for="arc in arcs" :key="arc.module">
          <button type="button" class="legend-button" :class="{ active: active === arc.module }"
            :aria-pressed="active === arc.module" data-testid="distribution-legend"
            :data-module="arc.module" @click="toggle(arc.module)">
            <i :style="{ background: arc.color }" aria-hidden="true" />
            <span class="legend-label">{{ arc.label }}</span>
            <span class="legend-count">{{ arc.count }}</span>
            <span class="legend-percent">{{ arc.percent }}%</span>
          </button>
        </li>
      </ul>
    </div>
  </section>
</template>

<style scoped>
.distribution-card {
  min-width: 0;
  display: flex;
  flex-direction: column;
  background: var(--surface);
  border: 1px solid var(--line);
  border-radius: 10px;
  padding: 12px 14px;
}

.chart-head {
  display: flex;
  align-items: flex-end;
  justify-content: space-between;
  gap: 8px;
}

.chart-head h2 {
  margin: 2px 0 0;
  font-size: 14px;
  font-weight: 650;
  color: var(--ink);
}

.hint {
  color: var(--muted);
  font-size: 10.5px;
  text-align: right;
}

.donut-layout {
  display: grid;
  grid-template-columns: 122px minmax(0, 1fr);
  align-items: center;
  gap: 12px;
  flex: 1;
  margin-top: 6px;
}

.donut-wrap svg {
  display: block;
  width: 100%;
  height: auto;
}

.donut-segment {
  cursor: pointer;
  transition: opacity var(--ease-control, 160ms ease), stroke-width var(--ease-control, 160ms ease);
}

.donut-segment:hover,
.donut-segment.active {
  stroke-width: 21;
}

.donut-segment.dimmed {
  opacity: .35;
}

.donut-segment:focus-visible {
  outline: none;
  stroke-width: 22;
}

.donut-total {
  fill: var(--ink);
  font-size: 26px;
  font-weight: 700;
  font-variant-numeric: tabular-nums;
}

.donut-caption {
  fill: var(--muted);
  font-size: 9.5px;
}

.legend {
  margin: 0;
  padding: 0;
  list-style: none;
  display: grid;
  gap: 2px;
  min-width: 0;
}

.legend-button {
  display: grid;
  grid-template-columns: 8px minmax(0, 1fr) auto auto;
  align-items: center;
  gap: 6px;
  width: 100%;
  min-height: 28px;
  padding: 3px 6px;
  border: 1px solid transparent;
  border-radius: 6px;
  background: transparent;
  text-align: left;
  color: var(--ink-2);
  font-size: 11.5px;
  transition: background-color var(--ease-control, 160ms ease), border-color var(--ease-control, 160ms ease);
}

.legend-button:hover,
.legend-button.active {
  background: var(--accent-soft);
  border-color: #cfe2dc;
}

.legend-button i {
  width: 8px;
  height: 8px;
  border-radius: 2px;
}

.legend-label {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.legend-count,
.legend-percent {
  font-variant-numeric: tabular-nums;
  font-weight: 650;
}

.legend-percent {
  color: var(--muted);
  font-weight: 400;
  min-width: 30px;
  text-align: right;
}

@media (max-width: 760px) {
  .legend-button { min-height: 44px; font-size: 13px; }
  .donut-layout { grid-template-columns: 108px minmax(0, 1fr); }
}
</style>
