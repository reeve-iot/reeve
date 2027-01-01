import { http, HttpResponse } from 'msw'
import { setupServer } from 'msw/node'
import {
  auditFixture,
  auditFacetsFixture,
  buildUser,
  deviceDetailsFixture,
  deviceHistoryFixture,
  devicesFixture,
  integrationsFixture,
  logicalDevicesFixture,
  mergeSuggestionsFixture,
  physicalDevicesFixture,
  physicalDeviceDetailsFixture,
  geofencesFixture,
  scenesFixture,
  oidcProvidersFixture,
  loginOptionsFixture,
  permissionCatalog,
  rolesFixture,
  roomsFixture,
  testIds,
  typedDeviceDetailsFixture,
  typedDevicesFixture,
  userDeviceAccessFixture,
  userSceneAccessFixture,
  usersFixture,
  blueprintRepositoriesFixture,
  blueprintsFixture,
} from './fixtures'
import type { CapabilityAvailabilityDescriptor } from '../contracts/generated/devices'
import type { TypedDeviceSummary } from '../contracts/typedDeviceContracts'
import { SERVED_PORT_TYPE_VOCABULARY } from './portTypeVocabulary'

function deepClone<T>(value: T): T {
  return structuredClone(value)
}

function resolvePhysicalDisplayName(source: {
  friendlyName?: string | null
  reportedName?: string | null
  externalId: string
}): string {
  return source.friendlyName ?? source.reportedName ?? source.externalId
}

function commandAccepted(deviceId: string, commandName: string) {
  return {
    commandLogId: crypto.randomUUID(),
    deviceId,
    commandName,
    status: 'Accepted',
    failureReason: null,
    createdAtUtc: '2026-03-31T18:20:00Z',
    completedAtUtc: null,
  }
}

function logicalIdOfSource(
  state: { physicalDevices: { deviceSourceId: string; logicalDeviceId: string }[] },
  sourceId: string,
): string {
  return (
    state.physicalDevices.find((item) => item.deviceSourceId === sourceId)?.logicalDeviceId
    ?? '00000000-0000-4000-8000-000000000000'
  )
}

function notFound(what: string) {
  return HttpResponse.json({ title: `${what} not found`, detail: `${what} not found`, status: 404 }, { status: 404 })
}

function createState() {
  return {
    rooms: deepClone(roomsFixture),
    devices: deepClone(devicesFixture),
    deviceDetails: deepClone(deviceDetailsFixture),
    typedDevices: deepClone(typedDevicesFixture),
    typedDeviceDetails: deepClone(typedDeviceDetailsFixture),
    deviceHistories: deepClone(deviceHistoryFixture),
    users: deepClone(usersFixture),
    roles: deepClone(rolesFixture),
    permissions: deepClone(permissionCatalog),
    userDeviceAccess: deepClone(userDeviceAccessFixture),
    userSceneAccess: deepClone(userSceneAccessFixture),
    audit: deepClone(auditFixture),
    integrations: deepClone(integrationsFixture),
    scenes: deepClone(scenesFixture),
    oidcProviders: deepClone(oidcProvidersFixture),
    loginOptions: deepClone(loginOptionsFixture),
    personalDashboards: [] as Record<string, unknown>[],
    sharedDashboards: [] as Record<string, unknown>[],
    tabs: [] as Record<string, unknown>[],
    logicalDevices: deepClone(logicalDevicesFixture),
    mergeSuggestions: deepClone(mergeSuggestionsFixture),
    physicalDevices: deepClone(physicalDevicesFixture),
    physicalDeviceDetails: deepClone(physicalDeviceDetailsFixture),
    deviceAreaLabels: {} as Record<string, Record<string, string>>,
    geofences: deepClone(geofencesFixture),
    userPreferences: {
      favoriteDeviceIds: [] as string[],
      customProperties: {} as Record<string, unknown>,
    },
    onboarding: {
      shouldShow: false,
      suggestedTimezone: 'Europe/Warsaw',
      suggestedLocale: 'en-US',
      suggestedCurrency: 'EUR',
      completed: true,
    },
    blueprintRepositories: deepClone(blueprintRepositoriesFixture),
    blueprints: deepClone(blueprintsFixture),
    egressAllowlist: [
      {
        id: '00000000-0000-0000-0000-000000000001',
        kind: 'Host',
        pattern: 'api.weather.example',
        enabled: true,
        note: null,
        source: 'config',
        createdByUserId: null,
        createdAtUtc: '2026-01-01T00:00:00.000Z',
      },
      {
        id: '00000000-0000-0000-0000-000000000002',
        kind: 'Host',
        pattern: 'hooks.example.com',
        enabled: true,
        note: 'webhook target',
        source: 'db',
        createdByUserId: testIds.adminUser,
        createdAtUtc: '2026-02-01T00:00:00.000Z',
      },
    ] as Record<string, unknown>[],
    blockedEgress: [
      {
        id: '00000000-0000-0000-0000-0000000000b1',
        host: 'evil.test',
        port: 443,
        scheme: 'https',
        resolvedIp: '203.0.113.9',
        reason: 'HostNotAllowlisted',
        subsystem: 'core:webhook',
        pluginTypeId: null,
        pluginInstanceId: null,
        workflowExecutionId: null,
        actorUserId: null,
        firstSeenUtc: '2026-07-01T00:00:00.000Z',
        lastSeenUtc: '2026-07-10T00:00:00.000Z',
        occurrenceCount: 4,
      },
      {
        id: '00000000-0000-0000-0000-0000000000b2',
        host: 'internal.local',
        port: 8080,
        scheme: 'http',
        resolvedIp: '10.0.0.5',
        reason: 'BlockedPrivateIp',
        subsystem: 'core:script',
        pluginTypeId: null,
        pluginInstanceId: null,
        workflowExecutionId: null,
        actorUserId: null,
        firstSeenUtc: '2026-07-02T00:00:00.000Z',
        lastSeenUtc: '2026-07-11T00:00:00.000Z',
        occurrenceCount: 2,
      },
    ] as Record<string, string | number | null>[],
  }
}

function toLeanDeviceListItem(item: TypedDeviceSummary): unknown {
  return withoutNullMembers({ ...item, capabilities: undefined, unmappedProperties: [] }, false)
}

function withoutNullMembers(value: unknown, keepNullEntries: boolean): unknown {
  if (Array.isArray(value)) return value.map((child) => withoutNullMembers(child, false))
  if (value === null || typeof value !== 'object') return value
  return Object.fromEntries(
    Object.entries(value)
      .filter(([, child]) => keepNullEntries || (child !== null && child !== undefined))
      .map(([key, child]) => [key, withoutNullMembers(child, key === 'canonicalState')]),
  )
}

const driverChannelLabels = new WeakMap<object, string>()

function renameChannel(channel: { label: string }, name: string | null) {
  if (!driverChannelLabels.has(channel)) driverChannelLabels.set(channel, channel.label)
  channel.label = name?.trim() || driverChannelLabels.get(channel)!
}

function renameChannelsIn(
  descriptors: (CapabilityAvailabilityDescriptor | null | undefined)[],
  match: RegExpExecArray,
  name: string | null,
) {
  for (const descriptor of descriptors) {
    const capability = descriptor?.capabilities.find((item) => item.key === match[1])
    if (capability?.kind !== 'Channel') continue
    const number = Number(match[2])
    for (const channel of capability.channels ?? []) if (channel.number === number) renameChannel(channel, name)
    for (const channel of capability.channelLabels ?? []) if (channel.index === number) renameChannel(channel, name)
  }
}

export function createDefaultHandlers() {
  const state = createState()

  return [
    http.get('/api/secrets/policy', () => HttpResponse.json({ requireReferences: false })),
    http.get('/api/secrets/providers', () => HttpResponse.json({ providers: [], requireReferences: false })),
    http.post('/api/auth/login', async ({ request }) => {
      const body = (await request.json()) as { userName: string; password: string }

      if (body.userName === 'admin') {
        return HttpResponse.json({
          requiresPasswordChange: true,
          user: null,
        })
      }

      return HttpResponse.json({
        requiresPasswordChange: false,
        user: buildUser(['rooms.view', 'devices.view', 'devices.control'], ['Household Member']),
      })
    }),

    http.post('/api/auth/change-bootstrap-password', () => HttpResponse.json(buildUser())),

    http.post('/api/auth/logout', () => new HttpResponse(null, { status: 204 })),

    http.get('/api/auth/me', () => HttpResponse.json(buildUser())),

    http.get('/api/notifications', () => HttpResponse.json({ items: [], latestId: 0 })),

    http.get('/api/users/me/preferences', () => HttpResponse.json(state.userPreferences)),
    http.put('/api/users/me/preferences', async ({ request }) => {
      const body = (await request.json()) as { favoriteDeviceIds?: string[]; customProperties?: Record<string, unknown> }
      if (body.favoriteDeviceIds != null) {
        state.userPreferences.favoriteDeviceIds = [...new Set(body.favoriteDeviceIds)]
      }
      state.userPreferences.customProperties = {
        ...state.userPreferences.customProperties,
        ...body.customProperties,
      }
      return HttpResponse.json(state.userPreferences)
    }),
    http.put('/api/users/me/preferences/favorites/:deviceId', ({ params }) => {
      state.userPreferences.favoriteDeviceIds = [
        ...new Set([...state.userPreferences.favoriteDeviceIds, String(params.deviceId)]),
      ]
      return HttpResponse.json(state.userPreferences)
    }),
    http.delete('/api/users/me/preferences/favorites/:deviceId', ({ params }) => {
      state.userPreferences.favoriteDeviceIds = state.userPreferences.favoriteDeviceIds.filter(
        (id) => id !== params.deviceId,
      )
      return HttpResponse.json(state.userPreferences)
    }),

    http.get('/api/users/me/onboarding', () =>
      HttpResponse.json({
        shouldShow: state.onboarding.shouldShow,
        suggestedTimezone: state.onboarding.suggestedTimezone,
        suggestedLocale: state.onboarding.suggestedLocale,
        suggestedCurrency: state.onboarding.suggestedCurrency,
      }),
    ),
    http.post('/api/users/me/onboarding/complete', () => {
      state.onboarding.completed = true
      state.onboarding.shouldShow = false
      return new HttpResponse(null, { status: 204 })
    }),
    http.post('/api/users/me/onboarding/skip', () => {
      state.onboarding.shouldShow = false
      return new HttpResponse(null, { status: 204 })
    }),
    http.get('/api/home/demo-content/latest', () =>
      HttpResponse.json({ runId: null, state: 'none', deviceCount: 0 }),
    ),
    http.get('/api/users/me/onboarding/demo-preflight', () => HttpResponse.json({ ready: true })),

    http.get('/api/helpers/reading-device/:deviceId', () => HttpResponse.json([])),
    http.get('/api/alerts', () => HttpResponse.json({ items: [], total: 0, attentionCount: 0, criticalCount: 0 })),
    http.get('/api/alerts/delivery', () => HttpResponse.json({ settings: { minSeverity: 'Error', sinkInstanceIds: [] }, availableSinks: [], lastFailureAtUtc: null })),
    http.get('/api/alerts/bubble', () => HttpResponse.json({ items: [], total: 0, attentionCount: 0, criticalCount: 0 })),
    http.get('/api/system/background-work', () => HttpResponse.json({ steps: [] })),
    http.get('/api/system/status', () => HttpResponse.json({ statusLine: 'All clear', version: '1.0.0', sdkVersion: '1.4.0', incomplete: [], boxes: [] })),

    http.get('/api/plugins/navigation', () => HttpResponse.json([])),

    http.get('/api/auth/oidc/providers', () => HttpResponse.json(state.oidcProviders)),
    http.get('/api/auth/login-options', () => HttpResponse.json(state.loginOptions)),

    http.post('/api/auth/oidc/challenge', async ({ request }) => {
      const body = (await request.json()) as { providerId: string }
      return HttpResponse.json({
        providerId: body.providerId,
        authorizationUrl: 'https://auth.local/application/o/authorize/?client_id=reeve-web',
      })
    }),

    http.get('/api/auth/oidc/callback', () =>
      HttpResponse.json({
        user: buildUser(),
        userLinked: true,
        userCreated: false,
      }),
    ),

    http.post('/api/auth/2fa/verify', () =>
      HttpResponse.json(
        { title: 'Unauthorized', detail: 'wrong_code', status: 401 },
        { status: 401 },
      ),
    ),

    http.get('/api/rooms', () => HttpResponse.json(state.rooms)),

    http.get('/api/utility/meters/main-devices', () => HttpResponse.json({ mains: [], draw: null, use: null })),

    http.post('/api/rooms', async ({ request }) => {
      const body = (await request.json()) as { name: string; sortOrder: number; icon?: string | null }
      const room = {
        id: crypto.randomUUID(),
        name: body.name,
        sortOrder: body.sortOrder,
        icon: body.icon ?? null,
        deviceCount: 0,
        utilityMeterCount: 0,
      }
      state.rooms.push(room)
      return HttpResponse.json(room)
    }),

    http.put('/api/rooms/:id', async ({ params, request }) => {
      const body = (await request.json()) as { name: string; sortOrder: number; icon?: string | null }
      const room = state.rooms.find((item) => item.id === params.id)
      if (!room) {
        return HttpResponse.json({ title: 'Room not found', detail: 'Room not found', status: 404 }, { status: 404 })
      }
      room.name = body.name
      room.sortOrder = body.sortOrder
      room.icon = body.icon ?? null
      return HttpResponse.json(room)
    }),

    http.delete('/api/rooms/:id', ({ params }) => {
      const index = state.rooms.findIndex((item) => item.id === params.id)
      if (index < 0) {
        return HttpResponse.json({ title: 'Room not found', detail: 'Room not found', status: 404 }, { status: 404 })
      }
      state.rooms.splice(index, 1)
      return new HttpResponse(null, { status: 204 })
    }),

    http.get('/api/devices', ({ request }) =>
      HttpResponse.json(new URL(request.url).searchParams.get('view') === 'lean'
        ? state.typedDevices.map(toLeanDeviceListItem)
        : state.typedDevices)),

    http.get('/api/devices/sources', () => HttpResponse.json(state.physicalDevices)),

    http.get('/api/devices/sources/:sourceId/removal-notices', () => HttpResponse.json([])),
    http.get('/api/devices/sources/:sourceId', ({ params }) => {
      const detail = state.physicalDeviceDetails[String(params.sourceId)]
      if (!detail) {
        return notFound('Physical device')
      }
      return HttpResponse.json(detail)
    }),

    http.put('/api/devices/sources/:sourceId/name', async ({ params, request }) => {
      const sourceId = String(params.sourceId)
      const body = (await request.json()) as { friendlyName?: string | null }
      const detail = state.physicalDeviceDetails[sourceId]
      if (!detail) {
        return notFound('Physical device')
      }

      const trimmed = body.friendlyName?.trim()
      const friendlyName = trimmed || null

      detail.friendlyName = friendlyName
      detail.displayName = resolvePhysicalDisplayName(detail)

      const summary = state.physicalDevices.find((item) => item.deviceSourceId === sourceId)
      if (summary) {
        summary.friendlyName = friendlyName
        summary.displayName = detail.displayName
      }

      for (const logical of state.logicalDevices) {
        const row = logical.sources.find((item) => item.id === sourceId)
        if (row) {
          row.friendlyName = friendlyName
          row.displayName = detail.displayName
        }
      }

      return HttpResponse.json(detail)
    }),

    http.put('/api/devices/sources/:sourceId/channel-names', async ({ params, request }) => {
      const sourceId = String(params.sourceId)
      const body = (await request.json()) as { channelFriendlyNames: Record<string, string | null> }
      const detail = state.physicalDeviceDetails[sourceId]
      if (!detail) {
        return notFound('Physical device')
      }

      const summary = state.physicalDevices.find((item) => item.deviceSourceId === sourceId)
      for (const [key, name] of Object.entries(body.channelFriendlyNames)) {
        const match = /^(.+\.channels)\[(\d+)\]\.isOn$/.exec(key)
        if (!match) continue
        renameChannelsIn([detail.availabilityDescriptor, summary?.availabilityDescriptor], match, name)
      }

      return HttpResponse.json(detail)
    }),

    http.delete('/api/devices/sources/:sourceId', ({ params }) => {
      const sourceId = String(params.sourceId)
      const index = state.physicalDevices.findIndex((item) => item.deviceSourceId === sourceId)
      const removed = index >= 0 ? state.physicalDevices[index] : state.physicalDeviceDetails[sourceId]
      if (!removed) {
        return notFound('Physical device')
      }

      const { logicalDeviceId } = removed
      if (index >= 0) {
        state.physicalDevices.splice(index, 1)
      }
      delete state.physicalDeviceDetails[sourceId]

      const siblingSurvives = state.physicalDevices.some((item) => item.logicalDeviceId === logicalDeviceId)
      const removedLogicalDeviceId = siblingSurvives ? null : logicalDeviceId

      const logicalDevice = state.logicalDevices.find((item) => item.id === logicalDeviceId)
      if (logicalDevice) {
        logicalDevice.sources = logicalDevice.sources.filter((source) => source.id !== sourceId)
      }
      if (removedLogicalDeviceId) {
        state.logicalDevices = state.logicalDevices.filter((item) => item.id !== removedLogicalDeviceId)
      }

      return HttpResponse.json({ removedSourceId: sourceId, removedLogicalDeviceId })
    }),

    http.post('/api/devices/sources/:sourceId/canonical-commands/by-value', ({ params }) =>
      HttpResponse.json(commandAccepted(logicalIdOfSource(state, String(params.sourceId)), 'canonical.byValue'))),

    http.post('/api/devices/sources/:sourceId/canonical-commands', ({ params }) =>
      HttpResponse.json(commandAccepted(logicalIdOfSource(state, String(params.sourceId)), 'canonical.command'))),

    http.post('/api/devices/sources/:sourceId/raw-properties', ({ params }) =>
      HttpResponse.json(commandAccepted(logicalIdOfSource(state, String(params.sourceId)), 'raw.write'))),

    http.get('/api/devices/:deviceId/camera/stream-info', ({ params }) =>
      HttpResponse.json({
        snapshot: `/api/devices/${String(params.deviceId)}/camera/snapshot`,
        mse: `/api/devices/${String(params.deviceId)}/camera/mse`,
        socket: `/api/devices/${String(params.deviceId)}/camera/stream.ws`,
        maxViewers: 3,
      })),

    http.get('/api/devices/bulk', ({ request }) =>
      HttpResponse.json(new URL(request.url).searchParams.getAll('ids').flatMap((id) => state.typedDeviceDetails[id] ?? []))),

    http.get('/api/devices/:id', ({ params }) => {
      const device = state.typedDeviceDetails[String(params.id)]
      if (!device) {
        return HttpResponse.json({ title: 'Device not found', detail: 'Device not found', status: 404, errorCode: 'device.not-found' }, { status: 404 })
      }
      return HttpResponse.json(device)
    }),

    http.get('/api/devices/:id/history', ({ params, request }) => {
      const deviceHistory = state.deviceHistories[String(params.id)]
      if (!deviceHistory) {
        return HttpResponse.json({ title: 'Device not found', detail: 'Device not found', status: 404 }, { status: 404 })
      }

      const metricName = new URL(request.url).searchParams.get('metricName')
      if (!metricName) {
        return HttpResponse.json(deviceHistory)
      }

      return HttpResponse.json({
        ...deviceHistory,
        telemetry: deviceHistory.telemetry.filter((sample) => sample.metricName === metricName),
      })
    }),

    http.put('/api/devices/:id/assignment', async ({ params, request }) => {
      const body = (await request.json()) as { roomId: string | null; categoryId: string | null }
      const device = state.typedDevices.find((item) => item.id === params.id)
      const detail = state.typedDeviceDetails[String(params.id)]
      const room = state.rooms.find((item) => item.id === body.roomId)
      if (device) {
        device.roomId = body.roomId
        device.roomName = room?.name ?? null
      }
      if (detail) {
        detail.roomId = body.roomId
        detail.roomName = room?.name ?? null
      }
      return HttpResponse.json({
        deviceId: String(params.id),
        roomId: body.roomId,
        categoryId: null,
        updatedAtUtc: '2026-03-31T18:15:00Z',
      })
    }),

    http.put('/api/devices/:id/metadata', async ({ params, request }) => {
      const body = (await request.json()) as { friendlyName: string }
      const device = state.typedDevices.find((item) => item.id === params.id)
      const detail = state.typedDeviceDetails[String(params.id)]
      if (device) {
        device.friendlyName = body.friendlyName
      }
      if (detail) {
        detail.friendlyName = body.friendlyName
      }
      return HttpResponse.json({
        deviceId: String(params.id),
        friendlyName: body.friendlyName,
        updatedAtUtc: '2026-03-31T18:12:00Z',
      })
    }),

    http.get('/api/devices/:id/area-labels', ({ params }) =>
      HttpResponse.json({ labels: state.deviceAreaLabels[String(params.id)] ?? {} }),
    ),

    http.put('/api/devices/:id/area-labels', async ({ params, request }) => {
      const body = (await request.json()) as { areaId: string; label: string | null }
      const labels = (state.deviceAreaLabels[String(params.id)] ??= {})
      if (body.label && body.label.trim() !== '') labels[body.areaId] = body.label.trim()
      else delete labels[body.areaId]
      return HttpResponse.json({ labels })
    }),

    http.get('/api/admin/users', () => HttpResponse.json(state.users)),

    http.post('/api/admin/users', async ({ request }) => {
      const body = (await request.json()) as {
        userName: string
        displayName: string
        email?: string | null
        status: string
        password?: string | null
        roleIds?: string[]
      }
      const roleNames = (body.roleIds ?? [])
        .map((roleId) => state.roles.find((role) => role.id === roleId)?.name)
        .filter(Boolean) as string[]
      const user = {
        id: crypto.randomUUID(),
        userName: body.userName,
        displayName: body.displayName,
        email: body.email ?? null,
        status: body.status,
        isBuiltInAdministrator: false,
        hasLocalCredential: Boolean(body.password),
        roleIds: body.roleIds ?? [],
        roleNames,
        externalIdentityLinks: [],
      }
      state.users.unshift(user)
      state.userDeviceAccess[user.id] = []
      state.userSceneAccess[user.id] = []
      return HttpResponse.json(user)
    }),

    http.put('/api/admin/users/:id', async ({ params, request }) => {
      const body = (await request.json()) as { displayName: string; email?: string | null; status: string; password?: string | null }
      const user = state.users.find((item) => item.id === params.id)
      if (!user) {
        return HttpResponse.json({ title: 'User not found', detail: 'User not found', status: 404 }, { status: 404 })
      }
      user.displayName = body.displayName
      user.email = body.email ?? null
      user.status = body.status
      user.hasLocalCredential = user.hasLocalCredential || Boolean(body.password)
      return HttpResponse.json(user)
    }),

    http.delete('/api/admin/users/:id', ({ params }) => {
      const user = state.users.find((u) => u.id === params.id)
      if (!user) {
        return HttpResponse.json({ title: 'User not found', detail: 'User not found', status: 404 }, { status: 404 })
      }

      const adminUsersCount = state.users.filter((u) => u.roleIds.includes(testIds.adminRole)).length
      if (user.roleIds.includes(testIds.adminRole) && adminUsersCount <= 1) {
        return HttpResponse.json(
          { title: 'Action blocked', detail: 'Cannot delete the last administrator user', status: 400 },
          { status: 400 },
        )
      }

      state.users = state.users.filter((u) => u.id !== params.id)
      return new HttpResponse(null, { status: 204 })
    }),

    http.get('/api/admin/users/:id/sign-in-methods', ({ params }) => {
      const user = state.users.find((item) => item.id === params.id)
      if (!user) {
        return HttpResponse.json({ title: 'User not found', detail: 'User not found', status: 404 }, { status: 404 })
      }

      const liveIssuers = state.integrations.oidc.enabled
        ? new Set(state.integrations.oidc.providers.map((provider) => provider.issuer))
        : new Set<string>()

      return HttpResponse.json({
        hasPassword: user.hasLocalCredential,
        usableLinks: user.externalIdentityLinks
          .filter((link) => liveIssuers.has(link.issuer))
          .map((link) => ({
            linkId: link.id,
            providerName:
              link.providerName ??
              state.integrations.oidc.providers.find((provider) => provider.issuer === link.issuer)?.name ??
              'Identity provider',
          })),
      })
    }),

    http.post('/api/admin/users/:id/external-identities', async ({ params, request }) => {
      const body = (await request.json()) as { providerId: string; subject: string }
      const user = state.users.find((item) => item.id === params.id)
      if (!user) {
        return HttpResponse.json({ title: 'User not found', detail: 'User not found', status: 404 }, { status: 404 })
      }

      const provider = state.integrations.oidc.providers.find((item) => item.id === body.providerId)
      if (!provider) {
        return HttpResponse.json(
          { title: 'Not Found', detail: 'Identity provider not found', status: 404 },
          { status: 404 },
        )
      }

      const owner = state.users.find((item) =>
        item.externalIdentityLinks.some((link) => link.issuer === provider.issuer && link.subject === body.subject),
      )
      if (owner) {
        return HttpResponse.json(
          { title: 'Conflict', detail: `This ${provider.name} identity is already linked to '${owner.userName}'.`, status: 409 },
          { status: 409 },
        )
      }

      user.externalIdentityLinks = [
        ...user.externalIdentityLinks,
        {
          id: crypto.randomUUID(),
          issuer: provider.issuer,
          subject: body.subject,
          providerName: provider.name,
          linkedAtUtc: new Date().toISOString(),
        },
      ]
      return HttpResponse.json(user)
    }),

    http.delete('/api/admin/users/:id/external-identities/:linkId', ({ params }) => {
      const user = state.users.find((item) => item.id === params.id)
      if (!user) {
        return HttpResponse.json({ title: 'User not found', detail: 'User not found', status: 404 }, { status: 404 })
      }
      if (!user.externalIdentityLinks.some((link) => link.id === params.linkId)) {
        return HttpResponse.json(
          { title: 'Not Found', detail: 'External identity link not found', status: 404 },
          { status: 404 },
        )
      }
      user.externalIdentityLinks = user.externalIdentityLinks.filter((link) => link.id !== params.linkId)
      return HttpResponse.json(user)
    }),

    http.get('/api/admin/roles', () => HttpResponse.json(state.roles)),

    http.post('/api/admin/roles', async ({ request }) => {
      const body = (await request.json()) as { name: string; description: string; permissionCodes: string[] }
      const role = {
        id: crypto.randomUUID(),
        name: body.name,
        description: body.description,
        isSystem: false,
        permissionCodes: body.permissionCodes,
      }
      state.roles.push(role)
      return HttpResponse.json(role)
    }),

    http.put('/api/admin/roles/:id', async ({ params, request }) => {
      const body = (await request.json()) as { name: string; description: string; permissionCodes: string[] }
      const role = state.roles.find((item) => item.id === params.id)
      if (!role) {
        return HttpResponse.json({ title: 'Role not found', detail: 'Role not found', status: 404 }, { status: 404 })
      }
      role.name = body.name
      role.description = body.description
      role.permissionCodes = body.permissionCodes
      return HttpResponse.json(role)
    }),

    http.delete('/api/admin/roles/:id', ({ params }) => {
      const role = state.roles.find((r) => r.id === params.id)
      if (!role) {
        return HttpResponse.json({ title: 'Role not found', detail: 'Role not found', status: 404 }, { status: 404 })
      }

      if (role.isSystem) {
        return HttpResponse.json(
          { title: 'Action blocked', detail: 'System roles cannot be deleted', status: 400 },
          { status: 400 },
        )
      }

      state.roles = state.roles.filter((r) => r.id !== params.id)
      return new HttpResponse(null, { status: 204 })
    }),

    http.get('/api/admin/permissions', () => HttpResponse.json(state.permissions)),

    http.put('/api/admin/users/:id/roles', async ({ params, request }) => {
      const body = (await request.json()) as { roleIds: string[] }
      const user = state.users.find((item) => item.id === params.id)
      if (!user) {
        return HttpResponse.json({ title: 'User not found', detail: 'User not found', status: 404 }, { status: 404 })
      }
      user.roleIds = body.roleIds
      user.roleNames = body.roleIds
        .map((roleId) => state.roles.find((role) => role.id === roleId)?.name)
        .filter(Boolean) as string[]
      return HttpResponse.json(user)
    }),

    http.get('/api/admin/users/:id/device-access', ({ params }) => {
      return HttpResponse.json(state.userDeviceAccess[String(params.id)] ?? [])
    }),

    http.put('/api/admin/users/:id/device-access/:deviceId', async ({ params, request }) => {
      const body = (await request.json()) as { mode: string | null }
      const rows = state.userDeviceAccess[String(params.id)] ?? []
      const row = rows.find((item) => item.deviceId === params.deviceId)
      if (!row) {
        return HttpResponse.json({ title: 'Device not found', detail: 'Device not found', status: 404 }, { status: 404 })
      }
      row.overrideMode = body.mode
      row.canView = body.mode !== 'Hidden'
      row.canControl = body.mode === null
      row.resolutionSource = body.mode === null ? 'RolePermissions' : `${body.mode}Override`
      return HttpResponse.json(row)
    }),

    http.get('/api/admin/users/:id/scene-access', ({ params }) => {
      return HttpResponse.json(state.userSceneAccess[String(params.id)] ?? [])
    }),

    http.put('/api/admin/users/:id/scene-access/:sceneId', async ({ params, request }) => {
      const body = (await request.json()) as { mode: string | null }
      const rows = state.userSceneAccess[String(params.id)] ?? []
      const row = rows.find((item) => item.sceneId === params.sceneId)
      if (!row) {
        return HttpResponse.json({ title: 'Scene not found', detail: 'Scene not found', status: 404 }, { status: 404 })
      }
      row.overrideMode = body.mode
      row.canAccess = body.mode === null
      row.resolutionSource = body.mode === null ? 'RolePermissions' : 'HiddenOverride'
      return HttpResponse.json(row)
    }),

    http.get('/api/admin/users/:id/scene-access/:sceneId/time-windows', () => HttpResponse.json([])),

    http.put('/api/admin/users/:id/scene-access/:sceneId/time-windows', async ({ request }) => {
      const body = (await request.json()) as { timeWindows: { dayOfWeek: string; startTime: string; endTime: string }[] }
      return HttpResponse.json(
        body.timeWindows.map((w) => ({ id: crypto.randomUUID(), ...w })),
      )
    }),

    http.get('/api/admin/audit', () =>
      HttpResponse.json({ entries: state.audit, page: 1, pageSize: 50, totalCount: state.audit.length }),
    ),

    http.get('/api/admin/audit/facets', () => HttpResponse.json(auditFacetsFixture)),

    http.get('/api/admin/egress/allowlist', () => HttpResponse.json(state.egressAllowlist)),

    http.post('/api/admin/egress/allowlist', async ({ request }) => {
      const body = (await request.json()) as {
        entries: { kind: string; pattern: string; note?: string | null }[]
      }
      const created = body.entries.map((entry) => ({
        id: crypto.randomUUID(),
        kind: entry.kind,
        pattern: entry.pattern,
        enabled: true,
        note: entry.note ?? null,
        source: 'db',
        createdByUserId: testIds.adminUser,
        createdAtUtc: new Date().toISOString(),
      }))
      state.egressAllowlist.push(...created)
      return HttpResponse.json(created, { status: 201 })
    }),

    http.patch('/api/admin/egress/allowlist/:id', async ({ params, request }) => {
      const body = (await request.json()) as { enabled?: boolean | null; note?: string | null }
      const entry = state.egressAllowlist.find((item) => item.id === params.id)
      if (!entry) {
        return HttpResponse.json({ title: 'Entry not found', status: 404 }, { status: 404 })
      }
      if (body.enabled !== undefined && body.enabled !== null) entry.enabled = body.enabled
      if (body.note !== undefined) entry.note = body.note
      return HttpResponse.json(entry)
    }),

    http.delete('/api/admin/egress/allowlist/:id', ({ params }) => {
      const index = state.egressAllowlist.findIndex((item) => item.id === params.id)
      if (index === -1) {
        return HttpResponse.json({ title: 'Entry not found', status: 404 }, { status: 404 })
      }
      state.egressAllowlist.splice(index, 1)
      return new HttpResponse(null, { status: 204 })
    }),

    http.post('/api/admin/egress/allowlist/unblock', async ({ request }) => {
      const body = (await request.json()) as { blockedEgressEventId: string }
      const index = state.blockedEgress.findIndex((item) => item.id === body.blockedEgressEventId)
      const blocked = index >= 0 ? state.blockedEgress[index] : null
      if (index >= 0) state.blockedEgress.splice(index, 1)
      const entry = {
        id: crypto.randomUUID(),
        kind: blocked?.reason === 'BlockedPrivateIp' ? 'IpAddress' : 'Host',
        pattern: (blocked?.host as string) ?? 'unknown',
        enabled: true,
        note: 'Unblocked',
        source: 'db',
        createdByUserId: testIds.adminUser,
        createdAtUtc: new Date().toISOString(),
      }
      state.egressAllowlist.push(entry)
      return HttpResponse.json(entry, { status: 201 })
    }),

    http.get('/api/admin/egress/blocked', ({ request }) => {
      const url = new URL(request.url)
      const host = url.searchParams.get('host')
      const reason = url.searchParams.get('reason')
      const subsystem = url.searchParams.get('subsystem')
      const page = Number(url.searchParams.get('page') ?? '1')
      const pageSize = Number(url.searchParams.get('pageSize') ?? '25')
      let rows = state.blockedEgress
      if (host) rows = rows.filter((row) => String(row.host).includes(host))
      if (reason) rows = rows.filter((row) => row.reason === reason)
      if (subsystem) rows = rows.filter((row) => row.subsystem === subsystem)
      const totalCount = rows.length
      const start = (page - 1) * pageSize
      const entries = rows.slice(start, start + pageSize)
      return HttpResponse.json({ entries, page, pageSize, totalCount })
    }),

    http.get('/api/admin/egress/blocked/export.csv', () =>
      new HttpResponse('host,reason\nevil.test,HostNotAllowlisted\n', {
        status: 200,
        headers: { 'Content-Type': 'text/csv' },
      }),
    ),

    http.get('/api/integrations', () => HttpResponse.json(state.integrations)),

    http.put('/api/integrations/oidc', async ({ request }) => {
      const body = (await request.json()) as {
        enabled: boolean
        disableLocalLogin: boolean
        providers: Array<{
          id?: string | null
          name: string
          issuer: string
          metadataAddress?: string | null
          authorizationEndpoint: string
          tokenEndpoint: string
          clientId: string
          scope: string
          callbackPath?: string | null
          autoProvisionUsers: boolean
          useIdpRoles: boolean
          rolesClaimName: string | null
          trustEmailForLinking?: boolean
          skipTwoFactor?: boolean
        }>
      }
      state.integrations.oidc = {
        enabled: body.enabled,
        disableLocalLogin: body.disableLocalLogin,
        administratorHasLinkedIdentity: state.integrations.oidc.administratorHasLinkedIdentity,
        providers: body.providers.map((provider) => ({
          id: provider.id ?? crypto.randomUUID(),
          name: provider.name,
          issuer: provider.issuer,
          metadataAddress: provider.metadataAddress ?? '',
          authorizationEndpoint: provider.authorizationEndpoint,
          tokenEndpoint: provider.tokenEndpoint,
          clientId: provider.clientId,
          scope: provider.scope,
          callbackPath: provider.callbackPath ?? '/oidc/callback',
          autoProvisionUsers: provider.autoProvisionUsers,
          hasClientSecret: true,
          clientSecretManagedByDeployment: false,
          useIdpRoles: provider.useIdpRoles,
          rolesClaimName: provider.rolesClaimName,
          trustEmailForLinking: provider.trustEmailForLinking ?? false,
          skipTwoFactor: provider.skipTwoFactor ?? false,
        })),
      }
      state.oidcProviders = state.integrations.oidc.providers.map((provider) => ({
        id: provider.id,
        name: provider.name,
        issuer: provider.issuer,
        authorizationEndpoint: provider.authorizationEndpoint,
        scope: provider.scope,
      }))
      return HttpResponse.json(state.integrations.oidc)
    }),

    http.get('/api/integrations/health', () => HttpResponse.json({ statuses: state.integrations.statuses })),

    http.get('/api/geofences', () => HttpResponse.json(state.geofences)),

    http.get('/api/geofences/:id/dependents', () => HttpResponse.json([])),
    http.get('/api/scenes/:id/dependents', () => HttpResponse.json([])),
    http.get('/api/workflows/:id/dependents', () => HttpResponse.json([])),

    http.get('/api/geofences/:id', ({ params }) => {
      const geofence = state.geofences.find((item) => item.id === params.id)
      if (!geofence) {
        return HttpResponse.json({ title: 'Geofence not found', detail: 'Geofence not found', status: 404 }, { status: 404 })
      }
      return HttpResponse.json(geofence)
    }),

    http.post('/api/geofences', async ({ request }) => {
      const body = (await request.json()) as { name: string; latitude: number; longitude: number; radiusMeters: number }
      const geofence = {
        id: crypto.randomUUID(),
        userId: testIds.adminUser,
        ...body,
      }
      state.geofences.unshift(geofence)
      return HttpResponse.json(geofence, { status: 201 })
    }),

    http.put('/api/geofences/:id', async ({ params, request }) => {
      const body = (await request.json()) as { name: string; latitude: number; longitude: number; radiusMeters: number }
      const geofence = state.geofences.find((item) => item.id === params.id)
      if (!geofence) {
        return HttpResponse.json({ title: 'Geofence not found', detail: 'Geofence not found', status: 404 }, { status: 404 })
      }
      geofence.name = body.name
      geofence.latitude = body.latitude
      geofence.longitude = body.longitude
      geofence.radiusMeters = body.radiusMeters
      return new HttpResponse(null, { status: 204 })
    }),

    http.delete('/api/geofences/:id', ({ params }) => {
      const index = state.geofences.findIndex((item) => item.id === params.id)
      if (index === -1) {
        return HttpResponse.json({ title: 'Geofence not found', detail: 'Geofence not found', status: 404 }, { status: 404 })
      }
      state.geofences.splice(index, 1)
      return new HttpResponse(null, { status: 204 })
    }),

    http.get('/api/scenes', () => HttpResponse.json(state.scenes)),

    http.get('/api/scenes/:id', ({ params }) => {
      const scene = state.scenes.find((item) => item.id === params.id)
      if (!scene) {
        return HttpResponse.json({ title: 'Scene not found', detail: 'Scene not found', status: 404 }, { status: 404 })
      }
      return HttpResponse.json({ ...scene, actions: [] })
    }),

    http.post('/api/scenes/:id/activate', ({ params }) => {
      const scene = state.scenes.find((item) => item.id === params.id)
      if (!scene) {
        return HttpResponse.json({ title: 'Scene not found', detail: 'Scene not found', status: 404 }, { status: 404 })
      }
      scene.lastActivatedAtUtc = new Date().toISOString()
      return HttpResponse.json({ dispatchedActionCount: scene.actionCount, skippedActions: [] })
    }),

    http.get('/api/plugins/instances', () => HttpResponse.json([])),
    http.get('/api/plugins/types', () => HttpResponse.json([])),
    http.get('/api/plugins/pools/unplaced', () => HttpResponse.json([])),
    http.get('/api/plugins/pools', () =>
      HttpResponse.json([
        {
          id: 'default',
          name: 'Default pool',
          connected: true,
          since: '2026-05-20T10:00:00Z',
          build: '1.0.0',
          types: [],
          requiredProcesses: 1,
          isDefault: true,
        },
      ]),
    ),
    http.get('/api/plugins/operations', () => HttpResponse.json([])),

    http.get('/api/plugins/instances/:instanceId/removal-notice', () =>
      HttpResponse.json({ notice: null, pluginNotRunning: false }),
    ),
    http.get('/api/plugins/instances/:instanceId', ({ params }) =>
      HttpResponse.json({
        id: String(params.instanceId),
        pluginTypeId: 'example-plugin',
        pluginDisplayName: 'Example Plugin',
        displayName: 'Example Plugin',
        isEnabled: true,
        healthStatus: 'Healthy',
        lastSuccessfulCheckAtUtc: null,
        healthMessage: null,
        createdAtUtc: '2026-01-01T00:00:00.000Z',
        config: {},
        signatureStatus: 0,
        instanceActions: [],
      })),

    http.get('/api/dashboards/personal', () => HttpResponse.json(state.personalDashboards)),
    http.post('/api/dashboards/personal', async ({ request }) => {
      const body = (await request.json()) as Record<string, unknown>
      const dashboard = { id: crypto.randomUUID(), ...body, sortOrder: state.personalDashboards.length, createdAtUtc: new Date().toISOString() }
      state.personalDashboards.push(dashboard)
      state.tabs.push({ dashboardId: dashboard.id, dashboardType: 'personal', sortOrder: dashboard.sortOrder })
      return HttpResponse.json(dashboard)
    }),
    http.get('/api/dashboards/personal/:id', ({ params }) => {
      const d = state.personalDashboards.find(x => x.id === params.id)
      return d ? HttpResponse.json(d) : new HttpResponse(null, { status: 404 })
    }),
    http.put('/api/dashboards/personal/:id', async ({ params, request }) => {
      const body = (await request.json()) as Record<string, unknown>
      const idx = state.personalDashboards.findIndex(x => x.id === params.id)
      if (idx === -1) return new HttpResponse(null, { status: 404 })
      state.personalDashboards[idx] = { ...state.personalDashboards[idx], ...body }
      return HttpResponse.json(state.personalDashboards[idx])
    }),
    http.delete('/api/dashboards/personal/:id', ({ params }) => {
      state.personalDashboards = state.personalDashboards.filter(x => x.id !== params.id)
      state.tabs = state.tabs.filter((x) => x.dashboardId !== params.id)
      return new HttpResponse(null, { status: 204 })
    }),

    http.get('/api/dashboards/shared', () => HttpResponse.json(state.sharedDashboards)),
    http.post('/api/dashboards/shared', async ({ request }) => {
      const body = (await request.json()) as Record<string, unknown>
      const dashboard = { id: crypto.randomUUID(), ...body, createdAtUtc: new Date().toISOString(), isDefault: false }
      state.sharedDashboards.push(dashboard)
      return HttpResponse.json(dashboard)
    }),
    http.get('/api/dashboards/shared/:id', ({ params }) => {
      const d = state.sharedDashboards.find(x => x.id === params.id)
      return d ? HttpResponse.json(d) : new HttpResponse(null, { status: 404 })
    }),

    http.get('/api/dashboards/tabs', () => HttpResponse.json(state.tabs)),
    http.put('/api/dashboards/tabs', async ({ request }) => {
      const body = (await request.json()) as { tabs: Record<string, unknown>[] }
      state.tabs = body.tabs
      return new HttpResponse(null, { status: 204 })
    }),
    http.post('/api/dashboards/tabs/pin', async ({ request }) => {
      const body = (await request.json()) as { sharedDashboardId: string }
      if (!state.sharedDashboards.some(x => x.id === body.sharedDashboardId)) return new HttpResponse(null, { status: 404 })
      if (!state.tabs.some((x) => x.dashboardId === body.sharedDashboardId)) {
        state.tabs.push({ dashboardId: body.sharedDashboardId, dashboardType: 'shared', sortOrder: state.tabs.length })
      }
      return new HttpResponse(null, { status: 200 })
    }),
    http.delete('/api/dashboards/tabs/pin/:id', ({ params }) => {
      state.tabs = state.tabs.filter((x) => x.dashboardId !== params.id)
      return new HttpResponse(null, { status: 204 })
    }),

    http.get('/api/model-findings', () => HttpResponse.json([])),
    http.get('/api/devices/:id/model-findings', () => HttpResponse.json([])),

    http.get('/api/logical-devices', ({ request }) => {
      const url = new URL(request.url)
      const roomId = url.searchParams.get('roomId')
      const deviceType = url.searchParams.get('deviceType')
      const searchTerm = url.searchParams.get('searchTerm')
      const pageIndex = Number(url.searchParams.get('pageIndex') ?? '0')
      const pageSize = Number(url.searchParams.get('pageSize') ?? '20')

      let filtered = [...state.logicalDevices]
      if (roomId) filtered = filtered.filter((d) => d.roomId === roomId)
      if (deviceType) filtered = filtered.filter((d) => d.deviceType === deviceType)
      if (searchTerm) filtered = filtered.filter((d) => d.friendlyName.toLowerCase().includes(searchTerm.toLowerCase()))

      const totalCount = filtered.length
      const totalPages = Math.ceil(totalCount / pageSize)
      const items = filtered.slice(pageIndex * pageSize, (pageIndex + 1) * pageSize)

      return HttpResponse.json({ items, totalCount, pageIndex, pageSize, totalPages })
    }),

    http.get('/api/logical-devices/:id', ({ params }) => {
      const device = state.logicalDevices.find((d) => d.id === params.id)
      if (!device) {
        return HttpResponse.json({ title: 'Not found', detail: 'Logical device not found', status: 404 }, { status: 404 })
      }
      return HttpResponse.json(device)
    }),

    http.post('/api/logical-devices/:targetId/merge/:sourceId', ({ params }) => {
      const target = state.logicalDevices.find((d) => d.id === params.targetId)
      const source = state.logicalDevices.find((d) => d.id === params.sourceId)
      if (!target || !source) {
        return HttpResponse.json({ title: 'Not found', detail: 'Logical device not found', status: 404 }, { status: 404 })
      }
      target.sources.push(...source.sources)
      state.logicalDevices = state.logicalDevices.filter((d) => d.id !== params.sourceId)
      return HttpResponse.json(target.id)
    }),

    http.post('/api/logical-devices/:id/sources/:sourceId/detach', ({ params }) => {
      const device = state.logicalDevices.find((d) => d.id === params.id)
      if (!device) {
        return HttpResponse.json({ title: 'Not found', detail: 'Logical device not found', status: 404 }, { status: 404 })
      }
      const source = device.sources.find((s) => s.id === params.sourceId)
      if (!source) {
        return HttpResponse.json({ title: 'Not found', detail: 'Source not found', status: 404 }, { status: 404 })
      }
      device.sources = device.sources.filter((s) => s.id !== params.sourceId)
      const newLogicalDeviceId = crypto.randomUUID()
      state.logicalDevices.push({
        id: newLogicalDeviceId,
        deviceType: source.deviceType,
        friendlyName: source.externalId,
        roomId: null,
        failoverPolicy: 'PreferPrimary',
        activeSourceId: source.id,
        sources: [source],
        updatedAtUtc: new Date().toISOString(),
      })
      return HttpResponse.json({ newLogicalDeviceId, originalLogicalDeviceId: String(params.id) })
    }),

    http.post('/api/logical-devices/:id/sources/:sourceId/promote', ({ params }) => {
      const device = state.logicalDevices.find((d) => d.id === params.id)
      if (!device) {
        return HttpResponse.json({ title: 'Not found', detail: 'Logical device not found', status: 404 }, { status: 404 })
      }
      device.activeSourceId = String(params.sourceId)
      return new HttpResponse(null, { status: 204 })
    }),

    http.put('/api/logical-devices/:id/failover-policy', async ({ params, request }) => {
      const body = (await request.json()) as { policy: string }
      const device = state.logicalDevices.find((d) => d.id === params.id)
      if (!device) {
        return HttpResponse.json({ title: 'Not found', detail: 'Logical device not found', status: 404 }, { status: 404 })
      }
      device.failoverPolicy = body.policy as 'PreferPrimary' | 'Sticky'
      return new HttpResponse(null, { status: 204 })
    }),

    http.put('/api/logical-devices/:id/source-priorities', async ({ params, request }) => {
      const body = (await request.json()) as { orderedSourceIds: string[] }
      const device = state.logicalDevices.find((d) => d.id === params.id)
      if (!device) {
        return HttpResponse.json({ title: 'Not found', detail: 'Logical device not found', status: 404 }, { status: 404 })
      }
      body.orderedSourceIds.forEach((sourceId, index) => {
        const source = device.sources.find((s) => s.id === sourceId)
        if (source) source.priority = index
      })
      return new HttpResponse(null, { status: 204 })
    }),

    http.put('/api/logical-devices/:id/name', async ({ params, request }) => {
      const body = (await request.json()) as { friendlyName: string }
      const device = state.logicalDevices.find((d) => d.id === params.id)
      if (!device) {
        return HttpResponse.json({ title: 'Not found', detail: 'Logical device not found', status: 404 }, { status: 404 })
      }
      device.friendlyName = body.friendlyName
      return new HttpResponse(null, { status: 204 })
    }),

    http.put('/api/logical-devices/:id/room', async ({ params, request }) => {
      const body = (await request.json()) as { roomId: string | null }
      const device = state.logicalDevices.find((d) => d.id === params.id)
      if (!device) {
        return HttpResponse.json({ title: 'Not found', detail: 'Logical device not found', status: 404 }, { status: 404 })
      }
      device.roomId = body.roomId
      return new HttpResponse(null, { status: 204 })
    }),

    http.get('/api/logical-devices/:id/removal-notices', () => HttpResponse.json([])),
    http.get('/api/logical-devices/:id/active-source', ({ params }) => {
      const device = state.logicalDevices.find((d) => d.id === params.id)
      if (!device) {
        return HttpResponse.json({ title: 'Not found', detail: 'Logical device not found', status: 404 }, { status: 404 })
      }
      return HttpResponse.json(device.activeSourceId)
    }),

    http.get('/api/merge-suggestions', () => HttpResponse.json(state.mergeSuggestions)),

    http.delete('/api/merge-suggestions/:id', ({ params }) => {
      const suggestion = state.mergeSuggestions.find((s) => s.id === params.id)
      if (!suggestion) {
        return HttpResponse.json({ title: 'Not found', detail: 'Merge suggestion not found', status: 404 }, { status: 404 })
      }
      suggestion.dismissed = true
      return new HttpResponse(null, { status: 204 })
    }),

    http.get('/api/blueprints/repositories', () => HttpResponse.json(state.blueprintRepositories)),

    http.post('/api/blueprints/repositories', async ({ request }) => {
      const body = (await request.json()) as {
        name: string
        url: string
        branch: string
        trustLevel: string
        rawUrlTemplate?: string
      }
      const repo = {
        id: crypto.randomUUID(),
        name: body.name,
        url: body.url,
        branch: body.branch,
        path: '',
        rawUrlTemplate: body.rawUrlTemplate ?? null,
        lastFetchedUtc: null,
        lastCommitSha: null,
        lastSyncError: null,
        credentialId: null,
        ownerIndexId: null,
        lastSyncStatus: 'Success' as const,
        enabled: true,
        trustLevel: body.trustLevel as 'Verified' | 'Community' | 'Local',
        createdByUserId: testIds.adminUser,
        createdUtc: new Date().toISOString(),
      }
      state.blueprintRepositories.push(repo)
      return HttpResponse.json(repo)
    }),

    http.delete('/api/blueprints/repositories/:id', ({ params }) => {
      const idx = state.blueprintRepositories.findIndex((r) => r.id === params.id)
      if (idx === -1) {
        return HttpResponse.json({ title: 'Not found', status: 404 }, { status: 404 })
      }
      state.blueprintRepositories.splice(idx, 1)
      return new HttpResponse(null, { status: 204 })
    }),

    http.patch('/api/blueprints/repositories/:id', async ({ params, request }) => {
      const body = (await request.json()) as Record<string, unknown>
      const repo = state.blueprintRepositories.find((r) => r.id === params.id)
      if (!repo) {
        return HttpResponse.json({ title: 'Not found', status: 404 }, { status: 404 })
      }
      Object.assign(repo, body)
      return HttpResponse.json(repo)
    }),

    http.post('/api/blueprints/repositories/:id/sync', ({ params }) => {
      const repo = state.blueprintRepositories.find((r) => r.id === params.id)
      if (!repo) {
        return HttpResponse.json({ title: 'Not found', status: 404 }, { status: 404 })
      }
      repo.lastSyncStatus = 'Success'
      repo.lastFetchedUtc = new Date().toISOString()
      return new HttpResponse(null, { status: 204 })
    }),

    http.get('/api/blueprints', ({ request }) => {
      const url = new URL(request.url)
      const search = url.searchParams.get('search')?.toLowerCase()
      const repoId = url.searchParams.get('repoId')
      const trust = url.searchParams.get('trust')
      let result = state.blueprints
      if (search) result = result.filter((b) => b.name.toLowerCase().includes(search))
      if (repoId) result = result.filter((b) => b.repositoryId === repoId)
      if (trust) result = result.filter((b) => b.trustLevel === trust)
      return HttpResponse.json(result)
    }),

    http.get('/api/blueprints/updates', () => HttpResponse.json([])),

    http.get('/api/workloads/updates', ({ request }) => {
      const pluginInstanceId = new URL(request.url).searchParams.get('pluginInstanceId') ?? ''
      return HttpResponse.json({ pluginInstanceId, activeIntentId: null, intents: [] })
    }),

    http.get('/api/workloads', () => HttpResponse.json({ instances: [], pluginHealth: [] })),

    http.get('/api/workloads/orphans', () => HttpResponse.json([])),

    http.get('/api/blueprints/:repoId/:blueprintId', ({ params }) => {
      const bp = state.blueprints.find(
        (b) => b.repositoryId === params.repoId && b.blueprintId === params.blueprintId,
      )
      if (!bp) {
        return HttpResponse.json({ title: 'Not found', status: 404 }, { status: 404 })
      }
      return HttpResponse.json({
        ...bp,
        minPlatformVersion: null,
        contentJson: null,
        hasCSharpScriptNodes: false,
        scriptNodeIds: [],
        inputsSchemaJson: null,
      })
    }),

    http.post('/api/blueprints/:repoId/:blueprintId/install-with-inputs', async ({ params, request }) => {
      const body = (await request.json()) as { newName?: string }
      const bp = state.blueprints.find(
        (b) => b.repositoryId === params.repoId && b.blueprintId === params.blueprintId,
      )
      return HttpResponse.json({
        workflowId: crypto.randomUUID(),
        workflowName: body.newName ?? bp?.name ?? 'Installed Workflow',
        requiresScriptApproval: false,
        scriptNodeIds: [],
      })
    }),

    http.get('/api/admin/users/:userId/tokens', () => HttpResponse.json([])),
    http.delete('/api/admin/users/:userId/tokens/:tokenId', () => new HttpResponse(null, { status: 204 })),
    http.delete('/api/admin/users/:userId/tokens', () => new HttpResponse(null, { status: 204 })),

    http.get('/api/users/me/tokens', () => HttpResponse.json([])),
    http.post('/api/users/me/tokens', async ({ request }) => {
      const body = (await request.json()) as { name: string; expiresAtUtc?: string | null }
      return HttpResponse.json(
        {
          id: crypto.randomUUID(),
          name: body.name,
          prefix: 'pat_TEST',
          createdAtUtc: new Date().toISOString(),
          expiresAtUtc: body.expiresAtUtc ?? null,
          token: `pat_${'A'.repeat(43)}`,
        },
        { status: 201 },
      )
    }),
    http.delete('/api/users/me/tokens/:tokenId', () => new HttpResponse(null, { status: 204 })),
    http.get('/api/users/me/tokens/permissions', () =>
      HttpResponse.json([
        'dashboards.view',
        'devices.control',
        'devices.view',
        'geofences.manage',
        'geofences.view',
        'notifications.send',
        'rooms.view',
        'utility.view',
      ]),
    ),

    http.get('/api/discovery/candidates', () => HttpResponse.json([])),
    http.post('/api/discovery/scan', () =>
      HttpResponse.json({ completedAtUtc: '2026-06-26T00:00:00Z', candidatesSeen: 0 })),
    http.get('/api/discovery/status', () => HttpResponse.json({ isScanning: false, lastScanAt: null })),

    http.get('/api/workflows/port-types', () => HttpResponse.json(SERVED_PORT_TYPE_VOCABULARY)),
    http.get('/api/workflows/script-holders', () => HttpResponse.json({ publishedHolderIds: [], draftHolderIds: [] })),
    http.get('/api/workflows/:id/active-runs', () => HttpResponse.json({ runs: [], moreRunning: false })),
    http.post('/api/workflows/analysis', async ({ request }) => {
      const { revision } = (await request.json()) as { revision: number }
      return HttpResponse.json({ revision, registryGeneration: 1, diagnostics: [], nodes: [] })
    }),

    http.get('/api/workflow-scripting-metadata', () =>
      HttpResponse.json({ globals: [], imports: [], referencedAssemblies: [], hostMembers: [] }),
    ),
  ]
}

export const server = setupServer(...createDefaultHandlers())

export function resetDefaultHandlers() {
  server.resetHandlers(...createDefaultHandlers())
}

export { testIds }
