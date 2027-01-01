import { useLayoutEffect, useState } from 'react'
import { useAuthStore } from '../../auth/authStore'
import type { HostViews } from '../contract/refs'
import type { Snapshot } from '../contract/sdk'
import type { ServedKind, ServedRefs } from '../host/readers'
import { useReportRemovedTargets, type RemovedTarget } from './removedTargetReport'
import { useWidgetHost } from './WidgetHostContext'

const LOADING = { status: 'loading' } as const

function removedTargets(ref: ServedRefs[ServedKind] | null, status: Snapshot<unknown>['status']): RemovedTarget[] {
  if (status !== 'missing' || ref === null) return []
  return ref.kind === 'device' || ref.kind === 'helper' ? [{ kind: ref.kind, targetId: ref.id }] : []
}

export function useWatch<K extends ServedKind>(
  ref: (ServedRefs[K] & { kind: K }) | null,
  { reportRemoved = true }: { reportRemoved?: boolean } = {},
): Snapshot<HostViews[K]> {
  const host = useWidgetHost()
  const userId = useAuthStore((state) => state.user?.id)
  const identity = JSON.stringify([userId ?? null, ref])
  const [kept, setKept] = useState<{ identity: string; snapshot: Snapshot<HostViews[K]> } | null>(null)
  useLayoutEffect(() => {
    const [, watched] = JSON.parse(identity) as [string | null, (ServedRefs[K] & { kind: K }) | null]
    if (watched === null) return
    return host.watch<K>(watched, (snapshot) => setKept({ identity, snapshot }))
  }, [host, identity])
  const snapshot = kept?.identity === identity ? kept.snapshot : LOADING
  useReportRemovedTargets(reportRemoved ? removedTargets(ref, snapshot.status) : [])
  return snapshot
}
