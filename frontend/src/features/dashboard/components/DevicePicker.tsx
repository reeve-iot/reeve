import React from 'react';
import { useQuery } from '@tanstack/react-query';
import {
  FormControl,
  InputLabel,
  Select,
  MenuItem,
  CircularProgress,
  type SelectChangeEvent
} from '@mui/material';
import { filterDevicesByCapability } from './bindingCapabilityMatch';
import { typedDevicesQueryOptions } from '../../devices/typedDevicesQuery';

interface DevicePickerProps {
  value: string;
  onChange: (value: string) => void;
  label?: string;
  required?: boolean;
  capability?: string;
  disabled?: boolean;
  fullWidth?: boolean;
  size?: 'small' | 'medium';
}

export const DevicePicker: React.FC<DevicePickerProps> = ({
  value,
  onChange,
  label = 'Select device',
  required = false,
  capability,
  disabled = false,
  fullWidth = true,
  size = 'small'
}) => {
  const { data: devices, isLoading } = useQuery(typedDevicesQueryOptions);

  const filteredDevices = React.useMemo(
    () => (devices ? filterDevicesByCapability(devices, capability) : []),
    [devices, capability]
  );

  const handleChange = (event: SelectChangeEvent) => {
    onChange(event.target.value);
  };

  const labelId = React.useId();

  return (
    <FormControl
      fullWidth={fullWidth}
      size={size}
      required={required}
      disabled={disabled || isLoading}
    >
      <InputLabel id={labelId}>{label}</InputLabel>
      <Select
        labelId={labelId}
        value={value}
        label={label}
        onChange={handleChange}
        startAdornment={isLoading ? <CircularProgress size={20} sx={{ mr: 1 }} /> : null}
      >
        {filteredDevices.map((device) => (
          <MenuItem key={device.id} value={device.id}>
            {device.friendlyName}
          </MenuItem>
        ))}
        {filteredDevices.length === 0 && !isLoading && (
          <MenuItem disabled value="">
            No devices found {capability ? `with ${capability}` : ''}
          </MenuItem>
        )}
      </Select>
    </FormControl>
  );
};
