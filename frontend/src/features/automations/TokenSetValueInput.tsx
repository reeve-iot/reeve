import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import {
  parseTokenSetValue,
  sendableTokens,
  staleTokens,
  tokenChips,
  tokenTestId,
} from '../devices/controls/tokenSetPolicy'

export function TokenSetValueInput({
  value,
  offered,
  onChange,
  disabled,
  testIdPrefix,
  labelFor = (token) => token,
}: {
  value: string | null | undefined
  offered: readonly string[] | null | undefined
  onChange: (next: string) => void
  disabled?: boolean
  testIdPrefix: string
  labelFor?: (token: string) => string
}) {
  const chosen = parseTokenSetValue(value)
  const selected = chosen ?? []
  const stale = staleTokens(selected, offered)
  const tokens = tokenChips(selected, offered)

  const write = (next: string[]) => {
    const sendable = sendableTokens(next, offered)
    if (sendable === null) return
    onChange(JSON.stringify(sendable))
  }

  return (
    <Stack spacing={1}>
      <Typography
        variant="caption"
        color={chosen === null ? 'errorText' : 'textSecondary'}
        data-testid={`${testIdPrefix}-summary`}
      >
        {chosen === null
          ? 'Not chosen yet — pick rooms, or choose the whole home'
          : selected.length === 0
            ? 'The whole home'
            : `${selected.length} selected`}
      </Typography>
      <Stack direction="row" sx={{ flexWrap: 'wrap', gap: 0.75 }}>
        {tokens.map((token) => {
          const isChosen = selected.includes(token)
          return (
            <Chip
              key={token}
              component="button"
              type="button"
              clickable
              size="small"
              label={labelFor(token)}
              disabled={disabled}
              color={isChosen ? 'primary' : 'default'}
              variant={isChosen ? 'filled' : 'outlined'}
              aria-pressed={isChosen}
              data-testid={`${testIdPrefix}-token-${tokenTestId(token)}`}
              onClick={() =>
                write(
                  isChosen
                    ? selected.filter((t) => t !== token)
                    : tokens.filter((t) => t === token || selected.includes(t)),
                )
              }
            />
          )
        })}
      </Stack>
      {stale.length > 0 && (
        <Typography variant="caption" color="warningText" data-testid={`${testIdPrefix}-stale`}>
          {`The device no longer offers ${stale.map(labelFor).join(', ')} — it will be dropped when this selection changes.`}
        </Typography>
      )}
      <Button
        size="small"
        disabled={disabled || (chosen !== null && selected.length === 0)}
        onClick={() => write([])}
        data-testid={`${testIdPrefix}-all`}
        sx={{ alignSelf: 'flex-start' }}
      >
        The whole home
      </Button>
    </Stack>
  )
}
