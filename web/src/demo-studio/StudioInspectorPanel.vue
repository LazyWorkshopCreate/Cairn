<script setup lang="ts">
import { computed } from 'vue'
import UiIcon, { type UiIconName } from '../shared/UiIcon.vue'
import { MODULE_LABELS, riskLabel, STATUS_ICONS, statusTone, type StudioEntry, type StudioDemoState } from './studioData'

const props = defineProps<{
  entry: StudioEntry | null
  workspaceName: string
  demoState: StudioDemoState
  overlay: boolean
  open: boolean
  feedback: string
}>()

const emit = defineEmits<{
  review: []
  'toggle-status': []
  'copy-path': []
  sync: []
  close: []
}>()

const statusIcon = computed<UiIconName>(() => {
  if (!props.entry) return 'info'
  return STATUS_ICONS[props.entry.status] ?? 'info'
})

const tone = computed(() => props.entry ? statusTone(props.entry.status) : 'neutral')
const canReview = computed(() => Boolean(props.entry && props.entry.module === 'document' && !props.entry.reviewed))
</script>

<template>
  <aside class="inspector" :class="{ 'is-overlay': overlay, 'is-open': overlay ? open : Boolean(entry) }"
    :aria-label="entry ? `上下文检视：${entry.title}` : '上下文检视'"
    :aria-hidden="overlay && !(entry && open) ? 'true' : undefined"
    :inert="overlay && !(entry && open) ? true : undefined">
    <div v-if="overlay && entry" class="inspector-backdrop" @click="emit('close')" />

    <div v-if="!entry" class="inspector-placeholder">
      <div class="placeholder-mark"><UiIcon name="locate" :size="22" /></div>
      <h2>上下文检视</h2>
      <p>在台账中选择任意条目，查看元数据、修订与发布时间线、安全边界及快捷操作。</p>
      <ul class="placeholder-hints">
        <li><UiIcon name="check" :size="14" /> 复核结果与 KPI 实时联动</li>
        <li><UiIcon name="lock" :size="14" /> 明确标注本机与访客隔离边界</li>
        <li><UiIcon name="history" :size="14" /> 保留精简发布与冲正留痕</li>
      </ul>
    </div>

    <template v-else>
      <header class="inspector-head">
        <div class="head-tags">
          <span class="module-tag">{{ MODULE_LABELS[entry.module] }}</span>
          <span v-if="entry.pendingSync" class="sync-tag"><UiIcon name="cloud" :size="12" /> 待同步</span>
          <span class="space-tag">{{ workspaceName }}</span>
        </div>
        <button v-if="overlay" type="button" class="close-button" aria-label="关闭检视面板" @click="emit('close')">
          <UiIcon name="close" :size="16" />
        </button>
      </header>

      <div class="inspector-body">
        <h2 class="entry-title">{{ entry.title }}</h2>
        <p class="entry-summary">{{ entry.summary }}</p>

        <div class="badge-row">
          <span class="status-badge" :class="`tone-${tone}`">
            <UiIcon :name="statusIcon" :size="13" /> {{ entry.status }}
          </span>
          <span class="risk-badge" :class="`risk-${entry.risk}`">
            <UiIcon :name="entry.risk === 'high' ? 'info' : 'eye'" :size="13" /> {{ riskLabel(entry.risk) }}
          </span>
          <span class="metric-badge">{{ entry.metricLabel }}</span>
        </div>

        <section class="inspector-section">
          <h3>元数据</h3>
          <dl class="meta-list">
            <div v-for="item in entry.meta" :key="item.label" class="meta-row">
              <dt>{{ item.label }}</dt>
              <dd>{{ item.value }}</dd>
            </div>
            <div class="meta-row">
              <dt>路径 / 作用域</dt>
              <dd class="path-value">{{ entry.path }}</dd>
            </div>
            <div class="meta-row">
              <dt>最近活动</dt>
              <dd>{{ entry.updatedAt }}</dd>
            </div>
          </dl>
        </section>

        <section class="inspector-section">
          <h3>修订与发布时间线</h3>
          <ol class="timeline">
            <li v-for="(step, index) in entry.timeline" :key="`${step.at}-${index}`">
              <span class="timeline-dot" :class="{ latest: index === 0 }" aria-hidden="true" />
              <div>
                <time>{{ step.at }}</time>
                <p>{{ step.text }}</p>
              </div>
            </li>
          </ol>
        </section>

        <section class="inspector-section">
          <h3>Cairn 安全边界</h3>
          <ul class="boundary-list">
            <li v-for="badge in entry.badges" :key="badge">
              <UiIcon name="lock" :size="12" /> {{ badge }}
            </li>
          </ul>
        </section>

        <section v-if="demoState === 'offline'" class="inspector-section offline-note">
          <UiIcon name="cloud" :size="15" />
          <p>本机 SQLCipher 缓存已保存当前状态；待同步条目会在恢复连接后自动进入出站队列。</p>
        </section>
      </div>

      <footer class="inspector-actions">
        <p v-if="feedback" class="action-feedback" role="status">{{ feedback }}</p>
        <div class="action-grid">
          <button v-if="canReview" type="button" class="primary-button" data-testid="inspector-review"
            :aria-label="`标记已复核：${entry.title}`" @click="emit('review')">
            <UiIcon name="check" :size="15" /> 标记已复核
          </button>
          <button v-else type="button" class="secondary-button" disabled
            :aria-label="`${entry.title} 已完成复核`">
            <UiIcon name="check" :size="15" /> 已复核
          </button>
          <button type="button" class="secondary-button" data-testid="inspector-toggle"
            :aria-label="`切换状态：${entry.title}`" @click="emit('toggle-status')">
            <UiIcon name="reload" :size="15" /> 切换状态
          </button>
          <button type="button" class="secondary-button" data-testid="inspector-copy"
            :aria-label="`复制路径：${entry.path}`" @click="emit('copy-path')">
            <UiIcon name="link" :size="15" /> 复制路径
          </button>
          <button v-if="entry.pendingSync" type="button" class="secondary-button" data-testid="inspector-sync"
            :aria-label="`标记已同步：${entry.title}`" @click="emit('sync')">
            <UiIcon name="cloud" :size="15" /> 标记已同步
          </button>
        </div>
      </footer>
    </template>
  </aside>
</template>

<style scoped>
.inspector {
  position: relative;
  min-width: 0;
  display: flex;
  flex-direction: column;
  background: var(--surface);
  border: 1px solid var(--line);
  border-radius: 10px;
  overflow: hidden;
  height: 100%;
}

.inspector.is-overlay {
  position: fixed;
  inset: auto 0 0 0;
  z-index: 42;
  max-height: min(84dvh, 720px);
  border-radius: 10px 10px 0 0;
  border-bottom: 0;
  box-shadow: var(--refined-shadow-pop, 0 8px 24px rgba(16, 24, 40, .10));
  transform: translateY(102%);
  transition: transform var(--ease-control, 160ms ease);
  pointer-events: none;
}

.inspector.is-overlay.is-open {
  transform: translateY(0);
  pointer-events: auto;
}

.inspector-backdrop {
  position: fixed;
  inset: 0;
  z-index: -1;
  background: rgba(16, 24, 40, .32);
}

.inspector-placeholder {
  display: grid;
  align-content: center;
  justify-items: start;
  gap: 10px;
  padding: 24px 20px;
  color: var(--muted);
}

.placeholder-mark {
  display: grid;
  place-items: center;
  width: 40px;
  height: 40px;
  border-radius: 8px;
  background: var(--accent-soft);
  color: var(--accent);
}

.inspector-placeholder h2 {
  margin: 0;
  color: var(--ink);
  font-size: 15px;
  font-weight: 650;
}

.inspector-placeholder p {
  margin: 0;
  font-size: 12.5px;
  line-height: 1.6;
}

.placeholder-hints {
  margin: 4px 0 0;
  padding: 0;
  list-style: none;
  display: grid;
  gap: 7px;
  font-size: 11.5px;
}

.placeholder-hints li {
  display: flex;
  align-items: center;
  gap: 7px;
}

.placeholder-hints svg { color: var(--accent); flex: none; }

.inspector-head {
  flex: none;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 10px 14px;
  border-bottom: 1px solid var(--line);
}

.head-tags {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
}

.module-tag,
.space-tag,
.sync-tag {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 2px 7px;
  border-radius: 4px;
  font-size: 10.5px;
  font-weight: 600;
}

.module-tag { background: var(--accent-soft); color: var(--accent); }
.space-tag { background: #f3f4f6; color: var(--ink-2); }
.sync-tag { background: var(--warning-surface); color: var(--warning-ink); }

.close-button {
  display: grid;
  place-items: center;
  width: 32px;
  height: 32px;
  min-height: 32px;
  flex: none;
  border: 1px solid var(--line);
  border-radius: 6px;
  background: var(--surface);
  color: var(--ink-2);
}

.close-button:hover { background: var(--accent-soft); color: var(--accent); }

.inspector-body {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 14px;
  display: grid;
  align-content: start;
  gap: 16px;
}

.entry-title {
  margin: 0;
  font-size: 15px;
  font-weight: 700;
  line-height: 1.35;
  color: var(--ink);
}

.entry-summary {
  margin: -10px 0 0;
  font-size: 12px;
  line-height: 1.6;
  color: var(--ink-2);
}

.badge-row {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}

.status-badge,
.risk-badge,
.metric-badge {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 2px 8px;
  border-radius: 999px;
  font-size: 11px;
  font-weight: 600;
  line-height: 1.5;
}

.status-badge.tone-positive { background: var(--accent-soft); color: var(--accent); }
.status-badge.tone-neutral { background: #f3f4f6; color: var(--ink-2); }
.status-badge.tone-warning { background: var(--warning-surface); color: var(--warning-ink); }
.status-badge.tone-danger { background: var(--error-surface); color: var(--error-ink); }
.risk-badge.risk-normal { background: #f3f4f6; color: var(--ink-2); }
.risk-badge.risk-attention { background: var(--warning-surface); color: var(--warning-ink); }
.risk-badge.risk-high { background: var(--error-surface); color: var(--error-ink); }
.metric-badge { background: var(--canvas); color: var(--ink-2); font-variant-numeric: tabular-nums; }

.inspector-section h3 {
  margin: 0 0 8px;
  color: var(--muted);
  font-size: 10.5px;
  font-weight: 700;
  letter-spacing: .06em;
}

.meta-list {
  margin: 0;
  display: grid;
  gap: 7px;
}

.meta-row {
  display: grid;
  grid-template-columns: 74px minmax(0, 1fr);
  gap: 8px;
  align-items: baseline;
  font-size: 11.5px;
}

.meta-row dt { color: var(--muted); }
.meta-row dd { margin: 0; color: var(--ink); overflow-wrap: anywhere; }
.meta-row .path-value { font-family: "Cascadia Code", Consolas, monospace; font-size: 10.5px; }

.timeline {
  margin: 0;
  padding: 0 0 0 4px;
  list-style: none;
  display: grid;
  gap: 10px;
}

.timeline li {
  position: relative;
  display: grid;
  grid-template-columns: 12px minmax(0, 1fr);
  gap: 8px;
}

.timeline li::before {
  content: '';
  position: absolute;
  left: 3px;
  top: 12px;
  bottom: -12px;
  width: 1px;
  background: var(--line);
}

.timeline li:last-child::before { display: none; }

.timeline-dot {
  width: 7px;
  height: 7px;
  margin-top: 4px;
  border-radius: 50%;
  border: 1.5px solid var(--control-edge);
  background: var(--surface);
}

.timeline-dot.latest {
  border-color: var(--accent);
  background: var(--accent);
}

.timeline time {
  color: var(--muted);
  font-size: 10.5px;
  font-variant-numeric: tabular-nums;
}

.timeline p {
  margin: 2px 0 0;
  color: var(--ink-2);
  font-size: 11.5px;
  line-height: 1.5;
}

.boundary-list {
  margin: 0;
  padding: 0;
  list-style: none;
  display: flex;
  flex-wrap: wrap;
  gap: 5px;
}

.boundary-list li {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 3px 7px;
  border: 1px solid #cfe2dc;
  border-radius: 4px;
  background: #f4f8f6;
  color: var(--accent);
  font-size: 10.5px;
  font-weight: 600;
}

.offline-note {
  display: flex;
  gap: 8px;
  padding: 8px 10px;
  border-radius: 6px;
  background: var(--warning-surface);
  color: var(--warning-ink);
}

.offline-note svg { flex: none; margin-top: 2px; }
.offline-note p { margin: 0; font-size: 11px; line-height: 1.5; }

.inspector-actions {
  flex: none;
  padding: 10px 14px max(12px, var(--safe-bottom, 0px));
  border-top: 1px solid var(--line);
  background: var(--sidebar);
}

.action-feedback {
  margin: 0 0 8px;
  color: var(--accent);
  font-size: 11.5px;
  font-weight: 600;
}

.action-grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 6px;
}

.action-grid > button {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 5px;
  min-height: 32px;
  padding: 5px 8px;
  font-size: 11.5px;
  white-space: nowrap;
}

.action-grid > button:first-child { grid-column: 1 / -1; }

@media (max-width: 760px) {
  .close-button { width: 44px; height: 44px; min-height: 44px; }
  .action-grid > button { min-height: 44px; font-size: 14px; }
  .inspector-body { padding: 16px; }
  .inspector-actions { padding: 12px 16px max(16px, var(--safe-bottom, 0px)); }
}
</style>
