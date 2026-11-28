import { createContext, useContext, useEffect, useId, useMemo, useState } from 'react'

export interface DecimalGuardRegistry {
  report(fieldId: string, invalid: boolean): void
}

export const DecimalGuardContext = createContext<DecimalGuardRegistry | null>(null)

export function useDecimalGuard(): { blocked: boolean; registry: DecimalGuardRegistry } {
  const [invalid, setInvalid] = useState<ReadonlySet<string>>(() => new Set())
  const registry = useMemo<DecimalGuardRegistry>(
    () => ({
      report(fieldId, bad) {
        setInvalid((current) => {
          if (current.has(fieldId) === bad) return current
          const next = new Set(current)
          if (bad) next.add(fieldId)
          else next.delete(fieldId)
          return next
        })
      },
    }),
    [],
  )
  return { blocked: invalid.size > 0, registry }
}

export function useReportDecimalProblem(invalid: boolean): void {
  const registry = useContext(DecimalGuardContext)
  if (registry === null) {
    throw new Error('A DecimalField must sit inside a DecimalGuardContext whose form disables saving while blocked')
  }
  const fieldId = useId()
  useEffect(() => {
    registry.report(fieldId, invalid)
  }, [registry, fieldId, invalid])
  useEffect(() => () => registry.report(fieldId, false), [registry, fieldId])
}
