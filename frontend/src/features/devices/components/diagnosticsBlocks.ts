export const DIAGNOSTICS_STORAGE_KEY = 'reeve.deviceDiagnostics.expanded'

export function readExpandedBlocks(): ReadonlySet<string> {
  try {
    const raw = window.localStorage.getItem(DIAGNOSTICS_STORAGE_KEY)
    const parsed: unknown = raw === null ? [] : JSON.parse(raw)
    if (!Array.isArray(parsed)) return new Set()
    return new Set(parsed.filter((entry): entry is string => typeof entry === 'string'))
  } catch {
    return new Set()
  }
}

export function writeExpandedBlocks(expanded: ReadonlySet<string>): void {
  try {
    window.localStorage.setItem(DIAGNOSTICS_STORAGE_KEY, JSON.stringify([...expanded]))
  } catch {
  }
}

export function countStateFields(state: unknown): number | undefined {
  if (state === null || typeof state !== 'object' || Array.isArray(state)) return undefined
  return Object.keys(state).length
}
