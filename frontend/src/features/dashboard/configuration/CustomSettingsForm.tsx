import Box from '@mui/material/Box'
import TextField from '@mui/material/TextField'
import MenuItem from '@mui/material/MenuItem'
import FormControlLabel from '@mui/material/FormControlLabel'
import CircularProgress from '@mui/material/CircularProgress'
import Alert from '@mui/material/Alert'
import Switch from '@mui/material/Switch'
import { useContext } from 'react'
import { useInstalledWidgetChoices } from '../../widgets/installedWidgetOptions'
import { CustomWidgetRunner } from '../widgets/custom/CustomWidgetRunner'
import { useCustomWidgetManifest } from '../../widgets/useCustomWidgetManifest'
import { widgetSdkRefusal } from '../../widgets/widgetSdk'
import { WidgetSdkAlert } from '../../widgets/WidgetSdkAlert'
import { CustomWidgetConfigForm } from './CustomWidgetConfigForm'
import { CustomWidgetDataBindingsForm, type DataBindingDefinition } from './CustomWidgetDataBindingsForm'
import { CustomPreviewContext } from './customPreview'
import type { CustomWidget } from '../types'
import type { SettingsFormProps } from '../definitions/widgetDefinition'

export function CustomSettingsForm({ draft: d, onChange }: SettingsFormProps<CustomWidget>) {
  const { manifest, isLoading: isManifestLoading, error: manifestError, hasSource: customHasSource } = useCustomWidgetManifest({
    installationId: d.installationId ?? null,
    repositoryId: d.repositoryId ?? null,
    catalogWidgetId: d.catalogWidgetId ?? null,
  })
  const installedWidgets = useInstalledWidgetChoices()
  const [isPreview, setIsPreview] = useContext(CustomPreviewContext)
  const update = (updates: Partial<CustomWidget>) => onChange({ ...d, ...updates })
  const refusal = widgetSdkRefusal(
    installedWidgets.find((w) => w.installationId === d.installationId)?.sdkCompatibility,
  )

  const sourceControls = (
    <Box data-testid="custom-widget-source-section" sx={{ display: 'flex', flexDirection: 'column', gap: 2 }}>
      <TextField
        select
        label="Installed widget"
        value={d.installationId ?? ''}
        onChange={(e) => {
          const option = installedWidgets.find((w) => w.installationId === e.target.value)
          update(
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
        {installedWidgets.map((option) => {
          const optionRefusal = widgetSdkRefusal(option.sdkCompatibility)
          return (
            <MenuItem key={option.installationId} value={option.installationId}>
              {option.displayName} v{option.installedVersion}
              {optionRefusal ? ` — ${optionRefusal.label}` : ''}
            </MenuItem>
          )
        })}
      </TextField>

      {refusal && <WidgetSdkAlert refusal={refusal} />}

      <Box sx={{ display: 'flex', justifyContent: 'flex-end', alignItems: 'center' }}>
        <FormControlLabel
          control={
            <Switch
              checked={isPreview && !refusal}
              onChange={(e) => setIsPreview(e.target.checked)}
              color="primary"
              disabled={!manifest || refusal !== null}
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

      {isPreview && !refusal ? (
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
              onChange={(config) => update({ config })}
            />
          )}
          {manifest.dataBindings && manifest.dataBindings.length > 0 && (
            <CustomWidgetDataBindingsForm
              definitions={manifest.dataBindings as DataBindingDefinition[]}
              value={d.dataBindings || {}}
              onChange={(dataBindings) => update({ dataBindings })}
            />
          )}
        </>
      )}
    </Box>
  )
}
