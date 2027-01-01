import Box from '@mui/material/Box'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import FormHelperText from '@mui/material/FormHelperText'
import Select from '@mui/material/Select'
import MenuItem from '@mui/material/MenuItem'
import { useQuery } from '@tanstack/react-query'
import { queryKeys } from '../../../lib/queryKeys'
import { apiClient } from '../../../lib/api'
import type { RoomSummaryWidget } from '../types'
import type { SettingsFormProps } from '../definitions/widgetDefinition'

export function RoomSettingsForm({ draft: d, onChange }: SettingsFormProps<RoomSummaryWidget>) {
  const { data: rooms, isError: roomsIsError } = useQuery({
    queryKey: queryKeys.rooms,
    queryFn: ({ signal }) => apiClient.rooms.list(signal),
  })
  const update = (updates: Partial<RoomSummaryWidget>) => onChange({ ...d, ...updates })
  const roomsUnavailable = roomsIsError || (rooms?.length ?? 0) === 0
  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
      <FormControl fullWidth error={roomsIsError}>
        <InputLabel>Room</InputLabel>
        <Select
          value={d.roomId}
          label="Room"
          onChange={(e) => update({ roomId: e.target.value })}
        >
          {rooms?.map((room) => (
            <MenuItem key={room.id} value={room.id}>
              {room.name}
            </MenuItem>
          ))}
        </Select>
        {roomsUnavailable && (
          <FormHelperText>
            {roomsIsError
              ? 'Room list unavailable — requires rooms.view permission'
              : 'No rooms available'}
          </FormHelperText>
        )}
      </FormControl>
    </Box>
  )
}
