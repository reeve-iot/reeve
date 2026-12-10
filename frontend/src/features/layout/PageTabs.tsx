import { useMemo } from 'react'
import { useLocation, useNavigate } from 'react-router-dom'
import Box from '@mui/material/Box'
import Tab from '@mui/material/Tab'
import Tabs from '@mui/material/Tabs'
import { useAuthStore } from '../auth/authStore'

export interface PageTabDescriptor {
  label: string
  to: string
  matchPaths?: string[]
  requiredPermissions?: string[]
}

interface PageTabsProps {
  tabs: PageTabDescriptor[]
  ariaLabel?: string
}

const EMPTY_PERMISSIONS: readonly string[] = []

export function PageTabs({ tabs, ariaLabel = 'Page sections' }: PageTabsProps) {
  const location = useLocation()
  const navigate = useNavigate()
  const permissions = useAuthStore((s) => s.user?.permissions ?? EMPTY_PERMISSIONS)

  const visibleTabs = useMemo(
    () => tabs.filter((t) =>
      !t.requiredPermissions
      || t.requiredPermissions.length === 0
      || t.requiredPermissions.some((p) => permissions.includes(p))),
    [tabs, permissions],
  )

  const activeIndex = useMemo(() => {
    const matchScore = (tab: PageTabDescriptor): number => {
      const candidates = tab.matchPaths ?? [tab.to]
      let best = -1
      for (const path of candidates) {
        if (location.pathname === path || location.pathname.startsWith(`${path}/`)) {
          if (path.length > best) best = path.length
        }
      }
      return best
    }

    let bestIndex = -1
    let bestScore = -1
    visibleTabs.forEach((tab, idx) => {
      const score = matchScore(tab)
      if (score > bestScore) {
        bestScore = score
        bestIndex = idx
      }
    })
    return bestIndex === -1 ? 0 : bestIndex
  }, [visibleTabs, location.pathname])

  if (visibleTabs.length <= 1) return null

  return (
    <Box sx={{ borderBottom: 1, borderColor: 'divider', mb: 2 }}>
      <Tabs
        value={activeIndex}
        aria-label={ariaLabel}
        variant="scrollable"
        scrollButtons="auto"
      >
        {visibleTabs.map((tab) => (
          <Tab
            key={tab.to}
            label={tab.label}
            onClick={() => {
              if (location.pathname !== tab.to) void navigate(tab.to)
            }}
          />
        ))}
      </Tabs>
    </Box>
  )
}
