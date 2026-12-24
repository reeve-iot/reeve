import { useState } from 'react'
import {
  Box, Collapse, List, ListItem, ListItemButton, ListItemIcon, ListItemText, Paper, TextField, Tooltip, Typography,
} from '@mui/material'
import ExpandLessIcon from '@mui/icons-material/ExpandLess'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import LockIcon from '@mui/icons-material/Lock'
import WidgetsIcon from '@mui/icons-material/Widgets'
import { WORKFLOW_INPUT_BLOCK_TYPE_ID, WORKFLOW_OUTPUT_BLOCK_TYPE_ID } from '@reeve-iot/workflow-core'
import type { BlockTypeDescriptor } from '@reeve-iot/workflow-core'
import { BLOCK_DRAG_MIME } from '@reeve-iot/workflow-mui'
import { useWorkflowEditorStore } from '../store/workflowEditorStore'
import { hasPermission, useAuthStore, useIsCapabilityOn } from '../../../auth/authStore'
import { isScriptBlockId, SCRIPTING_SWITCHED_OFF_TOOLTIP } from '../../scriptingSwitch'

const SCRIPTING_PERMISSION = 'workflows.scripting'
const SCRIPTING_TOOLTIP =
  'This block requires the Scripting permission (workflows.scripting). Contact an administrator to have it granted.'
const EMPTY_PERMISSIONS: string[] = []

const UNCATEGORISED = 'Other'

function matchingGroups(blockTypes: readonly BlockTypeDescriptor[], search: string): [string, BlockTypeDescriptor[]][] {
  const groups = new Map<string, BlockTypeDescriptor[]>()
  for (const blockType of blockTypes) {
    if (blockType.blockTypeId === WORKFLOW_INPUT_BLOCK_TYPE_ID || blockType.blockTypeId === WORKFLOW_OUTPUT_BLOCK_TYPE_ID) continue
    const category = blockType.category ?? UNCATEGORISED
    const matches = [blockType.displayName, blockType.description ?? '', category].some((text) => text.toLowerCase().includes(search))
    if (matches) groups.set(category, [...(groups.get(category) ?? []), blockType])
  }
  return [...groups]
}

function PaletteBlock({ blockType, lockReason }: { blockType: BlockTypeDescriptor; lockReason: string | null }) {
  const setPaletteDragActive = useWorkflowEditorStore((s) => s.setPaletteDragActive)
  const requestQuickAddBlock = useWorkflowEditorStore((s) => s.requestQuickAddBlock)
  const locked = lockReason !== null
  return (
    <Tooltip title={lockReason ?? ''} placement="right" arrow>
      <span>
        <ListItem
          data-testid={`workflow-block-${blockType.blockTypeId}`}
          sx={{
            pl: 4,
            cursor: locked ? 'not-allowed' : 'grab',
            opacity: locked ? 0.5 : 1,
            '&:hover': { bgcolor: locked ? undefined : 'action.hover' },
          }}
          draggable={!locked}
          onDragStart={(event) => {
            if (locked) {
              event.preventDefault()
              return
            }
            event.dataTransfer.setData(BLOCK_DRAG_MIME, blockType.blockTypeId)
            event.dataTransfer.effectAllowed = 'move'
            setPaletteDragActive(true)
          }}
          onDragEnd={() => { setPaletteDragActive(false) }}
          onClick={() => { if (!locked) requestQuickAddBlock(blockType.blockTypeId) }}
        >
          <ListItemText
            primary={(
              <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.5 }}>
                {blockType.displayName}
                {locked && <LockIcon sx={{ fontSize: 12, color: 'text.disabled' }} />}
              </Box>
            )}
            secondary={blockType.description}
            slotProps={{ primary: { variant: 'body2', sx: { fontWeight: 'bold' } }, secondary: { variant: 'caption' } }}
          />
        </ListItem>
      </span>
    </Tooltip>
  )
}

export const BlockPalette = () => {
  const permissions = useAuthStore((state) => state.user?.permissions ?? EMPTY_PERMISSIONS)
  const canUseScripting = hasPermission(SCRIPTING_PERMISSION, permissions)
  const scriptingSwitchedOn = useIsCapabilityOn('cSharpScripting')
  const blockTypes = useWorkflowEditorStore((s) => s.blockTypes)
  const [openCategories, setOpenCategories] = useState<Record<string, boolean>>({})
  const [searchTerm, setSearchTerm] = useState('')
  const search = searchTerm.trim().toLowerCase()
  const isSearching = search !== ''
  const groups = matchingGroups(blockTypes, search)

  const lockReasonOf = (blockType: BlockTypeDescriptor): string | null => {
    if (!isScriptBlockId(blockType.blockTypeId)) return null
    if (!scriptingSwitchedOn) return SCRIPTING_SWITCHED_OFF_TOOLTIP
    return canUseScripting ? null : SCRIPTING_TOOLTIP
  }

  return (
    <Paper elevation={2} sx={{ width: 280, flexShrink: 0, height: '100%', zIndex: 5, overflowY: 'auto', borderRadius: 0, borderRight: 1, borderColor: 'divider' }}>
      <Box sx={{ p: 2, borderBottom: 1, borderColor: 'divider' }}>
        <Typography variant="h6">Block Palette</Typography>
        <Typography variant="body2" color="textSecondary">Drag blocks to the canvas or click to add</Typography>
        <TextField
          fullWidth size="small" label="Search blocks" sx={{ mt: 1.5 }}
          value={searchTerm} onChange={(event) => { setSearchTerm(event.target.value) }}
        />
      </Box>
      {isSearching && groups.length === 0 && (
        <Typography variant="body2" color="textSecondary" sx={{ p: 2 }}>No block matches this search.</Typography>
      )}
      <List component="nav">
        {groups.map(([category, types]) => {
          const open = isSearching || (openCategories[category] ?? false)
          return (
            <Box key={category}>
              <ListItemButton
                data-testid={`palette-category-${category}`}
                aria-expanded={open}
                disabled={isSearching}
                sx={{ '&.Mui-disabled': { opacity: 1 } }}
                onClick={() => { setOpenCategories((previous) => ({ ...previous, [category]: !previous[category] })) }}
              >
                <ListItemIcon><WidgetsIcon /></ListItemIcon>
                <ListItemText primary={category} />
                {open ? <ExpandLessIcon /> : <ExpandMoreIcon />}
              </ListItemButton>
              <Collapse in={open} timeout="auto" unmountOnExit>
                <List component="div" disablePadding>
                  {types.map((blockType) => (
                    <PaletteBlock key={blockType.blockTypeId} blockType={blockType} lockReason={lockReasonOf(blockType)} />
                  ))}
                </List>
              </Collapse>
            </Box>
          )
        })}
      </List>
    </Paper>
  )
}
