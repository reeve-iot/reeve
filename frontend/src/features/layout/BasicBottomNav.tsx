import type { Ref } from 'react'
import { Link as RouterLink } from 'react-router-dom'
import Box from '@mui/material/Box'
import ButtonBase from '@mui/material/ButtonBase'
import Typography from '@mui/material/Typography'
import MoreHorizIcon from '@mui/icons-material/MoreHoriz'
import { BOTTOM_NAV_SPACE } from './bottomNavSpace'
import type { NavigationItem } from './pluginNav'

interface BasicBottomNavProps {
  items: readonly NavigationItem[]
  isActive: (item: NavigationItem) => boolean
  onMore: () => void
  moreExpanded: boolean
  moreRef?: Ref<HTMLButtonElement>
}

const entrySx = {
  display: 'flex',
  flexDirection: 'column',
  alignItems: 'center',
  justifyContent: 'center',
  gap: 0.5,
  minHeight: 44,
  minWidth: 0,
  textDecoration: 'none',
  color: 'text.secondary',
  '&[data-active="true"]': { color: 'primary.main' },
  '&.Mui-focusVisible': { outline: '2px solid', outlineColor: 'primary.main', outlineOffset: -2 },
  '& .MuiSvgIcon-root': { fontSize: 22 },
} as const

export function BasicBottomNav({ items, isActive, onMore, moreExpanded, moreRef }: BasicBottomNavProps) {
  const moreActive = moreExpanded || !items.some(isActive)
  return (
    <Box
      component="nav"
      aria-label="Quick navigation"
      data-testid="basic-bottom-nav"
      sx={{
        position: 'fixed',
        left: 0,
        right: 0,
        bottom: 0,
        zIndex: (theme) => theme.zIndex.appBar,
        display: 'grid',
        gridTemplateColumns: `repeat(${items.length + 1}, minmax(0, 1fr))`,
        boxSizing: 'border-box',
        height: BOTTOM_NAV_SPACE,
        px: 0.5,
        pb: 'env(safe-area-inset-bottom, 0px)',
        bgcolor: 'background.paper',
        borderTop: '1px solid',
        borderColor: 'divider',
      }}
    >
      {items.map((item) => {
        const active = isActive(item)
        const shownActive = active && !moreExpanded
        return (
          <ButtonBase
            key={item.to}
            component={RouterLink}
            to={item.to}
            aria-current={active ? 'page' : undefined}
            data-active={shownActive}
            sx={entrySx}
          >
            {item.icon}
            <Typography variant="caption" sx={{ fontWeight: shownActive ? 700 : 500, lineHeight: 1.1 }} noWrap>
              {item.label}
            </Typography>
          </ButtonBase>
        )
      })}
      <ButtonBase
        ref={moreRef}
        onClick={onMore}
        aria-expanded={moreExpanded}
        aria-controls="mobile-nav-drawer"
        data-active={moreActive}
        sx={entrySx}
      >
        <MoreHorizIcon />
        <Typography variant="caption" sx={{ fontWeight: moreActive ? 700 : 500, lineHeight: 1.1 }} noWrap>
          More
        </Typography>
      </ButtonBase>
    </Box>
  )
}
