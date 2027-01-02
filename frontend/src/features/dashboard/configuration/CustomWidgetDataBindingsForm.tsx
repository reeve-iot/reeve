import React from 'react';
import {
  Stack,
  Typography,
  Box,
  TextField,
  FormControl,
  InputLabel,
  Select,
  MenuItem,
  Checkbox,
  ListItemText,
  type SelectChangeEvent,
} from '@mui/material';
import { useQuery } from '@tanstack/react-query';
import { apiClient } from '../../../lib/api';
import { queryKeys } from '../../../lib/queryKeys';
import { DevicePicker } from '../components/DevicePicker';
import { RoomPicker } from '../components/RoomPicker';
import { DecimalField } from '../../../components/DecimalField';
import { filterDevicesByCapability } from '../components/bindingCapabilityMatch';
import { useDevices } from '../../devices/deviceTable';
import { deviceListQueryOptions } from '../../devices/typedDevicesQuery';
import { pluralize } from '../../../lib/plural';

export interface DataBindingDefinition {
  name: string;
  type: 'Device' | 'DeviceList' | 'Room' | 'UtilityMeter' | 'Scene' | 'Number' | 'String';
  required: boolean;
  capability?: string;
}

interface CustomWidgetDataBindingsFormProps {
  definitions: DataBindingDefinition[];
  value: Record<string, unknown>;
  onChange: (value: Record<string, unknown>) => void;
}

export const CustomWidgetDataBindingsForm: React.FC<CustomWidgetDataBindingsFormProps> = ({
  definitions,
  value,
  onChange
}) => {
  const handleBindingChange = (name: string, bindingValue: unknown) => {
    onChange({ ...value, [name]: bindingValue });
  };

  if (!definitions || definitions.length === 0) return null;

  return (
    <Box sx={{ mt: 2 }}>
      <Typography variant="subtitle2" gutterBottom sx={{ fontWeight: 600 }}>
        Data bindings
      </Typography>
      <Stack spacing={2} sx={{ mt: 1 }}>
        {definitions.map((def) => (
          <BindingField
            key={def.name}
            definition={def}
            value={value?.[def.name]}
            onChange={(val) => handleBindingChange(def.name, val)}
          />
        ))}
      </Stack>
    </Box>
  );
};

interface BindingFieldProps {
  definition: DataBindingDefinition;
  value: unknown;
  onChange: (value: unknown) => void;
}

const BindingField: React.FC<BindingFieldProps> = ({
  definition,
  value,
  onChange
}) => {
  const { name, type, required, capability } = definition;

  const labelId = React.useId();

  const { data: scenes } = useQuery({
    queryKey: queryKeys.scenes,
    queryFn: () => apiClient.scenes.list(),
    enabled: type === 'Scene',
  });

  const { data: devices } = useDevices({
    ...deviceListQueryOptions,
    enabled: type === 'DeviceList',
  });

  switch (type) {
    case 'Device':
      return (
        <DevicePicker
          value={(value as string) || ''}
          onChange={onChange}
          label={name}
          required={required}
          capability={capability}
        />
      );

    case 'DeviceList': {
      const selectedIds = Array.isArray(value) ? value : [];
      const handleChange = (event: SelectChangeEvent<string[]>) => {
        const val = event.target.value;
        onChange(typeof val === 'string' ? val.split(',') : val);
      };

      const selectableDevices = filterDevicesByCapability(devices ?? [], capability);

      return (
        <FormControl fullWidth size="small" required={required}>
          <InputLabel id={labelId}>{name}</InputLabel>
          <Select
            labelId={labelId}
            multiple
            value={selectedIds}
            onChange={handleChange}
            label={name}
            renderValue={(selected) => {
              if (selected.length === 0) return <em>None</em>;
              return `${pluralize(selected.length, 'device')} selected`;
            }}
          >
            {selectableDevices.map((d) => (
              <MenuItem key={d.id} value={d.id}>
                <Checkbox checked={selectedIds.includes(d.id)} size="small" />
                <ListItemText primary={d.friendlyName} secondary={d.categoryName} />
              </MenuItem>
            ))}
          </Select>
        </FormControl>
      );
    }

    case 'Room':
      return (
        <RoomPicker
          value={(value as string) || ''}
          onChange={onChange}
          label={name}
          required={required}
        />
      );

    case 'Scene':
      return (
        <FormControl fullWidth size="small" required={required}>
          <InputLabel id={labelId}>{name}</InputLabel>
          <Select
            labelId={labelId}
            value={value || ''}
            label={name}
            onChange={(e) => onChange(e.target.value)}
          >
            {scenes?.map((s) => (
              <MenuItem key={s.id} value={s.id}>
                {s.name}
              </MenuItem>
            ))}
          </Select>
        </FormControl>
      );

    case 'Number':
      return (
        <DecimalField
          fullWidth
          size="small"
          label={name}
          value={typeof value === 'number' ? value : null}
          onChange={(next) => onChange(next ?? undefined)}
          required={required}
        />
      );

    case 'String':
      return (
        <TextField
          fullWidth
          size="small"
          label={name}
          value={value || ''}
          onChange={(e) => onChange(e.target.value)}
          required={required}
        />
      );

    default:
      return null;
  }
};
