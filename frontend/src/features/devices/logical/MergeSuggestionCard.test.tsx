import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { DeviceSource, LogicalDevice, MergeSuggestion } from '../../../contracts/generated/devices'
import { render } from '../../../test/render'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'
import { MergeSuggestionCard, type MergeSideState } from './MergeSuggestionCard'

const LEFT_ID = '11111111-1111-4111-8111-111111111111'
const RIGHT_ID = '22222222-2222-4222-8222-222222222222'
const NOW = '2026-08-14T12:00:00Z'

const UNCLASSIFIED = 'Unknown'

function minutesAgo(minutes: number): string {
  return new Date(new Date(NOW).getTime() - minutes * 60_000).toISOString()
}

function buildSource(overrides: Partial<DeviceSource> = {}): DeviceSource {
  return {
    id: '00000000-0000-4000-8000-000000000001',
    pluginInstanceId: '00000000-0000-4000-8000-0000000000a1',
    pluginTypeId: 'zigbee2mqtt',
    pluginDisplayName: 'Zigbee2MQTT',
    externalId: '0x0017880104f21',
    displayName: '0x0017880104f21',
    deviceType: 'Switch',
    firmwareVersion: null,
    health: 'Online',
    lastSeenAtUtc: minutesAgo(600),
    lastHeardAtUtc: minutesAgo(1),
    priority: 0,
    capabilities: [],
    ...overrides,
  }
}

function buildDevice(
  id: string,
  sources: DeviceSource[],
  deviceType = 'Switch',
): LogicalDevice {
  return {
    id,
    deviceType,
    friendlyName: 'Przycisk Balkon',
    roomId: null,
    failoverPolicy: 'PreferPrimary',
    activeSourceId: sources[0]?.id ?? null,
    sources,
    updatedAtUtc: minutesAgo(1),
  }
}

function readySide(
  id: string,
  sources: DeviceSource[],
  roomName: string | null = null,
  deviceType = 'Switch',
): MergeSideState {
  return { status: 'ready', id, device: buildDevice(id, sources, deviceType), roomName }
}

const suggestion: MergeSuggestion = {
  id: '33333333-3333-4333-8333-333333333333',
  leftLogicalDeviceId: LEFT_ID,
  rightLogicalDeviceId: RIGHT_ID,
  matchKind: 'Name',
  matchValue: 'przyciskbalkon',
  dismissed: false,
}

function renderCard(overrides: Partial<Parameters<typeof MergeSuggestionCard>[0]> = {}) {
  return render(
    <MergeSuggestionCard
      suggestion={suggestion}
      left={readySide(LEFT_ID, [buildSource()])}
      right={readySide(RIGHT_ID, [buildSource()])}
      mergeErrorMessage={null}
      onMerge={vi.fn()}
      onDismiss={vi.fn()}
      {...overrides}
    />,
  )
}

beforeEach(() => {
  vi.useFakeTimers({ shouldAdvanceTime: true })
  vi.setSystemTime(new Date(NOW))
  useAuthStore.setState({ user: buildUser(['devices.manage']), status: 'authenticated' })
})
afterEach(() => vi.useRealTimers())

describe('MergeSuggestionCard', () => {
  it('offers no merge button to a user without devices.manage, while the suggestion stays readable', () => {
    useAuthStore.setState({ user: buildUser(['devices.view', 'devices.control']), status: 'authenticated' })

    renderCard({})

    expect(screen.getByTestId(`merge-panel-${suggestion.id}-${LEFT_ID}`)).toHaveTextContent('Przycisk Balkon')
    expect(screen.queryByRole('button', { name: /^Merge into/ })).not.toBeInTheDocument()
  })

  it('offers a merge button for each ready side to a user with devices.manage', () => {
    renderCard({})

    expect(screen.getAllByRole('button', { name: /^Merge into/ })).toHaveLength(2)
  })

  it('distinguishes two identically named devices by plugin, external id and short id', () => {
    renderCard({
      right: readySide(RIGHT_ID, [
        buildSource({ pluginDisplayName: 'Matter', pluginTypeId: 'matter', externalId: 'node-12' }),
      ]),
    })

    const leftPanel = screen.getByTestId(`merge-panel-${suggestion.id}-${LEFT_ID}`)
    const rightPanel = screen.getByTestId(`merge-panel-${suggestion.id}-${RIGHT_ID}`)

    expect(leftPanel).toHaveTextContent('Przycisk Balkon')
    expect(leftPanel).toHaveTextContent('Zigbee2MQTT')
    expect(leftPanel).toHaveTextContent('0x0017880104f21')
    expect(leftPanel).toHaveTextContent(LEFT_ID.slice(0, 8))
    expect(rightPanel).toHaveTextContent('Matter')
    expect(rightPanel).toHaveTextContent('node-12')
    expect(rightPanel).toHaveTextContent(RIGHT_ID.slice(0, 8))
  })

  it('shows liveness and last-heard from the heard-from column, not last-seen', () => {
    renderCard({
      left: readySide(LEFT_ID, [
        buildSource({ health: 'Online', lastSeenAtUtc: minutesAgo(30_000), lastHeardAtUtc: minutesAgo(1) }),
      ]),
    })

    const leftPanel = screen.getByTestId(`merge-panel-${suggestion.id}-${LEFT_ID}`)
    expect(leftPanel).toHaveTextContent('Online')
    expect(leftPanel).toHaveTextContent('1 min ago')
    expect(leftPanel).not.toHaveTextContent(/days ago/)
  })

  it('labels a decayed source as quiet rather than degraded', () => {
    renderCard({
      left: readySide(LEFT_ID, [buildSource({ health: 'Degraded', lastHeardAtUtc: minutesAgo(400) })]),
    })

    expect(screen.getByTestId(`merge-panel-${suggestion.id}-${LEFT_ID}`)).toHaveTextContent('Quiet')
  })

  it('marks the live side as the recommended target', () => {
    renderCard({
      left: readySide(LEFT_ID, [buildSource({ health: 'Offline' })]),
      right: readySide(RIGHT_ID, [buildSource({ health: 'Online' })]),
    })

    const badges = screen.getAllByText('Recommended target')
    expect(badges).toHaveLength(1)
    expect(screen.getByTestId(`merge-panel-${suggestion.id}-${RIGHT_ID}`)).toContainElement(badges[0])
  })

  it('recommends neither side when both are online and equally fresh', () => {
    renderCard()

    expect(screen.queryByText('Recommended target')).not.toBeInTheDocument()
  })

  it('keeps the merge button enabled on a dead side and states when it was last heard', () => {
    renderCard({
      right: readySide(RIGHT_ID, [
        buildSource({ health: 'Offline', lastHeardAtUtc: minutesAgo(4320) }),
      ]),
    })

    const deadPanel = screen.getByTestId(`merge-panel-${suggestion.id}-${RIGHT_ID}`)
    expect(deadPanel).toHaveTextContent('Offline')
    expect(deadPanel).toHaveTextContent(/last heard [A-Z][a-z]{2} \d{1,2}, \d{2}:\d{2}/)
    expect(screen.getByTestId(`merge-into-${suggestion.id}-${RIGHT_ID}`)).toBeEnabled()
  })

  it('names the device in each merge button, since the visible label is identical on both', () => {
    renderCard()

    expect(screen.getByTestId(`merge-into-${suggestion.id}-${LEFT_ID}`)).toHaveAccessibleName(
      /Merge into Przycisk Balkon/,
    )
    expect(screen.getByTestId(`merge-into-${suggestion.id}-${RIGHT_ID}`)).toHaveAccessibleName(
      new RegExp(RIGHT_ID.slice(0, 8)),
    )
  })

  it('reports room and source count, with and without a room', () => {
    renderCard({
      left: readySide(
        LEFT_ID,
        [buildSource(), buildSource({ id: '00000000-0000-4000-8000-000000000002', priority: 1 })],
        'Salon',
      ),
    })

    const leftPanel = screen.getByTestId(`merge-panel-${suggestion.id}-${LEFT_ID}`)
    expect(leftPanel).toHaveTextContent('2 sources')
    expect(leftPanel).toHaveTextContent('Salon')
    expect(leftPanel).toHaveTextContent('+1')
    expect(screen.getByTestId(`merge-panel-${suggestion.id}-${RIGHT_ID}`)).toHaveTextContent(/\b1 source\b/)
    expect(screen.getByTestId(`merge-panel-${suggestion.id}-${RIGHT_ID}`)).toHaveTextContent('no room')
  })

  it('describes a device that has no sources at all', () => {
    renderCard({ left: readySide(LEFT_ID, []) })

    const leftPanel = screen.getByTestId(`merge-panel-${suggestion.id}-${LEFT_ID}`)
    expect(leftPanel).toHaveTextContent('No sources attached')
    expect(leftPanel).toHaveTextContent('No sources · last heard never')
  })

  const WARNING = /this merge will be rejected/i
  const INFO = /leaves the result unclassified/i

  it('shows neither alert when the types match and neither is unclassified', () => {
    renderCard()

    expect(screen.queryByText(WARNING)).not.toBeInTheDocument()
    expect(screen.queryByText(INFO)).not.toBeInTheDocument()
  })

  it('warns when two concrete device types differ, because that merge is rejected outright', () => {
    renderCard({ right: readySide(RIGHT_ID, [buildSource()], null, 'Sensor') })

    expect(screen.getByText(WARNING)).toBeInTheDocument()
    expect(screen.queryByText(INFO)).not.toBeInTheDocument()
  })

  it('notes the cost when both sides are unclassified', () => {
    renderCard({
      left: readySide(LEFT_ID, [buildSource()], null, UNCLASSIFIED),
      right: readySide(RIGHT_ID, [buildSource()], null, UNCLASSIFIED),
    })

    expect(screen.getByText(INFO)).toBeInTheDocument()
    expect(screen.queryByText(WARNING)).not.toBeInTheDocument()
  })

  it('notes the cost, and does NOT warn, when an unclassified device meets a typed one', () => {
    renderCard({ left: readySide(LEFT_ID, [buildSource()], null, UNCLASSIFIED) })

    expect(screen.getByText(INFO)).toBeInTheDocument()
    expect(screen.queryByText(WARNING)).not.toBeInTheDocument()
  })

  it('treats device types case-insensitively, as the backend does', () => {
    renderCard({ right: readySide(RIGHT_ID, [buildSource()], null, 'switch') })

    expect(screen.queryByText(WARNING)).not.toBeInTheDocument()
    expect(screen.queryByText(INFO)).not.toBeInTheDocument()
  })

  it('recognises a lowercase unclassified type', () => {
    renderCard({ left: readySide(LEFT_ID, [buildSource()], null, 'unknown') })

    expect(screen.getByText(INFO)).toBeInTheDocument()
    expect(screen.queryByText(WARNING)).not.toBeInTheDocument()
  })

  it('recommends nothing when the merge is certain to be rejected', () => {
    renderCard({
      left: readySide(LEFT_ID, [buildSource({ health: 'Offline' })]),
      right: readySide(RIGHT_ID, [buildSource({ health: 'Online' })], null, 'Sensor'),
    })

    expect(screen.getByText(WARNING)).toBeInTheDocument()
    expect(screen.queryByText('Recommended target')).not.toBeInTheDocument()
    expect(screen.getByTestId(`merge-into-${suggestion.id}-${LEFT_ID}`)).toBeEnabled()
    expect(screen.getByTestId(`merge-into-${suggestion.id}-${RIGHT_ID}`)).toBeEnabled()
  })

  it('still recommends a target when an unclassified pairing will go through', () => {
    renderCard({
      left: readySide(LEFT_ID, [buildSource({ health: 'Offline' })], null, UNCLASSIFIED),
      right: readySide(RIGHT_ID, [buildSource({ health: 'Online' })]),
    })

    expect(screen.getByText(INFO)).toBeInTheDocument()
    expect(screen.getByText('Recommended target')).toBeInTheDocument()
  })

  it('makes no type claim while a side is still loading', () => {
    renderCard({
      left: { status: 'loading', id: LEFT_ID },
      right: readySide(RIGHT_ID, [buildSource()], null, UNCLASSIFIED),
    })

    expect(screen.queryByText(INFO)).not.toBeInTheDocument()
    expect(screen.queryByText(WARNING)).not.toBeInTheDocument()
  })

  it('calls onMerge with the panel as target and the other side as source', async () => {
    const onMerge = vi.fn()
    renderCard({ onMerge })

    const rightPanel = screen.getByTestId(`merge-panel-${suggestion.id}-${RIGHT_ID}`)
    await userEvent.click(within(rightPanel).getByRole('button', { name: /merge into/i }))

    expect(onMerge).toHaveBeenCalledWith({ targetId: RIGHT_ID, sourceId: LEFT_ID })
  })

  it('calls onMerge the other way round from the left panel', async () => {
    const onMerge = vi.fn()
    renderCard({ onMerge })

    const leftPanel = screen.getByTestId(`merge-panel-${suggestion.id}-${LEFT_ID}`)
    await userEvent.click(within(leftPanel).getByRole('button', { name: /merge into/i }))

    expect(onMerge).toHaveBeenCalledWith({ targetId: LEFT_ID, sourceId: RIGHT_ID })
  })

  it('hides both merge buttons and shows a skeleton while a side is still loading', () => {
    renderCard({ left: { status: 'loading', id: LEFT_ID } })

    expect(screen.queryByTestId(`merge-into-${suggestion.id}-${LEFT_ID}`)).not.toBeInTheDocument()
    expect(screen.queryByTestId(`merge-into-${suggestion.id}-${RIGHT_ID}`)).not.toBeInTheDocument()
    expect(
      screen.getByTestId(`merge-panel-${suggestion.id}-${LEFT_ID}`).querySelectorAll('.MuiSkeleton-root').length,
    ).toBeGreaterThan(0)
  })

  it('drops both merge buttons when one side no longer exists', () => {
    renderCard({ left: { status: 'missing', id: LEFT_ID } })

    expect(screen.getByText(/no longer exists/i)).toBeInTheDocument()
    expect(screen.queryByTestId(`merge-into-${suggestion.id}-${LEFT_ID}`)).not.toBeInTheDocument()
    expect(screen.queryByTestId(`merge-into-${suggestion.id}-${RIGHT_ID}`)).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Dismiss' })).toBeInTheDocument()
  })

  it('drops both merge buttons when the RIGHT side no longer exists', () => {
    renderCard({ right: { status: 'missing', id: RIGHT_ID } })

    expect(screen.queryByTestId(`merge-into-${suggestion.id}-${LEFT_ID}`)).not.toBeInTheDocument()
    expect(screen.queryByTestId(`merge-into-${suggestion.id}-${RIGHT_ID}`)).not.toBeInTheDocument()
  })

  it('does not claim a device is gone when the request merely failed', () => {
    renderCard({ left: { status: 'error', id: LEFT_ID, message: 'Service unavailable' } })

    expect(screen.queryByText(/no longer exists/i)).not.toBeInTheDocument()
    expect(screen.getByTestId(`merge-panel-${suggestion.id}-${LEFT_ID}`)).toHaveTextContent(
      'Could not load this device: Service unavailable',
    )
  })

  it('shows a merge failure inside the card', () => {
    renderCard({ mergeErrorMessage: 'Cannot merge sources of different device types.' })

    expect(screen.getByRole('alert')).toHaveTextContent(
      'Cannot merge sources of different device types.',
    )
  })

  it('spells out that the merge is irreversible and what it destroys', () => {
    renderCard()

    const footer = screen.getByTestId(`merge-card-${suggestion.id}`)
    expect(footer).toHaveTextContent(/not reversible/i)
    expect(footer).toHaveTextContent(/keeps its name/i)
    expect(footer).toHaveTextContent(/scenes, helpers and access grants/i)
    expect(footer).toHaveTextContent(/bottom of the priority order/i)
  })

  it('shows the match kind and value', () => {
    renderCard()

    expect(screen.getByText('Match: Friendly name')).toBeInTheDocument()
    expect(screen.getByText('przyciskbalkon')).toBeInTheDocument()
  })

  it('calls onDismiss', async () => {
    const onDismiss = vi.fn()
    renderCard({ onDismiss })

    await userEvent.click(screen.getByRole('button', { name: 'Dismiss' }))

    expect(onDismiss).toHaveBeenCalledOnce()
  })
})
