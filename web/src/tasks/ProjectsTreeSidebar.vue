<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { layoutState } from '../mobile/layout'
import { useSidebarResize } from '../workbench/sidebarResize'
import ProjectFormDialog from './ProjectFormDialog.vue'
import type { ProjectFormMode, ProjectNode } from './projectUi'

const props = defineProps<{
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
const closed = ref(new Set<string>())
const active = computed(() => props.nodes.find(p => p.id === props.scope))
const compact = computed(() => layoutState.level === 'compact')
const shown = computed(() => (compact.value ? drawer.value : !hidden.value))
const sidebarResize = useSidebarResize({
  storageKey: 'cairn.sidebarWidth.tasks',
  disabled: () => compact.value || !shown.value,
})
const sidebarStyle = computed(() =>
  !compact.value && shown.value ? { width: `${sidebarResize.width.value}px` } : undefined,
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

function select(id: string) {
  drawer.value = false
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

defineExpose({ openProject, openCreateSubproject })
</script>

<template>
  <aside class="project-sidebar" :class="{ collapsed: !shown, 'is-compact': compact }" :style="sidebarStyle">
    <div v-if="compact" class="tree-head compact-head">
      <button
        type="button"
        class="secondary-button switcher"
        :aria-expanded="shown"
        @click="drawer = !drawer"
      >
        <span class="switcher-name">{{ active?.name || '全部项目' }}</span>
        <span v-if="activeCount !== undefined" class="switcher-count">{{ activeCount }}</span>
        <span class="switcher-caret" aria-hidden="true">{{ shown ? '▴' : '▾' }}</span>
      </button>
      <button
        v-if="shown && canCreateTopLevel"
        type="button"
        class="secondary-button compact-create"
        @click="dialog = { mode: 'create' }"
      >
        新建顶层项目
      </button>
    </div>

    <div v-else class="tree-head desktop-head">
      <span v-if="shown" class="tree-heading">项目导航</span>
      <div class="tree-tools">
        <button
          v-if="shown && canCreateTopLevel"
          type="button"
          class="tree-icon-btn"
          title="新建顶层项目"
          aria-label="新建顶层项目"
          @click="dialog = { mode: 'create' }"
        >
          <svg viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <path d="M8 3.2V12.8M3.2 8H12.8" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
          </svg>
        </button>
        <button
          type="button"
          class="tree-icon-btn"
          :title="shown ? '收起项目树' : '展开项目树'"
          :aria-label="shown ? '收起项目树' : '展开项目树'"
          :aria-expanded="shown"
          @click="hidden = !hidden"
        >
          <svg viewBox="0 0 16 16" fill="none" aria-hidden="true">
            <rect x="2" y="2.5" width="12" height="11" rx="1.6" stroke="currentColor" stroke-width="1.35" />
            <path d="M6 2.5V13.5" stroke="currentColor" stroke-width="1.35" />
          </svg>
        </button>
      </div>
    </div>

    <nav v-if="shown" class="tree-nav" aria-label="项目树">
      <button
        type="button"
        class="root-row"
        :class="{ active: scope === 'all' }"
        :aria-current="scope === 'all' ? 'page' : undefined"
        @click="select('all')"
      >
        <svg class="root-icon" viewBox="0 0 16 16" fill="none" aria-hidden="true">
          <path d="M2.5 4.2H13.5M2.5 8H13.5M2.5 11.8H13.5" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" />
        </svg>
        <span class="row-label">全部项目</span>
        <span v-if="typeof totalOpenTaskCount === 'number'" class="row-count">{{ totalOpenTaskCount }}</span>
      </button>

      <div class="tree-divider" aria-hidden="true" />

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
        <span v-else class="leaf-slot" aria-hidden="true">
          <span class="leaf-dot" />
        </span>

        <button
          type="button"
          class="label"
          :title="isNameOnly(r.node) ? `${r.node.name}（无查看权限，仅目录节点）` : r.node.name"
          :aria-current="scope === r.node.id ? 'page' : undefined"
          @click="select(r.node.id)"
        >
          <svg
            v-if="isNameOnly(r.node)"
            class="node-lock-icon"
            viewBox="0 0 16 16"
            fill="none"
            aria-hidden="true"
          >
            <rect x="3.5" y="7" width="9" height="6.5" rx="1.4" stroke="currentColor" stroke-width="1.35" />
            <path d="M5.5 7V5.2a2.5 2.5 0 0 1 5 0V7" stroke="currentColor" stroke-width="1.35" stroke-linecap="round" />
          </svg>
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
    </nav>

    <div
      v-if="shown && !compact"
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
      @close="dialog = undefined"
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

.project-sidebar.is-compact {
  width: 100%;
  border-right: 0;
  border-bottom: 1px solid var(--line);
}

.tree-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 6px;
}

.desktop-head {
  min-height: 40px;
  padding: 6px 8px 6px 12px;
  border-bottom: 1px solid var(--line-soft);
}

.project-sidebar.collapsed:not(.is-compact) .desktop-head {
  width: 100%;
  padding: 6px 4px;
  justify-content: center;
}

.tree-heading {
  color: var(--muted);
  font-size: 11.5px;
  font-weight: 650;
  letter-spacing: 0.02em;
  white-space: nowrap;
}

.tree-tools {
  display: inline-flex;
  align-items: center;
  gap: 2px;
}

.tree-icon-btn {
  display: inline-grid;
  place-items: center;
  width: 26px;
  height: 26px;
  min-height: 26px;
  padding: 0;
  border: 0;
  border-radius: 5px;
  background: transparent;
  color: var(--muted);
}

.tree-icon-btn svg {
  width: 14px;
  height: 14px;
}

.tree-icon-btn:hover {
  background: var(--accent-soft);
  color: var(--accent);
}

.compact-head {
  padding: 8px 12px;
  flex-wrap: wrap;
}

.switcher {
  flex: 1;
  min-width: 0;
  display: inline-flex;
  align-items: center;
  gap: 8px;
  justify-content: space-between;
  min-height: var(--tap-min, 44px);
}

.switcher-name {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.switcher-count {
  margin-left: auto;
  padding: 1px 7px;
  border-radius: 999px;
  background: var(--accent-soft);
  color: var(--accent);
  font-size: 12px;
  font-variant-numeric: tabular-nums;
}

.switcher-caret {
  color: var(--muted);
  flex: none;
}

.compact-create {
  min-height: var(--tap-min, 44px);
}

.tree-nav {
  flex: 1;
  min-height: 0;
  overflow-x: hidden;
  overflow-y: auto;
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  align-content: start;
  gap: 2px;
  padding: 8px 7px 14px;
}

.project-sidebar.is-compact .tree-nav {
  max-height: 50dvh;
  padding: 6px 10px 12px;
}

.root-row {
  display: flex;
  align-items: center;
  gap: 8px;
  width: 100%;
  min-height: 30px;
  padding: 4px 8px;
  border: 0;
  border-radius: 6px;
  background: transparent;
  color: var(--ink);
  font-size: 12.5px;
  font-weight: 600;
  text-align: left;
}

.root-row:hover {
  background: #f0f2f2;
}

.root-row.active {
  background: var(--accent-soft);
  color: var(--accent);
}

.root-icon {
  width: 14px;
  height: 14px;
  flex: none;
  color: var(--muted);
}

.root-row.active .root-icon {
  color: var(--accent);
}

.row-label {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.tree-divider {
  height: 1px;
  margin: 5px 6px;
  background: var(--line-soft);
}

.node {
  display: flex;
  align-items: center;
  gap: 3px;
  min-width: 0;
  min-height: 29px;
  padding: 1px 6px 1px calc(4px + min(var(--depth), 5) * 14px);
  border-radius: 6px;
  color: var(--ink-2);
  transition: background-color 0.12s ease;
}

.node:hover {
  background: #f0f2f2;
}

.node.active {
  background: var(--accent-soft);
  color: var(--accent);
}

.branch {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 20px;
  height: 20px;
  min-height: 20px;
  padding: 0;
  flex: none;
  border: 0;
  border-radius: 4px;
  background: transparent;
  color: var(--muted);
}

.branch-chevron {
  width: 12px;
  height: 12px;
  display: block;
  flex: none;
  transition: transform 0.14s ease;
}

.branch-chevron.expanded {
  transform: rotate(90deg);
}

.branch:hover {
  background: rgba(11, 107, 95, 0.08);
  color: var(--accent);
}

.leaf-slot {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 20px;
  height: 20px;
  flex: none;
}

.leaf-dot {
  width: 5px;
  height: 5px;
  border-radius: 999px;
  background: #c5ccd3;
}

.node.active .leaf-dot {
  background: var(--accent);
}

.label {
  display: inline-flex;
  align-items: center;
  flex: 1;
  min-width: 0;
  min-height: 26px;
  padding: 0 2px;
  border: 0;
  background: transparent;
  color: inherit;
  font-size: 12.5px;
  font-weight: 500;
  line-height: 1.3;
  text-align: left;
}

.label-text {
  display: block;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.node.active .label {
  font-weight: 650;
}

.node.is-name-only {
  color: var(--muted);
}

.node.is-name-only .label {
  opacity: 0.78;
}

.node-lock-icon {
  width: 12px;
  height: 12px;
  margin-right: 4px;
  flex: none;
  opacity: 0.78;
}

.node-create-btn {
  display: inline-grid;
  place-items: center;
  flex: none;
  width: 22px;
  height: 22px;
  min-height: 22px;
  padding: 0;
  border: 0;
  border-radius: 4px;
  background: transparent;
  color: var(--muted);
  opacity: 0;
  transition: opacity 0.12s ease, background-color 0.12s ease, color 0.12s ease;
}

.node-create-btn svg {
  width: 12px;
  height: 12px;
}

.node:hover .node-create-btn,
.node:focus-within .node-create-btn,
.node.active .node-create-btn,
.node-create-btn:focus-visible {
  opacity: 1;
}

.node-create-btn:hover {
  background: rgba(11, 107, 95, 0.1);
  color: var(--accent);
}

.project-sidebar.is-compact .node-create-btn {
  opacity: 1;
  width: var(--tap-min, 44px);
  height: var(--tap-min, 44px);
  min-height: var(--tap-min, 44px);
}

.row-count {
  display: inline-flex;
  align-items: center;
  justify-content: flex-end;
  flex: none;
  min-width: 18px;
  text-align: right;
  font-size: 11.5px;
  font-weight: 550;
  line-height: 1;
  color: var(--muted);
  font-variant-numeric: tabular-nums;
}

.node.active .row-count,
.root-row.active .row-count {
  color: var(--accent);
  font-weight: 650;
}

.project-sidebar.is-compact .root-row,
.project-sidebar.is-compact .node {
  min-height: var(--tap-min, 44px);
}

.project-sidebar.is-compact .label {
  min-height: var(--tap-min, 44px);
  font-size: 15px;
}

.project-sidebar.is-compact .branch {
  width: var(--tap-min, 44px);
  height: var(--tap-min, 44px);
  min-height: var(--tap-min, 44px);
}

.project-sidebar.is-compact .branch-chevron {
  width: 14px;
  height: 14px;
}

.project-sidebar.is-compact .row-count {
  font-size: 13px;
  padding-right: 4px;
}

@media (max-width: 760px) {
  .project-sidebar-resizer {
    display: none;
  }
}
</style>
