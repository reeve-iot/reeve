import Box from '@mui/material/Box'
import FormControlLabel from '@mui/material/FormControlLabel'
import Checkbox from '@mui/material/Checkbox'
import FormGroup from '@mui/material/FormGroup'
import Typography from '@mui/material/Typography'
import { STAT_METRIC_LABELS, type StatMetric } from '../types'
import { SeriesEditor } from './SeriesEditor'
import { TimeRangeSelect } from './TimeRangeSelect'
import type { StatisticsTableWidget } from '../types'
import type { SettingsFormProps } from '../definitions/widgetDefinition'

export function StatisticsTableSettingsForm({ draft: d, onChange, removedDeviceIds }: SettingsFormProps<StatisticsTableWidget>) {
  const update = (updates: Partial<StatisticsTableWidget>) => onChange({ ...d, ...updates })
  const allMetrics = Object.keys(STAT_METRIC_LABELS) as StatMetric[]
  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
      <TimeRangeSelect value={d.timeRangeHours} onChange={(timeRangeHours) => update({ timeRangeHours })} />
      <Box>
        <Typography variant="subtitle2" gutterBottom>
          Metrics
        </Typography>
        <FormGroup sx={{ display: 'flex', flexDirection: 'row', flexWrap: 'wrap' }}>
          {allMetrics.map((m) => (
            <FormControlLabel
              key={m}
              control={
                <Checkbox
                  size="small"
                  checked={d.metrics.includes(m)}
                  onChange={(e) => {
                    const next = e.target.checked
                      ? [...d.metrics, m]
                      : d.metrics.filter((x) => x !== m)
                    update({ metrics: next })
                  }}
                />
              }
              label={STAT_METRIC_LABELS[m]}
              sx={{ width: '50%' }}
            />
          ))}
        </FormGroup>
      </Box>
      <SeriesEditor
        series={d.series}
        showColor={false}
        removedDeviceIds={removedDeviceIds}
        onChange={(series) => update({ series })}
      />
    </Box>
  )
}
