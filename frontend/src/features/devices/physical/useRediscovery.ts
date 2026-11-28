import { useEffect, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import type { RediscoveryJobResponse } from '../../../contracts/generated/devices'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { queryKeys } from '../../../lib/queryKeys'
import { useCanViewModelFindings } from '../../alerts/useModelFindings'

export const REDISCOVERY_POLL_MS = 1500
const EVENT_LIST_LIMIT = 50

type JobPhase = 'redescribing' | 'applied' | 'unchanged' | 'failed' | 'unknown'

function phaseOf(job: RediscoveryJobResponse | undefined): JobPhase | undefined {
  if (!job) return undefined
  switch (job.state) {
    case 'queued':
    case 'running':
      return 'redescribing'
    case 'applied':
    case 'unchanged':
    case 'failed':
      return job.state
    default:
      return 'unknown'
  }
}

function isFatalPollError(error: unknown): boolean {
  return error instanceof ApiError && (error.status === 401 || error.status === 403 || error.status === 404)
}

const REVALIDATION_GIVE_UP_MS = 10 * 60_000
const POLL_BACKOFF_CEILING_MS = 15_000

function progressOf(job: RediscoveryJobResponse | undefined, starting: boolean): { label: string; step: number; value: number } {
  if (!job || starting) return { label: 'Sending the request', step: 1, value: 10 }
  if (job.state === 'queued') return { label: 'Queued, waiting for a worker', step: 1, value: 25 }
  return { label: 'Asking the plugin to describe the device', step: 2, value: 60 }
}

type RediscoveryOptions = {
  deviceSourceId: string
  logicalDeviceId: string
  pollIntervalMs?: number
}

export function useRediscovery({ deviceSourceId, logicalDeviceId, pollIntervalMs = REDISCOVERY_POLL_MS }: RediscoveryOptions) {
  const queryClient = useQueryClient()
  const canViewFindings = useCanViewModelFindings()
  const [jobId, setJobId] = useState<string | null>(null)

  const start = useMutation({
    mutationFn: () => apiClient.physicalDevices.rediscover(deviceSourceId, {}),
    onSuccess: (job) => {
      queryClient.setQueryData(queryKeys.rediscoveryJob(deviceSourceId, job.id), job)
      setJobId(job.id)
    },
  })

  const jobQuery = useQuery({
    queryKey: queryKeys.rediscoveryJob(deviceSourceId, jobId ?? ''),
    queryFn: ({ signal }) => apiClient.physicalDevices.rediscoveryJob(deviceSourceId, jobId ?? '', signal),
    enabled: jobId !== null,
    refetchInterval: (query) => {
      if (isFatalPollError(query.state.error)) return false
      const current = query.state.data
      const phase = phaseOf(current)
      const failing = query.state.status === 'error'
      const backoff = Math.min(pollIntervalMs * 4 * Math.max(1, query.state.fetchFailureCount), POLL_BACKOFF_CEILING_MS)
      if (!current || phase === 'redescribing') return failing ? backoff : pollIntervalMs
      const appliedAt = Date.parse(current.updatedAtUtc ?? '') || Date.now()
      if (phase === 'applied' && current.revalidation === 'pending' && Date.now() - appliedAt < REVALIDATION_GIVE_UP_MS) {
        return failing ? backoff : pollIntervalMs * 3
      }
      return false
    },
    staleTime: 0,
  })
  const job = jobQuery.data
  const phase = phaseOf(job)
  const pollLost = jobQuery.isError && isFatalPollError(jobQuery.error)

  const applied = phase === 'applied'
  const revalidation = job?.revalidation ?? null
  useEffect(() => {
    if (!applied) return
    void queryClient.invalidateQueries({ queryKey: queryKeys.physicalDevices })
    void queryClient.invalidateQueries({ queryKey: queryKeys.typedDevices })
    void queryClient.invalidateQueries({ queryKey: queryKeys.logicalDevices.detail(logicalDeviceId) })
    void queryClient.invalidateQueries({ queryKey: queryKeys.modelFindingsForDevice(logicalDeviceId) })
  }, [applied, revalidation, logicalDeviceId, queryClient])

  const eventId = applied ? job?.modelEventId ?? null : null
  const eventsQuery = useQuery({
    queryKey: [...queryKeys.deviceModelEvents(logicalDeviceId), jobId] as const,
    queryFn: ({ signal }) => apiClient.deviceModelEvents.list(logicalDeviceId, EVENT_LIST_LIMIT, signal),
    enabled: eventId !== null,
    staleTime: 0,
  })
  const event = eventId ? eventsQuery.data?.find((candidate) => candidate.id === eventId) : undefined

  const running = start.isPending || (jobId !== null && !pollLost && (phase === undefined || phase === 'redescribing'))

  return {
    logicalDeviceId,
    job,
    phase,
    jobId,
    running,
    progress: progressOf(job, start.isPending),
    contactLost: running && jobQuery.isError,
    actionError: start.error ?? (pollLost ? jobQuery.error : null),
    showFindings: (phase === 'applied' || phase === 'unchanged') && canViewFindings,
    event,
    eventsQuery,
    hasResult: start.isPending || start.error !== null || jobId !== null,
    run: () => { setJobId(null); start.mutate() },
    close: () => { setJobId(null); start.reset() },
  }
}

export type Rediscovery = ReturnType<typeof useRediscovery>

