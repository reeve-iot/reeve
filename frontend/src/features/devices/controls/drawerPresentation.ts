import { createContext, useContext } from 'react'

export interface DrawerPresentation {
  settingsTarget: HTMLElement | null
}

export const DrawerPresentationContext = createContext<DrawerPresentation | null>(null)

export function useDrawerPresentation(): DrawerPresentation | null {
  return useContext(DrawerPresentationContext)
}
