import type { PluginConfigFieldResponse } from '../../contracts/generated/plugins'

export type ConfigHostMode = 'url' | 'host'

export interface ConfigHostToken {
  key: string
  mode: ConfigHostMode
}

export interface ResolvedConfigHost {
  field: string
  host: string
  port?: number | null
}

const CONFIG_PREFIX = 'config:'
const MASK_SENTINEL = '***'
const SECRET_REFERENCE_PREFIX = 'ref:'
const MAX_HOST_LENGTH = 253

const URL_DEFAULT_PORT_SCHEMES: ReadonlySet<string> = new Set(['http', 'https', 'mqtt', 'mqtts', 'ws', 'wss'])

const URL_REFUSED_SCHEMES: ReadonlySet<string> = new Set(['file', 'news', 'mailto', 'net.pipe', 'net.tcp', 'uuid', 'vsmacros'])

export function isConfigHostToken(token: string): boolean {
  return token.trimStart().toLowerCase().startsWith(CONFIG_PREFIX)
}

export function parseConfigHostToken(token: string): ConfigHostToken | null {
  const trimmed = token.trim()
  if (!trimmed.startsWith(CONFIG_PREFIX)) return null
  const segments = trimmed.slice(CONFIG_PREFIX.length).split(':')
  if (segments.length !== 2) return null
  const [key, mode] = segments
  if (!/^[A-Za-z0-9_.-]+$/.test(key)) return null
  if (mode !== 'url' && mode !== 'host') return null
  return { key, mode }
}

function fieldFor(key: string, fields: readonly PluginConfigFieldResponse[] | undefined): PluginConfigFieldResponse | undefined {
  const lower = key.toLowerCase()
  return fields?.find((f) => f.name.toLowerCase() === lower)
}

export function configFieldLabel(key: string, fields: readonly PluginConfigFieldResponse[] | undefined): string {
  const label = fieldFor(key, fields)?.label?.trim()
  return label || key
}

const MODE_SUFFIX: Record<ConfigHostMode, string> = { url: 'URL', host: 'host' }

export function hostLabel(token: string, fields?: readonly PluginConfigFieldResponse[]): string {
  if (token === '*') return 'Any external host'
  if (isConfigHostToken(token)) {
    const parsed = parseConfigHostToken(token)
    if (!parsed) return 'Addresses entered in a configuration field'
    return `Addresses entered in field “${configFieldLabel(parsed.key, fields)}” (${MODE_SUFFIX[parsed.mode]})`
  }
  return `Connects to ${token}`
}

export function hostAccessibleName(token: string, fields?: readonly PluginConfigFieldResponse[]): string {
  return isConfigHostToken(token) ? hostLabel(token, fields) : token
}

export function formatResolvedHost(host: string, port?: number | null): string {
  if (port == null) return host
  return host.includes(':') ? `[${host}]:${port}` : `${host}:${port}`
}

function isDigits(text: string): boolean {
  return /^\d+$/.test(text)
}

function parsePort(text: string): number | null {
  if (!isDigits(text)) return null
  const port = Number(text)
  return port >= 1 && port <= 65535 ? port : null
}

function isIPv4(text: string): boolean {
  const parts = text.split('.')
  return parts.length === 4 && parts.every((p) => /^(0|[1-9]\d{0,2})$/.test(p) && Number(p) <= 255)
}

function isIPv6(text: string): boolean {
  if (text.length === 0 || /[^0-9A-Fa-f:.]/.test(text)) return false
  const halves = text.split('::')
  if (halves.length > 2) return false
  const groupsOf = (part: string): string[] | null => (part === '' ? [] : part.split(':'))
  const head = groupsOf(halves[0])
  const tail = halves.length === 2 ? groupsOf(halves[1]) : []
  if (head === null || tail === null) return false
  const all = [...head, ...tail]
  let count = 0
  for (let i = 0; i < all.length; i++) {
    const group = all[i]
    const last = i === all.length - 1
    if (last && group.includes('.')) {
      if (!isIPv4(group)) return false
      count += 2
    } else if (/^[0-9A-Fa-f]{1,4}$/.test(group)) {
      count += 1
    } else {
      return false
    }
  }
  return halves.length === 2 ? count <= 7 : count === 8
}

function isAsciiHostText(name: string): boolean {
  return /^[\x21-\x7e]*$/.test(name)
}

function isDnsName(name: string): boolean {
  if (name.length === 0 || name.length > MAX_HOST_LENGTH) return false
  return name
    .split('.')
    .every((label) => label.length >= 1 && label.length <= 63 && /^[a-z0-9][a-z0-9_-]*$/.test(label) && !label.endsWith('-'))
}

function isHostName(name: string): boolean {
  if (name.length === 0) return false
  if (name.includes(':')) return isIPv6(name)
  if (!isAsciiHostText(name)) return false
  const ascii = name.toLowerCase()
  const labels = ascii.split('.')
  if (labels.every((label) => isDigits(label))) return isIPv4(ascii)
  if (labels.length <= 4 && labels.every((label) => /^(0x[0-9a-f]*|\d+)$/.test(label))) return false
  return isDnsName(ascii)
}

function hasControlCharacter(text: string): boolean {
  for (let i = 0; i < text.length; i++) {
    const code = text.codePointAt(i)!
    if (code < 0x20 || code === 0x7f) return true
  }
  return false
}

interface HostParts {
  name: string
  portText: string | null
}

function splitBracketedHost(text: string): HostParts | null {
  const close = text.indexOf(']')
  if (close < 0) return null
  const name = text.slice(1, close)
  const rest = text.slice(close + 1)
  if (rest.length === 0) return { name, portText: null }
  if (!rest.startsWith(':')) return null
  return { name, portText: rest.slice(1) }
}

function withoutUserInfo(authority: string): string | null {
  const at = authority.lastIndexOf('@')
  if (at < 0) return authority
  const userInfo = authority.slice(0, at)
  if (userInfo.includes('@') || hasControlCharacter(userInfo)) return null
  return authority.slice(at + 1)
}

function urlHostParts(authority: string): HostParts | null {
  if (authority.startsWith('[')) {
    const bracketed = splitBracketedHost(authority)
    if (bracketed === null || !bracketed.name.includes(':') || !isIPv6(bracketed.name)) return null
    return bracketed
  }
  let name = authority
  let portText: string | null = null
  const colon = authority.indexOf(':')
  if (colon >= 0) {
    name = authority.slice(0, colon)
    portText = authority.slice(colon + 1)
    if (portText.includes(':')) return null
  }
  if (name.endsWith('.')) name = name.slice(0, -1)
  return isHostName(name) ? { name, portText } : null
}

function isUrlValue(value: string): boolean {
  if (/[\s\\]/.test(value)) return false
  const match = /^([A-Za-z][A-Za-z0-9+.-]+):\/\/([^/?#]*)/.exec(value)
  if (!match) return false
  const scheme = match[1].toLowerCase()
  if (URL_REFUSED_SCHEMES.has(scheme)) return false

  const authority = withoutUserInfo(match[2])
  if (authority === null) return false
  const parts = urlHostParts(authority)
  if (parts === null) return false

  if (parts.portText !== null) return parsePort(parts.portText) !== null
  return URL_DEFAULT_PORT_SCHEMES.has(scheme)
}

function withoutTrailingDots(name: string): string {
  let end = name.length
  while (end > 0 && name[end - 1] === '.') end--
  return name.slice(0, end)
}

function hostValueParts(value: string): HostParts | null {
  if (value.startsWith('[')) {
    const bracketed = splitBracketedHost(value)
    return bracketed !== null && bracketed.name.includes(':') ? bracketed : null
  }
  let name = value
  let portText: string | null = null
  const colons = value.split(':').length - 1
  if (colons === 1) {
    const split = value.indexOf(':')
    name = value.slice(0, split)
    portText = value.slice(split + 1)
  }
  if (!name.includes(':')) name = withoutTrailingDots(name)
  return { name, portText }
}

function isHostValue(value: string): boolean {
  if (/[\s/@?#\\]/.test(value)) return false

  const parts = hostValueParts(value)
  if (parts === null) return false
  if (parts.portText !== null && parsePort(parts.portText) === null) return false
  return isHostName(parts.name)
}

export function isValidConfigHostValue(mode: ConfigHostMode, value: string): boolean {
  const trimmed = value.trim()
  if (trimmed.length === 0) return false
  return mode === 'url' ? isUrlValue(trimmed) : isHostValue(trimmed)
}

export function configHostModesByField(hostTokens: readonly string[] | undefined): Map<string, ConfigHostMode[]> {
  const modes = new Map<string, ConfigHostMode[]>()
  for (const token of hostTokens ?? []) {
    const parsed = parseConfigHostToken(token)
    if (!parsed) continue
    const key = parsed.key.toLowerCase()
    const existing = modes.get(key) ?? []
    if (!existing.includes(parsed.mode)) modes.set(key, [...existing, parsed.mode])
  }
  return modes
}

const MODE_ERROR: Record<ConfigHostMode, string> = {
  url: 'Enter an absolute URL with a host, for example http://192.168.1.20:8080/path.',
  host: 'Enter a host name or IP address, optionally with :port (an IPv6 address with a port goes in brackets).',
}

const PASSWORD_AT_HINT = 'Write @ in a user name or password as %40.'
const INTERNATIONAL_NAME_HINT = 'Write an international host name in its xn-- form.'

function modeError(mode: ConfigHostMode, value: string): string {
  const parts = [MODE_ERROR[mode]]
  if (mode === 'url' && value.split('@').length > 2) parts.push(PASSWORD_AT_HINT)
  if ([...value].some((c) => c.codePointAt(0)! > 0x7f)) parts.push(INTERNATIONAL_NAME_HINT)
  return parts.join(' ')
}

function isUnvalidatedValue(value: string): boolean {
  const trimmed = value.trim()
  return trimmed.length === 0 || value === MASK_SENTINEL || value.startsWith(SECRET_REFERENCE_PREFIX)
}

export function configHostFieldErrors(
  hostTokens: readonly string[] | undefined,
  config: Readonly<Record<string, string>>,
): Record<string, string> {
  const modes = configHostModesByField(hostTokens)
  const errors: Record<string, string> = {}
  if (modes.size === 0) return errors
  for (const [name, value] of Object.entries(config)) {
    const fieldModes = modes.get(name.toLowerCase())
    if (!fieldModes || typeof value !== 'string' || isUnvalidatedValue(value)) continue
    const failed = fieldModes.find((mode) => !isValidConfigHostValue(mode, value))
    if (failed) errors[name] = modeError(failed, value.trim())
  }
  return errors
}

export function invalidConfigFieldsOf(error: unknown): string[] {
  if (!error || typeof error !== 'object') return []
  const e = error as { errorCode?: unknown; data?: unknown }
  if (e.errorCode !== 'plugin_config_field_invalid' || !e.data || typeof e.data !== 'object') return []
  const fields = (e.data as { invalidFields?: unknown }).invalidFields
  return Array.isArray(fields) ? fields.filter((f): f is string => typeof f === 'string') : []
}

function configValue(config: Readonly<Record<string, string>>, field: string): string | undefined {
  const lower = field.toLowerCase()
  const key = Object.keys(config).find((k) => k.toLowerCase() === lower)
  return key === undefined ? undefined : config[key]
}

export function serverRefusedFields(
  error: unknown,
  submitted: Readonly<Record<string, string>> | null | undefined,
  current: Readonly<Record<string, string>>,
): string[] {
  return invalidConfigFieldsOf(error).filter(
    (name) => !submitted || configValue(current, name) === configValue(submitted, name),
  )
}

function hostList(value: string | null | undefined): string[] {
  return (value ?? '')
    .split(',')
    .map((h) => h.trim())
    .filter((h) => h.length > 0)
}

export function hostEntryText(host: string, fields?: readonly PluginConfigFieldResponse[]): string {
  return host === '*' || isConfigHostToken(host) ? hostLabel(host, fields) : host
}

export function hostsAnomalyText(value: string, fields?: readonly PluginConfigFieldResponse[]): string {
  return hostList(value)
    .map((h) => hostEntryText(h, fields))
    .join(', ')
}

export function addedHosts(previous: string | null | undefined, candidate: string | null | undefined): string[] {
  const before = new Set(hostList(previous).map((h) => h.toLowerCase()))
  const added: string[] = []
  for (const host of hostList(candidate)) {
    const key = host.toLowerCase()
    if (before.has(key)) continue
    before.add(key)
    added.push(host)
  }
  return added
}
