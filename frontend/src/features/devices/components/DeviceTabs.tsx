import type { ReactNode } from 'react'
import { useSearchParams } from 'react-router-dom'
import Box from '@mui/material/Box'
import Tab from '@mui/material/Tab'
import Tabs from '@mui/material/Tabs'

export interface DeviceTabSpec {
  id: string
  label: string
  content: ReactNode
}

export function DeviceTabs({ tabs }: { tabs: readonly DeviceTabSpec[] }) {
  const [params, setParams] = useSearchParams()
  const requested = params.get('tab')
  const active = tabs.find((tab) => tab.id === requested)?.id ?? tabs[0].id
  const hasBar = tabs.length > 1

  const select = (id: string) =>
    setParams(
      (current) => {
        const next = new URLSearchParams(current)
        if (id === tabs[0].id) next.delete('tab')
        else next.set('tab', id)
        return next
      },
      { replace: true },
    )

  return (
    <Box>
      {hasBar && (
        <Tabs
          value={active}
          onChange={(_event, id: string) => select(id)}
          aria-label="Device sections"
          variant="scrollable"
          scrollButtons="auto"
          allowScrollButtonsMobile
          sx={{ mb: 3, borderBottom: 1, borderColor: 'divider' }}
        >
          {tabs.map((tab) => (
            <Tab
              key={tab.id}
              value={tab.id}
              label={tab.label}
              id={`device-tab-${tab.id}`}
              aria-controls={`device-panel-${tab.id}`}
            />
          ))}
        </Tabs>
      )}
      {tabs.map((tab) => (
        <Box
          key={tab.id}
          role={hasBar ? 'tabpanel' : undefined}
          id={`device-panel-${tab.id}`}
          aria-labelledby={hasBar ? `device-tab-${tab.id}` : undefined}
          tabIndex={hasBar ? 0 : undefined}
          hidden={tab.id !== active}
        >
          {tab.content}
        </Box>
      ))}
    </Box>
  )
}
