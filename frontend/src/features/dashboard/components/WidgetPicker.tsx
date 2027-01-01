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
import ExtensionIcon from '@mui/icons-material/Extension'
import { useQuery } from '@tanstack/react-query'
import { queryKeys } from '../../../lib/queryKeys'
import { apiClient } from '../../../lib/api'
import { useDashboardStore } from '../store/dashboardStore'
import { useInstalledWidgetChoices } from '../../widgets/installedWidgetOptions'
import { widgetSdkRefusal } from '../../widgets/widgetSdk'
import type { InstalledWidgetChoice } from '../../../contracts/generated/dashboards'
import type { Widget, WidgetType } from '../types'
import { widgetDefinitions } from '../definitions/widgetDefinitions'
import type { WidgetPickerTile } from '../definitions/widgetDefinition'
import { typedDevicesQueryOptions } from '../../devices/typedDevicesQuery'
import { helperQueryOptions } from '../../helpers/helperRealtime'

const standardTiles = (Object.keys(widgetDefinitions) as WidgetType[]).flatMap((type) => {
  const tile: WidgetPickerTile<Widget> | null = widgetDefinitions[type].picker
  return tile ? [{ type, ...tile }] : []
})

interface WidgetPickerProps {
  open: boolean
  onClose: () => void
  containerId: string | null
}

export const WidgetPicker: React.FC<WidgetPickerProps> = ({ open, onClose, containerId }) => {
  const addWidget = useDashboardStore((state) => state.addWidget)
  const [activeCategory, setActiveCategory] = React.useState('All')
  const installedWidgets = useInstalledWidgetChoices({ enabled: open })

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

  const handleSelectStandard = (create: WidgetPickerTile<Widget>['create']) => {
    if (!containerId) return

    addWidget(containerId, create(crypto.randomUUID(), { scenes, rooms, helpers }))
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

  const filteredStatic = activeCategory === 'All'
    ? standardTiles
    : standardTiles.filter(w => w.category === activeCategory)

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
                    <CardActionArea onClick={() => handleSelectStandard(item.create)}>
                      <CardContent sx={{ textAlign: 'center', p: 2 }}>
                        <item.icon color={item.color} />
                        <Typography variant="body2" sx={{ mt: 1 }}>
                          {item.name}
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
                        {option.sdkCompatibility?.compatible === false && (
                          <Typography variant="caption" color="errorText" component="div">
                            {widgetSdkRefusal(option.sdkCompatibility)?.label}
                          </Typography>
                        )}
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
