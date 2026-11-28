import { useState, useMemo, useRef, useEffect } from 'react'
import {
  Accordion,
  AccordionDetails,
  AccordionSummary,
  Alert,
  Box,
  Chip,
  IconButton,
  Skeleton,
  TextField,
  Tooltip,
  Typography,
} from '@mui/material'
import InputAdornment from '@mui/material/InputAdornment'
import ContentCopyIcon from '@mui/icons-material/ContentCopy'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import SearchIcon from '@mui/icons-material/Search'
import { useWorkflowScriptingMetadata } from '../hooks/useWorkflowScriptingMetadata'
import type { ScriptGlobalResponse, ScriptHostMemberResponse } from '../../../../contracts/generated/automations'

function copyToClipboard(text: string): void {
  if (typeof navigator !== 'undefined' && navigator.clipboard?.writeText) {
    navigator.clipboard.writeText(text).catch(() => {
    })
  }
}

interface CopyButtonProps {
  text: string
  label?: string
}

function CopyButton({ text, label = 'Copy' }: CopyButtonProps) {
  const [copied, setCopied] = useState(false)
  const timerRef = useRef<ReturnType<typeof setTimeout> | null>(null)

  useEffect(() => {
    return () => {
      if (timerRef.current !== null) {
        clearTimeout(timerRef.current)
      }
    }
  }, [])

  const handleClick = () => {
    copyToClipboard(text)
    setCopied(true)
    if (timerRef.current !== null) {
      clearTimeout(timerRef.current)
    }
    timerRef.current = setTimeout(() => {
      timerRef.current = null
      setCopied(false)
    }, 1500)
  }

  return (
    <Tooltip title={copied ? 'Copied!' : label}>
      <IconButton size="small" onClick={handleClick} aria-label={label}>
        <ContentCopyIcon fontSize="inherit" />
      </IconButton>
    </Tooltip>
  )
}

interface GlobalItemProps {
  global: ScriptGlobalResponse
}

function GlobalItem({ global: g }: GlobalItemProps) {
  return (
    <Box sx={{ mb: 1.5 }}>
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 0.5 }}>
        <Typography variant="body2" sx={{ fontWeight: 600 }}>
          {g.name}
        </Typography>
        <Typography variant="caption" color="textSecondary" sx={{ fontFamily: 'monospace' }}>
          {g.typeName}
        </Typography>
      </Box>
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 0.25 }}>
        {g.description}
      </Typography>
      {g.example && (
        <Box
          sx={{
            display: 'flex',
            alignItems: 'center',
            mt: 0.5,
            backgroundColor: 'action.hover',
            borderRadius: 1,
            px: 1,
            py: 0.25,
          }}
        >
          <Typography
            variant="caption"
            sx={{ fontFamily: 'monospace', flex: 1, wordBreak: 'break-all' }}
          >
            {g.example}
          </Typography>
          <CopyButton text={g.example} label="Copy example" />
        </Box>
      )}
    </Box>
  )
}

interface HostMemberItemProps {
  member: ScriptHostMemberResponse
}

function HostMemberItem({ member: m }: HostMemberItemProps) {
  return (
    <Box sx={{ mb: 1.5 }}>
      <Box
        sx={{
          display: 'flex',
          alignItems: 'flex-start',
          mt: 0.25,
          backgroundColor: 'action.hover',
          borderRadius: 1,
          px: 1,
          py: 0.25,
        }}
      >
        <Typography
          variant="caption"
          sx={{ fontFamily: 'monospace', flex: 1, wordBreak: 'break-all' }}
        >
          {m.signature}
        </Typography>
        <CopyButton text={m.signature} label="Copy signature" />
      </Box>
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 0.25 }}>
        {m.description}
      </Typography>
    </Box>
  )
}

function CheatsheetSkeleton() {
  return (
    <Box>
      {[0, 1, 2].map((i) => (
        <Box key={i} sx={{ mb: 1 }}>
          <Skeleton variant="rectangular" height={40} sx={{ borderRadius: 1 }} />
        </Box>
      ))}
    </Box>
  )
}

export interface CSharpScriptCheatsheetProps {
  enabled?: boolean
}

export function CSharpScriptCheatsheet({ enabled = true }: CSharpScriptCheatsheetProps) {
  const [search, setSearch] = useState('')
  const { data, isLoading, isError } = useWorkflowScriptingMetadata({ enabled })

  if (!enabled) return null

  if (isLoading || isError || !data) {
    if (isError) {
      return (
        <Alert severity="error" sx={{ m: 1 }}>
          Failed to load scripting reference. Please try again.
        </Alert>
      )
    }
    return (
      <Box sx={{ p: 1 }}>
        <CheatsheetSkeleton />
      </Box>
    )
  }

  return <CheatsheetContent data={data} search={search} onSearchChange={setSearch} />
}

interface CheatsheetContentProps {
  data: {
    globals: import('../../../../contracts/generated/automations').ScriptGlobalResponse[]
    imports: string[]
    referencedAssemblies: string[]
    hostMembers: import('../../../../contracts/generated/automations').ScriptHostMemberResponse[]
  }
  search: string
  onSearchChange: (v: string) => void
}

function CheatsheetContent({ data, search, onSearchChange }: CheatsheetContentProps) {
  const visibleGlobals = useMemo(() => {
    if (!search) return data.globals
    const term = search.toLowerCase()
    return data.globals.filter(
      (g) =>
        g.name.toLowerCase().includes(term) ||
        g.typeName.toLowerCase().includes(term) ||
        g.description.toLowerCase().includes(term),
    )
  }, [data.globals, search])

  const visibleMembers = useMemo(() => {
    if (!search) return data.hostMembers
    const term = search.toLowerCase()
    return data.hostMembers.filter(
      (m) =>
        m.name.toLowerCase().includes(term) ||
        m.signature.toLowerCase().includes(term) ||
        m.description.toLowerCase().includes(term),
    )
  }, [data.hostMembers, search])

  return (
    <Box>
      <Box sx={{ px: 1, pb: 1 }}>
        <TextField
          size="small"
          fullWidth
          placeholder="Search globals and host members…"
          value={search}
          onChange={(e) => onSearchChange(e.target.value)}
          slotProps={{
            input: {
              startAdornment: (
                <InputAdornment position="start">
                  <SearchIcon fontSize="small" />
                </InputAdornment>
              ),
            },
            htmlInput: { 'aria-label': 'search cheatsheet' },
          }}
        />
      </Box>

      <Accordion defaultExpanded disableGutters>
        <AccordionSummary expandIcon={<ExpandMoreIcon />}>
          <Typography variant="subtitle2">Globals</Typography>
        </AccordionSummary>
        <AccordionDetails>
          {visibleGlobals.length > 0 ? (
            visibleGlobals.map((g) => (
              <GlobalItem key={g.name} global={g} />
            ))
          ) : (
            <Typography variant="caption" color="textSecondary">
              No globals match your search.
            </Typography>
          )}
        </AccordionDetails>
      </Accordion>

      <Accordion defaultExpanded disableGutters>
        <AccordionSummary expandIcon={<ExpandMoreIcon />}>
          <Typography variant="subtitle2">Auto-imported namespaces</Typography>
        </AccordionSummary>
        <AccordionDetails>
          <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 0.5 }}>
            {data.imports.length > 0 ? (
              data.imports.map((ns) => (
                <Chip key={ns} label={ns} size="small" variant="outlined" sx={{ fontFamily: 'monospace', fontSize: 11 }} />
              ))
            ) : (
              <Typography variant="caption" color="textSecondary">
                No namespaces.
              </Typography>
            )}
          </Box>
        </AccordionDetails>
      </Accordion>

      <Accordion defaultExpanded disableGutters>
        <AccordionSummary expandIcon={<ExpandMoreIcon />}>
          <Typography variant="subtitle2">Referenced assemblies</Typography>
        </AccordionSummary>
        <AccordionDetails>
          <Box sx={{ display: 'flex', flexWrap: 'wrap', gap: 0.5 }}>
            {data.referencedAssemblies.length > 0 ? (
              data.referencedAssemblies.map((asm) => (
                <Chip key={asm} label={asm} size="small" variant="outlined" sx={{ fontFamily: 'monospace', fontSize: 11 }} />
              ))
            ) : (
              <Typography variant="caption" color="textSecondary">
                No referenced assemblies.
              </Typography>
            )}
          </Box>
        </AccordionDetails>
      </Accordion>

      <Accordion defaultExpanded disableGutters>
        <AccordionSummary expandIcon={<ExpandMoreIcon />}>
          <Typography variant="subtitle2">Host services (IScriptHostServices)</Typography>
        </AccordionSummary>
        <AccordionDetails>
          {visibleMembers.length > 0 ? (
            visibleMembers.map((m) => (
              <HostMemberItem key={m.name} member={m} />
            ))
          ) : (
            <Typography variant="caption" color="textSecondary">
              No host members match your search.
            </Typography>
          )}
        </AccordionDetails>
      </Accordion>
    </Box>
  )
}
