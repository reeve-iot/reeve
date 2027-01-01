import type { ChangeKind } from '../contracts/generated/ops'

export type ChangeMark = ChangeKind | { readonly kind: ChangeKind; readonly id: string }

const CHANGED_BY = Symbol('changedBy')

type Declared = { readonly [CHANGED_BY]?: readonly ChangeMark[] }

export function changedBy<TKey extends readonly unknown[]>(key: TKey, ...marks: ChangeMark[]): TKey {
  return Object.defineProperty(key, CHANGED_BY, { value: marks })
}

export function marksOf(key: readonly unknown[]): readonly ChangeMark[] {
  return (key as Declared)[CHANGED_BY] ?? []
}
