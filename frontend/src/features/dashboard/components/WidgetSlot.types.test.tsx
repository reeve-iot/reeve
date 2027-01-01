import { screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { render } from '../../../test/render'
import { buildUser } from '../../../test/fixtures'
import { useAuthStore } from '../../auth/authStore'
import type { Widget, WidgetType } from '../types'
import { WidgetSlot } from './WidgetSlot'

vi.mock('../widgets/DeviceWidget', () => ({ DeviceWidget: () => <div>body of device</div> }))
vi.mock('../widgets/TextWidget', () => ({ TextWidget: () => <div>body of text</div> }))
vi.mock('../widgets/ClockWidget', () => ({ ClockWidget: () => <div>body of clock</div> }))
vi.mock('../widgets/StatCardWidget', () => ({ StatCardWidget: () => <div>body of statCard</div> }))
vi.mock('../widgets/ImageWidget', () => ({ ImageWidget: () => <div>body of image</div> }))
vi.mock('../widgets/LinkWidget', () => ({ LinkWidget: () => <div>body of link</div> }))
vi.mock('../widgets/HistoricalChartWidget', () => ({ HistoricalChartWidget: () => <div>body of historicalChart</div> }))
vi.mock('../widgets/StatisticsTableWidget', () => ({ StatisticsTableWidget: () => <div>body of statisticsTable</div> }))
vi.mock('../widgets/MapWidget', () => ({ MapWidget: () => <div>body of map</div> }))
vi.mock('../widgets/CameraWidget', () => ({ CameraWidget: () => <div>body of camera</div> }))
vi.mock('../widgets/UtilityWidget', () => ({ UtilityWidget: () => <div>body of utility</div> }))
vi.mock('../widgets/SceneWidget', () => ({ SceneWidget: () => <div>body of scene</div> }))
vi.mock('../widgets/WeatherWidget', () => ({ WeatherWidget: () => <div>body of weather</div> }))
vi.mock('../widgets/RoomSummaryWidget', () => ({ RoomSummaryWidget: () => <div>body of room</div> }))
vi.mock('../widgets/HelperBooleanWidget', () => ({ HelperBooleanWidget: () => <div>body of helperBoolean</div> }))
vi.mock('../widgets/HelperNumberWidget', () => ({ HelperNumberWidget: () => <div>body of helperNumber</div> }))
vi.mock('../widgets/HelperCounterWidget', () => ({ HelperCounterWidget: () => <div>body of helperCounter</div> }))
vi.mock('../widgets/custom/CustomWidgetRunner', () => ({
  CustomWidgetRunner: ({ readOnly }: { readOnly?: boolean }) => <div>{`body of custom, read only ${String(readOnly)}`}</div>,
}))

const types: WidgetType[] = [
  'device', 'text', 'clock', 'statCard', 'image', 'link', 'historicalChart', 'statisticsTable', 'map', 'camera',
  'utility', 'scene', 'weather', 'room', 'helperBoolean', 'helperNumber', 'helperCounter', 'custom',
]

function renderSlot(type: WidgetType, options: { isEditMode?: boolean; readOnly?: boolean } = {}) {
  const widget = { id: `w-${type}`, type, label: null } as Widget
  return render(
    <WidgetSlot
      widget={widget}
      containerId="leaf"
      isEditMode={options.isEditMode ?? false}
      readOnly={options.readOnly}
      onConfigure={() => {}}
      onDelete={() => {}}
    />,
  )
}

function signInWith(permissions: string[]) {
  useAuthStore.setState({ user: buildUser(permissions), status: 'authenticated' })
}

afterEach(() => {
  useAuthStore.setState({ user: null, status: 'anonymous' })
})

describe('WidgetSlot — the body of each widget type', () => {
  it.each(types.filter((type) => type !== 'custom'))('draws the %s widget', (type) => {
    signInWith(['scenes.control'])

    renderSlot(type)

    expect(screen.getByText(`body of ${type}`)).toBeInTheDocument()
  })

  it.each([true, false])('draws a custom widget and tells it whether it is read only: %s', (readOnly) => {
    renderSlot('custom', { readOnly })

    expect(screen.getByText(`body of custom, read only ${String(readOnly)}`)).toBeInTheDocument()
  })
})

describe('WidgetSlot — who sees a scene widget', () => {
  it.each(['scenes.control', 'scenes.manage'])('shows it to a holder of %s', (permission) => {
    signInWith([permission])

    renderSlot('scene')

    expect(screen.getByText('body of scene')).toBeInTheDocument()
  })

  it('leaves no tile for a viewer without a scene permission', () => {
    signInWith([])

    renderSlot('scene')

    expect(screen.queryByTestId('dashboard-widget-scene')).not.toBeInTheDocument()
  })

  it('shows it to the person editing the dashboard even without a scene permission', () => {
    signInWith([])

    renderSlot('scene', { isEditMode: true })

    expect(screen.getByText('body of scene')).toBeInTheDocument()
  })
})
