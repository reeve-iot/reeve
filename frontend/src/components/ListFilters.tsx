import { useState } from 'react'
import Badge from '@mui/material/Badge'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Drawer from '@mui/material/Drawer'
import FormControl from '@mui/material/FormControl'
import Grid, { type GridProps } from '@mui/material/Grid'
import IconButton from '@mui/material/IconButton'
import InputAdornment from '@mui/material/InputAdornment'
import InputLabel from '@mui/material/InputLabel'
import Paper from '@mui/material/Paper'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import useMediaQuery from '@mui/material/useMediaQuery'
import CloseIcon from '@mui/icons-material/Close'
import SearchIcon from '@mui/icons-material/Search'
import TuneIcon from '@mui/icons-material/Tune'

const ALL = 'all'

export interface ListFilterField {
  id: string
  label: string
  value: string
  onChange: (value: string) => void
  options: ReadonlyArray<{ value: string; label: string }>
  allLabel: string
  gridSize: GridProps['size']
}

export interface ListFiltersProps {
  search: {
    value: string
    onChange: (value: string) => void
    placeholder: string
    phonePlaceholder?: string
    gridSize: GridProps['size']
  }
  fields: ReadonlyArray<ListFilterField>
  clear: { onClick: () => void; gridSize?: GridProps['size'] }
}

function FieldSelect({ field }: { field: ListFilterField }) {
  return (
    <FormControl fullWidth size="small">
      <InputLabel htmlFor={field.id}>{field.label}</InputLabel>
      <Select
        native
        value={field.value}
        onChange={(e) => field.onChange(e.target.value as string)}
        slotProps={{ input: { id: field.id } }}
        label={field.label}
      >
        <option value={ALL}>{field.allLabel}</option>
        {field.options.map((option) => (
          <option key={option.value} value={option.value}>
            {option.label}
          </option>
        ))}
      </Select>
    </FormControl>
  )
}

export function ListFilters({ search, fields, clear }: ListFiltersProps) {
  const phone = useMediaQuery((theme) => theme.breakpoints.down('sm'), { noSsr: true })
  const [sheetOpen, setSheetOpen] = useState(false)

  if (!phone) {
    return (
      <Paper elevation={1} sx={{ p: 3 }}>
        <Grid container spacing={2}>
          <Grid size={search.gridSize}>
            <TextField
              label="Search"
              value={search.value}
              onChange={(e) => search.onChange(e.target.value)}
              placeholder={search.placeholder}
              fullWidth
              size="small"
            />
          </Grid>
          {fields.map((field) => (
            <Grid key={field.id} size={field.gridSize}>
              <FieldSelect field={field} />
            </Grid>
          ))}
          {clear.gridSize !== undefined && (
            <Grid size={clear.gridSize}>
              <Button variant="outlined" fullWidth sx={{ height: '100%' }} onClick={clear.onClick}>
                Clear filters
              </Button>
            </Grid>
          )}
        </Grid>
      </Paper>
    )
  }

  const activeCount = fields.filter((field) => field.value !== ALL).length
  const closeSheet = () => setSheetOpen(false)

  return (
    <>
      <Stack direction="row" spacing={1} sx={{ alignItems: 'center' }}>
        <TextField
          value={search.value}
          onChange={(e) => search.onChange(e.target.value)}
          placeholder={search.phonePlaceholder ?? search.placeholder}
          fullWidth
          size="small"
          sx={{ '& .MuiInputBase-root': { minHeight: 44 } }}
          slotProps={{
            htmlInput: { 'aria-label': 'Search' },
            input: {
              startAdornment: (
                <InputAdornment position="start">
                  <SearchIcon fontSize="small" />
                </InputAdornment>
              ),
            },
          }}
        />
        <Badge badgeContent={activeCount} color="primary" sx={{ flexShrink: 0 }} slotProps={{ badge: { 'aria-hidden': true } }}>
          <Button
            variant="outlined"
            startIcon={<TuneIcon />}
            onClick={() => setSheetOpen(true)}
            aria-haspopup="dialog"
            aria-label={activeCount > 0 ? `Filters, ${activeCount} active` : 'Filters'}
            sx={{ minHeight: 44, whiteSpace: 'nowrap' }}
          >
            Filters
          </Button>
        </Badge>
      </Stack>

      <Drawer
        anchor="bottom"
        open={sheetOpen}
        onClose={closeSheet}
        sx={{ zIndex: (theme) => theme.zIndex.modal }}
        slotProps={{
          paper: {
            role: 'dialog',
            'aria-modal': true,
            'aria-label': 'Filters',
            sx: {
              borderTopLeftRadius: 20,
              borderTopRightRadius: 20,
              maxHeight: '85dvh',
              pb: 'env(safe-area-inset-bottom, 0px)',
            },
          },
        }}
      >
        <Box sx={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', px: 2, pt: 1, pb: 0.5 }}>
          <Typography variant="h6" component="h2">
            Filters
          </Typography>
          <IconButton onClick={closeSheet} aria-label="Close filters" edge="end">
            <CloseIcon />
          </IconButton>
        </Box>
        <Stack spacing={2} sx={{ p: 2, overflowY: 'auto' }}>
          {fields.map((field) => (
            <FieldSelect key={field.id} field={field} />
          ))}
        </Stack>
        <Stack direction="row" spacing={1} sx={{ p: 2, pt: 0 }}>
          <Button variant="outlined" fullWidth onClick={clear.onClick} sx={{ minHeight: 44 }}>
            Clear filters
          </Button>
          <Button variant="contained" fullWidth onClick={closeSheet} sx={{ minHeight: 44 }}>
            Done
          </Button>
        </Stack>
      </Drawer>
    </>
  )
}
