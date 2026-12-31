import { automationHoldReasonsSchema, type AutomationHoldReasons, type AutomationHoldResponse } from '../../contracts/generated/automations'

const HOLDS: Record<AutomationHoldReasons, { cause: string; repair: string }> = {
  'device model': {
    cause: 'a device it uses changed',
    repair: 'Open the automation and its workflow and choose something the device offers now, or wait until the device offers the old feature again.',
  },
  'workflow inputs changed': {
    cause: "its workflow's inputs changed",
    repair: "Save the automation with values that fit the workflow's inputs.",
  },
  'device removed': {
    cause: 'a device it uses was removed',
    repair: 'Point the automation and its workflow at a device that exists.',
  },
}

const UNKNOWN_HOLD = {
  cause: 'something it depends on changed',
  repair: 'Open the automation and check what it uses.',
}

function holdText(reason: AutomationHoldResponse['reason']) {
  const known = automationHoldReasonsSchema.safeParse(reason)
  return known.success ? HOLDS[known.data] : UNKNOWN_HOLD
}

export function describeHold(reason: AutomationHoldResponse['reason']): string {
  return `On hold because ${holdText(reason).cause}.`
}

export function describeRepair(reason: AutomationHoldResponse['reason']): string {
  return holdText(reason).repair
}
