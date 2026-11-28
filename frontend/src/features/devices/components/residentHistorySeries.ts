import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import type { CapabilityRole } from '../../../contracts/generated/canonicalDevices'
import type { NumericDevicePropertyResponse } from '../../../contracts/generated/dashboards'
import { capabilityRole, isCatalogueCapability } from '../capabilityRole'
import { DeviceCategory, normalizeDeviceCategory, type DeviceCategoryKey } from '../deviceCategory'
import { formatCanonicalUnit, isMappedCanonicalUnit } from '../controls/capabilityRendering'
import { metricLabel } from '../controls/sensorCapabilityTreatments'

export type HistoryChartSurface = 'operator' | 'resident'

export function normalizeMetricToken(metricName: string): string {
  const lastSegment = metricName.split('.').pop() ?? metricName
  return lastSegment.toLowerCase().replace(/[^a-z0-9]/g, '')
}

export function seriesRole(property: NumericDevicePropertyResponse): CapabilityRole | null {
  if (!isCatalogueCapability(property.metricName)) return null
  return property.role ?? capabilityRole(property.metricName)
}

export function isResidentSafeSeriesName(
  displayName: string | null | undefined,
  metricName: string,
): boolean {
  const name = displayName?.trim() ?? ''
  if (name === '') return false
  if (name === metricName.trim()) return false
  if (name.includes('_')) return false
  if (/^[A-Za-z0-9]+(\.[A-Za-z0-9]+)+$/.test(name)) return false
  return true
}

export function isTechnicalSeries(property: NumericDevicePropertyResponse): boolean {
  return property.unit == null || property.unit === ''
}

const PERIPHERAL_CONTROL_CATEGORIES: ReadonlySet<DeviceCategoryKey> = new Set([DeviceCategory.Camera, DeviceCategory.MediaPlayer])

export function chartsControls(device: Pick<TypedDeviceSummary, 'deviceType'> | null | undefined): boolean {
  const category = normalizeDeviceCategory(device?.deviceType)
  return category !== null && !PERIPHERAL_CONTROL_CATEGORIES.has(category)
}

export function selectResidentSeries(
  properties: readonly NumericDevicePropertyResponse[],
  withControls = false,
): NumericDevicePropertyResponse[] {
  return properties.filter((property) => {
    const role = seriesRole(property)
    return (
      (role === 'Reading' || (role === 'Control' && withControls)) &&
      !isTechnicalSeries(property) &&
      isResidentSafeSeriesName(property.displayName, property.metricName)
    )
  })
}

export function seriesUnitSymbol(unit: string | null | undefined): string {
  return isMappedCanonicalUnit(unit) ? formatCanonicalUnit(unit) : ''
}

export function readableSeriesName(displayName: string | null | undefined, metricName: string): string | null {
  const name = displayName?.trim() || null
  const label = metricLabel(metricName)
  if (label && (name == null || normalizeMetricToken(name) === normalizeMetricToken(metricName))) return label
  return name
}
