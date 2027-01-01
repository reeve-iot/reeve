import type { Action, ResultOf } from './actions'
import type { AnswerOf, Question } from './questions'
import type { Ref, ViewOf } from './refs'

export type Snapshot<T> =
  | { status: 'loading' }
  | { status: 'ready'; value: T; stale: boolean }
  | { status: 'missing' }
  | { status: 'failed'; message: string }

export type Stop = () => void

export type LogLevel = 'debug' | 'info' | 'warn' | 'error'

export interface WidgetHost {
  watch<R extends Ref>(ref: R, listener: (snapshot: Snapshot<ViewOf<R>>) => void): Stop
  query<Q extends Question>(question: Q): Promise<AnswerOf<Q>>
  act<A extends Action>(action: A): Promise<ResultOf<A>>
  log(level: LogLevel, message: string): void
}

export interface WidgetSdk<C> extends WidgetHost {
  config: C
}
