export type ViewMode = 'basic' | 'advanced'

export const VIEW_MODE_STORAGE_KEY = 'reeve.viewMode'

export const isViewMode = (value: unknown): value is ViewMode =>
  value === 'basic' || value === 'advanced'

export const resolveViewMode = (
  customProperties?: Record<string, unknown> | null,
): ViewMode => {
  const candidate = customProperties?.viewMode
  return isViewMode(candidate) ? candidate : 'basic'
}

export const readCachedViewMode = (): ViewMode => {
  try {
    const cached = window.localStorage.getItem(VIEW_MODE_STORAGE_KEY)
    return isViewMode(cached) ? cached : 'basic'
  } catch {
    return 'basic'
  }
}

export const writeCachedViewMode = (mode: ViewMode): void => {
  try {
    window.localStorage.setItem(VIEW_MODE_STORAGE_KEY, mode)
  } catch {
  }
}

export const clearCachedViewMode = (): void => {
  try {
    window.localStorage.removeItem(VIEW_MODE_STORAGE_KEY)
  } catch {
  }
}
