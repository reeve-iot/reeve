import { useMemo, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import CircularProgress from '@mui/material/CircularProgress'
import Slider from '@mui/material/Slider'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { useCanChangeHelper } from './useCanChangeHelper'
import { queryKeys } from '../../../lib/queryKeys'
import { type Helper, type NumberHelperConfig, parseHelperConfig } from '../../../contracts/helperContracts'
import type { HelperNumberWidget as HelperNumberWidgetType } from '../types'
import { useReportRemovedTargets } from '../../widget-sdk/react/removedTargetReport'
import { isRemovedTarget } from '../../../lib/missingReferences'
import { DecimalField } from '../../../components/DecimalField'
import { canonicalDecimalText } from '../../../lib/decimal'
import { DecimalGuardContext, useDecimalGuard } from '../../../lib/decimalGuard'
import { helperQueryOptions, useHelperRealtime } from '../../helpers/helperRealtime'

interface Props {
  widget: HelperNumberWidgetType
}

export function HelperNumberWidget({ widget }: Props) {
  const queryClient = useQueryClient()
  useHelperRealtime()

  const { data: helper, isLoading, error } = useQuery({
    queryKey: queryKeys.helper(widget.helperId),
    ...helperQueryOptions,
    queryFn: () => apiClient.helpers.get(widget.helperId),
    enabled: !!widget.helperId,
  })
  const canChange = useCanChangeHelper(helper)

  const canonicalValue = helper?.valueJson ?? ''
  const [draftState, setDraftState] = useState<{ value: number | null; synced: string }>({ value: null, synced: '' })
  if (draftState.synced !== canonicalValue) {
    setDraftState({ value: canonicalValue.trim() === '' ? null : Number(canonicalValue), synced: canonicalValue })
  }
  const draft = draftState.value
  const inputGuard = useDecimalGuard()
  const setDraft = (value: number | null) => setDraftState((prev) => ({ ...prev, value }))

  const config = useMemo<NumberHelperConfig>(
    () => (helper ? (parseHelperConfig(helper.configJson) as NumberHelperConfig) : {}),
    [helper],
  )

  const mutation = useMutation({
    mutationFn: (valueJson: string) => apiClient.helpers.setValue(widget.helperId, { valueJson }),
    onMutate: async (next) => {
      await queryClient.cancelQueries({ queryKey: queryKeys.helper(widget.helperId) })
      const previous = queryClient.getQueryData<Helper>(queryKeys.helper(widget.helperId))
      if (previous) {
        queryClient.setQueryData<Helper>(queryKeys.helper(widget.helperId), { ...previous, valueJson: next })
      }
      return { previous }
    },
    onError: (_error, _value, ctx) => {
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

  const numericValue = Number(helper.valueJson)
  const hasMinMax = typeof config.min === 'number' && typeof config.max === 'number'

  const submit = (value: number | null) => {
    if (value === null || !Number.isFinite(value) || inputGuard.blocked) return
    const canonical = canonicalDecimalText(value)
    if (canonical === helper.valueJson) return
    mutation.mutate(canonical)
  }

  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', justifyContent: 'center', height: '100%', p: 1.5, gap: 0.5 }}>
      <Typography variant="caption" color="textSecondary">{helper.displayName}</Typography>
      <Typography variant="h6" sx={{ fontWeight: 700 }}>
        {Number.isFinite(numericValue) ? numericValue : '—'}
        {config.unit ? <Typography variant="body2" component="span" sx={{ ml: 0.5 }} color="textSecondary">{config.unit}</Typography> : null}
      </Typography>

      {hasMinMax ? (
        <Stack spacing={1} sx={{ mt: 1 }}>
          <Slider
            value={Number.isFinite(numericValue) ? numericValue : (config.min ?? 0)}
            min={config.min ?? 0}
            max={config.max ?? 100}
            step={config.step ?? undefined}
            disabled={mutation.isPending || !canChange}
            onChange={(_event, value) => {
              if (typeof value === 'number') setDraft(value)
            }}
            onChangeCommitted={(_event, value) => {
              if (typeof value === 'number') submit(value)
            }}
            valueLabelDisplay="auto"
            data-testid={`helper-number-slider-${helper.name}`}
          />
        </Stack>
      ) : (
        <DecimalGuardContext value={inputGuard.registry}>
          <DecimalField
            size="small"
            value={draft}
            onChange={setDraft}
            min={config.min}
            max={config.max}
            onBlur={() => submit(draft)}
            onKeyDown={(event) => {
              if (event.key === 'Enter') {
                submit(draft)
                ;(event.target as HTMLInputElement).blur()
              }
            }}
            disabled={mutation.isPending || !canChange}
            data-testid={`helper-number-input-${helper.name}`}
            sx={{ mt: 1 }}
          />
        </DecimalGuardContext>
      )}

      {mutation.error ? <Alert severity="error">{mutation.error.message}</Alert> : null}
    </Box>
  )
}
