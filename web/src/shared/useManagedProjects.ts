import { ref, shallowRef } from 'vue'
import { api } from '../api'
import type { ProjectTreeResponse } from '../tasks/projectUi'
import type { Choice } from '../tasks/tasksApi'

export function useManagedProjects() {
  const projects = shallowRef<Choice[]>()
  const loading = ref(false)
  const failed = ref(false)

  async function loadProjects() {
    if (projects.value || loading.value) return
    loading.value = true
    failed.value = false
    try {
      const { nodes } = await api<ProjectTreeResponse>('/v1/projects/tree', { networkOnly: true })
      const names = new Map(nodes.map(node => [node.id, node.name]))
      projects.value = nodes.filter(node => node.canManage).map(({ id, name, parentId }) => {
        const parent = parentId ? names.get(parentId) : undefined
        return { id, name: parent ? `${parent} / ${name}` : name }
      })
    } catch { failed.value = true }
    finally { loading.value = false }
  }

  return { projects, loading, failed, loadProjects }
}
