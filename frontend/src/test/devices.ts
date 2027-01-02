import type { QueryClient } from '@tanstack/react-query'
import { vi } from 'vitest'
import type { TypedDeviceDetail, TypedDeviceSummary } from '../contracts/typedDeviceContracts'
import { deviceOfDetail, detailOf, type Device } from '../features/devices/deviceStore'
import { deviceListQueryOptions, fillDevices } from '../features/devices/typedDevicesQuery'
import { apiClient } from '../lib/api'
import { queryKeys } from '../lib/queryKeys'

export function seedDevices(client: QueryClient, seeded: readonly (Record<string, unknown> & { id: string })[]): void {
  const devices = seeded as readonly TypedDeviceSummary[]
  fillDevices(client, devices)
  client.setQueryData(queryKeys.typedDevices, devices.map((device) => device.id))
}

export function cachedDevice(client: QueryClient, id: string): Device | undefined {
  return client.getQueryData<Device>(queryKeys.typedDevice(id))
}

export function listedDevices(client: QueryClient): Device[] | undefined {
  return client
    .getQueryData<string[]>(queryKeys.typedDevices)
    ?.flatMap((id) => cachedDevice(client, id) ?? [])
}

export function answerDevice(detail: TypedDeviceDetail) {
  return vi
    .spyOn(apiClient.devices, 'getTypedDevicesBulk')
    .mockImplementation(async (ids) => ids.map((id) => ({ ...detail, id })))
}

export function listOptions(read: () => Promise<TypedDeviceSummary[]>): typeof deviceListQueryOptions {
  return {
    ...deviceListQueryOptions,
    queryFn: async ({ client }) => {
      const devices = await read()
      fillDevices(client, devices)
      return devices.map((device) => device.id)
    },
  }
}

export function seedDevice(client: QueryClient, detail: Record<string, unknown> & { id: string }): void {
  client.setQueryData(queryKeys.typedDevice(detail.id), deviceOfDetail(detail as unknown as TypedDeviceDetail, undefined))
}

export function cachedDetail(client: QueryClient, id: string): TypedDeviceDetail | undefined {
  return detailOf(cachedDevice(client, id))
}
