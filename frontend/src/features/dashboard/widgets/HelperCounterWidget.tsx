import { useMemo } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import AddIcon from '@mui/icons-material/Add'
import RemoveIcon from '@mui/icons-material/Remove'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import CircularProgress from '@mui/material/CircularProgress'
import IconButton from '@mui/material/IconButton'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { useCanChangeHelper } from './useCanChangeHelper'
import { queryKeys } from '../../../lib/queryKeys'
import { type CounterHelperConfig, type Helper, parseHelperConfig } from '../../../contracts/helperContracts'
import type { HelperCounterWidget as HelperCounterWidgetType } from '../types'
import { useReportRemovedTargets } from '../../widget-sdk/react/removedTargetReport'
import { isRemovedTarget } from '../../../lib/missingReferences'
import { helperQueryOptions, useHelperRealtime } from '../../helpers/helperRealtime'

interface Props {
  widget: HelperCounterWidgetType
}

export function HelperCounterWidget({ widget }: Props) {
  const queryClient = useQueryClient()
  useHelperRealtime()

  const { data: helper, isLoading, error } = useQuery({
    queryKey: queryKeys.helper(widget.helperId),
    ...helperQueryOptions,
    queryFn: () => apiClient.helpers.get(widget.helperId),
    enabled: !!widget.helperId,
  })
  const canChange = useCanChangeHelper(helper)

  const config = useMemo<CounterHelperConfig>(
    () => (helper ? (parseHelperConfig(helper.configJson) as CounterHelperConfig) : {}),
    [helper],
  )

  const mutation = useMutation({
    mutationFn: (delta: number) => apiClient.helpers.increment(widget.helperId, { delta }),
    onMutate: async (delta) => {
      await queryClient.cancelQueries({ queryKey: queryKeys.helper(widget.helperId) })
      const previous = queryClient.getQueryData<Helper>(queryKeys.helper(widget.helperId))
      if (previous) {
        const current = Number(previous.valueJson) || 0
        queryClient.setQueryData<Helper>(queryKeys.helper(widget.helperId), {
          ...previous,
          valueJson: String(current + delta),
        })
      }
      return { previous }
    },
    onError: (_error, _delta, ctx) => {
      if (ctx?.previous) {
        queryClient.setQueryData(queryKeys.helper(widget.helperId), ctx.previous)
      }
    },
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.helpersAll })
    },
  })

  const removed = isRemovedTarget(error)
  useReportRemovedTargets(removed ? [{ kind: 'helper', targetId: widget.helperId }] : [])

  if (!widget.helperId) {
    return (
      <Box sx={{ p: 2 }}>
        <Alert severity="warning">Helper not configured</Alert>
      </Box>
    )
  }

  if (isLoading) {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', alignItems: 'center', height: '100%', minHeight: 80 }}>
        <CircularProgress size={20} />
      </Box>
    )
  }

  if (removed) return null

  if (error || !helper) {
    return (
      <Box sx={{ p: 2 }}>
        <Alert severity="error">Helper could not be loaded</Alert>
      </Box>
    )
  }

  const value = Number(helper.valueJson) || 0
  const step = config.defaultIncrement ?? 1

  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', justifyContent: 'center', alignItems: 'center', height: '100%', p: 1.5, gap: 0.5 }}>
      <Typography variant="caption" color="textSecondary">{helper.displayName}</Typography>
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1.5 }}>
        <IconButton
          color="primary"
          onClick={() => mutation.mutate(-step)}
          disabled={mutation.isPending || !canChange}
          aria-label={`Decrement ${helper.name}`}
          data-testid={`helper-counter-dec-${helper.name}`}
        >
          <RemoveIcon />
        </IconButton>
        <Typography variant="h4" sx={{ fontWeight: 700, minWidth: 60, textAlign: 'center' }} data-testid={`helper-counter-value-${helper.name}`}>
          {value}
        </Typography>
        <IconButton
          color="primary"
          onClick={() => mutation.mutate(step)}
          disabled={mutation.isPending || !canChange}
          aria-label={`Increment ${helper.name}`}
          data-testid={`helper-counter-inc-${helper.name}`}
        >
          <AddIcon />
        </IconButton>
      </Box>
      {mutation.error ? <Alert severity="error">{mutation.error.message}</Alert> : null}
    </Box>
  )
}
