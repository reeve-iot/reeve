import type { QueryClient } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'
import { pluralize } from '../../../lib/plural'
import { currentSessionGeneration, isSessionGenerationStale } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'
import { resolveDeviceCommandTarget } from '../../devices/commandTarget'
import {
  criticalItemsOfCommand,
  criticalItemsOfValues,
  type CriticalCommandItem,
  type CriticalScope,
} from '../../devices/critical/criticalCommand'
import { CriticalCommandDeclinedError } from '../../devices/critical/criticalCommandDeclined'
import { confirmCriticalCommand } from '../../devices/critical/criticalConfirmation'
import { typedDeviceQueryOptions } from '../../devices/joinedDeviceRead'
import { typedDevicesQueryOptions } from '../../devices/typedDevicesQuery'
import type { Action, DeviceCommandBatchItem, ResultOf } from '../contract/actions'
import type { WidgetHost } from '../contract/sdk'
import { writeHelper } from './helperWrites'

type DeviceCommandAction = Extract<Action, { kind: 'deviceCommand' }>

async function criticalScope(client: QueryClient, deviceId: string): Promise<CriticalScope> {
  const detail = typedDeviceQueryOptions(deviceId)
  try {
    const cached = [
      client.getQueryData(detail.queryKey),
      client.getQueryData(typedDevicesQueryOptions.queryKey)?.find((listed) => listed.id === deviceId),
    ]
    const device = cached.find((known) => known?.availabilityDescriptor) ?? (await client.query(detail))
    return { deviceName: device.friendlyName, capabilities: device.availabilityDescriptor?.capabilities ?? [] }
  } catch {
    return { deviceName: deviceId, capabilities: 'unknown' }
  }
}

function declineIfEnded(generation: number): void {
  if (isSessionGenerationStale(generation)) throw new CriticalCommandDeclinedError()
}

async function confirmInSession(generation: number, items: readonly CriticalCommandItem[]): Promise<void> {
  declineIfEnded(generation)
  await confirmCriticalCommand(items)
  declineIfEnded(generation)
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
  const target = resolveDeviceCommandTarget('logical', null)
  if (action.form === 'raw') return target.setRawProperties(deviceId, { properties: action.properties })
  const generation = currentSessionGeneration()
  const scope = await criticalScope(client, deviceId)
  await confirmInSession(
    generation,
    action.form === 'typed'
      ? criticalItemsOfCommand(deviceId, scope, action.values)
      : criticalItemsOfValues(deviceId, scope, action.values),
  )
  return action.form === 'typed'
    ? target.sendCanonicalCommand(deviceId, { deviceType: action.deviceType, values: action.values })
    : target.sendCanonicalCommandByValue(deviceId, { values: action.values })
}

async function sendDeviceCommands(client: QueryClient, commands: readonly DeviceCommandBatchItem[]): Promise<void> {
  const generation = currentSessionGeneration()
  const items = await Promise.all(
    commands.map(async (command) =>
      criticalItemsOfCommand(command.deviceId, await criticalScope(client, command.deviceId), command.values),
    ),
  )
  await confirmInSession(generation, items.flat())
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
