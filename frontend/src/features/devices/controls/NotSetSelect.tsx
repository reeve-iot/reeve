import Box from '@mui/material/Box'
import MenuItem from '@mui/material/MenuItem'
import TextField, { type TextFieldProps } from '@mui/material/TextField'
import type { ReactNode } from 'react'

export interface NotSetSelectOption {
  value: string
  label: ReactNode
}

type NotSetSelectProps = Omit<TextFieldProps, 'select' | 'children' | 'value' | 'variant'> & {
  value: string
  options: readonly NotSetSelectOption[]
  placeholder?: string
}

export function NotSetSelect({
  value,
  options,
  placeholder = 'Not set',
  slotProps,
  ...rest
}: NotSetSelectProps) {
  const select = slotProps?.select
  return (
    <TextField
      {...rest}
      select
      value={value}
      slotProps={{
        ...slotProps,
        select: {
          ...(typeof select === 'object' ? select : {}),
          displayEmpty: true,
          renderValue: (v: unknown) =>
            v === '' ? (
              <Box component="span" sx={{ color: 'text.secondary' }}>
                {placeholder}
              </Box>
            ) : (
              (options.find((option) => option.value === v)?.label ?? String(v))
            ),
        },
      }}
    >
      {options.map((option) => (
        <MenuItem key={option.value} value={option.value}>
          {option.label}
        </MenuItem>
      ))}
    </TextField>
  )
}
