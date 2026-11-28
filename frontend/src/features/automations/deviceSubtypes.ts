import { DEVICE_TYPE_VALUES, DeviceTypes, type DeviceType } from '../../contracts/deviceTypes'

const SUFFIX = 'Device'

export function deviceSubtypeOf(type: DeviceType): string {
  return `${type}${SUFFIX}`
}

export const DEVICE_SUBTYPES: readonly string[] = DEVICE_TYPE_VALUES
  .filter((type) => type !== DeviceTypes.Unknown)
  .map(deviceSubtypeOf)

export const DEVICE_SUBTYPE_COLLECTIONS: readonly string[] = DEVICE_SUBTYPES.map((subtype) => `Collection<${subtype}>`)

export function deviceTypeOfSubtypeTerm(term: string): DeviceType | null {
  const name = term.endsWith('?') ? term.slice(0, -1) : term
  return DEVICE_TYPE_VALUES.find((type) => type !== DeviceTypes.Unknown && deviceSubtypeOf(type) === name) ?? null
}

export function isDeviceTerm(term: string | undefined): boolean {
  if (term === undefined) return false
  const name = term.endsWith('?') ? term.slice(0, -1) : term
  return name.toLowerCase() === 'device' || deviceTypeOfSubtypeTerm(name) !== null
}

export function devicesOfTerm<T extends { deviceType: string }>(devices: readonly T[], term: string | undefined): T[] {
  const required = term === undefined ? null : deviceTypeOfSubtypeTerm(term)
  return required === null ? [...devices] : devices.filter((device) => device.deviceType === required)
}

export function devicesOffered<T extends { id: string; deviceType: string }>(
  devices: readonly T[], term: string | undefined, stored: unknown,
): T[] {
  const listed = devicesOfTerm(devices, term)
  const foreign = typeof stored === 'string' && !listed.some((d) => d.id === stored) ? devices.find((d) => d.id === stored) : undefined
  return foreign === undefined ? listed : [...listed, foreign]
}

export function isNullableTerm(term: string | undefined): boolean {
  return term !== undefined && term.endsWith('?')
}

export function unknownDeviceLabel(id: string): string {
  return `Unknown device ${id}`
}

export function isUnlistedDeviceId(devices: readonly { id: string }[], stored: unknown): stored is string {
  return typeof stored === 'string' && stored !== '' && !devices.some((d) => d.id === stored)
}
