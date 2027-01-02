import { useForm, Controller } from 'react-hook-form'
import { zodResolver } from '@hookform/resolvers/zod'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import CircularProgress from '@mui/material/CircularProgress'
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
import Typography from '@mui/material/Typography'
import { type CreateTariffPlanRequest, createTariffPlanRequestSchema } from '../../../contracts/utilityContracts'
import {
  type TariffPlanResponse,
  tariffModeSchema,
  utilityTypeSchema,
} from '../../../contracts/generated/dashboards'
import { queryKeys } from '../../../lib/queryKeys'
import { apiClient } from '../../../lib/api'
import { useSeedQuery } from '../../../lib/useSeedQuery'

interface TariffPlanDialogProps {
  open: boolean
  onClose: () => void
  onSave: (data: CreateTariffPlanRequest) => void
  initialData?: TariffPlanResponse | null
  saving?: boolean
  saveError?: string | null
}

export function TariffPlanDialog({ open, onClose, onSave, initialData, saving = false, saveError = null }: TariffPlanDialogProps) {
  const homeQuery = useSeedQuery({
    queryKey: queryKeys.home,
    queryFn: ({ signal }) => apiClient.home.get(signal),
    enabled: open && !initialData,
    retry: false,
  })
  const waitingForHome = !initialData && homeQuery.isPending
  return (
    <Dialog open={open} onClose={onClose} maxWidth="sm" fullWidth>
      {waitingForHome ? (
        <DialogContent sx={{ display: 'flex', justifyContent: 'center', py: 4 }}>
          <CircularProgress size={24} aria-label="Loading the home's currency" />
        </DialogContent>
      ) : (
        <TariffPlanForm
          onClose={onClose}
          onSave={onSave}
          initialData={initialData}
          homeCurrency={homeQuery.data?.currency?.trim() ?? ''}
          saving={saving}
          saveError={saveError}
        />
      )}
    </Dialog>
  )
}

function TariffPlanForm({
  onClose,
  onSave,
  initialData,
  homeCurrency,
  saving,
  saveError,
}: Omit<TariffPlanDialogProps, 'open'> & { homeCurrency: string }) {
  const {
    control,
    handleSubmit,
    reset,
    formState: { errors },
  } = useForm<CreateTariffPlanRequest>({
    resolver: zodResolver(createTariffPlanRequestSchema),
    defaultValues: initialData
      ? {
          name: initialData.name,
          utilityType: initialData.utilityType,
          currency: initialData.currency,
          mode: initialData.mode,
          validFrom: initialData.validFrom,
          validTo: initialData.validTo,
          billingPeriodStartDay: initialData.billingPeriodStartDay,
        }
      : {
          name: '',
          utilityType: 'Electricity',
          currency: homeCurrency,
          mode: 'SimpleComponents',
          validFrom: null,
          validTo: null,
          billingPeriodStartDay: 1,
        },
  })

  const handleSave = (data: CreateTariffPlanRequest) => {
    onSave(data)
    if (!initialData) reset()
  }

  return (
    <form onSubmit={handleSubmit(handleSave)}>
      <DialogTitle>{initialData ? 'Edit tariff plan' : 'Create tariff plan'}</DialogTitle>
      <DialogContent sx={{ display: 'flex', flexDirection: 'column', gap: 2, pt: 1 }}>
        {saveError && <Alert severity="error">{saveError}</Alert>}
        <Controller
          name="name"
          control={control}
          render={({ field }) => (
            <TextField
              {...field}
              label="Plan name"
              fullWidth
              error={!!errors.name}
              helperText={errors.name?.message}
            />
          )}
        />

        <Box sx={{ display: 'flex', gap: 2 }}>
          <Controller
            name="utilityType"
            control={control}
            render={({ field }) => (
              <FormControl sx={{ flex: 1 }} error={!!errors.utilityType}>
                <InputLabel>Utility type</InputLabel>
                <Select {...field} label="Utility type">
                  {utilityTypeSchema.options.map((type) => (
                    <MenuItem key={type} value={type}>
                      {type}
                    </MenuItem>
                  ))}
                </Select>
                <FormHelperText>{errors.utilityType?.message}</FormHelperText>
              </FormControl>
            )}
          />

          <Controller
            name="currency"
            control={control}
            render={({ field }) => (
              <TextField
                {...field}
                label="Currency"
                sx={{ flex: 1 }}
                error={!!errors.currency}
                helperText={errors.currency ? 'Enter the currency code, e.g. EUR' : 'ISO 4217 code, e.g. EUR or PLN.'}
              />
            )}
          />
        </Box>

        {!initialData && (
          <Controller
            name="mode"
            control={control}
            render={({ field }) => (
              <FormControl fullWidth error={!!errors.mode}>
                <InputLabel>Calculation mode</InputLabel>
                <Select {...field} label="Calculation mode">
                  {tariffModeSchema.options.map((mode) => (
                    <MenuItem key={mode} value={mode}>
                      {mode === 'SimpleComponents' ? 'Simple components' : 'Advanced formula'}
                    </MenuItem>
                  ))}
                </Select>
                <FormHelperText>{errors.mode?.message}</FormHelperText>
              </FormControl>
            )}
          />
        )}

        <Typography variant="subtitle2" sx={{ mt: 1 }}>
          Billing period
        </Typography>

        <Controller
          name="billingPeriodStartDay"
          control={control}
          render={({ field }) => (
            <TextField
              {...field}
              label="Start day (1-28)"
              type="number"
              fullWidth
              onChange={(e) => field.onChange(Number.parseInt(e.target.value))}
              error={!!errors.billingPeriodStartDay}
              helperText={errors.billingPeriodStartDay?.message || 'Day of month when the billing period starts.'}
            />
          )}
        />
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Cancel</Button>
        <Button type="submit" variant="contained" disabled={saving}>
          Save
        </Button>
      </DialogActions>
    </form>
  )
}
