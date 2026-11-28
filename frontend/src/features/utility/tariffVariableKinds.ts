import type { ComponentType, VariableKind, UtilityMeterResponse } from '../../contracts/generated/dashboards'

interface VariableKindInfo {
  label: string
  description: string
}

const VARIABLE_KINDS: Record<VariableKind, VariableKindInfo> = {
  ['Constant']: {
    label: 'Fixed value',
    description: 'A number that does not change, such as a price per kWh or a monthly fee.',
  },
  ['MeasuredUsage']: {
    label: 'Measured usage',
    description: 'The usage a utility meter recorded in the period.',
  },
  ['ScheduledCoefficient']: {
    label: 'Time-of-day value',
    description: 'A value that changes by time of day or weekday through rules, such as a night rate.',
  },
  ['BillingPeriodValue']: {
    label: 'Billing period value',
    description: 'Computed from the billing period: name the variable days_in_period or elapsed_days.',
  },
}

export function variableKindLabel(kind: string): string {
  return VARIABLE_KINDS[kind as VariableKind]?.label ?? kind
}

export function variableKindDescription(kind: string): string {
  return VARIABLE_KINDS[kind as VariableKind]?.description ?? ''
}

const COMPONENT_TYPES: Record<ComponentType, string> = {
  ['PerUsage']: 'Per unit used',
  ['PerScheduledUsage']: 'Per unit used, by time of day',
  ['FixedPerDay']: 'Fixed per day',
  ['FixedPerMonth']: 'Fixed per month',
  ['FixedPerBillingPeriod']: 'Fixed per billing period',
}

export function componentTypeLabel(type: string): string {
  return COMPONENT_TYPES[type as ComponentType] ?? type
}

export type MeterMapping = { kind: 'all' } | { kind: 'meter'; meterId: string } | { kind: 'unreadable' }

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

export function readMeterMapping(mappingConfigJson: string | null | undefined): MeterMapping {
  if (!mappingConfigJson || mappingConfigJson.trim() === '') return { kind: 'all' }
  try {
    const parsed: unknown = JSON.parse(mappingConfigJson)
    if (parsed && typeof parsed === 'object') {
      const entry = Object.entries(parsed).find(([key]) => key.toLowerCase() === 'meterid')
      if (typeof entry?.[1] === 'string' && GUID.test(entry[1])) return { kind: 'meter', meterId: entry[1].toLowerCase() }
    }
  } catch {
  }
  return { kind: 'unreadable' }
}

export function meterMappingJson(meterId: string | null): string | null {
  return meterId ? JSON.stringify({ meterId }) : null
}

export function describeMeterMapping(mappingConfigJson: string | null, meters: UtilityMeterResponse[] | undefined): string {
  const mapping = readMeterMapping(mappingConfigJson)
  if (mapping.kind === 'all') return 'Every meter in the report'
  if (mapping.kind === 'unreadable') return 'Unreadable meter mapping'
  if (meters === undefined) return 'One meter'
  return meters.find((m) => m.id.toLowerCase() === mapping.meterId)?.name ?? 'A deleted meter'
}
