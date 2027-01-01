import type { Action, ResultOf } from './actions'
import type { AnswerOf, Question } from './questions'
import type { LogLevel, Snapshot, Stop } from './frame'
import type { Ref, ViewOf } from './refs'

export type { LogLevel, Snapshot, Stop }

export interface WidgetHost {
  watch<R extends Ref>(ref: R, listener: (snapshot: Snapshot<ViewOf<R>>) => void): Stop
  query<Q extends Question>(question: Q): Promise<AnswerOf<Q>>
  act<A extends Action>(action: A): Promise<ResultOf<A>>
  log(level: LogLevel, message: string): void
}

export interface WidgetSdk<C> extends WidgetHost {
  config: C
}
