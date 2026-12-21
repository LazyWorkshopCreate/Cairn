<script setup lang="ts">
import CairnLogo from '../shared/CairnLogo.vue'
import UiIcon from '../shared/UiIcon.vue'

export type Area = 'knowledge' | 'tasks' | 'sites' | 'settings'
const sections = [
  ['knowledge', '知识库'], ['tasks', '任务'], ['sites', '站点'],
] as const
defineProps<{
  area: Area
  compact: boolean
  collapsed: boolean
  displayName: string
  shortcut: string
}>()
const emit = defineEmits<{
  navigate: [area: Area]
  toggle: []
  search: []
  logout: []
}>()
</script>

<template>
  <aside class="sidebar workbench-rail" :class="{ 'knowledge-sidebar': area === 'knowledge', 'sidebar-collapsed': collapsed, 'compact-rail': compact }"
    :aria-label="area === 'knowledge' ? '工作空间与文件' : '工作台导航'">
    <template v-if="!compact">
      <div class="sidebar-head">
        <CairnLogo v-if="!collapsed" />
        <button type="button" class="sidebar-toggle-button" :title="collapsed ? '展开侧栏' : '收起侧栏'"
          :aria-label="area === 'knowledge' ? (collapsed ? '展开文件面板' : '收起文件面板') : (collapsed ? '展开侧栏' : '收起侧栏')"
          :aria-expanded="!collapsed" @click="emit('toggle')">
          <UiIcon name="sidebar" />
        </button>
      </div>
      <button class="rail-search" type="button" data-global-search-trigger="true" aria-label="打开快捷搜索"
        :title="'快捷搜索 · ' + shortcut" @click="emit('search')">
        <UiIcon name="search" :size="16" />
        <template v-if="!collapsed">搜索<kbd aria-hidden="true">{{ shortcut }}</kbd></template>
      </button>
      <nav class="section-nav" aria-label="一级菜单">
        <button v-for="[id, label] in sections" :key="id" type="button" class="section-nav-item"
          :aria-current="area === id ? 'page' : undefined" :aria-label="label" :title="collapsed ? label : undefined"
          @click="emit('navigate', id)">
          <UiIcon :name="id" /><span v-if="!collapsed">{{ label }}</span>
        </button>
      </nav>
    </template>
    <slot />
    <footer v-if="!compact" class="rail-footer">
      <slot name="sync" />
      <div class="rail-actions">
        <button type="button" class="section-nav-item section-nav-settings" :aria-current="area === 'settings' ? 'page' : undefined"
          aria-label="设置" :title="displayName + ' · 个人设置'" @click="emit('navigate', 'settings')">
          <UiIcon name="settings" /><span v-if="!collapsed">设置</span>
        </button>
        <button type="button" class="rail-logout" :title="'退出 ' + displayName" aria-label="退出" @click="emit('logout')">
          <UiIcon name="logout" :size="16" /><span v-if="!collapsed">退出</span>
        </button>
      </div>
    </footer>
  </aside>
</template>

<style scoped>
.workbench-rail {
  display: flex;
  flex-direction: column;
  flex: none;
  min-width: 0;
  width: clamp(224px, 19vw, 292px);
  background: var(--canvas);
  border-right: 1px solid var(--line);
  overflow-x: hidden;
  overflow-y: auto;
}
.workbench-rail .sidebar-head {
  min-height: 60px;
  padding: 0 15px 0 20px;
  background: transparent;
  border: none;
}
.sidebar-toggle-button { width: 28px; height: 28px; }
.sidebar-toggle-button svg { width: 18px; height: 18px; }
.rail-search {
  flex: none;
  display: flex;
  align-items: center;
  gap: 8px;
  margin: 4px 16px 16px;
  padding: 0 10px;
  height: var(--control-height);
  color: var(--muted);
  background: var(--surface);
  border: 1px solid var(--control-border);
  border-radius: var(--control-radius);
}
.rail-search:hover { border-color: var(--accent); color: var(--accent); }
kbd { margin-left: auto; font: inherit; font-size: 12px; }
.section-nav, .rail-footer {
  display: flex;
  flex: none;
  flex-direction: column;
  gap: 2px;
  width: 100%;
  padding: 0 12px 16px;
  border-bottom: 1px solid var(--line);
}
.section-nav-item, .rail-logout {
  display: flex;
  align-items: center;
  gap: 12px;
  min-height: 36px;
  padding: 0 10px;
  border: 0;
  background: transparent;
  border-radius: var(--control-radius);
  color: var(--ink-2);
  font-size: 13px;
}
.section-nav-item svg, .rail-logout { color: var(--muted); }
.section-nav-item:hover, .rail-logout:hover { background: var(--line-soft); color: var(--ink); }
.section-nav-item[aria-current] { background: #e6f0ee; color: var(--accent); font-weight: 650; }
.section-nav-item[aria-current] svg { color: inherit; }
.section-nav-item[aria-current]::after {
  content: ''; margin-left: auto; margin-right: 4px; width: 6px; height: 6px; border-radius: 50%; background: currentColor;
}
.rail-footer { border-top: 1px solid var(--line); border-bottom: none; margin-top: auto; padding-block: 9px; gap: 8px; }
.rail-actions { display: flex; gap: 4px; }
.section-nav-settings { flex: 1; }
.rail-logout { gap: 6px; font-size: 12px; }
.workbench-rail.compact-rail { flex: 1; width: 100%; border-right: 0; }
.workbench-rail.sidebar-collapsed { width: 54px; align-items: center; }
.workbench-rail.sidebar-collapsed .sidebar-head { justify-content: center; padding: 0; }
.sidebar-collapsed .section-nav, .sidebar-collapsed .rail-footer { padding-inline: 8px; }
.sidebar-collapsed .rail-search { margin-inline: 0; }
.sidebar-collapsed .section-nav-item, .sidebar-collapsed .rail-search { justify-content: center; padding-inline: 0; width: 36px; }
.sidebar-collapsed .section-nav-item[aria-current]::after { display: none; }
.sidebar-collapsed .section-nav-item[aria-current] { box-shadow: inset 2px 0 var(--accent); }
.sidebar-collapsed .rail-actions { flex-direction: column; }
@media (max-height: 640px) {
  .workbench-rail .sidebar-head { min-height: 44px; }
  .section-nav { padding-bottom: 6px; }
  .section-nav-item { min-height: 30px; }
  .rail-search { margin-block: 0 8px; }
  .rail-footer { padding-block: 4px; }
}
</style>
