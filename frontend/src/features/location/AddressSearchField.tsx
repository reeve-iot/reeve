import { useState } from 'react'
import Autocomplete from '@mui/material/Autocomplete'
import TextField from '@mui/material/TextField'
import type { SxProps, Theme } from '@mui/material/styles'

import { useAddressSearch, type GeocodeResult } from './useAddressSearch'

const DEFAULT_LABEL = 'Search for an address or place'
const DEFAULT_PLACEHOLDER = 'e.g. Kraków, Floriańska 3'

export interface AddressSearchFieldProps {
  onSelect: (result: GeocodeResult) => void
  disabled?: boolean
  label?: string
  placeholder?: string
  helperText?: string
  sx?: SxProps<Theme>
  'data-testid'?: string
}

export function AddressSearchField({
  onSelect,
  disabled = false,
  label = DEFAULT_LABEL,
  placeholder = DEFAULT_PLACEHOLDER,
  helperText,
  sx,
  'data-testid': dataTestId = 'location-search-input',
}: AddressSearchFieldProps) {
  const [searchInput, setSearchInput] = useState('')
  const { results, isLoading, error } = useAddressSearch(disabled ? '' : searchInput)

  return (
    <Autocomplete<GeocodeResult, false, false, true>
      freeSolo
      size="small"
      disabled={disabled}
      options={results}
      loading={isLoading}
      filterOptions={(options) => options}
      getOptionLabel={(option) => (typeof option === 'string' ? option : option.displayName)}
      renderOption={(props, option) => {
        const { key, ...optionProps } = props as { key?: React.Key } & React.HTMLAttributes<HTMLLIElement>
        return (
          <li key={key} {...optionProps}>
            {option.displayName}
          </li>
        )
      }}
      onInputChange={(_event, newValue, reason) => {
        if (reason !== 'reset') {
          setSearchInput(newValue)
        }
      }}
      onChange={(_event, selected) => {
        if (selected && typeof selected !== 'string') {
          onSelect(selected)
        }
      }}
      renderInput={(params) => (
        <TextField
          {...params}
          label={label}
          placeholder={placeholder}
          error={error}
          helperText={
            error
              ? 'Address search is unavailable — pan the map or enter coordinates manually.'
              : helperText
          }
          data-testid={dataTestId}
        />
      )}
      sx={sx}
    />
  )
}
