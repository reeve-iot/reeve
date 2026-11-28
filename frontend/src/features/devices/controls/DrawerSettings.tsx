import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import Accordion from '@mui/material/Accordion'
import AccordionDetails from '@mui/material/AccordionDetails'
import AccordionSummary from '@mui/material/AccordionSummary'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import type { ReactNode } from 'react'
import { createPortal } from 'react-dom'

import { useDrawerPresentation } from './drawerPresentation'

interface DrawerSettingsProps {
  count: number
  children: ReactNode
}

export function DrawerSettings({ count, children }: DrawerSettingsProps) {
  const drawer = useDrawerPresentation()
  if (drawer === null) return <>{children}</>
  if (count === 0 || drawer.settingsTarget === null) return null
  return createPortal(
    <Accordion variant="outlined" disableGutters data-testid="basic-drawer-settings">
      <AccordionSummary expandIcon={<ExpandMoreIcon />}>
        <Typography variant="subtitle2" component="span" sx={{ fontWeight: 600 }}>
          {`Settings · ${count}`}
        </Typography>
      </AccordionSummary>
      <AccordionDetails>
        <Stack spacing={1.5}>{children}</Stack>
      </AccordionDetails>
    </Accordion>,
    drawer.settingsTarget,
  )
}
