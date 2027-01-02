import { useMemo, useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import { PageHeader } from '../../components/PageHeader'
import { contentWidthSx } from '../../components/contentWidth'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Divider from '@mui/material/Divider'
import IconButton from '@mui/material/IconButton'
import Paper from '@mui/material/Paper'
import Popover from '@mui/material/Popover'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Tooltip from '@mui/material/Tooltip'
import Typography from '@mui/material/Typography'
import CheckIcon from '@mui/icons-material/Check'
import CloseIcon from '@mui/icons-material/Close'
import DeleteOutlineIcon from '@mui/icons-material/DeleteOutlined'
import EditIcon from '@mui/icons-material/Edit'
import KeyboardArrowUpIcon from '@mui/icons-material/KeyboardArrowUp'
import KeyboardArrowDownIcon from '@mui/icons-material/KeyboardArrowDown'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { pluralize } from '../../lib/plural'
import { useHasAnyPermission } from '../auth/authStore'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { ROOM_ICON_OPTIONS, findRoomIconOption, roomIconElement } from './roomIcons'
import type { Room } from '../../contracts/generated/home'

function withRooms(rooms: readonly Room[], changed: readonly Room[]): Room[] {
  const byId = new Map([...rooms, ...changed].map((room) => [room.id, room]))
  return [...byId.values()]
}

interface RoomIconPickerProps {
  value: string | null
  label: string
  disabled?: boolean
  onChange: (icon: string | null) => void
}

function RoomIconPicker({ value, label, disabled, onChange }: RoomIconPickerProps) {
  const [anchor, setAnchor] = useState<HTMLElement | null>(null)
  const selectedKey = findRoomIconOption(value)?.key ?? null

  return (
    <>
      <Tooltip title={label}>
        <span>
          <IconButton aria-label={label} disabled={disabled} onClick={(event) => setAnchor(event.currentTarget)}>
            {roomIconElement(value)}
          </IconButton>
        </span>
      </Tooltip>
      <Popover
        open={anchor !== null}
        anchorEl={anchor}
        onClose={() => setAnchor(null)}
        anchorOrigin={{ vertical: 'bottom', horizontal: 'left' }}
      >
        <Box sx={{ p: 1.5, display: 'grid', gridTemplateColumns: 'repeat(6, auto)', gap: 0.5 }} role="group" aria-label="Room icons">
          {ROOM_ICON_OPTIONS.map(({ key, label: optionLabel, icon }) => (
            <Tooltip key={key} title={optionLabel}>
              <IconButton
                aria-label={optionLabel}
                aria-pressed={selectedKey === key}
                color={selectedKey === key ? 'primary' : 'default'}
                onClick={() => {
                  setAnchor(null)
                  onChange(key)
                }}
              >
                {icon}
              </IconButton>
            </Tooltip>
          ))}
        </Box>
        <Divider />
        <Box sx={{ p: 0.5 }}>
          <Button
            size="small"
            disabled={selectedKey === null}
            onClick={() => {
              setAnchor(null)
              onChange(null)
            }}
          >
            Use default icon
          </Button>
        </Box>
      </Popover>
    </>
  )
}

function deleteRoomMessage(room: { deviceCount: number; utilityMeterCount: number } | null): string {
  const unassigned = [
    room && room.deviceCount > 0 ? pluralize(room.deviceCount, 'device') : null,
    room && room.utilityMeterCount > 0 ? pluralize(room.utilityMeterCount, 'utility meter') : null,
  ].filter((part): part is string => part !== null)
  const lead = unassigned.length > 0
    ? `${unassigned.join(' and ')} in this room will become unassigned. `
    : ''
  return `${lead}Dashboard room panels and automations that name this room find no devices in it any more.`
}

export function HouseholdAdminPage() {
  const canManageRooms = useHasAnyPermission('rooms.manage')
  const roomsQuery = useQuery({ queryKey: queryKeys.rooms, queryFn: ({ signal }) => apiClient.rooms.list(signal) })
  const [newName, setNewName] = useState('')
  const [newIcon, setNewIcon] = useState<string | null>(null)
  const [renaming, setRenaming] = useState<{ roomId: string; name: string } | null>(null)
  const [reorderError, setReorderError] = useState<string | null>(null)

  const sortedRooms = useMemo(
    () => [...(roomsQuery.data ?? [])].sort((a, b) => a.sortOrder - b.sortOrder || a.name.localeCompare(b.name)),
    [roomsQuery.data],
  )

  const createRoomMutation = useMutation({
    mutationFn: (payload: { name: string; icon: string | null }) => {
      const maxOrder = sortedRooms.length > 0 ? Math.max(...sortedRooms.map((r) => r.sortOrder)) : 0
      return apiClient.rooms.create({ name: payload.name, sortOrder: maxOrder + 10, icon: payload.icon })
    },
    onSuccess: (created) => {
      setNewName('')
      setNewIcon(null)
      queryClient.setQueryData<Room[]>(queryKeys.rooms, (rooms) => rooms && withRooms(rooms, [created]))
    },
  })

  const updateRoomMutation = useMutation({
    mutationFn: ({ roomId, payload }: { roomId: string; payload: { name: string; sortOrder: number; icon: string | null } }) =>
      apiClient.rooms.update(roomId, payload),
    onSuccess: (updated) => {
      queryClient.setQueryData<Room[]>(queryKeys.rooms, (rooms) => rooms && withRooms(rooms, [updated]))
    },
  })
  const [deleting, setDeleting] = useState<(typeof sortedRooms)[number] | null>(null)
  const [deleteOpen, setDeleteOpen] = useState(false)
  const deleteRoomMutation = useMutation({
    mutationFn: (roomId: string) => apiClient.rooms.delete(roomId),
    onSuccess: (_result, roomId) => {
      setDeleteOpen(false)
      queryClient.setQueryData<Room[]>(queryKeys.rooms, (rooms) => rooms?.filter((room) => room.id !== roomId))
    },
  })
  const reorderMutation = useMutation({
    mutationFn: async (changes: ReadonlyArray<{ room: Room; sortOrder: number }>) => {
      const results = await Promise.allSettled(
        changes.map(({ room, sortOrder }) =>
          apiClient.rooms.update(room.id, { name: room.name, sortOrder, icon: room.icon }),
        ),
      )
      const updated = results.flatMap((result) => (result.status === 'fulfilled' ? [result.value] : []))
      queryClient.setQueryData<Room[]>(queryKeys.rooms, (rooms) => rooms && withRooms(rooms, updated))
      const refused = results.find((result) => result.status === 'rejected')
      if (refused) throw refused.reason
    },
    onError: (error: unknown) => {
      setReorderError(error instanceof Error ? error.message : 'Could not reorder rooms')
      void queryClient.invalidateQueries({ queryKey: queryKeys.rooms })
    },
  })
  const isWriting = reorderMutation.isPending || createRoomMutation.isPending || updateRoomMutation.isPending || deleteRoomMutation.isPending
  const failedRoomId = updateRoomMutation.isError ? updateRoomMutation.variables.roomId : null

  function saveRename(room: (typeof sortedRooms)[number]) {
    if (isWriting) return
    const name = renaming?.name.trim() ?? ''
    if (!name || name === room.name) {
      setRenaming(null)
      return
    }
    updateRoomMutation.mutate(
      { roomId: room.id, payload: { name, sortOrder: room.sortOrder, icon: room.icon } },
      { onSuccess: () => setRenaming(null) },
    )
  }

  function handleMoveRoom(index: number, direction: 'up' | 'down') {
    const targetIndex = direction === 'up' ? index - 1 : index + 1
    if (isWriting || targetIndex < 0 || targetIndex >= sortedRooms.length) return

    const reordered = [...sortedRooms]
    ;[reordered[index], reordered[targetIndex]] = [reordered[targetIndex], reordered[index]]
    const current = sortedRooms.map((room) => room.sortOrder)
    const distinct = current.every((value, i) => i === 0 || value > current[i - 1])
    const changes = reordered.flatMap((room, position) => {
      const sortOrder = distinct ? current[position] : (position + 1) * 10
      return sortOrder === room.sortOrder ? [] : [{ room, sortOrder }]
    })

    setReorderError(null)
    reorderMutation.mutate(changes)
  }

  if (roomsQuery.error) {
    return (
      <Box sx={(theme) => ({ p: 3, ...contentWidthSx(theme) })}>
        <Alert severity="error" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Household administration is unavailable</Typography>
          <Typography variant="body2" color="textSecondary">
            {roomsQuery.error.message}
          </Typography>
        </Alert>
      </Box>
    )
  }

  if (!canManageRooms) {
    return (
      <Box sx={(theme) => ({ p: 3, ...contentWidthSx(theme) })}>
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Household administration is restricted</Typography>
          <Typography variant="body2" color="textSecondary">
            The current role does not include room-management permissions.
          </Typography>
        </Alert>
      </Box>
    )
  }

  return (
    <Stack spacing={3} sx={(theme) => ({ p: 3, ...contentWidthSx(theme) })}>
      <PageHeader
        title="Household"
        subtitle="Create, rename, reorder and delete rooms. Assign devices from the device page."
      />

      <Paper
        component="form"
        variant="outlined"
        sx={{ p: 1.5, borderRadius: 2 }}
        onSubmit={(event) => {
          event.preventDefault()
          createRoomMutation.mutate({ name: newName.trim(), icon: newIcon })
        }}
      >
        <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
          <RoomIconPicker value={newIcon} label="Icon for the new room" onChange={setNewIcon} />
          <TextField
            label="Room name"
            size="small"
            value={newName}
            onChange={(event) => setNewName(event.target.value)}
            sx={{ flex: 1 }}
          />
          <Button type="submit" variant="contained" disabled={isWriting || !newName.trim()}>
            {createRoomMutation.isPending ? 'Adding…' : 'Add room'}
          </Button>
        </Stack>
        {createRoomMutation.isError && (
          <Alert severity="error" role="alert" sx={{ mt: 1.5 }}>
            {createRoomMutation.error.message}
          </Alert>
        )}
      </Paper>

      {reorderError && <Alert severity="error" role="alert">{reorderError}</Alert>}

      <Paper variant="outlined" sx={{ borderRadius: 2 }}>
        {sortedRooms.length === 0 ? (
          <Typography variant="body2" color="textSecondary" sx={{ p: 3, textAlign: 'center' }}>
            {roomsQuery.isLoading ? 'Loading rooms…' : 'No rooms yet. Add the first one above.'}
          </Typography>
        ) : (
          <Stack divider={<Divider />} component="ul" sx={{ m: 0, p: 0, listStyle: 'none' }}>
            {sortedRooms.map((room, index) => {
              const isRenaming = renaming?.roomId === room.id
              return (
                <Box component="li" key={room.id} sx={{ px: 1.5, py: 1 }}>
                  <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
                    <Stack sx={{ flexShrink: 0 }}>
                      <IconButton
                        size="small"
                        disabled={index === 0 || isWriting}
                        onClick={() => handleMoveRoom(index, 'up')}
                        aria-label={`Move ${room.name} up`}
                      >
                        <KeyboardArrowUpIcon fontSize="small" />
                      </IconButton>
                      <IconButton
                        size="small"
                        disabled={index === sortedRooms.length - 1 || isWriting}
                        onClick={() => handleMoveRoom(index, 'down')}
                        aria-label={`Move ${room.name} down`}
                      >
                        <KeyboardArrowDownIcon fontSize="small" />
                      </IconButton>
                    </Stack>
                    <RoomIconPicker
                      value={room.icon}
                      label={`Change icon of ${room.name}`}
                      disabled={isWriting}
                      onChange={(icon) =>
                        updateRoomMutation.mutate({
                          roomId: room.id,
                          payload: { name: room.name, sortOrder: room.sortOrder, icon },
                        })
                      }
                    />
                    {isRenaming ? (
                      <>
                        <TextField
                          autoFocus
                          size="small"
                          value={renaming.name}
                          onChange={(event) => setRenaming({ roomId: room.id, name: event.target.value })}
                          onKeyDown={(event) => {
                            if (event.key === 'Enter') {
                              event.preventDefault()
                              saveRename(room)
                            } else if (event.key === 'Escape') {
                              setRenaming(null)
                            }
                          }}
                          slotProps={{ htmlInput: { 'aria-label': `New name for ${room.name}` } }}
                          sx={{ flex: 1 }}
                        />
                        <IconButton
                          aria-label={`Save name of ${room.name}`}
                          color="primary"
                          disabled={isWriting}
                          onClick={() => saveRename(room)}
                        >
                          <CheckIcon />
                        </IconButton>
                        <IconButton aria-label={`Cancel renaming ${room.name}`} onClick={() => setRenaming(null)}>
                          <CloseIcon />
                        </IconButton>
                      </>
                    ) : (
                      <>
                        <Box sx={{ flex: 1, minWidth: 0 }}>
                          <Typography noWrap sx={{ fontWeight: 500 }}>{room.name}</Typography>
                          <Typography variant="caption" color="textSecondary">
                            {pluralize(room.deviceCount, 'device')}
                          </Typography>
                        </Box>
                        <Tooltip title="Rename">
                          <span>
                          <IconButton
                            aria-label={`Rename ${room.name}`}
                            disabled={renaming !== null}
                            onClick={() => {
                              updateRoomMutation.reset()
                              setRenaming({ roomId: room.id, name: room.name })
                            }}
                          >
                            <EditIcon fontSize="small" />
                          </IconButton>
                          </span>
                        </Tooltip>
                        <Tooltip title="Delete">
                          <span>
                          <IconButton
                            aria-label={`Delete ${room.name}`}
                            disabled={renaming !== null || isWriting}
                            onClick={() => {
                              deleteRoomMutation.reset()
                              setDeleting(room)
                              setDeleteOpen(true)
                            }}
                          >
                            <DeleteOutlineIcon fontSize="small" />
                          </IconButton>
                          </span>
                        </Tooltip>
                      </>
                    )}
                  </Stack>
                  {failedRoomId === room.id && updateRoomMutation.isError && (
                    <Alert severity="error" role="alert" sx={{ mt: 1 }}>
                      {updateRoomMutation.error.message}
                    </Alert>
                  )}
                </Box>
              )
            })}
          </Stack>
        )}
      </Paper>

      <ConfirmDialog
        open={deleteOpen}
        title={`Delete ${deleting?.name ?? 'room'}?`}
        message={deleteRoomMessage(deleting)}
        confirmLabel="Delete room"
        busy={deleteRoomMutation.isPending}
        onConfirm={() => {
          if (deleting) deleteRoomMutation.mutate(deleting.id)
        }}
        onCancel={() => setDeleteOpen(false)}
      >
        {deleteRoomMutation.isError && (
          <Alert severity="error" role="alert" sx={{ mt: 1.5 }}>
            {deleteRoomMutation.error.message}
          </Alert>
        )}
      </ConfirmDialog>
    </Stack>
  )
}
