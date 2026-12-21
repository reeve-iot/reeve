import { useEffect, useRef, useState } from 'react'
import { useMutation, useQuery } from '@tanstack/react-query'
import { useAuthStore, useIsCapabilityOn } from '../auth/authStore'
import { CapabilitySwitchedOffNotice, CAPABILITY_SWITCHED_OFF_TITLE } from '../../components/CapabilitySwitchedOffNotice'
import { apiClient } from '../../lib/api'
import Button from '@mui/material/Button'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import type { SecretProvider } from '../../contracts/generated/identity'

interface SecretReferenceParts { provider: string; path: string; key: string; version: string }
const EMPTY_PERMISSIONS: string[] = []

function parseReference(value: string): SecretReferenceParts | null {
  const match = /^ref:([a-z0-9-]+):([^#]+)#([^#]+)$/.exec(value)
  if (!match) return null
  let key = match[3]!
  let version = ''
  const at = key.lastIndexOf('@')
  const suffix = at >= 0 ? key.slice(at + 1) : ''
  if (at >= 0 && /^\d+$/.test(suffix)) {
    const parsedVersion = Number(suffix)
    if (!Number.isInteger(parsedVersion) || parsedVersion < 1 || parsedVersion > 2147483647) return null
    version = suffix
    key = key.slice(0, at)
  } else if (at === key.length - 1 || suffix.length > 1 && suffix.startsWith('v') && /^v\d+$/.test(suffix)) return null
  return key && !key.endsWith('@') ? { provider: match[1]!, path: match[2]!, key, version } : null
}

function formatReference(parts: SecretReferenceParts): string {
  return `ref:${parts.provider}:${parts.path}#${parts.key}${parts.version ? '@' + parts.version : ''}`
}

const INVALID_REFERENCE_KEY = /#|@$|@v\d+$|@\d+$/

function isValidReferenceKey(key: string): boolean {
  return key.length > 0 && !INVALID_REFERENCE_KEY.test(key)
}

function referenceValueOf(next: SecretReferenceParts, editing: boolean, maskSentinel: string): string {
  if (next.provider && next.path && !next.path.includes('#') && isValidReferenceKey(next.key)) return formatReference(next)
  return editing ? maskSentinel : ''
}

function defaultPinVersionOf(
  defaultPinned: boolean,
  alreadyApplied: boolean,
  supportsVersions: boolean | undefined,
  latest: string | undefined,
  key: string,
): string | null {
  return defaultPinned && !alreadyApplied && supportsVersions && latest && key ? latest : null
}

function valueAfterModeChange(next: 'value' | 'provider', hadReference: boolean, editing: boolean, maskSentinel: string): string {
  if (next === 'value') return hadReference && editing ? maskSentinel : ''
  return editing ? maskSentinel : ''
}

interface ValueFieldContext {
  testId: string | undefined
  label: string
  value: string
  maskSentinel: string
  editing: boolean
  required: boolean | undefined
  disabled: boolean
  helperText: string | undefined
  error: boolean
  onChange: (value: string) => void
  onBlur: (() => void) | undefined
}

function renderValueField(context: ValueFieldContext) {
  const { testId, label, value, maskSentinel, editing, required, disabled, helperText, error, onChange, onBlur } = context
  return <TextField data-testid={testId} label={label} type="password" size="small" value={value === maskSentinel ? '' : value} placeholder={editing && value === maskSentinel ? '(unchanged)' : undefined} onChange={(event) => onChange(event.target.value)} required={required && !(editing && value === maskSentinel)} disabled={disabled} autoComplete="new-password" helperText={helperText} error={error} onBlur={onBlur} fullWidth />
}

function shouldClearForRequiredReference(
  requireReferences: boolean,
  wasReferenceRequired: boolean,
  value: string,
  initialValue: string,
  maskSentinel: string,
  parsed: SecretReferenceParts | null,
): boolean {
  return requireReferences && !wasReferenceRequired && value === initialValue && value !== maskSentinel && !parsed
}

function browsedParts(parts: SecretReferenceParts, entry: string): SecretReferenceParts {
  const path = [parts.path.replace(/\/$/, ''), entry.replace(/\/$/, '')].filter(Boolean).join('/')
  return { ...parts, path, key: entry.endsWith('/') ? '' : parts.key }
}

function runReferenceTest(parts: SecretReferenceParts, setTestResult: (result: string) => void) {
  void apiClient.secrets.test(parts.provider, { path: parts.path, key: parts.key, ...(parts.version ? { version: parts.version } : {}) }).then((result) => setTestResult(result.resolved ? `Resolved (${result.length} characters)` : `Not resolved (${result.errorKind})`)).catch(() => setTestResult('Not resolved (Unavailable)'))
}

export interface SecretFieldProps {
  label: string
  value: string
  onChange: (value: string) => void
  required?: boolean
  disabled?: boolean
  editing?: boolean
  deploymentManaged?: boolean
  pinVersion?: boolean
  defaultPinned?: boolean
  maskSentinel?: string
  helperText?: string
  pinHint?: string
  providerMode?: boolean
  testId?: string
  error?: boolean
  onBlur?: () => void
  allowReferences?: boolean
}

interface ProviderFieldsContext {
  helperText: string | undefined
  pinHint: string | undefined
  defaultPinned: boolean
  pinVersion: boolean
  requireReferences: boolean
  providersAvailable: boolean
  providers: SecretProvider[]
  disabled: boolean
  parts: SecretReferenceParts
  selected: SecretProvider | undefined
  revealOn: boolean
  browse: { isPending: boolean; data: string[] | undefined; mutate: (variables: { provider: string; path: string }) => void }
  versions: string[]
  testResult: string | null
  onApply: (next: SecretReferenceParts) => void
  onTest: () => void
}

function ProviderFields(context: ProviderFieldsContext) {
  const { helperText, pinHint, defaultPinned, pinVersion, requireReferences, providersAvailable, providers } = context
  const { disabled, parts, selected, revealOn, browse, versions, testResult, onApply, onTest } = context
  return <>
    {helperText && <Typography variant="caption" color="textSecondary">{helperText}</Typography>}
    {defaultPinned && selected?.supportsVersions && pinHint && <Typography variant="caption" color="textSecondary">{pinHint}</Typography>}
    {requireReferences && !providersAvailable ? <Typography variant="caption" color="textSecondary">This deployment requires a secret reference. An operator with secrets.bind must select a provider.</Typography> : null}
    <FormControl size="small" fullWidth disabled={disabled}><InputLabel>Provider</InputLabel><Select label="Provider" value={parts.provider} onChange={(event) => onApply({ provider: event.target.value, path: '', key: '', version: '' })}>{providers.map((provider) => <MenuItem key={provider.id} value={provider.id}>{provider.id} ({provider.type})</MenuItem>)}</Select></FormControl>
    <TextField label="Path" size="small" value={parts.path} onChange={(event) => onApply({ ...parts, path: event.target.value, key: '' })} disabled={disabled} helperText={selected?.allowedPrefixes.join(', ') || 'Enter a path within an allowed prefix.'} fullWidth />
    {selected?.supportsListing && parts.path && <Button size="small" disabled={disabled || !revealOn || browse.isPending} title={revealOn ? undefined : CAPABILITY_SWITCHED_OFF_TITLE} onClick={() => browse.mutate({ provider: parts.provider, path: parts.path })}>Browse</Button>}
    {!revealOn && selected && (selected.supportsListing || selected.supportsVersions) && parts.path ? <CapabilitySwitchedOffNotice /> : null}
    {browse.data?.length ? <Stack direction="row" spacing={1} useFlexGap sx={{ flexWrap: 'wrap' }}>{browse.data.map((entry) => <Button key={entry} size="small" disabled={disabled} onClick={() => onApply(browsedParts(parts, entry))}>{entry.endsWith('/') ? `Open ${entry}` : `Select ${entry}`}</Button>)}</Stack> : null}
    <TextField label="Key" size="small" value={parts.key} onChange={(event) => onApply({ ...parts, key: event.target.value })} disabled={disabled} fullWidth />
    {pinVersion && selected?.supportsVersions && <FormControl size="small" fullWidth disabled={disabled}><InputLabel>Version</InputLabel><Select label="Version" value={parts.version} onChange={(event) => onApply({ ...parts, version: event.target.value })}><MenuItem value="">Latest</MenuItem>{versions.map((version) => <MenuItem key={version} value={version}>{version}</MenuItem>)}</Select></FormControl>}
    <Button disabled={disabled || !parts.provider || !parts.path || !parts.key || parts.path.includes('#') || INVALID_REFERENCE_KEY.test(parts.key)} onClick={onTest}>Test reference</Button>
    {testResult && <Typography variant="caption" color="textSecondary">{testResult}</Typography>}
  </>
}

function useReferenceSource(allowReferences: boolean, canBind: boolean, deploymentManaged: boolean, providerMode: boolean) {
  const providers = useQuery({ queryKey: ['secrets', 'providers'], queryFn: ({ signal }) => apiClient.secrets.providers(signal), enabled: allowReferences && canBind && !deploymentManaged })
  const policy = useQuery({ queryKey: ['secrets', 'policy'], queryFn: ({ signal }) => apiClient.secrets.policy(signal), enabled: allowReferences && !deploymentManaged })
  if (!allowReferences) return { providers: [], providersAvailable: false, requireReferences: false, forcedProvider: false }
  const requireReferences = providers.data?.requireReferences ?? policy.data?.requireReferences ?? false
  const list = providers.data?.providers ?? []
  return { providers: list, providersAvailable: list.length > 0, requireReferences, forcedProvider: providerMode || requireReferences }
}

function parseAllowedReference(value: string, allowReferences: boolean): SecretReferenceParts | null {
  return allowReferences ? parseReference(value) : null
}

export function SecretField({ label, value, onChange, required, disabled = false, editing = false,
  deploymentManaged = false, pinVersion = false, defaultPinned = false, maskSentinel = '***', helperText, pinHint, providerMode = false, testId, error = false, onBlur, allowReferences = true }: SecretFieldProps) {
  const permissions = useAuthStore((s) => s.user?.permissions ?? EMPTY_PERMISSIONS)
  const canBind = permissions.includes('secrets.bind')
  const revealOn = useIsCapabilityOn('secretReveal')
  const parsed = parseAllowedReference(value, allowReferences)
  const [mode, setMode] = useState<'value' | 'provider'>(parsed ? 'provider' : 'value')
  const [parts, setParts] = useState<SecretReferenceParts>(parsed ?? { provider: '', path: '', key: '', version: '' })
  const initialValue = useRef(value)
  const defaultPinApplied = useRef(!!parsed)
  const [testResult, setTestResult] = useState<string | null>(null)
  const { providers, providersAvailable, requireReferences, forcedProvider } = useReferenceSource(allowReferences, canBind, deploymentManaged, providerMode)
  const activeMode = forcedProvider ? 'provider' : mode
  const wasReferenceRequired = useRef(false)
  useEffect(() => {
    if (shouldClearForRequiredReference(requireReferences, wasReferenceRequired.current, value, initialValue.current, maskSentinel, parsed)) {
      onChange(editing ? maskSentinel : '')
    }
    wasReferenceRequired.current = requireReferences
  }, [editing, maskSentinel, onChange, parsed, requireReferences, value])
  const selected = providers.find((provider) => provider.id === parts.provider)
  const children = useMutation({ mutationFn: ({ provider, path }: { provider: string; path: string }) => apiClient.secrets.browse(provider, path) })
  const versions = useQuery({ queryKey: ['secrets', 'versions', parts.provider, parts.path], queryFn: ({ signal }) => apiClient.secrets.versions(parts.provider, parts.path, signal), enabled: activeMode === 'provider' && canBind && revealOn && !!selected?.supportsVersions && !!parts.path })
  const apply = (next: SecretReferenceParts) => {
    const sourceChanged = next.provider !== parts.provider || next.path !== parts.path
    if (sourceChanged) {
      next = { ...next, version: '' }
      defaultPinApplied.current = false
    }
    setParts(next); setTestResult(null)
    onChange(referenceValueOf(next, editing, maskSentinel))
  }
  const referenceText = parsed ? `${parsed.provider}: ${parsed.path}#${parsed.key}${parsed.version ? '@' + parsed.version : ''}` : ''
  useEffect(() => {
    const latest = versions.data?.[0]
    const pinnedVersion = defaultPinVersionOf(defaultPinned, defaultPinApplied.current, selected?.supportsVersions, latest, parts.key)
    if (pinnedVersion === null) return
    defaultPinApplied.current = true
    const next = { ...parts, version: pinnedVersion }
    setParts(next)
    onChange(formatReference(next))
  }, [onChange, parts, defaultPinned, selected?.supportsVersions, versions.data])
  if (deploymentManaged) return <Stack spacing={0.5}><TextField label={label} value="Managed by deployment" disabled fullWidth /><Typography variant="caption" color="textSecondary">This value is configured by the deployment.</Typography></Stack>
  if (parsed && !canBind) return <TextField label={label} value={referenceText} disabled fullWidth helperText="A secret reference is set. You need secrets.bind to change it." />
  return <Stack spacing={1}>
    {editing && (value === maskSentinel || parsed) && <Button size="small" disabled={disabled} onClick={() => {
      setMode('value')
      onChange('')
    }}>Clear stored secret</Button>}
    {canBind && providersAvailable && !requireReferences && !providerMode && <FormControl size="small" fullWidth disabled={disabled} required={required}><InputLabel>{label} source</InputLabel><Select label={`${label} source`} value={activeMode} onChange={(event) => {
      const next = event.target.value as 'value' | 'provider'; setMode(next)
      onChange(valueAfterModeChange(next, Boolean(parsed), editing, maskSentinel))
    }}><MenuItem value="value">Value</MenuItem><MenuItem value="provider">From a provider</MenuItem></Select></FormControl>}
    {activeMode === 'value' ? renderValueField({ testId, label, value, maskSentinel, editing, required, disabled, helperText, error, onChange, onBlur }) : <ProviderFields
      helperText={helperText}
      pinHint={pinHint}
      defaultPinned={defaultPinned}
      pinVersion={pinVersion}
      requireReferences={requireReferences}
      providersAvailable={providersAvailable}
      providers={providers}
      disabled={disabled}
      parts={parts}
      selected={selected}
      revealOn={revealOn}
      browse={children}
      versions={versions.data ?? []}
      testResult={testResult}
      onApply={apply}
      onTest={() => runReferenceTest(parts, setTestResult)}
    />}
  </Stack>
}
