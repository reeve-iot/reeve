import Box from '@mui/material/Box'
import { SeriesEditor } from './SeriesEditor'
import { TimeRangeSelect } from './TimeRangeSelect'
import type { HistoricalChartWidget } from '../types'
import type { SettingsFormProps } from '../definitions/widgetDefinition'

export function HistoricalChartSettingsForm({ draft: d, onChange, removedDeviceIds }: SettingsFormProps<HistoricalChartWidget>) {
  const update = (updates: Partial<HistoricalChartWidget>) => onChange({ ...d, ...updates })
  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
      <TimeRangeSelect value={d.timeRangeHours} onChange={(timeRangeHours) => update({ timeRangeHours })} />
      <SeriesEditor
        series={d.series}
        showColor
        removedDeviceIds={removedDeviceIds}
        onChange={(series) => update({ series })}
      />
    </Box>
  )
}
