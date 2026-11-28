import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import MenuItem from '@mui/material/MenuItem'
import Button from '@mui/material/Button'
import Switch from '@mui/material/Switch'
import Alert from '@mui/material/Alert'
import FormControlLabel from '@mui/material/FormControlLabel'
import Accordion from '@mui/material/Accordion'
import AccordionSummary from '@mui/material/AccordionSummary'
import AccordionDetails from '@mui/material/AccordionDetails'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import { useMutation } from '@tanstack/react-query'
import type { UnmappedPropertyResponse } from '../../../contracts/deviceContracts'
import { queryClient } from '../../../lib/queryClient'
import { useDeviceCommandTarget } from '../commandTarget'
import { useState } from 'react'
import { formatNumber } from '../../../lib/formatNumber'
import { DecimalField } from '../../../components/DecimalField'
import { DecimalGuardContext, useDecimalGuard } from '../../../lib/decimalGuard'

interface UnmappedPropertiesPanelProps {
  deviceId: string
  properties: UnmappedPropertyResponse[]
  canControl: boolean
}

export function UnmappedPropertiesPanel({
  deviceId,
  properties,
  canControl,
}: UnmappedPropertiesPanelProps) {
  if (properties.length === 0) return null

  return (
    <Accordion sx={{ mt: 2, bgcolor: 'surface.inset' }} variant="outlined">
      <AccordionSummary expandIcon={<ExpandMoreIcon />}>
        <Typography variant="subtitle2" color="textSecondary">
          Advanced / Unmapped properties ({properties.length})
        </Typography>
      </AccordionSummary>
      <AccordionDetails>
        <UnmappedPropertyList deviceId={deviceId} properties={properties} canControl={canControl} />
      </AccordionDetails>
    </Accordion>
  )
}

export function UnmappedPropertyList({ deviceId, properties, canControl }: UnmappedPropertiesPanelProps) {
  return (
    <Stack spacing={2}>
      {properties.map((prop) => (
        <UnmappedPropertyRow key={prop.key} deviceId={deviceId} property={prop} canControl={canControl} />
      ))}
    </Stack>
  )
}

function UnmappedPropertyRow({
  deviceId,
  property,
  canControl,
}: {
  deviceId: string
  property: UnmappedPropertyResponse
  canControl: boolean
}) {
  const [value, setValue] = useState<string | number | boolean>(property.currentValue ?? '')
  const numberGuard = useDecimalGuard()
  const commands = useDeviceCommandTarget()

  const commandMutation = useMutation({
    mutationFn: (properties: Record<string, unknown>) =>
      commands.setRawProperties(deviceId, { properties }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: commands.invalidateKeyFor(deviceId) })
    },
    onError: (error) => {
      console.error(`Raw property write failed for ${property.key} on device ${deviceId}:`, error)
    },
  })

  const handleUpdate = () => {
    if (!canControl) return
    commandMutation.mutate({ [property.key]: value })
  }

  const renderControl = () => {
    if (property.isReadOnly) {
      return (
        <Typography variant="body2" color="textSecondary" sx={{ fontStyle: 'italic' }}>
          {typeof property.currentValue === 'number' ? formatNumber(property.currentValue, property.unit) : [String(property.currentValue ?? 'N/A'), property.unit].filter(Boolean).join(' ')}
        </Typography>
      )
    }

    if (property.valueType === 'Boolean') {
      return (
        <FormControlLabel
          control={
            <Switch
              checked={Boolean(value)}
              onChange={(e) => {
                const newValue = e.target.checked
                setValue(newValue)
                commandMutation.mutate({ [property.key]: newValue })
              }}
              disabled={!canControl || commandMutation.isPending}
            />
          }
          label={value ? 'ON' : 'OFF'}
        />
      )
    }

    if (property.valueType === 'Enum' && property.allowedValues) {
      return (
        <Box sx={{ display: 'flex', gap: 1 }}>
          <TextField
            select
            size="small"
            value={String(value)}
            onChange={(e) => setValue(e.target.value)}
            disabled={!canControl || commandMutation.isPending}
            sx={{ minWidth: 120 }}
          >
            {property.allowedValues.map((opt) => (
              <MenuItem key={opt} value={opt}>
                {opt}
              </MenuItem>
            ))}
          </TextField>
          <Button
            size="small"
            variant="contained"
            onClick={handleUpdate}
            disabled={!canControl || commandMutation.isPending || value === property.currentValue}
          >
            Update
          </Button>
        </Box>
      )
    }

    if (property.valueType === 'Number') {
      return (
        <DecimalGuardContext value={numberGuard.registry}>
          <Box sx={{ display: 'flex', gap: 1 }}>
            <DecimalField
              size="small"
              value={typeof value === 'number' ? value : null}
              onChange={(next) => setValue(next ?? '')}
              min={property.minValue}
              max={property.maxValue}
              disabled={!canControl || commandMutation.isPending}
            />
            <Button
              size="small"
              variant="contained"
              onClick={handleUpdate}
              disabled={
                !canControl ||
                commandMutation.isPending ||
                numberGuard.blocked ||
                typeof value !== 'number' ||
                !Number.isFinite(value) ||
                value === property.currentValue
              }
            >
              Set
            </Button>
          </Box>
        </DecimalGuardContext>
      )
    }

    return (
      <Box sx={{ display: 'flex', gap: 1 }}>
        <TextField
          size="small"
          value={value}
          onChange={(e) => {
            setValue(e.target.value)
          }}
          disabled={!canControl || commandMutation.isPending}
        />
        <Button
          size="small"
          variant="contained"
          onClick={handleUpdate}
          disabled={!canControl || commandMutation.isPending || value === property.currentValue}
        >
          Set
        </Button>
      </Box>
    )
  }

  return (
    <Box sx={{ py: 1, borderBottom: '1px solid', borderColor: 'divider' }}>
      <Box sx={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
        <Box>
          <Typography variant="body2" sx={{ fontWeight: 600 }}>
            {property.displayName}
          </Typography>
          <Typography variant="caption" color="textSecondary">
            {property.key} · {property.valueType}
          </Typography>
          {property.description && (
            <Typography variant="caption" sx={{ display: 'block' }} color="textSecondary">
              {property.description}
            </Typography>
          )}
        </Box>
        <Box>{renderControl()}</Box>
      </Box>
      {commandMutation.error && (
        <Alert
          severity="error"
          onClose={() => commandMutation.reset()}
          sx={{ mt: 1 }}
          data-testid={`raw-property-error-${property.key}`}
        >
          {commandMutation.error.message}
        </Alert>
      )}
    </Box>
  )
}
