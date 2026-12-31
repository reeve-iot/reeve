import type { AutomationHoldReasons } from '../../contracts/generated/automations'

const HOLDS: Record<AutomationHoldReasons, { cause: string; repair: string }> = {
  'device model': {
    cause: 'a device it uses changed',
    repair: 'Fix what names the missing feature, in the automation or its workflow, or wait for the device to offer it again.',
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

export function describeHold(reason: AutomationHoldReasons): string {
  return `On hold because ${HOLDS[reason].cause}.`
}

export function describeRepair(reason: AutomationHoldReasons): string {
  return HOLDS[reason].repair
}
