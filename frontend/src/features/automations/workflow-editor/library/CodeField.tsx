import { Suspense, lazy, useState } from 'react'
import { Box, CircularProgress, IconButton, Tooltip, Typography } from '@mui/material'
import OpenInFullIcon from '@mui/icons-material/OpenInFull'
import type { ConfigFieldContext } from '@reeve-iot/workflow-mui'
import { fieldValueText } from './fieldValueText'
import { ownBlockName } from '../utils/storedBlocks'
import { CSharpCodeEditorDialog } from '../components/CSharpCodeEditorDialog'
import type { ScriptCompletionData } from '../components/csharpCompletions'

const LazyCSharpCodeEditor = lazy(() => import('../components/CSharpCodeEditor'))

export function CodeField({
  context, completion,
}: { context: ConfigFieldContext; completion: ScriptCompletionData }) {
  const { node, field, value, onChange, blockType } = context
  const [dialogOpen, setDialogOpen] = useState(false)
  const displayValue = fieldValueText(value) ?? field.defaultValue ?? ''

  return (
    <Box>
      <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', mb: 0.5 }}>
        <Typography variant="caption" color="textSecondary">
          {field.label}{field.required ? ' *' : ''}
        </Typography>
        <Tooltip title="Expand editor">
          <IconButton size="small" aria-label="Expand C# code editor" onClick={() => { setDialogOpen(true) }}>
            <OpenInFullIcon fontSize="small" />
          </IconButton>
        </Tooltip>
      </Box>
      <Suspense
        fallback={
          <Box sx={{ height: '160px', display: 'flex', alignItems: 'center', justifyContent: 'center', border: '1px solid', borderColor: 'divider', borderRadius: 1 }}>
            <CircularProgress size={20} />
          </Box>
        }
      >
        <LazyCSharpCodeEditor
          value={displayValue}
          onChange={(next) => { onChange(next) }}
          height="160px"
          ariaLabel="C# code"
          completion={completion}
        />
      </Suspense>
      {field.description && (
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 0.5 }}>
          {field.description}
        </Typography>
      )}
      <CSharpCodeEditorDialog
        open={dialogOpen}
        value={displayValue}
        onChange={(next) => { onChange(next) }}
        onClose={() => { setDialogOpen(false) }}
        blockDisplayName={ownBlockName(node) ?? blockType.displayName}
        completion={completion}
      />
    </Box>
  )
}
