import type { HomeElectricityBasis, NamedDevice } from '../contracts/generated/dashboards'

const DEVICES = {
  M: { id: '00000000-0000-4000-8000-00000000004d', name: 'House meter', amount: 10 },
  W: { id: '00000000-0000-4000-8000-000000000057', name: 'Washing machine', amount: 2 },
  G: { id: '00000000-0000-4000-8000-000000000047', name: 'Garage', amount: 5 },
  F: { id: '00000000-0000-4000-8000-000000000046', name: 'Free socket', amount: 3 },
} as const

export type LayoutDevice = keyof typeof DEVICES

export const layoutDevice = (letter: LayoutDevice) => DEVICES[letter]

function letters(value: string): LayoutDevice[] {
  return [...value] as LayoutDevice[]
}

function named(value: string): NamedDevice[] {
  return letters(value)
    .map((letter) => ({ deviceId: DEVICES[letter].id, deviceName: DEVICES[letter].name }))
    .sort((left, right) => left.deviceName.localeCompare(right.deviceName))
}

export const APPROXIMATE =
  'No meter is marked as measuring the whole supply. This adds up every device that measures electricity, so it is approximate.'

function layout(
  name: string,
  present: string,
  counted: string,
  basis: HomeElectricityBasis,
  silent: string,
  lone: string,
  sentences: { energy: string; advice: string | null; shortfall: string | null; drawingNow: string },
) {
  return {
    name,
    present: letters(present),
    counted: named(counted),
    basis,
    silent: named(silent),
    lone: named(lone),
    total: letters(counted).reduce((sum, letter) => sum + DEVICES[letter].amount, 0),
    ...sentences,
  }
}

export const HOME_LAYOUTS = [
  layout('a forgotten parent meter', 'MWGF', 'MWGF', 'AllDevices', '', 'MWG', {
    energy: APPROXIMATE,
    advice: 'If Garage, House meter or Washing machine measures the whole supply, mark it in Utility meters.',
    shortfall: APPROXIMATE,
    drawingNow: 'Drawing now, approximate',
  }),
  layout('only the washing machine metered', 'WFG', 'WFG', 'AllDevices', '', 'W', {
    energy: APPROXIMATE,
    advice: 'If Washing machine measures the whole supply, mark it in Utility meters.',
    shortfall: APPROXIMATE,
    drawingNow: 'Drawing now, approximate',
  }),
  layout('a marked whole-home meter and free sockets', 'MWF', 'M', 'MainMeters', '', '', {
    energy: 'Measured by House meter.',
    advice: null,
    shortfall: null,
    drawingNow: 'Drawing now',
  }),
  layout('a marked house and a marked garage', 'MWGF', 'MG', 'MainMeters', '', '', {
    energy: 'Measured by Garage and House meter.',
    advice: null,
    shortfall: null,
    drawingNow: 'Drawing now',
  }),
  layout('a silent marked meter', 'MWF', 'W', 'SubMeters', 'M', '', {
    energy: 'House meter gives no reading for this figure. The result is incomplete.',
    advice: null,
    shortfall: 'House meter gives no reading for this figure. The result is incomplete.',
    drawingNow: 'Drawing now, incomplete',
  }),
] as const

export type HomeLayout = (typeof HOME_LAYOUTS)[number]
