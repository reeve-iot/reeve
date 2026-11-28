import { useState } from 'react'
import Dialog from '@mui/material/Dialog'
import DialogTitle from '@mui/material/DialogTitle'
import DialogContent from '@mui/material/DialogContent'
import DialogActions from '@mui/material/DialogActions'
import Button from '@mui/material/Button'
import TextField from '@mui/material/TextField'
import Box from '@mui/material/Box'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import FormHelperText from '@mui/material/FormHelperText'
import Select from '@mui/material/Select'
import MenuItem from '@mui/material/MenuItem'
import FormControlLabel from '@mui/material/FormControlLabel'
import Checkbox from '@mui/material/Checkbox'
import FormGroup from '@mui/material/FormGroup'
import RadioGroup from '@mui/material/RadioGroup'
import Radio from '@mui/material/Radio'
import FormLabel from '@mui/material/FormLabel'
import Typography from '@mui/material/Typography'
import Divider from '@mui/material/Divider'
import IconButton from '@mui/material/IconButton'
import AddIcon from '@mui/icons-material/Add'
import DeleteIcon from '@mui/icons-material/Delete'
import ArrowUpwardIcon from '@mui/icons-material/ArrowUpward'
import ArrowDownwardIcon from '@mui/icons-material/ArrowDownward'
import { useQuery } from '@tanstack/react-query'
import type {
  Widget,
  DeviceWidget,
  TextWidget,
  ClockWidget,
  StatCardWidget,
  ImageWidget,
  LinkWidget,
  HistoricalChartWidget,
  StatisticsTableWidget,
  MapWidget,
  CameraWidget,
  CameraEntry,
  UtilityWidget,
  SceneWidget,
  WeatherWidget,
  RoomSummaryWidget,
  HelperBooleanWidget,
  HelperNumberWidget,
  HelperCounterWidget,
  TimeRangeHours,
  StatMetric,
} from '../types'
import { utilityGranularitySchema, utilityGroupBySchema } from '../../../contracts/generated/dashboards'
import { STAT_METRIC_LABELS, TIME_RANGE_LABELS, UTILITY_GRANULARITY_LABELS, UTILITY_GROUP_BY_LABELS } from '../types'
import { queryKeys } from '../../../lib/queryKeys'
import { apiClient } from '../../../lib/api'
import { SeriesEditor } from './SeriesEditor'
import { CustomWidgetConfigForm } from './custom/CustomWidgetConfigForm'
import { CustomWidgetDataBindingsForm, type DataBindingDefinition } from './custom/CustomWidgetDataBindingsForm'
import { useCustomWidgetManifest } from './custom/useCustomWidgetManifest'
import { useInstalledWidgetChoices } from '../../widgets/installedWidgetOptions'
import CircularProgress from '@mui/material/CircularProgress'
import Alert from '@mui/material/Alert'
import Switch from '@mui/material/Switch'
import { CustomWidgetRunner } from './custom/CustomWidgetRunner'
import type { CustomWidget as CustomWidgetType } from '../types'
import { typedDevicesQueryOptions } from '../../devices/typedDevicesQuery'
import { DecimalField } from '../../../components/DecimalField'
import { DecimalGuardContext, useDecimalGuard } from '../../../lib/decimalGuard'
import { currencyFieldNote, useInheritedUtilityCurrency } from './utilityCurrency'
import { usableTimeZone } from '../../home/startGreeting'

interface WidgetConfigDialogProps {
  open: boolean
  widget: Widget | null
  onClose: () => void
  onSave: (updatedWidget: Widget) => void
  removedDeviceIds?: ReadonlySet<string>
}

function containsNaN(value: unknown): boolean {
  if (typeof value === 'number') return Number.isNaN(value)
  if (value && typeof value === 'object') return Object.values(value).some(containsNaN)
  return false
}

export function WidgetConfigDialog({ open, widget, onClose, onSave, removedDeviceIds }: WidgetConfigDialogProps) {
  const [draft, setDraft] = useState<Widget | null>(widget)
  const [prevWidget, setPrevWidget] = useState<Widget | null>(widget)
  const [isPreview, setIsPreview] = useState(false)

  if (widget !== prevWidget) {
    setDraft(widget ? { ...widget } : null)
    setPrevWidget(widget)
  }

  const { data: devices } = useQuery({
    ...typedDevicesQueryOptions,
    enabled: draft?.type === 'device' || draft?.type === 'camera',
  })

  const { data: tariffPlans = [] } = useQuery({
    queryKey: queryKeys.utility.tariffs,
    queryFn: ({ signal }) => apiClient.utility.tariffs.list(signal),
    enabled: draft?.type === 'utility',
  })

  const utilityDraft = draft?.type === 'utility' ? (draft as UtilityWidget) : null
  const inheritedCurrency = useInheritedUtilityCurrency(utilityDraft?.tariffPlanId ?? null, utilityDraft !== null)
  const currencyNote = currencyFieldNote(utilityDraft?.currency, inheritedCurrency)

  const { data: scenes } = useQuery({
    queryKey: queryKeys.scenes,
    queryFn: ({ signal }) => apiClient.scenes.list(signal),
    enabled: draft?.type === 'scene',
  })

  const { data: rooms, isError: roomsIsError } = useQuery({
    queryKey: queryKeys.rooms,
    queryFn: ({ signal }) => apiClient.rooms.list(signal),
    enabled: draft?.type === 'room',
  })

  const { data: helpers } = useQuery({
    queryKey: queryKeys.helpers(null),
    queryFn: ({ signal }) => apiClient.helpers.list(null, signal),
    enabled: draft?.type === 'helperBoolean' || draft?.type === 'helperNumber' || draft?.type === 'helperCounter',
  })

  const customDraft = draft?.type === 'custom' ? (draft as CustomWidgetType) : null
  const {
    manifest,
    isLoading: isManifestLoading,
    error: manifestError,
    hasSource: customHasSource,
  } = useCustomWidgetManifest({
    installationId: customDraft?.installationId ?? null,
    repositoryId: customDraft?.repositoryId ?? null,
    catalogWidgetId: customDraft?.catalogWidgetId ?? null,
  })
  const installedWidgets = useInstalledWidgetChoices()

  const decimalGuard = useDecimalGuard()
  if (!draft) return null

  const hasInvalidNumber = decimalGuard.blocked || containsNaN(draft)

  const handleSave = () => {
    if (draft && !hasInvalidNumber) onSave(draft)
  }

  const updateDraft = (updates: Partial<Widget>) => {
    setDraft((prev) => (prev ? ({ ...prev, ...updates } as Widget) : null))
  }

  const renderConfigFields = () => {
    switch (draft.type) {
      case 'device': {
        const d = draft as DeviceWidget
        const deviceDetail = devices?.find((dev) => dev.id === d.deviceId)
        return (
          <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
            <Typography variant="subtitle2">Capabilities to hide</Typography>
            <FormGroup>
              {deviceDetail?.capabilities?.map((cap) => (
                <FormControlLabel
                  key={cap.capabilityKey}
                  control={
                    <Checkbox
                      checked={d.hiddenCapabilities.includes(cap.capabilityKey)}
                      onChange={(e) => {
                        const next = e.target.checked
                          ? [...d.hiddenCapabilities, cap.capabilityKey]
                          : d.hiddenCapabilities.filter((k) => k !== cap.capabilityKey)
                        updateDraft({ hiddenCapabilities: next })
                      }}
                    />
                  }
                  label={cap.displayName}
                />
              ))}
              {(!deviceDetail || !deviceDetail.capabilities?.length) && (
                <Typography variant="caption" color="textSecondary">
                  No capabilities found for this device.
                </Typography>
              )}
            </FormGroup>
          </Box>
        )
      }

      case 'text': {
        const d = draft as TextWidget
        return (
          <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
            <TextField
              label="Content"
              multiline
              rows={4}
              value={d.content}
              onChange={(e) => updateDraft({ content: e.target.value })}
              fullWidth
            />
            <FormControl fullWidth>
              <InputLabel>Font size</InputLabel>
              <Select
                value={d.fontSize}
                label="Font size"
                onChange={(e) => updateDraft({ fontSize: e.target.value as TextWidget['fontSize'] })}
              >
                <MenuItem value="small">Small</MenuItem>
                <MenuItem value="medium">Medium</MenuItem>
                <MenuItem value="large">Large</MenuItem>
              </Select>
            </FormControl>
            <FormControl fullWidth>
              <InputLabel>Font style</InputLabel>
              <Select
                value={d.fontStyle}
                label="Font style"
                onChange={(e) => updateDraft({ fontStyle: e.target.value as TextWidget['fontStyle'] })}
              >
                <MenuItem value="normal">Normal</MenuItem>
                <MenuItem value="bold">Bold</MenuItem>
                <MenuItem value="italic">Italic</MenuItem>
              </Select>
            </FormControl>
          </Box>
        )
      }

      case 'clock': {
        const d = draft as ClockWidget
        return (
          <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
            <FormControl>
              <FormLabel>Clock format</FormLabel>
              <RadioGroup
                value={d.format}
                onChange={(e) => updateDraft({ format: e.target.value as ClockWidget['format'] })}
              >
                <FormControlLabel value="digital" control={<Radio />} label="Digital" />
                <FormControlLabel value="analog" control={<Radio />} label="Analog" />
              </RadioGroup>
            </FormControl>
            <TextField
              label="Timezone (IANA)"
              value={d.timezone || ''}
              onChange={(e) => updateDraft({ timezone: e.target.value || null })}
              placeholder="e.g. Europe/Prague, or empty for the home time zone"
              error={!!d.timezone?.trim() && usableTimeZone(d.timezone) === undefined}
              helperText={!!d.timezone?.trim() && usableTimeZone(d.timezone) === undefined
                ? 'Not a time zone this browser knows: the clock shows the home time zone instead.'
                : undefined}
              fullWidth
            />
          </Box>
        )
      }

      case 'statCard': {
        const d = draft as StatCardWidget
        return (
          <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
            <TextField
              label="Title"
              value={d.title}
              onChange={(e) => updateDraft({ title: e.target.value })}
              fullWidth
            />
            <TextField
              label="Value"
              value={d.value}
              onChange={(e) => updateDraft({ value: e.target.value })}
              fullWidth
            />
            <TextField
              label="Subtitle"
              value={d.subtitle}
              onChange={(e) => updateDraft({ subtitle: e.target.value })}
              fullWidth
            />
          </Box>
        )
      }

      case 'image': {
        const d = draft as ImageWidget
        return (
          <Box sx={{ mt: 1 }}>
            <TextField
              label="Image URL"
              value={d.url}
              onChange={(e) => updateDraft({ url: e.target.value })}
              fullWidth
            />
          </Box>
        )
      }

      case 'link': {
        const d = draft as LinkWidget
        return (
          <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
            <TextField
              label="URL / path"
              value={d.href}
              onChange={(e) => updateDraft({ href: e.target.value })}
              fullWidth
            />
            <FormControlLabel
              control={
                <Checkbox
                  checked={d.external}
                  onChange={(e) => updateDraft({ external: e.target.checked })}
                />
              }
              label="Open in new tab (external)"
            />
          </Box>
        )
      }

      case 'historicalChart': {
        const d = draft as HistoricalChartWidget
        return (
          <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
            <FormControl fullWidth size="small">
              <InputLabel>Time range</InputLabel>
              <Select
                value={d.timeRangeHours}
                label="Time range"
                onChange={(e) =>
                  updateDraft({ timeRangeHours: Number(e.target.value) as TimeRangeHours })
                }
              >
                {(Object.entries(TIME_RANGE_LABELS) as [string, string][]).map(([hours, label]) => (
                  <MenuItem key={hours} value={Number(hours)}>
                    {label}
                  </MenuItem>
                ))}
              </Select>
            </FormControl>
            <SeriesEditor
              series={d.series}
              showColor
              removedDeviceIds={removedDeviceIds}
              onChange={(series) => updateDraft({ series })}
            />
          </Box>
        )
      }

      case 'statisticsTable': {
        const d = draft as StatisticsTableWidget
        const allMetrics = Object.keys(STAT_METRIC_LABELS) as StatMetric[]
        return (
          <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
            <FormControl fullWidth size="small">
              <InputLabel>Time range</InputLabel>
              <Select
                value={d.timeRangeHours}
                label="Time range"
                onChange={(e) =>
                  updateDraft({ timeRangeHours: Number(e.target.value) as TimeRangeHours })
                }
              >
                {(Object.entries(TIME_RANGE_LABELS) as [string, string][]).map(([hours, label]) => (
                  <MenuItem key={hours} value={Number(hours)}>
                    {label}
                  </MenuItem>
                ))}
              </Select>
            </FormControl>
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
                          updateDraft({ metrics: next })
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
              onChange={(series) => updateDraft({ series })}
            />
          </Box>
        )
      }

      case 'map': {
        const d = draft as MapWidget
        return (
          <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
            <Box sx={{ display: 'flex', gap: 2 }}>
              <DecimalField
                label="Center latitude"
                required
                min={-90}
                max={90}
                value={d.centerLat}
                onChange={(value) => updateDraft({ centerLat: value ?? Number.NaN })}
                fullWidth
              />
              <DecimalField
                label="Center longitude"
                required
                min={-180}
                max={180}
                value={d.centerLng}
                onChange={(value) => updateDraft({ centerLng: value ?? Number.NaN })}
                fullWidth
              />
            </Box>
            <TextField
              label="Zoom level"
              type="number"
              value={d.zoom}
              onChange={(e) => updateDraft({ zoom: Number(e.target.value) })}
              fullWidth
              slotProps={{ htmlInput: { min: 0, max: 18, step: 1 } }}
            />
            <FormControlLabel
              control={
                <Checkbox
                  checked={d.showLocations}
                  onChange={(e) => updateDraft({ showLocations: e.target.checked })}
                />
              }
              label="Show user locations"
            />
            <FormControlLabel
              control={
                <Checkbox
                  checked={d.showGeofences}
                  onChange={(e) => updateDraft({ showGeofences: e.target.checked })}
                />
              }
              label="Show geofences"
            />
            <TextField
              label="Location history (hours)"
              type="number"
              value={d.historyHours}
              onChange={(e) => updateDraft({ historyHours: Math.max(0, Math.min(168, Number(e.target.value))) })}
              fullWidth
              slotProps={{ htmlInput: { min: 0, max: 168, step: 1 } }}
              helperText="0 = disabled, 1–168 hours"
            />
          </Box>
        )
      }

      case 'camera': {
        const d = draft as CameraWidget
        const cameras: CameraEntry[] = d.cameras ?? []

        const updateCameras = (updated: CameraEntry[]) => {
          updateDraft({ cameras: updated })
        }

        const addCamera = () => {
          updateCameras([
            ...cameras,
            {
              id: crypto.randomUUID(),
              label: `Camera ${cameras.length + 1}`,
              url: '',
              streamType: 'snapshot',
              refreshIntervalSeconds: 30,
            },
          ])
        }

        const removeCamera = (index: number) => {
          updateCameras(cameras.filter((_, i) => i !== index))
        }

        const moveCamera = (index: number, direction: 'up' | 'down') => {
          const next = [...cameras]
          const swapIndex = direction === 'up' ? index - 1 : index + 1
          if (swapIndex < 0 || swapIndex >= next.length) return
          ;[next[index], next[swapIndex]] = [next[swapIndex], next[index]]
          updateCameras(next)
        }

        const updateCamera = (index: number, updates: Partial<CameraEntry>) => {
          const next = cameras.map((c, i) => (i === index ? { ...c, ...updates } : c))
          updateCameras(next)
        }

        const cameraDevices = (devices ?? []).filter((dev) => dev.deviceType === 'Camera')

        return (
          <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
            <TextField
              label="Grid columns"
              type="number"
              value={d.gridColumns ?? Math.max(1, Math.ceil(Math.sqrt(Math.max(1, cameras.length))))}
              onChange={(e) => updateDraft({ gridColumns: Math.max(1, Number(e.target.value)) })}
              fullWidth
              slotProps={{ htmlInput: { min: 1, max: 9, step: 1 } }}
              helperText="Auto-calculated if not set"
            />
            <Divider />
            <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
              <Typography variant="subtitle2">Cameras ({cameras.length})</Typography>
              <Button size="small" startIcon={<AddIcon />} onClick={addCamera} variant="outlined">
                Add camera
              </Button>
            </Box>
            {cameras.map((camera, index) => (
              <Box
                key={camera.id}
                sx={{ border: 1, borderColor: 'divider', borderRadius: 1, p: 1.5, display: 'flex', flexDirection: 'column', gap: 1.5 }}
              >
                <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
                  <Typography variant="caption" color="textSecondary" sx={{ flex: 1 }}>
                    Camera {index + 1}
                  </Typography>
                  <IconButton
                    size="small"
                    onClick={() => moveCamera(index, 'up')}
                    disabled={index === 0}
                    aria-label="move camera up"
                  >
                    <ArrowUpwardIcon fontSize="small" />
                  </IconButton>
                  <IconButton
                    size="small"
                    onClick={() => moveCamera(index, 'down')}
                    disabled={index === cameras.length - 1}
                    aria-label="move camera down"
                  >
                    <ArrowDownwardIcon fontSize="small" />
                  </IconButton>
                  <IconButton
                    size="small"
                    onClick={() => removeCamera(index)}
                    color="error"
                    aria-label="remove camera"
                  >
                    <DeleteIcon fontSize="small" />
                  </IconButton>
                </Box>
                <TextField
                  label="Label"
                  value={camera.label}
                  onChange={(e) => updateCamera(index, { label: e.target.value })}
                  size="small"
                  fullWidth
                />
                <FormControl fullWidth size="small">
                  <InputLabel id={`camera-source-label-${index}`}>Source</InputLabel>
                  <Select
                    labelId={`camera-source-label-${index}`}
                    value={camera.source ?? 'url'}
                    label="Source"
                    onChange={(e) => updateCamera(index, { source: e.target.value as CameraEntry['source'] })}
                  >
                    <MenuItem value="device">Camera device</MenuItem>
                    <MenuItem value="url">URL</MenuItem>
                  </Select>
                </FormControl>
                {camera.source === 'device' ? (
                  <FormControl fullWidth size="small">
                    <InputLabel id={`camera-device-label-${index}`}>Camera device</InputLabel>
                    <Select
                      labelId={`camera-device-label-${index}`}
                      value={cameraDevices.some((dev) => dev.id === camera.deviceId) ? camera.deviceId : ''}
                      label="Camera device"
                      onChange={(e) => updateCamera(index, { deviceId: e.target.value || undefined })}
                    >
                      {cameraDevices.map((dev) => (
                        <MenuItem key={dev.id} value={dev.id}>
                          {dev.friendlyName}
                        </MenuItem>
                      ))}
                    </Select>
                    {cameraDevices.length === 0 && (
                      <FormHelperText>No camera devices are paired yet.</FormHelperText>
                    )}
                  </FormControl>
                ) : (
                  <>
                    <FormControl fullWidth size="small">
                      <InputLabel id={`camera-stream-type-label-${index}`}>Stream type</InputLabel>
                      <Select
                        labelId={`camera-stream-type-label-${index}`}
                        value={camera.streamType}
                        label="Stream type"
                        onChange={(e) => updateCamera(index, { streamType: e.target.value as CameraEntry['streamType'] })}
                      >
                        <MenuItem value="snapshot">Snapshot (auto-refresh)</MenuItem>
                        <MenuItem value="mjpeg">MJPEG</MenuItem>
                        <MenuItem value="hls">HLS</MenuItem>
                      </Select>
                    </FormControl>
                    <TextField
                      label="URL"
                      value={camera.url}
                      onChange={(e) => updateCamera(index, { url: e.target.value })}
                      size="small"
                      fullWidth
                      placeholder={
                        camera.streamType === 'hls'
                          ? 'https://your-camera.local/stream.m3u8'
                          : 'https://your-camera.local/snapshot.jpg'
                      }
                    />
                    {camera.streamType === 'snapshot' && (
                      <TextField
                        label="Refresh interval (seconds)"
                        type="number"
                        value={camera.refreshIntervalSeconds}
                        onChange={(e) =>
                          updateCamera(index, { refreshIntervalSeconds: Math.max(1, Number(e.target.value)) })
                        }
                        size="small"
                        fullWidth
                        slotProps={{ htmlInput: { min: 1 } }}
                      />
                    )}
                    <TextField
                      label="Linked device ID (for motion badge)"
                      value={camera.deviceId ?? ''}
                      onChange={(e) => updateCamera(index, { deviceId: e.target.value || undefined })}
                      size="small"
                      fullWidth
                      placeholder="Optional device ID for motion detection"
                    />
                  </>
                )}
              </Box>
            ))}
            {cameras.length === 0 && (
              <Typography variant="caption" color="textSecondary" sx={{ textAlign: 'center', py: 1 }}>
                No cameras added. Click "Add camera" to get started.
              </Typography>
            )}
          </Box>
        )
      }

      case 'utility': {
        const d = draft as UtilityWidget
        return (
          <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
            <FormControl fullWidth size="small">
              <InputLabel>Period mode</InputLabel>
              <Select
                value={d.periodMode}
                label="Period mode"
                onChange={(e) => updateDraft({ periodMode: e.target.value as UtilityWidget['periodMode'] })}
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
                onChange={(e) => updateDraft({ billingCycleDay: Math.max(1, Math.min(28, Number(e.target.value))) })}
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
                onChange={(e) => updateDraft({ granularity: e.target.value })}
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
                onChange={(e) => updateDraft({ groupBy: e.target.value })}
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
                onChange={(e) => updateDraft({ tariffPlanId: e.target.value === '' ? null : e.target.value })}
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
                onChange={(e) => updateDraft({ displayMode: e.target.value as UtilityWidget['displayMode'] })}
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
                  onChange={(e) => updateDraft({ includeFixedCosts: e.target.checked })}
                />
              }
              label="Include fixed costs"
            />

            <FormControlLabel
              control={
                <Checkbox
                  checked={d.showProjection}
                  onChange={(e) => updateDraft({ showProjection: e.target.checked })}
                />
              }
              label="Show projection to end of period"
            />

            <FormControlLabel
              control={
                <Checkbox
                  checked={d.showComparison}
                  onChange={(e) => updateDraft({ showComparison: e.target.checked })}
                />
              }
              label="Show comparison with previous period"
            />

            <FormControlLabel
              control={
                <Checkbox
                  checked={d.multiMeter}
                  onChange={(e) => updateDraft({ multiMeter: e.target.checked })}
                />
              }
              label="Multi-meter mode (breakdown by type)"
            />

            <DecimalField
              label="Budget limit"
              value={d.budgetLimit}
              min={0}
              onChange={(value) => updateDraft({ budgetLimit: value })}
              fullWidth
              placeholder="Leave empty for no limit"
            />

            <TextField
              label="Currency code (optional)"
              value={d.currency ?? ''}
              onChange={(e) => updateDraft({ currency: e.target.value.toUpperCase().slice(0, 3) || undefined })}
              fullWidth
              placeholder={inheritedCurrency.code ?? undefined}
              error={currencyNote.error}
              helperText={currencyNote.text}
              slotProps={{ htmlInput: { maxLength: 3 } }}
            />
          </Box>
        )
      }

      case 'scene': {
        const d = draft as SceneWidget
        return (
          <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
            <FormControl fullWidth>
              <InputLabel>Scene</InputLabel>
              <Select
                value={d.sceneId}
                label="Scene"
                onChange={(e) => updateDraft({ sceneId: e.target.value })}
              >
                {scenes?.map((scene) => (
                  <MenuItem key={scene.id} value={scene.id}>
                    {scene.name}
                  </MenuItem>
                ))}
              </Select>
            </FormControl>
          </Box>
        )
      }

      case 'weather': {
        const d = draft as WeatherWidget
        return (
          <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
            <Box sx={{ display: 'flex', gap: 2 }}>
              <DecimalField
                label="Latitude"
                required
                min={-90}
                max={90}
                value={d.latitude}
                onChange={(value) => updateDraft({ latitude: value ?? Number.NaN })}
                fullWidth
              />
              <DecimalField
                label="Longitude"
                required
                min={-180}
                max={180}
                value={d.longitude}
                onChange={(value) => updateDraft({ longitude: value ?? Number.NaN })}
                fullWidth
              />
            </Box>
            <FormControl fullWidth>
              <InputLabel>Units</InputLabel>
              <Select
                value={d.units}
                label="Units"
                onChange={(e) => updateDraft({ units: e.target.value as WeatherWidget['units'] })}
              >
                <MenuItem value="metric">Metric (°C, m/s)</MenuItem>
                <MenuItem value="imperial">Imperial (°F, mph)</MenuItem>
              </Select>
            </FormControl>
          </Box>
        )
      }

      case 'room': {
        const d = draft as RoomSummaryWidget
        const roomsUnavailable = roomsIsError || (rooms?.length ?? 0) === 0
        return (
          <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
            <FormControl fullWidth error={roomsIsError}>
              <InputLabel>Room</InputLabel>
              <Select
                value={d.roomId}
                label="Room"
                onChange={(e) => updateDraft({ roomId: e.target.value })}
              >
                {rooms?.map((room) => (
                  <MenuItem key={room.id} value={room.id}>
                    {room.name}
                  </MenuItem>
                ))}
              </Select>
              {roomsUnavailable && (
                <FormHelperText>
                  {roomsIsError
                    ? 'Room list unavailable — requires rooms.view permission'
                    : 'No rooms available'}
                </FormHelperText>
              )}
            </FormControl>
          </Box>
        )
      }

      case 'helperBoolean':
      case 'helperNumber':
      case 'helperCounter': {
        const d = draft as HelperBooleanWidget | HelperNumberWidget | HelperCounterWidget
        const wantedType = d.type === 'helperBoolean' ? 'Boolean' : d.type === 'helperNumber' ? 'Number' : 'Counter'
        const filtered = (helpers ?? []).filter((helper) => helper.type === wantedType)
        return (
          <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
            <FormControl fullWidth>
              <InputLabel>{wantedType} helper</InputLabel>
              <Select
                value={d.helperId}
                label={`${wantedType} helper`}
                onChange={(e) => {
                  const nextHelper = filtered.find((h) => h.id === e.target.value)
                  const prevHelper = filtered.find((h) => h.id === d.helperId)
                  const labelIsDefault = !d.label || d.label === prevHelper?.displayName
                  updateDraft({
                    helperId: e.target.value,
                    ...(labelIsDefault && nextHelper ? { label: nextHelper.displayName } : {}),
                  } as Partial<Widget>)
                }}
              >
                {filtered.map((helper) => (
                  <MenuItem key={helper.id} value={helper.id}>
                    {helper.displayName} <Typography component="span" variant="caption" sx={{ ml: 0.5 }} color="textSecondary">({helper.name})</Typography>
                  </MenuItem>
                ))}
              </Select>
            </FormControl>
            {filtered.length === 0 ? (
              <Alert severity="info">
                No {wantedType} helpers yet. Create one from the Helpers page first.
              </Alert>
            ) : null}
          </Box>
        )
      }

      case 'custom': {
        const d = draft as CustomWidgetType

        const sourceControls = (
          <Box data-testid="custom-widget-source-section" sx={{ display: 'flex', flexDirection: 'column', gap: 2 }}>
            <TextField
              select
              label="Installed widget"
              value={d.installationId ?? ''}
              onChange={(e) => {
                const option = installedWidgets.find((w) => w.installationId === e.target.value)
                updateDraft(
                  option
                    ? {
                        installationId: option.installationId,
                        repositoryId: option.repositoryId,
                        catalogWidgetId: option.widgetId,
                        label: d.label && d.label !== 'Custom Widget' ? d.label : option.displayName,
                      }
                    : { installationId: null, repositoryId: null, catalogWidgetId: null },
                )
              }}
              size="small"
              fullWidth
              slotProps={{ select: { 'data-testid': 'custom-widget-source' } as never }}
              helperText={
                installedWidgets.length === 0
                  ? 'No widgets installed yet — install one from the widget gallery.'
                  : 'Pick a widget you installed from the gallery.'
              }
            >
              <MenuItem value="">
                <em>None</em>
              </MenuItem>
              {installedWidgets.map((option) => (
                <MenuItem key={option.installationId} value={option.installationId}>
                  {option.displayName} v{option.installedVersion}
                </MenuItem>
              ))}
            </TextField>

            <Box sx={{ display: 'flex', justifyContent: 'flex-end', alignItems: 'center' }}>
              <FormControlLabel
                control={
                  <Switch
                    checked={isPreview}
                    onChange={(e) => setIsPreview(e.target.checked)}
                    color="primary"
                    disabled={!manifest}
                  />
                }
                label="Preview"
              />
            </Box>
          </Box>
        )

        if (!customHasSource) {
          return (
            <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2 }}>
              {sourceControls}
              <Alert severity="info">Select an installed widget to configure it.</Alert>
            </Box>
          )
        }

        if (isManifestLoading) {
          return (
            <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2 }}>
              {sourceControls}
              <Box sx={{ display: 'flex', justifyContent: 'center', p: 3 }}>
                <CircularProgress size={32} />
              </Box>
            </Box>
          )
        }

        if (manifestError) {
          return (
            <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2 }}>
              {sourceControls}
              <Alert severity="error">
                Failed to load widget manifest: {manifestError instanceof Error ? manifestError.message : 'Unknown error'}
              </Alert>
            </Box>
          )
        }

        if (!manifest) return sourceControls

        return (
          <Box sx={{ display: 'flex', flexDirection: 'column', gap: 1 }}>
            {sourceControls}

            {isPreview ? (
              <Box sx={{
                border: 1,
                borderColor: 'divider',
                borderRadius: 1,
                height: 300,
                overflow: 'hidden',
                bgcolor: 'background.paper',
                position: 'relative'
              }}>
                <CustomWidgetRunner
                  widget={d}
                  isDesignMode={true}
                />
              </Box>
            ) : (
              <>
                {manifest.configSchema && (
                  <CustomWidgetConfigForm
                    schema={manifest.configSchema}
                    value={d.config || {}}
                    onChange={(config) => updateDraft({ config })}
                  />
                )}
                {manifest.dataBindings && manifest.dataBindings.length > 0 && (
                  <CustomWidgetDataBindingsForm
                    definitions={manifest.dataBindings as DataBindingDefinition[]}
                    value={d.dataBindings || {}}
                    onChange={(dataBindings) => updateDraft({ dataBindings })}
                  />
                )}
              </>
            )}
          </Box>
        )
      }

      default:
        return null
    }
  }

  return (
    <Dialog open={open} onClose={onClose} maxWidth="sm" fullWidth>
      <DialogTitle>Configure widget</DialogTitle>
      <DecimalGuardContext value={decimalGuard.registry}>
        <DialogContent>
          <Box sx={{ pt: 1, display: 'flex', flexDirection: 'column', gap: 2 }}>
            <TextField
              label="Label override"
              value={draft.label || ''}
              onChange={(e) => updateDraft({ label: e.target.value || null })}
              fullWidth
              placeholder={draft.type.charAt(0).toUpperCase() + draft.type.slice(1)}
            />
            {renderConfigFields()}
          </Box>
        </DialogContent>
      </DecimalGuardContext>
      <DialogActions>
        <Button onClick={onClose}>Cancel</Button>
        <Button onClick={handleSave} variant="contained" color="primary" disabled={hasInvalidNumber}>
          Save changes
        </Button>
      </DialogActions>
    </Dialog>
  )
}
