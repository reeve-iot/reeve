import mqtt from 'mqtt'

const MQTT_URLS = process.env.E2E_MQTT_URL
  ? [process.env.E2E_MQTT_URL]
  : ['mqtt://127.0.0.1:1885', 'mqtt://127.0.0.1:1883']
const MQTT_USERNAME = process.env.E2E_MQTT_USERNAME ?? 'reeve'
const MQTT_PASSWORD = process.env.E2E_MQTT_PASSWORD ?? 'reeve'

export interface MqttDevice {
  id: string
  name: string
  deviceType: 'light' | 'switch' | 'climate' | 'cover' | 'lock' | 'fan'
  discoveryTopic: string
  stateTopic: string
  commandTopic: string
  attributes: Record<string, unknown>
}

async function publishMessage(topic: string, payload: string, retain: boolean) {
  const client = await connectMqtt()
  try {
    await client.publishAsync(topic, payload, { retain, qos: 1 })
  } finally {
    await client.endAsync()
  }
}

async function connectMqtt() {
  let lastError: unknown
  for (const url of MQTT_URLS) {
    try {
      return await mqtt.connectAsync(url, {
        username: MQTT_USERNAME,
        password: MQTT_PASSWORD,
      })
    } catch (error) {
      lastError = error
    }
  }

  throw lastError
}

export async function publishMqttMessage(topic: string, payload: string, retain = true) {
  await publishMessage(topic, payload, retain)
}

export async function waitForMqttMessage(
  topic: string,
  options: {
    timeoutMs?: number
    predicate?: (payload: string) => boolean
  } = {},
) {
  const timeoutMs = options.timeoutMs ?? 15_000
  const predicate = options.predicate ?? (() => true)

  const client = await connectMqtt()

  try {
    await client.subscribeAsync(topic, { qos: 1 })

    return await new Promise<string>((resolve, reject) => {
      const timeout = setTimeout(() => {
        cleanup()
        reject(new Error(`Timed out waiting for MQTT message on topic "${topic}" after ${timeoutMs}ms.`))
      }, timeoutMs)

      const handler = (receivedTopic: string, message: Buffer) => {
        if (receivedTopic !== topic) {
          return
        }

        const payload = message.toString('utf8')
        if (!predicate(payload)) {
          return
        }

        cleanup()
        resolve(payload)
      }

      const cleanup = () => {
        clearTimeout(timeout)
        client.removeListener('message', handler)
      }

      client.on('message', handler)
    })
  } finally {
    await client.endAsync()
  }
}

export async function publishHaDiscovery(
  device: Partial<MqttDevice>,
  component: string = 'light',
) {
  const payload = buildDiscoveryPayload(device, component)
  const discoveryTopic = device.discoveryTopic || `homeassistant/${component}/${device.id}/config`
  await publishMessage(discoveryTopic, JSON.stringify(payload), true)
}

export async function publishDeviceState(
  stateTopic: string,
  state: Record<string, unknown>,
) {
  await publishMessage(stateTopic, JSON.stringify(state), true)
}

export async function publishDeviceOnline(availabilityTopic: string) {
  await publishMessage(availabilityTopic, 'online', true)
}

export async function publishDeviceOffline(availabilityTopic: string) {
  await publishMessage(availabilityTopic, 'offline', true)
}

function buildDiscoveryPayload(device: Partial<MqttDevice>, component: string): Record<string, unknown> {
  const baseTopic = `home/${device.id}`
  const stateTopic = device.stateTopic || `${baseTopic}/state`
  const commandTopic = device.commandTopic || `${baseTopic}/set`
  const availabilityTopic = `${baseTopic}/availability`

  const basePayload = {
    name: device.name || device.id,
    stat_t: stateTopic,
    cmd_t: commandTopic,
    avty_t: availabilityTopic,
    pl_avail: 'online',
    pl_not_avail: 'offline',
    unique_id: device.id,
    device: {
      identifiers: [device.id],
      name: device.name || device.id,
      manufacturer: 'E2E Test',
      model: component,
    },
    ...device.attributes,
  }

  switch (component) {
    case 'light':
      return {
        ...basePayload,
        schema: 'json',
        bri: true,
        color_mode: true,
        supported_color_modes: ['brightness'],
      }
    case 'switch':
      return {
        ...basePayload,
        payload_on: 'ON',
        payload_off: 'OFF',
      }
    case 'climate':
      return {
        ...basePayload,
        temp_stat_t: `${baseTopic}/temperature`,
        curr_temp_t: `${baseTopic}/current_temperature`,
        temp_cmd_t: `${baseTopic}/temperature/set`,
        min_temp: 10,
        max_temp: 30,
        temp_step: 0.5,
        modes: ['off', 'heat', 'cool', 'auto'],
        mode_stat_t: `${baseTopic}/mode`,
        mode_cmd_t: `${baseTopic}/mode/set`,
      }
    case 'cover':
      return {
        ...basePayload,
        pos_stat_t: `${baseTopic}/position`,
        set_pos_t: `${baseTopic}/position/set`,
        pos_open: 100,
        pos_clsd: 0,
      }
    case 'lock':
      return {
        ...basePayload,
        payload_lock: 'LOCK',
        payload_unlock: 'UNLOCK',
      }
    case 'fan':
      return {
        ...basePayload,
        spd_stat_t: `${baseTopic}/speed`,
        spd_cmd_t: `${baseTopic}/speed/set`,
        spds: ['off', 'low', 'medium', 'high'],
      }
    default:
      return basePayload
  }
}
