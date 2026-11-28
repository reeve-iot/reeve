import { useState } from 'react'
import { useMutation } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import Divider from '@mui/material/Divider'
import Grid from '@mui/material/Grid'
import Typography from '@mui/material/Typography'
import Alert from '@mui/material/Alert'
import Stack from '@mui/material/Stack'
import { DecimalField } from '../../../components/DecimalField'
import { DecimalGuardContext, useDecimalGuard } from '../../../lib/decimalGuard'
import { apiClient } from '../../../lib/api'
import { formatMoney } from '../../../lib/formatNumber'
import type { TariffPlanResponse, ManualFormulaPreviewRequest } from '../../../contracts/generated/dashboards'

interface FormulaPreviewProps {
  plan: TariffPlanResponse
}

export function FormulaPreview({ plan }: FormulaPreviewProps) {
  const decimalGuard = useDecimalGuard()
  const [variableValues, setVariableValues] = useState<Record<string, number | null>>({})
  const [scheduledUsages, setScheduledUsages] = useState<Record<string, Record<string, number | null>>>({})

  const previewMutation = useMutation({
    mutationFn: (payload: ManualFormulaPreviewRequest) =>
      apiClient.utility.preview.manual(payload),
  })

  const variables = plan.variables
  const scheduledVars = variables.filter((v) => v.kind === 'ScheduledCoefficient')
  const otherVars = variables.filter((v) => v.kind !== 'ScheduledCoefficient')

  const effectiveValues: Record<string, number | null> = Object.fromEntries(
    otherVars.map((v) => [
      v.name,
      v.name in variableValues ? variableValues[v.name] : v.kind === 'Constant' ? (v.constantValue ?? 0) : 0,
    ]),
  )
  const allNumbers = [
    ...Object.values(effectiveValues),
    ...Object.values(scheduledUsages).flatMap((buckets) => Object.values(buckets)),
  ].every((value) => value !== null && Number.isFinite(value))

  const handleCalculate = () => {
    if (!plan.formula || !allNumbers || decimalGuard.blocked) return

    const scheduledValues: ManualFormulaPreviewRequest['scheduledValues'] = {}
    for (const [varName, buckets] of Object.entries(scheduledUsages)) {
      scheduledValues[varName] = Object.entries(buckets).map(([timeRange, usage]) => {
        const [start, end] = timeRange.split('-')
        return { startTime: start, endTime: end, usage: usage ?? 0 }
      })
    }

    previewMutation.mutate({
      variableCostExpression: plan.formula.variableCostExpression,
      fixedCostExpression: plan.formula.fixedCostExpression,
      variableValues: effectiveValues as Record<string, number>,
      scheduledValues,
    })
  }

  return (
    <DecimalGuardContext value={decimalGuard.registry}>
      <Box>
        <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
          Formula Preview (Manual Inputs)
        </Typography>
        {!plan.formula && (
          <Alert severity="info" sx={{ mb: 2 }}>
            This plan has no formula yet. Save one on the Configuration tab to calculate a result.
          </Alert>
        )}

        <Grid container spacing={3}>
          <Grid size={{ xs: 12, md: 7 }}>
            <Stack spacing={3}>
              {otherVars.length > 0 && (
                <Card variant="outlined">
                  <CardContent>
                    <Typography variant="subtitle2" gutterBottom>Variables</Typography>
                    <Grid container spacing={2}>
                      {otherVars.map((v) => (
                        <Grid size={{ xs: 12, sm: 6 }} key={v.id}>
                          <DecimalField
                            label={v.name}
                            size="small"
                            fullWidth
                            required
                            value={effectiveValues[v.name]}
                            onChange={(value) => setVariableValues((prev) => ({ ...prev, [v.name]: value }))}
                          />
                        </Grid>
                      ))}
                    </Grid>
                  </CardContent>
                </Card>
              )}

              {scheduledVars.map((v) => (
                <Card key={v.id} variant="outlined">
                  <CardContent>
                    <Typography variant="subtitle2" gutterBottom>
                      Scheduled: {v.name} (Usage per bucket)
                    </Typography>
                    <Grid container spacing={2}>
                      {v.rules.map((r) => {
                        const rangeKey = `${r.startTime}-${r.endTime}`
                        return (
                          <Grid size={{ xs: 12, sm: 6 }} key={r.id}>
                            <DecimalField
                              label={`${r.startTime} - ${r.endTime}`}
                              size="small"
                              fullWidth
                              required
                              value={rangeKey in (scheduledUsages[v.name] ?? {}) ? scheduledUsages[v.name][rangeKey] : 0}
                              onChange={(value) =>
                                setScheduledUsages((prev) => ({
                                  ...prev,
                                  [v.name]: { ...(prev[v.name] || {}), [rangeKey]: value },
                                }))
                              }
                            />
                          </Grid>
                        )
                      })}
                    </Grid>
                  </CardContent>
                </Card>
              ))}

              <Button
                variant="contained"
                onClick={handleCalculate}
                disabled={previewMutation.isPending || !plan.formula || !allNumbers || decimalGuard.blocked}
              >
                Calculate result
              </Button>
            </Stack>
          </Grid>

          <Grid size={{ xs: 12, md: 5 }}>
            <Card variant="outlined" sx={{ height: '100%', bgcolor: 'action.hover' }}>
              <CardContent>
                <Typography variant="subtitle1" sx={{ fontWeight: 700 }} gutterBottom>
                  Calculation result
                </Typography>
                <Divider sx={{ mb: 2 }} />

                {previewMutation.isSuccess && (
                  <Stack spacing={2}>
                    <Box sx={{ display: 'flex', justifyContent: 'space-between' }}>
                      <Typography>Variable cost:</Typography>
                      <Typography sx={{ fontWeight: 700 }}>{formatMoney(previewMutation.data.variableCost, plan.currency)}</Typography>
                    </Box>
                    <Box sx={{ display: 'flex', justifyContent: 'space-between' }}>
                      <Typography>Fixed cost:</Typography>
                      <Typography sx={{ fontWeight: 700 }}>{formatMoney(previewMutation.data.fixedCost, plan.currency)}</Typography>
                    </Box>
                    <Divider />
                    <Box sx={{ display: 'flex', justifyContent: 'space-between' }}>
                      <Typography variant="h6">Total estimate:</Typography>
                      <Typography variant="h6" sx={{ fontWeight: 800 }} color="primary">
                        {formatMoney(previewMutation.data.totalCost, plan.currency)}
                      </Typography>
                    </Box>

                    {previewMutation.data.errorMessage && (
                      <Alert severity="error" sx={{ mt: 2 }}>
                        {previewMutation.data.errorMessage}
                      </Alert>
                    )}
                  </Stack>
                )}

                {previewMutation.isError && (
                  <Alert severity="error" sx={{ mt: 2 }}>
                    Failed to calculate:{' '}
                    {previewMutation.error instanceof Error
                      ? previewMutation.error.message
                      : 'Unknown error'}
                  </Alert>
                )}

                {previewMutation.isIdle && (
                  <Typography color="textSecondary" align="center" sx={{ py: 8 }}>
                    Enter values and click Calculate to see results.
                  </Typography>
                )}

                {previewMutation.isPending && (
                  <Typography align="center" sx={{ py: 8 }}>Calculating...</Typography>
                )}
              </CardContent>
            </Card>
          </Grid>
        </Grid>
      </Box>
    </DecimalGuardContext>
  )
}
