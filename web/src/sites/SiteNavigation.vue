<script setup lang="ts">
import UiIcon from '../shared/UiIcon.vue'
import { siteAccess, type Site } from './siteReleases'

defineProps<{ sites: Site[]; selectedId: string; loading: boolean; error: string }>()
defineEmits<{ create: []; select: [id: string]; retry: [] }>()
</script>

<template>
  <div class="site-list-head">
    <div class="section-heading">
      <h2>我的站点</h2>
      <button class="icon-button" type="button" aria-label="新建站点" title="新建站点" @click="$emit('create')">
        <UiIcon name="add" />
      </button>
    </div>
    <p v-if="sites.length && !selectedId">选择站点，查看当前发布版本。</p>
  </div>
  <p v-if="error" class="form-error" role="alert">
    {{ error }} <button type="button" class="text-button" @click="$emit('retry')">重试</button>
  </p>
  <nav v-else-if="sites.length" class="site-list" aria-label="我的站点">
    <button v-for="site in sites" :key="site.id" type="button" class="site-list-item"
      :class="{ active: site.id === selectedId }" :aria-current="site.id === selectedId ? 'page' : undefined"
      :title="site.title + ' · ' + siteAccess(site).label" @click="$emit('select', site.id)">
      <UiIcon name="sites" :size="17" />
      <span class="site-name">{{ site.title }}</span>
      <small v-if="!site.currentReleaseId">未发布</small>
      <UiIcon :name="siteAccess(site).icon" :size="14" />
      <span class="sr-only">{{ siteAccess(site).label }}</span>
    </button>
  </nav>
  <p v-else-if="loading" role="status" class="site-list-empty">正在加载站点…</p>
  <p v-else class="site-list-empty">还没有站点。点「＋」新建站点。</p>
</template>

<style scoped>
.site-list-head { padding: 14px 16px 6px 20px; }
.site-list-head h2 { font-weight: 500; color: #55626b; font-size: 12px; }
.site-list-head p, .site-list-empty { color: #55626b; font-size: 12px; }
.site-list-head .icon-button { color: #55626b; }
.site-list { flex: 1; min-height: 0; padding: 6px 12px 16px; overflow: auto; }
.site-list-item { min-height: 34px; width: 100%; gap: 10px; padding: 0 10px; color: var(--ink-2); }
.site-list-item svg { flex: none; color: #55626b; }
.site-list-item.active { color: var(--accent); font-weight: 650; background: #e6f0ee; }
.site-list-item.active svg { color: inherit; }
.site-name { flex: 1; overflow: hidden; white-space: nowrap; text-overflow: ellipsis; }
.site-list-item small { font-size: 12px; }
.form-error { margin: 12px; overflow-wrap: anywhere; }
[data-layout="compact"] .site-list-head h2 { font-size: 14px; }
[data-layout="compact"] .site-list-item { min-height: 48px; font-size: 16px; }
[data-layout="compact"] .site-list-head .icon-button { width: 44px; height: 44px; }
[data-layout="compact"] .site-list-head p, [data-layout="compact"] .site-list-empty { font-size: 14px; }
</style>
