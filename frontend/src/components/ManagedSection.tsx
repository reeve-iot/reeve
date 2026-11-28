import Box from '@mui/material/Box'
import Checkbox, { type CheckboxProps } from '@mui/material/Checkbox'
import Switch, { type SwitchProps } from '@mui/material/Switch'
import TextField, { type TextFieldProps } from '@mui/material/TextField'
import type { SxProps, Theme } from '@mui/material/styles'
import type { ReactNode } from 'react'
import { ManagedReadOnlyContext, useManagedReadOnly } from '../lib/managedReadOnly'

const managedReadOnlySx = (theme: Theme) => ({
  '& .MuiInputBase-root': {
    backgroundColor: theme.vars.palette.surface.inset,
    color: theme.vars.palette.text.primary,
  },
  '& .MuiInputBase-input.Mui-disabled': {
    WebkitTextFillColor: theme.vars.palette.text.secondary,
  },
  '& .MuiOutlinedInput-notchedOutline, & .MuiOutlinedInput-root:hover .MuiOutlinedInput-notchedOutline, & .MuiOutlinedInput-root.Mui-disabled .MuiOutlinedInput-notchedOutline':
    {
      borderColor: theme.vars.palette.divider,
      borderStyle: 'dashed',
    },
  '& .MuiOutlinedInput-root.Mui-focused .MuiOutlinedInput-notchedOutline': {
    borderColor: theme.vars.palette.text.secondary,
    borderStyle: 'dashed',
    borderWidth: 1,
  },
  '& .MuiInputLabel-root.Mui-focused, & .MuiInputLabel-root.Mui-disabled': {
    color: theme.vars.palette.text.secondary,
  },
  '& .MuiCheckbox-root.Mui-disabled, & .MuiRadio-root.Mui-disabled': {
    color: theme.vars.palette.text.secondary,
  },
  '& .MuiFormControlLabel-label.Mui-disabled': {
    color: theme.vars.palette.text.primary,
  },
  '& .MuiSwitch-switchBase.Mui-disabled.Mui-checked': {
    color: theme.vars.palette.text.secondary,
  },
  '& .MuiSwitch-switchBase.Mui-disabled.Mui-checked + .MuiSwitch-track': {
    backgroundColor: theme.vars.palette.text.secondary,
    opacity: 0.3,
  },
})

export function ManagedSection({
  managed,
  children,
  sx,
}: {
  managed: boolean
  children: ReactNode
  sx?: SxProps<Theme>
}) {
  return (
    <ManagedReadOnlyContext value={managed}>
      <Box
        data-managed-readonly={managed ? 'true' : undefined}
        sx={[managed && managedReadOnlySx, ...(Array.isArray(sx) ? sx : sx ? [sx] : [])]}
      >
        {children}
      </Box>
    </ManagedReadOnlyContext>
  )
}

type InputSlotProps = NonNullable<TextFieldProps['slotProps']>['input']

function readOnlyInput(input: InputSlotProps): InputSlotProps {
  if (typeof input === 'function') return (ownerState) => ({ ...input(ownerState), readOnly: true })
  return { ...input, readOnly: true }
}

export function ManagedTextField({ slotProps, ...props }: TextFieldProps) {
  const managed = useManagedReadOnly()
  return (
    <TextField
      {...props}
      slotProps={managed ? { ...slotProps, input: readOnlyInput(slotProps?.input) } : slotProps}
    />
  )
}

export function ManagedCheckbox({ disabled, ...props }: CheckboxProps) {
  const managed = useManagedReadOnly()
  return <Checkbox {...props} disabled={managed || disabled} />
}

export function ManagedSwitch({ disabled, ...props }: SwitchProps) {
  const managed = useManagedReadOnly()
  return <Switch {...props} disabled={managed || disabled} />
}
