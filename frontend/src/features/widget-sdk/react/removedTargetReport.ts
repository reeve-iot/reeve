import { createContext, useContext, useEffect } from 'react'

export interface RemovedTarget {
  kind: 'device' | 'helper'
  targetId: string
  part?: string
}

export const RemovedTargetReportContext = createContext<((target: RemovedTarget) => () => void) | null>(null)

export function useReportRemovedTargets(targets: readonly RemovedTarget[]): void {
  const report = useContext(RemovedTargetReportContext)
  const key = targets
    .map((target) => `${target.kind}|${target.targetId}`)
    .sort((left, right) => left.localeCompare(right))
    .join(',')
  useEffect(() => {
    if (report === null || key === '') return
    const unregister = key.split(',').map((entry) => {
      const [kind, targetId] = entry.split('|')
      return report({ kind: kind === 'helper' ? 'helper' : 'device', targetId })
    })
    return () => unregister.forEach((release) => release())
  }, [report, key])
}
