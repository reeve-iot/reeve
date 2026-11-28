import React, { Suspense } from 'react'
import {
  Box,
  CircularProgress,
  Dialog,
  DialogContent,
  DialogTitle,
  IconButton,
  Typography,
} from '@mui/material'
import CloseIcon from '@mui/icons-material/Close'
import { CSharpScriptCheatsheet } from './CSharpScriptCheatsheet'
import type { ScriptCompletionData } from './csharpCompletions'

const CSharpCodeEditor = React.lazy(() => import('./CSharpCodeEditor'))

function EditorFallback() {
  return (
    <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'center', height: '100%' }}>
      <CircularProgress size={32} />
    </Box>
  )
}

export interface CSharpCodeEditorDialogProps {
  open: boolean
  value: string
  onChange: (next: string) => void
  onClose: () => void
  blockDisplayName?: string
  completion?: ScriptCompletionData
}

export function CSharpCodeEditorDialog({
  open,
  value,
  onChange,
  onClose,
  blockDisplayName,
  completion,
}: CSharpCodeEditorDialogProps) {
  return (
    <Dialog
      open={open}
      onClose={onClose}
      maxWidth="lg"
      fullWidth
      slotProps={{
        paper: {
          sx: {
            height: '80vh',
            display: 'flex',
            flexDirection: 'column',
          },
        },
      }}
    >
      <DialogTitle
        sx={{
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'space-between',
          pb: 1,
          borderBottom: '1px solid',
          borderColor: 'divider',
        }}
      >
        <Typography variant="h6" component="span">
          {blockDisplayName ? `${blockDisplayName} — C# script` : 'C# script editor'}
        </Typography>
        <IconButton
          edge="end"
          aria-label="Close editor dialog"
          onClick={onClose}
          size="small"
        >
          <CloseIcon />
        </IconButton>
      </DialogTitle>

      <DialogContent
        sx={{
          display: 'flex',
          flexDirection: 'row',
          gap: 2,
          p: 2,
          flex: 1,
          minHeight: 0,
          overflow: 'hidden',
        }}
      >
        <Box
          sx={{
            flex: '0 0 60%',
            display: 'flex',
            flexDirection: 'column',
            minHeight: 0,
            '& > div': { flex: 1, minHeight: 0 },
          }}
        >
          <Suspense fallback={<EditorFallback />}>
            <CSharpCodeEditor
              value={value}
              onChange={onChange}
              height="100%"
              ariaLabel="C# script (expanded)"
              completion={completion}
            />
          </Suspense>
        </Box>

        <Box
          sx={{
            flex: '0 0 40%',
            overflowY: 'auto',
            borderLeft: '1px solid',
            borderColor: 'divider',
            pl: 2,
          }}
        >
          <CSharpScriptCheatsheet enabled={open} />
        </Box>
      </DialogContent>
    </Dialog>
  )
}
