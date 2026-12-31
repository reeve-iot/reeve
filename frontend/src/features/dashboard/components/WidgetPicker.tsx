import React from 'react'
import {
  Dialog,
  DialogTitle,
  DialogContent,
  DialogActions,
  Button,
  Typography,
  Card,
  CardActionArea,
  CardContent,
  Divider,
  Grid,
  Tabs,
  Tab,
  Box,
} from '@mui/material'
import DevicesIcon from '@mui/icons-material/Devices'
import TextFormatIcon from '@mui/icons-material/TextFormat'
import AccessTimeIcon from '@mui/icons-material/AccessTime'
import BarChartIcon from '@mui/icons-material/BarChart'
import ImageIcon from '@mui/icons-material/Image'
import LinkIcon from '@mui/icons-material/Link'
import ShowChartIcon from '@mui/icons-material/ShowChart'
import TableChartIcon from '@mui/icons-material/TableChart'
import MapIcon from '@mui/icons-material/Map'
import VideocamIcon from '@mui/icons-material/Videocam'
import UtilitiesIcon from '@mui/icons-material/ElectricBolt'
import TuneIcon from '@mui/icons-material/Tune'
import CloudIcon from '@mui/icons-material/Cloud'
import GroupIcon from '@mui/icons-material/Group'
import ToggleOnIcon from '@mui/icons-material/ToggleOn'
import Numbers from '@mui/icons-material/Numbers'
import PlusOneIcon from '@mui/icons-material/PlusOne'
import ExtensionIcon from '@mui/icons-material/Extension'
import { useQuery } from '@tanstack/react-query'
import { queryKeys } from '../../../lib/queryKeys'
import { apiClient } from '../../../lib/api'
import { useDashboardStore } from '../store/dashboardStore'
import { useInstalledWidgetChoices } from '../../widgets/installedWidgetOptions'
import type { InstalledWidgetChoice } from '../../../contracts/generated/dashboards'
import type { Widget, WidgetType } from '../types'
import { typedDevicesQueryOptions } from '../../devices/typedDevicesQuery'
import { helperQueryOptions } from '../../helpers/helperRealtime'

interface WidgetPickerProps {
  open: boolean
  onClose: () => void
  containerId: string | null
}

export const WidgetPicker: React.FC<WidgetPickerProps> = ({ open, onClose, containerId }) => {
  const addWidget = useDashboardStore((state) => state.addWidget)
  const [activeCategory, setActiveCategory] = React.useState('All')
  const installedWidgets = useInstalledWidgetChoices()

  const { data: devices } = useQuery(typedDevicesQueryOptions)
  const { data: scenes } = useQuery({
    queryKey: queryKeys.scenes,
    queryFn: () => apiClient.scenes.list(),
  })
  const { data: rooms } = useQuery({
    queryKey: queryKeys.rooms,
    queryFn: () => apiClient.rooms.list(),
  })
  const { data: helpers } = useQuery({
    queryKey: queryKeys.helpers(null),
    ...helperQueryOptions,
    queryFn: ({ signal }) => apiClient.helpers.list(null, signal),
  })

  const handleSelectStatic = (type: Exclude<WidgetType, 'device' | 'custom'>) => {
    if (!containerId) return

    const id = crypto.randomUUID()
    const label = null

    let widget: Widget
    switch (type) {
      case 'text':
        widget = { id, type: 'text', label, content: 'Sample text', fontSize: 'medium', fontStyle: 'normal' }
        break
      case 'clock':
        widget = { id, type: 'clock', label, format: 'digital', timezone: null }
        break
      case 'statCard':
        widget = { id, type: 'statCard', label, title: 'Label', value: 'Value', subtitle: 'Subtitle' }
        break
      case 'image':
        widget = { id, type: 'image', label, url: '' }
        break
      case 'link':
        widget = { id, type: 'link', label, href: '/', external: false }
        break
      case 'historicalChart':
        widget = { id, type: 'historicalChart', label: 'Historical chart', timeRangeHours: 24, series: [] }
        break
      case 'statisticsTable':
        widget = {
          id,
          type: 'statisticsTable',
          label: 'Statistics',
          timeRangeHours: 24,
          series: [],
          metrics: ['min', 'max', 'avg'],
        }
        break
      case 'map':
        widget = {
          id,
          type: 'map',
          label,
          centerLat: 52.2297,
          centerLng: 21.0122,
          zoom: 13,
          showLocations: false,
          showGeofences: false,
          historyHours: 0,
          tileUrl: null,
          tileAttribution: null,
        }
        break
      case 'camera':
        widget = {
          id,
          type: 'camera',
          label,
          cameras: [],
          gridColumns: 1,
        }
        break
      case 'utility':
        widget = {
          id,
          type: 'utility',
          label: 'Utilities',
          utilityTypes: ['Electricity'],
          meterIds: null,
          tariffPlanId: null,
          granularity: 'Hour',
          groupBy: 'UtilityType',
          displayMode: 'both',
          includeFixedCosts: true,
          periodMode: 'month',
          billingCycleDay: 1,
          showProjection: true,
          showComparison: true,
          multiMeter: false,
          budgetLimit: null,
        }
        break
      case 'scene':
        widget = {
          id,
          type: 'scene',
          label: 'Scene',
          sceneId: scenes?.[0]?.id || '',
        }
        break
      case 'weather':
        widget = {
          id,
          type: 'weather',
          label: 'Weather',
          latitude: 52.2297,
          longitude: 21.0122,
          units: 'metric',
        }
        break
      case 'room':
        widget = {
          id,
          type: 'room',
          label: 'Room summary',
          roomId: rooms?.[0]?.id || '',
        }
        break
      case 'helperBoolean': {
        const firstBool = helpers?.find((helper) => helper.type === 'Boolean')
        widget = {
          id,
          type: 'helperBoolean',
          label: firstBool?.displayName ?? 'Helper Boolean',
          helperId: firstBool?.id ?? '',
        }
        break
      }
      case 'helperNumber': {
        const firstNum = helpers?.find((helper) => helper.type === 'Number')
        widget = {
          id,
          type: 'helperNumber',
          label: firstNum?.displayName ?? 'Helper Number',
          helperId: firstNum?.id ?? '',
        }
        break
      }
      case 'helperCounter': {
        const firstCounter = helpers?.find((helper) => helper.type === 'Counter')
        widget = {
          id,
          type: 'helperCounter',
          label: firstCounter?.displayName ?? 'Helper Counter',
          helperId: firstCounter?.id ?? '',
        }
        break
      }
    }

    addWidget(containerId, widget)
    onClose()
  }

  const handleSelectCustom = () => {
    if (!containerId) return

    const widget: Widget = {
      id: crypto.randomUUID(),
      type: 'custom',
      label: 'Custom Widget',
      config: {},
      dataBindings: {}
    }

    addWidget(containerId, widget)
    onClose()
  }

  const handleSelectInstalled = (option: InstalledWidgetChoice) => {
    if (!containerId) return

    const widget: Widget = {
      id: crypto.randomUUID(),
      type: 'custom',
      label: option.displayName,
      config: {},
      dataBindings: {},
      installationId: option.installationId,
      repositoryId: option.repositoryId,
      catalogWidgetId: option.widgetId,
    }

    addWidget(containerId, widget)
    onClose()
  }

  const handleSelectDevice = (deviceId: string, deviceName: string) => {
    if (!containerId) return

    const widget: Widget = {
      id: crypto.randomUUID(),
      type: 'device',
      label: deviceName,
      deviceId,
      hiddenCapabilities: [],
    }

    addWidget(containerId, widget)
    onClose()
  }

  const staticWidgets = [
    { type: 'text', label: 'Text', icon: <TextFormatIcon />, category: 'Status' },
    { type: 'clock', label: 'Clock', icon: <AccessTimeIcon />, category: 'Status' },
    { type: 'statCard', label: 'Stat card', icon: <BarChartIcon />, category: 'Status' },
    { type: 'image', label: 'Image', icon: <ImageIcon />, category: 'Status' },
    { type: 'link', label: 'Link', icon: <LinkIcon />, category: 'Status' },
    { type: 'historicalChart', label: 'Historical chart', icon: <ShowChartIcon color="primary" />, category: 'Status' },
    { type: 'statisticsTable', label: 'Statistics table', icon: <TableChartIcon color="primary" />, category: 'Status' },
    { type: 'map', label: 'Map', icon: <MapIcon color="secondary" />, category: 'Status' },
    { type: 'camera', label: 'Camera', icon: <VideocamIcon color="secondary" />, category: 'Security' },
    { type: 'utility', label: 'Utilities', icon: <UtilitiesIcon color="warning" />, category: 'Energy' },
    { type: 'scene', label: 'Scene', icon: <TuneIcon color="success" />, category: 'Status' },
    { type: 'weather', label: 'Weather', icon: <CloudIcon color="info" />, category: 'Climate' },
    { type: 'room', label: 'Room summary', icon: <GroupIcon color="primary" />, category: 'Status' },
    { type: 'helperBoolean', label: 'Helper · Boolean', icon: <ToggleOnIcon color="primary" />, category: 'Helpers' },
    { type: 'helperNumber', label: 'Helper · Number', icon: <Numbers color="primary" />, category: 'Helpers' },
    { type: 'helperCounter', label: 'Helper · Counter', icon: <PlusOneIcon color="primary" />, category: 'Helpers' },
    { type: 'custom', label: 'Custom widget', icon: <TuneIcon color="secondary" />, category: 'Custom', isCustom: true },
  ]

  const filteredStatic = activeCategory === 'All'
    ? staticWidgets
    : staticWidgets.filter(w => w.category === activeCategory)

  const filteredDevices = activeCategory === 'All' || activeCategory === 'Lighting'
    ? devices
    : []

  const showInstalled = activeCategory === 'All' || activeCategory === 'Custom'

  return (
    <Dialog open={open} onClose={onClose} maxWidth="md" fullWidth>
      <DialogTitle>Add widget</DialogTitle>
      <Box sx={{ borderBottom: 1, borderColor: 'divider', px: 2 }}>
        <Tabs
          value={activeCategory}
          onChange={(_, val) => setActiveCategory(val)}
          variant="scrollable"
          scrollButtons="auto"
        >
          {['All', 'Energy', 'Lighting', 'Climate', 'Security', 'Media', 'Status', 'Custom'].map(cat => (
            <Tab key={cat} label={cat} value={cat} />
          ))}
        </Tabs>
      </Box>
      <DialogContent dividers>
        {filteredStatic.length > 0 && (
          <>
            <Typography variant="subtitle1" gutterBottom sx={{ fontWeight: 'bold' }}>
              Standard widgets
            </Typography>
            <Grid container spacing={2} sx={{ mb: 4 }}>
              {filteredStatic.map((item) => (
                <Grid size={{ xs: 6, sm: 4 }} key={item.type}>
                  <Card variant="outlined">
                    <CardActionArea onClick={() => item.isCustom ? handleSelectCustom() : handleSelectStatic(item.type as Exclude<WidgetType, 'device' | 'custom'>)}>
                      <CardContent sx={{ textAlign: 'center', p: 2 }}>
                        {item.icon}
                        <Typography variant="body2" sx={{ mt: 1 }}>
                          {item.label}
                        </Typography>
                      </CardContent>
                    </CardActionArea>
                  </Card>
                </Grid>
              ))}
            </Grid>
          </>
        )}

        {showInstalled && installedWidgets.length > 0 && (
          <>
            <Divider sx={{ mb: 2 }} />
            <Typography variant="subtitle1" gutterBottom sx={{ fontWeight: 'bold' }}>
              Installed widgets
            </Typography>
            <Grid container spacing={2} sx={{ mb: 4 }}>
              {installedWidgets.map((option) => (
                <Grid size={{ xs: 6, sm: 4 }} key={option.installationId}>
                  <Card variant="outlined">
                    <CardActionArea onClick={() => handleSelectInstalled(option)}>
                      <CardContent sx={{ textAlign: 'center', p: 2 }}>
                        <ExtensionIcon color="secondary" />
                        <Typography variant="body2" noWrap sx={{ mt: 1 }}>
                          {option.displayName}
                        </Typography>
                        <Typography variant="caption" color="textSecondary">
                          v{option.installedVersion}
                        </Typography>
                      </CardContent>
                    </CardActionArea>
                  </Card>
                </Grid>
              ))}
            </Grid>
          </>
        )}

        {filteredDevices && filteredDevices.length > 0 && (
          <>
            <Divider sx={{ mb: 2 }} />
            <Typography variant="subtitle1" gutterBottom sx={{ fontWeight: 'bold' }}>
              Device widgets
            </Typography>
            <Grid container spacing={2}>
              {filteredDevices.map((device) => (
                <Grid size={{ xs: 6, sm: 4 }} key={device.id}>
                  <Card variant="outlined">
                    <CardActionArea onClick={() => handleSelectDevice(device.id, device.friendlyName)}>
                      <CardContent sx={{ textAlign: 'center', p: 2 }}>
                        <DevicesIcon color="primary" />
                        <Typography variant="body2" noWrap sx={{ mt: 1 }}>
                          {device.friendlyName}
                        </Typography>
                        <Typography variant="caption" color="textSecondary">
                          {device.categoryName}
                        </Typography>
                      </CardContent>
                    </CardActionArea>
                  </Card>
                </Grid>
              ))}
            </Grid>
          </>
        )}
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>Cancel</Button>
      </DialogActions>
    </Dialog>
  )
}
