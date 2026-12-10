import { useMemo, useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import type { DeviceCapabilityResponse } from '../../../contracts/generated/devices'
import type { TypedDeviceDetail } from '../../../contracts/typedDeviceContracts'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { resolveCapabilityLabel } from '../deviceCategory'
import { DiagnosticsBlock } from '../components/DiagnosticsSection'

function parseCapabilityValue(rawValue: string) {
  const trimmedValue = rawValue.trim()
  if (trimmedValue === 'true') return true
  if (trimmedValue === 'false') return false
  if (trimmedValue !== '' && !Number.isNaN(Number(trimmedValue))) return Number(trimmedValue)
  try {
    return JSON.parse(trimmedValue)
  } catch {
    return trimmedValue
  }
}

function pickDefaultCapability(capabilities: DeviceCapabilityResponse[]) {
  return capabilities.find((capability) => capability.isControllable)?.capabilityKey ?? ''
}

export function RawCommandBlock({
  typed,
  canSendRawCommands,
  logicalId,
}: {
  typed: TypedDeviceDetail
  canSendRawCommands: boolean
  logicalId: string
}) {
  const queryClient = useQueryClient()
  const [selectedCapability, setSelectedCapability] = useState('')
  const [capabilityValue, setCapabilityValue] = useState('')
  const [commandFeedback, setCommandFeedback] = useState<string | null>(null)

  const controllableCapabilities = useMemo(
    () => typed.capabilities.filter((capability) => capability.isControllable),
    [typed.capabilities],
  )
  const resolvedCapability = selectedCapability || pickDefaultCapability(typed.capabilities)
  const canControl = typed.effectiveAccess.canControl && typed.isControllable

  const commandMutation = useMutation({
    mutationFn: (properties: Record<string, unknown>) =>
      apiClient.devices.setRawProperties(logicalId, { properties }),
    onSuccess: (response) => {
      setCommandFeedback(`Command ${response.commandName} is ${response.status.toLowerCase()}.`)
      void queryClient.invalidateQueries({ queryKey: queryKeys.typedDevice(logicalId) })
    },
    onError: (error) => {
      setCommandFeedback(error.message)
    },
  })

  if (!canSendRawCommands || controllableCapabilities.length === 0) return null

  function submitCommand(event: React.SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!resolvedCapability) {
      setCommandFeedback('Choose a controllable capability before sending a command.')
      return
    }
    setCommandFeedback(null)
    commandMutation.mutate({ [resolvedCapability]: parseCapabilityValue(capabilityValue) })
  }

  const options = controllableCapabilities.find((c) => c.capabilityKey === resolvedCapability)?.allowedValues

  return (
    <DiagnosticsBlock id="raw-command" title="Raw command" count={controllableCapabilities.length}>
      <Stack spacing={2} component="form" onSubmit={submitCommand}>
        <Typography variant="caption" color="textSecondary">
          Send a value straight to one capability, bypassing the typed controls.
        </Typography>
        <FormControl fullWidth size="small" disabled={!canControl}>
          <InputLabel htmlFor="capability-select">Capability</InputLabel>
          <Select
            native
            value={resolvedCapability}
            onChange={(e) => setSelectedCapability(e.target.value as string)}
            slotProps={{ input: { id: 'capability-select' } }}
            label="Capability"
            disabled={!canControl}
          >
            {controllableCapabilities.map((capability) => (
              <option key={capability.capabilityKey} value={capability.capabilityKey}>
                {resolveCapabilityLabel(typed.capabilities, capability.capabilityKey)}
              </option>
            ))}
          </Select>
        </FormControl>

        <TextField
          label="Value"
          value={capabilityValue}
          onChange={(e) => setCapabilityValue(e.target.value)}
          placeholder="true, false, 42, ON, or JSON"
          disabled={!canControl}
          fullWidth
          size="small"
        />

        {options && options.length > 0 ? (
          <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 0.5, alignItems: 'center' }}>
            <Typography variant="caption" color="textSecondary">Options:</Typography>
            {options.map((opt) => (
              <Chip
                key={opt}
                label={opt}
                size="small"
                variant="outlined"
                onClick={canControl ? () => setCapabilityValue(opt) : undefined}
                sx={{ cursor: canControl ? 'pointer' : 'default', fontSize: '0.7rem' }}
              />
            ))}
          </Box>
        ) : null}

        <Button type="submit" variant="outlined" color="primary" disabled={!canControl || commandMutation.isPending} fullWidth>
          {commandMutation.isPending ? 'Dispatching…' : 'Send raw command'}
        </Button>

        {commandFeedback ? <Alert severity="info">{commandFeedback}</Alert> : null}
      </Stack>
    </DiagnosticsBlock>
  )
}
