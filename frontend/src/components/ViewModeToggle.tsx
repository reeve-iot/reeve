import HomeOutlined from '@mui/icons-material/HomeOutlined'
import TuneOutlined from '@mui/icons-material/TuneOutlined'
import ToggleButton from '@mui/material/ToggleButton'
import ToggleButtonGroup from '@mui/material/ToggleButtonGroup'
import Tooltip from '@mui/material/Tooltip'
import useMediaQuery from '@mui/material/useMediaQuery'
import type { ReactNode } from 'react'
import { useLocation, useNavigate } from 'react-router-dom'

import { BASIC_FALLBACK_PATH, isBasicHiddenRoute } from '../features/layout/basicRouteGuard'
import type { NavigationGroup, NavigationItem } from '../features/layout/pluginNav'
import { runModeSwitchGuards } from '../features/viewMode/modeSwitchGuard'
import { useViewMode } from '../features/viewMode/useViewMode'
import type { ViewMode } from '../features/viewMode/viewMode'

export interface ViewModeToggleProps {
  navGroups: readonly NavigationGroup[]
  dashboardItem: NavigationItem
  compact?: boolean
}

const segmentSx = {
  color: 'inherit',
  borderColor: 'divider',
  '&.Mui-selected': {
    bgcolor: 'secondary.main',
    color: 'secondary.contrastText',
    '&:hover': { bgcolor: 'secondary.dark' },
  },
  '@media (hover: hover)': {
    '&:not(.Mui-selected):hover::before': {
      content: '""',
      position: 'absolute',
      inset: 0,
      bgcolor: 'currentColor',
      opacity: 0.12,
      borderRadius: 'inherit',
      pointerEvents: 'none',
    },
  },
} as const

const ICON_ONLY_QUERY = '(max-width:399.95px)'
const TOUCH_TARGET = 40

interface SegmentProps {
  value: ViewMode
  label: string
  words: string
  icon: ReactNode
  compact: boolean
  iconOnly: boolean
}

function Segment({ label, words, icon, compact, iconOnly, ...groupProps }: SegmentProps) {
  const sx = compact
    ? { ...segmentSx, px: iconOnly ? 1 : 1.25, minHeight: TOUCH_TARGET, minWidth: iconOnly ? TOUCH_TARGET : undefined, whiteSpace: 'nowrap' }
    : segmentSx
  const button = (
    <ToggleButton {...groupProps} aria-label={label} sx={sx}>
      {iconOnly ? icon : words}
    </ToggleButton>
  )
  return iconOnly ? <Tooltip title={label}>{button}</Tooltip> : button
}

export function ViewModeToggle({ navGroups, dashboardItem, compact = false }: ViewModeToggleProps) {
  const { mode, canUseAdvanced, setMode } = useViewMode({ navGroups, dashboardItem })
  const navigate = useNavigate()
  const location = useLocation()
  const iconOnly = useMediaQuery(ICON_ONLY_QUERY, { noSsr: true }) && compact

  if (!canUseAdvanced) return null

  const handleChange = (_event: React.MouseEvent<HTMLElement>, next: ViewMode | null) => {
    if (!next) return
    void (async () => {
      if (!(await runModeSwitchGuards(next))) return
      void setMode(next)
      if (next === 'basic' && isBasicHiddenRoute(location.pathname, navGroups)) {
        void navigate(BASIC_FALLBACK_PATH, { replace: true })
      }
    })()
  }

  return (
    <ToggleButtonGroup
      size="small"
      exclusive
      fullWidth={!compact}
      value={mode}
      onChange={handleChange}
      aria-label="View mode"
    >
      <Segment
        value="basic"
        label="Basic view"
        words="Basic"
        icon={<HomeOutlined fontSize="small" />}
        compact={compact}
        iconOnly={iconOnly}
      />
      <Segment
        value="advanced"
        label="Advanced view"
        words="Advanced"
        icon={<TuneOutlined fontSize="small" />}
        compact={compact}
        iconOnly={iconOnly}
      />
    </ToggleButtonGroup>
  )
}
