import { useEffect, useRef, useState } from 'react'
import type { JSX } from 'react'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Stack from '@mui/material/Stack'
import { apiClient } from '../../lib/api'
import { workloadQueryKeys } from '../workloads/queryKeys'

export interface PluginUpdateProgressAffordanceProps {
  pluginInstanceId: string
  onView: (ctx: { pluginInstanceId: string; toVersion: string; intentId: string }) => void
  onTerminalSuccess?: () => void
}

const FAILURE_PHASES = new Set(['RolledBack', 'RollbackFailed'])

interface SessionFailure {
  intentId: string
  toVersion: string
  phase: string
}

export function PluginUpdateProgressAffordance({
  pluginInstanceId,
  onView,
  onTerminalSuccess,
}: PluginUpdateProgressAffordanceProps): JSX.Element | null {
  const query = useQuery({
    queryKey: workloadQueryKeys.updatesList(pluginInstanceId),
    queryFn: ({ signal }) => apiClient.workloads.updates.list(pluginInstanceId, signal),
    refetchInterval: (q) => (q.state.data?.activeIntentId ? 3000 : false),
    retry: false,
  })

  const data = query.data
  const prevActiveIdRef = useRef<string | null>(null)
  const [sessionFailure, setSessionFailure] = useState<SessionFailure | null>(null)

  useEffect(() => {
    if (!data) return
    const currentActive = data.activeIntentId ?? null
    const prevActive = prevActiveIdRef.current

    if (prevActive != null && prevActive !== currentActive) {
      const term = data.intents.find((i) => i.id === prevActive)
      if (term?.phase === 'Completed') {
        onTerminalSuccess?.()
      } else if (term && FAILURE_PHASES.has(term.phase)) {
        setSessionFailure({ intentId: term.id, toVersion: term.toVersion, phase: term.phase })
      }
    }

    if (currentActive != null) {
      setSessionFailure((prev) => (prev ? null : prev))
    }

    prevActiveIdRef.current = currentActive
  }, [data, onTerminalSuccess])

  if (data?.activeIntentId != null) {
    const active = data.intents.find((i) => i.id === data.activeIntentId)
    if (!active) return null
    return (
      <Alert
        severity="info"
        data-testid="plugin-update-inprogress"
        action={
          <Button
            color="inherit"
            size="small"
            data-testid="plugin-update-inprogress-view"
            onClick={() =>
              onView({ pluginInstanceId, toVersion: active.toVersion, intentId: active.id })
            }
          >
            View
          </Button>
        }
      >
        Update to v{active.toVersion} in progress ({active.phase})
      </Alert>
    )
  }

  if (sessionFailure) {
    const f = sessionFailure
    return (
      <Alert
        severity="error"
        data-testid="plugin-update-failed"
        action={
          <Stack direction="row" spacing={1}>
            <Button
              color="inherit"
              size="small"
              data-testid="plugin-update-failed-view"
              onClick={() => onView({ pluginInstanceId, toVersion: f.toVersion, intentId: f.intentId })}
            >
              View
            </Button>
            <Button
              color="inherit"
              size="small"
              data-testid="plugin-update-failed-dismiss"
              onClick={() => setSessionFailure(null)}
            >
              Dismiss
            </Button>
          </Stack>
        }
      >
        Update to v{f.toVersion} failed ({f.phase})
      </Alert>
    )
  }

  return null
}
