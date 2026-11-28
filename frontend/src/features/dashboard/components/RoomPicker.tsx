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
import { apiClient } from '../../../lib/api';
import { queryKeys } from '../../../lib/queryKeys';

interface RoomPickerProps {
  value: string;
  onChange: (value: string) => void;
  label?: string;
  required?: boolean;
  disabled?: boolean;
  fullWidth?: boolean;
  size?: 'small' | 'medium';
}

export const RoomPicker: React.FC<RoomPickerProps> = ({
  value,
  onChange,
  label = 'Select room',
  required = false,
  disabled = false,
  fullWidth = true,
  size = 'small'
}) => {
  const { data: rooms, isLoading } = useQuery({
    queryKey: queryKeys.rooms,
    queryFn: ({ signal }) => apiClient.rooms.list(signal),
  });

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
        {rooms?.map((room) => (
          <MenuItem key={room.id} value={room.id}>
            {room.name}
          </MenuItem>
        ))}
        {(!rooms || rooms.length === 0) && !isLoading && (
          <MenuItem disabled value="">
            No rooms found
          </MenuItem>
        )}
      </Select>
    </FormControl>
  );
};
