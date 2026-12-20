import type { InjectionKey } from 'vue'

type UnsavedGuard = () => boolean | Promise<boolean>

export const registerUnsavedGuardKey: InjectionKey<(guard: UnsavedGuard) => () => void> = Symbol('registerUnsavedGuard')
