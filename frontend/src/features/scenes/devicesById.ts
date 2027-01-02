import type { UseQueryResult } from '@tanstack/react-query'
import type { Device } from '../devices/deviceStore'

export function devicesById(results: readonly UseQueryResult<Device>[]): Record<string, Device> {
  return Object.fromEntries(results.flatMap((result) => (result.data ? [[result.data.id, result.data]] : [])))
}
