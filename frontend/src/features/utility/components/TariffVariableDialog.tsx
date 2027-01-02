import { useState } from 'react'
import { useForm, useWatch, Controller } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import { z } from 'zod'
import { useMutation, useQuery } from '@tanstack/react-query'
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
import { DecimalField } from '../../../components/DecimalField'
import {
  type TariffVariableResponse,
  type UtilityType,
  variableKindSchema,
} from '../../../contracts/generated/dashboards'
import { type UpsertTariffVariableRequest, upsertTariffVariableRequestSchema } from '../../../contracts/utilityContracts'
import { apiClient } from '../../../lib/api'
import { DECIMAL_INVALID_MESSAGE } from '../../../lib/decimal'
import { DecimalGuardContext, useDecimalGuard } from '../../../lib/decimalGuard'
import { queryKeys } from '../../../lib/queryKeys'
import {
  meterMappingJson,
  readMeterMapping,
  variableKindDescription,
  variableKindLabel,
} from '../tariffVariableKinds'
import { markForSeeding } from '../../../lib/useSeedQuery'
import { queryClient } from '../../../lib/queryClient'

const KINDS_WITH_VALUE: ReadonlySet<string> = new Set(['Constant', 'ScheduledCoefficient'])

const variableFormSchema = upsertTariffVariableRequestSchema
  .extend({ constantValue: z.union([z.number(), z.nan()]).nullable() })
  .superRefine((data, ctx) => {
    if (KINDS_WITH_VALUE.has(data.kind) && (data.constantValue === null || Number.isNaN(data.constantValue))) {
      const message = data.constantValue === null ? 'Enter a value' : DECIMAL_INVALID_MESSAGE
      ctx.addIssue({ code: 'custom', path: ['constantValue'], message })
    }
  })
type VariableForm = z.infer<typeof variableFormSchema>

const ALL_METERS = 'all-meters'
const UNREADABLE_MAPPING = 'unreadable'

interface TariffVariableDialogProps {
  open: boolean
  onClose: () => void
  planId: string
  utilityType?: UtilityType
  initialData?: TariffVariableResponse | null
}

export function TariffVariableDialog({ open, onClose, planId, utilityType, initialData }: TariffVariableDialogProps) {
  const [saveError, setSaveError] = useState<string | null>(null)
  const {
    control,
    handleSubmit,
    reset,
    formState: { errors },
  } = useForm<VariableForm>({
    resolver: zodResolver(variableFormSchema),
    defaultValues: initialData
      ? {
          name: initialData.name,
          kind: initialData.kind,
          unit: initialData.unit,
          constantValue: initialData.constantValue,
          mappingConfigJson: initialData.mappingConfigJson,
        }
      : {
          name: '',
          kind: 'Constant',
          unit: '',
          constantValue: 0,
          mappingConfigJson: null,
        },
  })

  const upsertMutation = useMutation({
    mutationFn: (data: UpsertTariffVariableRequest) =>
      apiClient.utility.tariffs.upsertVariable(planId, initialData?.id ?? null, data),
    onSuccess: () => {
      markForSeeding(queryClient, queryKeys.utility.tariff(planId))
      setSaveError(null)
      onClose()
      reset()
    },
    onError: (e) => setSaveError(e instanceof Error ? e.message : String(e)),
  })

  const decimalGuard = useDecimalGuard()
  const handleSave = (data: UpsertTariffVariableRequest) => {
    if (decimalGuard.blocked) return
    setSaveError(null)
    const constantValue = data.constantValue !== null && Number.isNaN(data.constantValue) ? null : data.constantValue
    upsertMutation.mutate({
      ...data,
      constantValue,
      mappingConfigJson: data.kind === 'MeasuredUsage' ? data.mappingConfigJson : null,
    })
  }

  const kind = useWatch({ control, name: 'kind' })
  const metersQuery = useQuery({
    queryKey: queryKeys.utility.meters,
    queryFn: ({ signal }) => apiClient.utility.meters.list(signal),
    enabled: open && kind === 'MeasuredUsage',
  })

  return (
    <Dialog open={open} onClose={onClose} maxWidth="sm" fullWidth>
      <form onSubmit={handleSubmit(handleSave)}>
        <DialogTitle>{initialData ? 'Edit variable' : 'Add variable'}</DialogTitle>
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
                  label="Variable name (e.g. energy_rate)"
                  fullWidth
                  error={!!errors.name}
                  helperText={errors.name?.message}
                  disabled={!!initialData}
                />
              )}
            />

            <Controller
              name="kind"
              control={control}
              render={({ field }) => (
                <FormControl fullWidth error={!!errors.kind}>
                  <InputLabel id="tariff-variable-kind-label">Variable kind</InputLabel>
                  <Select {...field} labelId="tariff-variable-kind-label" label="Variable kind">
                    {variableKindSchema.options.map((k) => (
                      <MenuItem key={k} value={k}>
                        {variableKindLabel(k)}
                      </MenuItem>
                    ))}
                  </Select>
                  <FormHelperText>{errors.kind?.message ?? variableKindDescription(field.value)}</FormHelperText>
                </FormControl>
              )}
            />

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

            {(kind === 'Constant' || kind === 'ScheduledCoefficient') && (
              <Controller
                name="constantValue"
                control={control}
                render={({ field }) => (
                  <DecimalField
                    name={field.name}
                    inputRef={field.ref}
                    onBlur={field.onBlur}
                    label={kind === 'Constant' ? 'Value' : 'Default value'}
                    fullWidth
                    error={!!errors.constantValue}
                    helperText={errors.constantValue?.message}
                    value={field.value}
                    onChange={field.onChange}
                  />
                )}
              />
            )}

            {kind === 'MeasuredUsage' && (
              <Controller
                name="mappingConfigJson"
                control={control}
                render={({ field }) => {
                  const mapping = readMeterMapping(field.value)
                  const mappedId = mapping.kind === 'meter' ? mapping.meterId : null
                  const meters = (metersQuery.data ?? []).filter(
                    (m) => !utilityType || m.utilityType === utilityType || m.id.toLowerCase() === mappedId,
                  )
                  const mappedMeter = meters.find((m) => m.id.toLowerCase() === mappedId)
                  const selected =
                    mapping.kind === 'unreadable' ? UNREADABLE_MAPPING : (mappedMeter?.id ?? mappedId ?? ALL_METERS)
                  const missing = mappedId !== null && mappedMeter === undefined
                  return (
                    <FormControl fullWidth error={!!errors.mappingConfigJson || mapping.kind === 'unreadable'}>
                      <InputLabel id="tariff-variable-meter-label">Meter</InputLabel>
                      <Select
                        labelId="tariff-variable-meter-label"
                        label="Meter"
                        name={field.name}
                        inputRef={field.ref}
                        onBlur={field.onBlur}
                        value={selected}
                        onChange={(e) => {
                          if (e.target.value !== UNREADABLE_MAPPING)
                            field.onChange(meterMappingJson(e.target.value === ALL_METERS ? null : e.target.value))
                        }}
                      >
                        {mapping.kind === 'unreadable' && <MenuItem value={UNREADABLE_MAPPING}>Unreadable mapping</MenuItem>}
                        <MenuItem value={ALL_METERS}>Every meter in the report</MenuItem>
                        {meters.map((m) => (
                          <MenuItem key={m.id} value={m.id}>
                            {m.locationName ? `${m.name} (${m.locationName})` : m.name}
                          </MenuItem>
                        ))}
                        {missing && (
                          <MenuItem value={selected}>{metersQuery.isPending ? 'Loading meters…' : 'A deleted meter'}</MenuItem>
                        )}
                      </Select>
                      <FormHelperText>
                        {mapping.kind === 'unreadable'
                          ? 'The saved mapping names no meter, so this variable counts as 0. Pick a meter.'
                          : metersQuery.isError
                            ? 'Could not load the meters.'
                            : 'The meter whose usage this variable stands for. "Every meter" counts the usage of every meter the report or preview covers.'}
                      </FormHelperText>
                    </FormControl>
                  )
                }}
              />
            )}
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
