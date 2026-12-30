import type { SvgIconComponent } from '@mui/icons-material'
import ThermostatOutlined from '@mui/icons-material/ThermostatOutlined'
import WaterDropOutlined from '@mui/icons-material/WaterDropOutlined'
import SpeedOutlined from '@mui/icons-material/SpeedOutlined'
import LightModeOutlined from '@mui/icons-material/LightModeOutlined'
import WbSunnyOutlined from '@mui/icons-material/WbSunnyOutlined'
import GrassOutlined from '@mui/icons-material/GrassOutlined'
import Co2Outlined from '@mui/icons-material/Co2Outlined'
import ScienceOutlined from '@mui/icons-material/ScienceOutlined'
import GrainOutlined from '@mui/icons-material/GrainOutlined'
import BlurOnOutlined from '@mui/icons-material/BlurOnOutlined'
import BlurLinearOutlined from '@mui/icons-material/BlurLinearOutlined'
import BiotechOutlined from '@mui/icons-material/BiotechOutlined'
import AirOutlined from '@mui/icons-material/AirOutlined'
import GraphicEqOutlined from '@mui/icons-material/GraphicEqOutlined'
import ElectricBoltOutlined from '@mui/icons-material/ElectricBoltOutlined'
import EnergySavingsLeafOutlined from '@mui/icons-material/EnergySavingsLeafOutlined'
import BoltOutlined from '@mui/icons-material/BoltOutlined'
import PowerOutlined from '@mui/icons-material/PowerOutlined'
import WaterDamageOutlined from '@mui/icons-material/WaterDamageOutlined'
import UmbrellaOutlined from '@mui/icons-material/UmbrellaOutlined'
import AcUnitOutlined from '@mui/icons-material/AcUnitOutlined'
import PersonOutlined from '@mui/icons-material/PersonOutlined'
import SensorsOutlined from '@mui/icons-material/SensorsOutlined'
import DirectionsRunOutlined from '@mui/icons-material/DirectionsRunOutlined'
import VibrationOutlined from '@mui/icons-material/VibrationOutlined'
import GppMaybeOutlined from '@mui/icons-material/GppMaybeOutlined'
import PropaneOutlined from '@mui/icons-material/PropaneOutlined'
import BatteryStdOutlined from '@mui/icons-material/BatteryStdOutlined'
import NetworkCheckOutlined from '@mui/icons-material/NetworkCheckOutlined'
import WavesOutlined from '@mui/icons-material/WavesOutlined'
import CloudOutlined from '@mui/icons-material/CloudOutlined'
import FactoryOutlined from '@mui/icons-material/FactoryOutlined'
import BubbleChartOutlined from '@mui/icons-material/BubbleChartOutlined'
import HealthAndSafetyOutlined from '@mui/icons-material/HealthAndSafetyOutlined'
import SellOutlined from '@mui/icons-material/SellOutlined'
import TimerOutlined from '@mui/icons-material/TimerOutlined'
import FilterAltOutlined from '@mui/icons-material/FilterAltOutlined'

import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import { numberValue, toggleValue, formatCanonicalNumber } from './capabilityRendering'
import type { CapabilityModelEntry } from './capabilityRendering'
import { isDiagnosticCapability } from '../capabilityRole'
import { UNKNOWN_DETECTION_LABEL, detectionOf } from '../detection'
import { formatRemainingTime } from './applianceState'

export type TonePalette = 'success.main' | 'warning.main' | 'error.main' | 'text.primary' | 'text.secondary' | 'text.disabled'
export type ToneBg = 'success.50' | 'warning.50' | 'error.50' | 'surface.inset' | 'info.50' | 'primary.50'
export type ToneBorder = 'success.200' | 'warning.200' | 'error.200' | 'divider' | 'info.200' | 'primary.200'

export type SensorGroup = 'environment' | 'airQuality' | 'power' | 'security' | 'device'

export interface TileColors {
  fg: TonePalette
  bg: ToneBg
  border: ToneBorder
}

export interface SensorTreatment {
  group: SensorGroup
  label?: string
  icon?: SvgIconComponent
  format: (entry: CapabilityModelEntry) => string | null
  tone?: (entry: CapabilityModelEntry) => TileColors
}

const OK: TileColors = { fg: 'success.main', bg: 'success.50', border: 'success.200' }
const MODERATE: TileColors = { fg: 'warning.main', bg: 'warning.50', border: 'warning.200' }
const POOR: TileColors = { fg: 'warning.main', bg: 'warning.50', border: 'warning.200' }
const BAD: TileColors = { fg: 'error.main', bg: 'error.50', border: 'error.200' }
const NEUTRAL: TileColors = { fg: 'text.primary', bg: 'surface.inset', border: 'divider' }
const SATURATED: TileColors = { fg: 'text.primary', bg: 'info.50', border: 'info.200' }
const DISABLED: TileColors = { fg: 'text.disabled', bg: 'surface.inset', border: 'divider' }
const UNKNOWN: TileColors = { fg: 'text.secondary', bg: 'surface.inset', border: 'divider' }

function co2Tone(entry: CapabilityModelEntry): TileColors {
  const v = numberValue(entry)
  if (v == null) return DISABLED
  if (v < 800) return OK
  if (v < 1200) return MODERATE
  if (v < 2000) return POOR
  return BAD
}

function pm25Tone(entry: CapabilityModelEntry): TileColors {
  const v = numberValue(entry)
  if (v == null) return DISABLED
  if (v < 12) return OK
  if (v < 35) return MODERATE
  if (v < 55) return POOR
  return BAD
}

function airQualityIndexTone(entry: CapabilityModelEntry): TileColors {
  const v = numberValue(entry)
  if (v == null) return DISABLED
  if (v <= 50) return OK
  if (v <= 100) return MODERATE
  if (v <= 150) return POOR
  return BAD
}

function filterLifeTone(entry: CapabilityModelEntry): TileColors {
  const v = numberValue(entry)
  if (v == null) return DISABLED
  if (v <= 10) return BAD
  if (v <= 25) return MODERATE
  return OK
}

function soilMoistureTone(entry: CapabilityModelEntry): TileColors {
  const v = numberValue(entry)
  if (v == null) return DISABLED
  if (v < 20) return BAD
  if (v < 40) return MODERATE
  if (v <= 80) return OK
  return SATURATED
}

function temperatureTone(entry: CapabilityModelEntry): TileColors {
  const v = numberValue(entry)
  if (v == null) return DISABLED
  if (v > 25) return BAD
  if (v > 18) return OK
  return { fg: 'text.primary', bg: 'info.50', border: 'info.200' }
}

function securityBooleanTone(
  alertColors: TileColors,
  clearColors: TileColors,
) {
  return (entry: CapabilityModelEntry): TileColors => {
    const v = toggleValue(entry)
    if (v == null) return DISABLED
    return v ? alertColors : clearColors
  }
}

export function getBatteryColor(level: number): string {
  if (level > 50) return 'success.main'
  if (level > 20) return 'warning.main'
  return 'error.main'
}

function numFmt(entry: CapabilityModelEntry): string | null {
  const v = numberValue(entry)
  if (v == null) return null
  return formatCanonicalNumber(v, entry.unit)
}

export const genericNumberTreatment: Omit<SensorTreatment, 'group'> = {
  format: (entry) => numFmt(entry),
  tone: () => NEUTRAL,
}

export const genericToggleTreatment: Omit<SensorTreatment, 'group'> = {
  format: (entry) => {
    const v = toggleValue(entry)
    if (v == null) return null
    return v ? 'On' : 'Off'
  },
  tone: (entry) => {
    const v = toggleValue(entry)
    return v == null ? DISABLED : NEUTRAL
  },
}

type BinaryLabels = { onLabel: string; offLabel: string }

const securityBinaryFormat = (labels: BinaryLabels) => (entry: CapabilityModelEntry): string | null => {
  const v = toggleValue(entry)
  if (v == null) return null
  return v ? labels.onLabel : labels.offLabel
}

export const GROUP_ORDER: SensorGroup[] = ['environment', 'airQuality', 'power', 'security', 'device']

const READING_RANKS: Record<string, number> = {
  soilMoisture: 10,
  co2: 20,
  pm25: 30,
  pm10: 40,
  pm1: 50,
  formaldehyde: 60,
  voc: 70,
  airQualityIndex: 80,
  uvIndex: 90,
  temperature: 100,
  currentTemperature: 100,
  humidity: 110,
  pressure: 120,
  illuminance: 130,
  noise: 140,
  power: 150,
  energy: 160,
  current: 170,
  voltage: 180,
  battery: 900,
  batteryLevel: 900,
  batteryLow: 910,
  linkQuality: 920,
}

const UNRANKED_READING = 500

export function readingRank(capabilityKey: string): number {
  const leaf = capabilityKey.slice(capabilityKey.lastIndexOf('.') + 1)
  return READING_RANKS[leaf] ?? UNRANKED_READING
}

export const GROUP_LABELS: Record<SensorGroup, string> = {
  environment: 'Environment',
  airQuality: 'Air quality',
  power: 'Power',
  security: 'Security',
  device: 'Device',
}

const SENSOR_KEY_TREATMENTS: Record<string, SensorTreatment> = {
  'sensor.temperature': {
    group: 'environment',
    label: 'Temperature',
    icon: ThermostatOutlined,
    format: (entry) => {
      const v = numberValue(entry)
      if (v == null) return null
      return formatCanonicalNumber(v, entry.unit ?? 'celsius')
    },
    tone: temperatureTone,
  },
  'sensor.humidity': {
    group: 'environment',
    label: 'Humidity',
    icon: WaterDropOutlined,
    format: (entry) => {
      const v = numberValue(entry)
      if (v == null) return null
      return formatCanonicalNumber(v, entry.unit ?? 'percent')
    },
    tone: () => ({ fg: 'text.primary', bg: 'primary.50', border: 'primary.200' }),
  },
  'sensor.pressure': {
    group: 'environment',
    label: 'Pressure',
    icon: SpeedOutlined,
    format: (entry) => {
      const v = numberValue(entry)
      if (v == null) return null
      return formatCanonicalNumber(v, entry.unit ?? 'hectopascal')
    },
    tone: () => NEUTRAL,
  },
  'sensor.illuminance': {
    group: 'environment',
    label: 'Illuminance',
    icon: LightModeOutlined,
    format: numFmt,
    tone: () => ({ fg: 'warning.main', bg: 'warning.50', border: 'warning.200' }),
  },
  'sensor.soilMoisture': {
    group: 'environment',
    label: 'Soil moisture',
    icon: GrassOutlined,
    format: numFmt,
    tone: soilMoistureTone,
  },
  'sensor.flow': {
    group: 'environment',
    label: 'Flow',
    icon: WavesOutlined,
    format: numFmt,
    tone: () => NEUTRAL,
  },
  'sensor.uvIndex': {
    group: 'environment',
    label: 'UV index',
    icon: WbSunnyOutlined,
    format: numFmt,
    tone: (entry) => {
      const v = numberValue(entry)
      if (v == null) return DISABLED
      if (v <= 2) return OK
      if (v <= 5) return MODERATE
      if (v <= 7) return POOR
      return BAD
    },
  },

  'sensor.co2': {
    group: 'airQuality',
    label: 'CO₂',
    icon: Co2Outlined,
    format: numFmt,
    tone: co2Tone,
  },
  'sensor.voc': {
    group: 'airQuality',
    label: 'VOC',
    icon: ScienceOutlined,
    format: numFmt,
    tone: () => NEUTRAL,
  },
  'sensor.pm1': {
    group: 'airQuality',
    label: 'PM1',
    icon: GrainOutlined,
    format: numFmt,
    tone: () => NEUTRAL,
  },
  'sensor.pm25': {
    group: 'airQuality',
    label: 'PM2.5',
    icon: BlurOnOutlined,
    format: numFmt,
    tone: pm25Tone,
  },
  'sensor.pm10': {
    group: 'airQuality',
    label: 'PM10',
    icon: BlurLinearOutlined,
    format: numFmt,
    tone: () => NEUTRAL,
  },
  'sensor.formaldehyde': {
    group: 'airQuality',
    label: 'Formaldehyde',
    icon: BiotechOutlined,
    format: numFmt,
    tone: () => NEUTRAL,
  },
  'sensor.carbonMonoxide': {
    group: 'airQuality',
    label: 'CO',
    icon: CloudOutlined,
    format: numFmt,
    tone: () => NEUTRAL,
  },
  'sensor.nitrogenDioxide': {
    group: 'airQuality',
    label: 'NO₂',
    icon: FactoryOutlined,
    format: numFmt,
    tone: () => NEUTRAL,
  },
  'sensor.ozone': {
    group: 'airQuality',
    label: 'Ozone',
    icon: BubbleChartOutlined,
    format: numFmt,
    tone: () => NEUTRAL,
  },
  'sensor.radon': {
    group: 'airQuality',
    label: 'Radon',
    icon: HealthAndSafetyOutlined,
    format: numFmt,
    tone: () => NEUTRAL,
  },
  'sensor.airQualityIndex': {
    group: 'airQuality',
    label: 'AQI',
    icon: AirOutlined,
    format: numFmt,
    tone: airQualityIndexTone,
  },
  'sensor.noise': {
    group: 'airQuality',
    label: 'Noise',
    icon: GraphicEqOutlined,
    format: numFmt,
    tone: () => NEUTRAL,
  },

  'sensor.power': {
    group: 'power',
    label: 'Power',
    icon: ElectricBoltOutlined,
    format: numFmt,
    tone: () => NEUTRAL,
  },
  'sensor.energy': {
    group: 'power',
    label: 'Energy',
    icon: EnergySavingsLeafOutlined,
    format: numFmt,
    tone: () => NEUTRAL,
  },
  'sensor.voltage': {
    group: 'power',
    label: 'Voltage',
    icon: BoltOutlined,
    format: numFmt,
    tone: () => NEUTRAL,
  },
  'sensor.current': {
    group: 'power',
    label: 'Current',
    icon: PowerOutlined,
    format: numFmt,
    tone: () => NEUTRAL,
  },
  'sensor.energyPrice': {
    group: 'power',
    label: 'Energy price',
    icon: SellOutlined,
    format: numFmt,
    tone: () => NEUTRAL,
  },
  'sensor.energyPriceCurrency': {
    group: 'power',
    label: 'Price currency',
    icon: SellOutlined,
    format: (entry) => (entry.value?.kind === CapabilityKind.Text ? entry.value.text : null),
    tone: () => NEUTRAL,
  },
  'appliance.remainingTime': {
    group: 'device',
    label: 'Remaining',
    icon: TimerOutlined,
    format: (entry) => {
      const seconds = numberValue(entry)
      return seconds == null ? null : formatRemainingTime(seconds)
    },
    tone: () => NEUTRAL,
  },

  'airpurifier.hepaFilterLife': {
    group: 'device',
    label: 'HEPA filter',
    icon: FilterAltOutlined,
    format: numFmt,
    tone: filterLifeTone,
  },
  'airpurifier.carbonFilterLife': {
    group: 'device',
    label: 'Carbon filter',
    icon: FilterAltOutlined,
    format: numFmt,
    tone: filterLifeTone,
  },

  'sensor.contactOpen': {
    group: 'security',
    label: 'Contact',
    icon: undefined,
    format: securityBinaryFormat({ onLabel: 'Open', offLabel: 'Closed' }),
    tone: securityBooleanTone(MODERATE, OK),
  },
  'sensor.leakDetected': {
    group: 'security',
    label: 'Leak',
    icon: WaterDamageOutlined,
    format: securityBinaryFormat({ onLabel: 'Wet', offLabel: 'Dry' }),
    tone: securityBooleanTone(BAD, OK),
  },
  'sensor.rainDetected': {
    group: 'environment',
    label: 'Rain',
    icon: UmbrellaOutlined,
    format: securityBinaryFormat({ onLabel: 'Raining', offLabel: 'Dry' }),
    tone: (entry) => {
      const v = toggleValue(entry)
      if (v == null) return DISABLED
      return v ? SATURATED : NEUTRAL
    },
  },
  'sensor.freezeDetected': {
    group: 'security',
    label: 'Freeze',
    icon: AcUnitOutlined,
    format: securityBinaryFormat({ onLabel: 'Freezing', offLabel: 'Clear' }),
    tone: securityBooleanTone(MODERATE, OK),
  },
  'sensor.occupancyDetected': {
    group: 'security',
    label: 'Occupancy',
    icon: PersonOutlined,
    format: securityBinaryFormat({ onLabel: 'Occupied', offLabel: 'Clear' }),
    tone: securityBooleanTone(MODERATE, OK),
  },
  'sensor.presenceDetected': {
    group: 'security',
    label: 'Presence',
    icon: SensorsOutlined,
    format: securityBinaryFormat({ onLabel: 'Present', offLabel: 'Clear' }),
    tone: securityBooleanTone(MODERATE, OK),
  },
  'sensor.motionDetected': {
    group: 'security',
    label: 'Motion',
    icon: DirectionsRunOutlined,
    format: securityBinaryFormat({ onLabel: 'Motion', offLabel: 'Clear' }),
    tone: securityBooleanTone(MODERATE, OK),
  },
  'sensor.vibrationDetected': {
    group: 'security',
    label: 'Vibration',
    icon: VibrationOutlined,
    format: securityBinaryFormat({ onLabel: 'Vibration', offLabel: 'Still' }),
    tone: securityBooleanTone(MODERATE, OK),
  },
  'sensor.tamperDetected': {
    group: 'security',
    label: 'Tamper',
    icon: GppMaybeOutlined,
    format: securityBinaryFormat({ onLabel: 'Tamper', offLabel: 'OK' }),
    tone: securityBooleanTone(BAD, OK),
  },
  'sensor.gasDetected': {
    group: 'security',
    label: 'Gas',
    icon: PropaneOutlined,
    format: securityBinaryFormat({ onLabel: 'Gas', offLabel: 'Clear' }),
    tone: securityBooleanTone(BAD, OK),
  },

  'sensor.batteryLevel': {
    group: 'device',
    label: 'Battery',
    icon: BatteryStdOutlined,
    format: numFmt,
    tone: (entry) => {
      const v = numberValue(entry)
      if (v == null) return DISABLED
      return NEUTRAL
    },
  },
  'sensor.batteryLow': {
    group: 'device',
    label: 'Battery low',
    icon: BatteryStdOutlined,
    format: securityBinaryFormat({ onLabel: 'Low', offLabel: 'OK' }),
    tone: securityBooleanTone(BAD, OK),
  },
  'sensor.linkQuality': {
    group: 'device',
    label: 'Signal',
    icon: NetworkCheckOutlined,
    format: (entry) => {
      const v = numberValue(entry)
      return v != null ? formatLinkQualityPercent(v) : null
    },
    tone: () => NEUTRAL,
  },
}

const AIR_PURIFIER_READING_NAMES = [
  'temperature',
  'humidity',
  'co2',
  'voc',
  'pm1',
  'pm25',
  'pm10',
  'formaldehyde',
  'airQualityIndex',
] as const

export const SENSOR_TREATMENTS: Record<string, SensorTreatment> = {
  ...SENSOR_KEY_TREATMENTS,
  ...Object.fromEntries(
    AIR_PURIFIER_READING_NAMES.map((name) => [`airpurifier.${name}`, SENSOR_KEY_TREATMENTS[`sensor.${name}`]]),
  ),
}

function treatmentFor(metricName: string): SensorTreatment | undefined {
  return SENSOR_TREATMENTS[metricName] ?? SENSOR_TREATMENTS[`sensor.${metricName.slice(metricName.lastIndexOf('.') + 1)}`]
}

export function metricLabel(metricName: string): string | undefined {
  return treatmentFor(metricName)?.label
}

export function metricImportance(metricName: string): number {
  const group = isDiagnosticCapability(metricName) ? 'device' : (treatmentFor(metricName)?.group ?? 'power')
  return GROUP_ORDER.indexOf(group) * 1000 + readingRank(metricName)
}

export const SUPPRESSED_WHEN_BATTERY_LEVEL = new Set(['sensor.batteryLow'])

export function formatLinkQualityPercent(lqi: number): string {
  const pct = Math.round((Math.max(0, Math.min(255, lqi)) / 255) * 100)
  return formatCanonicalNumber(pct, PERCENT_UNIT)
}

const PERCENT_UNIT = 'percent'

export function isDiagnosticMeasurement(entry: CapabilityModelEntry): boolean {
  const bespoke = SENSOR_TREATMENTS[entry.key]
  return bespoke !== undefined && bespoke.group !== 'device' && isDiagnosticCapability(entry.key)
}

export function capabilityLabel(entry: CapabilityModelEntry): string {
  return getTreatment(entry).label ?? entry.label
}

export function getTreatment(entry: CapabilityModelEntry): SensorTreatment {
  const bespoke = SENSOR_TREATMENTS[entry.key]
  if (bespoke != null) return isDiagnosticMeasurement(entry) ? { ...bespoke, group: 'device' } : bespoke

  if (entry.kind === CapabilityKind.Number) {
    return { group: 'device', ...genericNumberTreatment }
  }
  if (entry.kind === CapabilityKind.Toggle) {
    return { group: 'device', ...genericToggleTreatment }
  }
  return {
    group: 'device',
    format: (e) => {
      if (e.value?.kind === CapabilityKind.Text || e.value?.kind === CapabilityKind.Enum) {
        return e.value.text
      }
      return null
    },
    tone: () => NEUTRAL,
  }
}

function isDetection(entry: CapabilityModelEntry): boolean {
  return SENSOR_TREATMENTS[entry.key]?.group === 'security'
}

export function withoutUntrustedClears(
  model: ReadonlyMap<string, CapabilityModelEntry>,
  unavailable: boolean,
): Map<string, CapabilityModelEntry> {
  return new Map(
    [...model].map(([key, entry]) => [
      key,
      isDetection(entry) && detectionOf([toggleValue(entry)], unavailable) === 'unknown' ? { ...entry, value: null } : entry,
    ]),
  )
}

export function getSensorCardTreatment(entry: CapabilityModelEntry): SensorTreatment {
  const treatment = getTreatment(entry)
  if (!isDetection(entry) || toggleValue(entry) !== null) return treatment
  return { ...treatment, format: () => UNKNOWN_DETECTION_LABEL, tone: () => UNKNOWN }
}
