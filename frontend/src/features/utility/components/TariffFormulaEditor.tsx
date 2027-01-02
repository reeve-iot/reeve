import { useState } from 'react'
import { useForm, Controller } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import { useMutation } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import Alert from '@mui/material/Alert'
import Stack from '@mui/material/Stack'
import { apiClient } from '../../../lib/api'
import {
  type TariffPlanResponse,
  type UpsertTariffFormulaRequest,
  upsertTariffFormulaRequestSchema,
} from '../../../contracts/generated/dashboards'
import { markForSeeding } from '../../../lib/useSeedQuery'
import { queryKeys } from '../../../lib/queryKeys'
import { queryClient } from '../../../lib/queryClient'

interface TariffFormulaEditorProps {
  plan: TariffPlanResponse
}

export function TariffFormulaEditor({ plan }: TariffFormulaEditorProps) {
  const [validationError, setValidationError] = useState<string | null>(null)
  const [saveError, setSaveError] = useState<string | null>(null)

  const {
    control,
    handleSubmit,
    getValues,
    formState: { isDirty },
  } = useForm<UpsertTariffFormulaRequest>({
    resolver: zodResolver(upsertTariffFormulaRequestSchema),
    defaultValues: {
      variableCostExpression: plan.formula?.variableCostExpression || '',
      fixedCostExpression: plan.formula?.fixedCostExpression || '',
    },
  })

  const upsertMutation = useMutation({
    mutationFn: (data: UpsertTariffFormulaRequest) =>
      apiClient.utility.tariffs.upsertFormula(plan.id, data),
    onSuccess: () => {
      markForSeeding(queryClient, queryKeys.utility.tariff(plan.id))
      setSaveError(null)
    },
    onError: (e) => setSaveError(e instanceof Error ? e.message : String(e)),
  })

  const validateMutation = useMutation({
    mutationFn: (expr: string) => apiClient.utility.tariffs.validateFormula({ expression: expr }),
    onSuccess: (data) => {
      if (!data.isValid) {
        setValidationError(data.errors.join(" "))
      } else {
        setValidationError(null)
      }
    },
    onError: (e) =>
      setValidationError(
        `Could not validate formula: ${e instanceof Error ? e.message : String(e)}`,
      ),
  })

  const handleSave = (data: UpsertTariffFormulaRequest) => {
    upsertMutation.mutate(data)
  }

  const handleValidate = () => {
    validateMutation.mutate(getValues('variableCostExpression'))
    validateMutation.mutate(getValues('fixedCostExpression'))
  }

  return (
    <Box component="form" onSubmit={handleSubmit(handleSave)}>
      <Typography variant="h6" sx={{ fontWeight: 600 }} gutterBottom>
        Formula editor
      </Typography>

      <Stack spacing={3}>
        <Box>
          <Typography variant="subtitle2" gutterBottom>
            Variable cost expression
          </Typography>
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1 }}>
            Evaluated per time bucket. Example: <code>usage_kwh * energy_rate</code>
          </Typography>
          <Controller
            name="variableCostExpression"
            control={control}
            render={({ field }) => (
              <TextField
                {...field}
                multiline
                rows={3}
                fullWidth
                placeholder="e.g. usage_kwh * energy_rate"
                sx={{ fontFamily: 'monospace' }}
              />
            )}
          />
        </Box>

        <Box>
          <Typography variant="subtitle2" gutterBottom>
            Fixed cost expression
          </Typography>
          <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mb: 1 }}>
            Evaluated once per billing period. Example: <code>fixed_fee + subscription_fee</code>
          </Typography>
          <Controller
            name="fixedCostExpression"
            control={control}
            render={({ field }) => (
              <TextField
                {...field}
                multiline
                rows={3}
                fullWidth
                placeholder="e.g. fixed_fee + subscription_fee"
                sx={{ fontFamily: 'monospace' }}
              />
            )}
          />
        </Box>

        {validationError && (
          <Alert severity="error">{validationError}</Alert>
        )}

        {saveError && (
          <Alert severity="error" onClose={() => setSaveError(null)}>
            {saveError}
          </Alert>
        )}

        <Box sx={{ display: 'flex', gap: 2 }}>
          <Button variant="outlined" onClick={handleValidate} disabled={validateMutation.isPending}>
            Validate syntax
          </Button>
          <Button
            type="submit"
            variant="contained"
            disabled={!isDirty || upsertMutation.isPending}
          >
            Save formula
          </Button>
        </Box>
      </Stack>
    </Box>
  )
}
