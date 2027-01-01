export type Stop = () => void
export type LogLevel = 'debug' | 'info' | 'warn' | 'error'
export type Snapshot<T> =
  | { status: 'loading' } | { status: 'ready'; value: T; stale: boolean }
  | { status: 'missing' } | { status: 'failed'; message: string }

export interface DeviceRef { kind: 'device'; id: string }
export interface DeviceColor { red: number; green: number; blue: number }
export type DeviceValue = boolean | number | string | DeviceColor
export type CommandValue = DeviceValue | readonly string[]
export type CapabilityKind = 'Toggle' | 'Number' | 'Enum' | 'OpenEnum' | 'Text' | 'Color' | 'TokenSet' | 'Channel'
export interface DeviceChannel { number: number; label: string; controllable: boolean }

export interface DeviceCapability {
  key: string; kind: CapabilityKind; label: string; controllable: boolean
  isCritical: boolean
  unit?: string | null; min?: number | null; max?: number | null; step?: number | null
  allowedTokens?: readonly string[] | null
  channels?: readonly DeviceChannel[] | null
}

export interface DeviceView {
  id: string; name: string; roomId: string | null; roomName: string | null
  type: string
  availability: 'Online' | 'Offline' | 'Unknown'
  silent: boolean
  canControl: boolean
  capabilities: readonly DeviceCapability[]
  values: Readonly<Record<string, DeviceValue | undefined>>
}

export interface DeviceCommand {
  kind: 'deviceCommand'; deviceId: string; values: Readonly<Record<string, CommandValue>>
}
export interface HistoryQuestion {
  kind: 'history'; deviceId: string; key?: string
  range?: { fromUtc?: string; toUtc?: string; limit?: number }
}
export interface HistorySample {
  recordedAtUtc: string; metricName: string; unit: string | null
  numericValue: number | null; textValue: string | null; boolValue: boolean | null
}
export interface HistoryEvent {
  occurredAtUtc: string; stateProperty: string; previousValue: string | null; newValue: string | null
}
export interface HistoryAnswer {
  fromUtc: string; toUtc: string; telemetry: readonly HistorySample[]; stateEvents: readonly HistoryEvent[]
}

export interface ReeveWidget<Config = Record<string, unknown>> {
  readonly config: Config
  watch(ref: DeviceRef, listener: (snapshot: Snapshot<DeviceView>) => void): Stop
  query(question: HistoryQuestion): Promise<HistoryAnswer>
  act(action: DeviceCommand): Promise<void>
  log(level: LogLevel, message: string): void
}
export interface Reeve {
  connect<Config = Record<string, unknown>>(): Promise<ReeveWidget<Config>>
}
declare global {
  interface Window { reeve?: Reeve }
}
