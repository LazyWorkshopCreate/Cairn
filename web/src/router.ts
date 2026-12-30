import { createRouter, createWebHashHistory, createWebHistory, type RouteRecordRaw } from 'vue-router'
import { isDesktopShell } from './platform'
import { projectUuidPattern } from './taskRoutes'

const RouteSlot = { name: 'RouteSlot', render: () => null }
const routes: RouteRecordRaw[] = [
  { path: '/', name: 'home', component: RouteSlot, meta: { title: 'Cairn' } },
  { path: '/welcome', name: 'welcome', component: RouteSlot, meta: { title: '产品介绍' } },
  { path: '/demo/studio', name: 'demoStudio', component: RouteSlot, meta: { title: '交互式演示工作台' } },
  { path: '/login', name: 'login', component: RouteSlot, meta: { title: '配对与登录' } },
  { path: '/knowledge/:workspaceId?', name: 'knowledge', component: RouteSlot, meta: { title: '知识库' } },
  { path: '/knowledge/:workspaceId/file/:fileId', name: 'file', component: RouteSlot, meta: { title: '知识库' } },
  { path: `/tasks/:projectId(${projectUuidPattern})?`, name: 'tasks', component: RouteSlot, sensitive: true, meta: { title: '任务', area: 'tasks' } },
  { path: `/tasks/:projectId(${projectUuidPattern})/:taskId(${projectUuidPattern})`, name: 'taskDetail', component: RouteSlot, sensitive: true, meta: { title: '任务详情', area: 'tasks' } },
  { path: `/tasks/:projectId(${projectUuidPattern})/attachments/:attachmentId(${projectUuidPattern})`, name: 'taskAttachment', component: RouteSlot, sensitive: true, meta: { title: '任务附件' } },
  { path: `/tasks/:projectId(all|${projectUuidPattern})/requirements`, name: 'taskRequirements', component: RouteSlot, sensitive: true, meta: { title: '需求', area: 'tasks' } },
  { path: `/tasks/:projectId(${projectUuidPattern})/requirements/:requirementId(${projectUuidPattern})`, name: 'taskRequirementDetail', component: RouteSlot, sensitive: true, meta: { title: '需求详情', area: 'tasks' } },
  { path: `/tasks/:projectId(all|${projectUuidPattern})/releases`, name: 'taskReleases', component: RouteSlot, sensitive: true, meta: { title: '软件发布', area: 'tasks' } },
  { path: `/tasks/:projectId(${projectUuidPattern})/releases/:releaseId(${projectUuidPattern})`, name: 'taskReleaseDetail', component: RouteSlot, sensitive: true, meta: { title: '发布详情', area: 'tasks' } },
  { path: `/tasks/:projectId(all|${projectUuidPattern})/analytics`, name: 'analytics', component: RouteSlot, sensitive: true, meta: { title: '统计分析', area: 'tasks' } },
  { path: `/tasks/:projectId(all|${projectUuidPattern})/analytics/:kind(reports|dashboards)/:definitionId(${projectUuidPattern})`,
    name: 'analyticsDefinition', component: RouteSlot, sensitive: true, meta: { title: '统计分析', area: 'tasks' } },
  { path: '/viewer', name: 'viewer', component: RouteSlot, meta: { title: '文档查看器' } },
  { path: '/sites/:siteId?', name: 'sites', component: RouteSlot, meta: { title: '站点' } },
  { path: '/settings', name: 'settings', component: RouteSlot, meta: { title: '个人设置' } },
  { path: '/:pathMatch(.*)*', redirect: '/knowledge' },
]
export const router = createRouter({
  history: isDesktopShell() ? createWebHashHistory() : createWebHistory(),
  routes,
})
