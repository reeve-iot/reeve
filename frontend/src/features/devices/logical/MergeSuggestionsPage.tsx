import { useMemo, useState } from 'react'
import { useMutation, useQueries, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/http'
import { queryKeys } from '../../../lib/queryKeys'
import { PageHeader } from '../../../components/PageHeader'
import { PageTabs } from '../../layout/PageTabs'
import { LOGICAL_DEVICE_TABS } from '../../layout/pageTabsConfig'
import { MergeSuggestionCard, type MergeRequest, type MergeSideState } from './MergeSuggestionCard'

export function MergeSuggestionsPage() {
  const queryClient = useQueryClient()
  const [mergeErrors, setMergeErrors] = useState<Record<string, string>>({})

  const suggestionsQuery = useQuery({
    queryKey: queryKeys.mergeSuggestions,
    queryFn: () => apiClient.mergeSuggestions.list(),
  })

  const roomsQuery = useQuery({
    queryKey: queryKeys.rooms,
    queryFn: ({ signal }) => apiClient.rooms.list(signal),
  })

  const activeSuggestions = useMemo(
    () => (suggestionsQuery.data ?? []).filter((suggestion) => !suggestion.dismissed),
    [suggestionsQuery.data],
  )

  const deviceIds = useMemo(() => {
    const ids = new Set<string>()
    for (const suggestion of activeSuggestions) {
      ids.add(suggestion.leftLogicalDeviceId)
      ids.add(suggestion.rightLogicalDeviceId)
    }
    return [...ids].sort()
  }, [activeSuggestions])

  const deviceQueries = useQueries({
    queries: deviceIds.map((id) => ({
      queryKey: queryKeys.logicalDevices.detail(id),
      queryFn: () => apiClient.logicalDevices.get(id),
      retry: false,
    })),
  })

  const roomNameById = useMemo(() => {
    const byId = new Map<string, string>()
    for (const room of roomsQuery.data ?? []) {
      byId.set(room.id, room.name)
    }
    return byId
  }, [roomsQuery.data])

  const sideStates = new Map<string, MergeSideState>()
  deviceIds.forEach((id, index) => {
    const query = deviceQueries[index]
    if (query === undefined || query.isPending) {
      sideStates.set(id, { status: 'loading', id })
      return
    }
    if (query.isError) {
      const isGone = query.error instanceof ApiError && query.error.status === 404
      sideStates.set(
        id,
        isGone ? { status: 'missing', id } : { status: 'error', id, message: query.error.message },
      )
      return
    }
    if (query.data === undefined) {
      sideStates.set(id, { status: 'loading', id })
      return
    }
    sideStates.set(id, {
      status: 'ready',
      id,
      device: query.data,
      roomName: query.data.roomId === null ? null : (roomNameById.get(query.data.roomId) ?? null),
    })
  })

  const dismissMutation = useMutation({
    mutationFn: (id: string) => apiClient.mergeSuggestions.dismiss(id),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: queryKeys.mergeSuggestions }),
  })

  const mergeMutation = useMutation({
    mutationFn: ({ targetId, sourceId }: MergeRequest & { suggestionId: string }) =>
      apiClient.logicalDevices.merge(targetId, sourceId),
    onMutate: ({ suggestionId }) =>
      setMergeErrors((previous) => {
        if (!(suggestionId in previous)) return previous
        const next = { ...previous }
        delete next[suggestionId]
        return next
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.mergeSuggestions })
      void queryClient.invalidateQueries({ queryKey: ['logical-devices'] })
    },
    onError: (error: Error, variables) =>
      setMergeErrors((previous) => ({ ...previous, [variables.suggestionId]: error.message })),
  })

  const handleMerge = (suggestionId: string, request: MergeRequest) =>
    mergeMutation.mutate({ ...request, suggestionId })

  if (suggestionsQuery.error) {
    return (
      <Box sx={{ p: 3 }}>
        <PageTabs tabs={LOGICAL_DEVICE_TABS} ariaLabel="Logical devices sections" />
        <Alert severity="error">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>
            Failed to load merge suggestions
          </Typography>
          <Typography variant="body2" color="textSecondary">
            {suggestionsQuery.error.message}
          </Typography>
        </Alert>
      </Box>
    )
  }

  return (
    <Stack spacing={3} sx={{ p: 3 }}>
      <PageTabs tabs={LOGICAL_DEVICE_TABS} ariaLabel="Logical devices sections" />
      <PageHeader
        title="Merge suggestions"
        subtitle="Possible duplicate devices detected from shared identifiers."
        help="Review each suggestion and merge or dismiss it."
      />

      {activeSuggestions.length === 0 ? (
        <Box sx={{ textAlign: 'center', py: 6 }}>
          <Typography variant="body1" color="textSecondary">
            No pending merge suggestions.
          </Typography>
        </Box>
      ) : (
        <Stack spacing={2}>
          {activeSuggestions.map((suggestion) => (
            <MergeSuggestionCard
              key={suggestion.id}
              suggestion={suggestion}
              left={
                sideStates.get(suggestion.leftLogicalDeviceId) ?? {
                  status: 'loading',
                  id: suggestion.leftLogicalDeviceId,
                }
              }
              right={
                sideStates.get(suggestion.rightLogicalDeviceId) ?? {
                  status: 'loading',
                  id: suggestion.rightLogicalDeviceId,
                }
              }
              mergeErrorMessage={mergeErrors[suggestion.id] ?? null}
              onMerge={(request) => handleMerge(suggestion.id, request)}
              onDismiss={() => dismissMutation.mutate(suggestion.id)}
            />
          ))}
        </Stack>
      )}
    </Stack>
  )
}
