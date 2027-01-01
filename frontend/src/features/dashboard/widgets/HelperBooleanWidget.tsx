import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import CircularProgress from '@mui/material/CircularProgress'
import FormControlLabel from '@mui/material/FormControlLabel'
import Switch from '@mui/material/Switch'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { useCanChangeHelper } from './useCanChangeHelper'
import { queryKeys } from '../../../lib/queryKeys'
import type { HelperBooleanWidget as HelperBooleanWidgetType } from '../types'
import { useReportRemovedTargets } from '../../widget-sdk/react/removedTargetReport'
import { isRemovedTarget } from '../../../lib/missingReferences'
import type { Helper } from '../../../contracts/helperContracts'
import { helperQueryOptions, useHelperRealtime } from '../../helpers/helperRealtime'

interface Props {
  widget: HelperBooleanWidgetType
}

export function HelperBooleanWidget({ widget }: Props) {
  const queryClient = useQueryClient()
  useHelperRealtime()

  const { data: helper, isLoading, error } = useQuery({
    queryKey: queryKeys.helper(widget.helperId),
    ...helperQueryOptions,
    queryFn: () => apiClient.helpers.get(widget.helperId),
    enabled: !!widget.helperId,
  })
  const canChange = useCanChangeHelper(helper)

  const mutation = useMutation({
    mutationFn: (next: boolean) =>
      apiClient.helpers.setValue(widget.helperId, { valueJson: next ? 'true' : 'false' }),
    onMutate: async (next) => {
      await queryClient.cancelQueries({ queryKey: queryKeys.helper(widget.helperId) })
      const previous = queryClient.getQueryData<Helper>(queryKeys.helper(widget.helperId))
      if (previous) {
        queryClient.setQueryData<Helper>(queryKeys.helper(widget.helperId), {
          ...previous,
          valueJson: next ? 'true' : 'false',
        })
      }
      return { previous }
    },
    onError: (_error, _next, ctx) => {
      if (ctx?.previous) {
        queryClient.setQueryData(queryKeys.helper(widget.helperId), ctx.previous)
      }
    },
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: ['helpers'] })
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

  const isOn = helper.valueJson.trim() === 'true'

  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', justifyContent: 'center', height: '100%', p: 1.5, gap: 0.5 }}>
      <Typography variant="caption" color="textSecondary">
        {helper.name}
      </Typography>
      <FormControlLabel
        control={(
          <Switch
            checked={isOn}
            onChange={(event) => mutation.mutate(event.target.checked)}
            disabled={mutation.isPending || !canChange}
            data-testid={`helper-bool-switch-${helper.name}`}
          />
        )}
        label={helper.displayName}
      />
      {mutation.error ? <Alert severity="error">{mutation.error.message}</Alert> : null}
    </Box>
  )
}
