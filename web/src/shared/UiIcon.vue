<script setup lang="ts">
/** 工作台线性图标，取自路标石视觉规范。可访问名称由使用它的按钮或文字提供。 */
export type UiIconName =
  | 'knowledge' | 'tasks' | 'sites' | 'settings' | 'add' | 'search' | 'folder' | 'file'
  | 'image' | 'code' | 'sidebar' | 'dots' | 'logout' | 'reload' | 'down' | 'right'
  | 'left' | 'back' | 'check' | 'close' | 'edit' | 'note' | 'history' | 'share'
  | 'download' | 'save' | 'split' | 'eye' | 'full' | 'exit' | 'layers' | 'list'
  | 'upload' | 'info' | 'moon' | 'sun' | 'wide' | 'open' | 'link' | 'lock'
  | 'cloud' | 'calendar' | 'filter' | 'board' | 'gantt' | 'mobile' | 'monitor' | 'key'
  | 'rules' | 'globe' | 'trash' | 'locate'

withDefaults(defineProps<{ name: UiIconName; size?: number }>(), { size: 18 })
</script>

<template>
  <svg :width="size" :height="size" viewBox="0 0 24 24" fill="none" stroke="currentColor"
    stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" focusable="false" aria-hidden="true">
    <g v-if="name === 'knowledge'"><path d="M12 6Q8 3 2.75 4.5V19Q8 17.5 12 20.5 16 17.5 21.25 19V4.5Q16 3 12 6V20.5"/></g>
    <g v-else-if="name === 'tasks'"><path d="m3 7 2.5 2.5L10 4M13 7h8M3 16l2.5 2.5L10 13M13 16h8"/></g>
    <g v-else-if="name === 'sites'"><rect x="3" y="4" width="18" height="16" rx="2.5"/><path d="M3 9h18M8.5 9v11M12.5 13h5M12.5 16h3"/></g>
    <g v-else-if="name === 'settings'"><path d="M3 7h3m6 0h9M3 17h9m6 0h3"/><circle cx="9" cy="7" r="3"/><circle cx="15" cy="17" r="3"/></g>
    <g v-else-if="name === 'add'"><path d="M12 4v16M4 12h16"/></g>
    <g v-else-if="name === 'search'"><circle cx="10.5" cy="10.5" r="7.25"/><path d="m16 16 5 5"/></g>
    <g v-else-if="name === 'folder'"><path d="M3 7V5a1 1 0 0 1 1-1h5l2.5 3H20a1 1 0 0 1 1 1v10a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7Zm0 3h18"/></g>
    <g v-else-if="name === 'file'"><path d="M5 4a2 2 0 0 1 2-2h7l5 5v13a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V4Zm9-2v6h5M9 12h6m-6 4h4"/></g>
    <g v-else-if="name === 'image'"><rect x="3" y="4" width="18" height="16" rx="2"/><circle cx="9" cy="9.5" r="1.5"/><path d="m5 19 5-5 3 3 4-5 4 5"/></g>
    <g v-else-if="name === 'code'"><path d="m6.5 7-5 5 5 5M17.5 7l5 5-5 5M14 4l-4 16"/></g>
    <g v-else-if="name === 'sidebar'"><rect x="3" y="4" width="18" height="16" rx="2"/><path d="M9 4v16"/></g>
    <g v-else-if="name === 'dots'"><g stroke="none" fill="currentColor"><circle cx="5" cy="12" r="1.7"/><circle cx="12" cy="12" r="1.7"/><circle cx="19" cy="12" r="1.7"/></g></g>
    <g v-else-if="name === 'logout'"><path d="M10 4H4v16h6m2-8h10m-5-5 5 5-5 5"/></g>
    <g v-else-if="name === 'reload'"><path d="M4 10a8 8 0 0 1 14-3l2 3m0-6v6h-6m6 4a8 8 0 0 1-14 3l-2-3m0 6v-6h6"/></g>
    <g v-else-if="name === 'down'"><path d="m6 9 6 6 6-6"/></g>
    <g v-else-if="name === 'right'"><path d="m9 6 6 6-6 6"/></g>
    <g v-else-if="name === 'left'"><path d="M14.5 6 8 12l6.5 6"/></g>
    <g v-else-if="name === 'back'"><path d="M20 12H4m6 6-6-6 6-6"/></g>
    <g v-else-if="name === 'check'"><path d="m4 12 5 5L20 6"/></g>
    <g v-else-if="name === 'close'"><path d="M6 6l12 12M6 18 18 6"/></g>
    <g v-else-if="name === 'edit'"><path d="M4 20l1-5L16.3 3.7a1.6 1.6 0 0 1 2.3 0l1.7 1.7a1.6 1.6 0 0 1 0 2.3L9 19Zm10-14 4 4M13 20h8"/></g>
    <g v-else-if="name === 'note'"><path d="M3 5q0-2 2-2h14q2 0 2 2v11q0 2-2 2H9l-6 4V5Zm5 4h8m-8 4h5"/></g>
    <g v-else-if="name === 'history'"><path d="M4 11a8.5 8.5 0 1 1 2.5 7M3 5v6h6m3-3v5l3 2"/></g>
    <g v-else-if="name === 'share'"><path d="M8 13H5a1 1 0 0 0-1 1v5a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2v-5a1 1 0 0 0-1-1h-3M12 15V3M7 8l5-5 5 5"/></g>
    <g v-else-if="name === 'download'"><path d="M4 16v4h16v-4M12 3v12m-5-5 5 5 5-5"/></g>
    <g v-else-if="name === 'save'"><path d="M4 3h12l4 4v14H4ZM8 3v6h7V3M8 21v-7h8v7"/></g>
    <g v-else-if="name === 'split'"><rect x="2" y="4" width="20" height="16" rx="2"/><path d="M12 4v16"/></g>
    <g v-else-if="name === 'eye'"><path d="M2 12Q12-3 22 12 12 27 2 12Zm13 0a3 3 0 1 1-6 0 3 3 0 0 1 6 0"/></g>
    <g v-else-if="name === 'full'"><path d="M3 9V4h5m8 0h5v5M3 15v5h5m8 0h5v-5"/></g>
    <g v-else-if="name === 'exit'"><path d="M8 4v5H3m18 0h-5V4M3 15h5v5m8 0v-5h5"/></g>
    <g v-else-if="name === 'layers'"><path d="m12 3 10 5-10 5L2 8Zm-10 9 10 5 10-5M2 16l10 5 10-5"/></g>
    <g v-else-if="name === 'list'"><path d="M8 6h13M8 12h13M8 18h13M3 6h.5M3 12h.5M3 18h.5"/></g>
    <g v-else-if="name === 'upload'"><path d="M4 16v4h16v-4M12 15V3M7 8l5-5 5 5"/></g>
    <g v-else-if="name === 'info'"><circle cx="12" cy="12" r="9"/><path d="M12 11v5m0-9v.4"/></g>
    <g v-else-if="name === 'moon'"><path d="M20.8 14A9 9 0 0 1 10 3.2 9 9 0 1 0 20.8 14Z"/></g>
    <g v-else-if="name === 'sun'"><circle cx="12" cy="12" r="4"/><path d="M12 2v2m0 16v2M2 12h2m16 0h2M5 5l1.4 1.4M17.6 17.6 19 19M5 19l1.4-1.4M17.6 6.4 19 5"/></g>
    <g v-else-if="name === 'wide'"><path d="M2 5v14m20-14v14M6 12h12m-9-3-3 3 3 3m6-6 3 3-3 3"/></g>
    <g v-else-if="name === 'open'"><path d="M14 4h6v6m0-6L10 14M9 5H5a1 1 0 0 0-1 1v13a1 1 0 0 0 1 1h13a1 1 0 0 0 1-1v-4"/></g>
    <g v-else-if="name === 'link'"><path d="m9 15 6-6m-4-2 2-2a4.25 4.25 0 0 1 6 6l-2 2m-4 4-2 2a4.25 4.25 0 0 1-6-6l2-2"/></g>
    <g v-else-if="name === 'lock'"><rect x="5" y="10" width="14" height="11" rx="2"/><path d="M8 10V7a4 4 0 0 1 8 0v3m-4 5v2"/></g>
    <g v-else-if="name === 'cloud'"><path d="M7 18a5 5 0 1 1 .4-10A6 6 0 0 1 19 10a4 4 0 0 1-1 8H7Zm2-5 2 2 4-4"/></g>
    <g v-else-if="name === 'calendar'"><rect x="3" y="5" width="18" height="16" rx="2"/><path d="M8 3v4m8-4v4M3 10h18m-13 5h3"/></g>
    <g v-else-if="name === 'filter'"><path d="M3 5h18M6 12h12m-9 7h6"/></g>
    <g v-else-if="name === 'board'"><rect x="3" y="4" width="7" height="16" rx="1.5"/><rect x="14" y="4" width="7" height="10" rx="1.5"/></g>
    <g v-else-if="name === 'gantt'"><path d="M4 4v16h17M8 6h6m-3 5h8m-4 5h6"/></g>
    <g v-else-if="name === 'mobile'"><rect x="6" y="2" width="12" height="20" rx="2"/><path d="M11 18h2"/></g>
    <g v-else-if="name === 'monitor'"><rect x="2" y="4" width="20" height="13" rx="2"/><path d="M12 17v4m-4 0h8"/></g>
    <g v-else-if="name === 'key'"><circle cx="16" cy="8" r="5"/><path d="M12 12 3 21m2-2 2 2m1-5 2 2"/></g>
    <g v-else-if="name === 'rules'"><path d="M8 5H5q-2 0-2 2v12q0 2 2 2h14q2 0 2-2V7q0-2-2-2h-3M8 3h8v5H8zM8 12h8m-8 4h5"/></g>
    <g v-else-if="name === 'locate'"><circle cx="12" cy="12" r="7.5"/><circle cx="12" cy="12" r="2.5"/><path d="M12 1.5v3m0 15v3M1.5 12h3m15 0h3"/></g>
    <g v-else-if="name === 'globe'"><circle cx="12" cy="12" r="9"/><ellipse cx="12" cy="12" rx="4" ry="9"/><path d="M3 12h18"/></g>
    <g v-else-if="name === 'trash'"><path d="M3 6h18M9 6V3h6v3M6 6l1 15h10l1-15m-9 4v7m4-7v7"/></g>
  </svg>
</template>
