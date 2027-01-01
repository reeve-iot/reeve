import { describe, expect, it } from 'vitest'
import { definitionOf } from './widgetDefinitions'
import type { RemovedTarget } from '../removedTargets'
import type { Widget, WidgetType } from '../types'

const names = (widget: Widget, target: RemovedTarget) => definitionOf(widget).names(widget, target)
const describeRemoved = (widget: Widget, targets: readonly RemovedTarget[]) => definitionOf(widget).describeRemoved(widget, targets)

const GONE = 'gone'
const device: RemovedTarget = { kind: 'device', targetId: GONE }
const helper: RemovedTarget = { kind: 'helper', targetId: GONE }

function widgetOf(type: WidgetType, fields: object = {}): Widget {
  return { id: 'w', type, label: null, ...fields } as Widget
}

const entries = [{ id: 'one', deviceId: GONE }, { id: 'two', deviceId: 'kept' }]

describe('whether a widget still names a removed target', () => {
  it.each<[WidgetType, object]>([
    ['device', { deviceId: GONE }],
    ['helperBoolean', { helperId: GONE }],
    ['helperNumber', { helperId: GONE }],
    ['helperCounter', { helperId: GONE }],
    ['historicalChart', { series: entries }],
    ['statisticsTable', { series: entries }],
    ['camera', { cameras: entries }],
  ])('says a %s widget does while its settings point at it', (type, fields) => {
    expect(names(widgetOf(type, fields), device)).toBe(true)
    expect(names(widgetOf(type, fields), { ...device, targetId: 'other' })).toBe(false)
  })

  it.each<[WidgetType, object]>([
    ['historicalChart', { series: entries }],
    ['statisticsTable', { series: entries }],
    ['camera', { cameras: entries }],
  ])('looks only at the named part of a %s widget', (type, fields) => {
    expect(names(widgetOf(type, fields), { ...device, part: 'one' })).toBe(true)
    expect(names(widgetOf(type, fields), { ...device, part: 'two' })).toBe(false)
  })

  it('says a camera widget without cameras names nothing', () => {
    expect(names(widgetOf('camera'), device)).toBe(false)
  })

  it.each<WidgetType>(['text', 'clock', 'statCard', 'image', 'link', 'map', 'utility', 'scene', 'weather', 'room', 'custom'])(
    'never keeps a saved removal on a %s widget',
    (type) => {
      expect(names(widgetOf(type, { deviceId: GONE, helperId: GONE }), device)).toBe(false)
    },
  )
})

const partOne: RemovedTarget = { ...device, part: 'one' }
const partTwo: RemovedTarget = { ...device, part: 'two' }

describe('what a widget says it lost', () => {
  it.each<[WidgetType, object, RemovedTarget[], string]>([
    ['device', {}, [device], 'Device removed'],
    ['helperBoolean', {}, [helper], 'Helper removed'],
    ['helperNumber', {}, [helper], 'Helper removed'],
    ['helperCounter', {}, [helper], 'Helper removed'],
    ['historicalChart', {}, [partOne, partOne], '1 series on a removed device'],
    ['historicalChart', {}, [partOne, partTwo], '2 series on removed devices'],
    ['statisticsTable', {}, [partOne], '1 series on a removed device'],
    ['statisticsTable', {}, [partOne, partTwo], '2 series on removed devices'],
    ['camera', {}, [partOne], 'Camera device removed'],
    ['camera', { cameras: entries.slice(0, 1) }, [partOne], 'Camera device removed'],
    ['camera', { cameras: entries }, [partOne], '1 camera on a removed device'],
    ['camera', { cameras: entries }, [partOne, partTwo], '2 cameras on removed devices'],
    ['custom', {}, [device], 'Bound device removed'],
    ['custom', {}, [device, { ...device, targetId: 'also' }], '2 bound devices removed'],
    ['room', {}, [device], 'Refers to 1 removed device'],
    ['text', {}, [device], 'Refers to 1 removed device'],
    ['clock', {}, [device], 'Refers to 1 removed device'],
    ['statCard', {}, [device], 'Refers to 1 removed device'],
    ['image', {}, [device], 'Refers to 1 removed device'],
    ['link', {}, [device], 'Refers to 1 removed device'],
    ['map', {}, [device], 'Refers to 1 removed device'],
    ['utility', {}, [device], 'Refers to 1 removed device'],
    ['scene', {}, [device], 'Refers to 1 removed device'],
    ['weather', {}, [device], 'Refers to 1 removed device'],
  ])('for a %s widget %#', (type, fields, targets, sentence) => {
    expect(describeRemoved(widgetOf(type, fields), targets)).toBe(sentence)
  })
})
