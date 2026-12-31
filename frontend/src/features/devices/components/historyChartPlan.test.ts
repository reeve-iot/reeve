import { afterEach, describe, expect, it, vi } from 'vitest'

import type { NumericDevicePropertyResponse } from '../../../contracts/generated/dashboards'
import {
  formatAxisValue,
  formatChartValue,
  hasPlottableData,
  isSingleReading,
  niceAxis,
  planUnitCharts,
  plotSeriesFromChart,
  seriesLine,
  seriesDrawn,
  seriesLabel,
  timeAxisTicks,
  buildTimeAxis,
  timeWindow,
  unitAxisBounds,
  type PlotSeries,
} from './historyChartPlan'
import { formatNumberValue, unitFractionDigits } from '../../../lib/formatNumber'
import { chartsControls, isTechnicalSeries, readableSeriesName, selectResidentSeries } from './residentHistorySeries'
import { metricImportance } from '../controls/sensorCapabilityTreatments'

const at = (hour: number) => `2026-10-27T${String(hour).padStart(2, '0')}:00:00Z`

function series(key: string, unit: string | null, values: number[]): PlotSeries {
  return { key, name: key, unit, points: values.map((value, i) => ({ bucket: at(i), value })) }
}

describe('planUnitCharts', () => {
  it('never puts two units in one chart', () => {
    const charts = planUnitCharts([
      series('lux', 'lux', [9800, 9000, 9500]),
      series('temp', 'celsius', [21, 22, 21.5]),
      series('hum', 'percent', [45, 47, 46]),
    ])

    expect(charts).toHaveLength(3)
    for (const chart of charts) expect(chart.series).toHaveLength(1)
  })

  it('keeps comparable readings of one unit together', () => {
    const charts = planUnitCharts([
      series('current', 'celsius', [21, 22, 21.5]),
      series('target', 'celsius', [21, 21, 21]),
    ])

    expect(charts).toHaveLength(1)
    expect(charts[0].series.map((s) => s.key)).toEqual(['current', 'target'])
  })

  it('separates same-unit series when one would flatten the other', () => {
    const charts = planUnitCharts([
      series('voc', 'microgram_per_cubic_meter', [78, 222, 140]),
      series('pm25', 'microgram_per_cubic_meter', [4.4, 11.6, 7.4]),
    ])

    expect(charts.map((c) => c.series.map((s) => s.key))).toEqual([['voc'], ['pm25']])
  })

  it('draws an energy counter as the use the server states per bucket, not as a running total', () => {
    const energy = { ...series('energy', 'watt_hour', [1000, 1100, 1250, 1300]), use: series('use', 'watt_hour', [100, 150, 50]).points }
    const charts = planUnitCharts([energy])

    expect(charts[0].kind).toBe('consumption')
    expect(charts[0].series[0].points.map((p) => p.value)).toEqual([100, 150, 50])
  })

  it('draws no bar where the server states no use, and does not invent one from the readings', () => {
    const energy = { ...series('energy', 'watt_hour', [1000, 1100]), use: [] }

    const [chart] = planUnitCharts([energy])

    expect(chart.kind).toBe('consumption')
    expect(chart.series[0].points).toEqual([])
  })

  it('shows a large energy counter in kWh, values and symbol together', () => {
    const energy = { ...series('energy', 'watt_hour', [1_380_000, 1_383_500]), use: series('use', 'watt_hour', [1500, 2000]).points }
    const [chart] = planUnitCharts([energy])

    expect(chart.unit).toBe('kilowatt_hour')
    expect(chart.unitSymbol).toBe('kWh')
    expect(chart.series[0].points.map((p) => p.value)).toEqual([1.5, 2])
  })

  it('draws counters stored in different unit spellings on one chart, since the server states their use in watt-hours', () => {
    const wh = { ...series('a', 'watt_hour', [1, 2]), use: series('use', 'watt_hour', [100, 150]).points }
    const kwh = { ...series('b', 'kWh', [1, 2]), use: series('use', 'kWh', [90, 140]).points }

    const charts = planUnitCharts([wh, kwh])

    expect(charts).toHaveLength(1)
    expect(charts[0].unit).toBe('watt_hour')
  })

  it('reads the use a chart response carries and leaves a measured series without it', () => {
    const point = { bucket: at(1), value: 50 }
    const counter = plotSeriesFromChart(
      { points: [{ bucket: at(0), value: 900 }, point], use: [{ bucket: at(1), value: 22 }] },
      { key: 'e', name: 'e', unit: 'watt_hour' },
    )
    const measured = plotSeriesFromChart({ points: [point] }, { key: 't', name: 't', unit: 'celsius' })

    expect(counter.use).toEqual([{ bucket: at(1), value: 22 }])
    expect(measured.use).toBeUndefined()
  })
})

describe('planUnitCharts ordering and grouping options', () => {
  it('runs the charts most important first, whatever order the series came in', () => {
    const ranked = (key: string, unit: string, rank: number) => ({ ...series(key, unit, [1, 2, 3]), rank })

    const charts = planUnitCharts([
      ranked('current', 'ampere', 170),
      ranked('energy', 'watt_hour', 160),
      ranked('power', 'watt', 150),
    ])

    expect(charts.map((c) => c.series[0].key)).toEqual(['power', 'energy', 'current'])
  })

  it('keeps the given order for series of equal rank', () => {
    const charts = planUnitCharts([series('b', 'watt', [1, 2]), series('a', 'celsius', [1, 2])])

    expect(charts.map((c) => c.series[0].key)).toEqual(['b', 'a'])
  })

  it('leaves series of one unit together when the caller asks for no split', () => {
    const input = [
      series('voc', 'microgram_per_cubic_meter', [78, 222, 140]),
      series('pm25', 'microgram_per_cubic_meter', [4.4, 11.6, 7.4]),
    ]

    expect(planUnitCharts(input, { splitFlattened: false })).toHaveLength(1)
    expect(planUnitCharts(input)).toHaveLength(2)
  })

  it('orders tile metrics as the tiles do: environment, then air quality, then power, battery last', () => {
    const order = ['sensor.batteryLevel', 'outlet.power.power', 'sensor.co2', 'sensor.temperature'].sort(
      (a, b) => metricImportance(a) - metricImportance(b),
    )

    expect(order).toEqual(['sensor.temperature', 'sensor.co2', 'outlet.power.power', 'sensor.batteryLevel'])
  })

  it('ranks an outlet power reading ahead of its energy, current and voltage', () => {
    const power = ['outlet.power.voltage', 'outlet.power.current', 'outlet.power.energy', 'outlet.power.power']

    expect(power.sort((a, b) => metricImportance(a) - metricImportance(b))[0]).toBe('outlet.power.power')
  })
})

describe('isSingleReading', () => {
  const none = new Set<string>()

  it('is true when every showing series has one reading', () => {
    const [chart] = planUnitCharts([series('a', 'celsius', [21]), series('b', 'celsius', [20])])

    expect(isSingleReading(chart, none)).toBe(true)
  })

  it('is false once any showing series has a line to draw', () => {
    const [chart] = planUnitCharts([series('a', 'celsius', [21]), series('b', 'celsius', [20, 21])])

    expect(isSingleReading(chart, none)).toBe(false)
  })

  it('looks only at what is showing', () => {
    const [chart] = planUnitCharts([series('a', 'celsius', [21]), series('b', 'celsius', [20, 21])])

    expect(isSingleReading(chart, new Set(['b']))).toBe(true)
  })

  it('is false for a chart with nothing in it', () => {
    const [chart] = planUnitCharts([series('a', 'celsius', [])])

    expect(isSingleReading(chart, none)).toBe(false)
  })
})

describe('niceAxis', () => {
  const cases: [string, number, number][] = [
    ['CO2 range', 404, 836],
    ['power curve', 28, 1372],
    ['mains voltage', 219.8, 243],
    ['thermostat', 21.2, 22.1],
    ['current', 4.37, 6.37],
    ['humidity', 41.3, 58.9],
    ['pressure', 1008.4, 1019.7],
    ['tiny use', 0.012, 0.047],
    ['negative', -7.5, 3.2],
  ]

  it.each(cases)('puts %s on evenly spaced round ticks that cover the data', (_name, min, max) => {
    const { domain, ticks } = niceAxis(min, max)

    expect(domain).toEqual([ticks[0], ticks[ticks.length - 1]])
    expect(domain[0]).toBeLessThanOrEqual(min)
    expect(domain[1]).toBeGreaterThanOrEqual(max)
    expect(ticks.length).toBeGreaterThanOrEqual(3)
    expect(ticks.length).toBeLessThanOrEqual(5)
    const step = ticks[1] - ticks[0]
    ticks.forEach((tick, i) => {
      if (i > 0) expect(tick - ticks[i - 1]).toBeCloseTo(step, 9)
      expect(Math.abs(tick / step - Math.round(tick / step))).toBeLessThan(1e-9)
    })
    const mantissa = step / 10 ** Math.floor(Math.log10(step))
    expect([1, 2, 2.5, 5].some((m) => Math.abs(m - mantissa) < 1e-9)).toBe(true)
  })

  it('does not run below zero for a reading that never goes there', () => {
    expect(niceAxis(0, 1400).domain[0]).toBe(0)
    expect(niceAxis(2, 100).domain[0]).toBe(0)
  })

  it('does not run above zero for a reading that never goes there', () => {
    expect(niceAxis(-90, -3).domain[1]).toBe(0)
  })

  it('still gives a flat series a band around its value', () => {
    const { domain } = niceAxis(781, 781)

    expect(domain[0]).toBeLessThan(781)
    expect(domain[1]).toBeGreaterThan(781)
  })

  it('has a usable axis for a flat zero', () => {
    const { domain, ticks } = niceAxis(0, 0)

    expect(domain[0]).toBe(0)
    expect(domain[1]).toBeGreaterThan(0)
    expect(ticks.length).toBeGreaterThanOrEqual(2)
  })

  it('falls back to a unit axis for no data', () => {
    expect(niceAxis(Infinity, -Infinity).domain).toEqual([0, 1])
  })

  describe('bounds', () => {
    const percent = unitAxisBounds('percent')
    const covers = (domain: number[], min: number, max: number) => {
      expect(domain[0]).toBeLessThanOrEqual(min)
      expect(domain[1]).toBeGreaterThanOrEqual(max)
    }

    it.each([
      ['brightness near the top', 90, 100],
      ['brightness a 0-254 scale maps just past 100', 90, 100.4],
      ['a battery that is full', 95, 100],
      ['a flat full battery', 100, 100],
      ['a battery that never left 97', 97, 100],
    ])('does not pad past 100 percent for %s, and still holds the data', (_name, min, max) => {
      const { domain, ticks } = niceAxis(min, max, 0, percent)

      expect(Math.max(...ticks)).toBe(100)
      covers(domain, min, max)
    })

    it('does not pad below 0 percent for data at zero', () => {
      const { domain, ticks } = niceAxis(0, 3, 0, percent)

      expect(Math.min(...ticks)).toBe(0)
      covers(domain, 0, 3)
    })

    it.each([
      ['an overload', 50, 112],
      ['a series entirely above the unit range', 130, 140],
      ['a signed change', -20, 30],
    ])('holds every reading of %s, whatever the unit usually spans', (_name, min, max) => {
      const { domain } = niceAxis(min, max, 0, percent)

      covers(domain, min, max)
    })

    it('stops padding on a bound that is not a multiple of the step', () => {
      const { domain, ticks } = niceAxis(200, 254, 0, { min: 0, max: 254 })

      expect(domain[1]).toBe(254)
      expect(ticks.filter((tick) => tick > 254)).toEqual([])
      expect(new Set(ticks).size).toBe(ticks.length)
    })

    it('rounds up past the data where the bounds allow it', () => {
      const { domain } = niceAxis(41, 58, 0, percent)

      expect(domain[1]).toBeGreaterThan(58)
      expect(domain[1]).toBeLessThanOrEqual(100)
    })

    it('leaves a unit without a range unbounded', () => {
      expect(unitAxisBounds('celsius')).toBeUndefined()
      covers(niceAxis(21.2, 105).domain, 21.2, 105)
    })
  })

  describe('labels', () => {
    const labels = (unit: string, min: number, max: number) => {
      const decimals = unitFractionDigits(unit, Math.max(Math.abs(min), Math.abs(max)))
      return niceAxis(min, max, decimals).ticks.map((tick) => formatNumberValue(tick, unit))
    }
    const flatOrNarrow: [string, string, number, number][] = [
      ['a flat percent series', 'percent', 13, 13],
      ['a narrow percent series', 'percent', 12.4, 13.1],
      ['a flat temperature series', 'celsius', 21.5, 21.5],
      ['a narrow temperature series', 'celsius', 21.2, 21.4],
      ['a flat power series', 'watt', 118, 118],
    ]

    it.each(flatOrNarrow)('are all different on %s', (_name, unit, min, max) => {
      const shown = labels(unit, min, max)

      expect(new Set(shown).size).toBe(shown.length)
    })

    it('keep a decimal step where the unit shows decimals', () => {
      const { ticks } = niceAxis(21.2, 21.4, unitFractionDigits('celsius', 21.4))

      expect(ticks[1] - ticks[0]).toBeLessThan(1)
    })
  })
})

describe('formatChartValue', () => {
  const sameAsAxis: [string, string, number][] = [
    ['an energy meter reading above 1000 Wh', 'watt_hour', 1450],
    ['a power reading', 'watt', 1344],
    ['a small power reading', 'watt', 7.25],
    ['a temperature', 'celsius', 21.46],
    ['a reading in a unit the app does not map', 'furlong_per_fortnight', 3.5],
  ]

  it.each(sameAsAxis)('states %s with the axis tick number and only the unit the legend names', (_name, unit, value) => {
    const [chart] = planUnitCharts([series('s', unit, [value, value])])
    const legend = seriesLabel('s', chart)
    const legendUnit = legend === 's' ? '' : legend.slice('s ('.length, -1)

    const tooltip = formatChartValue(value, chart)

    expect(tooltip.startsWith(formatAxisValue(value, chart))).toBe(true)
    expect(tooltip.slice(formatAxisValue(value, chart).length).trim()).toBe(legendUnit)
  })
})

describe('timeAxisTicks', () => {
  const FROM = Date.parse('2026-10-27T13:41:00Z')
  const hours = (n: number) => n * 3_600_000

  it.each([1, 6, 24, 168, 720])('gives a %s hour window a few evenly spaced ticks inside it', (windowHours) => {
    const to = FROM + hours(windowHours)
    const { ticks, stepMs } = timeAxisTicks(FROM, to)

    expect(ticks.length).toBeGreaterThanOrEqual(2)
    expect(ticks.length).toBeLessThanOrEqual(5)
    expect(ticks[0]).toBeGreaterThanOrEqual(FROM)
    expect(ticks[ticks.length - 1]).toBeLessThanOrEqual(to)
    ticks.forEach((tick, i) => {
      if (i > 0) expect(tick - ticks[i - 1]).toBe(stepMs)
    })
  })

  it('puts the ticks of a day-long window on whole hours of local time', () => {
    const { ticks } = timeAxisTicks(FROM, FROM + hours(24))

    for (const tick of ticks) {
      const local = new Date(tick)
      expect([local.getMinutes(), local.getSeconds()]).toEqual([0, 0])
    }
  })

  it('puts the ticks of a day-long window on whole hours of the given zone', () => {
    const { ticks } = timeAxisTicks(FROM, FROM + hours(24), 5, 'Asia/Kolkata')
    const minutes = new Intl.DateTimeFormat('en-US', { timeZone: 'Asia/Kolkata', minute: 'numeric' })

    expect(ticks.length).toBeGreaterThanOrEqual(2)
    for (const tick of ticks) expect(Number(minutes.format(tick))).toBe(0)
  })

  it('puts the ticks of a week-long window on midnights of the given zone', () => {
    const { ticks } = timeAxisTicks(FROM, FROM + hours(24 * 7), 5, 'America/New_York')
    const hour = new Intl.DateTimeFormat('en-US', { timeZone: 'America/New_York', hour: 'numeric', hourCycle: 'h23' })

    expect(ticks.length).toBeGreaterThanOrEqual(2)
    for (const tick of ticks) expect(Number(hour.format(tick)) % 24).toBe(0)
  })

  it('keeps hour ticks on round local hours across a DST change in the given zone', () => {
    const from = Date.parse('2026-10-24T12:00:00Z')
    const { ticks } = timeAxisTicks(from, from + hours(48), 5, 'Europe/Warsaw')
    const hour = new Intl.DateTimeFormat('en-US', { timeZone: 'Europe/Warsaw', hour: 'numeric', hourCycle: 'h23' })

    expect(ticks.length).toBeGreaterThanOrEqual(2)
    for (const tick of ticks) expect(Number(hour.format(tick)) % 12).toBe(0)
  })

  it('puts a day tick on the first instant of a day whose midnight the zone skips', () => {
    const from = Date.parse('2026-09-04T12:00:00Z')
    const { ticks } = timeAxisTicks(from, from + hours(24 * 4), 5, 'America/Santiago')
    const day = new Intl.DateTimeFormat('en-US', { timeZone: 'America/Santiago', month: 'short', day: 'numeric' })
    const labels = ticks.map((tick) => day.format(tick))

    expect(labels).toContain('Sep 6')
    expect(new Set(labels).size).toBe(labels.length)
  })

  it('still ticks a window too short for one round step', () => {
    expect(timeAxisTicks(FROM, FROM + 60_000).ticks).toEqual([FROM, FROM + 60_000])
  })
})

describe('buildTimeAxis', () => {
  const at = Date.parse('2026-11-22T14:30:00Z')

  afterEach(() => {
    vi.useRealTimers()
  })

  it('labels ticks and points in the given zone, whatever the browser zone', () => {
    vi.useFakeTimers()
    vi.setSystemTime(new Date('2026-11-23T12:00:00Z'))
    const warsaw = buildTimeAxis('2026-11-22T00:00:00Z', '2026-11-22T23:00:00Z', [], 'Europe/Warsaw')
    const utc = buildTimeAxis('2026-11-22T00:00:00Z', '2026-11-22T23:00:00Z', [], 'Etc/UTC')

    expect(warsaw.formatPoint(at)).toBe('Nov 22, 15:30')
    expect(utc.formatPoint(at)).toBe('Nov 22, 14:30')
    expect(warsaw.formatTick(at)).toBe('15:30')
    expect(utc.formatTick(at)).toBe('14:30')
  })
})

describe('timeWindow', () => {
  it('is the requested window', () => {
    expect(timeWindow('2026-10-27T10:00:00Z', '2026-10-27T12:00:00Z', [at(11)])).toEqual({
      fromMs: Date.parse('2026-10-27T10:00:00Z'),
      toMs: Date.parse('2026-10-27T12:00:00Z'),
    })
  })

  it('widens to a bucket that starts before the request', () => {
    expect(timeWindow('2026-10-27T10:20:00Z', '2026-10-27T12:00:00Z', [at(10)]).fromMs).toBe(Date.parse(at(10)))
  })

  it('falls back to the points when the window is unknown', () => {
    expect(timeWindow(undefined, undefined, [at(3), at(9)])).toEqual({
      fromMs: Date.parse(at(3)),
      toMs: Date.parse(at(9)),
    })
  })
})

describe('what Basic leaves out of a history chart', () => {
  const DEVICE = '11111111-2222-3333-4444-555555555555'
  const property = (metricName: string, unit: string | null): NumericDevicePropertyResponse =>
    ({
      deviceId: DEVICE,
      deviceFriendlyName: 'Device',
      metricName,
      displayName: `Name of ${metricName.split('.').pop()}`.replace(/[._]/g, ' '),
      unit,
    }) as NumericDevicePropertyResponse

  const control = (metricName: string, unit: string): NumericDevicePropertyResponse =>
    ({ ...property(metricName, unit), role: 'Control' }) as NumericDevicePropertyResponse
  const typed = (deviceType: string) => ({ deviceType })

  it("leaves out the controls of a camera or a media player, whose history is a log of commands, and unit-less flags", () => {
    const camera = ['camera.pan', 'camera.tilt', 'camera.zoom', 'camera.microphoneVolume', 'camera.speakerVolume']

    expect(
      selectResidentSeries([...camera.map((key) => control(key, 'percent')), property('camera.motion', null)], chartsControls(typed('Camera'))),
    ).toEqual([])
    expect(selectResidentSeries([control('mediaplayer.volume', 'percent')], chartsControls(typed('MediaPlayer')))).toEqual([])
  })

  it('charts every control that holds the device state: light level and colour, setpoints, a position', () => {
    const cases: [string, string[]][] = [
      ['Light', ['light.brightness', 'light.colorTemperature']],
      ['Climate', ['climate.targetTemperature', 'climate.heatingSetpoint', 'climate.coolingSetpoint']],
      ['Cover', ['cover.position']],
    ]

    for (const [deviceType, keys] of cases) {
      const selected = selectResidentSeries(keys.map((key) => control(key, 'percent')), chartsControls(typed(deviceType)))
      expect(selected.map((p) => p.metricName)).toEqual(keys)
    }
  })

  it('charts no control while the device is unknown', () => {
    expect(selectResidentSeries([control('light.brightness', 'percent')], chartsControls(null))).toEqual([])
  })

  it('drops the battery and the voltage of a battery device but keeps the voltage of a mains outlet', () => {
    const sensor = [property('sensor.batteryLevel', 'percent'), property('sensor.voltage', 'volt'), property('sensor.temperature', 'celsius')]
    const outlet = [property('outlet.power.voltage', 'volt'), property('outlet.power.power', 'watt')]

    expect(selectResidentSeries(sensor).map((p) => p.metricName)).toEqual(['sensor.temperature'])
    expect(selectResidentSeries(outlet).map((p) => p.metricName)).toEqual(['outlet.power.voltage', 'outlet.power.power'])
  })

  it('drops a thermostat temperature calibration, a setting', () => {
    const trv = [property('climate.currentTemperature', 'celsius'), property('climate.localTemperatureCalibration', 'celsius')]

    expect(selectResidentSeries(trv).map((p) => p.metricName)).toEqual(['climate.currentTemperature'])
  })

  it('takes the role the server stated over the catalogue', () => {
    const stated = { ...property('sensor.temperature', 'celsius'), role: 'Diagnostic' } as NumericDevicePropertyResponse

    expect(selectResidentSeries([stated])).toEqual([])
  })

  it('leaves a raw driver property out of Basic, whatever its name', () => {
    const raw = [property('linkquality', 'lqi'), property('local_temperature_calibration', 'celsius'), property('temperature', 'celsius')]

    expect(selectResidentSeries(raw)).toEqual([])
  })

  it('treats a unit-less series as technical whatever its role', () => {
    expect(isTechnicalSeries(property('sensor.flag', null))).toBe(true)
    expect(isTechnicalSeries(property('sensor.temperature', 'celsius'))).toBe(false)
  })
})

describe('readableSeriesName', () => {
  it('names a series as its tile is named, instead of the identifier in capitals', () => {
    expect(readableSeriesName('Co2', 'sensor.co2')).toBe('CO₂')
    expect(readableSeriesName('Pm25', 'sensor.pm25')).toBe('PM2.5')
    expect(readableSeriesName('Voc', 'sensor.voc')).toBe('VOC')
  })

  it('keeps a name the plugin chose', () => {
    expect(readableSeriesName('Office CO2 level', 'sensor.co2')).toBe('Office CO2 level')
  })

  it('has no name for a metric with neither', () => {
    expect(readableSeriesName(null, 'vendor.unknownThing')).toBeNull()
    expect(readableSeriesName('Zoom', 'camera.zoom')).toBe('Zoom')
  })
})

describe('seriesDrawn', () => {
  const held = (base: PlotSeries, hour: number | undefined): PlotSeries => ({
    ...base,
    heldUntilMs: hour === undefined ? undefined : Date.parse(at(hour)),
  })

  it('holds the last value flat to the time the server allows', () => {
    const drawn = seriesDrawn(held(series('a', 'celsius', [21, 18, 22]), 10))
    expect(drawn.map((p) => p.value)).toEqual([21, 18, 22, 22])
    expect(Date.parse(drawn[3].bucket)).toBe(Date.parse(at(10)))
  })

  it('holds nothing when the server allows nothing, or the series already reaches the time', () => {
    expect(seriesDrawn(held(series('a', 'celsius', [1, 2]), 1))).toHaveLength(2)
    expect(seriesDrawn(series('a', 'celsius', [1, 2]))).toHaveLength(2)
  })

  it('returns nothing for an empty series', () => {
    expect(seriesDrawn(held(series('a', 'celsius', []), 10))).toEqual([])
  })
})

describe('plotSeriesFromChart', () => {
  const identity = { key: 'k', name: 'Target', unit: 'celsius', rank: 1 }
  const point = (hour: number, value: number) => ({ bucket: at(hour), value })

  it('reads the interpolation and the held time the server sent', () => {
    const plotted = plotSeriesFromChart(
      { points: [point(2, 21)], interpolation: 'step', heldUntilUtc: at(8) },
      identity,
    )
    expect(plotted.step).toBe(true)
    expect(plotted.heldUntilMs).toBe(Date.parse(at(8)))
    expect(plotted.rank).toBe(1)
  })

  it('draws smooth and holds nothing for a series the server describes as neither', () => {
    const plotted = plotSeriesFromChart({ points: [point(2, 21)] }, identity)
    expect(plotted.step).toBe(false)
    expect(plotted.heldUntilMs).toBeUndefined()
  })

  it('draws the carried-in value ahead of the first reading without making it a reading', () => {
    const changed = plotSeriesFromChart({ points: [point(5, 22)], carryIn: point(0, 21) }, identity)
    expect(seriesLine(changed).map((p) => p.value)).toEqual([21, 22])
    expect(changed.points).toEqual([point(5, 22)])
  })

  it('keeps a held carried-in value alone as a line, and drops one that nothing holds', () => {
    const held = plotSeriesFromChart({ points: [], carryIn: point(0, 21), heldUntilUtc: at(8) }, identity)
    expect(hasPlottableData(held)).toBe(true)
    expect(held.points).toEqual([])
    const unheld = plotSeriesFromChart({ points: [], carryIn: point(0, 21) }, identity)
    expect(hasPlottableData(unheld)).toBe(false)
  })

  it('ignores a carried-in value that is not before the first point', () => {
    const plotted = plotSeriesFromChart({ points: [point(0, 22)], carryIn: point(0, 21) }, identity)
    expect(seriesLine(plotted)).toEqual([point(0, 22)])
  })
})

describe('planUnitCharts and the step flag', () => {
  it('keeps a series step flag and hold through grouping', () => {
    const stepped: PlotSeries = { ...series('target', 'celsius', [21, 18]), step: true, heldUntilMs: 5 }
    const [chart] = planUnitCharts([series('room', 'celsius', [20, 19]), stepped])
    expect(chart.series.find((s) => s.key === 'target')).toMatchObject({ step: true, heldUntilMs: 5 })
    expect(chart.series.find((s) => s.key === 'room')?.step).toBeFalsy()
  })
})

describe('isSingleReading and a carried-in value', () => {
  const identity = { key: 'b', name: 'Brightness', unit: 'percent' }

  it('a held carried-in series is a line, not a single reading', () => {
    const s = plotSeriesFromChart(
      { points: [], carryIn: { bucket: at(0), value: 80 }, interpolation: 'step', heldUntilUtc: at(10) },
      identity,
    )
    const [chart] = planUnitCharts([s])
    expect(isSingleReading(chart, new Set())).toBe(false)
  })

  it('is a line when one reading follows the carried-in value', () => {
    const s = plotSeriesFromChart(
      { points: [{ bucket: at(5), value: 60 }], carryIn: { bucket: at(0), value: 80 }, interpolation: 'step' },
      identity,
    )
    expect(isSingleReading(planUnitCharts([s])[0], new Set())).toBe(false)
  })

  it('is a line when a held series has one reading, and a sentence when it is not held', () => {
    const one = { points: [{ bucket: at(5), value: 60 }] }
    expect(isSingleReading(planUnitCharts([plotSeriesFromChart({ ...one, heldUntilUtc: at(9) }, identity)])[0], new Set())).toBe(false)
    expect(isSingleReading(planUnitCharts([plotSeriesFromChart(one, identity)])[0], new Set())).toBe(true)
  })

  it('still states a lone reading beside a held series that has none of its own', () => {
    const lone = plotSeriesFromChart({ points: [{ bucket: at(5), value: 60 }] }, { ...identity, key: 'lone' })
    const held = plotSeriesFromChart({ points: [], carryIn: { bucket: at(0), value: 80 }, heldUntilUtc: at(9) }, identity)
    const [chart] = planUnitCharts([lone, held], { splitFlattened: false })
    expect(isSingleReading(chart, new Set())).toBe(false)
    expect(isSingleReading(chart, new Set(['b']))).toBe(true)
  })

  it('counts the carried-in value in the scale a chart shares, so a quiet series is not flattened by it', () => {
    const quiet = plotSeriesFromChart(
      { points: [], carryIn: { bucket: at(0), value: 80 }, interpolation: 'step', heldUntilUtc: at(9) },
      { key: 'a', name: 'a', unit: 'percent' },
    )
    const busy = series('b', 'percent', [1, 2, 3])
    expect(planUnitCharts([quiet, busy])).toHaveLength(2)
  })

  it('draws a counter as use only, never from a carried-in total', () => {
    const counter: PlotSeries = {
      ...series('energy', 'watt_hour', [1000, 1100]),
      carryIn: { bucket: at(0), value: 900 },
      use: [{ bucket: at(1), value: 100 }],
    }
    const [chart] = planUnitCharts([counter])
    expect(chart.series[0].carryIn).toBeUndefined()
    expect(chart.series[0].points.map((p) => p.value)).toEqual([100])
  })
})
