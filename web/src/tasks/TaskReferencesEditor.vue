<script setup lang="ts">
import { computed, nextTick, reactive, ref, watch } from 'vue'
import { layoutState } from '../mobile/layout'
import { documentReferencePath } from '../taskRoutes'
import TaskDocPicker from './TaskDocPicker.vue'
import TaskNewTabLink from './TaskNewTabLink.vue'
import TaskReleasePicker from './TaskReleasePicker.vue'
import { normalizeGitRepositoryUrl, referenceName, type PendingReference, type ReferenceView } from './tasksApi'

const props = withDefaults(
  defineProps<{
    projectId: string
    existing: ReferenceView[]
    add: PendingReference[]
    remove: string[]
    defaultExpanded?: boolean
    disabled?: boolean
  }>(),
  {
    defaultExpanded: false,
    disabled: false,
  },
)

const emit = defineEmits<{
  'update:add': [value: PendingReference[]]
  'update:remove': [value: string[]]
}>()

type PickerTab = '' | 'doc' | 'release' | 'git'
const compact = computed(() => layoutState.level === 'compact')
const expanded = ref(props.defaultExpanded || props.add.length > 0)
const tab = ref<PickerTab>('')
const error = ref('')
const section = ref<HTMLElement>()
const gitFields = ['repositoryurl', 'commit', 'path', 'linestart', 'lineend', 'permalink', 'url']

async function revealField(field: string, index?: number) {
  expanded.value = true
  await nextTick()
  const pendingIndex = index ?? props.add.findIndex(({ input }) => input.kind === 'git'
    && (field === 'lineend' ? input.lineEnd !== undefined && input.lineEnd < (input.lineStart ?? Infinity)
      : gitFields.includes(field)))
  const pending = pendingIndex >= 0
    ? section.value?.querySelector<HTMLElement>(`[data-pending-reference="${pendingIndex}"]`)
    : undefined
  const target = (gitFields.includes(field) && !pending
    ? section.value?.querySelector<HTMLElement>(`input[name="${field === 'url' ? 'permalink' : field}" i]:enabled`)
    : undefined)
    ?? pending
    ?? section.value?.querySelector<HTMLElement>('.ref-row.removed .ref-action-btn, .ref-row[data-pending-reference]')
    ?? section.value?.querySelector<HTMLElement>('.collapse-toggle')
  target?.focus()
}

function revealNativeField() {
  expanded.value = true
}

defineExpose({ revealField, revealNativeField })
const git = reactive({ repositoryUrl: '', commit: '', path: '', lineStart: '', lineEnd: '', permalink: '' })

const activeExistingCount = computed(
  () => props.existing.filter(item => !props.remove.includes(item.referenceId)).length,
)
const totalCount = computed(() => activeExistingCount.value + props.add.length)

watch(
  () => props.add.length,
  len => {
    if (len > 0) expanded.value = true
  },
)

watch(
  () => props.defaultExpanded,
  shouldExpand => {
    if (shouldExpand) expanded.value = true
  },
)

function openPicker(target: Exclude<PickerTab, ''>) {
  if (props.disabled) return
  error.value = ''
  if (tab.value === target && expanded.value) {
    tab.value = ''
    return
  }
  expanded.value = true
  tab.value = target
}

function matchesExisting(refItem: ReferenceView, input: PendingReference['input']): boolean {
  if (refItem.kind !== input.kind) return false
  if (input.kind === 'document') {
    return refItem.workspaceId === input.workspaceId && refItem.nodeId === input.nodeId
  }
  if (input.kind === 'release') {
    return refItem.releaseId === input.releaseId && (refItem.resultId ?? undefined) === (input.resultId ?? undefined)
  }
  return (
    normalizeGitRepositoryUrl(refItem.repositoryUrl ?? '') === normalizeGitRepositoryUrl(input.repositoryUrl)
    && refItem.commit?.toLowerCase() === input.commit.toLowerCase()
    && (refItem.path ?? undefined) === (input.path ?? undefined)
    && (refItem.lineStart ?? undefined) === (input.lineStart ?? undefined)
    && (refItem.lineEnd ?? undefined) === (input.lineEnd ?? undefined)
  )
}

function pending(item: PendingReference) {
  error.value = ''
  const alreadyExisting = props.existing.some(
    refItem => !props.remove.includes(refItem.referenceId) && matchesExisting(refItem, item.input),
  )
  if (!alreadyExisting && !props.add.some(v => JSON.stringify(v.input) === JSON.stringify(item.input))) {
    emit('update:add', [...props.add, item])
  }
  tab.value = ''
}

function addGit() {
  const repositoryUrl = normalizeGitRepositoryUrl(git.repositoryUrl)
  if (!repositoryUrl || !/^([a-f0-9]{40}|[a-f0-9]{64})$/i.test(git.commit.trim())) {
    error.value = '请填写仓库网址与完整提交 SHA。'
    return
  }
  const path = git.path.trim()
  pending({
    input: {
      kind: 'git',
      repositoryUrl,
      commit: git.commit.trim().toLowerCase(),
      ...(path
        ? {
            path,
            ...(git.lineStart ? { lineStart: Number(git.lineStart) } : {}),
            ...(git.lineStart && git.lineEnd ? { lineEnd: Number(git.lineEnd) } : {}),
          }
        : {}),
      ...(git.permalink ? { permalink: git.permalink } : {}),
    },
    label: [repositoryUrl, git.commit.slice(0, 12), path].filter(Boolean).join(' · '),
  })
  Object.assign(git, { repositoryUrl: '', commit: '', path: '', lineStart: '', lineEnd: '', permalink: '' })
}

function kindBadge(kind: 'document' | 'git' | 'release'): string {
  if (kind === 'document') return '知识库文档'
  if (kind === 'release') return '软件发布'
  return 'Git 代码'
}
</script>

<template>
  <section ref="section" class="refs-box" :class="{ 'is-compact': compact }">
    <header class="refs-head">
      <button
        type="button"
        class="collapse-toggle"
        :aria-expanded="expanded"
        @click="expanded = !expanded"
      >
        <span class="chevron" :class="{ expanded }" aria-hidden="true">
          <svg viewBox="0 0 12 12" fill="none">
            <path
              d="M4.25 2.75L7.75 6L4.25 9.25"
              stroke="currentColor"
              stroke-width="1.5"
              stroke-linecap="round"
              stroke-linejoin="round"
            />
          </svg>
        </span>
        <span class="section-title">关联资料</span>
        <span class="count-badge">{{ totalCount }}</span>
      </button>

      <div class="head-shortcuts">
        <button
          type="button"
          class="shortcut-btn"
          :aria-pressed="expanded && tab === 'doc'"
          :disabled="disabled"
          @click="openPicker('doc')"
        >
          + 文档
        </button>
        <button
          type="button"
          class="shortcut-btn"
          :aria-pressed="expanded && tab === 'release'"
          :disabled="disabled"
          @click="openPicker('release')"
        >
          + 发布
        </button>
        <button
          type="button"
          class="shortcut-btn"
          :aria-pressed="expanded && tab === 'git'"
          :disabled="disabled"
          @click="openPicker('git')"
        >
          + Git
        </button>
      </div>
    </header>

    <div v-if="expanded || tab" v-show="expanded" class="refs-body">
      <ul v-if="existing.length || add.length" class="ref-list">
        <li
          v-for="r in existing"
          :key="r.referenceId"
          class="ref-row"
          :class="{ removed: remove.includes(r.referenceId) }"
        >
          <div class="ref-main">
            <span class="ref-kind-pill">{{ kindBadge(r.kind) }}</span>
            <TaskNewTabLink
              v-if="r.kind === 'document' && r.accessible && !remove.includes(r.referenceId) && documentReferencePath(r.workspaceId, r.nodeId)"
              :path="documentReferencePath(r.workspaceId, r.nodeId)"
              class="ref-text"
            >{{ referenceName(r) }}</TaskNewTabLink>
            <span v-else class="ref-text" :class="{ removed: remove.includes(r.referenceId) }">
              {{ referenceName(r) }}
            </span>
          </div>
          <button
            type="button"
            class="ref-action-btn"
            :class="{ danger: !remove.includes(r.referenceId) }"
            :disabled="disabled"
            @click="
              emit(
                'update:remove',
                remove.includes(r.referenceId)
                  ? remove.filter(id => id !== r.referenceId)
                  : [...remove, r.referenceId],
              )
            "
          >
            {{ remove.includes(r.referenceId) ? '撤销解除' : '解除' }}
          </button>
        </li>

        <li v-for="(r, i) in add" :key="'add-' + i" :data-pending-reference="i" tabindex="-1" class="ref-row">
          <div class="ref-main">
            <span class="ref-kind-pill">{{ kindBadge(r.input.kind) }}</span>
            <TaskNewTabLink
              v-if="r.input.kind === 'document' && documentReferencePath(r.input.workspaceId, r.input.nodeId)"
              :path="documentReferencePath(r.input.workspaceId, r.input.nodeId)"
              class="ref-text"
            >{{ r.label }}</TaskNewTabLink>
            <span v-else class="ref-text">{{ r.label }}</span>
            <span class="pending-badge">待添加</span>
          </div>
          <button
            type="button"
            class="ref-action-btn danger"
            :disabled="disabled"
            @click="emit('update:add', add.filter((_, j) => j !== i))"
          >
            移除
          </button>
        </li>
      </ul>

      <p v-else-if="!tab" class="ref-empty">暂无关联资料</p>

      <div v-if="tab" class="picker-panel">
        <TaskDocPicker
          v-if="tab === 'doc'"
          :project-id="projectId"
          @pick="d => pending({ input: { kind: 'document', workspaceId: d.workspaceId, nodeId: d.nodeId }, label: d.name })"
        />
        <TaskReleasePicker
          v-if="tab === 'release'"
          :project-id="projectId"
          @pick="pending"
        />
        <div v-if="tab === 'git'" class="git-fields">
          <label>仓库网址<input v-model.trim="git.repositoryUrl" type="text" inputmode="url" name="repositoryUrl" placeholder="https://git.example.com/owner/repo" /></label>
          <label>提交 SHA<input v-model.trim="git.commit" name="commit" /></label>
          <label>文件路径（可选）<input v-model="git.path" name="path" /></label>
          <label>起始行<input v-model="git.lineStart" name="linestart" type="number" min="1" :disabled="!git.path.trim()" /></label>
          <label>结束行<input v-model="git.lineEnd" name="lineend" type="number" min="1" :disabled="!git.path.trim() || !git.lineStart" /></label>
          <label>固定链接（可选）<input v-model.trim="git.permalink" name="permalink" type="url" /></label>
          <div class="git-submit-row">
            <button type="button" class="secondary-button" @click="addGit">添加代码关联</button>
          </div>
        </div>
      </div>

      <p v-if="error" class="ref-error" role="alert">{{ error }}</p>
    </div>
  </section>
</template>

<style scoped>
.refs-box {
  border: 1px solid var(--line);
  border-radius: 8px;
  background: var(--sidebar);
  overflow: hidden;
  min-width: 0;
}

.refs-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  flex-wrap: wrap;
  gap: 8px;
  padding: 6px 10px;
}

.collapse-toggle {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-height: 28px;
  padding: 2px 4px;
  border: 0;
  background: transparent;
  color: var(--ink);
  font-size: 12.5px;
  font-weight: 650;
}

.chevron {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 14px;
  height: 14px;
  flex: none;
  color: var(--muted);
}

.chevron svg {
  display: block;
  width: 12px;
  height: 12px;
  transition: transform 0.14s ease;
}

.chevron.expanded svg {
  transform: rotate(90deg);
}

.count-badge {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-width: 18px;
  height: 18px;
  padding: 0 6px;
  border-radius: 999px;
  background: #e9ecef;
  color: var(--ink-2);
  font-size: 11px;
  font-weight: 650;
  font-variant-numeric: tabular-nums;
}

.head-shortcuts {
  display: inline-flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
}

.shortcut-btn {
  min-height: var(--ctrl-h, 28px);
  padding: 0 9px;
  border: 1px solid var(--control-border);
  border-radius: 6px;
  background: var(--surface);
  color: var(--ink-2);
  font-size: 12px;
  font-weight: 550;
}

.shortcut-btn:hover:not(:disabled),
.shortcut-btn[aria-pressed='true'] {
  border-color: var(--accent);
  background: var(--accent-soft);
  color: var(--accent);
}

.refs-body {
  border-top: 1px solid var(--line);
  background: var(--surface);
}

.ref-list {
  list-style: none;
  margin: 0;
  padding: 0;
  display: grid;
}

.ref-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
  padding: 8px 12px;
  border-bottom: 1px solid var(--line-soft);
  min-width: 0;
}

.ref-row:last-child {
  border-bottom: 0;
}

.ref-main {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
  flex: 1;
}

.ref-kind-pill {
  flex: none;
  padding: 1px 7px;
  border-radius: 5px;
  background: #f3f4f6;
  color: var(--muted);
  font-size: 11px;
  font-weight: 550;
  white-space: nowrap;
}

.ref-text {
  min-width: 0;
  color: var(--ink);
  font-size: 12.5px;
  overflow-wrap: anywhere;
}

.ref-text.removed {
  text-decoration: line-through;
  color: var(--muted);
}

.pending-badge {
  flex: none;
  padding: 1px 6px;
  border-radius: 5px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 11px;
  font-weight: 600;
}

.ref-action-btn {
  flex: none;
  border: 0;
  background: transparent;
  color: var(--accent);
  font-size: 12px;
  font-weight: 600;
  padding: 2px 6px;
  min-height: 24px;
  border-radius: 4px;
}

.ref-action-btn:hover:not(:disabled) {
  background: var(--accent-soft);
}

.ref-action-btn.danger {
  color: var(--danger);
}

.ref-action-btn.danger:hover:not(:disabled) {
  background: #fef2f2;
}

.ref-empty {
  margin: 0;
  padding: 10px 12px;
  color: var(--muted);
  font-size: 12px;
}

.picker-panel {
  padding: 10px 12px;
  border-top: 1px solid var(--line-soft);
  background: #fafcfb;
}

.git-fields {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(min(180px, 100%), 1fr));
  gap: 8px 10px;
}

.git-fields label {
  display: grid;
  gap: 4px;
  margin: 0;
}

.git-submit-row {
  grid-column: 1 / -1;
  display: flex;
  justify-content: flex-end;
}

.ref-error {
  margin: 0 12px 10px;
  color: var(--danger);
  font-size: 12px;
}

.refs-box.is-compact .collapse-toggle,
.refs-box.is-compact .shortcut-btn,
.refs-box.is-compact .ref-action-btn {
  min-height: var(--tap-min, 44px);
  font-size: 14px;
}
</style>
