import Chip from '@mui/material/Chip'

interface YankedChipsProps {
  version: string
  yanked: boolean
  installedVersion: string | null
  installedYanked: boolean
}

export function YankedChips({ version, yanked, installedVersion, installedYanked }: YankedChipsProps) {
  return (
    <>
      {yanked && <Chip label="Yanked" size="small" color="warning" />}
      {installedYanked && !(yanked && installedVersion === version) && (
        <Chip label="Installed version yanked" size="small" color="warning" variant="outlined" />
      )}
    </>
  )
}
