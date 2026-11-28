const TO_STATE_LABEL = 'To state'
const COMPARISON_VALUE_LABEL = 'Value'

export const STATE_CHANGE_DEVICE_REQUIRED_MESSAGE = 'Device or helper is required'
export const STATE_CHANGE_CAPABILITY_REQUIRED_MESSAGE = 'Capability is required'

export function stateChangeValueLabel(operator: unknown): string {
  return operator == null || operator === 'eq' ? TO_STATE_LABEL : COMPARISON_VALUE_LABEL
}

export const STATE_CHANGE_FIELD_MESSAGES: ReadonlySet<string> = new Set([
  `${TO_STATE_LABEL} is required`,
  `${COMPARISON_VALUE_LABEL} is required`,
])

function isMissing(value: unknown): boolean {
  return value == null || (typeof value === 'string' && value.trim() === '')
}

export function stateChangeValueError(config: { toValue?: unknown; operator?: unknown }): string | null {
  return isMissing(config.toValue) ? `${stateChangeValueLabel(config.operator)} is required` : null
}

export function stateChangeConfigError(config: Record<string, unknown>): string | null {
  if (!isMissing(config.helperId)) return stateChangeValueError(config)
  if (isMissing(config.deviceId)) return STATE_CHANGE_DEVICE_REQUIRED_MESSAGE
  if (isMissing(config.canonicalCapabilityKey)) return STATE_CHANGE_CAPABILITY_REQUIRED_MESSAGE
  return stateChangeValueError(config)
}
