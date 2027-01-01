import type { Action } from '../contract/actions'
import type { DeviceRef, DeviceView, HistoryQuestion, LogLevel, Snapshot } from '../contract/frame'

export type FrameSdkVersion = 1 | 2

export type FrameTheme = 'light' | 'dark'

export type FrameCapability = 'realtime' | 'action-execute' | 'history-query'

export type FrameAction = Extract<Action, { kind: 'deviceCommand'; form: 'byValue' }>

export type { HistoryQuestion }

export interface HelloMessage {
  type: 'reeve:hello'
}

export type WelcomeMessage =
  | { type: 'reeve:welcome'; sdk: 1; config: Record<string, unknown> }
  | { type: 'reeve:welcome'; sdk: 2; config: Record<string, unknown>; theme: FrameTheme }

export type FrameMessage =
  | { type: 'watch'; n: number; ref: DeviceRef; key?: string }
  | { type: 'stop'; n: number }
  | { type: 'act'; n: number; action: FrameAction }
  | { type: 'query'; n: number; question: HistoryQuestion }
  | { type: 'log'; level: LogLevel; message?: unknown }
  | { type: 'height'; height: number }

export type HostAnswer =
  | { type: 'snapshot'; n: number; snapshot: Snapshot<DeviceView> }
  | { type: 'value'; n: number; value: unknown }
  | { type: 'result'; n: number; result: unknown }
  | { type: 'error'; n: number; message: string }

export type HostMessage = HostAnswer | { type: 'theme'; theme: FrameTheme }
