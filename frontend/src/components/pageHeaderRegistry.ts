import { createContext } from 'react'

export const PageHeaderRegistryContext = createContext<() => () => void>(() => () => undefined)
