import { describe, expect, it } from 'vitest'
import type { PluginConfigFieldResponse } from '../../contracts/generated/plugins'
import {
  configHostFieldErrors,
  formatResolvedHost,
  hostLabel,
  hostsAnomalyText,
  invalidConfigFieldsOf,
  isValidConfigHostValue,
  type ConfigHostMode,
} from './pluginConfigHosts'
import { ApiError } from '../../lib/apiErrors'
import configHostValueVectors from '../../test/configHostValueVectors.json'

const FIELDS: PluginConfigFieldResponse[] = [
  { name: 'OnvifHost', label: 'ONVIF address', type: 'Text', required: false, sensitive: false, defaultValue: null, description: null },
  { name: 'MqttUrl', label: 'Broker URL', type: 'Text', required: false, sensitive: false, defaultValue: null, description: null },
]

describe('hostLabel', () => {
  it.each([
    ['config:OnvifHost:host', 'Addresses entered in field “ONVIF address” (host)'],
    ['config:MqttUrl:url', 'Addresses entered in field “Broker URL” (URL)'],
    ['config:onvifhost:host', 'Addresses entered in field “ONVIF address” (host)'],
    ['config:Undeclared:url', 'Addresses entered in field “Undeclared” (URL)'],
    ['config:Broken', 'Addresses entered in a configuration field'],
    ['*', 'Any external host'],
    ['api.example.com', 'Connects to api.example.com'],
  ])('renders %s as an owner-facing phrase', (token, expected) => {
    expect(hostLabel(token, FIELDS)).toBe(expected)
  })

  it('falls back to the field key when no schema is known', () => {
    expect(hostLabel('config:OnvifHost:host')).toBe('Addresses entered in field “OnvifHost” (host)')
  })

  it('never shows a config token raw in an auto-update hold list', () => {
    const text = hostsAnomalyText('api.example.com,config:OnvifHost:host', FIELDS)
    expect(text).toBe('api.example.com, Addresses entered in field “ONVIF address” (host)')
    expect(text).not.toContain('config:')
  })
})

describe('formatResolvedHost', () => {
  it.each([
    ['192.168.1.20', 8899, '192.168.1.20:8899'],
    ['camera.local', null, 'camera.local'],
    ['fd00::20', 8080, '[fd00::20]:8080'],
    ['fd00::20', undefined, 'fd00::20'],
  ])('formats %s with port %s', (host, port, expected) => {
    expect(formatResolvedHost(host, port)).toBe(expected)
  })
})

interface ConfigHostValueVector {
  mode: ConfigHostMode
  value: string
  backend: boolean
  frontend: boolean
}

const VECTORS = configHostValueVectors as ConfigHostValueVector[]

describe('isValidConfigHostValue against the shared vector table', () => {
  it.each(['url', 'host'] as const)('decides every %s-mode vector as the table records', (mode) => {
    const rows = VECTORS.filter((row) => row.mode === mode)
    const mismatched = rows.filter((row) => isValidConfigHostValue(mode, row.value) !== row.frontend)
    expect(rows.length).toBeGreaterThan(0)
    expect(mismatched).toEqual([])
  })

  it('never accepts a value the backend parser refuses', () => {
    const looser = VECTORS.filter((row) => isValidConfigHostValue(row.mode, row.value) && !row.backend)
    expect(looser).toEqual([])
  })
})

describe('configHostFieldErrors', () => {
  const tokens = ['api.example.com', 'config:OnvifHost:host', 'config:MqttUrl:url']

  it('flags only fields a token reads, in that token’s mode', () => {
    const errors = configHostFieldErrors(tokens, {
      OnvifHost: 'http://192.168.1.20',
      MqttUrl: 'mqtt://broker.local',
      Other: 'not a host',
    })
    expect(Object.keys(errors)).toEqual(['OnvifHost'])
  })

  it('skips empty fields, the stored-secret mask and secret references', () => {
    expect(configHostFieldErrors(tokens, { OnvifHost: '', MqttUrl: '***' })).toEqual({})
    expect(configHostFieldErrors(tokens, { OnvifHost: 'ref:vault:cams#onvif' })).toEqual({})
  })

  it('matches the field name case-insensitively, as the backend does', () => {
    expect(Object.keys(configHostFieldErrors(['config:onvifhost:host'], { OnvifHost: 'a b' }))).toEqual(['OnvifHost'])
  })

  it.each([
    ['config:OnvifHost:host', 'café.local', /xn-- form/],
    ['config:MqttUrl:url', 'mqtt://user:p@ss@broker.local', /%40/],
  ])('tells the owner how to write a %s value the host refuses (%s)', (token, value, hint) => {
    const field = token.split(':')[1]
    expect(configHostFieldErrors([token], { [field]: value })[field]).toMatch(hint)
  })

  it('reports nothing without config tokens', () => {
    expect(configHostFieldErrors(['*'], { OnvifHost: 'not a host' })).toEqual({})
  })
})

describe('invalidConfigFieldsOf', () => {
  it('reads the backend’s per-field refusal', () => {
    const error = new ApiError('Config field(s) have an invalid value: OnvifHost', 400, 'plugin_config_field_invalid', {
      errorCode: 'plugin_config_field_invalid',
      invalidFields: ['OnvifHost'],
    })
    expect(invalidConfigFieldsOf(error)).toEqual(['OnvifHost'])
  })

  it('ignores other refusals', () => {
    const error = new ApiError('missing', 400, 'plugin_required_fields_missing', { missingFields: ['OnvifHost'] })
    expect(invalidConfigFieldsOf(error)).toEqual([])
  })
})
