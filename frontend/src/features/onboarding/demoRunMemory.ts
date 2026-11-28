const DISMISSED_KEY = 'reeve.demoContent.dismissedRuns'
const MAX_REMEMBERED = 20

function readDismissed(): string[] {
  try {
    const parsed: unknown = JSON.parse(window.localStorage.getItem(DISMISSED_KEY) ?? '[]')
    return Array.isArray(parsed) ? parsed.filter((id): id is string => typeof id === 'string') : []
  } catch {
    return []
  }
}

export function isDemoRunDismissed(runId: string | null): boolean {
  return runId !== null && readDismissed().includes(runId)
}

export function rememberDemoRunDismissed(runId: string | null) {
  if (runId === null) return
  try {
    const kept = readDismissed().filter((id) => id !== runId).slice(-(MAX_REMEMBERED - 1))
    window.localStorage.setItem(DISMISSED_KEY, JSON.stringify([...kept, runId]))
  } catch {
  }
}
