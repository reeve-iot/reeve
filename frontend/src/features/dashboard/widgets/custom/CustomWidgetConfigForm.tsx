import React from 'react';
import {
  Box,
  TextField,
  Switch,
  FormControlLabel,
  FormControl,
  InputLabel,
  Select,
  MenuItem,
  Typography,
  Stack,
  IconButton,
  Paper,
  Grid
} from '@mui/material';
import DeleteIcon from '@mui/icons-material/Delete';
import AddIcon from '@mui/icons-material/Add';
import { DevicePicker } from '../../components/DevicePicker';
import { RoomPicker } from '../../components/RoomPicker';
import { DecimalField } from '../../../../components/DecimalField';
import { ErrorBoundary } from '../../../../components/ErrorBoundary';

export interface JSONSchema {
  type?: 'string' | 'number' | 'integer' | 'boolean' | 'object' | 'array';
  properties?: Record<string, JSONSchema>;
  items?: JSONSchema;
  enum?: unknown[];
  title?: string;
  description?: string;
  default?: unknown;
  format?: 'device-id' | 'room-id' | 'color' | 'duration' | string;
  required?: string[];
}

interface CustomWidgetConfigFormProps {
  schema: JSONSchema;
  value: Record<string, unknown>;
  onChange: (value: Record<string, unknown>) => void;
}

export const CustomWidgetConfigForm: React.FC<CustomWidgetConfigFormProps> = ({
  schema,
  value,
  onChange
}) => {
  const handleFieldChange = (key: string, fieldValue: unknown) => {
    onChange({ ...value, [key]: fieldValue });
  };

  if (!schema || schema.type !== 'object') {
    return (
      <Paper sx={{ p: 2, bgcolor: 'error.lighter', color: 'error.main' }}>
        <Typography variant="body2">Invalid config schema: root must be type "object"</Typography>
      </Paper>
    );
  }

  return (
    <ErrorBoundary
      fallback={
        <Paper sx={{ p: 2, bgcolor: 'error.lighter', color: 'error.main' }}>
          <Typography variant="body2">Error rendering config form</Typography>
        </Paper>
      }
    >
      <Stack spacing={2} sx={{ mt: 1 }}>
        {Object.entries(schema.properties || {}).map(([key, fieldSchema]) => (
          <SchemaField
            key={key}
            name={key}
            schema={fieldSchema}
            value={value?.[key]}
            onChange={(val) => handleFieldChange(key, val)}
            required={schema.required?.includes(key)}
          />
        ))}
      </Stack>
    </ErrorBoundary>
  );
};

interface SchemaFieldProps {
  name: string;
  schema: JSONSchema;
  value: unknown;
  onChange: (value: unknown) => void;
  required?: boolean;
}

const SchemaField: React.FC<SchemaFieldProps> = ({
  name,
  schema,
  value,
  onChange,
  required
}) => {
  const label = schema.title || name;
  const description = schema.description;
  const enumLabelId = React.useId();

  const currentValue = value !== undefined ? value : schema.default;

  if (schema.format === 'device-id') {
    return (
      <DevicePicker
        value={(currentValue as string) || ''}
        onChange={onChange}
        label={label}
        required={required}
      />
    );
  }

  if (schema.format === 'room-id') {
    return (
      <RoomPicker
        value={(currentValue as string) || ''}
        onChange={onChange}
        label={label}
        required={required}
      />
    );
  }

  if (schema.format === 'color') {
    return (
      <TextField
        fullWidth
        size="small"
        label={label}
        type="color"
        value={currentValue || '#000000'}
        onChange={(e) => onChange(e.target.value)}
        helperText={description}
        slotProps={{ inputLabel: { shrink: true } }}
      />
    );
  }

  if (schema.format === 'duration') {
    return (
      <DurationField
        label={label}
        value={currentValue as string | number}
        onChange={onChange}
        description={description}
        required={required}
      />
    );
  }

  if (schema.enum) {
    return (
      <FormControl fullWidth size="small" required={required}>
        <InputLabel id={enumLabelId}>{label}</InputLabel>
        <Select
          labelId={enumLabelId}
          value={currentValue || ''}
          label={label}
          onChange={(e) => onChange(e.target.value)}
        >
          {schema.enum.map((option) => (
            <MenuItem key={option as React.Key} value={option as string | number}>
              {String(option)}
            </MenuItem>
          ))}
        </Select>
        {description && <Typography variant="caption" sx={{ mt: 0.5, display: 'block' }} color="textSecondary">{description}</Typography>}
      </FormControl>
    );
  }

  switch (schema.type) {
    case 'string':
      return (
        <TextField
          fullWidth
          size="small"
          label={label}
          value={currentValue || ''}
          onChange={(e) => onChange(e.target.value)}
          required={required}
          helperText={description}
        />
      );
    case 'number':
      return (
        <DecimalField
          fullWidth
          size="small"
          label={label}
          value={typeof currentValue === 'number' ? currentValue : null}
          onChange={(next) => onChange(next ?? undefined)}
          required={required}
          helperText={description}
        />
      );
    case 'integer':
      return (
        <TextField
          fullWidth
          size="small"
          label={label}
          type="number"
          value={currentValue ?? ''}
          onChange={(e) => onChange(e.target.value === '' ? undefined : Number(e.target.value))}
          required={required}
          helperText={description}
        />
      );
    case 'boolean':
      return (
        <FormControlLabel
          control={
            <Switch
              checked={!!currentValue}
              onChange={(e) => onChange(e.target.checked)}
            />
          }
          label={
            <Box>
              <Typography variant="body2">{label}</Typography>
              {description && <Typography variant="caption" color="textSecondary">{description}</Typography>}
            </Box>
          }
        />
      );
    case 'object': {
      const objValue = (currentValue && typeof currentValue === 'object' && !Array.isArray(currentValue))
        ? (currentValue as Record<string, unknown>)
        : {};
      return (
        <Paper variant="outlined" sx={{ p: 2 }}>
          <Typography variant="subtitle2" gutterBottom>{label}</Typography>
          {description && <Typography variant="caption" sx={{ display: 'block', mb: 1 }} color="textSecondary">{description}</Typography>}
          <Stack spacing={2}>
            {Object.entries(schema.properties || {}).map(([key, subSchema]) => (
              <SchemaField
                key={key}
                name={key}
                schema={subSchema}
                value={objValue[key]}
                onChange={(val) => onChange({ ...objValue, [key]: val })}
                required={schema.required?.includes(key)}
              />
            ))}
          </Stack>
        </Paper>
      );
    }
    case 'array': {
      const items = Array.isArray(currentValue) ? currentValue : [];
      return (
        <Paper variant="outlined" sx={{ p: 2 }}>
          <Box sx={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', mb: 1 }}>
            <Typography variant="subtitle2">{label}</Typography>
            <IconButton size="small" color="primary" onClick={() => onChange([...items, schema.items?.default ?? (schema.items?.type === 'object' ? {} : '')])}>
              <AddIcon fontSize="small" />
            </IconButton>
          </Box>
          {description && <Typography variant="caption" sx={{ display: 'block', mb: 1 }} color="textSecondary">{description}</Typography>}
          <Stack spacing={1}>
            {items.map((item: unknown, index: number) => (
              <Box key={index} sx={{ display: 'flex', gap: 1, alignItems: 'flex-start' }}>
                <Box sx={{ flex: 1 }}>
                  <SchemaField
                    name={`${name}[${index}]`}
                    schema={schema.items || {}}
                    value={item}
                    onChange={(val) => {
                      const newItems = [...items];
                      newItems[index] = val;
                      onChange(newItems);
                    }}
                  />
                </Box>
                <IconButton size="small" color="error" onClick={() => onChange(items.filter((_: unknown, i: number) => i !== index))}>
                  <DeleteIcon fontSize="small" />
                </IconButton>
              </Box>
            ))}
          </Stack>
        </Paper>
      );
    }
    default:
      return null;
  }
};

interface DurationFieldProps {
  label: string;
  value: string | number;
  onChange: (value: number) => void;
  description?: string;
  required?: boolean;
}

const DurationField: React.FC<DurationFieldProps> = ({
  label,
  value,
  onChange,
  description,
  required
}) => {
  const totalSeconds = typeof value === 'string' ? Number.parseInt(value, 10) || 0 : value || 0;

  const h = Math.floor(totalSeconds / 3600);
  const m = Math.floor((totalSeconds % 3600) / 60);
  const s = totalSeconds % 60;

  const updateDuration = (newH: number, newM: number, newS: number) => {
    onChange(newH * 3600 + newM * 60 + newS);
  };

  return (
    <Box>
      <Typography variant="body2" color="textSecondary" gutterBottom>{label} {required && '*'}</Typography>
      <Grid container spacing={1}>
        <Grid size={4}>
          <TextField
            label="H"
            type="number"
            size="small"
            value={h}
            onChange={(e) => updateDuration(Number(e.target.value), m, s)}
            fullWidth
          />
        </Grid>
        <Grid size={4}>
          <TextField
            label="M"
            type="number"
            size="small"
            value={m}
            onChange={(e) => updateDuration(h, Number(e.target.value), s)}
            fullWidth
          />
        </Grid>
        <Grid size={4}>
          <TextField
            label="S"
            type="number"
            size="small"
            value={s}
            onChange={(e) => updateDuration(h, m, Number(e.target.value))}
            fullWidth
          />
        </Grid>
      </Grid>
      {description && <Typography variant="caption" color="textSecondary">{description}</Typography>}
    </Box>
  );
};
