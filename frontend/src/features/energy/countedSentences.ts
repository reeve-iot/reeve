import type { HomeElectricityCount, NamedDevice } from '../../contracts/generated/dashboards'

export interface CountedSentences {
  counted: string
  advice: string | null
}

const SHOWN_NAMES = 3

function joinNames(names: readonly string[], conjunction: 'and' | 'or' | 'nor'): string {
  const unique = [...new Set(names)]
  if (unique.length > SHOWN_NAMES) {
    return `${unique.slice(0, SHOWN_NAMES).join(', ')} and ${unique.length - SHOWN_NAMES} more`
  }
  if (unique.length < 2) return unique.join('')
  return `${unique.slice(0, -1).join(', ')} ${conjunction} ${unique[unique.length - 1]}`
}

function deviceNames(devices: readonly NamedDevice[]): string[] {
  return devices.map((device) => device.deviceName)
}

function countedSentence(count: HomeElectricityCount): string {
  const silent = deviceNames(count.silentMains)
  const one = silent.length === 1
  switch (count.basis) {
    case 'MainMeters':
      return `Measured by ${joinNames(
        count.readings.map((reading) => reading.deviceName),
        'and',
      )}.`
    case 'SubMeters':
      return `${joinNames(silent, 'and')} ${one ? 'gives' : 'give'} no usable reading here, so the meters behind ${one ? 'it' : 'them'} are counted instead. The result is incomplete.`
    case 'AllDevices':
      return silent.length === 0
        ? 'No main meter is counted. This adds up every device that measures electricity, so it is approximate.'
        : `Neither ${joinNames(silent, 'nor')} nor the meters behind ${one ? 'it' : 'them'} give a usable reading here. This adds up every device with a reading, so it is approximate.`
  }
}

export function countedSentences(count: HomeElectricityCount): CountedSentences {
  const lone = deviceNames(count.loneMeters)
  return {
    counted: countedSentence(count),
    advice:
      lone.length === 0
        ? null
        : `If ${joinNames(lone, 'or')} measures the whole home, the other devices are counted twice. Add a meter for each plug and choose it as the parent meter.`,
  }
}
