import { useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Button from '@mui/material/Button'
import Chip from '@mui/material/Chip'
import MenuItem from '@mui/material/MenuItem'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../../lib/api'
import type { WorkloadNetworkAttachmentUnavailableReason } from '../../../contracts/generated/workloads'
import { workloadQueryKeys } from '../queryKeys'
import type { WorkloadProviderName } from './wizardTypes'

const MAX_ATTACHMENTS = 8

const UNAVAILABLE_REASON_COPY: Record<WorkloadNetworkAttachmentUnavailableReason, string> = {
  'multus-not-installed':
    'Multus (or its NetworkAttachmentDefinition CRD) is not installed on this cluster, so there is no network to attach to.',
  forbidden:
    "Reeve is not allowed to read network attachment definitions in its workloads namespace. Enable the Kubernetes workload provider, or ask an administrator to grant the read.",
  'provider-unavailable': 'Reeve could not reach the provider to ask which networks exist.',
  'none-in-namespace':
    "Multus is installed, but no network attachment definition exists in Reeve's workloads namespace. Reeve only reads that one namespace.",
  'not-supported': 'This provider has nothing for Reeve to enumerate.',
}

const MANUAL_NAME_PATTERN = /^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)*$/

interface NetworkAttachmentPickerProps {
  name: string
  label: string
  helperText?: string
  value: string
  onChange: (value: string) => void
  provider: WorkloadProviderName | null
  required?: boolean
}

function splitNames(value: string): string[] {
  return value
    .split(',')
    .map((part) => part.trim())
    .filter((part) => part.length > 0)
}

function manualValueProblem(value: string): string | null {
  const raw = value.split(',')
  if (raw.some((part, index) => part.trim().length === 0 && !(raw.length === 1 && index === 0 && value.trim().length === 0))) {
    return 'Remove the empty entry — names are comma-separated with no blanks.'
  }
  const names = splitNames(value)
  if (names.length > MAX_ATTACHMENTS) {
    return `At most ${MAX_ATTACHMENTS} networks can be attached.`
  }
  const seen = new Set<string>()
  for (const name of names) {
    if (seen.has(name)) return `"${name}" is listed twice — each network may be attached once.`
    seen.add(name)
    if (name.length > 253 || !MANUAL_NAME_PATTERN.test(name)) {
      return `"${name}" is not a usable network name here: use lowercase letters, digits, "-" and ".", starting and ending with a letter or digit.`
    }
  }
  return null
}

export function NetworkAttachmentPicker({
  name,
  label,
  helperText,
  value,
  onChange,
  provider,
  required,
}: NetworkAttachmentPickerProps) {
  const testId = `param-field-${name}`
  const isManual = provider === 'manual'

  const enumeration = useQuery({
    queryKey: workloadQueryKeys.networkAttachments,
    queryFn: ({ signal }) => apiClient.workloads.networkAttachments.list(signal),
    enabled: !isManual,
    staleTime: 60_000,
    retry: false,
  })

  const selected = useMemo(() => splitNames(value), [value])

  const items = useMemo(() => {
    const list = enumeration.data?.items
    return Array.isArray(list) ? list.filter((item) => typeof item.name === 'string' && item.name.length > 0) : []
  }, [enumeration.data])

  function commit(names: string[]) {
    onChange(names.join(','))
  }

  function append(picked: string) {
    if (picked.length === 0 || selected.includes(picked)) return
    if (selected.length >= MAX_ATTACHMENTS) return
    commit([...selected, picked])
  }

  function removeAt(index: number) {
    commit(selected.filter((_, i) => i !== index))
  }

  function moveBy(index: number, delta: number) {
    const target = index + delta
    if (target < 0 || target >= selected.length) return
    const next = [...selected]
    const [moved] = next.splice(index, 1)
    next.splice(target, 0, moved)
    commit(next)
  }

  if (isManual) {
    const problem = manualValueProblem(value)
    return (
      <Stack spacing={1} data-testid={`network-attachment-${name}`}>
        <TextField
          data-testid={testId}
          label={label}
          size="small"
          value={value}
          onChange={(event) => onChange(event.target.value)}
          required={required}
          error={problem !== null}
          helperText={problem ?? helperText}
          fullWidth
        />
        <Alert severity="info" data-testid={`network-attachment-manual-note-${name}`}>
          Reeve cannot verify a network it did not create or enumerate: on the manual provider you apply the
          rendered artifacts yourself, so this name is taken on trust and must already exist on the target.
          Reeve renders the Kubernetes, Compose and Helm artifacts for one install, so the stricter Kubernetes
          rule applies to all of them — lowercase letters, digits, "-" and ".", comma-separated in attachment
          order.
        </Alert>
      </Stack>
    )
  }

  const rawReason = enumeration.data?.unavailableReason ?? null
  const reasonCopy =
    rawReason !== null && rawReason.length > 0
      ? (UNAVAILABLE_REASON_COPY[rawReason as WorkloadNetworkAttachmentUnavailableReason] ??
        'Reeve could not offer a list of networks to attach.')
      : null

  let unavailable: { copy: string; reason: string | null } | null = null
  if (enumeration.isError) {
    unavailable = {
      copy: 'Reeve could not read the networks available for attachment. Attaching is blocked until that read succeeds.',
      reason: null,
    }
  } else if (reasonCopy !== null) {
    unavailable = { copy: reasonCopy, reason: rawReason }
  } else if (!enumeration.isLoading && items.length === 0) {
    unavailable = { copy: 'No network is available to attach on this provider.', reason: null }
  }

  if (unavailable !== null) {
    return (
      <Stack spacing={1} data-testid={`network-attachment-${name}`}>
        <TextField
          data-testid={testId}
          select
          disabled
          label={label}
          size="small"
          value=""
          helperText={helperText}
          slotProps={{ inputLabel: { shrink: true } }}
          fullWidth
        >
          <MenuItem value="" />
        </TextField>
        <Alert severity="warning" data-testid={`network-attachment-unavailable-${name}`}>
          {unavailable.copy}
        </Alert>
        {unavailable.reason !== null ? (
          <Typography
            variant="caption"
            color="textSecondary"
            data-testid={`network-attachment-unavailable-reason-${name}`}
          >
            {unavailable.reason}
          </Typography>
        ) : null}
      </Stack>
    )
  }

  const atCap = selected.length >= MAX_ATTACHMENTS

  return (
    <Stack spacing={1} data-testid={`network-attachment-${name}`}>
      {selected.length > 0 ? (
        <Stack
          direction="row"
          spacing={1}
          useFlexGap
          sx={{ flexWrap: 'wrap' }}
          data-testid={`network-attachment-chips-${name}`}
        >
          {selected.map((attachment, index) => (
            <Stack
              key={attachment}
              direction="row"
              spacing={0.5}
              sx={{ alignItems: 'center' }}
              data-testid={`network-attachment-chip-${attachment}`}
            >
              <Chip size="small" label={`${index + 1}. ${attachment}`} onDelete={() => removeAt(index)} />
              <Button
                size="small"
                aria-label={`Move ${attachment} earlier`}
                disabled={index === 0}
                onClick={() => moveBy(index, -1)}
              >
                Earlier
              </Button>
              <Button
                size="small"
                aria-label={`Move ${attachment} later`}
                disabled={index === selected.length - 1}
                onClick={() => moveBy(index, 1)}
              >
                Later
              </Button>
            </Stack>
          ))}
        </Stack>
      ) : null}

      <TextField
        data-testid={testId}
        select
        label={label}
        size="small"
        value=""
        onChange={(event) => append(event.target.value)}
        disabled={enumeration.isLoading || atCap}
        required={required}
        helperText={
          atCap ? `At most ${MAX_ATTACHMENTS} networks can be attached.` : helperText
        }
        slotProps={{ inputLabel: { shrink: true } }}
        fullWidth
      >
        {items.map((item) => {
          const alreadyChosen = selected.includes(item.name)
          return (
            <MenuItem
              key={item.name}
              value={item.name}
              disabled={alreadyChosen}
              data-testid={`network-attachment-option-${item.name}`}
            >
              {item.name}
            </MenuItem>
          )
        })}
      </TextField>
    </Stack>
  )
}
