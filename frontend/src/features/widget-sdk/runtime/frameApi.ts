import type { Action, ResultOf } from '../contract/actions'
import type { AnswerOf, Question } from '../contract/questions'
import type { DeviceRef, Ref, ViewOf } from '../contract/refs'
import type { LogLevel, Snapshot, Stop } from '../contract/sdk'
import type { FrameAction, HistoryQuestion } from '../frame/messages'
import { logLine, type Connection } from './connect'

export interface FrameSdk {
  config: Record<string, unknown>
  watch: <R extends Ref>(ref: R, listener: (snapshot: Snapshot<ViewOf<R, 'frame'>>) => void) => Stop
  query: <Q extends Question>(question: Q) => Promise<AnswerOf<Q>>
  act: <A extends Action>(action: A) => Promise<ResultOf<A>>
  log: (level: LogLevel, message: string) => void
}

function asError(reason: string): never {
  throw new Error(reason)
}

function frameSdk(connection: Connection): FrameSdk {
  return {
    config: connection.config,
    watch: <R extends Ref>(ref: R, listener: (snapshot: Snapshot<ViewOf<R, 'frame'>>) => void) =>
      connection.watch(
        (n) => ({ type: 'watch', n, ref: ref as DeviceRef }),
        (answer) => {
          if (answer.type === 'snapshot') listener(answer.snapshot as Snapshot<ViewOf<R, 'frame'>>)
          else if (answer.type === 'error') listener({ status: 'failed', message: answer.message })
        },
      ),
    query: <Q extends Question>(question: Q) =>
      connection
        .ask((n) => ({ type: 'query', n, question: question as HistoryQuestion }))
        .then((result) => result as AnswerOf<Q>, asError),
    act: <A extends Action>(action: A) =>
      connection
        .ask((n) => ({ type: 'act', n, action: action as FrameAction }))
        .then((result) => result as ResultOf<A>, asError),
    log: (level, message) => logLine(connection, level, message),
  }
}

export function frameApi(connection: Promise<Connection>) {
  return {
    connect: (): Promise<FrameSdk> =>
      connection.then((opened) =>
        opened.sdk === 2 ? frameSdk(opened) : asError('Declare "sdk": 2 in the manifest'),
      ),
  }
}
