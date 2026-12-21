import type { PluginConfigFieldResponse } from '../../contracts/generated/plugins'
import { getInitialConfig } from '../admin/pluginConfigInitial'

function parseObject(configurationJson: string): Record<string, unknown> {
  try {
    const parsed = JSON.parse(configurationJson) as unknown
    return typeof parsed === 'object' && parsed !== null && !Array.isArray(parsed)
      ? (parsed as Record<string, unknown>)
      : {}
  } catch {
    return {}
  }
}

function textOf(value: unknown): string {
  if (value === undefined || value === null) return ''
  if (typeof value === 'string') return value
  if (typeof value === 'number' || typeof value === 'boolean') return String(value)
  return JSON.stringify(value)
}

export function schemaTriggerValues(
  fields: PluginConfigFieldResponse[],
  configurationJson: string,
): Record<string, string> {
  const stored = parseObject(configurationJson)
  return Object.fromEntries(fields.map((field) => [field.name, textOf(stored[field.name])]))
}

export function schemaTriggerConfigurationJson(
  fields: PluginConfigFieldResponse[],
  configurationJson: string,
  values: Record<string, string>,
): string {
  const config = parseObject(configurationJson)
  for (const field of fields) {
    const value = values[field.name] ?? ''
    if (value === '') delete config[field.name]
    else config[field.name] = value
  }
  return JSON.stringify(config)
}

export function initialSchemaTriggerConfigurationJson(fields: PluginConfigFieldResponse[]): string {
  return schemaTriggerConfigurationJson(fields, '{}', getInitialConfig(fields))
}
