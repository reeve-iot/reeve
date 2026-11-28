import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import LightbulbOutlinedIcon from '@mui/icons-material/LightbulbOutlined'
import FlashOffOutlinedIcon from '@mui/icons-material/FlashOffOutlined'
import BlindsOutlinedIcon from '@mui/icons-material/BlindsOutlined'
import LocalFireDepartmentOutlinedIcon from '@mui/icons-material/LocalFireDepartmentOutlined'
import PlayCircleOutlineOutlinedIcon from '@mui/icons-material/PlayCircleOutlineOutlined'
import type { ReactNode } from 'react'
import type { RoomQuickAction } from './roomQuickActions'
import type { RoomSceneRef } from './roomScenes'

const ACTION_ICON: Record<RoomQuickAction['id'], ReactNode> = {
  'lights-off': <FlashOffOutlinedIcon fontSize="small" />,
  'lights-on': <LightbulbOutlinedIcon fontSize="small" />,
  'covers-open': <BlindsOutlinedIcon fontSize="small" />,
  'covers-close': <BlindsOutlinedIcon fontSize="small" />,
  'boost-heat': <LocalFireDepartmentOutlinedIcon fontSize="small" />,
}

interface RoomQuickActionsProps {
  actions: RoomQuickAction[]
  scenes: RoomSceneRef[]
  onRunAction: (action: RoomQuickAction) => void
  onActivateScene: (scene: RoomSceneRef) => void
  disabled?: boolean
}

export function RoomQuickActions({ actions, scenes, onRunAction, onActivateScene, disabled }: RoomQuickActionsProps) {
  if (actions.length === 0 && scenes.length === 0) return null
  return (
    <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 1 }}>
      {actions.map((action) => (
        <Button
          key={action.id}
          size="small"
          variant="outlined"
          startIcon={ACTION_ICON[action.id]}
          onClick={() => onRunAction(action)}
          disabled={disabled}
        >
          {action.label}
        </Button>
      ))}
      {scenes.map((scene) => (
        <Button
          key={scene.id}
          size="small"
          variant="outlined"
          color="secondary"
          startIcon={<PlayCircleOutlineOutlinedIcon fontSize="small" />}
          onClick={() => onActivateScene(scene)}
          disabled={disabled}
        >
          {scene.name}
        </Button>
      ))}
    </Box>
  )
}
