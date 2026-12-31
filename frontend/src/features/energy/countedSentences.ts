import type { HomeElectricityBasis, NamedDevice } from '../../contracts/generated/dashboards'

export interface CountedSentences {
  counted: string
  advice: string | null
}

export interface CountedDevices {
  basis: HomeElectricityBasis
  counted: readonly NamedDevice[]
  silent: readonly NamedDevice[]
  lone: readonly NamedDevice[]
}

const SHOWN_NAMES = 3

function joinNames(devices: readonly NamedDevice[], conjunction: 'and' | 'or'): string {
  const unique = [...new Set(devices.map((device) => device.deviceName))]
  if (unique.length > SHOWN_NAMES) {
    return `${unique.slice(0, SHOWN_NAMES).join(', ')} and ${unique.length - SHOWN_NAMES} more`
  }
  if (unique.length < 2) return unique.join('')
  return `${unique.slice(0, -1).join(', ')} ${conjunction} ${unique[unique.length - 1]}`
}

function noReading(silent: readonly NamedDevice[]): string {
  const several = new Set(silent.map((device) => device.deviceName)).size > 1
  return `${joinNames(silent, 'and')} ${several ? 'give' : 'gives'} no reading for this figure.`
}

const EVERY_DEVICE = 'This adds up every device that measures electricity, so it is approximate.'

export function shortfallSentence(basis: HomeElectricityBasis, silent: readonly NamedDevice[]): string | null {
  switch (basis) {
    case 'MainMeters':
      return null
    case 'SubMeters':
      return `${noReading(silent)} The result is incomplete.`
    case 'AllDevices':
      return silent.length === 0
        ? `No meter is marked as measuring the whole supply. ${EVERY_DEVICE}`
        : `${noReading(silent)} ${EVERY_DEVICE}`
  }
}

export function countedSentences({ basis, counted, silent, lone }: CountedDevices): CountedSentences {
  return {
    counted: shortfallSentence(basis, silent) ?? `Measured by ${joinNames(counted, 'and')}.`,
    advice:
      lone.length === 0
        ? null
        : `If ${joinNames(lone, 'or')} measures the whole supply, mark it in Utility meters.`,
  }
}
