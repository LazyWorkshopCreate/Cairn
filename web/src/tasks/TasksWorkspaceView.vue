<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, onUnmounted, provide, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { api, ApiError, onSessionExpired, type Me } from '../api'
import { layoutState } from '../mobile/layout'
import { isTaskId, withoutTaskOverlay } from '../taskRoutes'
import AnalyticsPanel from './AnalyticsPanel.vue'
import ProjectsTreeSidebar from './ProjectsTreeSidebar.vue'
import ReleaseLedgerView from './ReleaseLedgerView.vue'
import RequirementPanel from './RequirementPanel.vue'
import TaskPanel from './TaskPanel.vue'
import UiIcon from '../shared/UiIcon.vue'
import TaskStatusMark from './TaskStatusMark.vue'
import { search, statusLabel, taskPath, type Result, type TaskStatusCount } from './tasksApi'
import { projectActionTarget, projectsInScope, type ProjectNode, type ProjectTreeResponse } from './projectUi'
import { useProjectTreeReader } from './projectTreeReader'

const props = defineProps<{ me: Me; offline?: boolean }>()
const emit = defineEmits<{ mobileActionsReady: [element: HTMLElement | null] }>()
const mobileActions = ref<HTMLElement>()
const projectTree = useProjectTreeReader()
const rail = document.getElementById('module-navigation')
const standaloneSidebar = ref<HTMLElement>()
const actionTarget = ref<HTMLElement>()
const projectMenu = ref<HTMLDetailsElement>()
provide(projectActionTarget, actionTarget)
const route = useRoute()
const router = useRouter()
type Tab = 'requirements' | 'tasks' | 'releases' | 'analytics'
const tabs: { id: Tab; name: string }[] = [
  { id: 'tasks', name: '任务' },
  { id: 'requirements', name: '需求' },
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
const tasks = ref<InstanceType<typeof TaskPanel>>()
const requirements = ref<InstanceType<typeof RequirementPanel>>()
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

const selectedStatus = ref('all')
const statusCounts = ref<TaskStatusCount[]>([])
const statusRevision = ref(0)
let lastStatusUpdate = 0
const statusError = ref(false)
const mixedWorkflows = ref(false)
const resources = computed(() => {
  const current = selected.value
  if (!current || selectedIsNameOnly.value) return []
  return [
    ...current.effectiveWorkspaces.map(item => ({ item, kind: 'knowledge' as const, label: '知识库' })),
    ...current.effectiveSites.map(item => ({ item, kind: 'sites' as const, label: '站点' })),
  ]
})

// Read one summary per state. Counts come from the server, never from the current page.
let lastStatusScope = ''
watch([scope, loaded, denied, selectedIsNameOnly, permissionRevision, statusRevision, error], async (_, __, onCleanup) => {
  if (!loaded.value || denied.value || selectedIsNameOnly.value || lastStatusScope !== scope.value) {
    statusCounts.value = []
    mixedWorkflows.value = false
  }
  statusError.value = false
  if (!loaded.value || denied.value || selectedIsNameOnly.value || error.value) return
  lastStatusScope = scope.value
  lastStatusUpdate = Date.now()
  const controller = new AbortController()
  onCleanup(() => controller.abort())
  try {
    const response = await api<Result>(taskPath(scope.value) + search({
      presentation: 'status', status: 'all', includeDescendants: true, limit: 1,
    }), { signal: controller.signal, networkOnly: true })
    if (controller.signal.aborted) return
    mixedWorkflows.value = response.bucketMode === 'category'
    statusCounts.value = (response.buckets ?? []).map(({ status, statusCategory, statusColor, statusName, totalCount }) =>
      ({ status, statusCategory, statusColor, statusName, totalCount }))
  } catch {
    if (!controller.signal.aborted) statusError.value = true
  }
})

function refreshTasks(source?: 'tasks' | 'requirements') {
  if (source === 'requirements') void tasks.value?.reload()
  if (source === 'tasks' && tab.value === 'requirements') requirements.value?.refresh()
  statusRevision.value++
  void loadTree()
}

function filterByStatus(status: string) {
  selectedStatus.value = tab.value === 'tasks' && status === selectedStatus.value ? 'all' : status
  tasks.value?.showStatus(selectedStatus.value)
  if (tab.value !== 'tasks') navigate(scope.value, 'tasks')
}

function closeProjectMenu(restoreFocus = false) {
  if (!projectMenu.value?.open) return
  projectMenu.value.open = false
  if (restoreFocus) projectMenu.value.querySelector('summary')?.focus()
}

function dismissProjectMenu(event: Event) {
  if (event.target instanceof Node && !projectMenu.value?.contains(event.target)) closeProjectMenu()
}

watch(scope, () => { selectedStatus.value = 'all' })
watch([scope, compact], () => closeProjectMenu())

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
  if (props.offline) return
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
    // 真实拒绝会清空已加载的面板。临时刷新失败只显示重试提示，不能模拟用户离开标签页。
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
  closeProjectMenu(true)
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
  if (document.hidden || props.offline) return
  if (Date.now() - lastStatusUpdate >= 30_000) statusRevision.value++
  void loadTree()
}

let timer: ReturnType<typeof setInterval>
let unsubscribe: (() => void) | undefined
watch(
  () => props.me.id,
  () => {
    clear()
    if (!props.offline) void loadTree()
  },
  { immediate: true },
)
watch(() => props.offline, (isOffline, wasOffline) => {
  if (wasOffline && !isOffline) {
    statusRevision.value++
    void loadTree()
  }
})
watch([scope, tab], refreshWhenVisible)
onMounted(() => {
  emit('mobileActionsReady', mobileActions.value ?? null)
  document.addEventListener('pointerdown', dismissProjectMenu)
  window.addEventListener('focus', refreshWhenVisible)
  window.addEventListener('online', refreshWhenVisible)
  document.addEventListener('visibilitychange', refreshWhenVisible)
  timer = setInterval(refreshWhenVisible, 30000)
  unsubscribe = onSessionExpired(() => {
    projectTree.clear()
    clear()
  })
})
onBeforeUnmount(() => emit('mobileActionsReady', null))
onUnmounted(() => {
  request++
  clearInterval(timer)
  unsubscribe?.()
  document.removeEventListener('pointerdown', dismissProjectMenu)
  window.removeEventListener('focus', refreshWhenVisible)
  window.removeEventListener('online', refreshWhenVisible)
  document.removeEventListener('visibilitychange', refreshWhenVisible)
})
</script>

<template>
  <div class="tasks-workspace" :class="{ 'is-compact': compact }">
    <div v-if="!rail" ref="standaloneSidebar" v-show="!compact" class="standalone-sidebar" />
    <main class="task-content">
      <header class="header-top">
        <Teleport :to="rail || standaloneSidebar || 'body'" :disabled="compact || !(rail || standaloneSidebar)">
          <ProjectsTreeSidebar
            ref="sidebar"
            :integrated="!!rail && !compact"
            :scope="scope"
            :nodes="nodes"
            :me-id="me.id"
            :can-create-top-level="canCreateTopLevel"
            :total-open-task-count="totalOpenTaskCount"
            @select="navigate($event, tab)"
            @changed="refreshTasks"
            @permission-error="loadTree"
          >
            <template v-if="!compact && (statusCounts.length || statusError)">
              <h2 class="side-label">任务状态</h2>
              <button v-if="statusError" type="button" class="context-row" @click="statusRevision++">
                <UiIcon name="reload" :size="16" /> 重试读取状态
              </button>
              <template v-for="state in statusCounts" :key="state.status">
                <component :is="mixedWorkflows ? 'div' : 'button'" class="context-row"
                  :type="mixedWorkflows ? undefined : 'button'"
                  :aria-pressed="mixedWorkflows ? undefined : tab === 'tasks' && selectedStatus === state.status"
                  @click="!mixedWorkflows && filterByStatus(state.status)">
                  <TaskStatusMark :category="state.statusCategory ?? state.status" :color="state.statusColor" />
                  <span>{{ statusLabel(state.status, state.statusName) }}</span><small>{{ state.totalCount }}</small>
                </component>
              </template>
              <small v-if="mixedWorkflows" class="mixed-hint">跨工作流按状态类别汇总</small>
            </template>
            <template v-if="resources.length">
              <h2 class="side-label">项目关联</h2>
              <template v-for="({ item, kind, label }, i) in resources" :key="kind + i">
                <RouterLink v-if="item.accessible && item.id" class="context-row" :title="label + ' · ' + item.name"
                  :to="'/' + kind + '/' + item.id">
                  <UiIcon :name="kind" :size="17" /><span>{{ item.name }}</span>
                </RouterLink>
                <span v-else class="context-row"><UiIcon name="lock" :size="16" />受限{{ label }}</span>
              </template>
            </template>
          </ProjectsTreeSidebar>
        </Teleport>
        <div v-if="loaded && !denied" class="project-heading" :class="{ 'sr-only': compact }">
          <details v-if="!compact" ref="projectMenu" class="project-menu"
            @keydown.esc.prevent="closeProjectMenu(true)" @focusout="!projectMenu?.contains($event.relatedTarget as Node) && closeProjectMenu()">
            <summary :title="ancestors.map(item => item.name).join(' / ') || '切换项目'" aria-label="切换项目">
              <h1>{{ selected?.name ?? '全部项目' }}</h1><UiIcon name="down" :size="15" />
            </summary>
            <nav class="project-path" aria-label="项目路径">
              <button type="button" :aria-current="scope === 'all' ? 'page' : undefined" @click="navigate('all', tab)">
                <UiIcon name="layers" :size="17" /> 全部项目
              </button>
              <template v-for="project in nodes" :key="project.id">
                <span v-if="project.isNameOnly || project.myRole === 0" class="path-node-readonly">
                  <UiIcon name="lock" :size="16" />{{ project.name }}
                </span>
                <button v-else type="button" :aria-current="scope === project.id ? 'page' : undefined"
                  @click="navigate(project.id, tab)">
                  <UiIcon name="folder" :size="17" />{{ project.name }}
                </button>
              </template>
              <button v-if="canCreateTopLevel" type="button" @click="closeProjectMenu(true); sidebar?.openCreateProject()">
                <UiIcon name="add" :size="17" /> 新建项目
              </button>
            </nav>
          </details>
          <h1 v-else>{{ selected?.name ?? '全部项目' }}</h1>
        </div>
        <div ref="actionTarget" class="project-actions" />
        <button v-if="selected && !selectedIsNameOnly" type="button"
          class="project-detail-btn" aria-label="项目详情" title="项目详情" @click="sidebar?.openProject(selected.id)">
          <UiIcon :name="compact ? 'info' : 'dots'" />
        </button>
        <div id="task-mobile-actions" ref="mobileActions" />
      </header>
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
                class="tab-badge" title="未结任务"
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
            ref="requirements"
            v-if="seenTabs.has('requirements') || requirement"
            :scope="scope"
            :writable-projects="writable"
            :me-id="me.id"
            :detail="deniedDetail ? null : requirement"
            :overlay-only="tab !== 'requirements'"
            :permission-revision="permissionRevision"
            @open-requirement="openRequirement"
            @close-requirement="closeDetail"
            @open-task="openTask"
            @permission-error="loadTree"
            @tasks-changed="refreshTasks('requirements')"
          />
          <TaskPanel
            ref="tasks"
            v-if="seenTabs.has('tasks') || task"
            v-model:status="selectedStatus"
            :status-counts="mixedWorkflows ? [] : statusCounts"
            :scope="scope"
            :writable-projects="writable"
            :me-id="me.id"
            :detail="deniedDetail ? null : task"
            :overlay-only="tab !== 'tasks'"
            :permission-revision="permissionRevision"
            :detail-revision="detailRevision"
            :task-verification="taskVerification"
            @open-task="openTask"
            @close-task="closeDetail"
            @open-release="openRelease"
            @open-requirement="openRequirement"
            @permission-error="loadTree"
            @tasks-changed="refreshTasks('tasks')"
          />
          <ReleaseLedgerView
            v-if="seenTabs.has('releases') || release"
            :scope="scope"
            :writable-projects="writable"
            :detail="deniedDetail ? null : release"
            :overlay-only="tab !== 'releases'"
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
  --ctrl-h: 34px;
  --task-quiet: #5a6572;
  --task-gutter: clamp(16px, 2.4vw, 32px);
  min-width: 0;
  min-height: 0;
  flex: 1;
  display: flex;
  background: var(--surface);
}
.standalone-sidebar { display: flex; flex: none; }
.task-content {
  min-width: 0;
  min-height: 0;
  flex: 1;
  display: flex;
  flex-direction: column;
  overflow: auto;
}
.workspace-header { flex: none; margin-inline: var(--task-gutter); }
.header-top {
  display: flex;
  position: relative;
  flex: none;
  align-items: center;
  min-height: 60px;
  padding: 0 var(--task-gutter);
  border-bottom: 1px solid var(--line);
  gap: 6px;
}
.project-heading { min-width: 0; }
#task-mobile-actions { display: flex; flex: none; align-items: center; }
#task-mobile-actions:empty { display: none; }
.project-menu summary, .project-detail-btn {
  display: flex;
  align-items: center;
  gap: 8px;
  min-height: 34px;
  padding: 0 4px;
  cursor: pointer;
  list-style: none;
  color: var(--task-quiet);
  border: none;
  background: transparent;
  border-radius: var(--control-radius);
}
.project-menu summary::-webkit-details-marker { display: none; }
.project-menu summary:hover, .project-detail-btn:hover { background: var(--canvas); color: var(--accent); }
.project-menu svg { flex: none; }
h1 {
  margin: 0;
  color: var(--ink);
  font-size: 15px;
  font-weight: 650;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.project-actions { margin-left: auto; display: flex; }
.project-detail-btn { width: 34px; flex: none; justify-content: center; }
.project-path {
  display: grid;
  position: absolute;
  top: calc(100% - 8px);
  z-index: 8;
  width: min(282px, 90%);
  max-height: 62dvh;
  overflow: auto;
  padding: 5px;
  background: var(--surface);
  border-radius: 10px;
  border: 1px solid var(--line);
  box-shadow: var(--refined-shadow-pop);
}
.project-path button, .path-node-readonly, .context-row {
  display: flex;
  gap: 9px;
  align-items: center;
  padding: 0 10px;
  min-height: 34px;
  border: 0;
  border-radius: var(--control-radius);
  color: var(--ink-2);
  background: transparent;
  font-size: 13px;
  text-align: left;
  text-decoration: none;
  overflow-wrap: anywhere;
}
.project-path button:hover, :is(a,button).context-row:hover { background: var(--line-soft); }
.project-path button[aria-current], .context-row[aria-pressed="true"] {
  box-shadow: inset 2px 0 var(--accent);
  background: var(--accent-soft);
  color: var(--accent);
  font-weight: 650;
}
.path-node-readonly, .side-label, .mixed-hint { color: #5a6572; }
.side-label { font-size: 12px; font-weight: 500; margin: 20px 10px 6px; }
.mixed-hint { font-size: 12px; margin: 6px 10px; }
.context-row svg { flex: none; color: #5a6572; }
.context-row span { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
.context-row small { margin-left: auto; font-size: 12px; font-variant-numeric: tabular-nums; }
.task-tabs {
  display: flex;
  gap: 28px;
  align-items: center;
  overflow-x: auto;
  scrollbar-width: none;
  border-bottom: 1px solid var(--line);
}
.task-tab {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  flex: none;
  gap: 6px;
  min-height: 50px;
  padding: 2px 1px 0;
  border: 0;
  border-bottom: 2px solid transparent;
  border-radius: 0;
  background: transparent;
  color: var(--task-quiet);
  font-size: 13px;
  white-space: nowrap;
}
.task-tab:hover { color: var(--ink); }
.task-tab[aria-current] { border-bottom-color: var(--accent); color: var(--accent); font-weight: 650; }
.task-tabs .task-tab:focus-visible { outline-offset: -3px; }
.tab-badge {
  border-radius: var(--control-radius);
  padding-inline: 5px;
  background: var(--canvas);
  font-size: 12px;
  font-variant-numeric: tabular-nums;
}
.task-tab[aria-current] .tab-badge { background: var(--accent-soft); }
.workspace-body {
  flex: 1;
  min-width: 0;
  padding: 18px var(--task-gutter) 24px;
}
.workspace-alert {
  margin: 12px var(--task-gutter) 0;
  padding: 8px 12px;
  border-radius: var(--control-radius);
  background: #fbeceb;
  color: #8c2424;
}
.workspace-status { padding: 20px var(--task-gutter); color: var(--muted); }
.is-compact .task-content { --task-gutter: 16px; }
.is-compact .header-top { min-height: 56px; padding-inline: 12px 8px; gap: 0; }
.is-compact .project-detail-btn { width: var(--tap-min); min-height: var(--tap-min); }
.is-compact .task-tabs { justify-content: space-between; gap: 4px; }
.is-compact .task-tab { font-size: 15px; min-width: var(--tap-min); }
.is-compact .tab-badge { display: none; }
.is-compact .workspace-body { padding-block: 12px calc(16px + var(--safe-bottom, 0px)); }
@media (max-height: 510px) {
  .header-top, .task-tab { min-height: 44px; }
  .workspace-body { padding-top: 8px; }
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

.tasks-workspace.is-compact .context-row {
  min-height: var(--tap-min, 44px);
  font-size: 14px;
}
.name-only-actions {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  margin-top: 6px;
}
</style>
