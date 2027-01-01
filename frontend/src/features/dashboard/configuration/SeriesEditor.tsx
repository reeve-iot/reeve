import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import IconButton from '@mui/material/IconButton'
import Typography from '@mui/material/Typography'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import Select from '@mui/material/Select'
import MenuItem from '@mui/material/MenuItem'
import TextField from '@mui/material/TextField'
import Autocomplete from '@mui/material/Autocomplete'
import Alert from '@mui/material/Alert'
import DeleteIcon from '@mui/icons-material/Delete'
import AddIcon from '@mui/icons-material/Add'
import { useQuery } from '@tanstack/react-query'
import { queryKeys } from '../../../lib/queryKeys'
import { apiClient } from '../../../lib/api'
import type { ChartSeriesConfig } from '../types'
import { pickMostDistantColor } from '../widgets/chartColors'

interface SeriesEditorProps {
  series: ChartSeriesConfig[]
  showColor?: boolean
  removedDeviceIds?: ReadonlySet<string>
  onChange: (series: ChartSeriesConfig[]) => void
}

export function SeriesEditor({ series, showColor = true, removedDeviceIds, onChange }: SeriesEditorProps) {
  const { data: properties, isLoading } = useQuery({
    queryKey: queryKeys.analyticsProperties,
    queryFn: ({ signal }) => apiClient.analytics.getNumericProperties(signal),
    staleTime: 300_000,
  })

  const handleAdd = () => {
    const nextColor = showColor
      ? pickMostDistantColor(series.map((item) => item.color).filter((color): color is string => color !== null))
      : null
    const newSeries: ChartSeriesConfig = {
      id: crypto.randomUUID(),
      deviceId: '',
      metricName: '',
      color: nextColor,
    }
    onChange([...series, newSeries])
  }

  const handleRemove = (id: string) => {
    onChange(series.filter((s) => s.id !== id))
  }

  const handleChange = (id: string, updates: Partial<ChartSeriesConfig>) => {
    onChange(series.map((s) => (s.id === id ? { ...s, ...updates } : s)))
  }

  const propertyOptions = properties ?? []

  const uniqueDevices = Array.from(new Map(propertyOptions.map((p) => [p.deviceId, p.deviceFriendlyName])).entries())

  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 1 }}>
      <Typography variant="subtitle2">Series</Typography>
      {series.map((s, index) => {
        const deviceProps = propertyOptions.filter((p) => p.deviceId === s.deviceId)

        return (
          <Box
            key={s.id}
            sx={{
              display: 'flex',
              flexDirection: 'column',
              gap: 1,
              p: 1.5,
              border: '1px solid',
              borderColor: 'divider',
              borderRadius: 1,
            }}
          >
            <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
              <Typography variant="caption" color="textSecondary">
                Series {index + 1}
              </Typography>
              <IconButton size="small" onClick={() => handleRemove(s.id)} color="error">
                <DeleteIcon fontSize="small" />
              </IconButton>
            </Box>

            {removedDeviceIds?.has(s.deviceId) && (
              <Alert severity="warning" data-testid="series-device-removed" sx={{ py: 0 }}>
                Removed device. Pick another device or remove this series.
              </Alert>
            )}

            <Autocomplete
              size="small"
              loading={isLoading}
              options={uniqueDevices}
              getOptionLabel={([, name]) => name}
              getOptionKey={([id]) => id}
              value={uniqueDevices.find(([id]) => id === s.deviceId) ?? null}
              onChange={(_, value) => {
                handleChange(s.id, { deviceId: value?.[0] ?? '', metricName: '' })
              }}
              renderInput={(params) => <TextField {...params} label="Device" size="small" />}
              isOptionEqualToValue={([id], [vid]) => id === vid}
            />

            <FormControl size="small" fullWidth disabled={!s.deviceId || deviceProps.length === 0}>
              <InputLabel>Property</InputLabel>
              <Select
                value={s.metricName}
                label="Property"
                onChange={(e) => handleChange(s.id, { metricName: e.target.value })}
              >
                {deviceProps.map((p) => (
                  <MenuItem key={p.metricName} value={p.metricName}>
                    {p.displayName}{p.unit ? ` (${p.unit})` : ''}
                  </MenuItem>
                ))}
              </Select>
            </FormControl>

            {showColor && (
              <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
                <Typography variant="caption" color="textSecondary" sx={{ flexShrink: 0 }}>
                  Color:
                </Typography>
                <input
                  type="color"
                  value={s.color ?? '#2196f3'}
                  onChange={(e) => handleChange(s.id, { color: e.target.value })}
                  style={{ width: 40, height: 28, cursor: 'pointer', border: 'none', padding: 0 }}
                />
                <Button
                  size="small"
                  variant="text"
                  onClick={() =>
                    handleChange(s.id, {
                      color: pickMostDistantColor(
                        series
                          .filter((item) => item.id !== s.id)
                          .map((item) => item.color)
                          .filter((color): color is string => color !== null),
                      ),
                    })
                  }
                >
                  Auto
                </Button>
              </Box>
            )}
          </Box>
        )
      })}

      {series.length < 10 && (
        <Button size="small" startIcon={<AddIcon />} onClick={handleAdd} variant="outlined">
          Add series
        </Button>
      )}
    </Box>
  )
}
