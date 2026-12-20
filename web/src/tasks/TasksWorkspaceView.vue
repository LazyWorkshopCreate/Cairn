<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { ApiError, onSessionExpired, type Me } from '../api'
import { layoutState } from '../mobile/layout'
import { isTaskId, withoutTaskOverlay } from '../taskRoutes'
import AnalyticsPanel from './AnalyticsPanel.vue'
import ProjectsTreeSidebar from './ProjectsTreeSidebar.vue'
import ReleaseLedgerView from './ReleaseLedgerView.vue'
import RequirementPanel from './RequirementPanel.vue'
import TaskPanel from './TaskPanel.vue'
import { projectsInScope, type ProjectNode, type ProjectTreeResponse } from './projectUi'
import { useProjectTreeReader } from './projectTreeReader'

const props = defineProps<{ me: Me }>()
const projectTree = useProjectTreeReader()
const route = useRoute()
const router = useRouter()
type Tab = 'requirements' | 'tasks' | 'releases' | 'analytics'
const tabs: { id: Tab; name: string }[] = [
  { id: 'requirements', name: '需求' },
  { id: 'tasks', name: '任务' },
  { id: 'releases', name: '软件发布' },
  { id: 'analytics', name: '统计分析' },
]
const compact = computed(() => layoutState.level === 'compact')
const tab = computed<Tab>(() => {
  if (route.name === 'analytics' || route.name === 'analyticsDefinition') return 'analytics'
  if (route.name === 'taskReleases' || route.name === 'taskReleaseDetail') return 'releases'
  if (route.name === 'taskRequirements' || route.name === 'taskRequirementDetail') return 'requirements'
  return 'tasks'
})
const definitionKind = computed(() =>
  route.params.kind === 'reports' || route.params.kind === 'dashboards' ? route.params.kind : undefined,
)
const scope = computed(() => (isTaskId(route.params.projectId) ? route.params.projectId : 'all'))
const nodes = ref<ProjectNode[]>([])
const totalOpenTaskCount = ref<number | undefined>(undefined)
const loaded = ref(false)
const error = ref('')
const canCreateTopLevel = ref(false)
const permissionRevision = ref(0)
const detailRevision = ref(0)
const taskVerification = ref(0)
const seenTabs = ref(new Set<Tab>())
watch(tab, current => { seenTabs.value.add(current) }, { immediate: true })
const sidebar = ref<InstanceType<typeof ProjectsTreeSidebar>>()
const selected = computed(() => nodes.value.find(p => p.id === scope.value))
const selectedIsNameOnly = computed(() => Boolean(selected.value && (selected.value.isNameOnly || selected.value.myRole === 0)))
const writable = computed(() => nodes.value.filter(p => p.canWrite))
const ancestors = computed(() => {
  const chain: ProjectNode[] = []
  for (let p = selected.value; p; p = nodes.value.find(n => n.id === p?.parentId)) chain.unshift(p)
  return chain
})
const currentOpenTaskCount = computed(() => {
  if (selected.value && typeof selected.value.openTaskCount === 'number') return selected.value.openTaskCount
  if (scope.value === 'all' && typeof totalOpenTaskCount.value === 'number') return totalOpenTaskCount.value
  return undefined
})

const task = computed(() => {
  if (isTaskId(route.query.task) && isTaskId(route.query.taskProject))
    return { projectId: route.query.taskProject, taskId: route.query.task }
  if (isTaskId(route.params.taskId) && !route.query.release)
    return { projectId: scope.value, taskId: route.params.taskId }
  return null
})
const release = computed(() => {
  const resultId = isTaskId(route.query.result) ? route.query.result : undefined
  if (isTaskId(route.query.release) && isTaskId(route.query.releaseProject))
    return { projectId: route.query.releaseProject, releaseId: route.query.release, resultId }
  if (isTaskId(route.params.releaseId) && !route.query.task && !route.query.requirement)
    return { projectId: scope.value, releaseId: route.params.releaseId, resultId }
  return null
})
const requirement = computed(() => {
  if (isTaskId(route.query.requirement) && isTaskId(route.query.requirementProject))
    return { projectId: route.query.requirementProject, requirementId: route.query.requirement }
  if (isTaskId(route.params.requirementId) && !route.query.task && !route.query.release)
    return { projectId: scope.value, requirementId: route.params.requirementId }
  return null
})
const denied = computed(() => scope.value !== 'all' && !selected.value)
const deniedDetail = computed(() =>
  [task.value?.projectId, release.value?.projectId, requirement.value?.projectId]
    .some(id => id && !nodes.value.some(project => project.id === id && !project.isNameOnly && project.myRole > 0)),
)

function lostPermissions(incoming: ProjectNode[]) {
  const retained = new Map(projectsInScope(incoming, scope.value).map(project => [project.id, project]))
  return projectsInScope(nodes.value, scope.value).some(previous => {
    const current = retained.get(previous.id)
    return !current || current.myRole < previous.myRole || (previous.canWrite && !current.canWrite)
  })
}

function lostDetailReadAccess(incoming: ProjectNode[]) {
  const retained = new Map(incoming.map(project => [project.id, project]))
  const projectId = task.value?.projectId ?? release.value?.projectId
  return nodes.value.some(previous => {
    const current = retained.get(previous.id)
    if (!current) return true
    if (previous.id === projectId && current.myRole < previous.myRole) return true
    const readableResources = new Set(
      [...current.effectiveWorkspaces, ...current.effectiveSites]
        .filter(resource => resource.accessible)
        .map(resource => resource.id),
    )
    return [...previous.effectiveWorkspaces, ...previous.effectiveSites].some(
      resource => resource.accessible && !readableResources.has(resource.id),
    )
  })
}

let request = 0
let snapshot: { tree: ProjectTreeResponse; json: string } | undefined
async function loadTree() {
  const stamp = ++request
  try {
    const useTree = await projectTree.read()
    if (stamp !== request) return
    const tree = useTree()
    if (tree !== snapshot?.tree) {
      const json = JSON.stringify(tree)
      if (json !== snapshot?.json) {
        if (lostPermissions(tree.nodes)) permissionRevision.value++
        else if ((task.value || release.value) && lostDetailReadAccess(tree.nodes)) detailRevision.value++
        nodes.value = tree.nodes
        canCreateTopLevel.value = tree.canCreateTopLevel
        totalOpenTaskCount.value = typeof tree.totalOpenTaskCount === 'number' ? tree.totalOpenTaskCount : undefined
      }
      snapshot = { tree, json }
    }
    if (task.value) taskVerification.value++
    loaded.value = true
    error.value = ''
  } catch (cause) {
    if (stamp !== request) return
    if (cause instanceof ApiError && [401, 403, 404].includes(cause.status)) clear()
    error.value = loaded.value
      ? '无法联网核对项目。已保留本次编辑，连接恢复后可重试。'
      : '无法读取项目，请检查网络连接后重试。'
  }
}

function clear() {
  request++
  snapshot = undefined
  nodes.value = []
  totalOpenTaskCount.value = undefined
  canCreateTopLevel.value = false
  loaded.value = false
}

const basePath = (id: string, view: Tab) =>
  view === 'tasks' ? (id === 'all' ? '/tasks' : '/tasks/' + id) : '/tasks/' + id + '/' + view
function navigate(id: string, view: Tab) {
  void router.push(basePath(id, view))
}
function openAnalytics(kind?: 'reports' | 'dashboards', id?: string) {
  const base = basePath(scope.value, 'analytics')
  void router.push(kind && isTaskId(id) ? `${base}/${kind}/${id}` : base)
}
function overlayPath() {
  return route.name === 'analyticsDefinition' ? route.path : basePath(scope.value, tab.value)
}
function openTask(projectId: string, taskId: string) {
  void router.push({ path: overlayPath(), query: { ...withoutTaskOverlay(route.query), task: taskId, taskProject: projectId } })
}
function openRelease(projectId: string, releaseId: string, resultId?: string) {
  void router.push({
    path: overlayPath(),
    query: { ...withoutTaskOverlay(route.query), release: releaseId, releaseProject: projectId, result: resultId },
  })
}
function openRequirement(projectId: string, requirementId: string) {
  void router.push({
    path: overlayPath(),
    query: { ...withoutTaskOverlay(route.query), requirement: requirementId, requirementProject: projectId },
  })
}
function closeDetail() {
  void router.replace({ path: overlayPath(), query: withoutTaskOverlay(route.query) })
}
function refreshWhenVisible() {
  if (!document.hidden) void loadTree()
}

let timer: ReturnType<typeof setInterval>
let unsubscribe: (() => void) | undefined
watch(
  () => props.me.id,
  () => {
    clear()
    void loadTree()
  },
  { immediate: true },
)
watch([scope, tab], refreshWhenVisible)
onMounted(() => {
  window.addEventListener('focus', refreshWhenVisible)
  window.addEventListener('online', refreshWhenVisible)
  document.addEventListener('visibilitychange', refreshWhenVisible)
  timer = setInterval(refreshWhenVisible, 30000)
  unsubscribe = onSessionExpired(() => {
    projectTree.clear()
    clear()
  })
})
onUnmounted(() => {
  request++
  clearInterval(timer)
  unsubscribe?.()
  window.removeEventListener('focus', refreshWhenVisible)
  window.removeEventListener('online', refreshWhenVisible)
  document.removeEventListener('visibilitychange', refreshWhenVisible)
})
</script>

<template>
  <div class="tasks-workspace" :class="{ 'is-compact': compact }">
    <ProjectsTreeSidebar
      ref="sidebar"
      :scope="scope"
      :nodes="nodes"
      :me-id="me.id"
      :can-create-top-level="canCreateTopLevel"
      :total-open-task-count="totalOpenTaskCount"
      @select="navigate($event, tab)"
      @changed="loadTree"
      @permission-error="loadTree"
    />

    <main class="task-content">
      <p v-if="error" class="workspace-alert" role="alert">
        {{ error }} <button type="button" class="text-button" @click="loadTree">重试</button>
      </p>
      <p v-if="!loaded && !error" class="workspace-status" role="status">正在读取项目…</p>
      <section v-else-if="loaded && denied" class="workspace-alert" role="alert">
        该项目或记录当前不可访问。
        <button
          type="button"
          class="text-button"
          @click="scope !== 'all' && !selected ? navigate('all', tab) : closeDetail()"
        >
          返回列表
        </button>
      </section>

      <template v-else-if="loaded">
        <p v-if="deniedDetail" class="workspace-alert" role="alert">
          该项目或记录当前不可访问。
          <button type="button" class="text-button" @click="closeDetail">返回列表</button>
        </p>

        <header class="workspace-header">
          <div class="header-top">
            <div class="header-title-row">
              <nav v-if="selected" class="project-path" aria-label="项目路径">
                <button type="button" @click="navigate('all', tab)">全部项目</button>
                <span class="path-sep" aria-hidden="true">/</span>
                <template v-for="ancestor in ancestors.slice(0, -1)" :key="ancestor.id">
                  <span
                    v-if="ancestor.isNameOnly || ancestor.myRole === 0"
                    class="path-node-readonly"
                    :title="`${ancestor.name}（无查看权限）`"
                  >
                    {{ ancestor.name }}
                  </span>
                  <button v-else type="button" @click="navigate(ancestor.id, tab)">{{ ancestor.name }}</button>
                  <span class="path-sep" aria-hidden="true">/</span>
                </template>
              </nav>

              <h1>{{ selected?.name ?? '全部项目' }}</h1>

              <div
                v-if="selected && !selectedIsNameOnly && (selected.effectiveWorkspaces.length || selected.effectiveSites.length)"
                class="resources"
              >
                <template v-for="(r, i) in selected.effectiveWorkspaces" :key="'w' + i">
                  <RouterLink v-if="r.accessible && r.id" class="resource-chip" :to="'/knowledge/' + r.id">
                    <span class="resource-kind">知识库</span>
                    <span>{{ r.name }}</span>
                  </RouterLink>
                  <span v-else class="resource-chip is-restricted">受限知识库</span>
                </template>
                <template v-for="(r, i) in selected.effectiveSites" :key="'s' + i">
                  <RouterLink v-if="r.accessible && r.id" class="resource-chip" :to="'/sites/' + r.id">
                    <span class="resource-kind">站点</span>
                    <span>{{ r.name }}</span>
                  </RouterLink>
                  <span v-else class="resource-chip is-restricted">受限站点</span>
                </template>
              </div>
            </div>

            <button
              v-if="selected && !selectedIsNameOnly"
              type="button"
              class="secondary-button project-detail-btn"
              @click="sidebar?.openProject(selected.id)"
            >
              项目详情
            </button>
          </div>

          <nav v-if="!selectedIsNameOnly" class="task-tabs" aria-label="项目视图">
            <button
              v-for="item in tabs"
              :key="item.id"
              type="button"
              class="task-tab"
              :aria-current="tab === item.id ? 'page' : undefined"
              @click="navigate(scope, item.id)"
            >
              <span>{{ item.name }}</span>
              <span
                v-if="item.id === 'tasks' && currentOpenTaskCount !== undefined"
                class="tab-badge"
              >
                {{ currentOpenTaskCount }}
              </span>
            </button>
          </nav>
        </header>

        <div class="workspace-body">
          <section v-if="selected && selectedIsNameOnly" class="name-only-placeholder" aria-label="目录项目说明">
            <div class="name-only-card">
              <div class="name-only-badge">仅目录位置</div>
              <h2>{{ selected.name }}</h2>
              <p>此目录位置暂无可浏览的项目内容。</p>
              <div class="name-only-actions">
                <button
                  v-if="selected.canCreateChild ?? selected.canManage"
                  type="button"
                  class="primary-button"
                  @click="sidebar?.openCreateSubproject(selected)"
                >
                  在此项目下新建子项目
                </button>
                <button type="button" class="secondary-button" @click="navigate('all', 'tasks')">
                  返回全部项目
                </button>
              </div>
            </div>
          </section>
          <template v-else>
          <RequirementPanel
            v-if="seenTabs.has('requirements') || requirement"
            :scope="scope"
            :writable-projects="writable"
            :me-id="me.id"
            :detail="deniedDetail ? null : requirement"
            :overlay-only="tab !== 'requirements' || !!error"
            :permission-revision="permissionRevision"
            @open-requirement="openRequirement"
            @close-requirement="closeDetail"
            @open-task="openTask"
            @tasks-changed="loadTree"
          />
          <TaskPanel
            v-if="seenTabs.has('tasks') || task"
            :scope="scope"
            :writable-projects="writable"
            :me-id="me.id"
            :detail="deniedDetail ? null : task"
            :overlay-only="tab !== 'tasks' || !!error"
            :permission-revision="permissionRevision"
            :detail-revision="detailRevision"
            :task-verification="taskVerification"
            @open-task="openTask"
            @close-task="closeDetail"
            @open-release="openRelease"
            @open-requirement="openRequirement"
            @permission-error="loadTree"
            @tasks-changed="loadTree"
          />
          <ReleaseLedgerView
            v-if="seenTabs.has('releases') || release"
            :scope="scope"
            :writable-projects="writable"
            :detail="deniedDetail ? null : release"
            :overlay-only="tab !== 'releases' || !!error"
            :permission-revision="permissionRevision"
            :detail-revision="detailRevision"
            @open-release="openRelease"
            @close-release="closeDetail"
            @open-task="openTask"
            @permission-error="loadTree"
          />
          <AnalyticsPanel
            v-if="tab === 'analytics'"
            :scope="scope"
            :writable="scope === 'all' || !!selected?.canWrite"
            :kind="definitionKind"
            :definition-id="isTaskId(route.params.definitionId) ? route.params.definitionId : undefined"
            :key="scope"
            :permission-revision="permissionRevision"
            @navigate="openAnalytics"
            @permission-error="loadTree"
          />
          </template>
        </div>
      </template>
    </main>
  </div>
</template>

<style scoped>
.tasks-workspace {
  min-width: 0;
  min-height: 0;
  flex: 1;
  display: flex;
  background: var(--surface, #fff);
}

.tasks-workspace.is-compact {
  flex-direction: column;
}

.task-content {
  min-width: 0;
  flex: 1;
  display: flex;
  flex-direction: column;
  overflow: auto;
  background: var(--surface, #fff);
}

.workspace-header {
  flex: none;
  padding: 12px clamp(14px, 2vw, 24px) 0;
  border-bottom: 1px solid var(--line);
  background: var(--surface, #fff);
}

.header-top {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px 14px;
  flex-wrap: wrap;
}

.header-title-row {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px 8px;
  min-width: 0;
  flex: 1;
}

.project-path {
  display: inline-flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 4px;
  font-size: 12.5px;
  color: var(--muted);
}

.project-path button {
  min-height: 24px;
  padding: 2px 4px;
  border: 0;
  border-radius: 4px;
  background: transparent;
  color: var(--muted);
  font-size: 12.5px;
}

.project-path button:hover {
  background: var(--canvas);
  color: var(--ink);
}

.path-sep {
  color: #b4bcc4;
  user-select: none;
}

.path-node-readonly {
  padding: 2px 4px;
  color: var(--muted);
  font-size: 12.5px;
  opacity: 0.8;
}

.name-only-placeholder {
  display: grid;
  place-items: center;
  min-height: 280px;
  padding: 24px 12px;
}

.name-only-card {
  width: min(100%, 520px);
  padding: 24px;
  border: 1px solid var(--line);
  border-radius: 12px;
  background-color: var(--sidebar);
  display: grid;
  gap: 10px;
}

.name-only-badge {
  justify-self: start;
  padding: 2px 9px;
  border-radius: 999px;
  background-color: var(--canvas);
  color: var(--muted);
  font-size: 11.5px;
  font-weight: 600;
}

.name-only-card h2 {
  margin: 0;
  font-size: 17px;
  color: var(--ink);
}

.name-only-card p {
  margin: 0;
  color: var(--ink-2);
  font-size: 13.5px;
  line-height: 1.6;
}

.name-only-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  margin-top: 6px;
}

h1 {
  margin: 0;
  font-size: 16px;
  font-weight: 700;
  line-height: 1.3;
  color: var(--ink);
  overflow-wrap: anywhere;
}

.resources {
  display: inline-flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 6px;
  margin-left: 4px;
}

.resource-chip {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  min-height: 24px;
  padding: 2px 8px;
  border: 1px solid #d5e6e0;
  border-radius: 999px;
  background: var(--accent-wash, #f4f8f6);
  color: var(--accent);
  font-size: 11.5px;
  font-weight: 550;
  text-decoration: none;
}

.resource-chip:hover:not(.is-restricted) {
  border-color: var(--accent);
  background: var(--accent-soft);
}

.resource-kind {
  color: var(--muted);
  font-weight: 500;
}

.resource-chip.is-restricted {
  border-color: var(--line);
  background: var(--canvas);
  color: var(--muted);
}

.project-detail-btn {
  min-height: var(--ctrl-h, 28px);
  padding: 4px 11px;
  font-size: var(--ctrl-font, 12px);
  flex: none;
}

.task-tabs {
  display: flex;
  align-items: center;
  gap: 18px;
  margin-top: 8px;
  overflow-x: auto;
  scrollbar-width: none;
}

.task-tabs::-webkit-scrollbar {
  display: none;
}

.task-tab {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  min-height: 36px;
  padding: 6px 2px 8px;
  border: 0;
  border-bottom: 2px solid transparent;
  border-radius: 0;
  background: transparent;
  color: var(--muted);
  font-size: 13px;
  font-weight: 550;
  white-space: nowrap;
}

.task-tab:hover {
  color: var(--ink);
}

.task-tab[aria-current='page'] {
  border-bottom-color: var(--accent);
  color: var(--accent);
  font-weight: 650;
}

.tab-badge {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-width: 18px;
  height: 18px;
  padding: 0 6px;
  border-radius: 999px;
  background: var(--canvas);
  color: var(--muted);
  font-size: 11px;
  font-weight: 650;
  font-variant-numeric: tabular-nums;
}

.task-tab[aria-current='page'] .tab-badge {
  background: var(--accent-soft);
  color: var(--accent);
}

.workspace-body {
  flex: 1;
  min-height: 0;
  padding: 14px clamp(14px, 2vw, 24px) 24px;
}

.workspace-alert {
  margin: 12px clamp(14px, 2vw, 24px) 0;
  padding: 8px 12px;
  border-radius: var(--control-radius);
  background: #fbeceb;
  color: var(--danger);
  font-size: 12.5px;
}

.workspace-status {
  padding: 20px clamp(14px, 2vw, 24px);
  color: var(--muted);
}

.tasks-workspace.is-compact .workspace-header {
  padding: 10px 12px 0;
}

.tasks-workspace.is-compact .workspace-body {
  padding: 12px 12px calc(20px + var(--safe-bottom, 0px));
}

.tasks-workspace.is-compact h1 {
  font-size: 17px;
}

.tasks-workspace.is-compact .project-path button,
.tasks-workspace.is-compact .project-detail-btn,
.tasks-workspace.is-compact .task-tab {
  min-height: var(--tap-min, 44px);
}

.tasks-workspace.is-compact .task-tab {
  font-size: 14px;
}

@media (max-width: 760px) {
  .tasks-workspace {
    flex-direction: column;
  }
}
</style>
