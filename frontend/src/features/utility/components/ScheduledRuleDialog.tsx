import { useForm, Controller } from 'react-hook-form'
import { z } from 'zod'
import { zodResolver } from '@hookform/resolvers/zod'
import Button from '@mui/material/Button'
import Dialog from '@mui/material/Dialog'
import DialogActions from '@mui/material/DialogActions'
import DialogContent from '@mui/material/DialogContent'
import DialogTitle from '@mui/material/DialogTitle'
import TextField from '@mui/material/TextField'
import Box from '@mui/material/Box'
import { DecimalField } from '../../../components/DecimalField'
import { DecimalGuardContext, useDecimalGuard } from '../../../lib/decimalGuard'
import {
  type ScheduledCoefficientRuleResponse,
  type UpsertScheduledCoefficientRuleRequest,
  upsertScheduledCoefficientRuleRequestSchema,
} from '../../../contracts/generated/dashboards'

const ruleFormSchema = upsertScheduledCoefficientRuleRequestSchema.extend({
  daysOfWeek: z.string().regex(/^\s*([1-7]\s*(,\s*[1-7]\s*)*)?$/, 'Use day numbers 1-7, comma separated'),
})
type RuleForm = z.infer<typeof ruleFormSchema>

function daysToMask(days: string): number {
  return days
    .split(',')
    .map((day) => day.trim())
    .filter((day) => day.length > 0)
    .reduce((mask, day) => mask | (1 << (Number(day) - 1)), 0)
}

function maskToDays(mask: number): string {
  return [1, 2, 3, 4, 5, 6, 7].filter((day) => (mask & (1 << (day - 1))) !== 0).join(', ')
}

interface ScheduledRuleDialogProps {
  open: boolean
  onClose: () => void
  onSave: (data: UpsertScheduledCoefficientRuleRequest) => void
  initialData?: ScheduledCoefficientRuleResponse | null
}

export function ScheduledRuleDialog({ open, onClose, onSave, initialData }: ScheduledRuleDialogProps) {
  const {
    control,
    handleSubmit,
    reset,
    formState: { errors },
  } = useForm<RuleForm>({
    resolver: zodResolver(ruleFormSchema),
    defaultValues: initialData
      ? {
          priority: initialData.priority,
          daysOfWeek: maskToDays(initialData.daysOfWeek),
          startTime: initialData.startTime,
          endTime: initialData.endTime,
          value: initialData.value,
          validFrom: initialData.validFrom,
          validTo: initialData.validTo,
        }
      : {
          priority: 0,
          daysOfWeek: '',
          startTime: '00:00:00',
          endTime: '23:59:59',
          value: 0,
          validFrom: null,
          validTo: null,
        },
  })

  const decimalGuard = useDecimalGuard()
  const handleSave = (data: RuleForm) => {
    if (decimalGuard.blocked) return
    onSave({ ...data, daysOfWeek: daysToMask(data.daysOfWeek) })
    reset()
  }

  return (
    <Dialog open={open} onClose={onClose} maxWidth="xs" fullWidth>
      <form onSubmit={handleSubmit(handleSave)}>
        <DialogTitle>{initialData ? 'Edit rule' : 'Add rule'}</DialogTitle>
        <DecimalGuardContext value={decimalGuard.registry}>
          <DialogContent sx={{ display: 'flex', flexDirection: 'column', gap: 2, pt: 1 }}>
            <Controller
              name="priority"
              control={control}
              render={({ field }) => (
                <TextField
                  {...field}
                  label="Priority"
                  type="number"
                  fullWidth
                  error={!!errors.priority}
                  helperText={errors.priority?.message || 'Higher priority wins'}
                  onChange={(e) => field.onChange(Number.parseInt(e.target.value))}
                />
              )}
            />

            <Controller
              name="daysOfWeek"
              control={control}
              render={({ field }) => (
                <TextField
                  {...field}
                  label="Days of week (1-7, comma separated)"
                  fullWidth
                  error={!!errors.daysOfWeek}
                  helperText={errors.daysOfWeek?.message || '1=Sun, 2=Mon... Empty = all days'}
                  value={field.value || ''}
                />
              )}
            />

            <Box sx={{ display: 'flex', gap: 2 }}>
              <Controller
                name="startTime"
                control={control}
                render={({ field }) => (
                  <TextField
                    {...field}
                    label="Start time"
                    placeholder="HH:mm:ss"
                    sx={{ flex: 1 }}
                    error={!!errors.startTime}
                    helperText={errors.startTime?.message}
                  />
                )}
              />

              <Controller
                name="endTime"
                control={control}
                render={({ field }) => (
                  <TextField
                    {...field}
                    label="End time"
                    placeholder="HH:mm:ss"
                    sx={{ flex: 1 }}
                    error={!!errors.endTime}
                    helperText={errors.endTime?.message}
                  />
                )}
              />
            </Box>

            <Controller
              name="value"
              control={control}
              render={({ field }) => (
                <DecimalField
                  name={field.name}
                  inputRef={field.ref}
                  onBlur={field.onBlur}
                  label="Value"
                  fullWidth
                  error={!!errors.value}
                  helperText={errors.value ? 'Enter a value' : undefined}
                  value={field.value}
                  onChange={field.onChange}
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
