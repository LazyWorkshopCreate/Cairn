import { ApiError } from '../api'

export interface ManagedFieldErrorTarget {
  showFieldError(field: string, message: string): Promise<boolean>
}

export async function showApiFieldError(
  target: ManagedFieldErrorTarget | undefined,
  cause: unknown,
  format: (cause: unknown) => string,
  fieldsByCode?: Readonly<Record<string, string>>,
) {
  if (!target || !(cause instanceof ApiError)) return false
  const field = cause.field || (fieldsByCode && cause.error && Object.hasOwn(fieldsByCode, cause.error)
    ? fieldsByCode[cause.error] : undefined)
  if (!field) return false
  const message = format(cause)
  return target.showFieldError(field, message === `请求失败（${cause.status}）` ? '请检查该字段的取值。' : message)
}
