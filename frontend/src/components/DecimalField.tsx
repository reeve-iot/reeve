import { useState } from 'react'
import type { TextFieldProps } from '@mui/material/TextField'
import { ManagedTextField } from './ManagedSection'
import {
  DECIMAL_INVALID_MESSAGE,
  decimalRangeProblem,
  decimalTextProblem,
  formatDecimalInput,
  parseDecimal,
} from '../lib/decimal'
import { useReportDecimalProblem } from '../lib/decimalGuard'

type DecimalFieldProps = Omit<TextFieldProps, 'value' | 'defaultValue' | 'onChange' | 'type'> & {
  value: number | null
  onChange: (value: number | null) => void
  invalidMessage?: string
  min?: number | null
  max?: number | null
  step?: number | null
  locale?: string
}

export function DecimalField({
  value,
  onChange,
  invalidMessage,
  min,
  max,
  step,
  locale,
  required,
  error,
  helperText,
  slotProps,
  ...props
}: DecimalFieldProps) {
  const read = (raw: string): number | null =>
    raw.trim() === '' ? (required ? Number.NaN : null) : parseDecimal(raw, locale)
  const [text, setText] = useState(formatDecimalInput(value, locale))
  const [edited, setEdited] = useState(false)
  const [mountedOnNaN] = useState(Number.isNaN(value))
  const [shown, setShown] = useState<number | null>(value)
  if (!Object.is(shown, value)) {
    setShown(value)
    if (!Object.is(read(text), value)) setText(formatDecimalInput(value, locale))
  }

  const empty = text.trim() === ''
  const textProblem = empty ? null : decimalTextProblem(text, locale)
  const number = empty || textProblem ? null : parseDecimal(text, locale)
  const rangeProblem = number === null ? null : decimalRangeProblem(number, { min, max, step })
  const lostText = mountedOnNaN && !edited && empty
  useReportDecimalProblem(textProblem !== null || rangeProblem !== null || lostText)

  const message =
    textProblem !== null
      ? textProblem === DECIMAL_INVALID_MESSAGE
        ? (invalidMessage ?? textProblem)
        : textProblem
      : empty && required && (edited || lostText)
        ? 'Enter a value'
        : error
          ? null
          : lostText
            ? (invalidMessage ?? DECIMAL_INVALID_MESSAGE)
            : rangeProblem
  return (
    <ManagedTextField
      {...props}
      required={required}
      type="text"
      value={text}
      onChange={(event) => {
        setText(event.target.value)
        setEdited(true)
        onChange(read(event.target.value))
      }}
      error={message !== null || error}
      helperText={message ?? helperText}
      slotProps={{ ...slotProps, htmlInput: { inputMode: 'decimal', ...slotProps?.htmlInput } }}
    />
  )
}
