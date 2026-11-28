import { Chip } from '@mui/material'

function plural(count: number, word: string) {
  return `${count} ${word}${count === 1 ? '' : 's'}`
}

export function ModelFindingBadge({ errors, warnings }: { errors: number; warnings: number }) {
  if (errors <= 0 && warnings <= 0) return null
  const parts = [errors > 0 && plural(errors, 'error'), warnings > 0 && plural(warnings, 'warning')].filter(Boolean)
  return <Chip size="small" color={errors > 0 ? 'error' : 'warning'} label={`Device model: ${parts.join(', ')}`} data-testid="model-finding-badge" />
}
