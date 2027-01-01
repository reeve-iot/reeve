import Box from '@mui/material/Box'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import Select from '@mui/material/Select'
import MenuItem from '@mui/material/MenuItem'
import { useQuery } from '@tanstack/react-query'
import { queryKeys } from '../../../lib/queryKeys'
import { apiClient } from '../../../lib/api'
import type { SceneWidget } from '../types'
import type { SettingsFormProps } from '../definitions/widgetDefinition'

export function SceneSettingsForm({ draft: d, onChange }: SettingsFormProps<SceneWidget>) {
  const { data: scenes } = useQuery({
    queryKey: queryKeys.scenes,
    queryFn: ({ signal }) => apiClient.scenes.list(signal),
  })
  const update = (updates: Partial<SceneWidget>) => onChange({ ...d, ...updates })
  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
      <FormControl fullWidth>
        <InputLabel>Scene</InputLabel>
        <Select
          value={d.sceneId}
          label="Scene"
          onChange={(e) => update({ sceneId: e.target.value })}
        >
          {scenes?.map((scene) => (
            <MenuItem key={scene.id} value={scene.id}>
              {scene.name}
            </MenuItem>
          ))}
        </Select>
      </FormControl>
    </Box>
  )
}
