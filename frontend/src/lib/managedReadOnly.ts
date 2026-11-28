import { createContext, useContext } from 'react'

export const ManagedReadOnlyContext = createContext(false)

export function useManagedReadOnly(): boolean {
  return useContext(ManagedReadOnlyContext)
}
