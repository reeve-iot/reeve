import { QueryObserver, replaceEqualDeep, type QueryClient } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { typedDeviceQueryOptions } from '../../devices/joinedDeviceRead'
import { helperQueryOptions, subscribe } from '../../helpers/helperRealtime'
import type { HelperRef, HelperView } from '../contract/refs'
import { canChangeHelper, deviceDecidingAccess, helperView, type HelperAccess } from './helperView'
import { mayAny, observe, type Reading } from './reading'

function currentAccess(): HelperAccess {
  return { managesHelpers: mayAny('helpers.manage'), controlsDevices: mayAny('devices.control') }
}

function observeDevice(client: QueryClient, id: string, changed: () => void) {
  return { id, ...observe(() => new QueryObserver(client, typedDeviceQueryOptions(id)), changed) }
}

export function openHelperReading(client: QueryClient, changed: () => void, { id }: HelperRef): Reading<HelperView> {
  let unsubscribeHub: (() => void) | null = null
  let device: ReturnType<typeof observeDevice> | null = null
  let value: HelperView | undefined

  const followHub = () => {
    const mayRead = mayAny('helpers.manage', 'dashboards.view')
    if (mayRead) unsubscribeHub ??= subscribe(client)
    else {
      unsubscribeHub?.()
      unsubscribeHub = null
    }
  }

  const entry = () => list.result().data?.find((helper) => helper.id === id)

  const followDevice = () => {
    if (!list.result().data) return
    const helper = entry()
    const needed = helper ? deviceDecidingAccess(helper, currentAccess()) : null
    if (device?.id === needed) return
    device?.close()
    device = needed === null ? null : observeDevice(client, needed, changed)
  }

  followHub()
  const list = observe(
    () =>
      new QueryObserver(client, {
        ...helperQueryOptions,
        queryKey: queryKeys.helpers(null),
        queryFn: ({ signal }) => apiClient.helpers.list(null, signal),
      }),
    () => {
      followDevice()
      changed()
    },
  )
  followDevice()

  let stopAwaitingRead: (() => void) | null = null
  const settleAbsence = () => {
    stopAwaitingRead?.()
    stopAwaitingRead = null
  }

  if (list.result().data && !entry()) {
    stopAwaitingRead = client.getQueryCache().subscribe((event) => {
      if (event.type !== 'updated' || event.action.type !== 'success' || event.action.manual) return
      if (!list.observes(event.query)) return
      settleAbsence()
      changed()
    })
    void client.refetchQueries({ queryKey: queryKeys.helpers(null), exact: true }, { cancelRefetch: false })
  }

  return {
    snapshot: (stale) => {
      const { data, error } = list.result()
      if (error) return { status: 'failed', message: error.message }
      if (!data) return { status: 'loading' }
      const helper = entry()
      if (!helper) return { status: stopAwaitingRead ? 'loading' : 'missing' }
      const mayControlDevice = device?.result().data?.effectiveAccess.canControl === true
      const next = helperView(helper, canChangeHelper(helper, currentAccess(), mayControlDevice))
      value = value ? replaceEqualDeep(value, next) : next
      return { status: 'ready', value, stale }
    },
    observes: (query) => list.observes(query) || (device?.observes(query) ?? false),
    reopen: (query) => {
      if (list.observes(query)) list.reopen()
      else device?.reopen()
    },
    permissionsChanged: () => {
      followHub()
      followDevice()
    },
    close: () => {
      settleAbsence()
      list.close()
      device?.close()
      unsubscribeHub?.()
      unsubscribeHub = null
    },
  }
}
