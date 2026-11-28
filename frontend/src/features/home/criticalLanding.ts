import { useEffect, useState } from 'react'
import { useLocation } from 'react-router-dom'

const KEY = 'reeve.criticalLandingDone'

export function criticalLandingDone(): boolean {
  try {
    return window.sessionStorage.getItem(KEY) === '1'
  } catch {
    return true
  }
}

export function markCriticalLandingDone(): void {
  try {
    window.sessionStorage.setItem(KEY, '1')
  } catch {
  }
}

export function resetCriticalLanding(): void {
  try {
    window.sessionStorage.removeItem(KEY)
  } catch {
  }
}

export function useDeepLinkConsumesCriticalLanding(landingPath: string): void {
  const { pathname } = useLocation()
  const [firstPath] = useState(pathname)
  useEffect(() => {
    if (firstPath !== landingPath) markCriticalLandingDone()
  }, [firstPath, landingPath])
}
