import { createContext, useContext } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { widgetHostFor, type ServedHost } from '../host/widgetHost'

export const WidgetHostContext = createContext<ServedHost | null>(null)

export function useWidgetHost(): ServedHost {
  const provided = useContext(WidgetHostContext)
  const client = useQueryClient()
  return provided ?? widgetHostFor(client)
}
