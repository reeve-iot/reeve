import Typography from '@mui/material/Typography'
import { manifestPlatforms, type PluginManifest } from '../../contracts/pluginRepositoryContracts'

interface PluginReleasePlatformsProps {
  manifest: PluginManifest | null
  refusal?: string | null
}

export function PluginReleasePlatforms({ manifest, refusal }: PluginReleasePlatformsProps) {
  const platforms = manifestPlatforms(manifest)
  if (platforms.length === 0) return null
  return (
    <>
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
        Platforms: {platforms.join(', ')}
      </Typography>
      {refusal && (
        <Typography variant="caption" color="warningText" sx={{ display: 'block' }}>{refusal}</Typography>
      )}
    </>
  )
}
