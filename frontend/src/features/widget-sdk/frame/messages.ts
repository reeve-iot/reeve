import type { Action } from '../contract/actions'
import type { Question } from '../contract/questions'
import type { DeviceView } from '../contract/refs'
import type { LogLevel, Snapshot } from '../contract/sdk'

export type FrameSdkVersion = 1 | 2

export type FrameCapability = 'realtime' | 'action-execute' | 'history-query'

export type FrameAction = Extract<Action, { kind: 'deviceCommand'; form: 'byValue' }>

export type HistoryQuestion = Extract<Question, { kind: 'history' }>

export interface HelloMessage {
  type: 'reeve:hello'
}

export interface WelcomeMessage {
  type: 'reeve:welcome'
  sdk: FrameSdkVersion
  config: Record<string, unknown>
}

export type FrameMessage =
  | { type: 'watch'; n: number; ref: { kind: 'device'; id: string }; key?: string }
  | { type: 'stop'; n: number }
  | { type: 'act'; n: number; action: FrameAction }
  | { type: 'query'; n: number; question: HistoryQuestion }
  | { type: 'log'; level: LogLevel; message?: unknown }
  | { type: 'height'; height: number }

export type HostMessage =
  | { type: 'snapshot'; n: number; snapshot: Snapshot<DeviceView> }
  | { type: 'value'; n: number; value: unknown }
  | { type: 'result'; n: number; result: unknown }
  | { type: 'error'; n: number; message: string }
