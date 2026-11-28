import { useState } from 'react'
import type { ReactNode } from 'react'
import { Link as RouterLink } from 'react-router-dom'
import Box from '@mui/material/Box'
import Breadcrumbs from '@mui/material/Breadcrumbs'
import IconButton from '@mui/material/IconButton'
import Link from '@mui/material/Link'
import Menu from '@mui/material/Menu'
import Typography from '@mui/material/Typography'
import MoreHorizIcon from '@mui/icons-material/MoreHoriz'
import { PageHeader } from '../../../components/PageHeader'
import { getSourceHealthTone } from '../../ui/statusTone'
import { StatusDot } from './StatusDot'

interface DeviceHeaderProps {
  listLabel: string
  listTo: string
  title: string
  icon: ReactNode
  status: string
  details: readonly string[]
  titleAction?: ReactNode
  note?: ReactNode
  actions?: ReactNode
  menu?: (close: () => void) => ReactNode
}

export function DeviceHeader({ listLabel, listTo, title, icon, status, details, titleAction, note, actions, menu }: DeviceHeaderProps) {
  const [anchor, setAnchor] = useState<HTMLElement | null>(null)
  const close = () => setAnchor(null)

  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 1.5 }}>
      <Breadcrumbs aria-label="Breadcrumb">
        <Link component={RouterLink} to={listTo} underline="hover" color="inherit" variant="body2">
          {listLabel}
        </Link>
        <Typography variant="body2" color="textPrimary" noWrap sx={{ maxWidth: '16rem' }}>{title}</Typography>
      </Breadcrumbs>
      <PageHeader
        title={title}
        leading={icon}
        titleAction={titleAction}
        subtitle={
          <Box component="span" sx={{ display: 'flex', alignItems: 'flex-start', gap: 1, minWidth: 0 }}>
            <Box component="span" sx={{ display: 'flex', mt: '5px' }}>
              <StatusDot tone={getSourceHealthTone(status)} />
            </Box>
            <Box component="span" sx={{ minWidth: 0, overflowWrap: 'anywhere' }}>
              {[status, ...details].join(' · ')}
            </Box>
          </Box>
        }
        primaryAction={
          <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
            {actions}
            {menu && (
              <>
                <IconButton
                  aria-label="More actions"
                  aria-haspopup="menu"
                  aria-expanded={anchor !== null}
                  onClick={(event) => setAnchor(event.currentTarget)}
                  sx={{ border: 1, borderColor: 'divider', borderRadius: 1 }}
                >
                  <MoreHorizIcon />
                </IconButton>
                <Menu anchorEl={anchor} open={anchor !== null} onClose={close}>
                  {menu(close)}
                </Menu>
              </>
            )}
          </Box>
        }
      />
      {note && (
        <Typography variant="caption" color="textSecondary" component="p" sx={{ m: 0 }}>
          {note}
        </Typography>
      )}
    </Box>
  )
}
