import type { UseQueryOptions } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/apiErrors'
import { queryKeys } from '../../lib/queryKeys'
import type { TypedDeviceDetail } from '../../contracts/typedDeviceContracts'
import { deviceOfDetail, type Device } from './deviceStore'

const BULK_READ_LIMIT = 100
const DETAILS_STALE_MS = 30_000

interface PendingRead {
  promise: Promise<TypedDeviceDetail>
  resolve: (device: TypedDeviceDetail) => void
  reject: (error: unknown) => void
}

let pending = new Map<string, PendingRead>()

function createPendingRead(): PendingRead {
  let resolve!: PendingRead['resolve']
  let reject!: PendingRead['reject']
  const promise = new Promise<TypedDeviceDetail>((onResolve, onReject) => {
    resolve = onResolve
    reject = onReject
  })
  return { promise, resolve, reject }
}

async function readPart(part: [string, PendingRead][]): Promise<void> {
  try {
    const devices = await apiClient.devices.getTypedDevicesBulk(part.map(([id]) => id))
    const found = new Map(devices.map((device) => [device.id.toLowerCase(), device]))
    for (const [id, read] of part) {
      const device = found.get(id.toLowerCase())
      if (device) read.resolve(device)
      else read.reject(new ApiError('Device not found', 404, 'device.not-found'))
    }
  } catch (error) {
    for (const [, read] of part) read.reject(error)
  }
}

function flush(): void {
  const batch = [...pending]
  pending = new Map()
  for (let start = 0; start < batch.length; start += BULK_READ_LIMIT) {
    void readPart(batch.slice(start, start + BULK_READ_LIMIT))
  }
}

export function readDeviceJoined(deviceId: string): Promise<TypedDeviceDetail> {
  const joined = pending.get(deviceId)
  if (joined) return joined.promise
  if (pending.size === 0) setTimeout(flush, 0)
  const read = createPendingRead()
  pending.set(deviceId, read)
  return read.promise
}

export function deviceQueryOptions(deviceId: string): UseQueryOptions<Device> {
  const queryKey = queryKeys.typedDevice(deviceId)
  return {
    queryKey,
    queryFn: async ({ client }) => {
      const detail = await readDeviceJoined(deviceId)
      return deviceOfDetail(detail, client.getQueryData<Device>(queryKey))
    },
    gcTime: Infinity,
    staleTime: (query) => (query.state.data?.details ? DETAILS_STALE_MS : 0),
  }
}

export function deviceCoreQueryOptions(deviceId: string): UseQueryOptions<Device> {
  return { ...deviceQueryOptions(deviceId), staleTime: Infinity }
}
