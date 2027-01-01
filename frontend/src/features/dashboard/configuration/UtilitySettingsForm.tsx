import Box from '@mui/material/Box'
import TextField from '@mui/material/TextField'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import FormHelperText from '@mui/material/FormHelperText'
import Select from '@mui/material/Select'
import MenuItem from '@mui/material/MenuItem'
import FormControlLabel from '@mui/material/FormControlLabel'
import Checkbox from '@mui/material/Checkbox'
import Typography from '@mui/material/Typography'
import { useQuery } from '@tanstack/react-query'
import { queryKeys } from '../../../lib/queryKeys'
import { apiClient } from '../../../lib/api'
import { utilityGranularitySchema, utilityGroupBySchema } from '../../../contracts/generated/dashboards'
import { UTILITY_GRANULARITY_LABELS, UTILITY_GROUP_BY_LABELS } from '../types'
import { DecimalField } from '../../../components/DecimalField'
import { currencyFieldNote } from '../widgets/utilityCurrency'
import { useInheritedUtilityCurrency } from './useInheritedUtilityCurrency'
import type { UtilityWidget } from '../types'
import type { SettingsFormProps } from '../definitions/widgetDefinition'

export function UtilitySettingsForm({ draft: d, onChange }: SettingsFormProps<UtilityWidget>) {
  const { data: tariffPlans = [] } = useQuery({
    queryKey: queryKeys.utility.tariffs,
    queryFn: ({ signal }) => apiClient.utility.tariffs.list(signal),
  })
  const inheritedCurrency = useInheritedUtilityCurrency(d.tariffPlanId)
  const currencyNote = currencyFieldNote(d.currency, inheritedCurrency)
  const update = (updates: Partial<UtilityWidget>) => onChange({ ...d, ...updates })
  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
      <FormControl fullWidth size="small">
        <InputLabel>Period mode</InputLabel>
        <Select
          value={d.periodMode}
          label="Period mode"
          onChange={(e) => update({ periodMode: e.target.value as UtilityWidget['periodMode'] })}
        >
          <MenuItem value="month">Calendar month</MenuItem>
          <MenuItem value="billingCycle">Billing cycle</MenuItem>
        </Select>
      </FormControl>

      {d.periodMode === 'billingCycle' && d.tariffPlanId !== null && (
        <Typography variant="caption" color="textSecondary">
          The billing cycle starts on the tariff plan&apos;s billing day.
        </Typography>
      )}

      {d.periodMode === 'billingCycle' && d.tariffPlanId === null && (
        <TextField
          label="Billing cycle start day"
          type="number"
          value={d.billingCycleDay}
          onChange={(e) => update({ billingCycleDay: Math.max(1, Math.min(28, Number(e.target.value))) })}
          fullWidth
          slotProps={{ htmlInput: { min: 1, max: 28, step: 1 } }}
          helperText="Day of month when billing cycle starts (1–28)"
        />
      )}

      <FormControl fullWidth size="small">
        <InputLabel>Granularity</InputLabel>
        <Select
          value={d.granularity}
          label="Granularity"
          onChange={(e) => update({ granularity: e.target.value })}
        >
          {utilityGranularitySchema.options.map((g) => (
            <MenuItem key={g} value={g}>{UTILITY_GRANULARITY_LABELS[g]}</MenuItem>
          ))}
        </Select>
      </FormControl>

      <FormControl fullWidth size="small">
        <InputLabel>Group by</InputLabel>
        <Select
          value={d.groupBy}
          label="Group by"
          onChange={(e) => update({ groupBy: e.target.value })}
        >
          {utilityGroupBySchema.options.map((g) => (
            <MenuItem key={g} value={g}>{UTILITY_GROUP_BY_LABELS[g]}</MenuItem>
          ))}
        </Select>
      </FormControl>

      <FormControl fullWidth size="small">
        <InputLabel id="utility-tariff-plan-label">Tariff plan</InputLabel>
        <Select
          labelId="utility-tariff-plan-label"
          value={d.tariffPlanId ?? ''}
          label="Tariff plan"
          onChange={(e) => update({ tariffPlanId: e.target.value === '' ? null : e.target.value })}
        >
          <MenuItem value="">None — usage only, no cost</MenuItem>
          {tariffPlans.map((plan) => (
            <MenuItem key={plan.id} value={plan.id}>
              {plan.name} ({plan.utilityType})
            </MenuItem>
          ))}
        </Select>
        <FormHelperText>
          {tariffPlans.length === 0
            ? 'No tariff plans yet — create one under Energy → Tariff plans to see costs.'
            : 'Costs are priced with this plan. Without one the table shows usage only.'}
        </FormHelperText>
      </FormControl>

      <FormControl fullWidth size="small">
        <InputLabel>Display mode</InputLabel>
        <Select
          value={d.displayMode}
          label="Display mode"
          onChange={(e) => update({ displayMode: e.target.value as UtilityWidget['displayMode'] })}
        >
          <MenuItem value="usage">Usage only</MenuItem>
          <MenuItem value="cost">Cost only</MenuItem>
          <MenuItem value="both">Both</MenuItem>
        </Select>
      </FormControl>

      <FormControlLabel
        control={
          <Checkbox
            checked={d.includeFixedCosts}
            onChange={(e) => update({ includeFixedCosts: e.target.checked })}
          />
        }
        label="Include fixed costs"
      />

      <FormControlLabel
        control={
          <Checkbox
            checked={d.showProjection}
            onChange={(e) => update({ showProjection: e.target.checked })}
          />
        }
        label="Show projection to end of period"
      />

      <FormControlLabel
        control={
          <Checkbox
            checked={d.showComparison}
            onChange={(e) => update({ showComparison: e.target.checked })}
          />
        }
        label="Show comparison with previous period"
      />

      <FormControlLabel
        control={
          <Checkbox
            checked={d.multiMeter}
            onChange={(e) => update({ multiMeter: e.target.checked })}
          />
        }
        label="Multi-meter mode (breakdown by type)"
      />

      <DecimalField
        label="Budget limit"
        value={d.budgetLimit}
        min={0}
        onChange={(value) => update({ budgetLimit: value })}
        fullWidth
        placeholder="Leave empty for no limit"
      />

      <TextField
        label="Currency code (optional)"
        value={d.currency ?? ''}
        onChange={(e) => update({ currency: e.target.value.toUpperCase().slice(0, 3) || undefined })}
        fullWidth
        placeholder={inheritedCurrency.code ?? undefined}
        error={currencyNote.error}
        helperText={currencyNote.text}
        slotProps={{ htmlInput: { maxLength: 3 } }}
      />
    </Box>
  )
}
