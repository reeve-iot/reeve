import { useState } from 'react'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Checkbox from '@mui/material/Checkbox'
import FormControlLabel from '@mui/material/FormControlLabel'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import type { PluginInstanceResponse, PluginTypeResponse } from '../../contracts/generated/plugins'
import { defaultGrantedCodes } from './pluginUpdateGrant'
import { PluginConfigFields } from './PluginConfigFields'
import { getInitialConfig } from './pluginConfigInitial'
import { configHostFieldErrors, serverRefusedFields } from './pluginConfigHosts'
import { PluginPermissionConsent } from './PluginPermissionConsent'
import { USER_FACING_DEVICE_TYPES } from '../../contracts/deviceTypes'
import { useIsCapabilityOn } from '../auth/authStore'

export interface PluginInstanceFormSubmit {
  displayName: string
  isEnabled: boolean
  config: Record<string, string>
  grant?: {
    grantedCodes: string[]
    grantedDeviceTypes: string[]
    grantedHosts: string[]
  }
}

interface PluginInstanceFormProps {
  pluginType: PluginTypeResponse
  existingInstance?: PluginInstanceResponse
  initialConfigOverrides?: Record<string, string>
  onSubmit: (data: PluginInstanceFormSubmit) => void
  onCancel: () => void
  isPending: boolean
  submitError?: unknown
}

export function PluginInstanceForm({ pluginType, existingInstance, initialConfigOverrides, onSubmit, onCancel, isPending, submitError }: PluginInstanceFormProps) {
  const [displayName, setDisplayName] = useState(existingInstance?.displayName ?? '')
  const [isEnabled, setIsEnabled] = useState(existingInstance?.isEnabled ?? true)
  const pluginInstallOn = useIsCapabilityOn('pluginInstall')
  const [config, setConfig] = useState<Record<string, string>>(() =>
    getInitialConfig(
      pluginType.configurationSchema,
      existingInstance?.config,
      existingInstance ? undefined : initialConfigOverrides,
    ),
  )

  const requestedPermissions = pluginType.requestedPermissions ?? []
  const requestedDeviceTypes = pluginType.requestedDeviceTypes ?? []
  const requestedHosts = pluginType.requestedHosts ?? []

  const needsConsent =
    !existingInstance &&
    pluginType.requiresConsent &&
    (requestedPermissions.length > 0 || requestedDeviceTypes.length > 0 || requestedHosts.length > 0)

  const [step, setStep] = useState<'config' | 'permissions'>('config')

  const [grantedCodes, setGrantedCodes] = useState<string[]>(defaultGrantedCodes(requestedPermissions))
  const [grantedDeviceTypes, setGrantedDeviceTypes] = useState<string[]>(requestedDeviceTypes)
  const [grantedHosts, setGrantedHosts] = useState<string[]>(requestedHosts)
  const [revealErrors, setRevealErrors] = useState(false)
  const hostErrors = configHostFieldErrors(requestedHosts, config)
  const [submittedConfig, setSubmittedConfig] = useState<Record<string, string> | null>(null)
  const serverInvalidFields = serverRefusedFields(submitError, submittedConfig, config)
  const [seenSubmitError, setSeenSubmitError] = useState<unknown>(submitError)
  if (submitError !== seenSubmitError) {
    setSeenSubmitError(submitError)
    if (serverInvalidFields.length > 0) setStep('config')
  }

  function handleConfigChange(fieldName: string, value: string) {
    setConfig((current) => ({ ...current, [fieldName]: value }))
  }

  function submit() {
    setSubmittedConfig(config)
    onSubmit({
      displayName,
      isEnabled,
      config,
      ...(needsConsent
        ? { grant: { grantedCodes, grantedDeviceTypes, grantedHosts } }
        : {}),
    })
  }

  function handleConfigSubmit(event: React.SubmitEvent) {
    event.preventDefault()
    if (Object.keys(hostErrors).length > 0) {
      setRevealErrors(true)
      return
    }
    if (needsConsent) {
      setStep('permissions')
    } else {
      submit()
    }
  }

  if (step === 'permissions') {
    return (
      <Stack spacing={2}>
        <Typography variant="subtitle2" sx={{ fontWeight: 600 }}>
          {pluginType.displayName} wants access
        </Typography>
        <Typography variant="body2" color="textSecondary">
          Review what this integration can do before adding it. You can change these later in its permissions panel.
        </Typography>
        <PluginPermissionConsent
          requestedPermissions={requestedPermissions}
          requestedDeviceTypes={requestedDeviceTypes}
          requestedHosts={requestedHosts}
          checkedCodes={grantedCodes}
          checkedDeviceTypes={grantedDeviceTypes}
          checkedHosts={grantedHosts}
          onChangeCodes={setGrantedCodes}
          onChangeDeviceTypes={setGrantedDeviceTypes}
          onChangeHosts={setGrantedHosts}
          lockRequired
          allowDeviceTypeRestriction
          restrictableDeviceTypes={[...USER_FACING_DEVICE_TYPES]}
          disabled={isPending}
          configFields={pluginType.configurationSchema}
        />
        <Stack direction="row" spacing={1}>
          <Button variant="contained" onClick={submit} disabled={isPending}>
            {isPending ? 'Saving…' : 'Add & grant'}
          </Button>
          <Button variant="outlined" onClick={() => setStep('config')} disabled={isPending}>
            Back
          </Button>
        </Stack>
      </Stack>
    )
  }

  return (
    <Box component="form" onSubmit={handleConfigSubmit}>
      <Stack spacing={2}>
        <TextField
          label="Display name"
          size="small"
          value={displayName}
          onChange={(event) => setDisplayName(event.target.value)}
          required
          placeholder={`My ${pluginType.displayName} instance`}
          fullWidth
        />

        <FormControlLabel
          control={<Checkbox checked={isEnabled} disabled={!pluginInstallOn} onChange={(event) => setIsEnabled(event.target.checked)} />}
          label="Enable on save"
        />

        {pluginType.configurationSchema.length > 0 ? (
          <Typography variant="overline" color="textSecondary" sx={{ display: 'block' }}>
            Configuration
          </Typography>
        ) : null}

        <PluginConfigFields
          fields={pluginType.configurationSchema}
          config={config}
          onChange={handleConfigChange}
          isEditingExisting={Boolean(existingInstance)}
          hostTokens={requestedHosts}
          invalidFields={serverInvalidFields}
          revealErrors={revealErrors}
        />

        <Stack direction="row" spacing={1}>
          <Button type="submit" variant="contained" disabled={isPending || !displayName.trim()}>
            {isPending ? 'Saving…' : needsConsent ? 'Next' : existingInstance ? 'Update instance' : 'Create instance'}
          </Button>
          <Button type="button" variant="outlined" onClick={onCancel} disabled={isPending}>
            Cancel
          </Button>
        </Stack>
      </Stack>
    </Box>
  )
}
