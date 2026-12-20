import { defineAsyncComponent, type Component } from 'vue'

/**
 * `defineAsyncComponent` that unwraps the module default export itself. Production dynamic imports
 * and Vitest module mocks both resolve to the same component object, so route-level and workbench
 * sub-view code splitting behaves identically in tests and builds.
 */
export function defineLazyView<T extends Component>(loader: () => Promise<{ default: T }>) {
  return defineAsyncComponent(async () => (await loader()).default)
}
