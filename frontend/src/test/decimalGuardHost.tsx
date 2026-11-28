import type { ReactNode } from 'react'
import { DecimalGuardContext, useDecimalGuard } from '../lib/decimalGuard'

export function DecimalGuardHost({ children }: { children: ReactNode }) {
  const guard = useDecimalGuard()
  return <DecimalGuardContext value={guard.registry}>{children}</DecimalGuardContext>
}
