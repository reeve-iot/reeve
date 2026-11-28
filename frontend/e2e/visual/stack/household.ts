export const ROOMS = ['Living room', 'Kitchen', 'Bedroom', 'Kids room', 'Office', 'Laundry', 'Hallway', 'Balcony'] as const
export type RoomName = (typeof ROOMS)[number]

export interface SimDevice {
  id: string
  name: string
  type: string
  room: RoomName | null
  state: Record<string, unknown>
  features?: Record<string, unknown>
  history?: (step: number) => Record<string, unknown>
  commands?: Array<{ key: string; value: unknown } | undefined>
  quietAfter?: number
  gap?: [first: number, last: number]
  offline?: boolean
}

const wave = (base: number, swing: number, step: number, shift = 0) =>
  Math.round((base + swing * Math.sin(((step + shift) / 24) * 2 * Math.PI)) * 1000) / 1000

const round = (value: number, digits: number) => Math.round(value * 10 ** digits) / 10 ** digits

export const SCENE_STEP = 18

interface Meter { power: number; voltage: number; current: number; energy: number }

function metered(rest: Meter, power: (step: number) => number, shift: number, restFrom = 24, used = (watts: number) => watts) {
  const watts = (step: number) => (step >= restFrom ? rest.power : round(power(step), 1))
  const volts = (step: number) => round(wave(rest.voltage, 1.6, step, shift), 1)
  const counter = (step: number) => {
    let behind = 0
    for (let at = step + 1; at <= 24; at++) behind += used(watts(at)) / 1000
    return behind === 0 ? rest.energy : round(rest.energy - behind, 3)
  }
  return (step: number) => step >= restFrom
    ? { ...rest }
    : { power: watts(step), voltage: volts(step), current: round(watts(step) / volts(step), 2), energy: counter(step) }
}

function zone(rest: number, setpoint: (step: number) => number, first: number) {
  const path: number[] = [first]
  for (let step = 1; step <= 24; step++) path.push(path[step - 1] + 0.28 * (setpoint(step) - path[step - 1]) - 0.12)
  return (step: number) => round(path[step] + (rest - path[24]) * (step / 24) ** 2, 1)
}

const bySteps = (...bands: Array<[from: number, value: number]>) => (step: number) => bands.filter(([from]) => step >= from).at(-1)![1]

const livingSetpoint = bySteps([0, 21], [10, 18], [SCENE_STEP, 22])
const bedroomSetpoint = bySteps([0, 20], [10, 17], [SCENE_STEP, 19])
const kidsSetpoint = bySteps([0, 21], [10, 19], [SCENE_STEP, 21])
const livingTemperature = zone(21.3, livingSetpoint, 21)
const bedroomTemperature = zone(19.8, bedroomSetpoint, 20.2)
const kidsTemperature = zone(20.6, kidsSetpoint, 21.1)

const standby = (step: number, watts: number) => round(watts + ((step * 7) % 5) / 10, 1)
const BREWS = new Map([[1, 1190], [17, 1180], [18, 1215], [22, 1230]])
const coffee = metered({ power: 1243.6000000000001, voltage: 231.4, current: 5.37, energy: 1398.72 }, (step) => BREWS.get(step) ?? standby(step, 0.7), 5, 24, (watts) => (watts > 100 ? watts * 0.07 : watts))
const desk = metered({ power: 142.3, voltage: 230.8, current: 0.62, energy: 322.4105 }, (step) => wave(95, 55, step, 8), 9)
const balcony = metered({ power: 14.4, voltage: 230.2, current: 0.06, energy: 41.8702 }, (step) => wave(12, 3, step, 2), 14)
const washer = metered({ power: 0, voltage: 230.9, current: 0, energy: 904.1208 }, (step) => (step >= 5 && step <= 6 ? 1900 - 140 * (step - 5) : step === 7 ? 90 : 0), 11)
const dryer = metered({ power: 0, voltage: 230.5, current: 0, energy: 511.0423 }, (step) => (step >= 8 && step <= 9 ? 2100 - 100 * (step - 8) : step === 10 ? 40 : 0), 4, 21)

const TV_RESET = 17
const TV_WATTS = new Map([[5, 78], [6, 112], [7, 118], [8, 104], [9, 86], [10, 41], [23, 64]])
const tvPower = (step: number) => (step === 24 ? 87.2 : TV_WATTS.get(step) ?? standby(step, 1))
const tvEnergy = (step: number) => {
  let used = 0
  for (let at = step < TV_RESET ? 1 : TV_RESET; at <= step; at++) used += tvPower(at) / 1000
  return round((step < TV_RESET ? 570 : 0) + used, 3)
}

const thermometer = (id: string, name: string, room: RoomName, temp: number, humidity: number): SimDevice => ({
  id, name, room, type: 'Sensor',
  state: { temperature: temp, humidity, battery: 87, battery_low: false, link_quality: 98 },
  history: (step) => ({ temperature: step === 24 ? temp : wave(temp, 1.4, step), humidity: step === 24 ? humidity : wave(humidity, 4, step, 6), link_quality: step === 24 ? 98 : round(wave(96, 2, step, 3), 0) }),
})

const commandsAt = (byStep: Record<number, { key: string; value: unknown }>) =>
  Array.from({ length: Math.max(...Object.keys(byStep).map(Number)) }, (_, i) => byStep[i + 1])
const lampCommands = commandsAt({
  3: { key: 'light.brightness', value: 80 },
  7: { key: 'light.brightness', value: 40 },
  11: { key: 'light.isOn', value: false },
  20: { key: 'light.isOn', value: true },
  21: { key: 'light.brightness', value: 53.14960629921261 },
})
const coffeeCommands = commandsAt({
  2: { key: 'outlet.channels[0].isOn', value: false },
  16: { key: 'outlet.channels[0].isOn', value: true },
  19: { key: 'outlet.channels[0].isOn', value: false },
  22: { key: 'outlet.channels[0].isOn', value: true },
})

const bedroomThermometer = thermometer('bedroom-thermometer', 'Bedroom thermometer', 'Bedroom', 22.607999999999997, 51)

export const DEVICES: SimDevice[] = [
  {
    id: 'living-floor-lamp', name: 'Living room floor lamp', type: 'Light', room: 'Living room',
    state: { on: true, brightness: 53.14960629921261, color_temp: 370, color_r: 165, color_g: 90, color_b: 230, color_mode: 'xy' },
    commands: lampCommands,
  },
  { id: 'living-ceiling', name: 'Living room ceiling light', type: 'Light', room: 'Living room', state: { on: true, brightness: 80, color_temp: 333 }, history: (step) => ({ brightness: bySteps([0, 100], [4, 90], [8, 60], [10, 30], [12, 15], [SCENE_STEP, 80])(step) }) },
  { id: 'kitchen-counter', name: 'Kitchen counter light', type: 'Light', room: 'Kitchen', state: { on: false, brightness: 0, color_temp: 250 } },
  { id: 'bedroom-bedside', name: 'Bedroom bedside lamp', type: 'Light', room: 'Bedroom', state: { on: false, brightness: 0, color_temp: 416 } },
  { id: 'kids-night-light', name: 'Kids room night light', type: 'Light', room: 'Kids room', state: { on: true, brightness: 12, color_temp: 455 } },

  { id: 'living-switch', name: 'Living room wall switch', type: 'Switch', room: 'Living room', state: { state: 'ON', state_l2: 'OFF', backlight: true }, features: { channels: { labels: ['', ''], unlabelled: true } } },
  { id: 'kitchen-switch', name: 'Kitchen wall switch', type: 'Switch', room: 'Kitchen', state: { state: 'ON', state_l2: 'ON', backlight: true }, features: { channels: { labels: ['', ''], unlabelled: true } } },
  { id: 'hallway-switch', name: 'Hallway wall switch', type: 'Switch', room: 'Hallway', state: { state: 'OFF', state_l2: 'OFF', backlight: false }, features: { channels: { labels: ['', ''], unlabelled: true } } },

  {
    id: 'kitchen-coffee', name: 'Kitchen coffee machine', type: 'Outlet', room: 'Kitchen', features: { channels: { labels: ['state_l1', 'state_l2'] } },
    state: { state: 'ON', state_l2: 'OFF', power: 1243.6000000000001, voltage: 231.4, current: 5.37, energy: 1398.72, power_on_behavior: null, indicator_mode: null },
    history: coffee,
    commands: coffeeCommands,
  },
  { id: 'office-desk', name: 'Office desk outlet', type: 'Outlet', room: 'Office', features: { channels: { labels: ['State', 'State'] } }, state: { state: 'ON', state_l2: 'OFF', power: 142.3, voltage: 230.8, current: 0.62, energy: 322.4105 }, history: desk },
  {
    id: 'living-tv', name: 'Living room TV outlet', type: 'Outlet', room: 'Living room', features: { channels: { labels: [''], unlabelled: true } },
    state: { state: 'ON', power: 87.2, voltage: 231, current: 0.38, energy: tvEnergy(24) },
    history: (step) => ({ power: tvPower(step), voltage: step === 24 ? 231 : round(wave(231, 1.6, step, 7), 1), current: step === 24 ? 0.38 : round(tvPower(step) / 231, 2), energy: tvEnergy(step) }),
    gap: [9, 11],
  },
  { id: 'balcony-lights', name: 'Balcony outlet', type: 'Outlet', room: 'Balcony', features: { channels: { labels: ['Balcony lights'] } }, state: { state: 'ON', power: 14.4, voltage: 230.2, current: 0.06, energy: 41.8702 }, history: balcony },
  { id: 'laundry-washer', name: 'Washing machine outlet', type: 'Outlet', room: 'Laundry', features: { channels: { labels: [''], unlabelled: true } }, state: { state: 'OFF', power: 0, voltage: 230.9, current: 0, energy: 904.1208 }, history: washer },
  { id: 'laundry-dryer', name: 'Dryer outlet', type: 'Outlet', room: 'Laundry', features: { channels: { labels: [''], unlabelled: true } }, state: { state: 'OFF', power: 0, voltage: 230.5, current: 0, energy: 511.0423 }, history: dryer, quietAfter: 21 },

  { id: 'living-thermostat', name: 'Living room thermostat', type: 'Climate', room: 'Living room', state: { local_temperature: 21.3, target_temperature: 22, mode: 'heat', running_state: 'heat' }, features: { mode: { values: ['off', 'heat', 'auto'] } },
    history: (step) => ({ local_temperature: livingTemperature(step), ...(step === SCENE_STEP ? {} : { target_temperature: livingSetpoint(step) }) }),
  },
  { id: 'bedroom-thermostat', name: 'Bedroom thermostat', type: 'Climate', room: 'Bedroom', state: { local_temperature: 19.8, target_temperature: 19, mode: 'auto', running_state: 'idle' }, features: { mode: { values: ['off', 'heat', 'auto'] } }, history: (step) => ({ local_temperature: bedroomTemperature(step), target_temperature: bedroomSetpoint(step) }) },
  { id: 'kids-thermostat', name: 'Kids room thermostat', type: 'Climate', room: 'Kids room', state: { local_temperature: 20.6, target_temperature: 21, mode: 'heat', running_state: 'heat' }, features: { mode: { values: ['off', 'heat', 'auto'] } }, history: (step) => ({ local_temperature: kidsTemperature(step), target_temperature: kidsSetpoint(step) }) },
  {
    id: 'office-trv', name: 'Office radiator valve', type: 'Climate', room: 'Office',
    state: { local_temperature: 20.5, target_temperature: 21, mode: 'heat', running_state: 'heat', preset: 'comfort', position: 64, battery_low: false, child_lock: 'UNLOCK', window_detection: 'OFF', local_temperature_calibration: -0.5, comfort_temperature: 21, eco_temperature: 17 },
    features: { mode: { values: ['off', 'heat', 'auto'] } },
  },
  {
    id: 'living-ac', name: 'Living room air conditioner', type: 'Climate', room: 'Living room',
    state: { local_temperature: 23.123456789012344, target_temperature: 24, mode: 'off', fan_mode: 'auto', swing_mode: 'off', current_humidity: 44.3 + 2 ** -47 },
    features: { mode: { values: ['off', 'cool', 'heat', 'auto'] } },
    history: (step) => step === 24 ? { local_temperature: 23.123456789012344, target_temperature: 24, current_humidity: 44.3 + 2 ** -47 } : { local_temperature: wave(23.4, 0.9, step, 4), target_temperature: 24, current_humidity: round(wave(46, 3, step, 10), 1) },
  },

  {
    id: 'vacuum', name: 'Robot vacuum', type: 'Vacuum', room: 'Hallway',
    state: { activity: 'docked', fan_speed: 'standard', battery: 88, selected_areas: ['Kitchen', 'Area 11001'], current_area: 'Hall' },
    features: { command: { enabled: true }, areas: [{ id: 1, name: 'Kitchen' }, { id: 2, name: 'Hall' }, { id: 11001 }] },
    history: (step) => ({
      activity: step >= 5 && step <= 7 ? 'cleaning' : step === 8 ? 'returning' : 'docked',
      battery: step < 5 ? 100 : step <= 8 ? [85, 70, 56, 49][step - 5] : round(49 + ((step - 8) * 39) / 16, 0),
      ...(step >= 5 && step <= 7 ? { current_area: ['Kitchen', 'Hall', 'Area 11001'][step - 5] } : {}),
    }),
  },

  { id: 'front-door-contact', name: 'Front door contact', type: 'Sensor', room: 'Hallway', state: { contact_open: false, vibration: false, tamper: false, battery: 94, battery_low: false } },
  { id: 'hallway-motion', name: 'Hallway motion sensor', type: 'Sensor', room: 'Hallway', state: { motion: false, illuminance: 38, battery: 71, battery_low: false },
    history: (step) => ({ illuminance: step === 24 ? 38 : (14 + step) % 24 >= 7 && (14 + step) % 24 <= 17 ? round(47 * Math.sin((Math.PI * ((14 + step) % 24 - 7)) / 10), 0) : 0 }),
  },
  { id: 'kitchen-smoke', name: 'Kitchen smoke detector', type: 'SmokeCoDetector', room: 'Kitchen', state: { smoke: false, carbon_monoxide: false, co_ppm: 0, test_mode: false, battery: 100, battery_low: false } },
  { id: 'living-blinds', name: 'Living room blinds', type: 'Cover', room: 'Living room', state: { position: 70, state: 'OPEN', moving: false, device_class: 'blind' },
    history: (step) => ({ position: bySteps([0, 70], [9, 0], [SCENE_STEP, 100], [20, 70])(step) }),
  },
  { id: 'balcony-soil', name: 'Balcony soil sensor', type: 'Sensor', room: 'Balcony', state: { soil_moisture: 34, temperature: 14.2, battery: 62, battery_low: false }, history: (step) => ({ soil_moisture: step === 24 ? 34 : Math.round(wave(38, 6, step) * 10) / 10, temperature: step === 24 ? 14.2 : wave(13, 4, step, 5) }) },
  {
    id: 'office-monitor', name: 'Office environment monitor', type: 'Sensor', room: 'Office',
    state: { co2: 612, voc: 140, pm25: 7.4, noise: 38, temperature: 22.4, humidity: 45 },
    history: (step) => step === 24
      ? { co2: 612, voc: 140, pm25: 7.4, noise: 38, temperature: 22.4, humidity: 45 }
      : { co2: Math.round(wave(620, 180, step, 4)), voc: Math.round(wave(150, 60, step)), pm25: wave(8, 3, step, 8), noise: Math.round(wave(40, 8, step, 2)), temperature: wave(22, 1.2, step, 3), humidity: wave(46, 5, step, 9) },
  },
  thermometer('living-thermometer', 'Living room thermometer', 'Living room', 22.1, 46),
  { ...bedroomThermometer, history: (step) => ({ ...bedroomThermometer.history!(step), voltage: step < 12 ? 2.97 : 2.965 }), state: { temperature: 22.607999999999997, humidity: 51, battery: 87, battery_low: false, link_quality: 98, voltage: 2.965 } },
  thermometer('kids-thermometer', 'Kids room thermometer', 'Kids room', 20.9, 48),
  thermometer('kitchen-thermometer', 'Kitchen thermometer', 'Kitchen', 23.2, 44),
  thermometer('balcony-thermometer', 'Balcony thermometer', 'Balcony', 12.4, 71),
  {
    id: 'front-door-camera', name: 'Front door camera', type: 'Camera', room: 'Hallway',
    state: { stream_state: 'idle', motion: false, pan: 274.96062992125985, tilt: -12.503937007874015, zoom: 30, ptz_preset: 'Door' },
    features: { ptz_preset: { values: ['Door', 'Garden', 'Driveway'] } },
    history: (step) => step === 24 ? { pan: 274.96062992125985, tilt: -12.503937007874015, zoom: 30 } : { pan: wave(270, 40, step), tilt: wave(-10, 15, step, 6), zoom: Math.round(wave(30, 20, step, 3)) },
  },
  { id: 'garden-camera', name: 'Garden camera', type: 'Camera', room: 'Balcony', state: { stream_state: 'idle', motion: false } },
  { id: 'anna-phone', name: "Anna's phone", type: 'Sensor', room: null, state: { presence: true, battery: 64 } },
  { id: 'tom-phone', name: "Tom's phone", type: 'Sensor', room: null, state: { presence: true, battery: 41 } },
  { id: 'office-lamp', name: 'Office desk lamp', type: 'Light', room: 'Office', state: { on: false, brightness: 0, color_temp: 333 }, offline: true, quietAfter: 18 },
]

for (const device of DEVICES) {
  const rest = device.state.battery
  if (typeof rest !== 'number' || 'battery' in (device.history?.(0) ?? {})) continue
  const phone = device.id.endsWith('-phone')
  const history = device.history
  device.history = (step) => ({ ...history?.(step), battery: step >= 24 ? rest : phone ? round(rest + 1.1 * (24 - step), 0) : step < 12 ? Math.min(100, rest + 1) : rest })
}

export const NOW = new Date('2026-10-27T13:00:00Z')
export const HISTORY_HOURS = 24
