import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { CapabilityKind } from '../../contracts/capabilityAvailability'
import { DeviceCategory, type DeviceCategoryKey } from '../devices/deviceCategory'
import {
  buildCapabilityModel,
  expandChannelCapabilities,
  formatCanonicalToken,
  isEnergyCounter,
  type CapabilityModelEntry,
} from '../devices/controls/capabilityRendering'
import { isDiagnosticCapability } from '../devices/capabilityRole'
import { GROUP_ORDER, SENSOR_TREATMENTS, getTreatment } from '../devices/controls/sensorCapabilityTreatments'

export type QuickAction =
  | { control: 'toggle'; entry: CapabilityModelEntry }
  | {
      control: 'level'
      entry: CapabilityModelEntry
      min: number
      max: number
      step: number | null
    }

interface CategoryHeadline {
  action: readonly string[]
  stateTokens: readonly string[]
  readings: readonly string[]
  position?: string
  primaryReading?: string | readonly string[]
}

const NO_HEADLINE: CategoryHeadline = { action: [], stateTokens: [], readings: [] }

const HEADLINES: Readonly<Record<DeviceCategoryKey, CategoryHeadline>> = {
  [DeviceCategory.Light]: {
    action: ['light.isOn', 'light.brightness'],
    stateTokens: [],
    readings: ['light.brightness'],
  },
  [DeviceCategory.Switch]: { action: ['switch.channels[].isOn'], stateTokens: [], readings: [] },
  [DeviceCategory.Outlet]: {
    action: ['outlet.channels[].isOn'],
    stateTokens: [],
    readings: ['outlet.power.power', 'outlet.channels[].brightness'],
    primaryReading: ['outlet.power.power', 'outlet.channels[].brightness'],
  },
  [DeviceCategory.Sensor]: {
    action: [],
    stateTokens: [],
    primaryReading: 'sensor.temperature',
    readings: [
      'sensor.soilMoisture',
      'sensor.temperature',
      'sensor.humidity',
      'sensor.pressure',
      'sensor.illuminance',
      'sensor.flow',
      'sensor.co2',
      'sensor.carbonMonoxide',
      'sensor.pm25',
      'sensor.pm10',
      'sensor.pm1',
      'sensor.formaldehyde',
      'sensor.voc',
      'sensor.nitrogenDioxide',
      'sensor.ozone',
      'sensor.radon',
      'sensor.airQualityIndex',
      'sensor.uvIndex',
      'sensor.noise',
      'sensor.power',
      'sensor.energy',
      'sensor.energyPrice',
      'sensor.voltage',
      'sensor.current',
      'sensor.contactOpen',
      'sensor.motionDetected',
      'sensor.occupancyDetected',
      'sensor.presenceDetected',
      'sensor.leakDetected',
      'sensor.rainDetected',
      'sensor.freezeDetected',
      'sensor.vibrationDetected',
      'sensor.tamperDetected',
      'sensor.gasDetected',
    ],
  },
  [DeviceCategory.Climate]: {
    action: ['climate.targetTemperature', 'climate.heatingSetpoint'],
    stateTokens: ['climate.runningState', 'climate.mode'],
    readings: ['climate.currentTemperature', 'climate.targetTemperature', 'climate.heatingSetpoint'],
  },
  [DeviceCategory.Cover]: {
    action: ['cover.position'],
    stateTokens: [],
    readings: [],
    position: 'cover.position',
  },
  [DeviceCategory.Lock]: {
    action: [],
    stateTokens: ['lock.lockState', 'lock.doorState'],
    readings: [],
  },
  [DeviceCategory.Fan]: {
    action: ['fan.isOn', 'fan.percent'],
    stateTokens: ['fan.fanMode'],
    readings: ['fan.percent'],
  },
  [DeviceCategory.SmokeCoDetector]: {
    action: [],
    stateTokens: ['smokecodetector.alarmState'],
    readings: ['smokecodetector.coPpm'],
  },
  [DeviceCategory.GasDetector]: {
    action: [],
    stateTokens: ['gasdetector.alarmState'],
    readings: ['gasdetector.gasConcentration'],
  },
  [DeviceCategory.Valve]: {
    action: ['valve.isOpen', 'valve.position'],
    stateTokens: ['valve.state'],
    readings: ['valve.position'],
  },
  [DeviceCategory.Siren]: { action: ['siren.isOn'], stateTokens: [], readings: [] },
  [DeviceCategory.Humidifier]: {
    action: ['humidifier.isOn', 'humidifier.targetHumidity'],
    stateTokens: [],
    readings: ['humidifier.currentHumidity', 'humidifier.targetHumidity'],
  },
  [DeviceCategory.WaterHeater]: {
    action: ['waterheater.isOn', 'waterheater.targetTemperature'],
    stateTokens: [],
    readings: ['waterheater.currentTemperature', 'waterheater.targetTemperature'],
  },
  [DeviceCategory.Vacuum]: { action: [], stateTokens: ['vacuum.activity'], readings: [] },
  [DeviceCategory.MediaPlayer]: {
    action: ['mediaplayer.isOn'],
    stateTokens: ['mediaplayer.state'],
    readings: [],
  },
  [DeviceCategory.AlarmControlPanel]: {
    action: [],
    stateTokens: ['alarmcontrolpanel.state'],
    readings: [],
  },
  [DeviceCategory.SceneController]: NO_HEADLINE,
  [DeviceCategory.Camera]: NO_HEADLINE,
  [DeviceCategory.Chime]: NO_HEADLINE,
  [DeviceCategory.Appliance]: {
    action: [],
    stateTokens: ['appliance.operationalState'],
    readings: ['appliance.remainingTime'],
  },
  [DeviceCategory.AirPurifier]: {
    action: ['airpurifier.isOn', 'airpurifier.percent'],
    stateTokens: ['airpurifier.airQuality', 'airpurifier.fanMode'],
    readings: ['airpurifier.pm25', 'airpurifier.airQualityIndex', 'airpurifier.percent'],
  },
  [DeviceCategory.EvCharger]: {
    action: ['evcharger.chargingEnabled'],
    stateTokens: ['evcharger.state'],
    readings: ['evcharger.power', 'evcharger.stateOfCharge'],
  },
  [DeviceCategory.Coordinator]: NO_HEADLINE,
  [DeviceCategory.Presence]: NO_HEADLINE,
  [DeviceCategory.Unknown]: NO_HEADLINE,
}

export type BasicTilePreferences = NonNullable<TypedDeviceSummary['basicTilePreferences']>

export interface TileHeadline {
  quickActionKey: string | null
  stateTokenKeys: readonly string[]
  readingKeys: readonly string[]
  positionKey: string | null
  chosenReadingKeys: readonly string[] | null
  primaryReadingKey: string | null
}

export function tileCapabilityEntries(
  device: Pick<TypedDeviceSummary, 'availabilityDescriptor' | 'canonicalState'>,
): CapabilityModelEntry[] {
  const expanded = expandChannelCapabilities(device.availabilityDescriptor?.capabilities ?? [])
  const model = buildCapabilityModel({
    availabilityDescriptor: { capabilities: expanded },
    canonicalState: device.canonicalState,
  })
  return model === null ? [] : [...model.values()]
}

const CHANNEL_MEMBER_KEY = /\.channels\[\d+\]\.(?!isOn$)/

export function isChannelMemberReading(key: string): boolean {
  return CHANNEL_MEMBER_KEY.test(key)
}

const CHANNEL_GANG_KEY = /\.channels\[\d+\]\.isOn$/

export function isChannelGang(key: string): boolean {
  return CHANNEL_GANG_KEY.test(key)
}

export function isStorableTileKey(key: string): boolean {
  return !key.includes('].') || POWER_GANG_KEY.test(key)
}

export function capabilityName(key: string): string {
  const segments = key.split('.')
  return segments.at(-1) ?? key
}

function headlineShape(key: string): string {
  return key.replace(/\[\d+\]/g, '[]')
}

export function isReadingCandidate(entry: CapabilityModelEntry): boolean {
  if (entry.kind === CapabilityKind.Number) return !isEnergyCounter(entry)
  if (entry.kind === CapabilityKind.Toggle) return SENSOR_TREATMENTS[entry.key] !== undefined
  return false
}

const POWER_TOGGLE_NAMES = new Set(['isOn', 'isOpen', 'chargingEnabled'])
const POWER_GANG_KEY = /^(outlet|switch)\.channels\[\d+\]\.isOn$/

function isPowerToggle(key: string): boolean {
  return isChannelGang(key) ? POWER_GANG_KEY.test(key) : POWER_TOGGLE_NAMES.has(capabilityName(key))
}

export function asQuickAction(entry: CapabilityModelEntry): QuickAction | null {
  if (!entry.controllable) return null
  if (entry.kind === CapabilityKind.Toggle) return isPowerToggle(entry.key) ? { control: 'toggle', entry } : null
  if (entry.kind !== CapabilityKind.Number) return null
  if (typeof entry.min !== 'number' || !Number.isFinite(entry.min)) return null
  if (typeof entry.max !== 'number' || !Number.isFinite(entry.max)) return null
  return { control: 'level', entry, min: entry.min, max: entry.max, step: entry.step ?? null }
}

export function groupedPowerGangs(entries: CapabilityModelEntry[]): CapabilityModelEntry[] {
  const gangs = entries.filter((entry) => POWER_GANG_KEY.test(entry.key) && asQuickAction(entry) !== null)
  return gangs.length < 2 ? [] : gangs
}

export function isStateLineEligible(entry: CapabilityModelEntry): boolean {
  if (isChannelGang(entry.key)) return false
  if (entry.kind === CapabilityKind.Enum || entry.kind === CapabilityKind.OpenEnum) return true
  return isReadingCandidate(entry)
}

function rankedKeys(entries: CapabilityModelEntry[], listIndex: (entry: CapabilityModelEntry) => number): string[] {
  const groupRank = (entry: CapabilityModelEntry) => GROUP_ORDER.indexOf(getTreatment(entry).group)
  return entries
    .map((entry, position) => ({ entry, position }))
    .sort(
      (a, b) =>
        groupRank(a.entry) - groupRank(b.entry) ||
        listIndex(a.entry) - listIndex(b.entry) ||
        a.position - b.position,
    )
    .map(({ entry }) => entry.key)
}

export function chooseTileHeadline(
  category: DeviceCategoryKey | null,
  entries: CapabilityModelEntry[],
): TileHeadline {
  const headline = category === null ? NO_HEADLINE : HEADLINES[category]

  const quickActionKey = chooseQuickAction(headline.action, entries)

  const stateTokenKeys = headline.stateTokens.filter((key) =>
    entries.some((entry) => entry.key === key && entry.kind === CapabilityKind.Enum),
  )

  const named = (list: readonly string[]) => (entry: CapabilityModelEntry) =>
    list.indexOf(headlineShape(entry.key))
  const readingIndex = named(headline.readings)
  const manyChannels = entries.filter((entry) => isChannelGang(entry.key)).length > 1
  const readingKeys = rankedKeys(
    entries.filter(
      (entry) =>
        readingIndex(entry) >= 0 &&
        isReadingCandidate(entry) &&
        !isDiagnosticCapability(entry.key) &&
        !(manyChannels && isChannelMemberReading(entry.key)),
    ),
    readingIndex,
  )

  const positionKey =
    headline.position !== undefined && entries.some((entry) => entry.key === headline.position)
      ? headline.position
      : null

  const primaryShapes = [headline.primaryReading ?? headline.readings[0]].flat()
  const primaryReadingKey =
    primaryShapes
      .map((shape) => entries.find((entry) => headlineShape(entry.key) === shape)?.key)
      .find((key) => key !== undefined) ?? null

  return { quickActionKey, stateTokenKeys, readingKeys, positionKey, chosenReadingKeys: null, primaryReadingKey }
}

export function resolveTileHeadline(
  category: DeviceCategoryKey | null,
  entries: CapabilityModelEntry[],
  preferences: BasicTilePreferences | null | undefined,
): TileHeadline {
  const automatic = chooseTileHeadline(category, entries)
  if (preferences == null) return automatic

  const find = (key: string) => entries.find((entry) => entry.key === key)
  let quickActionKey = automatic.quickActionKey
  if (preferences.quickAction === 'none') {
    quickActionKey = null
  } else if (preferences.quickAction !== 'auto') {
    const chosen = find(preferences.quickAction)
    quickActionKey = chosen !== undefined && asQuickAction(chosen) !== null ? chosen.key : null
  }

  const chosenReadingKeys =
    preferences.stateLine === 'auto'
      ? null
      : preferences.stateLine.filter((key) => {
          const entry = find(key)
          return entry !== undefined && isStateLineEligible(entry)
        })

  return { ...automatic, quickActionKey, chosenReadingKeys }
}

function chooseQuickAction(list: readonly string[], entries: CapabilityModelEntry[]): string | null {
  if (entries.filter((entry) => isChannelGang(entry.key)).length > 1) return null
  for (const shape of list) {
    const entry = entries.find((candidate) => headlineShape(candidate.key) === shape && asQuickAction(candidate) !== null)
    if (entry !== undefined) return entry.key
  }
  return null
}

export type ClimateActivity = 'heating' | 'cooling' | 'idle' | 'off'

export interface ClimateFacts {
  mode: string | null
  runningState: string | null
}

export function climateActivity({ mode, runningState }: ClimateFacts): ClimateActivity | null {
  const modeToken = mode?.toLowerCase() ?? null
  if (modeToken === 'system_off' || modeToken === 'off') return 'off'
  const running = runningState?.toLowerCase() ?? null
  if (running !== null) {
    if (running === 'heat' || running === 'preheating') return 'heating'
    if (running === 'cool') return 'cooling'
    return 'idle'
  }
  return null
}


export function climateActivityOf(entries: readonly CapabilityModelEntry[]): ClimateActivity | null {
  const valueOf = (key: string) => entries.find((entry) => entry.key === key)?.value
  const token = (key: string): string | null => {
    const value = valueOf(key)
    return value?.kind === CapabilityKind.Enum ? value.text : null
  }
  return climateActivity({
    mode: token('climate.mode'),
    runningState: token('climate.runningState'),
  })
}

function spokenReader(
  entries: readonly CapabilityModelEntry[],
  speak: (entry: CapabilityModelEntry) => string | null,
): (keys: readonly string[]) => string | null {
  return (keys) => {
    for (const key of keys) {
      const entry = entries.find((candidate) => candidate.key === key)
      const text = entry === undefined ? null : speak(entry)
      if (text !== null && text !== '') return text
    }
    return null
  }
}

export function describeClimate(
  activity: ClimateActivity,
  entries: readonly CapabilityModelEntry[],
  speak: (entry: CapabilityModelEntry) => string | null,
): string {
  const spoken = spokenReader(entries, speak)
  if (activity === 'off') return 'Off'
  if (activity === 'idle') {
    const current = spoken(['climate.currentTemperature'])
    return current === null ? 'Idle' : `Idle · ${current}`
  }
  const word = activity === 'heating' ? 'Heating' : 'Cooling'
  const target = spoken(setpointKeys(activity === 'heating' ? 'heat' : 'cool'))
  return target === null ? word : `${word} to ${target}`
}

function setpointKeys(kind: 'heat' | 'cool'): readonly string[] {
  return [kind === 'heat' ? 'climate.heatingSetpoint' : 'climate.coolingSetpoint', 'climate.targetTemperature']
}

export function describeClimateMode(
  entries: readonly CapabilityModelEntry[],
  speak: (entry: CapabilityModelEntry) => string | null,
): string | null {
  const modeValue = entries.find((entry) => entry.key === 'climate.mode')?.value
  const mode = modeValue?.kind === CapabilityKind.Enum ? modeValue.text : null
  if (mode === null || mode === '') return null
  const spoken = spokenReader(entries, speak)
  let setpoint: string | null = null
  if (mode === 'heat' || mode === 'cool') {
    const single = spoken(setpointKeys(mode))
    setpoint = single === null ? null : `set to ${single}`
  } else if (mode !== 'dry' && mode !== 'fan_only' && mode !== 'system_off') {
    const low = spoken(['climate.heatingSetpoint'])
    const high = spoken(['climate.coolingSetpoint'])
    setpoint = low !== null && high !== null ? `range ${low} – ${high}` : null
  }
  const room = spoken(['climate.currentTemperature'])
  return [formatCanonicalToken(mode), setpoint, room === null ? null : `room ${room}`]
    .filter((part) => part !== null)
    .join(' · ')
}
