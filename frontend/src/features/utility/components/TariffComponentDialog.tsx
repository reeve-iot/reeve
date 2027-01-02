import { useState } from 'react'
import { useForm, useWatch, Controller } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import { z } from 'zod'
import { useMutation } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import FormControl from '@mui/material/FormControl'
import FormHelperText from '@mui/material/FormHelperText'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import TextField from '@mui/material/TextField'
import Box from '@mui/material/Box'
import { DecimalField } from '../../../components/DecimalField'
import {
  type TariffPlanResponse,
  type TariffComponentResponse,
  type ComponentType,
  type VariableKind,
  componentTypeSchema,
} from '../../../contracts/generated/dashboards'
import { type UpsertTariffComponentRequest, upsertTariffComponentRequestSchema } from '../../../contracts/utilityContracts'
import { apiClient } from '../../../lib/api'
import { DECIMAL_INVALID_MESSAGE } from '../../../lib/decimal'
import { DecimalGuardContext, useDecimalGuard } from '../../../lib/decimalGuard'
import { componentTypeLabel } from '../tariffVariableKinds'
import { markForSeeding } from '../../../lib/useSeedQuery'
import { queryKeys } from '../../../lib/queryKeys'
import { queryClient } from '../../../lib/queryClient'

const baseFormSchema = upsertTariffComponentRequestSchema.extend({ fixedValue: z.union([z.number(), z.nan()]).nullable() })
type ComponentForm = z.infer<typeof baseFormSchema>

const RATE_KINDS: Record<'PerUsage' | 'PerScheduledUsage', VariableKind[]> = {
  PerUsage: ['Constant'],
  PerScheduledUsage: ['ScheduledCoefficient', 'Constant'],
}

const RATE_HINT: Record<'PerUsage' | 'PerScheduledUsage', string> = {
  PerUsage: 'Pick a fixed-value rate',
  PerScheduledUsage: 'Pick a time-of-day or fixed-value rate',
}

interface PickerOptions {
  usage: string[]
  rate: string[]
}

function isPerUnit(componentType: ComponentType): componentType is 'PerUsage' | 'PerScheduledUsage' {
  return componentType === 'PerUsage' || componentType === 'PerScheduledUsage'
}

function pickerOptions(plan: TariffPlanResponse, componentType: ComponentType, stored?: TariffComponentResponse | null): PickerOptions {
  if (!isPerUnit(componentType)) return { usage: [], rate: [] }
  const ofKinds = (kinds: VariableKind[]) => plan.variables.filter((v) => kinds.includes(v.kind)).map((v) => v.name)
  const withStored = (names: string[], storedName: string | null | undefined) =>
    storedName && !names.includes(storedName) && plan.variables.some((v) => v.name === storedName) ? [...names, storedName] : names
  const usage = ofKinds(['MeasuredUsage'])
  return {
    usage: componentType === 'PerUsage' ? withStored(usage, stored?.usageVariableName) : usage,
    rate: withStored(ofKinds(RATE_KINDS[componentType]), stored?.rateVariableName),
  }
}

function componentFormSchema(plan: TariffPlanResponse, stored?: TariffComponentResponse | null) {
  return baseFormSchema.superRefine((data, ctx) => {
    if (data.componentType.startsWith('Fixed') && (data.fixedValue === null || Number.isNaN(data.fixedValue))) {
      const message = data.fixedValue === null ? 'Enter a value' : DECIMAL_INVALID_MESSAGE
      ctx.addIssue({ code: 'custom', path: ['fixedValue'], message })
    }
    if (!isPerUnit(data.componentType)) return
    const options = pickerOptions(plan, data.componentType, stored)
    if (!data.usageVariableName || !options.usage.includes(data.usageVariableName)) {
      ctx.addIssue({ code: 'custom', path: ['usageVariableName'], message: 'Pick a measured-usage variable' })
    }
    if (!data.rateVariableName || !options.rate.includes(data.rateVariableName)) {
      ctx.addIssue({ code: 'custom', path: ['rateVariableName'], message: RATE_HINT[data.componentType] })
    }
  })
}

interface TariffComponentDialogProps {
  open: boolean
  onClose: () => void
  plan: TariffPlanResponse
  initialData?: TariffComponentResponse | null
}

export function TariffComponentDialog({ open, onClose, plan, initialData }: TariffComponentDialogProps) {
  const [saveError, setSaveError] = useState<string | null>(null)
  const {
    control,
    handleSubmit,
    reset,
    formState: { errors },
  } = useForm<ComponentForm>({
    resolver: zodResolver(componentFormSchema(plan, initialData)),
    defaultValues: initialData
      ? {
          name: initialData.name,
          componentType: initialData.componentType as ComponentType,
          usageVariableName: initialData.usageVariableName,
          rateVariableName: initialData.rateVariableName,
          fixedValue: initialData.fixedValue,
          unit: initialData.unit,
        }
      : {
          name: '',
          componentType: 'PerUsage',
          usageVariableName: null,
          rateVariableName: null,
          fixedValue: 0,
          unit: null,
        },
  })

  const upsertMutation = useMutation({
    mutationFn: (data: UpsertTariffComponentRequest) =>
      apiClient.utility.tariffs.upsertComponent(plan.id, initialData?.id ?? null, data),
    onSuccess: () => {
      markForSeeding(queryClient, queryKeys.utility.tariff(plan.id))
      setSaveError(null)
      onClose()
      reset()
    },
    onError: (e) => setSaveError(`Could not save the component: ${e instanceof Error ? e.message : String(e)}`),
  })

  const decimalGuard = useDecimalGuard()
  const handleSave = (data: UpsertTariffComponentRequest) => {
    if (decimalGuard.blocked) return
    setSaveError(null)
    const perUnit = isPerUnit(data.componentType)
    upsertMutation.mutate({
      ...data,
      usageVariableName: perUnit ? data.usageVariableName : null,
      rateVariableName: perUnit ? data.rateVariableName : null,
      fixedValue: perUnit || (data.fixedValue !== null && Number.isNaN(data.fixedValue)) ? null : data.fixedValue,
    })
  }

  const componentType = useWatch({ control, name: 'componentType' })
  const isFixed = componentType?.startsWith('Fixed')
  const { usage: usageNames, rate: rateNames } = pickerOptions(plan, componentType, initialData)
  const missingVariables = usageNames.length === 0 || rateNames.length === 0

  return (
    <Dialog open={open} onClose={onClose} maxWidth="sm" fullWidth>
      <form onSubmit={handleSubmit(handleSave)}>
        <DialogTitle>{initialData ? 'Edit component' : 'Add component'}</DialogTitle>
        <DecimalGuardContext value={decimalGuard.registry}>
          <DialogContent sx={{ display: 'flex', flexDirection: 'column', gap: 2, pt: 1 }}>
            {saveError && (
              <Alert severity="error" onClose={() => setSaveError(null)}>
                {saveError}
              </Alert>
            )}
            <Controller
              name="name"
              control={control}
              render={({ field }) => (
                <TextField
                  {...field}
                  label="Component name"
                  fullWidth
                  error={!!errors.name}
                  helperText={errors.name?.message}
                />
              )}
            />

            <Controller
              name="componentType"
              control={control}
              render={({ field }) => (
                <FormControl fullWidth error={!!errors.componentType}>
                  <InputLabel id="tariff-component-type-label">Component type</InputLabel>
                  <Select {...field} labelId="tariff-component-type-label" label="Component type">
                    {componentTypeSchema.options.map((t) => (
                      <MenuItem key={t} value={t}>
                        {componentTypeLabel(t)}
                      </MenuItem>
                    ))}
                  </Select>
                  <FormHelperText>{errors.componentType?.message}</FormHelperText>
                </FormControl>
              )}
            />

            {!isFixed && missingVariables && (
              <Alert severity="info">
                {componentType === 'PerScheduledUsage'
                  ? 'A time-of-day component multiplies a measured-usage variable by a time-of-day or fixed-value rate.'
                  : 'A per-unit component multiplies a measured-usage variable by a fixed-value rate.'}{' '}
                Add them under Variables first; this component can only pick variables that already exist.
              </Alert>
            )}

            {isFixed ? (
              <Controller
                name="fixedValue"
                control={control}
                render={({ field }) => (
                  <DecimalField
                    name={field.name}
                    inputRef={field.ref}
                    onBlur={field.onBlur}
                    label="Fixed value"
                    fullWidth
                    error={!!errors.fixedValue}
                    helperText={errors.fixedValue?.message}
                    value={field.value}
                    onChange={field.onChange}
                  />
                )}
              />
            ) : (
              <Box sx={{ display: 'flex', gap: 2 }}>
                <Controller
                  name="usageVariableName"
                  control={control}
                  render={({ field }) => (
                    <FormControl sx={{ flex: 1 }} error={!!errors.usageVariableName}>
                      <InputLabel id="tariff-component-usage-label">Usage variable</InputLabel>
                      <Select
                        {...field}
                        labelId="tariff-component-usage-label"
                        label="Usage variable"
                        value={field.value && usageNames.includes(field.value) ? field.value : ''}
                      >
                        <MenuItem value="">Select variable...</MenuItem>
                        {usageNames.map((name) => (
                          <MenuItem key={name} value={name}>
                            {name}
                          </MenuItem>
                        ))}
                      </Select>
                      <FormHelperText>{errors.usageVariableName?.message}</FormHelperText>
                    </FormControl>
                  )}
                />

                <Controller
                  name="rateVariableName"
                  control={control}
                  render={({ field }) => (
                    <FormControl sx={{ flex: 1 }} error={!!errors.rateVariableName}>
                      <InputLabel id="tariff-component-rate-label">Rate variable</InputLabel>
                      <Select
                        {...field}
                        labelId="tariff-component-rate-label"
                        label="Rate variable"
                        value={field.value && rateNames.includes(field.value) ? field.value : ''}
                      >
                        <MenuItem value="">Select variable...</MenuItem>
                        {rateNames.map((name) => (
                          <MenuItem key={name} value={name}>
                            {name}
                          </MenuItem>
                        ))}
                      </Select>
                      <FormHelperText>{errors.rateVariableName?.message}</FormHelperText>
                    </FormControl>
                  )}
                />
              </Box>
            )}

            <Controller
              name="unit"
              control={control}
              render={({ field }) => (
                <TextField
                  {...field}
                  label="Unit (optional)"
                  fullWidth
                  error={!!errors.unit}
                  helperText={errors.unit?.message}
                  value={field.value || ''}
                />
              )}
            />
          </DialogContent>
        </DecimalGuardContext>
        <DialogActions>
          <Button onClick={onClose}>Cancel</Button>
          <Button type="submit" variant="contained" disabled={decimalGuard.blocked}>
            Save
          </Button>
        </DialogActions>
      </form>
    </Dialog>
  )
}
