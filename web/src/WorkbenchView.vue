<script setup lang="ts">
import 'element-plus/dist/index.css'
import './element-overrides.css'
import { computed, nextTick, onBeforeUnmount, onMounted, onUnmounted, provide, reactive, ref, shallowRef, watch } from 'vue'
import { useVaultSession, vaultKey } from './vault/session'
import { useRoute, useRouter } from 'vue-router'
import { defineLazyView } from './asyncView'
import { registerUnsavedGuardKey } from './workbench/unsavedGuard'
import { ElDialog, ElTree } from 'element-plus'
import type { LoadFunction, TreeData } from 'element-plus/es/components/tree/src/tree.type'
import type TreeNode from 'element-plus/es/components/tree/src/model/node'
import SourceEditor from './SourceEditor.vue'
import { createProjectTreeReader, projectTreeReaderKey } from './tasks/projectTreeReader'
import type { SourceDoc } from './tasks/tasksApi'
const WorkspaceManager = defineLazyView(() => import('./WorkspaceManager.vue'))
const VaultPanel = defineLazyView(() => import('./vault/VaultPanel.vue'))
const PersonalSettings = defineLazyView(() => import('./PersonalSettings.vue'))
const SiteManager = defineLazyView(() => import('./SiteManager.vue'))
const TasksWorkspaceView = defineLazyView(() => import('./tasks/TasksWorkspaceView.vue'))
const TaskFormDialog = defineLazyView(() => import('./tasks/TaskFormDialog.vue'))
const FileShareDialog = defineLazyView(() => import('./FileShareDialog.vue'))
const LinkAuditDialog = defineLazyView(() => import('./LinkAuditDialog.vue'))
import { api, raw, fileContentUrl, fileUrl, onSessionExpired, previewUrl, isHighRiskTag, securityCategoryLabel, securitySourceLabel, type FileNode, type Me, type SearchHit, type SecurityScanInfo, type Workspace } from './api'
import { confirmAction, promptName } from './dialog'
import { assetOrigin, isDesktopShell } from './platform'
import { consumeLocalWrite, desktopIpcAvailable, desktopOffline, resolveDesktopSaveConflict } from './desktop/bridge'
import { desktopAccessStatus, sessionLogout, type DesktopAccessStatus } from './desktop/session'
import { observeDesktopSync, workspaceAccess } from './desktop/workspaceAccess'
import { desktopMediaUrl, downloadDesktopAsset } from './desktop/assets'
import { type RevisionSynced, matchingRevision } from './desktop/revisions'
import { flushEditorBuffers, recoverDesktopEdit, storeDesktopEdit } from './desktop/editorRecovery'
import { useUnsyncedGuard } from './desktop/unsyncedGuard'
import DocumentToolbar from './workbench/DocumentToolbar.vue'
import UnsyncedGuardDialog from './desktop/UnsyncedGuardDialog.vue'
import DesktopUpdateBanner from './desktop/DesktopUpdateBanner.vue'
import { startDesktopUpdateMonitor } from './desktop/updates'
import {
  exportSyncDrafts,
  setOfflineWorkspaces,
  syncNow,
  syncFeedback,
  syncStatuses,
  type SyncStatus,
} from './desktop/sync'
import {
  conflictLabel,
  defaultConflictCopyName,
  listConflicts,
  readConflictContents,
  resolveConflict,
  type ConflictContents,
  type ConflictItem,
} from './desktop/conflicts'
import { readCachedRevisionText } from './desktop/revisions'
import { renderPreviewHtml, collectImageReferences, PREVIEW_SANDBOX } from './desktop/preview'
import { createScrollSyncController, elementScrollRatio, setElementScrollRatio } from './scrollSync'
import { errorText } from './desktop/errors'
import MobileTabBar from './mobile/MobileTabBar.vue'
import MobileTopBar from './mobile/MobileTopBar.vue'
import BottomSheet from './mobile/BottomSheet.vue'
import MobileEditorToolbar, { type EditorToolbarAction } from './mobile/MobileEditorToolbar.vue'
import MobileDocActionsSheet from './mobile/MobileDocActionsSheet.vue'
import MobileMoveSheet from './mobile/MobileMoveSheet.vue'
import MobileSelectionBar from './mobile/MobileSelectionBar.vue'
import {
  computeDropPosition,
  computeSiblingReorderBeforeId,
  moveNodePosition,
} from './workbench/treeMove'
import { AbortableGeneration } from './workbench/requestGuards'
import { createFileLevels, type FileLocation } from './workbench/fileLevels'
import { useKnowledgeBrowser } from './workbench/useKnowledgeBrowser'
import { rememberPreviewPosition, trackReadingPosition } from './workbench/readingPosition'
import BrowseModeMenu from './workbench/BrowseModeMenu.vue'
import SummaryBrowser from './workbench/SummaryBrowser.vue'
import PreviewContentViewer from './preview/PreviewContentViewer.vue'
import HtmlInteractivePreview from './preview/HtmlInteractivePreview.vue'
import {
  getHtmlPreviewMeta,
  type HtmlPreviewMeta,
  type HtmlPreviewViewMode,
} from './preview/htmlPreview'
import SelectionCommentPopover from './preview/SelectionCommentPopover.vue'
import ThreadHoverPreview from './preview/ThreadHoverPreview.vue'
import { releasePreviewDocument, type PreviewContentPayload } from './preview/documentEnhancer'
import { applyPreviewEnhancements } from './preview/renderPreviewEnhancements'
import {
  attachAnnotationLayer,
  type AnnotationHoverEvent,
  type AnnotationLayer,
  type AnnotationSelection,
  type ClientRectLike,
} from './preview/annotationLayer'
const DiscussionPanel = defineLazyView(() => import('./DiscussionPanel.vue'))
const HistoryDrawer = defineLazyView(() => import('./HistoryDrawer.vue'))
const ConflictDiffDialog = defineLazyView(() => import('./ConflictDiffDialog.vue'))
import { createDiscussion, listDiscussions, revisionFromTag, type AnchorRequest, type DiscussionThread } from './discussions'
import {
  defaultDuplicateName,
  duplicateRevision,
  formatTimestamp,
  historicalPreviewUrl,
  listRevisions,
  readRevisionBlobUrl,
  readRevisionText,
  restoreRevision,
  revisionContentUrl,
  type DuplicateRevisionResponse,
  type RestoreRevisionResponse,
  type RevisionItem,
} from './revisions'
import { layoutState } from './mobile/layout'
import {
  canEditAssetMetadata,
  canHaveChildNodes,
  canonicalDeepLinkPath,
  isTextNodeKind,
  readSelectedNodeSource,
} from './workbench/fileKind'
import { useSidebarResize } from './workbench/sidebarResize'
import { guardedRouteWrite, resolvedRoutePath, RouteApplicationQueue } from './workbench/routeApplication'
import { collectPreviewImageMap } from './workbench/previewImages'
import UiIcon from './shared/UiIcon.vue'
import WorkbenchRail, { type Area } from './workbench/WorkbenchRail.vue'
import GlobalSearchDialog from './shared/GlobalSearchDialog.vue'
import { navigateToSearchHit } from './workbench/searchNavigation'
import SiteNavigation from './sites/SiteNavigation.vue'
import SiteVisibility from './sites/SiteVisibility.vue'
import SiteWorkspace from './sites/SiteWorkspace.vue'
import { siteAccess, type Site, type SiteTab } from './sites/siteReleases'

const props = defineProps<{ me: Me; desktopInstance?: string; desktopAccess?: DesktopAccessStatus }>()
const projectTree = createProjectTreeReader()
provide(projectTreeReaderKey, projectTree)
const unsubscribeProjectTree = onSessionExpired(projectTree.clear)
onBeforeUnmount(() => {
  clearHtmlScanTimer()
  unsubscribeProjectTree()
  projectTree.clear()
})
const emit = defineEmits<{ logout: []; desktopAccess: [status: DesktopAccessStatus]; editorBufferChanged: []; profileChanged: [userId: string, displayName: string]; settingsAccessChanged: [] }>()
const route = useRoute()
const router = useRouter()
// 路由应用按代次串行：快速 A -> B 时 B 一定排队重跑，A 的过期结果不得写回选中项/正文/URL。
const routeApplications = new RouteApplicationQueue()
const routeReady = ref(false)
const isCompact = computed(() => layoutState.level === 'compact')
const keyboardOpen = computed(() => layoutState.keyboardOpen)
type MobileSheet = 'destination' | 'account' | 'document' | 'node' | 'move' | 'site' | null
const mobileSheet = ref<MobileSheet>(null)
const sheetNode = ref<FileNode | null>(null)
const moveTargetNode = ref<FileNode | null>(null)
const sheetSiblings = ref<Pick<FileNode, 'id'>[]>([])
const openThreads = shallowRef<DiscussionThread[]>([])
const openThreadCount = computed(() => openThreads.value.length)
const discussionReads = new AbortableGeneration()
const discussionContext = ref(0)
const summaryInline = ref<HTMLElement>()
const fileSection = ref<HTMLElement>()
const treeRef = ref<InstanceType<typeof ElTree> | null>(null)
const contentViewer = ref<PreviewContentPayload | null>(null)

// 面板切换、文件选中和路由恢复可能在同一交互里先后发起多次导航。
// 统一串行排队，并在回调内实时读取 currentRoute.query，避免各导航基于过期快照
// 互相覆盖 panel / path。
let navigationQueue: Promise<unknown> = Promise.resolve()
function queueNavigation(task: () => Promise<unknown>): Promise<unknown> {
  navigationQueue = navigationQueue.then(task, task)
  return navigationQueue
}
function currentQuery() {
  return { ...router.currentRoute.value.query }
}
const workspaces = ref<Workspace[]>([])
const defaultWorkspaceId = ref(props.me.defaultWorkspaceId)
const workspaceId = ref(defaultWorkspaceId.value)
let workspaceGeneration = 0
const selected = ref<FileNode | null>(null)
const source = ref('')
const savedSource = ref('')
const fileTag = ref('')
const fileLevels = createFileLevels(workspaceId.value)
const { rootId } = fileLevels
const treeKey = ref(0)
const expandedNodeIds = new Set<string>()
const restoredExpandedKeys = ref<string[]>([])
type Panel = 'tree' | 'source' | 'preview' | 'split'
const lastKnowledgeQuery = ref<ReturnType<typeof currentQuery>>({})
function routeMatchesNode(node: FileNode | null) {
  return route.params.workspaceId === workspaceId.value && (node && node.kind !== 0
    ? route.name === 'file' && route.params.fileId === node.id
    : route.name === 'knowledge')
}
// 后退、前进会先更新地址，文件却可能仍在加载。当前文档只接受属于它的面板和历史版本。
watch([() => route.fullPath, () => selected.value?.id], () => {
  if (selected.value && routeMatchesNode(selected.value)) lastKnowledgeQuery.value = currentQuery()
})
const currentPanel = computed<Panel>({
  get: () => {
    const query = area.value === 'knowledge' && (!selected.value || routeMatchesNode(selected.value))
      ? route.query : lastKnowledgeQuery.value
    const value = typeof query.panel === 'string' ? query.panel : ''
    if (value === 'tree' && !isCompact.value && selected.value && selected.value.kind !== 0) return 'preview'
    if (value === 'source' || value === 'preview' || value === 'split' || value === 'tree') return value
    return selected.value && selected.value.kind !== 0 ? 'preview' : 'tree'
  },
  set: value => {
    historyOpen.value = false
    queueNavigation(() => {
      const query = currentQuery()
      delete query.rev
      delete query.compare
      if (value === 'tree') delete query.panel
      else query.panel = value
      return router.replace({ query })
    })
  }
})
const workspaceManager = ref<InstanceType<typeof WorkspaceManager>>()
const fileSidebarCollapsed = ref(false)
const previewTheme = ref<'light' | 'dark'>('light')
const previewWide = ref(false)
const previewFullscreen = ref(false)
const writing = ref(false)
let nextRead = 0
const opening = ref(0)
const busy = computed(() => writing.value || !!opening.value)
const message = ref('')
const error = ref('')
const failedOpen = ref<FileNode | null>(null)
const shell = isDesktopShell()
const vault = shell ? undefined : useVaultSession()
if (vault) provide(vaultKey, vault)
const vaultNote = ref('')
watch(() => route.fullPath, () => { vaultNote.value = '' })
let stopSync: (() => void) | undefined
let disposed = false
const offlineNow = computed(desktopOffline)
const pendingOps = ref(0)
const syncStatusList = ref<SyncStatus[]>([])
// 无待写数据时桌面内核直接删除已撤权的空间，不会返回 revoked 行。
const removedWorkspaces = reactive(new Set<string>())
const offlineScope = ref<string[]>([])
const scopeDirty = ref(false)
const scopeBusy = ref(false)
const conflictItems = ref<ConflictItem[]>([])
const conflictOpen = ref(false)
const resolvingConflict = ref(false)
const desktopConflictOpen = ref(false)
const desktopConflictItem = ref<ConflictItem | null>(null)
const desktopConflictData = ref<ConflictContents | null>(null)
const desktopConflictLoading = ref(false)
const desktopConflictBusy = ref(false)
const desktopConflictError = ref('')
/** 每个冲突的目标文件名草稿：另存副本与同名冲突改名都使用用户可编辑的值。 */
const conflictNameDrafts = reactive<Record<string, string>>({})
const syncBusy = ref(false)
let stopUpdateMonitor: (() => void) | null = null
const searchQuery = ref('')
const searchTag = ref('')
const searchType = ref('')
const searchOpen = ref(false)
const searchShortcutLabel = typeof navigator !== 'undefined' && /mac|iphone|ipad|ipod/i.test(navigator.platform || navigator.userAgent)
  ? '⌘K'
  : 'Ctrl K'
interface FileIndex { revisionId: string; textIndexed: boolean; generationState: string;
  summary: string | null; tags: string[]; model: string | null; securityScan?: SecurityScanInfo }
type NodeDetail = Omit<FileNode, 'path' | 'isLeaf'> & { path?: string }
const fileIndex = ref<FileIndex | null>(null)
const indexError = ref('')
let indexRequestVersion = 0
type SiteManagerHandle = { openFor: (siteId: string, tab?: SiteTab) => Promise<void> | void; show: () => Promise<void> | void }
const siteManager = ref<SiteManagerHandle | null>(null)
const taskDocument = ref<SourceDoc | null>(null)
const siteWorkspace = ref<InstanceType<typeof SiteWorkspace>>()
const siteRefreshVersion = ref(0)
const area = computed<Area>(() => {
  if (route.meta.area === 'tasks') return 'tasks'
  if (route.name === 'sites') return 'sites'
  if (route.name === 'settings') return 'settings'
  return 'knowledge'
})
const moduleCollapsed = ref(false)
const railCollapsed = computed(() => !isCompact.value && (area.value === 'knowledge'
  ? fileSidebarCollapsed.value : moduleCollapsed.value))
const sites = ref<Site[]>([])
const siteId = ref('')
const sitePanel = computed<'list' | 'preview'>({
  get: () => {
    // 手机端按路由参数区分“站点列表 / 站点详情”，避免旧 panel query 让返回列表时停在空预览。
    if (isCompact.value) {
      if (route.query.panel === 'list') return 'list'
      return route.params.siteId ? 'preview' : 'list'
    }
    if (route.query.panel === 'list') return 'list'
    if (route.query.panel === 'preview') return 'preview'
    return route.params.siteId ? 'preview' : 'list'
  },
  set: value => {
    queueNavigation(() => {
      const query = currentQuery()
      query.panel = value
      return router.replace({ query })
    })
  }
})
const siteError = ref('')
const sitesLoading = ref(false)
const siteListRequest = new AbortableGeneration()
const sitePagePath = ref('')
onBeforeUnmount(() => siteListRequest.cancel())
const createOpen = ref(false)
const createType = ref<'markdown' | 'html'>('markdown')
const createName = ref('')
const metadataOpen = ref(false)
const metadataDescription = ref('')
const metadataTags = ref('')
const moveOpen = ref(false)
const moveName = ref('')
const renameTarget = ref<FileNode | null>(null)
const contextMenu = ref<{ x: number; y: number; node: FileNode } | null>(null)
const contextMenuElement = ref<HTMLElement | null>(null)
let contextMenuReturnFocus: HTMLElement | null = null
const workspaceMenuOpen = ref(false)
const imageInput = ref<HTMLInputElement | null>(null)
const assetInput = ref<HTMLInputElement | null>(null)
const textInput = ref<HTMLInputElement | null>(null)
const resourceMenu = ref<HTMLDetailsElement | null>(null)
type FileShareDialogHandle = { show: (node: FileNode | null, workspaceId: string, name?: string) => Promise<void> | void }
const fileShareDialog = ref<FileShareDialogHandle | null>(null)
type LinkAuditDialogHandle = { show: (workspaceId: string, name?: string, node?: FileNode | null) => Promise<void> | void }
const linkAuditDialog = ref<LinkAuditDialogHandle | null>(null)
const actionParent = ref<FileLocation | null>(null)
let pendingResource: ((target: FileLocation) => void) | null = null
const replacingImage = ref(false)
const lastTextPath = ref('')
const sourceEditor = ref<InstanceType<typeof SourceEditor> | null>(null)
const previewFrame = ref<HTMLIFrameElement | null>(null)
let previewScrollWindow: Window | null = null
let previewScrollDocument: Document | null = null
let stopReadingPosition: (() => void) | undefined
const scrollSync = createScrollSyncController((target, ratio) => {
  if (target === 'preview') {
    return setElementScrollRatio(previewScrollElement(), ratio)
  }
  return sourceEditor.value?.scrollToRatio(ratio) ?? false
})

const workspace = computed(() => workspaces.value.find(item => item.id === workspaceId.value))
const canShare = computed(() => Boolean(workspace.value) && !shell)
const canModerate = computed(() => Boolean(workspace.value))
const discussionRevision = computed(() => revisionFromTag(fileTag.value))
const discussionOffline = computed(() => shell && offlineNow.value)
const showDiscussion = ref(false)
const pendingSelection = ref<{ quote: string; anchor: AnchorRequest } | null>(null)
const activeThreadId = ref<string | null>(null)
type DiscussionPanelHandle = { load: () => Promise<void> | void; isReanchoring: boolean }
const discussionPanel = ref<DiscussionPanelHandle | null>(null)
let annotationLayer: AnnotationLayer | null = null
const commentPopoverMode = ref<'hidden' | 'prompt' | 'compose'>('hidden')
const floatingSelection = ref<{ quote: string; anchor: AnchorRequest; rect?: ClientRectLike } | null>(null)
const floatingBusy = ref(false)
const floatingError = ref('')
const hoveredThread = ref<AnnotationHoverEvent | null>(null)
let hoverHideTimer: number | undefined

const historyOpen = ref(false)
const historyInitialRevId = ref<string | null>(null)
const historyInitialCompareId = ref<string | null>(null)
const currentRevisionNumber = ref<number | null>(null)
let revisionBadgeVersion = 0
const viewedRevision = ref<RevisionItem | null>(null)
const viewedRevisionText = ref('')
const viewedImageUrl = ref('')
let inspectVersion = 0
const historyOffline = computed(() => shell && offlineNow.value)

const saveConflictOpen = ref(false)
const saveConflictLoading = ref(false)
const saveConflictBusy = ref(false)
const saveConflictError = ref('')
const saveConflictTarget = ref<{
  workspaceId: string
  node: FileNode
  conflictId: string | null
  etag: string
  content: string
} | null>(null)
let saveConflictReadVersion = 0

const dirty = computed(() => !!selected.value && isTextNodeKind(selected.value.kind) && source.value !== savedSource.value)
const editorSnapshot = computed(() => selected.value && ({
  instanceId: props.desktopInstance ?? '',
  workspaceId: workspaceId.value,
  nodeId: selected.value.id,
  buffer: dirty.value ? { filePath: selected.value.path, content: source.value, etag: fileTag.value } : null,
}))
let retainedDraft: string | undefined
watch(editorSnapshot, (next, previous) => {
  if (!shell || !desktopIpcAvailable()) return
  if (previous?.instanceId && previous.buffer && (!next || next.nodeId !== previous.nodeId ||
    next.workspaceId !== previous.workspaceId || next.instanceId !== previous.instanceId)) {
    if (previous.nodeId !== retainedDraft && previous.instanceId === props.desktopInstance) {
      void persistEditor({ ...previous, buffer: null })
    }
  }
  retainedDraft = undefined
  if (next?.instanceId && (next.buffer || (previous?.buffer && previous.nodeId === next.nodeId &&
    previous.workspaceId === next.workspaceId && previous.instanceId === next.instanceId))) {
    void persistEditor(next)
  }
}, { flush: 'post' })

async function persistEditor(snapshot: Parameters<typeof storeDesktopEdit>[0]) {
  try {
    await storeDesktopEdit(snapshot)
    if (props.desktopAccess !== 'online') emit('editorBufferChanged')
  } catch (cause) { error.value = errorText(cause) }
}

const fileIsText = computed(() => isTextNodeKind(selected.value?.kind))
const selectedPreview = computed(() => {
  if (!selected.value) return ''
  if (viewedRevision.value && !viewedRevision.value.isCurrent) {
    return historicalPreviewUrl(
      workspaceId.value,
      selected.value.id,
      viewedRevision.value.id,
      previewTheme.value,
      previewWide.value,
    )
  }
  return previewUrl(workspaceId.value, selected.value.path) +
    `?${new URLSearchParams({ v: fileTag.value, theme: previewTheme.value, wide: String(previewWide.value) })}`
})
const currentSyncStatus = computed(() =>
  syncStatusList.value.find(item => item.id === workspaceId.value))
const availability = computed(() => workspaceAccess(
  currentSyncStatus.value, removedWorkspaces.has(workspaceId.value), offlineNow.value,
))
const offlinePinned = computed(() => availability.value.pinned)
const leaseExpired = computed(() => availability.value.expired)
const currentRevoked = computed(() => availability.value.revoked)
const unavailableReason = computed(() => shell ? availability.value.reason : '')
// 桌面队列支持 Markdown、HTML 与图片 PUT。元数据、移动、删除及通用附件需要联网。
const canWrite = computed(() => !!workspace.value && !unavailableReason.value)
const canManageFiles = computed(() => canWrite.value && !offlineNow.value)
const treeFailure = ref('')
// 本地协议只在「已固定离线且租约有效」时可用；否则改用 IPC 取图（§9.2）。
const imageFallback = ref(false)
const imageHostedLocally = computed(() =>
  offlinePinned.value && !leaseExpired.value && !imageFallback.value)
// 预览里的相对图片由界面通过已认证通道取回并内联为 data URL，
// 这样在线（含未固定离线）与离线（缓存回退）都能显示（§9.2）。
const previewImages = ref<Record<string, string>>({})
// 每次刷新/切换/卸载都会 abort 前一轮在途图片请求，过期回调不得写回新文档（SOL-R1-22）。
const previewImageRefresher = new AbortableGeneration()
const desktopPreviewHtml = computed(() => {
  if (!selected.value) return ''
  // 自定义协议统一用 localhost 主机：Windows/WebView2 会改写为
  // http://cairn-asset.localhost/ws/...，Rust 侧按同样规则解析（§9.2）。
  const base = offlinePinned.value
    ? `${assetOrigin()}ws/${workspaceId.value}/node/${selected.value.id}/`
    : ''
  const htmlSource = viewedRevision.value && !viewedRevision.value.isCurrent
    ? viewedRevisionText.value
    : savedSource.value
  return renderPreviewHtml(htmlSource, selected.value.kind, previewTheme.value,
    base, previewImages.value, previewWide.value)
})

const htmlPreviewMode = ref<HtmlPreviewViewMode>('interactive')
const htmlPreviewMeta = ref<HtmlPreviewMeta | null>(null)
const htmlPreviewMetaBusy = ref(false)
const htmlPreviewMetaError = ref('')
const htmlFallbacks = new Map<string, string>()
const htmlFallbackReason = ref('')
const pendingScrollThreadId = ref<string | null>(null)
let htmlPreviewLoadVersion = 0
let htmlScanTimer: number | undefined
let htmlAutoRetryCount = 0

const activeHtmlRevisionId = computed(() => {
  if (!selected.value || selected.value.kind !== 2) return null
  if (viewedRevision.value && !viewedRevision.value.isCurrent) return viewedRevision.value.id
  return revisionFromTag(fileTag.value) || selected.value.currentRevisionId || null
})

const htmlPreviewKey = computed(() => JSON.stringify([workspaceId.value, selected.value?.id, activeHtmlRevisionId.value]))

const htmlIsOfflineLocked = computed(() => shell && (offlineNow.value || !navigator.onLine))
const htmlInteractiveAllowed = computed(() =>
  !shell
  && selected.value?.kind === 2
  && !htmlIsOfflineLocked.value
  && !htmlFallbackReason.value
  && !!htmlPreviewMeta.value
  && htmlPreviewMeta.value.recommendedChannel === 'viewer_isolated',
)
const effectiveHtmlMode = computed<HtmlPreviewViewMode>(() =>
  selected.value?.kind === 2 && htmlInteractiveAllowed.value && htmlPreviewMode.value === 'interactive'
    ? 'interactive'
    : 'annotated',
)
const htmlStatusBanner = computed<{ tone: 'info' | 'warn' | 'danger'; text: string; canRefresh?: boolean } | null>(() => {
  if (selected.value?.kind !== 2) return null
  if (htmlIsOfflineLocked.value) {
    return { tone: 'warn', text: '离线模式仅提供静态安全视图，请联网后查看交互内容。' }
  }
  if (shell) {
    return { tone: 'info', text: '桌面端以静态安全视图展示 HTML 文档，如需交互预览请在浏览器打开。' }
  }
  if (htmlFallbackReason.value) {
    const reason = htmlFallbackReason.value
    const text = reason === 'delivery_failed' ? '交互预览加载失败'
      : reason === 'external_resources' ? '文档引用了外部资源'
      : reason === 'ticket_rejected' ? '服务端拒绝了交互预览' : '交互预览不可用'
    return { tone: 'warn', text: text + '，已切换到静态安全视图。' }
  }
  if (htmlPreviewMetaError.value) {
    return { tone: 'danger', text: htmlPreviewMetaError.value, canRefresh: true }
  }
  const meta = htmlPreviewMeta.value
  if (!meta) return null
  switch (meta.fallbackReason) {
    case 'restricted':
      return { tone: 'warn', text: '受限内容仅提供静态只读安全预览。' }
    case 'high_risk_content':
      return { tone: 'danger', text: '检测到高危内容，已锁定无脚本安全视图。' }
    case 'scan_pending':
      return { tone: 'info', text: '正在进行安全扫描与索引，扫描通过后将启用交互预览。', canRefresh: true }
    case 'scan_failed':
      return { tone: 'warn', text: '安全扫描未通过或已失败，当前显示静态安全视图。', canRefresh: true }
    case 'viewer_origin_unconfigured':
      return { tone: 'warn', text: '当前访问地址无法建立交互预览，显示静态安全视图。' }
    case 'external_resources':
      return { tone: 'info', text: '文档引用了外部资源，显示静态安全视图。' }
    case 'asset_limit_exceeded':
    case 'file_too_large':
      return { tone: 'warn', text: '文档体积或资源引用超出交互限制，当前显示静态安全视图。' }
    default:
      return null
  }
})

function clearHtmlScanTimer() {
  if (htmlScanTimer !== undefined) {
    window.clearTimeout(htmlScanTimer)
    htmlScanTimer = undefined
  }
}

function resetHtmlPreviewState() {
  clearHtmlScanTimer()
  htmlAutoRetryCount = 0
  htmlPreviewLoadVersion++
  htmlPreviewMeta.value = null
  htmlFallbackReason.value = ''
  htmlPreviewMetaError.value = ''
  htmlPreviewMetaBusy.value = false
  pendingScrollThreadId.value = null
  htmlPreviewMode.value = 'interactive'
}

function setHtmlPreviewMode(mode: HtmlPreviewViewMode) {
  if (mode === 'interactive' && !htmlInteractiveAllowed.value) return
  htmlPreviewMode.value = mode
}

function onRequestAnnotatedView(threadId?: string) {
  if (threadId) {
    activeThreadId.value = threadId
    pendingScrollThreadId.value = threadId
  }
  htmlPreviewMode.value = 'annotated'
}

function onActivateDiscussionThread(threadId: string) {
  activeThreadId.value = threadId
  if (selected.value?.kind !== 2 || effectiveHtmlMode.value === 'annotated') {
    annotationLayer?.scrollToThread(threadId)
  }
}

function onHtmlInteractiveFallback(reason = 'delivery_failed') {
  htmlFallbacks.set(htmlPreviewKey.value, reason)
  htmlFallbackReason.value = reason
  htmlPreviewMode.value = 'annotated'
  void loadHtmlPreviewMeta({ force: true, preserveMode: true })
}

async function loadHtmlPreviewMeta(options: { force?: boolean; preserveMode?: boolean } = {}) {
  const node = selected.value
  if (!node || node.kind !== 2 || area.value !== 'knowledge') {
    resetHtmlPreviewState()
    return
  }
  if (htmlIsOfflineLocked.value) {
    clearHtmlScanTimer()
    htmlPreviewMeta.value = null
    htmlPreviewMetaError.value = ''
    htmlPreviewMode.value = 'annotated'
    return
  }
  clearHtmlScanTimer()
  if (options.force) htmlAutoRetryCount = 0
  const seq = ++htmlPreviewLoadVersion
  const targetWorkspace = workspaceId.value
  const targetRev = activeHtmlRevisionId.value
  htmlPreviewMetaBusy.value = true
  htmlPreviewMetaError.value = ''
  try {
    const meta = await getHtmlPreviewMeta(targetWorkspace, node.id, targetRev)
    if (seq !== htmlPreviewLoadVersion || workspaceId.value !== targetWorkspace || selected.value?.id !== node.id) return
    htmlPreviewMeta.value = meta
    if (meta.recommendedChannel === 'sanitized_only') {
      htmlPreviewMode.value = 'annotated'
      if (meta.fallbackReason === 'scan_pending' && htmlAutoRetryCount < 2) {
        const delay = htmlAutoRetryCount === 0 ? 4000 : 8000
        htmlAutoRetryCount++
        htmlScanTimer = window.setTimeout(() => {
          void loadHtmlPreviewMeta({ preserveMode: true })
        }, delay)
      }
    } else if (!options.preserveMode && !htmlFallbackReason.value) {
      htmlPreviewMode.value = 'interactive'
    }
  } catch (cause) {
    if (seq !== htmlPreviewLoadVersion) return
    htmlPreviewMeta.value = null
    htmlPreviewMetaError.value = errorText(cause, '无法读取 HTML 交互预览策略。')
    htmlPreviewMode.value = 'annotated'
  } finally {
    if (seq === htmlPreviewLoadVersion) htmlPreviewMetaBusy.value = false
  }
}

watch(
  () => [area.value, workspaceId.value, selected.value?.id, selected.value?.kind, activeHtmlRevisionId.value, htmlIsOfflineLocked.value] as const,
  ([nextArea, , nextId, nextKind]) => {
    if (nextArea !== 'knowledge' || !nextId || nextKind !== 2) {
      resetHtmlPreviewState()
      return
    }
    htmlAutoRetryCount = 0
    htmlFallbackReason.value = htmlFallbacks.get(htmlPreviewKey.value) ?? ''
    htmlPreviewMode.value = htmlFallbackReason.value ? 'annotated' : 'interactive'
    void loadHtmlPreviewMeta()
  },
  { immediate: true },
)

watch([workspaceId, () => selected.value?.id, discussionRevision, () => viewedRevision.value?.id], () => {
  discussionContext.value++
  discussionReads.cancel()
  openThreads.value = []
  pendingSelection.value = null
  floatingBusy.value = false
  if (!shell) detachPreview()
}, { flush: 'sync' })
// 节点和修订可能在同一次打开中先后变化，合并为一次读取。
watch(discussionContext, () => { void refreshDiscussionHighlights() })
watch(previewFrame, (_, previous) => {
  releasePreviewDocument(previous)
  detachPreview()
}, { flush: 'sync' })
onBeforeUnmount(() => releasePreviewDocument(previewFrame.value))
const selectedImageObjectUrl = ref('')
function previewMediaUrl(node: FileNode) {
  const base = `/v1/workspaces/${workspaceId.value}/files/nodes/${node.id}/preview-media`
  return viewedRevision.value && !viewedRevision.value.isCurrent
    ? `${base}?revisionId=${encodeURIComponent(viewedRevision.value.id)}` : base
}
const selectedImage = computed(() => {
  if (!selected.value) return ''
  if (selected.value.previewOnly) return previewMediaUrl(selected.value)
  if (viewedRevision.value && !viewedRevision.value.isCurrent) {
    return viewedImageUrl.value
  }
  if (isDesktopShell()) {
    if (imageHostedLocally.value) {
      return `${assetOrigin()}ws/${workspaceId.value}/node/${selected.value.id}` +
        `?rev=${encodeURIComponent(fileTag.value)}`
    }
    return selectedImageObjectUrl.value
  }
  return fileContentUrl(workspaceId.value, selected.value.id) + `?v=${encodeURIComponent(fileTag.value)}`
})
const selectedSite = computed(() => sites.value.find(item => item.id === siteId.value))

const mediaFailed = ref(false)
const assetExtension = computed(() => (selected.value?.name ?? '').toLowerCase().split('.').pop() ?? '')
const assetIsViewableDocument = computed(() => assetExtension.value === 'pdf')
const assetIsMedia = computed(() => ['mp4', 'mp3', 'm4a'].includes(assetExtension.value))
const assetIsAttachment = computed(() =>
  !assetIsViewableDocument.value && !assetIsMedia.value)
const assetIsArchivedOrDesign = computed(() =>
  ['zip', 'rar', '7z', 'tar', 'gz', 'tgz', 'psd', 'ai', 'sketch', 'fig', 'dwg'].includes(assetExtension.value))
const selectedAssetUrl = computed(() => {
  if (!selected.value) return ''
  if (selected.value.previewOnly) return assetIsMedia.value ? previewMediaUrl(selected.value) : ''
  if (viewedRevision.value && !viewedRevision.value.isCurrent) {
    return revisionContentUrl(workspaceId.value, viewedRevision.value.id)
  }
  return fileContentUrl(workspaceId.value, selected.value.id) + `?v=${encodeURIComponent(fileTag.value)}`
})
const selectedMediaUrl = computed(() => shell && selected.value
  ? desktopMediaUrl(workspaceId.value, selected.value.id, fileTag.value, !!selected.value.previewOnly,
    viewedRevision.value?.isCurrent === false ? viewedRevision.value.id : undefined)
  : selectedAssetUrl.value)

async function downloadSelectedAsset() {
  if (!selected.value || selected.value.previewOnly) return
  try { await downloadDesktopAsset(selectedAssetUrl.value, selected.value.name) }
  catch (cause) { error.value = errorText(cause) }
}
function openViewer(): void {
  const node = selected.value
  if (!node) return
  const revId = viewedRevision.value && !viewedRevision.value.isCurrent ? viewedRevision.value.id : null
  if (shell) {
    void queueNavigation(() => router.push({ name: 'viewer', query: {
      workspaceId: workspaceId.value, fileId: node.id, revisionId: revId ?? undefined,
    } }))
    return
  }
  const revQuery = revId ? `&revisionId=${encodeURIComponent(revId)}` : ''
  window.open(
    `/viewer?workspaceId=${encodeURIComponent(workspaceId.value)}&fileId=${encodeURIComponent(node.id)}${revQuery}`,
    '_blank', 'noopener,noreferrer')
}

watch(() => [selected.value?.id, fileTag.value, viewedRevision.value?.id], () => { mediaFailed.value = false })
// 手机端“文件树 → 文档详情”的层级：知识库根路由为导航页，文件路由为详情页；
// panel=tree 的旧链接仍然显示文件树，保持既有 URL 兼容。
const showMobileTree = computed(() => area.value === 'knowledge'
  && (route.name === 'knowledge' || route.query.panel === 'tree'))
// 返回列表时仍显示刚读的文件。这里只保留节点信息，不保留已确认丢弃的正文。
const mobileLast = ref<FileNode | null>(null)
const navigationSelection = computed(() => selected.value ?? (isCompact.value ? mobileLast.value : null))
const browser = useKnowledgeBrowser(fileLevels, navigationSelection, computed(() =>
  !!workspace.value && area.value === 'knowledge' && !railCollapsed.value && !unavailableReason.value
  && (!isCompact.value || showMobileTree.value),
), offlineNow)
const clearBrowserSession = onSessionExpired(() => {
  browser.clear()
  fileLevels.reset('')
})
onBeforeUnmount(clearBrowserSession)
const summaryColumn = computed(() => browser.summary && !unavailableReason.value && layoutState.level === 'wide'
  && currentPanel.value !== 'split' && !showDiscussion.value && !historyOpen.value)
const defaultRailWidth = (viewport: number) => viewport < 1024 ? 220 : Math.min(292, Math.max(244, Math.round(viewport * 0.19)))
const knowledgeSidebarResize = useSidebarResize({
  storageKey: 'cairn.sidebarWidth.knowledge',
  defaultWidth: defaultRailWidth,
  disabled: () => area.value !== 'knowledge' || isCompact.value || fileSidebarCollapsed.value || browser.summary,
})
const tasksSidebarResize = useSidebarResize({
  storageKey: 'cairn.sidebarWidth.tasks',
  defaultWidth: defaultRailWidth,
  disabled: () => area.value !== 'tasks' || isCompact.value || moduleCollapsed.value || offlineNow.value,
})
const activeSidebarResize = computed(() => area.value === 'tasks' ? tasksSidebarResize : knowledgeSidebarResize)
const railResizable = computed(() => !isCompact.value && !railCollapsed.value &&
  ((area.value === 'knowledge' && !browser.summary) || (area.value === 'tasks' && !offlineNow.value)))
const railStyle = computed(() => {
  if (railResizable.value) return { width: `${activeSidebarResize.value.width.value}px` }
  if (area.value === 'knowledge' && browser.summary && !isCompact.value && !railCollapsed.value) {
    return { width: summaryColumn.value ? 'clamp(205px, 16vw, 252px)' : 'clamp(242px, 28vw, 320px)' }
  }
})
const taskMobileActions = ref<HTMLElement | null>(null)
const mobileActionsTarget = computed(() => isCompact.value && area.value === 'tasks' && !offlineNow.value
  ? taskMobileActions.value : null)
const mobileTitle = computed(() => {
  if (area.value === 'tasks') return '任务'
  if (area.value === 'settings') return '个人设置'
  if (area.value === 'sites') return selectedSite.value?.title ?? '站点'
  if (showMobileTree.value) return '知识库'
  return selected.value?.name.replace(/\.md$/i, '') || selected.value?.name || '知识库'
})
const mobileEditing = computed(() => area.value === 'knowledge' && !showMobileTree.value
  && fileIsText.value && !selected.value?.previewOnly && currentPanel.value === 'source')
const mobileReadOnly = computed(() => !canWrite.value || viewedRevision.value?.isCurrent === false)
const mobileSubtitle = computed(() => {
  if (area.value !== 'knowledge' || showMobileTree.value) return ''
  if (mobileReadOnly.value && mobileEditing.value) return viewedRevision.value ? '历史只读' : '只读'
  return dirty.value ? '未保存' : mobileEditing.value ? '已保存' : ''
})
const mobileShowBack = computed(() => (area.value === 'knowledge' && !showMobileTree.value)
  || (area.value === 'sites' && !!siteId.value))
const mobileBackLabel = computed(() => area.value === 'sites' ? '返回站点列表'
  : browser.summary ? '返回摘要列表' : '返回文件树')

function clearSiteSelection() {
  siteListRequest.cancel()
  sitesLoading.value = false
  siteId.value = ''
  sitePagePath.value = ''
  siteError.value = ''
}

function syncSitePagePath() {
  const routeSiteId = route.params.siteId
  if (!routeReady.value || route.name !== 'sites' || !routeSiteId || routeSiteId !== siteId.value || !selectedSite.value?.currentReleaseId) return
  sitePagePath.value = typeof route.query.pagePath === 'string' ? route.query.pagePath : ''
}
watch(() => route.query.pagePath, syncSitePagePath)

function siteRootQuery() {
  const query = currentQuery()
  delete query.pagePath
  delete query.heading
  return query
}

async function loadSites() {
  if (route.name !== 'sites' || offlineNow.value) return
  const wanted = typeof route.params.siteId === 'string' ? route.params.siteId : ''
  if (wanted !== siteId.value) clearSiteSelection()
  const { signal, generation } = siteListRequest.begin()
  const isCurrent = () => siteListRequest.isCurrent(generation) && route.name === 'sites'
    && (route.params.siteId || '') === wanted && !offlineNow.value
  sitesLoading.value = true
  siteError.value = ''
  try {
    const items = await api<Site[]>('/v1/sites', { signal, networkOnly: true })
    if (!isCurrent()) return
    const previousReleaseId = selectedSite.value?.currentReleaseId
    sites.value = items
    // Avoid loading a large preview on /sites until a site is explicitly selected.
    siteId.value = wanted && sites.value.some(item => item.id === wanted) ? wanted : ''
    if (wanted && !siteId.value) {
      await queueNavigation(() => {
        if (!isCurrent()) return Promise.resolve()
        const query = siteRootQuery()
        delete query.panel
        return router.replace({ name: 'sites', params: { siteId: '' }, query })
      })
    } else if (sitePagePath.value && previousReleaseId !== selectedSite.value?.currentReleaseId) {
      // A search hit belongs to one release. A newly published or restored release may lack that page.
      const oldPath = sitePagePath.value
      sitePagePath.value = ''
      await queueNavigation(() => {
        if (!isCurrent() || route.query.pagePath !== oldPath) return Promise.resolve()
        return router.replace({ query: siteRootQuery() })
      })
    } else syncSitePagePath()
  } catch (cause) {
    if (isCurrent()) {
      siteError.value = errorText(cause)
      sites.value = []
      siteId.value = ''
    }
  } finally {
    if (siteListRequest.isCurrent(generation)) sitesLoading.value = false
  }
}

watch([() => route.name, () => route.params.siteId], (_, [previous]) => {
  if (previous === 'sites') clearSiteSelection()
})

watch(offlineNow, offline => {
  if (shell && routeReady.value && workspaceId.value && !unavailableReason.value) refreshTree()
  if (offline) {
    clearSiteSelection()
    sites.value = []
  } else if (routeReady.value && area.value === 'sites') void loadSites()
})

function openSiteProject(id: string) {
  void queueNavigation(() => router.push({ name: 'tasks', params: { projectId: id } }))
}

async function selectSite(id: string) {
  const hadPagePath = typeof route.query.pagePath === 'string'
  const query = siteRootQuery()
  query.panel = 'preview'
  if (route.name === 'sites' && route.params.siteId === id) {
    const preview = siteWorkspace.value
    siteId.value = id
    await queueNavigation(() => router.replace({ query }))
    if (!hadPagePath && preview === siteWorkspace.value) preview?.showCurrent()
    return
  }
  await queueNavigation(() => router.push({
    name: 'sites', params: { siteId: id }, query,
  }))
}

async function activateArea(next: Area) {
  workspaceMenuOpen.value = false
  contextMenu.value = null
  previewFullscreen.value = false
  if (next === area.value) return
  if (next === 'tasks') {
    await queueNavigation(() => router.push({ name: 'tasks' }))
    return
  }
  if (next === 'sites') {
    clearSiteSelection()
    await queueNavigation(() => router.push({ name: 'sites', params: { siteId: '' } }))
    return
  }
  if (next === 'settings') { await queueNavigation(() => router.push({ name: 'settings' })); return }
  const file = selected.value && selected.value.kind !== 0 ? selected.value : null
  await queueNavigation(() => router.push(file
    ? { name: 'file', params: { workspaceId: workspaceId.value, fileId: file.id }, query: { ...lastKnowledgeQuery.value, path: file.path } }
    : { name: 'knowledge', params: { workspaceId: workspaceId.value } }))
}

function clearFeedback() { error.value = ''; message.value = ''; failedOpen.value = null }

let workspaceCatalogRequest = 0
async function loadWorkspaces(networkOnly = false) {
  const request = ++workspaceCatalogRequest
  const result = await api<{ workspaces: Workspace[]; defaultWorkspaceId: string }>('/v1/workspaces',
    networkOnly ? { networkOnly: true } : undefined)
  if (request !== workspaceCatalogRequest) return
  workspaces.value = result.workspaces
  defaultWorkspaceId.value = result.defaultWorkspaceId
  const wanted = typeof route.params.workspaceId === 'string' ? route.params.workspaceId : ''
  const next = !routeReady.value && workspaces.value.some(item => item.id === wanted)
    ? wanted
    : workspaces.value.some(item => item.id === workspaceId.value)
      ? workspaceId.value
      : defaultWorkspaceId.value || workspaces.value[0]?.id || ''
  if (next !== workspaceId.value && !dirty.value) {
    routeApplications.invalidate()
    resetWorkspace(next)
    if (routeReady.value) await syncWorkspaceRoute(next, true)
  }
}

async function archiveWorkspace(id: string) {
  if (id === workspaceId.value && dirty.value && !await confirmAction(
    '当前文档尚未保存，归档后将丢失这些修改。确定继续吗？', '放弃未保存的修改')) return false
  await api('/v1/workspaces/' + id + '/archive', { method: 'POST' })
  if (workspaceId.value === id) {
    routeApplications.invalidate()
    resetWorkspace(defaultWorkspaceId.value)
    await syncWorkspaceRoute(workspaceId.value, true)
  }
  await loadWorkspaces()
  return true
}

async function onWorkspaceCreated(id: string) {
  await loadWorkspaces()
  await switchWorkspace(id)
}

async function switchWorkspace(id: string, options: { navigate?: boolean; isStale?: () => boolean } = {}): Promise<boolean> {
  if (id === workspaceId.value) return true
  if (dirty.value && !await confirmAction('当前修改尚未保存。切换工作空间会丢失这些修改，确定继续吗？', '切换工作空间')) return false
  // 确认框期间的等待可能已被更新的导航 B 取代：不得再清空 B 的编辑器或改写 B 的工作空间。
  if (options.isStale?.()) return false
  resetWorkspace(id)
  if (options.navigate !== false) await syncWorkspaceRoute(id)
  return true
}

function resetWorkspace(id: string) {
  const changed = workspaceId.value !== id
  workspaceGeneration++
  resolvedInHistory = undefined
  writing.value = false
  opening.value = 0
  contextMenu.value = null
  createOpen.value = metadataOpen.value = moveOpen.value = false
  renameTarget.value = null
  replacingImage.value = false
  mobileLast.value = null
  closeMobileSheet()
  actionParent.value = null
  workspaceId.value = id
  conflictItems.value = []
  desktopConflictOpen.value = false
  desktopConflictItem.value = null
  desktopConflictData.value = null
  if (changed && shell && routeReady.value) void refreshDesktopSync()
  lastKnowledgeQuery.value = {}
  pendingSelection.value = null
  contentViewer.value = null
  activeThreadId.value = null
  closeSaveConflictDialog()
  saveConflictError.value = ''
  selected.value = null
  source.value = ''
  savedSource.value = ''
  fileTag.value = ''
  revisionBadgeVersion++
  currentRevisionNumber.value = null
  historyOpen.value = false
  historyInitialRevId.value = null
  historyInitialCompareId.value = null
  clearHistoricalInspection()
  fileIndex.value = null; indexError.value = ''; indexRequestVersion++
  lastTextPath.value = ''
  refreshTree({ preserve: false })
  clearFeedback()
}

// 单库撤权或离线租约失效与整台设备失效不同。保留恢复草稿，撤下已打开的内容及其派生状态。
watch([workspaceId, unavailableReason], ([id, reason], [before, previous]) => {
  if (!shell || !routeReady.value || !id || id !== before || !reason || previous) return
  routeApplications.invalidate()
  const draft = editorSnapshot.value
  if (draft?.instanceId && draft.buffer) {
    retainedDraft = draft.nodeId
    void persistEditor(draft)
  }
  searchOpen.value = false
  taskDocument.value = null
  previewFullscreen.value = showDiscussion.value = false
  clearFloatingPopovers()
  resetWorkspace(id)
  if (area.value === 'knowledge') void syncWorkspaceRoute(id, true)
})

async function syncWorkspaceRoute(id: string, replace = false) {
  if (area.value !== 'knowledge') return
  if (route.name === 'knowledge' && route.params.workspaceId === id) return
  await queueNavigation(() => {
    const target = { name: 'knowledge', params: { workspaceId: id } }
    return replace ? router.replace(target) : router.push(target)
  })
}

async function selectWorkspace(id: string) {
  if (await switchWorkspace(id)) workspaceMenuOpen.value = false
}

async function syncFileRoute(node: FileNode, isStale?: () => boolean) {
  if (area.value !== 'knowledge' || routeMatchesNode(node)) return
  const isFile = node.kind !== 0
  await queueNavigation(() => guardedRouteWrite(isStale, () => {
    const query = currentQuery()
    delete query.rev
    delete query.compare
    if (isFile) { query.path = node.path; query.panel = 'preview' }
    else { delete query.path; delete query.panel }
    return router.push(isFile
      ? { name: 'file', params: { workspaceId: workspaceId.value, fileId: node.id }, query }
      : { name: 'knowledge', params: { workspaceId: workspaceId.value }, query })
  }))
}

async function restoreFileRoute(isStale?: () => boolean) {
  const node = selected.value
  await queueNavigation(() => guardedRouteWrite(isStale, () => {
    const query = routeMatchesNode(node) ? currentQuery() : { ...lastKnowledgeQuery.value }
    if (node && node.kind !== 0) query.path = node.path
    else {
      delete query.path
      delete query.panel
      delete query.rev
      delete query.compare
    }
    return router.replace(node && node.kind !== 0
      ? { name: 'file', params: { workspaceId: workspaceId.value, fileId: node.id }, query }
      : { name: 'knowledge', params: { workspaceId: workspaceId.value }, query })
  }))
}

const MAX_NODE_DEPTH = 64

async function resolveNodePath(
  workspaceIdValue: string,
  nodeId: string,
  options: { authoritative?: boolean; networkOnly?: boolean } = {},
): Promise<string> {
  let root = rootId.value
  if (!root) {
    const tree = await api<{ parentId: string }>(`/v1/workspaces/${workspaceIdValue}/files/tree`, { networkOnly: options.networkOnly })
    root = tree.parentId
  }
  // URL 指向根文件夹时没有父链，返回空路径交给文件夹分支处理，
  // 不再误报「无法读取文件位置」后静默跳回知识库。
  if (nodeId === root) return ''
  // 深链失败回退时绕过缓存：另一端改名/移动后，缓存里的旧路径会让打开持续失败（SOL-R1-22）。
  if (!options.authoritative) {
    const cached = fileLevels.lookup(nodeId)?.path
    if (cached !== undefined) return cached
  }
  const names: string[] = []
  let current: string | null = nodeId
  for (let depth = 0; depth < MAX_NODE_DEPTH && current && current !== root; depth++) {
    const detail: NodeDetail = await api<NodeDetail>(
      `/v1/workspaces/${workspaceIdValue}/files/nodes/${current}`, { networkOnly: options.networkOnly })
    names.unshift(detail.name)
    current = detail.parentId ?? null
  }
  // 父链中断或层级过深时明确报错，不返回半截路径去写文件。
  if (current !== root) throw new Error('目录层级过深或父链不完整，无法读取文件位置')
  return names.join('/')
}

interface RouteSnapshot {
  area: string
  workspaceId: string
  fileId: string
}

function snapshotRoute(): RouteSnapshot {
  return {
    area: area.value,
    workspaceId: typeof route.params.workspaceId === 'string' ? route.params.workspaceId : '',
    fileId: typeof route.params.fileId === 'string' ? route.params.fileId : '',
  }
}

// 每次导航都取一份不可变快照并领取一个代次：后续 await 之后必须先确认代次仍是当前，
// 否则立即放弃，交给队列重跑最新路由（快速 A -> B 不丢 B、A 不覆盖 B）。
async function applyRoute() {
  if (!routeReady.value) return
  const snapshot = snapshotRoute()
  opening.value = 0
  await routeApplications.apply(generation => applyRouteSnapshot(snapshot, generation))
}

// 文件路由只写一次：paths 可能来自路径复用重试后的权威结果，且被队列延后执行时
// 仍需确认代次仍是当前（SOL-R3-05）。
function writeOpenFileRoute(fileId: string, path: string, isStale?: () => boolean): Promise<unknown> {
  return queueNavigation(() => guardedRouteWrite(isStale, () => {
    const query = currentQuery()
    const validPanels = ['preview', 'source', 'split', 'history', 'tree']
    const nextPanel = typeof query.panel === 'string' && validPanels.includes(query.panel)
      ? query.panel
      : 'preview'
    if (query.path === path && query.panel === nextPanel) return Promise.resolve()
    query.path = path
    query.panel = nextPanel
    return router.replace({
      name: 'file',
      params: { workspaceId: workspaceId.value, fileId },
      query
    })
  }))
}

async function applyRouteSnapshot(snapshot: RouteSnapshot, generation: number): Promise<void> {
  const isCurrent = () => routeApplications.isCurrent(generation)
  const isStale = () => !isCurrent()
  if (!isCurrent()) return
  try {
    if (snapshot.area === 'sites') { await loadSites(); return }
    if (snapshot.area !== 'knowledge') return
    const targetWorkspace = snapshot.workspaceId
    if (targetWorkspace && !workspaces.value.some(item => item.id === targetWorkspace)) {
      await restoreFileRoute(isStale)
      return
    }
    if (targetWorkspace && targetWorkspace !== workspaceId.value) {
      if (!await switchWorkspace(targetWorkspace, { navigate: false, isStale })) {
        if (isCurrent()) await restoreFileRoute(isStale)
        return
      }
      // 切换工作空间内部等待了确认框：期间 B 到达时 A 必须整体放弃。
      if (!isCurrent()) return
    } else if (!targetWorkspace && workspaceId.value) {
      await queueNavigation(() => {
        if (!isCurrent()) return Promise.resolve()
        const current = router.currentRoute.value
        return router.replace({
          name: current.name === 'file' ? 'file' : 'knowledge',
          params: { ...current.params, workspaceId: workspaceId.value },
          query: current.query
        })
      })
      return
    }
    if (!isCurrent()) return
    const fileId = snapshot.fileId
    if (unavailableReason.value) {
      if (fileId) await syncWorkspaceRoute(workspaceId.value, true)
      return
    }
    if (!fileId) {
      if (selected.value && selected.value.kind !== 0) {
        if (dirty.value) await restoreFileRoute(isStale)
        else {
          // 文件夹确认弹窗等 await 之后 A 可能已过期：不得清空 B 的编辑器。
          if (!isCurrent()) return
          selected.value = null
          source.value = ''
          savedSource.value = ''
          fileTag.value = ''
          revisionBadgeVersion++
          currentRevisionNumber.value = null
          historyOpen.value = false
          clearHistoricalInspection()
          fileIndex.value = null; indexError.value = ''; indexRequestVersion++
          lastTextPath.value = ''
        }
      }
      return
    }
    if (selected.value?.id === fileId) {
      syncHistoryStateFromRoute()
      // 节点已打开也要校准 URL：路径复用重试把权威路径写进 selected 后，面板等导航
      // 仍可能带着旧的提示路径重放，这里用节点当前的规范路径收敛（SOL-R3-05）。
      if (selected.value.kind !== 0) {
        await writeOpenFileRoute(fileId, selected.value.path, isStale)
      }
      return
    }
    const detail: NodeDetail = await api<NodeDetail>(
      `/v1/workspaces/${workspaceId.value}/files/nodes/${fileId}`)
    if (!isCurrent()) return
    // 深链按节点 ID 打开：路径只能来自服务端一次 CTE 返回的权威地址（detail.path），
    // 绝不采信可能已被复用的 route.query.path / 旧树缓存（SOL-R2-04）。
    let path = canonicalDeepLinkPath(detail)
      ?? await resolveNodePath(workspaceId.value, fileId, { authoritative: true })
    if (!isCurrent()) return
    let outcome = await openNodeWithOptions({ ...detail, path, isLeaf: true },
      { preservePanel: true, isStale })
    if (!isCurrent()) return
    // 打开过程可能因路径复用重试解析出新的权威路径：后续 URL 写入必须使用这条路径。
    path = resolvedRoutePath(outcome, path)
    if (!outcome.opened && !outcome.cancelled && detail.kind !== 0) {
      // 打开失败可能源于并发移动：只允许按节点 ID 再做一次权威解析，仍然不允许使用提示路径。
      const computed = await resolveNodePath(workspaceId.value, fileId, { authoritative: true })
      if (!isCurrent()) return
      if (computed !== path) {
        path = computed
        outcome = await openNodeWithOptions({ ...detail, path, isLeaf: true },
          { preservePanel: true, isStale })
        if (!isCurrent()) return
        path = resolvedRoutePath(outcome, path)
      }
    }
    if (!outcome.opened) { if (isCurrent()) await restoreFileRoute(isStale); return }
    if (detail.kind !== 0) {
      syncHistoryStateFromRoute()
      await writeOpenFileRoute(fileId, path, isStale)
    }
  } catch (cause) {
    if (!isCurrent()) return
    error.value = errorText(cause)
    if (snapshot.fileId) await restoreFileRoute(isStale)
  }
}

function refreshTree(options: { preserve?: boolean; revealId?: string } = {}) {
  treeFailure.value = ''
  fileLevels.reset(workspaceId.value)
  browser.refresh(options.preserve === false)
  if (options.preserve === false) {
    expandedNodeIds.clear()
    treeScroll = 0
  }
  if (options.revealId) expandedNodeIds.add(options.revealId)
  restoredExpandedKeys.value = [...expandedNodeIds]
  treeKey.value++
}

const loadNode: LoadFunction = async (node, resolve, reject) => {
  if (!workspaceId.value) { resolve([]); return }
  try {
    const parent = node.level === 0 ? null : node.data as FileNode
    const rows = await fileLevels.read(parent)
    resolve((rows ?? []) as TreeData)
    if (rows) void nextTick(revealSelectedNode)
  } catch (cause) {
    const reason = offlineNow.value ? '本机未缓存此目录，请联网后重试。' : errorText(cause)
    if (!node.level) treeFailure.value = reason
    else if (!browser.summary) error.value = reason
    if (node.level && reject) reject()
    else resolve([])
  }
}

let treeScroll = 0
watch(() => browser.summary, summary => {
  contextMenu.value = null
  workspaceMenuOpen.value = false
  resourceMenu.value?.removeAttribute('open')
  if (summary) treeScroll = fileSection.value?.scrollTop ?? 0
  else void nextTick(() => { if (fileSection.value) fileSection.value.scrollTop = treeScroll })
})
let shownInTree = ''
function locateTreeSelection() {
  shownInTree = ''
  revealSelectedNode()
}
function treeLevelClass(_data: unknown, node: TreeNode) {
  return node.level > 6 ? 'deep-file-level' : ''
}
function revealSelectedNode() {
  const node = navigationSelection.value
  const tree = treeRef.value
  if (!node || browser.summary || !tree?.getNode || railCollapsed.value || area.value !== 'knowledge') return
  const identity = `${treeKey.value}:${node.id}:${node.path}`
  if (identity === shownInTree) return
  const target = tree.getNode(node.id)
  if (target) {
    shownInTree = identity
    tree.setCurrentKey(node.id, true)
    for (let ancestor = target.parent; ancestor?.level; ancestor = ancestor.parent) {
      expandedNodeIds.add((ancestor.data as FileNode).id)
    }
    void nextTick(() => tree.$el?.querySelector('.is-current > .el-tree-node__content')?.scrollIntoView({ block: 'nearest' }))
    return
  }
  // 深链或在 B 打开了另一分支，只展开规范路径上的父层。每层完成时继续。
  let siblings = fileLevels.roots.value
  for (const part of node.path.split('/').slice(0, -1)) {
    const row = siblings.find(item => item.name === part)
    if (!row) return
    const branch = tree.getNode(row.id)
    if (!branch || branch.loading || branch.isLeaf) return
    expandedNodeIds.add(row.id)
    if (!branch.loaded || !branch.expanded) branch.expand()
    if (!branch.loaded) return
    siblings = branch.childNodes.map(item => item.data as FileNode)
  }
}
watch(showMobileTree, visible => {
  if (isCompact.value && visible && !browser.summary) void nextTick(locateTreeSelection)
})
watch([() => navigationSelection.value?.id, () => navigationSelection.value?.path, () => browser.mode, railCollapsed, area],
  revealSelectedNode, { flush: 'post' })

function hasNodeActions(node: FileNode): boolean {
  return (canWrite.value && canHaveChildNodes(node.kind))
    || canShare.value
    || canCreateFromDocument(node)
    || (node.kind !== 0 && !node.previewOnly)
    || canManageFiles.value
}
function showNodeActions(event: MouseEvent | KeyboardEvent, node: FileNode) {
  if (!hasNodeActions(node)) return
  if (isCompact.value) { openSheetNode(node); return }
  if (event.type === 'contextmenu') { openTreeMenu(event, node); return }
  const bounds = (event.currentTarget as HTMLElement).getBoundingClientRect()
  openTreeMenuAt(node, bounds.right, bounds.bottom)
}

interface OpenNodeOutcome {
  opened: boolean
  cancelled?: boolean
  /** Canonical path actually loaded after a path-reuse retry; callers write this back to the URL. */
  path?: string
}

function beginNavigation() {
  routeApplications.invalidate()
  opening.value = 0
  const navigation = routeApplications.current()
  return () => disposed || !routeApplications.isCurrent(navigation)
}

async function reconcileSelection(stale: () => boolean) {
  if (stale() || area.value !== 'knowledge' || routeMatchesNode(selected.value)) return
  await restoreFileRoute(stale)
}

async function openNode(node: FileNode): Promise<OpenNodeOutcome> {
  const stale = beginNavigation()
  // ElTree 在发出 click 时预先高亮点击行。确认离开并加载成功前，原节点仍是当前项。
  if (!browser.summary) treeRef.value?.setCurrentKey?.(navigationSelection.value?.id ?? null, false)
  if (node.kind !== 0 && selected.value?.id === node.id && route.query.panel === 'tree') {
    currentPanel.value = 'preview'
  }
  const result = await openNodeWithOptions(node, { isStale: stale })
  if (!result.opened && !stale()) treeRef.value?.setCurrentKey?.(navigationSelection.value?.id ?? null, false)
  await reconcileSelection(stale)
  return result
}

async function openNodeWithOptions(node: FileNode,
  options: { preservePanel?: boolean; isStale?: () => boolean } = {}): Promise<OpenNodeOutcome> {
  const generation = workspaceGeneration
  const isStale = () => generation !== workspaceGeneration || options.isStale?.() === true
  if (unavailableReason.value) return { opened: false }
  if (selected.value?.id === node.id && selected.value.path === node.path) return { opened: true, path: node.path }
  if (dirty.value && !await confirmAction('当前修改尚未保存。打开其他文件会丢失这些修改，确定继续吗？', '打开文件')) return { opened: false, cancelled: true }
  if (isStale()) return { opened: false }
  if (node.kind === 0) {
    selected.value = node; source.value = ''; savedSource.value = ''; fileTag.value = ''
    revisionBadgeVersion++; currentRevisionNumber.value = null; historyOpen.value = false
    clearHistoricalInspection()
    fileIndex.value = null; indexError.value = ''; indexRequestVersion++
    currentPanel.value = 'tree'; clearFeedback(); await syncFileRoute(node, isStale); return { opened: true }
  }
  return await loadSelected(node, { ...options, isStale })
}

async function loadSelected(node: FileNode,
  options: { discardDraft?: boolean; preservePanel?: boolean; isStale?: () => boolean } = {}): Promise<OpenNodeOutcome> {
  if (unavailableReason.value) return { opened: false }
  const generation = workspaceGeneration
  const navigation = routeApplications.current()
  const previousId = selected.value?.id
  const previousDraft = source.value
  const readId = ++nextRead
  opening.value = readId
  const isStale = () => disposed || opening.value !== readId || !routeApplications.isCurrent(navigation)
    || generation !== workspaceGeneration || !!unavailableReason.value || options.isStale?.() === true
  clearFeedback()
  try {
    let read = await readSelectedNodeSource(node, workspaceId.value, raw, fileUrl, node.id)
    if (isStale()) return { opened: false }
    if (read.nodeIdMismatch) {
      // 路径已指向另一个节点：按节点 ID 重新解析一次权威地址，并强制走网络读取，
      // 绝不把别的文件（含桌面缓存里的 pending revision）的正文/ETag 绑定到深链节点 ID（SOL-R3-04）。
      const canonical = await api<NodeDetail>(
        `/v1/workspaces/${workspaceId.value}/files/nodes/${node.id}`, { networkOnly: true })
      if (isStale()) return { opened: false }
      const canonicalPath = canonical.path ?? await resolveNodePath(workspaceId.value, node.id, { authoritative: true })
      if (isStale()) return { opened: false }
      // 即使权威路径与提示路径相同也必须绕过缓存重读：桌面缓存可能在该路径上保存了
      // 另一个节点的本地修改，继续读缓存会把错误正文绑定到深链节点上。
      if (!canonicalPath) {
        throw new Error('文件位置已变化，无法确认读取的是同一节点，请在文件树中重新打开。')
      }
      node = { ...node, ...canonical, path: canonicalPath, isLeaf: true }
      read = await readSelectedNodeSource(node, workspaceId.value, raw, fileUrl, node.id,
        { networkOnly: true })
      if (isStale()) return { opened: false }
      if (read.nodeIdMismatch) {
        throw new Error('文件位置已变化，无法确认读取的是同一节点，请在文件树中重新打开。')
      }
    }
    const recovered = props.desktopInstance && desktopIpcAvailable() && isTextNodeKind(node.kind) &&
      !options.discardDraft ? await recoverDesktopEdit(workspaceId.value, node.id) : null
    if (isStale()) return { opened: false }
    // 等待读取期间原编辑器仍可输入。离开确认只适用于当时的草稿，不能丢弃后续修改。
    if (previousId !== selected.value?.id || source.value !== previousDraft) {
      message.value = '已保留刚才的编辑，请再次选择要打开的文件。'
      return { opened: false, cancelled: true }
    }
    clearFloatingPopovers()
    contentViewer.value = null
    historyOpen.value = false
    clearHistoricalInspection()
    const { etag, source: textSource, previewOnly } = read
    selected.value = { ...node, previewOnly }
    pendingSelection.value = null
    activeThreadId.value = null
    fileIndex.value = null; indexError.value = ''; indexRequestVersion++
    fileTag.value = etag
    source.value = textSource
    savedSource.value = source.value
    if (recovered && recovered.content !== textSource) {
      source.value = recovered.content
      fileTag.value = recovered.etag
      message.value = '已恢复尚未保存的编辑。'
    } else if (recovered) {
      void persistEditor({ instanceId: props.desktopInstance!, workspaceId: workspaceId.value,
        nodeId: node.id, buffer: null })
    }
    if (isTextNodeKind(node.kind)) {
      lastTextPath.value = node.path
    }
    const validPanels = ['preview', 'source', 'split', 'history', 'tree']
    const keepRoutePanel = !previewOnly && options.preservePanel
      && typeof route.query.panel === 'string'
      && validPanels.includes(route.query.panel)
    if (!keepRoutePanel) currentPanel.value = 'preview'
    else if (route.query.panel === 'history' && node.kind !== 0) historyOpen.value = true
    void refreshCurrentRevisionBadge(node)
    if (isTextNodeKind(node.kind)) {
      void refreshIndex()
    }
    // 最后一次 await 之后仍要确认代次：被 B 取代的 A 不得再写 URL。
    if (isStale()) return { opened: false }
    await syncFileRoute(node, isStale)
    return { opened: true, path: node.path }
  } catch (cause) {
    if (!isStale()) {
      error.value = errorText(cause)
      if (isCompact.value && showMobileTree.value) failedOpen.value = node
    }
    return { opened: false }
  } finally { if (opening.value === readId) opening.value = 0 }
}
// 写入属于发起时的知识库。返回同名路径、再次切回同一知识库也不能复用原操作。
function captureFileOperation() {
  const generation = workspaceGeneration
  const navigation = routeApplications.current()
  const id = selected.value?.id
  const draft = source.value
  const current = () => !disposed && generation === workspaceGeneration
  const sameEditor = () => current() && routeApplications.isCurrent(navigation)
    && id === selected.value?.id && source.value === draft
  return { current, sameEditor }
}

type FileOperation = ReturnType<typeof captureFileOperation>

async function withFileWrite(action: (operation: FileOperation) => Promise<void>) {
  if (writing.value || !canWrite.value) return
  const operation = captureFileOperation()
  writing.value = true
  clearFeedback()
  try { await action(operation) }
  catch (cause) { if (operation.current()) error.value = errorText(cause) }
  finally { if (operation.current()) writing.value = false }
}

async function openCreatedFile(response: Response, path: string, parentId: string, operation: FileOperation, success: string) {
  if (!operation.current()) return
  refreshTree({ revealId: parentId })
  const queued = savedMessage(response, '')
  const saved = queued || '文件已保存。'
  try {
    if (operation.sameEditor()) {
      const { id } = await response.json() as { id: string }
      if (!operation.current()) return
      const detail = await api<Omit<FileNode, 'path' | 'isLeaf'>>(
        `/v1/workspaces/${workspaceId.value}/files/nodes/${id}`)
      if (operation.sameEditor()) {
        const result = await loadSelected({ ...detail, path, isLeaf: true })
        if (operation.current() && result.opened) message.value = queued || success
        return
      }
    }
    if (operation.current()) message.value = saved + '已保留当前编辑。'
  } catch {
    if (operation.current()) error.value = saved + '未能自动打开，请在文件列表中重新打开。'
  }
}

async function refreshIndex() {
  const node = selected.value
  if (!node || !isTextNodeKind(node.kind)) return
  const version = ++indexRequestVersion
  const currentWorkspace = workspaceId.value
  indexError.value = ''
  try {
    const result = await api<FileIndex>(`/v1/workspaces/${currentWorkspace}/index/${node.path.split('/').map(encodeURIComponent).join('/')}`)
    if (version === indexRequestVersion && currentWorkspace === workspaceId.value && selected.value?.id === node.id)
      fileIndex.value = result
  } catch {
    if (version === indexRequestVersion) indexError.value = '无法读取索引状态。'
  }
}

function savedMessage(response: Response, online: string) {
  if (!consumeLocalWrite(response)) return online
  void refreshDesktopSync()
  emit('editorBufferChanged')
  return '已保存到本机，联网后会自动同步。'
}

async function saveSource() {
  if (!selected.value || !fileIsText.value || !canWrite.value || busy.value || viewedRevision.value) return
  const node = selected.value
  const generation = workspaceGeneration
  const draft = source.value
  const isCurrent = () => generation === workspaceGeneration && selected.value?.id === node.id
  clearFeedback()
  writing.value = true
  try {
    const response = await raw(fileUrl(workspaceId.value, selected.value.path), {
      method: 'PUT', body: draft,
      headers: { 'Content-Type': selected.value.kind === 1 ? 'text/markdown' : 'text/html', 'If-Match': fileTag.value }
    })
    if (!isCurrent()) return
    if (response.status === 412) {
      error.value = '保存冲突：服务器上已有新版本。你的修改仍保留在编辑器中，可对比差异后决定保留或覆盖。'
      void openSaveConflictDialog(response.headers.get('X-Cairn-Conflict-Id'))
      return
    }
    if (!response.ok) throw new Error(`保存失败（${response.status}）`)
    fileTag.value = response.headers.get('ETag') ?? fileTag.value
    savedSource.value = draft
    refreshTree()
    fileIndex.value = null
    await refreshIndex()
    if (!isCurrent()) return
    void refreshCurrentRevisionBadge(node)
    message.value = savedMessage(response, '已保存。预览和索引将使用新版本。')
    // 新 revision 让批注重锚：面板按 revision 变化自动重载，高亮层随 iframe 重新 load 重建。
  } catch (cause) { if (isCurrent()) error.value = errorText(cause) }
  finally { if (generation === workspaceGeneration) writing.value = false }
}

async function reloadSource() {
  const node = selected.value
  const generation = workspaceGeneration
  if (!node) return
  if (dirty.value && !await confirmAction('重新载入会丢失编辑器中未保存的内容，确定继续吗？', '重新载入')) return
  if (generation !== workspaceGeneration || selected.value?.id !== node.id) return
  await loadSelected(node, { discardDraft: true })
}

function parentLocation() {
  if (browser.summary) return browser.location ?? { id: rootId.value, path: '' }
  if (selected.value && canHaveChildNodes(selected.value.kind)) return { id: selected.value.id, path: selected.value.path }
  return { id: selected.value?.parentId ?? rootId.value,
    path: selected.value?.path.split('/').slice(0, -1).join('/') ?? '' }
}

function actionParentLocation() {
  return actionParent.value
    ? { id: actionParent.value.id, path: actionParent.value.path }
    : parentLocation()
}

function chooseDestination(action: (target: FileLocation) => void) {
  if (!browser.summary || !browser.all) return false
  resourceMenu.value?.removeAttribute('open')
  pendingResource = action
  mobileSheet.value = 'destination'
  return true
}

function openCreate(type: 'markdown' | 'html', parent: FileLocation | null = null) {
  if (!parent && chooseDestination(target => openCreate(type, target))) return
  resourceMenu.value?.removeAttribute('open')
  contextMenu.value = null
  actionParent.value = parent
  createType.value = type; createName.value = ''; createOpen.value = true; clearFeedback()
}

async function createResource() {
  if (!createName.value.trim() || !canWrite.value) return
  await withFileWrite(async operation => {
    if (dirty.value && !await confirmAction('当前修改尚未保存。新建后将切换到新文档，确定继续吗？', '新建文档')) return
    if (!operation.sameEditor()) return
    const parent = actionParentLocation()
    const extension = createType.value === 'markdown' ? '.md' : '.html'
    const name = createName.value.trim().endsWith(extension) ? createName.value.trim() : createName.value.trim() + extension
    const path = parent.path ? `${parent.path}/${name}` : name
    const response = await raw(fileUrl(workspaceId.value, path), {
      method: 'PUT', headers: { 'Content-Type': createType.value === 'markdown' ? 'text/markdown' : 'text/html', 'If-None-Match': '*' },
      body: createType.value === 'markdown' ? `# ${name.slice(0, -3)}\n` : `<!doctype html><html lang="zh-CN"><body><h1>${name.replace(/[<>&]/g, '')}</h1></body></html>`
    })
    if (!operation.current()) return
    if (!response.ok) throw new Error(`创建文件失败（${response.status}）`)
    createOpen.value = false
    actionParent.value = null
    await openCreatedFile(response, path, parent.id, operation, '已创建并打开。')
  })
}


function assetContentType(name: string): string {
  const ext = name.toLowerCase().split('.').pop()
  switch (ext) {
    case 'md': return 'text/markdown'
    case 'html': return 'text/html'
    case 'png': return 'image/png'
    case 'jpg': case 'jpeg': return 'image/jpeg'
    case 'gif': return 'image/gif'
    case 'webp': return 'image/webp'
    case 'pdf': return 'application/pdf'
    case 'pptx': return 'application/vnd.openxmlformats-officedocument.presentationml.presentation'
    case 'mp4': return 'video/mp4'
    case 'mp3': return 'audio/mpeg'
    case 'm4a': return 'audio/mp4'
    default: return 'application/octet-stream'
  }
}

async function uploadAsset(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  if (!file || !canManageFiles.value) { input.value = ''; actionParent.value = null; return }
  const viewable = /\.(md|html|png|jpe?g|gif|webp|pdf|mp4|mp3|m4a)$/i.test(file.name)
  const isText = /\.(md|html)$/i.test(file.name)
  const limit = viewable ? (isText ? 2 * 1024 * 1024 : 10 * 1024 * 1024) : 100 * 1024 * 1024
  if (file.size > limit) {
    error.value = '单个附件不超过 100 MiB；可查看文件不超过 10 MiB（文本 2 MiB）。'
    input.value = ''; actionParent.value = null; return
  }
  const parent = actionParentLocation()
  input.value = ''
  actionParent.value = null
  const path = parent.path ? `${parent.path}/${file.name}` : file.name
  await withFileWrite(async operation => {
    const response = await raw(fileUrl(workspaceId.value, path), {
      method: 'PUT',
      headers: { 'Content-Type': assetContentType(file.name), 'If-None-Match': '*' },
      body: file
    })
    if (!operation.current()) return
    if (response.status === 413) throw new Error('文件超过大小上限。')
    if (response.status === 422) throw new Error('不支持的文件格式或文件名，请核对扩展名与文件内容。')
    if (response.status === 409 || response.status === 428) throw new Error('同一目录已有同名文件，请先改名。')
    if (!response.ok) throw new Error(`文件上传失败（${response.status}）`)
    refreshTree()
    message.value = viewable ? '文件已上传。' : '附件已上传（仅可下载，不提供在线查看）。'
  })
}

function beginAssetUpload(parent: FileLocation | null = null) {
  if (!parent && chooseDestination(target => beginAssetUpload(target))) return
  resourceMenu.value?.removeAttribute('open')
  contextMenu.value = null
  actionParent.value = parent
  assetInput.value?.click()
}

async function uploadImage(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  if (!file || !canWrite.value) { input.value = ''; actionParent.value = null; return }
  const replacing = replacingImage.value && selected.value?.kind === 3
  const parent = actionParentLocation()
  const path = replacing ? selected.value!.path : parent.path ? `${parent.path}/${file.name}` : file.name
  input.value = ''
  actionParent.value = null
  replacingImage.value = false
  await withFileWrite(async operation => {
    if (dirty.value && !await confirmAction('当前修改尚未保存。上传后将切换到新图片，确定继续吗？', '上传图片')) return
    if (!operation.sameEditor()) return
    const response = await raw(fileUrl(workspaceId.value, path), {
      method: 'PUT', headers: { 'Content-Type': file.type, [replacing ? 'If-Match' : 'If-None-Match']: replacing ? fileTag.value : '*' },
      body: file
    })
    if (!operation.current()) return
    if (response.status === 412) throw new Error('图片已有新版本，请重新载入后再替换。')
    if (!response.ok) throw new Error(`图片上传失败（${response.status}）`)
    if (replacing) {
      refreshTree()
      if (!operation.sameEditor()) return
      fileTag.value = response.headers.get('ETag') ?? fileTag.value
      void refreshCurrentRevisionBadge(selected.value)
      message.value = savedMessage(response, '图片已上传。')
    } else await openCreatedFile(response, path, parent.id, operation, '图片已上传并打开。')
  })
}

async function uploadText(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  if (!file || !canWrite.value) { input.value = ''; actionParent.value = null; return }
  const parent = actionParentLocation()
  input.value = ''
  actionParent.value = null
  await withFileWrite(async operation => {
    const extension = file.name.toLowerCase().endsWith('.md') ? '.md'
      : file.name.toLowerCase().endsWith('.html') ? '.html' : null
    if (!extension) throw new Error('请选择 Markdown 或 HTML 文件。')
    if (file.size > 2 * 1024 * 1024) throw new Error('文本文件不能超过 2 MB。')
    if (dirty.value && !await confirmAction('当前修改尚未保存。上传后将切换到新文档，确定继续吗？', '上传文档')) return
    if (!operation.sameEditor()) return
    const path = parent.path ? `${parent.path}/${file.name}` : file.name
    const response = await raw(fileUrl(workspaceId.value, path), {
      method: 'PUT', headers: { 'Content-Type': extension === '.md' ? 'text/markdown' : 'text/html', 'If-None-Match': '*' },
      body: file
    })
    if (response.status === 409 || response.status === 428) throw new Error('同一目录已有同名文件。请先改名，或打开已有文件编辑。')
    if (!response.ok) throw new Error(`文本文件上传失败（${response.status}）。请确认文件为 UTF-8 编码。`)
    await openCreatedFile(response, path, parent.id, operation, '文档已上传并打开。')
  })
}

function beginTextUpload(parent: FileLocation | null = null) {
  if (!parent && chooseDestination(target => beginTextUpload(target))) return
  resourceMenu.value?.removeAttribute('open')
  contextMenu.value = null
  actionParent.value = parent
  textInput.value?.click()
}

function beginImageUpload(replace: boolean, parent: FileLocation | null = null) {
  if (!replace && !parent && chooseDestination(target => beginImageUpload(false, target))) return
  resourceMenu.value?.removeAttribute('open')
  contextMenu.value = null
  actionParent.value = parent
  replacingImage.value = replace
  imageInput.value?.click()
}

function relativeImagePath(documentPath: string, imagePath: string) {
  const from = documentPath.split('/').slice(0, -1)
  const to = imagePath.split('/')
  while (from.length && to.length && from[0].toLocaleLowerCase() === to[0].toLocaleLowerCase()) {
    from.shift(); to.shift()
  }
  return [...from.map(() => '..'), ...to].map(part => part === '..' ? part : encodeURIComponent(part)).join('/')
}

async function copyImagePath() {
  if (!selected.value || selected.value.kind !== 3) return
  try {
    const path = lastTextPath.value ? relativeImagePath(lastTextPath.value, selected.value.path) : selected.value.path
    await navigator.clipboard.writeText(path)
    message.value = lastTextPath.value ? `已复制相对于 ${lastTextPath.value} 的图片路径。` : '已复制空间内图片路径。'
  } catch { error.value = '无法写入剪贴板，请手动复制文件路径。' }
}

function collapseFileSidebar() {
  fileSidebarCollapsed.value = true
  workspaceMenuOpen.value = false
  contextMenu.value = null
  resourceMenu.value?.removeAttribute('open')
}

function toggleSidebar() {
  if (area.value !== 'knowledge') {
    moduleCollapsed.value = !moduleCollapsed.value
    return
  }
  if (fileSidebarCollapsed.value) {
    fileSidebarCollapsed.value = false
  } else {
    collapseFileSidebar()
  }
}

function previewScrollElement(): Element | null {
  try {
    const doc = previewFrame.value?.contentDocument
    return doc?.scrollingElement ?? doc?.documentElement ?? doc?.body ?? null
  } catch { return null }
}

let activeScroll: 'source' | 'preview' = 'preview'
let reflowing = false
watch([() => browser.mode, summaryColumn, railCollapsed, previewFullscreen, showDiscussion], (_, __, onCleanup) => {
  if (isCompact.value || area.value !== 'knowledge' || !selected.value) return
  const id = selected.value.id
  const panel = currentPanel.value
  if (panel === 'preview' && stopReadingPosition) return
  const side = panel === 'split' ? activeScroll : panel === 'source' ? 'source' : 'preview'
  const doc = previewScrollDocument
  const restore = side === 'source' ? sourceEditor.value?.captureScroll?.() : rememberPreviewPosition(doc)
  if (!restore) return
  const events = new AbortController()
  let frame = 0
  const release = () => {
    events.abort()
    cancelAnimationFrame(frame)
    reflowing = false
  }
  onCleanup(release)
  for (const target of [document, doc]) {
    for (const name of ['wheel', 'touchstart', 'pointerdown', 'keydown']) {
      target?.addEventListener(name, release, { once: true, capture: true, signal: events.signal })
    }
  }
  reflowing = true
  frame = requestAnimationFrame(() => {
    if (events.signal.aborted || selected.value?.id !== id || currentPanel.value !== panel || doc !== previewScrollDocument) {
      release()
      return
    }
    restore()
    frame = requestAnimationFrame(() => {
      release()
      if (panel === 'split' && currentPanel.value === panel && selected.value?.id === id) {
        scrollSync.syncNow(side, side === 'source' ? sourceEditor.value?.getScrollRatio() ?? 0 : elementScrollRatio(previewScrollElement()))
      }
    })
  })
})

function syncScroll(origin: 'source' | 'preview', ratio: number) {
  if (currentPanel.value !== 'split' || reflowing) return
  if (scrollSync.onScroll(origin, ratio)) activeScroll = origin
}

function onPreviewScroll() {
  const scroller = previewScrollElement()
  if (!scroller) return
  syncScroll('preview', elementScrollRatio(scroller))
}

watch(currentPanel, async (next, prev) => {
  if (next !== 'split') return
  await nextTick()
  if (prev === 'preview') {
    scrollSync.syncNow('preview', elementScrollRatio(previewScrollElement()))
  } else if (prev === 'source') {
    scrollSync.syncNow('source', sourceEditor.value?.getScrollRatio() ?? 0)
  }
})

function detachPreview() {
  stopReadingPosition?.()
  stopReadingPosition = undefined
  previewScrollWindow?.removeEventListener('scroll', onPreviewScroll)
  previewScrollDocument?.removeEventListener('scroll', onPreviewScroll)
  previewScrollDocument?.removeEventListener('keydown', dismissOpenMenus)
  previewScrollWindow = null
  previewScrollDocument = null
  annotationLayer?.detach()
  annotationLayer = null
  clearFloatingPopovers()
}

async function onPreviewLoad(event: Event) {
  const frame = event.target as HTMLIFrameElement
  const doc = frame.contentDocument
  const current = () => !disposed && frame === previewFrame.value && frame.isConnected && frame.contentDocument === doc
  if (!current()) return
  detachPreview()
  previewScrollWindow = frame.contentWindow
  previewScrollDocument = frame.contentDocument
  previewScrollDocument?.addEventListener('keydown', dismissOpenMenus)
  if (previewScrollDocument) previewScrollDocument.addEventListener('scroll', onPreviewScroll, { passive: true })
  else previewScrollWindow?.addEventListener('scroll', onPreviewScroll, { passive: true })
  await applyPreviewEnhancements(frame, {
    isMarkdown: selected.value?.kind === 1,
    onOpenContent: payload => { if (current()) contentViewer.value = payload }
  })
  if (!current()) return
  attachDiscussion(frame)
  stopReadingPosition = trackReadingPosition(frame, () => area.value === 'knowledge' && currentPanel.value === 'preview')
  if (currentPanel.value === 'split') {
    const ratio = sourceEditor.value?.getScrollRatio() ?? 0
    if (ratio > 0) scrollSync.syncNow('source', ratio)
  }
}

function clearHoverTimer(): void {
  if (hoverHideTimer !== undefined) {
    window.clearTimeout(hoverHideTimer)
    hoverHideTimer = undefined
  }
}

function cancelHoverHide(): void {
  clearHoverTimer()
}

function scheduleHoverHide(): void {
  clearHoverTimer()
  hoverHideTimer = window.setTimeout(() => {
    hoveredThread.value = null
  }, 180)
}

function clearFloatingPopovers(): void {
  clearHoverTimer()
  hoveredThread.value = null
  commentPopoverMode.value = 'hidden'
  floatingSelection.value = null
  floatingError.value = ''
}

function startInlineComment(): void {
  if (!floatingSelection.value || discussionOffline.value) return
  if (viewedRevision.value && !viewedRevision.value.isCurrent) return
  clearHoverTimer()
  hoveredThread.value = null
  floatingError.value = ''
  commentPopoverMode.value = 'compose'
}

function cancelInlineComment(): void {
  commentPopoverMode.value = 'hidden'
  floatingSelection.value = null
  floatingError.value = ''
}

function openThreadFromHover(threadId: string): void {
  clearHoverTimer()
  hoveredThread.value = null
  cancelInlineComment()
  activeThreadId.value = threadId
  showDiscussion.value = true
}

function annotateMobileSelection(): void {
  if (!floatingSelection.value || discussionOffline.value) return
  if (viewedRevision.value && !viewedRevision.value.isCurrent) return
  pendingSelection.value = {
    quote: floatingSelection.value.quote,
    anchor: floatingSelection.value.anchor,
  }
  cancelInlineComment()
  showDiscussion.value = true
}

async function submitInlineComment(body: string): Promise<void> {
  if (!floatingSelection.value || !selected.value || !discussionRevision.value || floatingBusy.value) return
  const context = discussionContext.value
  const current = () => !disposed && context === discussionContext.value
  floatingBusy.value = true
  floatingError.value = ''
  try {
    await createDiscussion(
      workspaceId.value,
      selected.value.id,
      discussionRevision.value,
      body,
      floatingSelection.value.anchor,
    )
    if (!current()) return
    cancelInlineComment()
    pendingSelection.value = null
    previewFrame.value?.contentDocument?.getSelection?.()?.removeAllRanges()
    await refreshDiscussionHighlights()
    if (current() && showDiscussion.value) {
      await discussionPanel.value?.load()
    }
  } catch (cause) {
    if (current()) floatingError.value = errorText(cause, '发表评论失败，请重试。')
  } finally {
    if (current()) floatingBusy.value = false
  }
}

/** 宿主侧批注层只在浏览器预览上挂载：桌面本地 srcdoc 本期不注入块标识（D7）。 */
function attachDiscussion(frame: HTMLIFrameElement) {
  if (isDesktopShell() || !frame.contentDocument || !discussionRevision.value) return
  if (viewedRevision.value && !viewedRevision.value.isCurrent) return
  annotationLayer = attachAnnotationLayer(frame, {
    onSelection: (selection: AnnotationSelection) => {
      if (discussionPanel.value?.isReanchoring) {
        pendingSelection.value = { quote: selection.quote, anchor: selection.anchor }
        return
      }
      if (discussionOffline.value) return
      if (commentPopoverMode.value === 'compose') return
      clearHoverTimer()
      hoveredThread.value = null
      floatingError.value = ''
      floatingSelection.value = {
        quote: selection.quote,
        anchor: selection.anchor,
        rect: selection.rect,
      }
      commentPopoverMode.value = 'prompt'
    },
    onSelectionClear: () => {
      if (commentPopoverMode.value === 'prompt') {
        cancelInlineComment()
      }
    },
    onQuickComment: () => {
      if (commentPopoverMode.value === 'prompt') startInlineComment()
    },
    onHighlightHover: event => {
      if (isCompact.value || commentPopoverMode.value === 'compose') return
      if (event) {
        cancelHoverHide()
        hoveredThread.value = event
      } else {
        scheduleHoverHide()
      }
    },
    onHighlightClick: id => {
      openThreadFromHover(id)
    }
  })
  applyDiscussionHighlights()
}

// 正文和批注可以任意先后完成。只把同一文档、同一修订的结果应用到当前预览。
function applyDiscussionHighlights() {
  if (!annotationLayer) return
  annotationLayer.setThreads(openThreads.value)
  if (pendingScrollThreadId.value && annotationLayer.scrollToThread(pendingScrollThreadId.value)) {
    pendingScrollThreadId.value = null
  }
}

async function refreshDiscussionHighlights(): Promise<void> {
  if (disposed || shell || !selected.value || !fileIsText.value || !discussionRevision.value
    || viewedRevision.value?.isCurrent === false) return
  const { generation, signal } = discussionReads.begin()
  try {
    const result = await listDiscussions(workspaceId.value, selected.value.id,
      discussionRevision.value, 'open', { signal })
    if (!discussionReads.isCurrent(generation)) return
    openThreads.value = result.items
  } catch {
    if (!discussionReads.isCurrent(generation)) return
    openThreads.value = []
  }
  applyDiscussionHighlights()
}

async function removeNode(node: FileNode) {
  contextMenu.value = null
  const containsDraft = dirty.value && (selected.value?.id === node.id || selected.value?.path.startsWith(`${node.path}/`))
  const warning = containsDraft ? '当前文档尚未保存，删除后将丢失修改。' : ''
  if (!canManageFiles.value) return
  await withFileWrite(async operation => {
    if (!await confirmAction(`${warning}确定删除「${node.name}」及其子项吗？`, '删除资源', true)
      || !operation.sameEditor() || !canManageFiles.value) return
    const response = await raw(`/v1/workspaces/${workspaceId.value}/files/nodes/${node.id}`, {
      method: 'DELETE', headers: { 'If-Match': `"v${node.treeVersion}"` }
    })
    if (!operation.current()) return
    if (!response.ok) throw new Error(`删除失败（${response.status}），可能需要刷新文件树。`)
    const affectsCurrent = selected.value?.id === node.id || selected.value?.path.startsWith(`${node.path}/`)
    const edited = affectsCurrent && dirty.value && !operation.sameEditor()
    if (affectsCurrent && !edited) {
      const navigation = routeApplications.current()
      selected.value = null; source.value = ''; savedSource.value = ''; fileTag.value = ''
      revisionBadgeVersion++; currentRevisionNumber.value = null
      historyOpen.value = false; clearHistoricalInspection()
      if (area.value === 'knowledge') await restoreFileRoute(() => !operation.current()
        || !!selected.value || !routeApplications.isCurrent(navigation))
      if (!operation.current()) return
    }
    if (mobileLast.value?.id === node.id || mobileLast.value?.path.startsWith(`${node.path}/`)) mobileLast.value = null
    browser.remove(node)
    refreshTree()
    if (edited) error.value = '文件已删除。删除期间输入的内容已保留，请复制到其他文档。'
    else message.value = '已移入待恢复状态。'
  })
}

function openRename(node: FileNode) {
  contextMenu.value = null
  renameTarget.value = node
  moveName.value = node.name
  moveOpen.value = true
  clearFeedback()
}

function openFileShare(node: FileNode) {
  contextMenu.value = null
  if (canShare.value) fileShareDialog.value?.show(node, workspaceId.value, workspace.value?.name)
}

function openLinkAudit() {
  if (!workspaceId.value) return
  linkAuditDialog.value?.show(workspaceId.value, workspace.value?.name ?? '', selected.value)
}

function openAuditedNode(target: { workspaceId: string; nodeId: string }) {
  void router.push(`/knowledge/${target.workspaceId}/file/${target.nodeId}`)
}

// ---------- 手机端外壳：底部栏目、返回与动作面板 ----------

function openSearchDialog() {
  searchOpen.value = true
}

async function mobileNavigate(target: Area) {
  if (target === area.value) {
    // 再次点击当前栏目回到该栏目的导航根页。
    if (target === 'knowledge' && !showMobileTree.value) await mobileBack()
    if (target === 'sites' && siteId.value) await mobileBack()
    if (target === 'tasks' && route.path !== '/tasks') await queueNavigation(() => router.push({ name: 'tasks' }))
    return
  }
  await activateArea(target)
}

async function mobileBack() {
  if (area.value === 'sites') {
    clearSiteSelection()
    await queueNavigation(() => router.push({ name: 'sites', params: { siteId: '' } }))
    return
  }
  if (area.value !== 'knowledge') return
  if (dirty.value && !await confirmAction(`当前修改尚未保存。${mobileBackLabel.value}会丢失这些修改，确定继续吗？`, mobileBackLabel.value)) return
  mobileLast.value = selected.value
  // 确认丢弃后必须先还原内存缓冲，否则 applyRoute 会因 dirty 仍为真而把用户弹回详情。
  if (dirty.value) source.value = savedSource.value
  previewFullscreen.value = false
  await queueNavigation(() => router.push({
    name: 'knowledge',
    params: { workspaceId: workspaceId.value }
  }))
}

function closeMobileSheet() {
  pendingResource = null
  mobileSheet.value = null
  sheetNode.value = null
  moveTargetNode.value = null
  sheetSiblings.value = []
}

const canMoveSheetUp = computed(() =>
  !!sheetNode.value && computeSiblingReorderBeforeId(sheetSiblings.value, sheetNode.value.id, 'up').ok
)
const canMoveSheetDown = computed(() =>
  !!sheetNode.value && computeSiblingReorderBeforeId(sheetSiblings.value, sheetNode.value.id, 'down').ok
)

function openSheetNode(node: FileNode) {
  sheetNode.value = node
  mobileSheet.value = 'node'
  const treeNode = treeRef.value?.getNode(node.id)
  const loadedSiblings = treeNode?.parent?.childNodes?.map(item => ({ id: (item.data as FileNode).id })) ?? []
  sheetSiblings.value = loadedSiblings
  if (!loadedSiblings.length && workspaceId.value && canManageFiles.value) {
    const query = node.parentId && node.parentId !== rootId.value
      ? `?parentId=${encodeURIComponent(node.parentId)}`
      : ''
    void api<{ nodes: { id: string }[] }>(`/v1/workspaces/${workspaceId.value}/files/tree${query}`)
      .then(result => {
        if (sheetNode.value?.id === node.id) {
          sheetSiblings.value = result.nodes.map(item => ({ id: item.id }))
        }
      })
      .catch(() => {})
  }
}

function runSheetMoveNode() {
  const node = sheetNode.value ?? contextMenu.value?.node
  if (!node) return
  contextMenu.value = null
  moveTargetNode.value = node
  sheetNode.value = null
  sheetSiblings.value = []
  mobileSheet.value = 'move'
}

function runSheetOpenNode() {
  const node = sheetNode.value
  closeMobileSheet()
  if (node) void openNode(node)
}
function runSheetDownloadNode() {
  const node = sheetNode.value
  closeMobileSheet()
  if (node) void downloadNode(node)
}
function runSheetShareNode() {
  const node = sheetNode.value
  closeMobileSheet()
  if (node) openFileShare(node)
}
function runSheetCreateChild(type: 'markdown' | 'html') {
  const node = sheetNode.value
  closeMobileSheet()
  if (node) openCreate(type, node)
}
function runSheetUploadText() {
  const node = sheetNode.value
  closeMobileSheet()
  beginTextUpload(node)
}
function runSheetUploadImage() {
  const node = sheetNode.value
  closeMobileSheet()
  beginImageUpload(false, node)
}
function runSheetUploadAsset() {
  const node = sheetNode.value
  closeMobileSheet()
  beginAssetUpload(node)
}
function runSheetRenameNode() {
  const node = sheetNode.value
  closeMobileSheet()
  if (node) openRename(node)
}
function runSheetRemoveNode() {
  const node = sheetNode.value
  closeMobileSheet()
  if (node) void removeNode(node)
}

function runDocumentDownload() { closeMobileSheet(); void downloadSelected() }
function runDocumentShare() {
  const node = selected.value
  closeMobileSheet()
  if (node) openFileShare(node)
}
function runDocumentEditMetadata() { closeMobileSheet(); editMetadata() }
function runDocumentReplaceImage() { closeMobileSheet(); beginImageUpload(true) }
function runDocumentCopyImagePath() { closeMobileSheet(); void copyImagePath() }
function runDocumentReload() { closeMobileSheet(); void reloadSource() }
function runDocumentRename() {
  const node = selected.value
  closeMobileSheet()
  if (node) openRename(node)
}
function runDocumentRemove() {
  const node = selected.value
  closeMobileSheet()
  if (node) void removeNode(node)
}
function runDocumentFullscreen() {
  closeMobileSheet()
  previewFullscreen.value = true
  currentPanel.value = 'preview'
}
function runDocumentHistory() {
  closeMobileSheet()
  openHistory()
}
function runDocumentToggleTheme() {
  closeMobileSheet()
  previewTheme.value = previewTheme.value === 'dark' ? 'light' : 'dark'
}
function runDocumentDiscussion() {
  closeMobileSheet()
  showDiscussion.value = true
}
function runDocumentSearchTag(tag: string) {
  closeMobileSheet()
  searchByTag(tag)
}
function runMobileEditorAction(action: EditorToolbarAction) {
  const editor = sourceEditor.value
  if (!editor || !selected.value) return
  const isHtml = selected.value.kind === 2
  switch (action) {
    case 'h2':
      if (isHtml) editor.wrapSelection('<h2>', '</h2>', '标题')
      else editor.insertLinePrefix('## ')
      break
    case 'bold':
      editor.wrapSelection(isHtml ? '<strong>' : '**', isHtml ? '</strong>' : '**', '加粗文本')
      break
    case 'italic':
      editor.wrapSelection('*', '*', '斜体文本')
      break
    case 'code':
      editor.wrapSelection(isHtml ? '<code>' : '`', isHtml ? '</code>' : '`', 'code')
      break
    case 'list':
      editor.insertLinePrefix('- ')
      break
    case 'link':
      editor.insertLink()
      break
    case 'math':
      editor.insertMath()
      break
    case 'undo':
      editor.undo()
      break
    case 'redo':
      editor.redo()
      break
  }
}

function revokeViewedImageUrl() {
  if (viewedImageUrl.value) URL.revokeObjectURL(viewedImageUrl.value)
  viewedImageUrl.value = ''
}

function clearHistoricalInspection() {
  inspectVersion++
  viewedRevision.value = null
  viewedRevisionText.value = ''
  revokeViewedImageUrl()
}

function exitHistoricalInspection() {
  clearHistoricalInspection()
  if (shell && fileIsText.value) void refreshPreviewImages()
}

async function jumpToCurrentWithThread(threadId?: string) {
  exitHistoricalInspection()
  if (threadId) {
    activeThreadId.value = threadId
    showDiscussion.value = true
  }
  await nextTick()
  await refreshDiscussionHighlights()
}

async function refreshCurrentRevisionBadge(node: FileNode | null) {
  const seq = ++revisionBadgeVersion
  if (!node || node.kind === 0 || historyOffline.value) {
    currentRevisionNumber.value = null
    return
  }
  const ws = workspaceId.value
  if (!ws) return
  try {
    const res = await listRevisions(ws, node.id, { limit: 1 })
    if (seq !== revisionBadgeVersion || workspaceId.value !== ws || selected.value?.id !== node.id) return
    currentRevisionNumber.value = res.currentRevisionNumber
  } catch {
    if (seq === revisionBadgeVersion) currentRevisionNumber.value = null
  }
}

function syncHistoryStateFromRoute() {
  if (!selected.value || selected.value.kind === 0) {
    historyOpen.value = false
    return
  }
  const revId = typeof route.query.rev === 'string' && route.query.rev ? route.query.rev : null
  const compareId = typeof route.query.compare === 'string' && route.query.compare ? route.query.compare : null
  historyInitialRevId.value = revId
  historyInitialCompareId.value = compareId
  historyOpen.value = route.query.panel === 'history'
}

async function syncHistoryQuery(open: boolean, revId?: string | null, compareId?: string | null) {
  await queueNavigation(() => {
    const query = currentQuery()
    if (open) {
      query.panel = 'history'
      if (revId) query.rev = revId
      else delete query.rev
      if (compareId) query.compare = compareId
      else delete query.compare
    } else {
      delete query.rev
      delete query.compare
      if (query.panel === 'history') query.panel = 'preview'
    }
    return router.replace({ query })
  })
}

function openHistory(revId?: string | null, compareId?: string | null) {
  if (!selected.value || selected.value.kind === 0) return
  if (revId !== undefined) historyInitialRevId.value = revId
  if (compareId !== undefined) historyInitialCompareId.value = compareId
  historyOpen.value = true
  void syncHistoryQuery(true, historyInitialRevId.value, historyInitialCompareId.value)
}

function closeHistory() {
  historyOpen.value = false
  void syncHistoryQuery(false)
}

function onHistorySelectionChange(payload: { revId: string | null; compareId: string | null }) {
  historyInitialRevId.value = payload.revId
  historyInitialCompareId.value = payload.compareId
  if (historyOpen.value) {
    void syncHistoryQuery(true, payload.revId, payload.compareId)
  }
}

async function inspectRevision(rev: RevisionItem | null) {
  if (!rev || rev.isCurrent || !selected.value) {
    exitHistoricalInspection()
    historyOpen.value = false
    void syncHistoryQuery(false)
    return
  }
  const node = selected.value
  const ws = workspaceId.value
  const seq = ++inspectVersion
  clearFeedback()
  clearFloatingPopovers()
  pendingSelection.value = null
  historyOpen.value = false
  void syncHistoryQuery(false)
  viewedRevision.value = rev
  viewedRevisionText.value = ''
  revokeViewedImageUrl()

  try {
    if (isTextNodeKind(node.kind)) {
      const text = historyOffline.value && desktopIpcAvailable()
        ? await readCachedRevisionText(ws, rev.id)
        : await readRevisionText(ws, rev.id)
      if (seq !== inspectVersion || selected.value?.id !== node.id) return
      viewedRevisionText.value = text
      if (shell) void refreshPreviewImages()
    } else if (node.kind === 3) {
      const url = await readRevisionBlobUrl(ws, rev.id)
      if (seq !== inspectVersion || selected.value?.id !== node.id) {
        URL.revokeObjectURL(url)
        return
      }
      viewedImageUrl.value = url
    }
  } catch (cause) {
    if (seq !== inspectVersion) return
    error.value = errorText(cause)
  }
}

async function restoreViewedRevision() {
  const node = selected.value
  const rev = viewedRevision.value
  if (!node || !rev || !canWrite.value || busy.value || historyOffline.value) return
  const warning = dirty.value
    ? '编辑器中仍有未保存的本地修改，恢复历史版本会刷新当前文档内容。确定继续恢复吗？'
    : `确定将「${node.name}」恢复到历史版本 v${rev.revisionNumber} 吗？系统将基于该快照创建一条新的当前版本，历史记录不会丢失。`
  await withFileWrite(async operation => {
    if (!await confirmAction(warning, '恢复至此版本', dirty.value, '确认恢复') || !operation.sameEditor()) return
    const latestTag = fileTag.value || `"${rev.id.replaceAll('-', '')}"`
    const result = await restoreRevision(workspaceId.value, node.id, rev.id, latestTag)
    if (operation.sameEditor()) await onHistoryRestored(result)
    else if (operation.current()) refreshTree()
  })
}

async function duplicateViewedRevision() {
  const node = selected.value
  const rev = viewedRevision.value
  if (!node || !rev || !canWrite.value || busy.value || historyOffline.value) return
  await withFileWrite(async operation => {
    const name = await promptName('另存历史版本为副本', defaultDuplicateName(node.name, rev.revisionNumber))
    if (!name || !operation.current()) return
    const result = await duplicateRevision(workspaceId.value, node.id, rev.id, { name })
    if (operation.current()) onHistoryDuplicated(result)
  })
}

async function downloadRevision(rev: RevisionItem) {
  const node = selected.value
  if (!node) return
  const path = revisionContentUrl(workspaceId.value, rev.id, true)
  const dot = node.name.lastIndexOf('.')
  const name = dot > 0
    ? `${node.name.slice(0, dot)} (v${rev.revisionNumber})${node.name.slice(dot)}`
    : `${node.name} (v${rev.revisionNumber})`
  try {
    if (shell) return await downloadDesktopAsset(path, name)
    const response = await raw(path)
    if (!response.ok) throw new Error(`下载失败（${response.status}）。`)
    const url = URL.createObjectURL(await response.blob())
    const link = document.createElement('a')
    link.href = url
    link.download = name
    document.body.append(link)
    link.click()
    link.remove()
    window.setTimeout(() => URL.revokeObjectURL(url), 1000)
  } catch (cause) {
    error.value = errorText(cause)
  }
}

async function onHistoryRestored(result: RestoreRevisionResponse) {
  const node = selected.value
  const generation = workspaceGeneration
  clearHistoricalInspection()
  if (node && node.id === result.nodeId) {
    if (shell && desktopIpcAvailable() && props.desktopInstance) {
      await persistEditor({ instanceId: props.desktopInstance, workspaceId: workspaceId.value, nodeId: node.id, buffer: null })
    }
    if (generation !== workspaceGeneration || selected.value?.id !== node.id) return
    refreshTree()
    const loaded = await loadSelected(node, { discardDraft: true, preservePanel: true })
    if (!loaded.opened || generation !== workspaceGeneration || selected.value?.id !== node.id) return
  }
  message.value = result.alreadyCurrent
    ? `当前版本内容已与所选版本一致（v${result.revisionNumber}）。`
    : `已恢复至新版本 v${result.revisionNumber}。`
}

function onHistoryDuplicated(result: DuplicateRevisionResponse) {
  refreshTree({ revealId: result.parentId ?? undefined })
  message.value = `已另存为副本「${result.name}」（v${result.revisionNumber}）。`
}

function closeSaveConflictDialog() {
  saveConflictReadVersion++
  saveConflictOpen.value = false
  saveConflictLoading.value = false
  saveConflictTarget.value = null
}

function sameConflictNode(actual: string | null, expected: string) {
  return actual?.trim().toLowerCase() === expected.trim().toLowerCase()
}

async function openSaveConflictDialog(conflictId: string | null) {
  const node = selected.value
  if (!node) return
  const workspace = workspaceId.value
  const generation = workspaceGeneration
  const version = ++saveConflictReadVersion
  const isCurrent = () => version === saveConflictReadVersion && generation === workspaceGeneration
    && selected.value?.id === node.id
  saveConflictOpen.value = true
  saveConflictLoading.value = true
  saveConflictError.value = ''
  saveConflictTarget.value = null
  const identityError = '无法确认服务器上的同一文档。你的修改仍保留在编辑器中。'
  try {
    const metadata = await raw(`/v1/workspaces/${workspace}/files/nodes/${node.id}`, { networkOnly: shell })
    if (!metadata.ok) throw new Error(`${identityError}（${metadata.status}）`)
    const canonical = await metadata.json() as NodeDetail
    if (!sameConflictNode(canonical.id ?? null, node.id)) throw new Error(identityError)
    const path = canonical.path ?? await resolveNodePath(workspace, node.id, { authoritative: true, networkOnly: shell })
    if (!isCurrent()) return
    if (!path) throw new Error(identityError)
    const latest = await raw(fileUrl(workspace, path), { networkOnly: shell })
    if (!isCurrent()) return
    if (!latest.ok) throw new Error(`${identityError}（${latest.status}）`)
    const etag = latest.headers.get('ETag')
    if (!etag || !sameConflictNode(latest.headers.get('X-Cairn-Node-Id'), node.id)) throw new Error(identityError)
    const content = await latest.text()
    if (!isCurrent()) return
    saveConflictTarget.value = { workspaceId: workspace, node: { ...node, ...canonical, id: node.id, path },
      conflictId, content, etag }
  } catch (cause) {
    if (isCurrent()) saveConflictError.value = errorText(cause)
  } finally {
    if (isCurrent()) saveConflictLoading.value = false
  }
}

async function reloadFromConflictDialog() {
  await resolveSaveConflict(false)
}

async function overwriteFromConflictDialog() {
  await resolveSaveConflict(true)
}

async function resolveSaveConflict(overwrite: boolean) {
  const target = saveConflictTarget.value
  if (!target || !saveConflictOpen.value || saveConflictBusy.value || !fileIsText.value
    || (overwrite && !canWrite.value)) return
  const { workspaceId: workspace, node, conflictId, etag } = target
  const generation = workspaceGeneration
  const isCurrent = () => generation === workspaceGeneration && workspace === workspaceId.value
    && selected.value?.id === node.id
  if (!isCurrent()) return
  const draft = source.value
  saveConflictBusy.value = true
  saveConflictError.value = ''
  try {
    let acceptedTag = etag
    let content = target.content
    let response: Response | undefined
    if (shell) {
      await flushEditorBuffers()
      if (!isCurrent()) return
      response = await resolveDesktopSaveConflict({ workspaceId: workspace, nodeId: node.id,
        conflictId, path: node.path, etag }, draft, overwrite)
    } else if (overwrite) {
      response = await raw(fileUrl(workspace, node.path), {
        method: 'PUT', body: draft,
        headers: {
          'Content-Type': node.kind === 1 ? 'text/markdown' : 'text/html',
          'If-Match': etag,
          'X-Cairn-Node-Id': node.id,
        },
      })
    }
    if (!isCurrent()) return
    if (response) {
      if (response.status === 412) {
        await openSaveConflictDialog(conflictId)
        if (isCurrent() && saveConflictTarget.value) saveConflictError.value = '服务器刚刚再次更新，请确认最新差异后再提交。'
        return
      }
      if (!response.ok) throw new Error(`处理保存冲突失败（${response.status}）`)
      const tag = response.headers.get('ETag')
      if (!tag || !sameConflictNode(response.headers.get('X-Cairn-Node-Id'), node.id)) {
        throw new Error('无法确认保存结果属于同一文档。你的修改仍保留在编辑器中。')
      }
      acceptedTag = tag
      content = shell ? await response.text() : draft
    }
    if (!isCurrent()) return
    const moved = selected.value?.path !== node.path || selected.value?.parentId !== node.parentId
    fileTag.value = acceptedTag
    savedSource.value = content
    if (source.value === draft) source.value = content
    selected.value = node
    lastTextPath.value = node.path
    closeSaveConflictDialog()
    error.value = ''
    message.value = overwrite ? '已覆盖保存为最新版本。' : '已使用服务器最新版本覆盖本地编辑器内容。'
    refreshTree({ revealId: node.parentId ?? undefined })
    if (moved) {
      void restoreFileRoute(() => !isCurrent())
    }
    fileIndex.value = null
    void refreshIndex()
    void refreshCurrentRevisionBadge(node)
    if (shell) void refreshDesktopSync()
  } catch (cause) {
    if (isCurrent()) {
      saveConflictTarget.value = null
      saveConflictError.value = errorText(cause)
    }
  } finally {
    saveConflictBusy.value = false
  }
}
function runSiteManage(tab: SiteTab = 'basic') {
  closeMobileSheet()
  if (siteId.value && !offlineNow.value) void siteManager.value?.openFor(siteId.value, tab)
}
function runSiteOpen() { closeMobileSheet(); void siteWorkspace.value?.openCurrent() }
function runSiteRefresh() { closeMobileSheet(); void siteWorkspace.value?.retry() }
async function onSiteManagerClosed() {
  await loadSites()
  siteRefreshVersion.value++
}
function runAccountLogout() { closeMobileSheet(); void logout() }

async function downloadNode(node: FileNode) {
  contextMenu.value = null
  if (node.kind === 0) return
  try {
    const path = fileContentUrl(workspaceId.value, node.id)
    if (shell) return await downloadDesktopAsset(path, node.name)
    const response = await raw(path)
    if (!response.ok) throw new Error(`下载失败（${response.status}）。`)
    const url = URL.createObjectURL(await response.blob())
    const link = document.createElement('a')
    link.href = url
    link.download = node.name
    document.body.append(link)
    link.click()
    link.remove()
    window.setTimeout(() => URL.revokeObjectURL(url), 1000)
  } catch (cause) { error.value = errorText(cause) }
}

async function downloadSelected() {
  const node = selected.value
  if (!node || node.kind === 0) return
  if (viewedRevision.value && !viewedRevision.value.isCurrent) {
    await downloadRevision(viewedRevision.value)
    return
  }
  await downloadNode(node)
}

async function renameNode() {
  if (!renameTarget.value || !canManageFiles.value) return
  const node = renameTarget.value
  await withFileWrite(async operation => {
    const name = moveName.value.trim()
    if (!name) throw new Error('请输入名称。')
    if (name === node.name) { moveOpen.value = false; return }
    const response = await raw(`/v1/workspaces/${workspaceId.value}/files/nodes/${node.id}`, {
      method: 'PATCH', headers: { 'Content-Type': 'application/json', 'If-Match': `"v${node.treeVersion}"` },
      body: JSON.stringify({ parentId: node.parentId, name })
    })
    if (response.status === 412) throw new Error('文件树已有新版本，请刷新后重试。')
    if (!response.ok) throw new Error(`重命名失败（${response.status}）。`)
    const result = await response.json() as { treeVersion: number; referencesMayBreak: boolean }
    if (!operation.current()) return
    const parent = node.path.split('/').slice(0, -1).join('/')
    await updateNodeLocation(node, parent ? `${parent}/${name}` : name, name, node.parentId, result.treeVersion)
    if (!operation.current()) return
    refreshTree()
    moveOpen.value = false
    message.value = result.referencesMayBreak
      ? '已重命名。请检查文档中的相对图片与文件链接。' : '已更新。'
  })
}

function canCreateFromDocument(node: FileNode | null) {
  return canManageFiles.value && !!node && node.kind !== 0
}
function createFromDocument(node: FileNode | null) {
  if (!node || !canCreateFromDocument(node)) return
  contextMenu.value = null
  closeMobileSheet()
  taskDocument.value = { workspaceId: workspaceId.value, nodeId: node.id, name: node.name }
}
function taskSavedFromDocument() {
  taskDocument.value = null
  message.value = '已创建任务并关联当前文档。'
}
function openTreeMenu(event: Event, node: FileNode) {
  event.preventDefault()
  if (!canWrite.value && !canCreateFromDocument(node)) return
  const pointer = event as MouseEvent
  openTreeMenuAt(node, pointer.clientX, pointer.clientY)
}

let treeTouchTimer: ReturnType<typeof setTimeout> | undefined
function startTreeTouch(event: TouchEvent, node: FileNode) {
  clearTimeout(treeTouchTimer)
  const touch = event.touches[0]
  if (!touch || (!canWrite.value && !canCreateFromDocument(node))) return
  const { clientX, clientY } = touch
  treeTouchTimer = setTimeout(() => openTreeMenuAt(node, clientX, clientY), 550)
}
function cancelTreeTouch() { clearTimeout(treeTouchTimer) }
function openTreeMenuAt(node: FileNode, x: number, y: number) {
  resourceMenu.value?.removeAttribute('open')
  contextMenuReturnFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
  contextMenu.value = { x: Math.max(0, Math.min(x, window.innerWidth - 208)),
    y: Math.max(0, y), node }
  void nextTick(() => {
    const menu = contextMenuElement.value
    if (!menu || !contextMenu.value) return
    contextMenu.value.y = Math.max(4, Math.min(y, window.innerHeight - menu.offsetHeight - 6))
    treeMenuItemElements()[0]?.focus({ preventScroll: true })
  })
}
function treeMenuItemElements(): HTMLElement[] {
  return Array.from(contextMenuElement.value?.querySelectorAll<HTMLElement>('[role="menuitem"]') ?? [])
}
function closeTreeMenu(restoreFocus = true) {
  contextMenu.value = null
  if (restoreFocus) contextMenuReturnFocus?.focus()
  contextMenuReturnFocus = null
}
function onTreeMenuKeydown(event: KeyboardEvent) {
  const items = treeMenuItemElements()
  if (!items.length) return
  const index = items.findIndex(item => item === document.activeElement)
  if (event.key === 'Escape') {
    event.preventDefault(); event.stopPropagation()
    closeTreeMenu()
    return
  }
  if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
    event.preventDefault()
    const delta = event.key === 'ArrowDown' ? 1 : -1
    const next = index < 0
      ? (delta > 0 ? 0 : items.length - 1)
      : (index + delta + items.length) % items.length
    items[next]?.focus()
    return
  }
  if (event.key === 'Home' || event.key === 'End') {
    event.preventDefault()
    items[event.key === 'Home' ? 0 : items.length - 1]?.focus()
  }
}
function openTreeKeyboardMenu(event: KeyboardEvent, node: FileNode) {
  if (event.target === event.currentTarget && (event.key === 'Enter' || event.key === ' ')) {
    event.preventDefault()
    event.stopPropagation()
    void openNode(node)
    return
  }
  if (event.key !== 'ContextMenu' && !(event.shiftKey && event.key === 'F10')) return
  event.preventDefault()
  const bounds = (event.currentTarget as HTMLElement).getBoundingClientRect()
  if (canWrite.value || canCreateFromDocument(node)) openTreeMenuAt(node, bounds.right, bounds.bottom)
}

function allowTreeDrag(node: TreeNode) { return !isCompact.value && canManageFiles.value && !busy.value && !dirty.value && node.level > 0 }
function allowTreeDrop(_dragging: TreeNode, target: TreeNode, type: 'inner' | 'prev' | 'next') {
  return type === 'inner' ? canHaveChildNodes((target.data as FileNode).kind) : target.level > 0
}

async function updateNodeLocation(node: FileNode, path: string, name: string, parentId: string | undefined, treeVersion: number) {
  browser.relocate(node, path)
  if (mobileLast.value?.id === node.id) {
    mobileLast.value = { ...mobileLast.value, name, path, parentId, treeVersion }
  } else if (mobileLast.value?.path.startsWith(`${node.path}/`)) {
    mobileLast.value = { ...mobileLast.value, path: path + mobileLast.value.path.slice(node.path.length) }
  }
  const current = selected.value
  if (!current) return
  if (current.id === node.id) {
    selected.value = { ...current, name, parentId, path, treeVersion }
  } else if (current.path.startsWith(`${node.path}/`)) {
    // 重命名或移动祖先不应卸载子页的编辑器或丢弃它的草稿。
    selected.value = { ...current, path: path + current.path.slice(node.path.length) }
  } else return
  if (isTextNodeKind(current.kind)) lastTextPath.value = selected.value.path
  if (area.value === 'knowledge') {
    const generation = workspaceGeneration
    const navigation = routeApplications.current()
    await restoreFileRoute(() => generation !== workspaceGeneration || !routeApplications.isCurrent(navigation)
      || selected.value?.id !== current.id)
  }
}

async function performNodeMove(node: FileNode, parentId: string, parentPath: string, beforeId: string | null) {
  if (!canManageFiles.value || busy.value) return
  await withFileWrite(async operation => {
    try {
      const result = await moveNodePosition({ fetcher: raw, workspaceId: workspaceId.value, node, parentId, beforeId })
      if (!operation.current()) return
      await updateNodeLocation(node, parentPath ? `${parentPath}/${node.name}` : node.name, node.name, parentId, result.treeVersion)
      if (!operation.current()) return
      message.value = result.referencesMayBreak
        ? '位置已更新。请检查文档中的相对图片与文件链接。' : '顺序已更新。'
    } finally {
      if (operation.current()) refreshTree({ revealId: parentId && parentId !== rootId.value ? parentId : undefined })
    }
  })
}

async function dropTreeNode(dragging: TreeNode, target: TreeNode, type: 'before' | 'after' | 'inner') {
  const node = dragging.data as FileNode
  const destination = target.data as FileNode
  const siblings = (type === 'inner' ? target.childNodes : target.parent?.childNodes ?? [])
    .map(item => item.data as FileNode)
  const { parentId, parentPath, beforeId } = computeDropPosition(
    node,
    destination,
    type,
    siblings,
    rootId.value,
  )
  await performNodeMove(node, parentId, parentPath, beforeId)
}

async function reorderSheetNode(direction: 'up' | 'down') {
  const node = sheetNode.value
  const siblings = sheetSiblings.value
  if (!node) return
  const plan = computeSiblingReorderBeforeId(siblings, node.id, direction)
  if (!plan.ok) return
  closeMobileSheet()
  const parentId = node.parentId ?? rootId.value
  const parentPath = node.path.split('/').slice(0, -1).join('/')
  await performNodeMove(node, parentId, parentPath, plan.beforeId)
}

async function confirmMobileMove(target: { parentId: string; parentPath: string }) {
  if (mobileSheet.value === 'destination') {
    const action = pendingResource
    closeMobileSheet()
    action?.({ id: target.parentId, path: target.parentPath })
    return
  }
  const node = moveTargetNode.value
  if (!node) return
  closeMobileSheet()
  await performNodeMove(node, target.parentId, target.parentPath, null)
}

function editMetadata() {
  if (!selected.value) return
  metadataDescription.value = selected.value.description
  metadataTags.value = selected.value.tags.join('，')
  metadataOpen.value = true
}

async function saveMetadata() {
  const target = selected.value
  if (!target || busy.value || !canManageFiles.value) return
  const tags = metadataTags.value.split(/[,，]/).map(item => item.trim()).filter(Boolean)
  await withFileWrite(async operation => {
    const result = await api<{ treeVersion: number; description: string; tags: string[] }>(
      '/v1/workspaces/' + workspaceId.value + '/files/nodes/' + target.id + '/metadata', {
        method: 'PUT', headers: { 'Content-Type': 'application/json', 'If-Match': '"v' + target.treeVersion + '"' },
        body: JSON.stringify({ description: metadataDescription.value, tags })
      })
    if (!operation.current()) return
    if (selected.value?.id === target.id) selected.value = { ...selected.value, ...result }
    metadataOpen.value = false; refreshTree()
    message.value = '人工信息已保存。'
  })
}

function searchByTag(tag: string) {
  searchQuery.value = ''
  searchTag.value = tag
  searchType.value = ''
  searchOpen.value = true
}

function onSearchDialogOpenChange(opened: boolean) {
  searchOpen.value = opened
  if (!opened) {
    searchTag.value = ''
    searchType.value = ''
  }
}

async function openHit(hit: SearchHit) {
  const stale = beginNavigation()
  searchOpen.value = false
  const navigated = await navigateToSearchHit(hit, {
    currentWorkspaceId: () => workspaceId.value,
    hasWorkspace: id => workspaces.value.some(item => item.id === id),
    reloadWorkspaces: async () => { await loadWorkspaces() },
    switchWorkspace: id => stale() ? Promise.resolve(false) : switchWorkspace(id, { navigate: false, isStale: stale }),
    navigate: to => queueNavigation(() => guardedRouteWrite(stale, () => router.push(to))),
  })
  if (!navigated) await reconcileSelection(stale)
  // 目标恰好等于仍在加载的地址时，router.push 不会触发第二次路由监听。
  else if (!stale() && area.value === 'knowledge' && !routeMatchesNode(selected.value)) await applyRoute()
}

const removeNavigationGuard = router.beforeEach(async (to, from) => {
  if (from.name !== 'file' || to.name === 'file' || to.name === 'knowledge') return
  if (dirty.value && !await confirmAction(
    '当前文档尚未保存。切换模块后草稿将暂存在此窗口，确定离开吗？', '离开知识库', false, '暂存并离开',
  )) return false
})
onBeforeUnmount(removeNavigationGuard)

const logoutGuard = useUnsyncedGuard()
const unsavedGuards = new Set<() => boolean | Promise<boolean>>()
provide(registerUnsavedGuardKey, guard => {
  unsavedGuards.add(guard)
  return () => { unsavedGuards.delete(guard) }
})
let logoutPending = false

async function logout() {
  if (logoutPending) return
  logoutPending = true
  try {
    for (const guard of unsavedGuards) {
      if (!await guard()) return
    }
    if (!shell && dirty.value && !await confirmAction('尚有未保存内容，确定退出吗？', '退出登录')) return
    // 设备令牌没有 session_id，桌面端必须走 Rust 的撤销命令，并在有未同步草稿时由用户选择取消/导出/放弃（§5.4、D-03）。
    if (isDesktopShell()) {
      const completed = await logoutGuard.start((confirmedVersion) => sessionLogout(confirmedVersion))
      if (!completed) return
    } else {
      vault?.lock()
      await api<void>('/v1/auth/logout', { method: 'POST' })
    }
    emit('logout')
  } catch (cause) { error.value = errorText(cause) }
  finally { logoutPending = false }
}

function dismissResourceMenu(event: PointerEvent) {
  if (resourceMenu.value?.open && event.target instanceof Node && !resourceMenu.value.contains(event.target))
    resourceMenu.value.open = false
}

function dismissOpenMenus(event: KeyboardEvent) {
  if (event.isComposing || event.defaultPrevented) return
  if ((event.ctrlKey || event.metaKey) && !event.altKey && !event.shiftKey && event.key.toLowerCase() === 's'
    && area.value === 'knowledge' && fileIsText.value && !selected.value?.previewOnly
    && !taskDocument.value) {
    // Element Plus keeps hidden dialog hosts mounted even after closing.
    if (Array.from(document.querySelectorAll<HTMLElement>('[aria-modal="true"]')).some(el => el.offsetHeight > 0)) return
    event.preventDefault()
    if (dirty.value && !viewedRevision.value) void saveSource()
    return
  }
  if (event.key === 'Escape') {
    resourceMenu.value?.removeAttribute('open')
    contextMenu.value = null
    if (!event.defaultPrevented && previewFullscreen.value) previewFullscreen.value = false
  }
}

let syncRead = 0
async function refreshDesktopSync(refreshLevels = false) {
  if (!shell || disposed) return
  const read = ++syncRead
  const id = workspaceId.value
  const current = () => read === syncRead && id === workspaceId.value
  try {
    const statuses = await syncStatuses()
    if (!current()) return
    const before = currentSyncStatus.value
    const known = new Set(statuses.map(item => item.id))
    for (const item of syncStatusList.value) {
      if (!known.has(item.id)) removedWorkspaces.add(item.id)
    }
    for (const knownId of known) removedWorkspaces.delete(knownId)
    syncStatusList.value = statuses
    const after = currentSyncStatus.value
    if (routeReady.value && !unavailableReason.value && (refreshLevels
      || before?.manifestEtag !== after?.manifestEtag || before?.syncMode !== after?.syncMode)) refreshTree()
    pendingOps.value = statuses.reduce((sum, item) => sum + item.pendingOps, 0)
    if (!scopeDirty.value) offlineScope.value = statuses.filter(item => item.syncMode !== 'none').map(item => item.id)
    const conflicts = id && !unavailableReason.value ? await listConflicts(id) : []
    if (!current()) return
    conflictItems.value = unavailableReason.value ? [] : conflicts
  } catch {
    // 读取失败不等于队列和冲突已清空，保留最近一次成功读取的结果。
    return
  }
  // 保留用户已编辑的名字，只清理已解决冲突并补上默认值。
  for (const key of Object.keys(conflictNameDrafts)) {
    if (!conflictItems.value.some(item => item.id === key)) delete conflictNameDrafts[key]
  }
  for (const item of conflictItems.value) {
    if (!conflictNameDrafts[item.id]) {
      conflictNameDrafts[item.id] = defaultConflictCopyName(item.fileName, item.nodeId)
    }
  }
  void refreshDesktopImage()
  return currentSyncStatus.value?.pendingOps
}

function toggleOfflineScope(id: string, checked: boolean) {
  const next = new Set(offlineScope.value)
  if (checked) next.add(id)
  else next.delete(id)
  offlineScope.value = [...next]
  scopeDirty.value = true
}

/** 离线范围是一次性选择：未勾选的空间回到仅在线（§7.1）。 */
async function saveOfflineScope() {
  if (scopeBusy.value) return
  scopeBusy.value = true
  clearFeedback()
  try {
    await setOfflineWorkspaces(offlineScope.value)
    scopeDirty.value = false
    message.value = '离线范围已更新，勾选的空间会在下次同步时缓存正文。'
    await refreshDesktopSync()
    if (workspaceId.value && offlinePinned.value) await syncWorkspaceNow()
    refreshTree()
  } catch (cause) { error.value = errorText(cause) }
  finally { scopeBusy.value = false }
}

/** 权限撤销后的草稿在应用内不可读，只能导出到用户选择的目录（§7.5）。 */
async function exportDrafts(item: SyncStatus) {
  if (scopeBusy.value) return
  scopeBusy.value = true
  clearFeedback()
  try {
    await flushEditorBuffers()
    const count = await exportSyncDrafts(item.id)
    message.value = count > 0
      ? `已导出 ${count} 个本地草稿到所选目录。`
      : '该空间没有待导出的本地草稿。'
  } catch (cause) { error.value = errorText(cause) }
  finally { scopeBusy.value = false }
}

let imageObjectVersion = 0
let imageObjectKey = ''
/** 释放当前 object URL，并让在途加载失效：旧请求返回后不会再装到新选择上。 */
function clearSelectedImage() {
  imageObjectVersion++
  imageObjectKey = ''
  if (selectedImageObjectUrl.value) URL.revokeObjectURL(selectedImageObjectUrl.value)
  selectedImageObjectUrl.value = ''
}

async function refreshDesktopImage() {
  if (!shell) return
  const node = selected.value
  if (!node || node.kind !== 3 || imageHostedLocally.value) { clearSelectedImage(); return }
  const key = `${workspaceId.value}:${node.id}:${fileTag.value}`
  if (key === imageObjectKey && selectedImageObjectUrl.value) return
  const version = ++imageObjectVersion
  try {
    const response = await raw(fileContentUrl(workspaceId.value, node.id))
    if (!response.ok) return
    const url = URL.createObjectURL(await response.blob())
    if (version !== imageObjectVersion) { URL.revokeObjectURL(url); return }
    if (selectedImageObjectUrl.value) URL.revokeObjectURL(selectedImageObjectUrl.value)
    imageObjectKey = key
    selectedImageObjectUrl.value = url
  } catch { /* 取不到就保持空图，由界面提示说明原因。 */ }
}

/** 本地协议取不到（租约过期、缓存缺正文）时改走已认证通道。 */
function onImageError() {
  if (!shell || imageFallback.value) return
  imageFallback.value = true
  void refreshDesktopImage()
}

function relativeToWorkspacePath(documentPath: string, reference: string): string | null {
  const parts = documentPath.split('/').slice(0, -1)
  for (const segment of reference.split('/')) {
    if (segment === '' || segment === '.') continue
    if (segment === '..') {
      if (!parts.length) return null
      parts.pop()
      continue
    }
    parts.push(segment)
  }
  return parts.length ? parts.join('/') : null
}

function blobToDataUrl(blob: Blob): Promise<string> {
  return new Promise((resolve, reject) => {
    const reader = new FileReader()
    reader.onload = () => resolve(String(reader.result))
    reader.onerror = () => reject(reader.error)
    reader.readAsDataURL(blob)
  })
}

async function refreshPreviewImages() {
  // 先取消上一轮在途请求：切换节点、切换空间或卸载后旧结果不得覆盖新文档。
  const { signal, generation } = previewImageRefresher.begin()
  const isCurrent = () => previewImageRefresher.isCurrent(generation) && !signal.aborted
  if (!shell) { previewImages.value = {}; return }
  const node = selected.value
  if (!node || (node.kind !== 1 && node.kind !== 2)) { previewImages.value = {}; return }
  const htmlSource = viewedRevision.value && !viewedRevision.value.isCurrent
    ? viewedRevisionText.value
    : savedSource.value
  const references = collectImageReferences(htmlSource, node.kind)
  if (!references.length) { previewImages.value = {}; return }
  // 有界并发（4）替代串行瀑布；单张失败不影响其它图片与正文。生成代次在每次 await 之后都复核，
  // 桌面 raw 传输没有真实 IPC 取消，过期完成的图片不得合并进新文档（SOL-R2-04）。
  const map = await collectPreviewImageMap({
    references,
    resolvePath: reference => relativeToWorkspacePath(node.path, reference) || null,
    load: async path => {
      const response = await raw(fileUrl(workspaceId.value, path), { signal })
      if (!isCurrent() || !response.ok) return null
      return await response.blob()
    },
    isCurrent,
    blobToDataUrl,
  })
  if (!map) return
  previewImages.value = map
}

async function syncWorkspaceNow() {
  if (!workspaceId.value || syncBusy.value) return
  const id = workspaceId.value
  syncBusy.value = true
  clearFeedback()
  try {
    const result = await syncNow(id)
    const remaining = await refreshDesktopSync(true)
    if (id !== workspaceId.value || disposed) return
    const feedback = syncFeedback(result, remaining)
    if (feedback.error) error.value = feedback.error
    else message.value = feedback.message ?? ''
    await loadWorkspaces()
  } catch (cause) {
    if (id === workspaceId.value) error.value = errorText(cause)
    await refreshDesktopSync()
  } finally {
    syncBusy.value = false
    try { emit('desktopAccess', await desktopAccessStatus()) }
    catch (cause) { if (!error.value) error.value = errorText(cause) }
  }
}

// 解决冲突时可停留在只读历史快照。离开历史后才刷新原件，期间新输入的内容优先。
let resolvedInHistory: string | undefined
async function refreshResolvedDocument(node: FileNode) {
  if (historyOpen.value || viewedRevision.value) {
    resolvedInHistory = node.id
    return
  }
  const generation = workspaceGeneration
  const navigation = routeApplications.current()
  const stale = () => generation !== workspaceGeneration || selected.value?.id !== node.id
    || !routeApplications.isCurrent(navigation) || dirty.value || !!viewedRevision.value || historyOpen.value
  if (stale()) return
  const result = await loadSelected(node, { preservePanel: true, discardDraft: true, isStale: stale })
  if (!result.opened && !result.cancelled && !stale()) {
    // 删除或未在服务端创建的原件不能继续显示旧的本地版本。
    selected.value = null
    source.value = savedSource.value = fileTag.value = ''
    if (area.value === 'knowledge') await restoreFileRoute(() => !!selected.value || generation !== workspaceGeneration)
  }
}

watch([historyOpen, viewedRevision, () => selected.value?.id], () => {
  if (!resolvedInHistory || historyOpen.value || viewedRevision.value) return
  const target = resolvedInHistory
  resolvedInHistory = undefined
  if (selected.value?.id === target) void refreshResolvedDocument(selected.value)
})

async function applyConflict(
  item: ConflictItem,
  action: 'keep_server' | 'keep_local' | 'save_copy',
  copySourceName?: string | null,
  targetName?: string | null,
  parentId?: string | null,
): Promise<boolean> {
  if (resolvingConflict.value || unavailableReason.value || !workspaceId.value || item.workspaceId !== workspaceId.value) return false
  const generation = workspaceGeneration
  const original = [selected.value, mobileLast.value, fileLevels.lookup(item.nodeId)]
    .find(node => node?.id === item.nodeId)
  resolvingConflict.value = true
  clearFeedback()
  const trimmedTarget = targetName?.trim() ?? ''
  // save_copy 总是使用可编辑目标名；keep_local 只在同名冲突（name_taken）时需要改名。
  const copyName = action === 'save_copy'
    ? trimmedTarget || defaultConflictCopyName(copySourceName ?? item.fileName, item.nodeId)
    : item.kind === 'name_taken' && trimmedTarget
      ? trimmedTarget
      : undefined
  try {
    await resolveConflict(item.id, action, workspaceId.value, copyName, parentId)
    if (generation !== workspaceGeneration) return true
    if (action === 'keep_local' && original && copyName) {
      // 同名冲突由内核重命名待创建节点。下一次保存、草稿导出和地址栏都应指向新路径。
      const path = original.path.slice(0, original.path.lastIndexOf('/') + 1) + copyName
      await updateNodeLocation(original, path, copyName, original.parentId, original.treeVersion)
      if (generation !== workspaceGeneration) return true
    }
    await refreshDesktopSync()
    if (generation !== workspaceGeneration) return true
    refreshTree()
    emit('editorBufferChanged')
    const notice = action === 'save_copy' ? '本地修改已另存为副本，原文件保留服务器版本。'
      : action === 'keep_local' ? '已保留本地版本，等待同步。' : '已保留服务器版本。'
    if (selected.value?.id === item.nodeId && action !== 'keep_local') {
      await refreshResolvedDocument(selected.value)
    }
    if (generation !== workspaceGeneration) return true
    message.value = notice + (selected.value?.id === item.nodeId && dirty.value ? '当前未保存的编辑仍保留在编辑器中。' : '')
    if (!conflictItems.value.length) conflictOpen.value = false
    return true
  } catch (cause) {
    if (generation === workspaceGeneration) error.value = errorText(cause)
    return false
  } finally { resolvingConflict.value = false }
}

async function openDesktopConflictDiff(item: ConflictItem) {
  if (unavailableReason.value || !workspaceId.value || item.workspaceId !== workspaceId.value) return
  const generation = workspaceGeneration
  const current = () => generation === workspaceGeneration && desktopConflictItem.value?.id === item.id && !unavailableReason.value
  desktopConflictItem.value = item
  desktopConflictData.value = null
  desktopConflictError.value = ''
  desktopConflictOpen.value = true
  desktopConflictLoading.value = true
  try {
    const data = await readConflictContents(workspaceId.value, item.id)
    if (current()) desktopConflictData.value = data
  } catch (cause) {
    if (current()) desktopConflictError.value = errorText(cause)
  } finally {
    if (current()) desktopConflictLoading.value = false
  }
}

async function resolveDesktopConflictDiff(action: 'keep_server' | 'keep_local' | 'save_copy',
  targetName?: string, parentId?: string | null) {
  const item = desktopConflictItem.value
  if (!item || desktopConflictBusy.value) return
  // 另存副本必须落到一个真实目录：空 ID 会让 outbox 误用已被删除的原父目录（SOL-R3-12）。
  if (action === 'save_copy' && !parentId) {
    desktopConflictError.value = '请选择一个有效的保存位置。'
    return
  }
  desktopConflictBusy.value = true
  desktopConflictError.value = ''
  try {
    const ok = await applyConflict(item, action, desktopConflictData.value?.fileName, targetName, parentId)
    if (ok) {
      desktopConflictOpen.value = false
      desktopConflictItem.value = null
      desktopConflictData.value = null
    } else if (error.value) {
      desktopConflictError.value = error.value
    }
  } finally {
    desktopConflictBusy.value = false
  }
}

watch(() => props.desktopAccess, (status, previous) => {
  if (shell && status !== previous) void refreshDesktopSync()
  if (shell && status === 'online' && previous !== 'online') {
    void loadWorkspaces(true).catch(cause => { error.value = errorText(cause) })
  }
})

function applyRevisionSync(revision: RevisionSynced) {
  void refreshDesktopSync(revision.workspaceId === workspaceId.value)
  if (!selected.value || !matchingRevision(revision, workspaceId.value, selected.value.id, fileTag.value)) return
  fileTag.value = revision.serverEtag
  selected.value.currentRevisionId = revision.serverRevisionId
}

onMounted(async () => {
  document.addEventListener('pointerdown', dismissResourceMenu)
  document.addEventListener('keydown', dismissOpenMenus)
  try { await loadWorkspaces() }
  catch (cause) { error.value = errorText(cause) }
  if (shell) await refreshDesktopSync()
  if (disposed) return
  routeReady.value = true
  if (shell) {
    stopSync = observeDesktopSync(() => { void refreshDesktopSync() },
      cause => { error.value = errorText(cause) }, applyRevisionSync)
    stopUpdateMonitor = startDesktopUpdateMonitor()
  }
  await applyRoute()
})
watch(
  () => [route.name, route.params.workspaceId, route.params.fileId, route.params.siteId],
  (next, prev) => {
    if (prev && next.every((val, idx) => val === prev[idx])) return
    if (routeReady.value) void applyRoute()
  }
)
watch(
  () => [route.query.panel, route.query.rev, route.query.compare],
  () => { if (routeReady.value && selected.value && routeMatchesNode(selected.value)) syncHistoryStateFromRoute() }
)
watch(
  () => [selected.value?.id, selected.value?.path, fileTag.value, offlinePinned.value],
  () => {
    imageFallback.value = false
    void refreshDesktopImage()
  }
)
watch(
  () => [selected.value?.id, savedSource.value, viewedRevisionText.value, viewedRevision.value?.id, workspaceId.value],
  () => { void refreshPreviewImages() }
)
onUnmounted(() => {
  syncRead++
  disposed = true
  workspaceGeneration++
  routeApplications.invalidate()
  stopSync?.()
  if (shell) void flushEditorBuffers().catch(() => {})
  clearFloatingPopovers()
  // 卸载后禁止在途树请求与预览图片池继续回写。
  fileLevels.reset('')
  previewImageRefresher.cancel()
  discussionReads.cancel()
  detachPreview()
  stopUpdateMonitor?.()
  stopUpdateMonitor = null
  clearSelectedImage()
  revokeViewedImageUrl()
  document.removeEventListener('pointerdown', dismissResourceMenu)
  document.removeEventListener('keydown', dismissOpenMenus)
  scrollSync.dispose()
})
</script>

<template>
  <div class="workbench" :class="{ 'is-compact': isCompact }">
    <WorkspaceManager v-if="!offlineNow" :key="String(currentRevoked)" ref="workspaceManager" :workspace="currentRevoked ? undefined : workspace" :default-id="defaultWorkspaceId" :archive="archiveWorkspace" @share="fileShareDialog?.show(null, workspaceId, workspace?.name)" @link-audit="openLinkAudit" @refresh="loadWorkspaces" @created="onWorkspaceCreated" />
    <SiteManager ref="siteManager" :trigger="false" @closed="onSiteManagerClosed" />

    <Teleport v-if="mobileActionsTarget" :to="mobileActionsTarget">
      <button type="button" class="icon-button" aria-label="快捷搜索" @click="openSearchDialog">
        <UiIcon name="search" :size="20" />
      </button>
      <button type="button" class="icon-button" aria-label="账户与更多" @click="mobileSheet = 'account'">
        <UiIcon name="dots" :size="20" />
      </button>
    </Teleport>
    <MobileTopBar
      v-else-if="isCompact"
      :title="mobileTitle"
      :subtitle="mobileSubtitle"
      :show-back="mobileShowBack"
      :back-label="mobileBackLabel"
      :back-text="area === 'knowledge' ? '' : area === 'sites' ? '返回' : undefined"
      @back="mobileBack"
    >
      <template v-if="area === 'knowledge' && !showMobileTree && selected" #title>
        <button class="mobile-document-title" type="button" :title="selected.name" :aria-label="`文档信息：${mobileTitle}`" @click="mobileSheet = 'document'">
          <span>{{ mobileTitle }}</span><UiIcon name="down" :size="13" />
        </button>
      </template>
      <template #actions>
        <button
          v-if="shell"
          type="button"
          class="desktop-sync-status mobile-sync-status"
          :title="offlineNow ? '当前离线：读取走本地缓存，保存先写入本机队列' : '桌面端同步状态'"
          aria-label="离线同步状态"
          @click="conflictOpen = true; void refreshDesktopSync()"
        >
          <span>{{ offlineNow ? '离线' : '在线' }}</span>
          <span v-if="pendingOps">{{ pendingOps }}</span>
          <span v-if="conflictItems.length || currentRevoked || leaseExpired" class="desktop-sync-conflicts">!</span>
        </button>
        <template v-if="area === 'knowledge'">
          <button v-if="showMobileTree" type="button" class="mobile-top-action" aria-label="搜索知识" @click="openSearchDialog">
            <UiIcon name="search" :size="20" />
          </button>
          <button v-if="showMobileTree" type="button" class="mobile-top-action" aria-label="账户与更多" @click="mobileSheet = 'account'">
            <UiIcon name="dots" :size="20" />
          </button>
          <template v-else>
            <button
              v-if="fileIsText && !mobileEditing"
              type="button"
              class="mobile-top-action mobile-thread-btn"
              :class="{ active: showDiscussion }"
              :aria-pressed="showDiscussion"
              :aria-label="openThreadCount ? `讨论与批注（${openThreadCount} 条待解决）` : '讨论与批注'"
              @click="showDiscussion = !showDiscussion"
            >
              <UiIcon name="note" :size="20" />
              <span v-if="openThreadCount > 0" class="mobile-top-badge">{{ openThreadCount > 99 ? '99+' : openThreadCount }}</span>
            </button>
            <template v-if="mobileEditing">
              <button type="button" class="mobile-edit-back" aria-label="返回阅读" @click="currentPanel = 'preview'">阅读</button>
              <button v-if="!mobileReadOnly" type="button" class="primary-button mobile-edit-save"
                :disabled="!dirty || busy" @click="saveSource">{{ busy ? '保存中' : '保存' }}</button>
            </template>
            <button v-else-if="fileIsText && !selected?.previewOnly" type="button" class="primary-button mobile-edit-start"
              @click="currentPanel = 'source'">{{ mobileReadOnly ? '源码' : '编辑' }}</button>
            <button type="button" class="mobile-top-action" aria-label="更多文档操作" @click="mobileSheet = 'document'">
              <UiIcon name="dots" />
            </button>
          </template>
        </template>
        <template v-else-if="area === 'sites'">
          <button v-if="!selectedSite" type="button" class="mobile-top-action" aria-label="快捷搜索" @click="openSearchDialog">
            <UiIcon name="search" />
          </button>
          <SiteVisibility v-if="selectedSite && !shell" :site="selectedSite" @click="runSiteManage('public')" />
          <button v-if="selectedSite && selectedSite.role >= 2" type="button" class="mobile-top-action" aria-label="上传与发布" @click="runSiteManage('releases')">
            <UiIcon name="add" />
          </button>
          <button type="button" class="mobile-top-action" :aria-label="selectedSite ? '更多站点操作' : '账户与更多'" @click="mobileSheet = selectedSite ? 'site' : 'account'">
            <UiIcon name="dots" />
          </button>
        </template>
        <template v-else>
          <button type="button" class="mobile-top-action" aria-label="快捷搜索" @click="openSearchDialog">
            <UiIcon name="search" :size="20" />
          </button>
          <button type="button" class="mobile-top-action" aria-label="账户与更多" @click="mobileSheet = 'account'">
            <UiIcon name="dots" :size="20" />
          </button>
        </template>
      </template>
    </MobileTopBar>

    <DesktopUpdateBanner v-if="shell" />

    <nav v-if="area === 'sites'" class="mobile-panels site-mobile-panels" aria-label="站点面板">
      <button :aria-current="sitePanel === 'list' ? 'page' : undefined" @click="sitePanel = 'list'">站点列表</button>
      <button :aria-current="sitePanel === 'preview' ? 'page' : undefined" :disabled="!selectedSite" @click="sitePanel = 'preview'">预览</button>
    </nav>

    <div class="workbench-body" @click="workspaceMenuOpen = false">
      <WorkbenchRail
        v-show="!isCompact || showMobileTree || (area === 'sites' && sitePanel === 'list' && !offlineNow)"
        :area="area" :compact="isCompact" :collapsed="railCollapsed" :display-name="me.displayName"
        :shortcut="searchShortcutLabel" :style="railStyle"
        @toggle="toggleSidebar" @navigate="activateArea" @search="openSearchDialog" @logout="logout"
      >
        <template #sync>
          <button v-if="shell" type="button" class="desktop-sync-status" :title="offlineNow ? '已离线，知识库编辑暂存本机' : '桌面端同步状态'" @click="conflictOpen = true; void refreshDesktopSync()">
            <UiIcon name="cloud" :size="16" /><span v-if="!railCollapsed">{{ offlineNow ? '离线' : '在线' }}</span>
            <span v-if="!railCollapsed">待同步 {{ pendingOps }}</span>
            <span v-if="conflictItems.length" class="desktop-sync-conflicts">{{ railCollapsed ? '!' : `冲突 ${conflictItems.length}` }}</span>
            <span v-if="currentRevoked" class="desktop-sync-conflicts">权限已撤销</span>
            <span v-else-if="leaseExpired" class="desktop-sync-conflicts">离线副本已过期</span>
          </button>
        </template>
        <div v-show="area === 'knowledge' && !railCollapsed" class="knowledge-navigation" @scroll.capture.passive="cancelTreeTouch">
          <div class="sidebar-section">
            <div class="workspace-switch-row">
              <div class="workspace-switch" @click.stop @keydown.esc="workspaceMenuOpen = false">
                <button class="workspace-switch-button" :aria-label="`切换工作空间：${workspace?.name ?? '选择空间'}`" :aria-expanded="workspaceMenuOpen" @click="workspaceMenuOpen = !workspaceMenuOpen">
                  <span class="workspace-switch-name">{{ workspace?.name ?? '选择空间' }}</span><span class="workspace-chevron" aria-hidden="true"><svg viewBox="0 0 16 16" fill="none"><path d="m4 6 4 4 4-4" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" /></svg></span>
                </button>
                <div v-if="workspaceMenuOpen" class="workspace-switch-menu" role="menu">
                  <button v-for="item in workspaces" :key="item.id" role="menuitem" :class="{ active: item.id === workspaceId }" @click="selectWorkspace(item.id)">{{ item.name }}</button>
                  <button v-if="isCompact" role="menuitem" @click="workspaceMenuOpen = false; browser.summary && browser.all ? browser.retry() : refreshTree()">
                    {{ browser.summary ? '刷新列表' : '刷新文件树' }}
                  </button>
                  <button v-if="isCompact && !browser.summary && navigationSelection" role="menuitem"
                    @click="workspaceMenuOpen = false; locateTreeSelection()">定位当前文件</button>
                  <button v-if="!offlineNow" role="menuitem" @click="workspaceMenuOpen = false; workspaceManager?.show(true)"><UiIcon name="add" :size="16" />新建知识库</button>
                </div>
              </div>
              <BrowseModeMenu @pointerdown="workspaceMenuOpen = false" :mode="browser.mode" @choose="browser.choose" />
              <button v-if="canManageFiles" type="button" class="icon-button space-options" title="编辑知识库" aria-label="编辑知识库" @click="workspaceManager?.show()"><UiIcon name="dots" /></button>
            </div>
          </div>
          <p v-if="unavailableReason" class="browse-notice" role="status">
            {{ unavailableReason }} {{ currentRevoked ? '请选择其他知识库。' : '请选择已缓存的知识库或重新连接。' }}
          </p>
          <p v-else-if="browser.notice && (!isCompact || showMobileTree)" class="browse-notice" role="status">{{ browser.notice }}</p>
          <div v-if="isCompact && showMobileTree && error && !unavailableReason" role="alert" class="status-banner error browse-error">
            <span>{{ error }}</span>
            <button v-if="failedOpen" class="text-button" type="button" @click="openNode(failedOpen)">重试打开</button>
            <button v-else class="text-button" type="button" @click="clearFeedback">关闭</button>
          </div>
          <div v-if="!unavailableReason" ref="fileSection" class="sidebar-section file-section" :class="{ 'summary-navigation': browser.summary, 'inline-summary': browser.summary && !summaryColumn }">
            <div class="section-heading">
              <button v-if="browser.summary && !summaryColumn && !isCompact && !offlineNow" class="scope-trigger" type="button"
                @click="browser.all ? browser.enter(null) : browser.showAll()">
                <UiIcon :name="browser.all ? 'folder' : 'layers'" :size="15" />{{ browser.all ? '根目录' : '全部文件' }}
              </button>
              <span v-else-if="!isCompact" class="section-label">{{ browser.summary ? '浏览范围' : '文件' }}</span>
              <div class="file-tools">
                <button v-if="!browser.summary && selected && !isCompact" class="icon-button" title="定位当前文件" aria-label="定位当前文件"
                  @click="locateTreeSelection"><UiIcon name="locate" :size="16" /></button>
                <button v-if="!isCompact" class="icon-button" :title="browser.summary ? '刷新列表' : '刷新文件树'" :aria-label="browser.summary ? '刷新列表' : '刷新文件树'" @click="browser.summary && browser.all ? browser.retry() : refreshTree()"><UiIcon name="reload" :size="15" /></button>
                <details v-if="canWrite" ref="resourceMenu" class="resource-menu">
                  <summary title="新建或上传" aria-label="新建或上传资源"><UiIcon name="add" /></summary>
                  <div class="resource-menu-items">
                    <span v-if="browser.summary && browser.all">操作前选择目标位置</span>
                    <span v-else class="resource-target" :title="parentLocation().path || '根目录'">位置 · {{ parentLocation().path || '根目录' }}</span>
                    <span>新建</span>
                    <button aria-label="新建 Markdown 文档" @click="openCreate('markdown')">Markdown 文档</button>
                    <button aria-label="新建 HTML 文档" @click="openCreate('html')">HTML 文档</button>
                    <span>上传</span>
                    <button aria-label="上传文档" @click="beginTextUpload()">上传文档</button>
                    <button aria-label="上传图片" @click="beginImageUpload(false)">上传图片</button>
                    <button v-if="canManageFiles" aria-label="上传文件或附件" @click="beginAssetUpload()">上传文件 / 附件</button>
                  </div>
                </details>
              </div>
            </div>
            <div v-if="canWrite">
              <input ref="textInput" type="file" accept=".md,.html,text/markdown,text/html" hidden @change="uploadText" />
              <input ref="imageInput" type="file" accept="image/png,image/jpeg,image/gif,image/webp" hidden @change="uploadImage" />
              <input ref="assetInput" type="file" accept=".md,.html,.png,.jpg,.jpeg,.gif,.webp,.pdf,.pptx,.mp4,.mp3,.m4a,.ppt,.doc,.xls,.docx,.xlsx,.odt,.ods,.odp,.rtf,.txt,.csv,.tsv,.json,.xml,.yaml,.yml,.log,.sql,.tex,.bmp,.avif,.tif,.tiff,.heic,.ico,.webm,.mov,.avi,.mkv,.flv,.wmv,.m4v,.wav,.ogg,.opus,.flac,.aac,.zip,.rar,.7z,.tar,.gz,.tgz,.psd,.ai,.sketch,.fig,.dwg,.bin" hidden @change="uploadAsset" />
            </div>
            <nav v-if="summaryColumn" class="summary-scopes" aria-label="浏览范围">
              <button v-if="!offlineNow" type="button" :aria-pressed="browser.all" @click="browser.showAll()">
                <UiIcon name="layers" :size="16" />全部文件
              </button>
              <button type="button" :aria-pressed="!browser.all && !browser.location" @click="browser.enter(null)">
                <UiIcon name="folder" :size="16" />根目录
              </button>
              <button v-for="row in browser.scopes" :key="row.id" :title="row.path" type="button"
                :aria-pressed="!browser.all && browser.location?.id === row.id" @click="browser.enter(row)">
                <UiIcon :name="row.kind === 0 ? 'folder' : 'file'" :size="16" /><span>{{ row.path }}</span>
              </button>
            </nav>
            <div id="summary-inline" ref="summaryInline" v-show="browser.summary && !summaryColumn" />
            <ElTree v-show="!browser.summary" ref="treeRef" empty-text="此处还没有文件" :key="treeKey" lazy node-key="id" :indent="isCompact ? 12 : 14" :load="loadNode" :props="{ label: 'name', isLeaf: 'isLeaf', class: treeLevelClass }"
              :default-expanded-keys="restoredExpandedKeys" :auto-expand-parent="false" :current-node-key="navigationSelection?.id"
              highlight-current :draggable="!isCompact" :allow-drag="allowTreeDrag" :allow-drop="allowTreeDrop" :expand-on-click-node="false"
              @node-click="openNode" @node-expand="row => expandedNodeIds.add(row.id)" @node-collapse="row => expandedNodeIds.delete(row.id)"
              @node-contextmenu="openTreeMenu" @node-drop="dropTreeNode">
              <template #empty>
                <div v-if="treeFailure" class="tree-retry" role="alert">
                  {{ treeFailure }} <button class="text-button" @click="refreshTree()">重试</button>
                </div>
                <span v-else>此处还没有文件</span>
              </template>
              <template #default="{ data }">
                <span class="tree-item" tabindex="0" @keydown="openTreeKeyboardMenu($event, data)" @touchstart.passive="startTreeTouch($event, data)" @touchend="cancelTreeTouch" @touchcancel="cancelTreeTouch" @touchmove="cancelTreeTouch">
                  <UiIcon :name="data.kind === 0 ? 'folder' : data.kind === 3 ? 'image' : data.kind === 2 ? 'code' : 'file'" :size="16" />
                  <span class="tree-name" :title="data.path">{{ data.name }}</span>
                  <button v-if="isCompact" type="button" class="tree-more-button" :aria-label="`更多操作：${data.name}`" title="更多操作" @touchstart.stop @touchend.stop @click.stop="openSheetNode(data)"><UiIcon name="dots" /></button>
                </span>
              </template>
            </ElTree>
          </div>
        </div>
        <section v-if="area === 'sites' && !offlineNow" class="site-sidebar" v-show="!railCollapsed" aria-label="站点列表">
          <SiteNavigation :sites="sites" :selected-id="siteId" :loading="sitesLoading" :error="siteError"
            @create="siteManager?.show()" @select="selectSite" @retry="loadSites" />
        </section>
        <div v-show="!railCollapsed && ((area === 'tasks' && !offlineNow) || area === 'settings')" id="module-navigation" />
      </WorkbenchRail>
      <div
        v-if="railResizable"
        class="sidebar-resizer"
        :class="{ 'is-resizing': activeSidebarResize.resizing.value }"
        role="separator"
        aria-orientation="vertical"
        :aria-label="area === 'tasks' ? '调整项目树宽度' : '调整文件面板宽度'"
        :aria-valuenow="activeSidebarResize.width.value"
        :aria-valuemin="activeSidebarResize.minWidth"
        :aria-valuemax="activeSidebarResize.maxWidth.value"
        tabindex="0"
        @pointerdown="activeSidebarResize.onPointerDown"
        @dblclick="activeSidebarResize.reset"
        @keydown="activeSidebarResize.onKeyDown"
      />

      <Teleport v-if="summaryInline" :to="summaryInline" :disabled="summaryColumn">
        <SummaryBrowser v-show="area === 'knowledge' && browser.summary && !railCollapsed"
          :visible="area === 'knowledge' && browser.summary && !railCollapsed && (!isCompact || showMobileTree)"
          :browser="browser" :column="summaryColumn" :compact="isCompact" :selected="navigationSelection?.id" :offline="offlineNow"
          :pending="pendingOps > 0" :can-manage="canWrite" :has-row-menu="hasNodeActions" @open="openNode" @menu="showNodeActions" />
      </Teleport>

      <main v-show="area === 'knowledge'" class="content-pane" :class="{ 'mobile-hidden': currentPanel === 'tree', 'preview-fullscreen': previewFullscreen }">
        <div v-if="railCollapsed && !selected" class="document-header">
          <h1 class="document-name">{{ workspace?.name ?? '知识库' }}</h1>
          <BrowseModeMenu :mode="browser.mode" @choose="browser.choose" />
        </div>
        <div v-if="selected && !fileIsText" class="document-header">
          <h1 class="document-name" :title="selected.path">{{ selected.path }}</h1>
          <div class="document-actions">
            <BrowseModeMenu v-if="railCollapsed" :mode="browser.mode" @choose="browser.choose" />
            <button v-if="selected.kind !== 0 && !fileIsText" type="button" class="toolbar-icon-button document-icon-button" aria-label="版本历史" :title="currentRevisionNumber !== null ? `版本历史 (v${currentRevisionNumber})` : '版本历史'" @click="openHistory()"><UiIcon name="history" :size="16" /></button>
            <button v-if="selected.kind !== 0 && !selected.previewOnly" type="button" class="toolbar-icon-button document-icon-button" aria-label="下载" title="下载" @click="downloadSelected"><UiIcon name="download" :size="16" /></button>
            <button v-if="canShare" type="button" class="toolbar-icon-button document-icon-button" aria-label="分享" title="分享" @click="openFileShare(selected)"><UiIcon name="share" :size="16" /></button>
            <button v-if="canManageFiles && canEditAssetMetadata(selected.kind)" type="button" class="secondary-button" @click="editMetadata">编辑信息</button>
            <button v-if="canWrite && selected.kind === 3" class="secondary-button" @click="beginImageUpload(true)">替换图片</button>
            <button v-if="selected.kind === 3" class="secondary-button" @click="copyImagePath">复制图片路径</button>
          </div>
        </div>
        <DocumentToolbar
          v-if="selected && fileIsText && !isCompact && !previewFullscreen"
          v-model:panel="currentPanel" v-model:theme="previewTheme" v-model:wide="previewWide" v-model:discussion="showDiscussion"
          :node="selected" :workspace-name="workspace?.name ?? '知识库'" :can-share="canShare"
          :can-write="canWrite" :offline="offlineNow" :can-create-task="canCreateFromDocument(selected)" :busy="busy" :dirty="dirty"
          :high-risk="fileIndex?.securityScan?.riskLevel === 'high'" :historical="!!viewedRevision && !viewedRevision.isCurrent"
          :history-open="historyOpen" :revision="currentRevisionNumber" :preview="previewFrame"
          @history="openHistory()" @share="openFileShare(selected)" @save="saveSource" @reload="reloadSource"
          @download="downloadSelected" @task="createFromDocument(selected)" @fullscreen="previewFullscreen = true"
        >
          <template #browse>
            <button v-if="!shell && selected.kind === 1 && !selected.previewOnly && canWrite" class="toolbar-more-item" @click="vaultNote = selected.id">
              <UiIcon name="lock" />关联机密
            </button>
            <BrowseModeMenu v-if="railCollapsed" inline :mode="browser.mode" @choose="browser.choose" />
          </template>
          <template #details>
            <div class="index-status">
              {{ fileIndex?.textIndexed ? '正文已索引' : '正文等待索引' }} ·
              {{ fileIndex?.generationState === 'complete' ? '摘要已生成' : fileIndex?.generationState === 'retrying' ? '生成失败，正在重试' : fileIndex?.generationState === 'empty' ? '无可摘要文本' : '等待摘要生成' }}
            </div>
            <div class="index-details">
              <section v-if="fileIndex?.securityScan?.riskLevel === 'high'" class="index-detail-group security-scan-alert" aria-label="安全扫描">
                <h2>安全扫描 <span class="security-risk-badge high">高危</span></h2>
                <p v-if="fileIndex.securityScan.categories.length"><strong>风险类型</strong><span>{{ fileIndex.securityScan.categories.map(securityCategoryLabel).join('、') }}</span></p>
                <ul v-if="fileIndex.securityScan.findings.length" class="security-finding-list">
                  <li v-for="(finding, idx) in fileIndex.securityScan.findings" :key="idx">
                    <div class="security-finding-head">
                      <span class="security-finding-cat">{{ securityCategoryLabel(finding.category) }}</span>
                      <span class="security-finding-src">{{ securitySourceLabel(finding.source) }}</span>
                      <span>{{ finding.reason }}</span>
                    </div>
                    <code v-if="finding.evidence" class="security-finding-evidence">{{ finding.evidence }}</code>
                  </li>
                </ul>
              </section>
              <section class="index-detail-group" aria-label="自动信息">
                <h2>自动信息</h2>
                <p><strong>摘要</strong><span>{{ fileIndex?.summary || '暂无自动摘要' }}</span></p>
                <div class="index-detail-tags"><strong>标签</strong><div v-if="fileIndex?.tags.length" class="index-tag-list"><button v-for="tag in fileIndex.tags" :key="tag" type="button" class="index-tag" :class="{ 'high-risk': isHighRiskTag(tag) }" :title="`搜索标签：${tag}`" @click="searchByTag(tag)">{{ tag }}</button></div><span v-else>暂无自动标签</span></div>
              </section>
              <section class="index-detail-group" aria-label="人工信息">
                <h2>人工信息</h2>
                <p><strong>简介</strong><span>{{ selected.description || '暂无人工简介' }}</span></p>
                <div class="index-detail-tags"><strong>标签</strong><div v-if="selected.tags.length" class="index-tag-list"><button v-for="tag in selected.tags" :key="tag" type="button" class="index-tag" :title="`搜索标签：${tag}`" @click="searchByTag(tag)">{{ tag }}</button></div><span v-else>暂无人工标签</span></div>
                <a v-if="canManageFiles" href="#" class="index-edit-link" @click.prevent="editMetadata">编辑人工信息</a>
              </section>
              <p v-if="indexError" class="form-error" role="alert">{{ indexError }}</p>
            </div>
          </template>
        </DocumentToolbar>
        <button v-if="previewFullscreen" type="button" :class="isCompact ? 'mobile-fullscreen-exit' : 'focus-exit'"
          aria-label="退出全屏" title="退出专注阅读 (Esc)" @click="previewFullscreen = false">
          <UiIcon name="exit" /><span v-if="isCompact">退出全屏</span>
        </button>
        <div v-if="selected && viewedRevision && !viewedRevision.isCurrent" class="history-snapshot-banner" role="status">
          <div class="history-snapshot-copy">
            <span class="history-snapshot-pill">只读历史快照</span>
            <span>
              正在查看 <strong>v{{ viewedRevision.revisionNumber }}</strong> ·
              {{ formatTimestamp(viewedRevision.createdAt) }} ·
              {{ viewedRevision.authorDisplayName }}
              <template v-if="viewedRevision.note">（{{ viewedRevision.note }}）</template>
            </span>
          </div>
          <div class="history-snapshot-actions">
            <button v-if="!historyOffline" type="button" class="secondary-button" @click="openHistory(viewedRevision.id)">打开对比</button>
            <button v-if="selected.kind !== 0 && !selected.previewOnly && !historyOffline" type="button" class="secondary-button" @click="downloadRevision(viewedRevision)">下载此版本</button>
            <button v-if="canWrite" type="button" class="secondary-button" :disabled="busy || historyOffline" :title="historyOffline ? '离线模式不可另存副本，请联网后重试' : undefined" @click="duplicateViewedRevision">另存为副本</button>
            <button v-if="canWrite" type="button" class="primary-button" :disabled="busy || historyOffline" :title="historyOffline ? '离线模式不可恢复，请联网后重试' : undefined" @click="restoreViewedRevision">恢复至此版本</button>
            <button type="button" class="secondary-button" @click="exitHistoricalInspection">返回当前版本</button>
          </div>
        </div>
        <div v-if="isCompact && !showMobileTree && !unavailableReason && browser.notice" class="status-banner warning" role="status">{{ browser.notice }}</div>
        <div v-if="error" class="status-banner error" role="alert">{{ error }}</div>
        <div v-if="message" class="status-banner success" role="status">{{ message }}</div>
        <div v-if="!selected" class="empty-state knowledge-welcome">
          <UiIcon name="knowledge" :size="32" />
          <h2>{{ workspace?.name ?? '知识库' }}</h2>
          <p v-if="unavailableReason">{{ unavailableReason }}
            <template v-if="currentRevoked">请选择其他知识库。如有本地草稿，可在同步状态中导出。</template>
            <template v-else-if="leaseExpired">联网校验后即可恢复离线访问。</template>
            <template v-else>联网后可在「离线范围」选择要缓存的知识库。</template>
          </p>
          <p v-else>选择一篇文档阅读，或开始记录新的想法。</p>
          <div class="welcome-actions">
            <button v-if="canWrite" type="button" class="primary-button" @click="openCreate('markdown')"><UiIcon name="add" :size="16" />新建文档</button>
            <button type="button" class="secondary-button" @click="openSearchDialog"><UiIcon name="search" :size="16" />搜索</button>
          </div>
        </div>
        <div v-else-if="fileIsText" class="document-content" :class="{ 'split-view': currentPanel === 'split' }">
          <div v-if="!selected.previewOnly" v-show="currentPanel === 'source' || currentPanel === 'split'" class="editor-area">
            <SourceEditor
              :key="selected.id + ':' + (viewedRevision?.id ?? 'head')"
              ref="sourceEditor"
              :model-value="viewedRevision && !viewedRevision.isCurrent ? viewedRevisionText : source"
              :language="selected.kind === 1 ? 'markdown' : 'html'"
              :readonly="!canWrite || !!(viewedRevision && !viewedRevision.isCurrent)"
              :compact="isCompact"
              :line-wrapping="isCompact || selected.kind === 1"
              @update:model-value="value => { if (!viewedRevision || viewedRevision.isCurrent) source = value }"
              @scroll="ratio => syncScroll('source', ratio)"
            />
          </div>
          <div
            v-show="selected.previewOnly || currentPanel === 'preview' || currentPanel === 'split'"
            class="preview-area"
            :class="{ 'is-interactive-html': selected.kind === 2 && effectiveHtmlMode === 'interactive' }"
          >
            <div v-if="selected.kind === 2" class="html-preview-bar">
              <div class="html-mode-switch" role="tablist" aria-label="HTML 预览视图">
                <button
                  type="button"
                  role="tab"
                  class="html-mode-tab"
                  :class="{ active: effectiveHtmlMode === 'interactive' }"
                  :aria-selected="effectiveHtmlMode === 'interactive'"
                  :disabled="!htmlInteractiveAllowed || htmlPreviewMetaBusy"
                  @click="setHtmlPreviewMode('interactive')"
                >
                  交互预览
                </button>
                <button
                  type="button"
                  role="tab"
                  class="html-mode-tab"
                  :class="{ active: effectiveHtmlMode === 'annotated' }"
                  :aria-selected="effectiveHtmlMode === 'annotated'"
                  @click="setHtmlPreviewMode('annotated')"
                >
                  文档批注视图
                </button>
              </div>
              <div
                v-if="htmlStatusBanner"
                class="html-preview-status"
                :class="`is-${htmlStatusBanner.tone}`"
                role="status"
              >
                <span>{{ htmlStatusBanner.text }}</span>
                <button
                  v-if="htmlStatusBanner.canRefresh"
                  type="button"
                  class="secondary-button html-status-refresh"
                  :disabled="htmlPreviewMetaBusy"
                  @click="loadHtmlPreviewMeta({ force: true })"
                >
                  {{ htmlPreviewMetaBusy ? '检查中…' : '刷新状态' }}
                </button>
              </div>
            </div>
            <p v-if="selected.previewOnly || dirty" class="preview-note" role="status">
              {{ selected.previewOnly ? '受限资料 · 仅在线预览' : viewedRevision && !viewedRevision.isCurrent ? `预览展示历史快照 v${viewedRevision.revisionNumber}（只读）。` : '预览展示已保存版本；源码更新后请先保存。' }}
            </p>
            <HtmlInteractivePreview
              v-if="selected.kind === 2 && effectiveHtmlMode === 'interactive' && htmlPreviewMeta"
              :workspace-id="workspaceId"
              :node-id="selected.id"
              :revision-id="activeHtmlRevisionId"
              :meta="htmlPreviewMeta"
              :theme="previewTheme"
              :fullscreen="previewFullscreen"
              @fallback-to-annotated="onHtmlInteractiveFallback"
              @error="msg => { htmlPreviewMetaError = msg }"
            />
            <iframe
              v-else
              :key="isDesktopShell() ? desktopPreviewHtml : selectedPreview"
              ref="previewFrame"
              :src="isDesktopShell() ? undefined : selectedPreview"
              :srcdoc="isDesktopShell() ? desktopPreviewHtml : undefined"
              title="文档预览"
              :sandbox="PREVIEW_SANDBOX"
              @load="onPreviewLoad"
            />
          </div>
        </div>
        <div v-else-if="selected.kind === 3" class="image-area">
          <img v-if="selectedImage" :src="selectedImage" :alt="selected.name" @error="onImageError" />
          <p v-else class="form-hint">图片暂时无法加载：该空间未固定为离线空间，或本机缓存缺少这张图片。</p>
        </div>
        <div v-else-if="selected.kind === 4" class="empty-state asset-detail-card" style="text-align: left; max-width: 720px;">
          <p class="eyebrow">只读资源</p>
          <h2>{{ selected.name }}</h2>
          <p class="asset-detail-meta">版本 {{ fileTag || '—' }} · {{ assetExtension.toUpperCase() }}</p>
          <p v-if="selected.description" class="asset-detail-desc">{{ selected.description }}</p>
          <p v-if="selected.tags.length" class="asset-detail-tags">标签：{{ selected.tags.join('、') }}</p>
          <p v-if="selected.previewOnly && assetIsAttachment">该受限附件暂不支持在线预览。</p>
          <template v-else-if="assetIsAttachment">
            <p>仅可下载，不提供在线查看。</p>
            <p v-if="assetIsArchivedOrDesign" style="color: #8a1f1f;">未做安全扫描，请确认来源。</p>
            <p class="asset-detail-hint">单个附件不超过 100 MiB。</p>
          </template>
          <template v-else-if="assetIsViewableDocument">
            <div class="asset-detail-actions">
              <button type="button" class="primary-button" @click="openViewer">打开 PDF 查看器 ↗</button>
            </div>
          </template>
          <template v-else-if="assetIsMedia">
            <template v-if="!mediaFailed">
              <video v-if="assetExtension === 'mp4'" class="asset-media-player" :src="selectedMediaUrl" controls :controlslist="selected.previewOnly ? 'nodownload' : undefined" playsinline preload="metadata" style="max-width: 100%;" @error="mediaFailed = true"></video>
              <audio v-else class="asset-media-player asset-audio-player" :src="selectedMediaUrl" controls :controlslist="selected.previewOnly ? 'nodownload' : undefined" preload="metadata" @error="mediaFailed = true"></audio>
              <p v-if="!selected.previewOnly" class="asset-detail-hint">若编码不受支持，请下载原文件。</p>
            </template>
            <p v-else-if="selected.previewOnly" class="form-hint">当前浏览器无法播放此受限媒体。</p>
            <template v-else>
              <p class="status-banner error" role="alert">当前浏览器无法播放该媒体文件，已降级为下载。</p>
              <p class="asset-detail-hint">可下载原文件后用本地播放器打开，或检查文件编码。</p>
            </template>
          </template>
          <p v-if="!selected.previewOnly" class="asset-download-row"><button v-if="shell" type="button" class="asset-download-link" @click="downloadSelectedAsset">下载原文件</button><a v-else class="asset-download-link" :href="selectedAssetUrl" :download="selected.name" rel="noopener noreferrer">下载原文件</a></p>
        </div>
        <div v-else class="empty-state"><p>选择一个文档或图片。</p></div>
        <MobileEditorToolbar
          v-if="isCompact && selected && !selected.previewOnly && fileIsText && currentPanel === 'source' && canWrite && !(viewedRevision && !viewedRevision.isCurrent)"
          :language="selected.kind === 1 ? 'markdown' : 'html'"
          :disabled="busy"
          @action="runMobileEditorAction"
        />
        <VaultPanel v-if="!shell && area === 'knowledge' && vaultNote && vaultNote === selected?.id && canWrite && selected.kind === 1"
          :key="vaultNote" :note-id="vaultNote" @close="vaultNote = ''" />
        <div v-if="showDiscussion && fileIsText" class="discussion-drawer">
          <DiscussionPanel :key="selected?.id" ref="discussionPanel" :workspace-id="workspaceId" :node-id="selected?.id ?? ''"
            :revision="discussionRevision" :compact="isCompact" :can-moderate="canModerate"
            :offline="discussionOffline" :readonly="!!(viewedRevision && !viewedRevision.isCurrent)"
            :interactive-html-mode="selected?.kind === 2 && effectiveHtmlMode === 'interactive'"
            :viewed-revision-id="viewedRevision && !viewedRevision.isCurrent ? viewedRevision.id : null"
            :viewed-revision-number="viewedRevision && !viewedRevision.isCurrent ? viewedRevision.revisionNumber : null"
            :pending-selection="pendingSelection"
            :active-thread-id="activeThreadId" @changed="refreshDiscussionHighlights"
            @clear-selection="pendingSelection = null" @activate="onActivateDiscussionThread"
            @jump-to-current="jumpToCurrentWithThread"
            @request-annotated-view="onRequestAnnotatedView"
            @close="showDiscussion = false" />
        </div>
      </main>
      <main v-if="offlineNow && (area === 'tasks' || area === 'sites')" class="content-pane">
        <div class="empty-state knowledge-welcome">
          <UiIcon :name="area === 'tasks' ? 'tasks' : 'sites'" :size="36" />
          <h2>{{ area === 'tasks' ? '任务需要联网' : '站点需要联网' }}</h2>
          <p role="status">{{ area === 'tasks' ? '任务需要连接 Cairn 服务端。' : '站点预览、发布和设置需要连接 Cairn 服务端。' }}</p>
        </div>
      </main>
      <TasksWorkspaceView v-if="area === 'tasks'" v-show="!offlineNow" :me="me" :offline="offlineNow"
        @mobile-actions-ready="element => taskMobileActions = element" />
      <main v-if="area === 'sites' && !offlineNow" class="content-pane site-pane" :class="{ 'mobile-hidden': sitePanel === 'list' }">
        <SiteWorkspace v-if="selectedSite && selectedSite.id === route.params.siteId && (!isCompact || sitePanel === 'preview')" ref="siteWorkspace"
          :key="selectedSite.id" :site="selectedSite" :page-path="sitePagePath" :reloading="sitesLoading"
          :refresh-version="siteRefreshVersion" :reload-sites="loadSites"
          @create="siteManager?.show()" @manage="tab => siteManager?.openFor(siteId, tab)" @project="openSiteProject"
          @reload="loadSites" />
        <div v-else-if="siteError" class="empty-state">
          <p role="alert">{{ siteError }}</p><button type="button" class="secondary-button" @click="loadSites">重试</button>
        </div>
        <div v-else-if="sitesLoading" class="empty-state" role="status">正在加载站点…</div>
        <div v-else class="empty-state knowledge-welcome">
          <UiIcon name="sites" :size="36" />
          <h2>{{ sites.length ? '选择一个站点' : '还没有站点' }}</h2>
          <p>{{ sites.length ? '查看发布记录、预览和访问范围。' : '创建站点后，上传 HTML 或 ZIP 即可发布。' }}</p>
          <div class="welcome-actions">
            <button type="button" class="primary-button" @click="siteManager?.show()"><UiIcon name="add" :size="16" />新建站点</button>
          </div>
        </div>
      </main>
      <PersonalSettings v-if="area === 'settings'" :rail-collapsed="railCollapsed" @logout="emit('logout')" />
    </div>

    <MobileTabBar v-if="isCompact" :active="area"
      :hidden="keyboardOpen || previewFullscreen || (area === 'knowledge' && currentPanel === 'source' && !!selected && fileIsText)"
      @navigate="mobileNavigate" />

    <div v-if="contextMenu" class="tree-context-backdrop" @click="closeTreeMenu()" @contextmenu.prevent="closeTreeMenu()"></div>
    <div v-if="contextMenu" ref="contextMenuElement" class="tree-context-menu" role="menu" tabindex="-1" @keydown="onTreeMenuKeydown" :style="{ left: `${contextMenu.x}px`, top: `${contextMenu.y}px` }">
      <template v-if="canWrite && canHaveChildNodes(contextMenu.node.kind)">
        <div class="tree-context-group" role="group" aria-label="添加子页面">
          <span class="tree-context-heading" aria-hidden="true">添加子页面</span>
          <button role="menuitem" @click="openCreate('markdown', contextMenu.node)">Markdown 文档</button>
          <button role="menuitem" @click="openCreate('html', contextMenu.node)">HTML 文档</button>
        </div>
        <div class="tree-context-group" role="group" aria-label="上传到此页面">
          <span class="tree-context-heading" aria-hidden="true">上传到此页面</span>
          <button role="menuitem" @click="beginTextUpload(contextMenu.node)">上传文档</button>
          <button role="menuitem" @click="beginImageUpload(false, contextMenu.node)">上传图片</button>
          <button v-if="canManageFiles" role="menuitem" @click="beginAssetUpload(contextMenu.node)">上传文件 / 附件</button>
        </div>
        <span class="tree-context-divider" role="separator"></span>
      </template>
      <button v-if="canShare" role="menuitem" @click="openFileShare(contextMenu.node)">分享…</button>
      <button v-if="canCreateFromDocument(contextMenu.node)" role="menuitem" @click="createFromDocument(contextMenu.node)">从文档建任务</button>
      <button v-if="contextMenu.node.kind !== 0 && !contextMenu.node.previewOnly" role="menuitem" @click="downloadNode(contextMenu.node)">下载</button>
      <button v-if="canManageFiles" role="menuitem" @click="runSheetMoveNode">移动到…</button>
      <button v-if="canManageFiles" role="menuitem" @click="openRename(contextMenu.node)">重命名</button>
      <button v-if="canManageFiles" role="menuitem" class="danger" @click="removeNode(contextMenu.node)">删除</button>
    </div>

    <FileShareDialog ref="fileShareDialog" />
    <LinkAuditDialog ref="linkAuditDialog" @open-node="openAuditedNode" />
    <TaskFormDialog v-if="taskDocument" mode="create" scope="all" :me-id="me.id" :projects="[]" :source="taskDocument"
      @close="taskDocument = null" @saved="taskSavedFromDocument" />

    <ElDialog v-model="conflictOpen" title="桌面同步与冲突" width="min(94vw, 760px)"
      :fullscreen="isCompact" :class="{ 'mobile-fullscreen-dialog': isCompact }">
      <p class="form-hint">离线读取使用本机缓存；离线保存先写入本机队列，联网后自动写回。冲突需要你选择保留哪一侧。</p>
      <div class="desktop-sync-row">
        <span>{{ offlineNow ? '离线' : '在线' }} · 待同步 {{ pendingOps }} 项 · 未解决冲突 {{ conflictItems.length }} 项</span>
        <button type="button" class="secondary-button" :disabled="syncBusy || resolvingConflict" @click="syncWorkspaceNow">
          {{ syncBusy ? '同步中…' : '立即同步' }}
        </button>
      </div>
      <section class="desktop-offline-scope" aria-label="离线范围">
        <h3>离线范围</h3>
        <p class="form-hint">勾选的空间会把正文缓存到本机，断网时仍可阅读与编辑；未勾选的空间只能在线访问，代理与内嵌资源也不会使用本地缓存。</p>
        <ul class="offline-scope-list">
          <li v-for="item in syncStatusList" :key="item.id">
            <label>
              <input type="checkbox" :checked="offlineScope.includes(item.id)"
                @change="toggleOfflineScope(item.id, ($event.target as HTMLInputElement).checked)" />
              <span>{{ item.name }}</span>
            </label>
            <span class="offline-scope-actions">
              <small v-if="item.localState === 'revoked'" class="offline-scope-warning">权限已撤销，本地副本仅供导出</small>
              <small v-else-if="item.syncMode !== 'none' && !item.offlineAvailable && item.lastVerifiedAt" class="offline-scope-warning">离线副本已过期，请联网校验</small>
              <small v-else-if="item.pendingOps" class="offline-scope-pending">待同步 {{ item.pendingOps }} 项</small>
              <button v-if="item.localState === 'revoked'" type="button" class="secondary-button"
                :disabled="scopeBusy" @click="exportDrafts(item)">导出本地草稿</button>
            </span>
          </li>
          <li v-if="!syncStatusList.length" class="form-hint">尚未同步任何空间。</li>
        </ul>
        <div class="dialog-actions">
          <button type="button" class="secondary-button" :disabled="scopeBusy || !scopeDirty" @click="saveOfflineScope">
            {{ scopeBusy ? '保存中…' : '保存离线范围' }}
          </button>
        </div>
      </section>
      <p v-if="unavailableReason" class="form-hint">{{ unavailableReason }}</p>
      <p v-else-if="!conflictItems.length" class="form-hint">当前没有未解决的冲突。</p>
      <ul v-else class="conflict-list">
        <li v-for="item in conflictItems" :key="item.id">
          <div class="conflict-head">
            <strong>{{ item.fileName || '未命名文件' }}</strong>
            <span>{{ conflictLabel(item.kind) }}</span>
          </div>
          <p class="form-hint">
            基线：{{ item.baseRevisionId ? item.baseRevisionId.slice(0, 8) : '无' }} ·
            本地：{{ item.localSha256 ? item.localSha256.slice(0, 8) : '无' }} ·
            服务器：{{ item.serverRevisionId ? item.serverRevisionId.slice(0, 8) : '无' }}
          </p>
          <label class="conflict-target-name">
            <span>目标文件名（另存副本 / 同名冲突改名）</span>
            <input v-model="conflictNameDrafts[item.id]" maxlength="200"
              :aria-label="`冲突 ${item.nodeId} 的目标文件名`" />
          </label>
          <fieldset class="conflict-actions" :disabled="resolvingConflict || syncBusy" aria-label="处理冲突">
            <button type="button" class="primary-button" @click="openDesktopConflictDiff(item)">对比内容差异</button>
            <button type="button" class="secondary-button" @click="applyConflict(item, 'keep_server')">保留服务器版本</button>
            <button type="button" class="secondary-button"
              @click="applyConflict(item, 'keep_local', item.fileName, conflictNameDrafts[item.id])">覆盖为本地版本</button>
            <button type="button" class="secondary-button"
              @click="openDesktopConflictDiff(item)">另存为副本…</button>
          </fieldset>
        </li>
      </ul>
    </ElDialog>
    <ElDialog v-model="createOpen" title="新建文档" width="min(92vw, 420px)"
      :fullscreen="isCompact" :class="{ 'mobile-fullscreen-dialog': isCompact }">
      <form @submit.prevent="createResource">
        <p class="form-hint resource-target">位置 · {{ actionParentLocation().path || '根目录' }}</p>
        <label for="new-name">名称</label><input id="new-name" v-model="createName" autofocus required />
        <div class="dialog-actions"><button type="button" class="secondary-button" @click="createOpen = false">取消</button><button type="submit" class="primary-button" :disabled="busy">创建</button></div></form>
    </ElDialog>
    <ElDialog v-model="metadataOpen" title="人工信息" width="min(92vw, 480px)"
      :fullscreen="isCompact" :class="{ 'mobile-fullscreen-dialog': isCompact }">
      <form @submit.prevent="saveMetadata"><label for="metadata-description">简介</label><textarea id="metadata-description" v-model="metadataDescription" rows="4" maxlength="1000" />
        <label for="metadata-tags">标签</label><input id="metadata-tags" v-model="metadataTags" placeholder="用逗号分隔" />
        <div class="dialog-actions"><button type="button" class="secondary-button" @click="metadataOpen = false">取消</button><button type="submit" class="primary-button" :disabled="busy">保存</button></div></form>
    </ElDialog>
    <ElDialog v-model="moveOpen" title="重命名" width="min(92vw, 480px)"
      :fullscreen="isCompact" :class="{ 'mobile-fullscreen-dialog': isCompact }">
      <form @submit.prevent="renameNode">
        <label for="move-name">名称</label><input id="move-name" v-model="moveName" required />
        <p class="form-hint">重命名可能影响文档中的相对链接。</p>
        <p v-if="error" class="form-error" role="alert">{{ error }}</p>
        <div class="dialog-actions"><button type="button" class="secondary-button" @click="moveOpen = false">取消</button><button type="submit" class="primary-button" :disabled="busy">保存名称</button></div>
      </form>
    </ElDialog>
    <GlobalSearchDialog
      :open="searchOpen"
      :initial-query="searchQuery"
      :initial-tag="searchTag"
      :initial-type="searchType"
      :compact="isCompact"
      @update:open="onSearchDialogOpenChange"
      @update:query="searchQuery = $event"
      @select="openHit"
    />

    <BottomSheet :open="mobileSheet === 'account'" title="账户与更多" @close="closeMobileSheet">
      <div class="mobile-actions">
        <RouterLink class="mobile-action" :to="{ name: 'settings' }" @click="closeMobileSheet">
          {{ me.displayName }}
        </RouterLink>
        <button
          v-if="shell"
          type="button"
          class="mobile-action"
          @click="closeMobileSheet(); conflictOpen = true; void refreshDesktopSync()"
        >
          同步状态：{{ offlineNow ? '离线' : '在线' }} · 待同步 {{ pendingOps }}<template v-if="conflictItems.length"> · 冲突 {{ conflictItems.length }}</template><template v-if="currentRevoked"> · 权限已撤销</template><template v-else-if="leaseExpired"> · 离线副本已过期</template>
        </button>
        <button type="button" class="mobile-action danger" @click="runAccountLogout">退出登录</button>
      </div>
    </BottomSheet>

    <MobileDocActionsSheet
      :open="mobileSheet === 'document'"
      :can-create-task="canCreateFromDocument(selected)"
      @create-task="createFromDocument(selected)"
      :selected="selected"
      :file-is-text="fileIsText"
      :can-write="canWrite"
      :offline="offlineNow"
      :can-share="canShare"
      :can-edit-metadata="canEditAssetMetadata(selected?.kind)"
      :file-index="fileIndex"
      :index-error="indexError"
      :current-revision-number="currentRevisionNumber"
      :preview-theme="previewTheme"
      :open-thread-count="openThreadCount"
      :is-historical="!!(viewedRevision && !viewedRevision.isCurrent)"
      @close="closeMobileSheet"
      @toggle-theme="runDocumentToggleTheme"
      @fullscreen="runDocumentFullscreen"
      @open-discussion="runDocumentDiscussion"
      @history="runDocumentHistory"
      @reload="runDocumentReload"
      @edit-metadata="runDocumentEditMetadata"
      @search-tag="runDocumentSearchTag"
      @download="runDocumentDownload"
      @share="runDocumentShare"
      @replace-image="runDocumentReplaceImage"
      @copy-image-path="runDocumentCopyImagePath"
      @rename="runDocumentRename"
      @remove="runDocumentRemove"
    >
      <template #browse>
        <button v-if="!shell && selected?.kind === 1 && !selected.previewOnly && canWrite" class="mobile-action"
          @click="vaultNote = selected.id; closeMobileSheet()">关联机密</button>
        <BrowseModeMenu inline :mode="browser.mode" @choose="mode => { browser.choose(mode); closeMobileSheet() }" />
      </template>
    </MobileDocActionsSheet>

    <BottomSheet :open="mobileSheet === 'node'" :title="sheetNode?.name ?? '文件操作'" :description="sheetNode?.path" @close="closeMobileSheet">
      <div class="mobile-actions">
        <button type="button" class="mobile-action" @click="runSheetOpenNode">打开</button>
        <button v-if="canCreateFromDocument(sheetNode)" type="button" class="mobile-action" @click="createFromDocument(sheetNode)">从文档建任务</button>
        <button v-if="sheetNode && sheetNode.kind !== 0 && !sheetNode.previewOnly" type="button" class="mobile-action" @click="runSheetDownloadNode">下载文件</button>
        <button v-if="canShare" type="button" class="mobile-action" @click="runSheetShareNode">分享…</button>
        <template v-if="canWrite && sheetNode && canHaveChildNodes(sheetNode.kind)">
          <button type="button" class="mobile-action" @click="runSheetCreateChild('markdown')">新建 Markdown 子文档</button>
          <button type="button" class="mobile-action" @click="runSheetCreateChild('html')">新建 HTML 子文档</button>
          <button type="button" class="mobile-action" @click="runSheetUploadText">上传文档到此页面</button>
          <button type="button" class="mobile-action" @click="runSheetUploadImage">上传图片到此页面</button>
          <button v-if="canManageFiles" type="button" class="mobile-action" @click="runSheetUploadAsset">上传文件 / 附件到此页面</button>
        </template>
        <template v-if="canManageFiles && sheetNode">
          <button type="button" class="mobile-action" @click="runSheetMoveNode">移动到文件夹…</button>
          <button type="button" class="mobile-action" :disabled="!canMoveSheetUp || busy" @click="reorderSheetNode('up')">上移</button>
          <button type="button" class="mobile-action" :disabled="!canMoveSheetDown || busy" @click="reorderSheetNode('down')">下移</button>
        </template>
        <button v-if="canManageFiles" type="button" class="mobile-action" @click="runSheetRenameNode">重命名</button>
        <button v-if="canManageFiles" type="button" class="mobile-action danger" @click="runSheetRemoveNode">删除</button>
      </div>
    </BottomSheet>

    <MobileMoveSheet
      :levels="fileLevels"
      :open="mobileSheet === 'move' || mobileSheet === 'destination'"
      :choose-destination="mobileSheet === 'destination'"
      :workspace-id="workspaceId"
      :root-id="rootId"
      :workspace-name="workspace?.name ?? '工作区'"
      :moving-node="moveTargetNode"
      :busy="busy"
      @close="closeMobileSheet"
      @select="confirmMobileMove"
    />

    <BottomSheet :open="mobileSheet === 'site' && !!selectedSite" :title="selectedSite?.title ?? '站点'"
      :description="selectedSite ? (selectedSite.currentReleaseId ? '已发布' : '未发布') + ' · ' + siteAccess(selectedSite).label : ''"
      @close="closeMobileSheet">
      <div class="mobile-actions">
        <button type="button" class="mobile-action" @click="runSiteManage()">管理站点</button>
        <button v-if="selectedSite?.currentReleaseId" type="button" class="mobile-action" @click="runSiteOpen">打开当前发布</button>
        <button v-if="selectedSite?.currentReleaseId" type="button" class="mobile-action" @click="runSiteRefresh">刷新发布记录</button>
        <button v-if="selectedSite && selectedSite.role >= 2" type="button" class="mobile-action" @click="runSiteManage('releases')">上传与发布</button>
      </div>
    </BottomSheet>

    <MobileSelectionBar
      v-if="isCompact && area === 'knowledge' && commentPopoverMode === 'prompt' && floatingSelection && currentPanel === 'preview' && !showDiscussion && !(viewedRevision && !viewedRevision.isCurrent)"
      :quote="floatingSelection.quote"
      :disabled="floatingBusy"
      @annotate="annotateMobileSelection"
      @dismiss="cancelInlineComment"
    />

    <SelectionCommentPopover
      v-if="!isCompact"
      :mode="commentPopoverMode"
      :selection="floatingSelection"
      :busy="floatingBusy"
      :error="floatingError"
      @start-compose="startInlineComment"
      @submit="submitInlineComment"
      @cancel="cancelInlineComment"
    />
    <ThreadHoverPreview
      v-if="!isCompact"
      :thread="hoveredThread?.thread ?? null"
      :rect="hoveredThread?.rect ?? null"
      @mouseenter="cancelHoverHide"
      @mouseleave="scheduleHoverHide"
      @open-panel="openThreadFromHover"
    />
    <PreviewContentViewer :open="!!contentViewer" :payload="contentViewer" @close="contentViewer = null" />
    <HistoryDrawer
      :open="historyOpen && !!selected && selected.kind !== 0"
      :workspace-id="workspaceId"
      :node="selected"
      :current-tag="fileTag"
      :can-write="canWrite"
      :theme="previewTheme"
      :wide="previewWide"
      :compact="isCompact"
      :offline="historyOffline"
      :dirty="dirty"
      :initial-rev-id="historyInitialRevId"
      :initial-compare-id="historyInitialCompareId"
      :viewed-revision-id="viewedRevision?.id ?? null"
      @close="closeHistory"
      @inspect="inspectRevision"
      @restored="onHistoryRestored"
      @duplicated="onHistoryDuplicated"
      @selection-change="onHistorySelectionChange"
    >
      <template #browse><BrowseModeMenu :mode="browser.mode" @choose="browser.choose" /></template>
    </HistoryDrawer>
    <ConflictDiffDialog
      v-if="selected && fileIsText"
      :open="saveConflictOpen"
      :file-name="selected.name"
      :language="selected.kind === 2 ? 'html' : 'markdown'"
      :server-content="saveConflictTarget?.content ?? ''"
      :local-content="source"
      :loading="saveConflictLoading"
      :busy="saveConflictBusy"
      :resolution-disabled="!saveConflictTarget"
      :error="saveConflictError"
      :compact="isCompact"
      @close="closeSaveConflictDialog"
      @reload-server="reloadFromConflictDialog"
      @overwrite-local="overwriteFromConflictDialog"
    />
    <ConflictDiffDialog
      v-if="shell && !unavailableReason"
      :open="desktopConflictOpen"
      title="同步冲突内容对比"
      :file-name="desktopConflictData?.fileName || desktopConflictItem?.fileName || '冲突文档'"
      :language="desktopConflictData?.kind === 2 ? 'html' : 'markdown'"
      :base-content="desktopConflictData?.baseText ?? null"
      :server-content="desktopConflictData?.serverText ?? ''"
      :local-content="desktopConflictData?.localText ?? ''"
      base-label="共同基线"
      server-label="服务器版本"
      local-label="本地冲突版本"
      :loading="desktopConflictLoading"
      :busy="desktopConflictBusy"
      :error="desktopConflictError || (desktopConflictData && desktopConflictData.serverText === null ? '暂未获取服务器正文（可能处于离线状态或远端已删除），可先对比基线与本地修改或另存为副本。' : '')"
      :compact="isCompact"
      :default-target-name="(desktopConflictItem && conflictNameDrafts[desktopConflictItem.id]?.trim()) || defaultConflictCopyName(desktopConflictData?.fileName ?? desktopConflictItem?.fileName ?? null, desktopConflictItem?.nodeId ?? '')"
      :destinations="desktopConflictData?.destinations ?? []"
      :destination-required="desktopConflictData ? desktopConflictData.parentAvailable === false : false"
      :default-destination-id="desktopConflictData?.parentAvailable === false
        ? desktopConflictData?.destinations?.[0]?.nodeId ?? null
        : desktopConflictData?.parentId ?? null"
      allow-save-copy
      close-label="暂不处理"
      reload-label="保留服务器版本"
      save-copy-label="另存为副本"
      overwrite-label="覆盖为本地版本"
      @close="desktopConflictOpen = false"
      @reload-server="resolveDesktopConflictDiff('keep_server')"
      @save-copy="(name, parentId) => resolveDesktopConflictDiff('save_copy', name, parentId)"
      @overwrite-local="name => resolveDesktopConflictDiff('keep_local', name)"
    />
    <UnsyncedGuardDialog
      v-if="shell"
      :open="logoutGuard.open.value"
      title="尚有未同步的离线修改"
      action-label="退出登录"
      :summary="logoutGuard.summary.value"
      :busy="logoutGuard.busy.value"
      :error="logoutGuard.error.value"
      @cancel="logoutGuard.cancel"
      @export-and-continue="logoutGuard.exportAndContinue"
      @discard-and-continue="logoutGuard.discardAndContinue"
    />
  </div>
</template>
