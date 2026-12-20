<script setup lang="ts">
import './admin-console.css'
defineProps<{ page: number; count: number; pageSize: number; busy?: boolean }>()
const emit = defineEmits<{ change: [page: number] }>()
</script>

<template>
  <nav v-if="count > pageSize" class="console-pagination" aria-label="列表分页">
    <span>第 {{ page }} / {{ Math.ceil(count / pageSize) }} 页 · {{ count }} 项</span>
    <button type="button" class="pagination-button console-icon" aria-label="上一页" :disabled="busy || page <= 1" @click="emit('change', page - 1)">‹</button>
    <button type="button" class="pagination-button console-icon" aria-label="下一页" :disabled="busy || page * pageSize >= count" @click="emit('change', page + 1)">›</button>
  </nav>
</template>
