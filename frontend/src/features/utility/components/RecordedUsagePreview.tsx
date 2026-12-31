import { useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import { formatMoney, formatNumberValue } from '../../../lib/formatNumber'
import { queryKeys } from '../../../lib/queryKeys'
import { usableTimeZone } from '../../home/startGreeting'
import { addDays, dayInZone, startOfDayInZone } from '../householdDays'
import { shortfallSentence } from '../../energy/countedSentences'
import type { HistoricalSensorPreviewRequest, TariffPlanResponse } from '../../../contracts/generated/dashboards'

const DEFAULT_PERIOD_DAYS = 30

function periodOf(fromDay: string, toDay: string, timeZone: string | undefined, now: Date): { fromUtc: string; toUtc: string } | null {
  const from = startOfDayInZone(fromDay, timeZone)
  const dayAfterTo = startOfDayInZone(addDays(toDay, 1), timeZone)
  if (!from || !dayAfterTo) return null
  const to = dayAfterTo < now ? dayAfterTo : now
  return from < to ? { fromUtc: from.toISOString(), toUtc: to.toISOString() } : null
}

interface RecordedUsagePreviewProps {
  plan: TariffPlanResponse
}

export function RecordedUsagePreview({ plan }: RecordedUsagePreviewProps) {
  const homeQuery = useQuery({
    queryKey: queryKeys.home,
    queryFn: ({ signal }) => apiClient.home.get(signal),
    retry: false,
  })
  const timeZone = usableTimeZone(homeQuery.data?.timeZoneId)
  const today = dayInZone(new Date(), timeZone)
  const [pickedFrom, setPickedFrom] = useState<string | null>(null)
  const [pickedTo, setPickedTo] = useState<string | null>(null)
  const fromDay = pickedFrom ?? addDays(today, -DEFAULT_PERIOD_DAYS)
  const toDay = pickedTo ?? today

  const previewMutation = useMutation({
    mutationFn: (payload: HistoricalSensorPreviewRequest) => apiClient.utility.preview.historical(payload),
  })

  const period = periodOf(fromDay, toDay, timeZone, new Date())
  const basis = previewMutation.data?.basis
  const homeShortfall = basis == null ? null : shortfallSentence(basis, previewMutation.data?.silentMeters ?? [])

  const handleCalculate = () => {
    if (!period) return
    previewMutation.mutate({ tariffPlanId: plan.id, wholeHome: true, ...period })
  }

  return (
    <Card variant="outlined">
      <CardContent>
        <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
          Preview from recorded usage
        </Typography>
        <Typography variant="body2" color="textSecondary" sx={{ mb: 2 }}>
          {plan.utilityType === 'Electricity'
            ? "Prices the chosen days with this plan, using what the whole home used."
            : "Prices the chosen days with this plan, using the usage recorded by this utility's meters that count in calculations."}{' '}
          {timeZone ? `Days run in the home's time zone, ${timeZone}.` : "Days run in this browser's time zone while the home has none."}
        </Typography>
        <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2} sx={{ mb: 2 }}>
          <TextField
            label="From date"
            type="date"
            size="small"
            value={fromDay}
            onChange={(e) => setPickedFrom(e.target.value)}
            slotProps={{ inputLabel: { shrink: true } }}
          />
          <TextField
            label="To date"
            type="date"
            size="small"
            value={toDay}
            onChange={(e) => setPickedTo(e.target.value)}
            error={!period}
            helperText={period ? undefined : 'Pick a period that starts before it ends and before now'}
            slotProps={{ inputLabel: { shrink: true } }}
          />
          <Button variant="contained" onClick={handleCalculate} disabled={!period || previewMutation.isPending}>
            Calculate from recorded usage
          </Button>
        </Stack>

        {previewMutation.isSuccess && (
          <Stack spacing={1}>
            <Box sx={{ display: 'flex', justifyContent: 'space-between' }}>
              <Typography>Usage:</Typography>
              <Typography sx={{ fontWeight: 700 }}>
                {previewMutation.data.unit === null
                  ? 'No meter counted'
                  : `${formatNumberValue(previewMutation.data.totalUsage, previewMutation.data.unit)} ${previewMutation.data.unit}`}
              </Typography>
            </Box>
            {homeShortfall !== null && (
              <Typography variant="caption" component="p" color="textSecondary">
                {homeShortfall}
              </Typography>
            )}
            <Box sx={{ display: 'flex', justifyContent: 'space-between' }}>
              <Typography variant="h6">Estimated cost:</Typography>
              <Typography variant="h6" sx={{ fontWeight: 800 }} color="primary">
                {formatMoney(previewMutation.data.estimatedCost, plan.currency)}
              </Typography>
            </Box>
            {previewMutation.data.dataQuality.warnings.map((warning) => (
              <Alert key={warning} severity="warning">
                {warning}
              </Alert>
            ))}
          </Stack>
        )}

        {previewMutation.isError && (
          <Alert severity="error">
            Could not calculate: {previewMutation.error instanceof Error ? previewMutation.error.message : 'Unknown error'}
          </Alert>
        )}
      </CardContent>
    </Card>
  )
}
