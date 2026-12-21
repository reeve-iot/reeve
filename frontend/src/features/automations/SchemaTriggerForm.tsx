import Stack from '@mui/material/Stack'
import type { PluginConfigFieldResponse } from '../../contracts/generated/plugins'
import { PluginConfigFields } from '../admin/PluginConfigFields'
import { schemaTriggerConfigurationJson, schemaTriggerValues } from './schemaTriggerConfig'

interface SchemaTriggerFormProps {
  fields: PluginConfigFieldResponse[]
  configurationJson: string
  onChange: (configurationJson: string) => void
  disabled?: boolean
  isEditingExisting?: boolean
}

export function SchemaTriggerForm({
  fields,
  configurationJson,
  onChange,
  disabled = false,
  isEditingExisting = false,
}: SchemaTriggerFormProps) {
  const values = schemaTriggerValues(fields, configurationJson)

  return (
    <Stack spacing={2} data-testid="schema-trigger-form">
      <PluginConfigFields
        fields={fields}
        config={values}
        onChange={(name, value) =>
          onChange(schemaTriggerConfigurationJson(fields, configurationJson, { ...values, [name]: value }))
        }
        disabled={disabled}
        isEditingExisting={isEditingExisting}
        pinVersion={false}
        secretReferences={false}
      />
    </Stack>
  )
}
