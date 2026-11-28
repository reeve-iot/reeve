import type { PluginConfigFieldResponse } from '../../contracts/generated/plugins'

export function getInitialConfig(
  fields: PluginConfigFieldResponse[],
  existingConfig?: Record<string, string>,
  overrides?: Record<string, string>,
): Record<string, string> {
  const config: Record<string, string> = {}
  for (const field of fields) {
    if (existingConfig && field.name in existingConfig) {
      config[field.name] = existingConfig[field.name]
    } else if (overrides && field.name in overrides) {
      config[field.name] = overrides[field.name]
    } else {
      config[field.name] = field.defaultValue ?? ''
    }
  }
  return config
}
