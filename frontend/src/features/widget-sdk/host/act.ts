import type { QueryClient } from '@tanstack/react-query'
import type { TypedDeviceDetail, TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { apiClient } from '../../../lib/api'
import { pluralize } from '../../../lib/plural'
import { currentSessionGeneration, isSessionGenerationStale } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { resolveDeviceCommandTarget } from '../../devices/commandTarget'
import { criticalItemsOfCommand, type CriticalScope } from '../../devices/critical/criticalCommand'
import { confirmCriticalCommand } from '../../devices/critical/criticalConfirmation'
import { typedDeviceQueryOptions } from '../../devices/joinedDeviceRead'
import { typedDevicesQueryOptions } from '../../devices/typedDevicesQuery'
import type { Action, DeviceCommandBatchItem, ResultOf } from '../contract/actions'
import type { WidgetHost } from '../contract/sdk'
import { writeHelper } from './helperWrites'

type DeviceCommandAction = Extract<Action, { kind: 'deviceCommand' }>

function currentData<T>(client: QueryClient, queryKey: readonly unknown[]): T | undefined {
  const state = client.getQueryState<T>(queryKey)
  return state && !state.isInvalidated ? state.data : undefined
}

async function criticalScope(client: QueryClient, deviceId: string): Promise<CriticalScope> {
  const detail = typedDeviceQueryOptions(deviceId)
  try {
    const device =
      currentData<TypedDeviceDetail>(client, detail.queryKey) ??
      currentData<TypedDeviceSummary[]>(client, typedDevicesQueryOptions.queryKey)?.find(
        (listed) => listed.id === deviceId && listed.availabilityDescriptor,
      ) ??
      (await client.query(detail))
    return { deviceName: device.friendlyName, capabilities: device.availabilityDescriptor?.capabilities ?? [] }
  } catch {
    return { deviceName: deviceId, capabilities: 'unknown' }
  }
}

async function thenMarkDevicesStale<T>(client: QueryClient, send: () => Promise<T>): Promise<T> {
  const generation = currentSessionGeneration()
  try {
    return await send()
  } finally {
    if (!isSessionGenerationStale(generation)) {
      void client.invalidateQueries({ queryKey: queryKeys.typedDevices, exact: true, refetchType: 'none' })
    }
  }
}

async function sendDeviceCommand(client: QueryClient, action: DeviceCommandAction): Promise<unknown> {
  const { deviceId } = action
  if (action.form === 'raw') {
    return resolveDeviceCommandTarget('logical', null).setRawProperties(deviceId, { properties: action.properties })
  }
  const target = resolveDeviceCommandTarget('logical', null, await criticalScope(client, deviceId))
  return action.form === 'typed'
    ? target.sendCanonicalCommand(deviceId, { deviceType: action.deviceType, values: action.values })
    : target.sendCanonicalCommandByValue(deviceId, { values: action.values })
}

async function sendDeviceCommands(client: QueryClient, commands: readonly DeviceCommandBatchItem[]): Promise<void> {
  const items = await Promise.all(
    commands.map(async (command) =>
      criticalItemsOfCommand(command.deviceId, await criticalScope(client, command.deviceId), command.values),
    ),
  )
  await confirmCriticalCommand(items.flat())
  const target = resolveDeviceCommandTarget('logical', null)
  const results = await Promise.allSettled(
    commands.map(({ deviceId, deviceType, values }) =>
      target.sendCanonicalCommand(deviceId, { deviceType, values }),
    ),
  )
  const failed = results.filter((result) => result.status === 'rejected').length
  if (failed > 0) throw new Error(`${failed} of ${pluralize(commands.length, 'command')} failed`)
}

function perform(client: QueryClient, action: Action): Promise<unknown> {
  switch (action.kind) {
    case 'deviceCommand':
      return thenMarkDevicesStale(client, () => sendDeviceCommand(client, action))
    case 'deviceCommands':
      return thenMarkDevicesStale(client, () => sendDeviceCommands(client, action.commands))
    case 'setHelper':
      return writeHelper(
        client,
        action.helperId,
        () => action.valueJson,
        () => apiClient.helpers.setValue(action.helperId, { valueJson: action.valueJson }),
      )
    case 'incrementHelper':
      return writeHelper(
        client,
        action.helperId,
        (valueJson) => String((Number(valueJson) || 0) + action.delta),
        () => apiClient.helpers.increment(action.helperId, { delta: action.delta }),
      )
    case 'activateScene':
      return thenMarkDevicesStale(client, () => apiClient.scenes.activate(action.sceneId))
  }
}

export function createAct(client: QueryClient): WidgetHost['act'] {
  return <A extends Action>(action: A) => perform(client, action) as Promise<ResultOf<A>>
}
