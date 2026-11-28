const DEVICE_MODEL_DISABLED_REASON = 'device model'
const WORKFLOW_INPUTS_DISABLED_REASON = 'workflow inputs changed'
const DEVICE_REMOVED_DISABLED_REASON = 'device removed'

export function describeDisabledReason(reason: string | null): string {
  switch (reason) {
    case DEVICE_MODEL_DISABLED_REASON: return 'a device it uses changed'
    case WORKFLOW_INPUTS_DISABLED_REASON: return "its workflow's inputs changed"
    case DEVICE_REMOVED_DISABLED_REASON: return 'a device it uses was removed'
    default: return 'something it depends on changed'
  }
}

export function describeDisabledState(reason: string | null, modelBlocked: boolean): string | null {
  if (reason !== null) return `Disabled because ${describeDisabledReason(reason)}`
  return modelBlocked ? `Disabled, and blocked because ${describeDisabledReason(DEVICE_MODEL_DISABLED_REASON)}` : null
}
