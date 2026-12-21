<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'
import UiIcon from '../shared/UiIcon.vue'
import { layoutState } from '../mobile/layout'
import { useSidebarResize } from '../workbench/sidebarResize'
import ProjectFormDialog from './ProjectFormDialog.vue'
import type { ProjectFormMode, ProjectNode } from './projectUi'

const props = defineProps<{
  integrated?: boolean
  scope: string
  nodes: ProjectNode[]
  canCreateTopLevel: boolean
  meId: string
  totalOpenTaskCount?: number
}>()

const emit = defineEmits<{
  select: [scope: string]
  changed: []
  'permission-error': []
}>()

const hidden = ref(false)
const drawer = ref(false)
const panel = ref<HTMLElement>()
const switcher = ref<HTMLButtonElement>()
const closed = ref(new Set<string>())
const active = computed(() => props.nodes.find(p => p.id === props.scope))
const compact = computed(() => layoutState.level === 'compact')
const shown = computed(() => (compact.value ? drawer.value : props.integrated || !hidden.value))
const sidebarResize = useSidebarResize({
  storageKey: 'cairn.sidebarWidth.tasks',
  disabled: () => props.integrated || compact.value || !shown.value,
})
const sidebarStyle = computed(() =>
  !props.integrated && !compact.value && shown.value ? { width: `${sidebarResize.width.value}px` } : undefined,
)
const dialog = ref<{ mode: ProjectFormMode; project?: ProjectNode; parent?: ProjectNode }>()

const descendants = computed(() => {
  const children = new Map<string | null, ProjectNode[]>()
  for (const node of props.nodes) {
    const key = node.parentId
    const group = children.get(key) || []
    group.push(node)
    children.set(key, group)
  }
  return children
})

const rows = computed(() => {
  const result: { node: ProjectNode; depth: number; expandable: boolean }[] = []
  const stack = (descendants.value.get(null) || []).slice().reverse().map(node => ({ node, depth: 0 }))
  while (stack.length) {
    const item = stack.pop()!
    const group = descendants.value.get(item.node.id) || []
    result.push({ ...item, expandable: group.length > 0 })
    if (!closed.value.has(item.node.id)) {
      for (const node of group.slice().reverse()) stack.push({ node, depth: item.depth + 1 })
    }
  }
  return result
})

const activeCount = computed(() => {
  if (active.value && typeof active.value.openTaskCount === 'number') return active.value.openTaskCount
  if (props.scope === 'all' && typeof props.totalOpenTaskCount === 'number') return props.totalOpenTaskCount
  return undefined
})

function isNameOnly(project: ProjectNode): boolean {
  return Boolean(project.isNameOnly || project.myRole === 0)
}

function canCreateChildFor(project: ProjectNode): boolean {
  return Boolean(project.canCreateChild ?? project.canManage)
}

function closeDrawer() {
  if (!drawer.value) return
  drawer.value = false
  switcher.value?.focus()
}

watch([compact, dialog], () => { drawer.value = false })
watch(drawer, (open, _, onCleanup) => {
  if (!open) return
  const dismiss = (event: Event) => {
    if (event.target instanceof Node && !panel.value?.contains(event.target)) drawer.value = false
  }
  document.addEventListener('pointerdown', dismiss)
  document.addEventListener('focusin', dismiss)
  onCleanup(() => {
    document.removeEventListener('pointerdown', dismiss)
    document.removeEventListener('focusin', dismiss)
  })
})

function select(id: string) {
  closeDrawer()
  emit('select', id)
}

function toggle(id: string) {
  const next = new Set(closed.value)
  if (next.has(id)) next.delete(id)
  else next.add(id)
  closed.value = next
}

function openProject(id: string) {
  const project = props.nodes.find(p => p.id === id)
  if (project && !isNameOnly(project)) dialog.value = { mode: 'view', project }
}

function openCreateSubproject(parent: ProjectNode) {
  if (canCreateChildFor(parent)) {
    dialog.value = { mode: 'create', parent }
  }
}

function action(mode: ProjectFormMode, project: ProjectNode) {
  if (mode === 'create') {
    openCreateSubproject(project)
    return
  }
  if (!isNameOnly(project)) dialog.value = { mode, project }
}

watch(
  () => [props.scope, props.nodes, props.canCreateTopLevel],
  () => {
    const index = new Map(props.nodes.map(p => [p.id, p]))
    let parent = active.value?.parentId
    const next = new Set(closed.value)
    while (parent) {
      next.delete(parent)
      parent = index.get(parent)?.parentId
    }
    closed.value = next
    const open = dialog.value
    if (!open) return
    if (open.mode === 'create') {
      if (open.parent) {
        const latestParent = index.get(open.parent.id)
        if (!latestParent || !canCreateChildFor(latestParent)) {
          dialog.value = undefined
        } else if (open.parent !== latestParent) {
          dialog.value = { ...open, parent: latestParent }
        }
      } else if (!props.canCreateTopLevel) {
        dialog.value = undefined
      }
      return
    }
    const id = open.project?.id
    const latest = id ? index.get(id) : undefined
    if (open.mode === 'view') {
      if (!latest || isNameOnly(latest)) {
        dialog.value = undefined
      } else if (open.project !== latest) {
        dialog.value = { ...open, project: latest }
      }
    } else if (open.mode === 'agent-rules') {
      if (!latest || isNameOnly(latest)) {
        dialog.value = undefined
      } else if (open.project !== latest) {
        dialog.value = { ...open, project: latest }
      }
    } else if (!latest?.canManage) {
      dialog.value = undefined
    } else if (open.mode === 'archive' && !(latest.canArchive ?? latest.isOwner ?? latest.myRole === 4)) {
      dialog.value = { mode: 'view', project: latest }
    } else if (open.project !== latest) {
      dialog.value = { ...open, project: latest }
    }
  },
  { immediate: true },
)

function openCreateProject() {
  if (props.canCreateTopLevel) dialog.value = { mode: 'create' }
}

function closeDialog() {
  dialog.value = undefined
  if (compact.value) void nextTick(() => switcher.value?.focus())
}

defineExpose({ openProject, openCreateSubproject, openCreateProject })
</script>

<template>
  <aside ref="panel" class="project-sidebar" @keydown.esc="closeDrawer" :class="{ collapsed: !shown, 'is-compact': compact, integrated }" :style="sidebarStyle">
    <div v-if="compact" class="tree-head compact-head">
      <button
        type="button"
        ref="switcher"
        class="switcher"
        :aria-label="`切换项目：${active?.name || '全部项目'}`"
        :title="active?.name || '全部项目'"
        :aria-expanded="shown"
        @click="drawer = !drawer"
      >
        <span class="switcher-name">{{ active?.name || '全部项目' }}</span>
        <span v-if="activeCount !== undefined" class="switcher-count">{{ activeCount }}</span>
        <UiIcon name="down" class="switcher-caret" :size="15" />
      </button>
    </div>

    <div v-else class="tree-head desktop-head">
      <span v-if="shown" class="tree-heading">项目</span>
      <div class="tree-tools">
        <button
          v-if="shown && canCreateTopLevel"
          type="button"
          class="tree-icon-btn"
          title="新建顶层项目"
          aria-label="新建顶层项目"
          @click="openCreateProject"
        >
          <svg viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M8 3.2V12.8M3.2 8H12.8" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
          </svg>
        </button>
        <button
          v-if="!integrated"
          type="button"
          class="tree-icon-btn"
          :title="shown ? '收起项目树' : '展开项目树'"
          :aria-label="shown ? '收起项目树' : '展开项目树'"
          :aria-expanded="shown"
          @click="hidden = !hidden"
        >
          <UiIcon name="sidebar" />
        </button>
      </div>
    </div>

    <nav v-if="shown" class="tree-nav" aria-label="项目树">
      <button v-if="compact && canCreateTopLevel" type="button" class="root-row compact-create" @click="openCreateProject">
        <UiIcon name="add" /> 新建顶层项目
      </button>
      <button
        type="button"
        class="root-row"
        :class="{ active: scope === 'all' }"
        :aria-current="scope === 'all' ? 'page' : undefined"
        @click="select('all')"
      >
        <UiIcon class="root-icon" name="layers" :size="17" />
        <span class="row-label">全部项目</span>
        <span v-if="typeof totalOpenTaskCount === 'number'" class="row-count">{{ totalOpenTaskCount }}</span>
      </button>

      <div
        v-for="r in rows"
        :key="r.node.id"
        class="node"
        :class="{ active: scope === r.node.id, 'is-name-only': isNameOnly(r.node) }"
        :style="{ '--depth': r.depth }"
      >
        <button
          v-if="r.expandable"
          type="button"
          class="branch"
          :aria-label="(closed.has(r.node.id) ? '展开' : '收起') + r.node.name"
          :aria-expanded="!closed.has(r.node.id)"
          @click="toggle(r.node.id)"
        >
          <svg
            class="branch-chevron"
            :class="{ expanded: !closed.has(r.node.id) }"
            viewBox="0 0 12 12"
            fill="none"
            aria-hidden="true"
          >
            <path
              d="M4.25 2.75L7.75 6L4.25 9.25"
              stroke="currentColor"
              stroke-width="1.5"
              stroke-linecap="round"
              stroke-linejoin="round"
            />
          </svg>
        </button>


        <button
          type="button"
          class="label"
          :title="isNameOnly(r.node) ? `${r.node.name}（无查看权限，仅目录节点）` : r.node.name"
          :aria-current="scope === r.node.id ? 'page' : undefined"
          @click="select(r.node.id)"
        >
          <UiIcon v-if="isNameOnly(r.node)" class="node-lock-icon" name="lock" :size="16" />
          <UiIcon v-else name="folder" :size="17" />
          <span class="label-text">{{ r.node.name }}</span>
        </button>

        <span v-if="!isNameOnly(r.node) && typeof r.node.openTaskCount === 'number'" class="row-count">
          {{ r.node.openTaskCount }}
        </span>

        <button
          v-if="canCreateChildFor(r.node)"
          type="button"
          class="node-create-btn"
          :title="`在「${r.node.name}」下新建子项目`"
          :aria-label="`在 ${r.node.name} 下新建子项目`"
          @click.stop="action('create', r.node)"
        >
          <svg viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M8 3.2V12.8M3.2 8H12.8" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
          </svg>
        </button>
      </div>
      <slot />
    </nav>

    <div
      v-if="shown && !compact && !integrated"
      class="project-sidebar-resizer"
      :class="{ 'is-resizing': sidebarResize.resizing.value }"
      role="separator"
      aria-orientation="vertical"
      aria-label="调整项目树宽度"
      :aria-valuenow="sidebarResize.width.value"
      :aria-valuemin="sidebarResize.minWidth"
      :aria-valuemax="sidebarResize.maxWidth.value"
      tabindex="0"
      @pointerdown="sidebarResize.onPointerDown"
      @dblclick="sidebarResize.reset"
      @keydown="sidebarResize.onKeyDown"
    />

    <ProjectFormDialog
      v-if="dialog"
      :key="dialog.mode === 'create' ? 'create:' + (dialog.parent?.id ?? 'root') : 'manage:' + dialog.project?.id"
      :mode="dialog.mode"
      :project="dialog.project"
      :parent="dialog.parent"
      :me-id="meId"
      @mode="action"
      @changed="emit('changed')"
      @denied="emit('permission-error')"
      @close="closeDialog"
    />
  </aside>
</template>

<style scoped>
.project-sidebar {
  position: relative;
  width: 220px;
  flex: none;
  min-width: 0;
  display: flex;
  flex-direction: column;
  border-right: 1px solid var(--line);
  background: var(--sidebar);
}

.project-sidebar-resizer {
  position: absolute;
  top: 0;
  right: -6px;
  bottom: 0;
  width: 7px;
  z-index: 12;
  cursor: col-resize;
  touch-action: none;
}

.project-sidebar-resizer::after {
  content: '';
  position: absolute;
  top: 0;
  bottom: 0;
  left: 1px;
  width: 2px;
  background: transparent;
  transition: background-color 0.14s ease;
}

.project-sidebar-resizer:hover::after,
.project-sidebar-resizer:focus-visible::after,
.project-sidebar-resizer.is-resizing::after {
  background: var(--accent);
}

.project-sidebar-resizer:focus-visible {
  outline: none;
}

.project-sidebar.collapsed:not(.is-compact) {
  width: 42px;
  align-items: center;
}

.project-sidebar.integrated {
  width: 100%;
  min-height: 0;
  flex: 1;
  border: 0;
  background: transparent;
}
.tree-head, .tree-tools, .switcher, .root-row, .node, .label {
  display: flex;
  align-items: center;
  gap: 8px;
}
.desktop-head {
  justify-content: space-between;
  padding: 12px 14px 8px 20px;
  min-height: 52px;
}
.project-sidebar.collapsed:not(.is-compact) .desktop-head { padding-inline: 4px; justify-content: center; }
.tree-heading { color: var(--task-quiet, #58645f); font-size: 12px; font-weight: 500; }
.tree-icon-btn, .branch, .node-create-btn {
  display: grid;
  place-items: center;
  flex: none;
  width: 28px;
  height: 28px;
  border: 0;
  border-radius: 6px;
  padding: 0;
  background: transparent;
  color: #58645f;
}
.tree-icon-btn svg, .node-create-btn svg { width: 17px; height: 17px; }
.tree-icon-btn:hover, .branch:hover, .node-create-btn:hover { color: var(--accent); background: var(--line); }
.tree-nav {
  flex: 1;
  min-height: 0;
  overflow: auto;
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  align-content: start;
  gap: 2px;
  padding: 0 12px 16px;
}
.root-row, .node {
  min-width: 0;
  min-height: 34px;
  padding: 0 10px;
  border: 0;
  border-radius: var(--control-radius);
  font-size: 13px;
  background: transparent;
  color: var(--ink-2);
  text-align: left;
}
.node {
  gap: 2px;
  padding-left: calc(10px + min(var(--depth), 3) * 16px);
}
.node:has(.branch) { padding-left: calc(2px + min(var(--depth), 3) * 16px); }
.label {
  flex: 1;
  min-width: 0;
  min-height: 34px;
  padding: 0;
  border: 0;
  background: transparent;
  color: inherit;
  text-align: left;
}
.label svg, .root-icon { flex: none; color: #58645f; }
.active .label svg, .active .root-icon { color: currentColor; }
.label-text, .row-label, .switcher-name {
  flex: 1;
  min-width: 0;
  text-overflow: ellipsis;
  overflow: hidden;
  white-space: nowrap;
}
.node:hover, .root-row:hover { background: var(--line-soft); }
.node.active, .root-row.active {
  background: #e6f0ee;
  color: var(--accent);
  font-weight: 650;
  box-shadow: inset 2px 0 var(--accent);
}
.is-name-only { color: #58645f; }
.branch-chevron { width: 14px; height: 14px; }
.branch-chevron.expanded, .switcher[aria-expanded="true"] .switcher-caret { transform: rotate(90deg); }
.node-create-btn { width: 26px; height: 26px; }
.row-count, .switcher-count {
  font-size: 12px;
  font-variant-numeric: tabular-nums;
  color: #58645f;
}
@media (hover: hover) {
  .project-sidebar:not(.is-compact) .node:not(:hover, :focus-within) .node-create-btn {
    position: absolute;
    opacity: 0;
    pointer-events: none;
  }
  .project-sidebar:not(.is-compact) .node:has(.node-create-btn):is(:hover, :focus-within) .row-count { display: none; }
}
.project-sidebar.is-compact {
  flex: 1;
  position: static;
  border: 0;
  background: transparent;
}
.switcher {
  max-width: 100%;
  min-height: var(--tap-min);
  border: 0;
  border-radius: var(--control-radius);
  padding: 0;
  background: transparent;
  font-size: 16px;
  font-weight: 650;
  text-align: left;
  color: var(--ink);
}
.switcher-caret { flex: none; color: var(--muted); }
.switcher[aria-expanded="true"] .switcher-caret { transform: rotate(180deg); }
.project-sidebar.is-compact .tree-nav {
  position: absolute;
  inset: 100% 0 auto;
  z-index: 6;
  max-height: min(64dvh, var(--app-height, 100dvh) - 76px);
  padding-block: 6px;
  border-bottom: 1px solid var(--line);
  background: var(--surface);
  box-shadow: var(--refined-shadow-pop);
}
.is-compact :is(.root-row, .label, .node-create-btn, .branch) {
  min-height: var(--tap-min);
  min-width: var(--tap-min);
  font-size: 16px;
}
.is-compact .compact-create { color: var(--accent); }
</style>
