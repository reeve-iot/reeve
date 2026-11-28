import Checkbox from '@mui/material/Checkbox'
import FormControlLabel from '@mui/material/FormControlLabel'
import FormGroup from '@mui/material/FormGroup'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { personMarkerCaption, type GeofenceMapPerson } from './presenceDevice'

interface PresenceDeviceFilterProps {
  people: GeofenceMapPerson[]
  isVisible: (deviceId: string) => boolean
  onToggle: (deviceId: string) => void
}

export function PresenceDeviceFilter({ people, isVisible, onToggle }: PresenceDeviceFilterProps) {
  const anyHidden = people.some((person) => !isVisible(person.deviceId))
  if (people.length < 2 && !anyHidden) return null

  return (
    <Stack spacing={0.5}>
      <Typography variant="subtitle2">Devices on the map</Typography>
      <FormGroup>
        {people.map((person) => (
          <FormControlLabel
            key={person.deviceId}
            control={
              <Checkbox
                size="small"
                checked={isVisible(person.deviceId)}
                onChange={() => onToggle(person.deviceId)}
                slotProps={{ input: { 'aria-label': personMarkerCaption(person) } }}
              />
            }
            label={personMarkerCaption(person)}
          />
        ))}
      </FormGroup>
    </Stack>
  )
}
