import type { ViewMode } from './viewMode'

export type ModeSwitchGuard = (next: ViewMode) => Promise<boolean>

const guards = new Set<ModeSwitchGuard>()

export function registerModeSwitchGuard(guard: ModeSwitchGuard): () => void {
  guards.add(guard)
  return () => {
    guards.delete(guard)
  }
}

export async function runModeSwitchGuards(next: ViewMode): Promise<boolean> {
  for (const guard of [...guards]) {
    let allowed: boolean
    try {
      allowed = await guard(next)
    } catch {
      allowed = true
    }
    if (!allowed) return false
  }
  return true
}

export function resetModeSwitchGuards(): void {
  guards.clear()
}
