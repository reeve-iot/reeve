import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { CustomWidgetDataBindingsForm, type DataBindingDefinition } from './CustomWidgetDataBindingsForm';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { http, HttpResponse } from 'msw';
import { server } from '../../../../test/server';
import { testIds, devicesFixture, roomsFixture } from '../../../../test/fixtures';
import type { TypedDeviceSummary } from '../../../../contracts/typedDeviceContracts';

const queryClient = new QueryClient({
  defaultOptions: {
    queries: {
      retry: false,
      staleTime: 0,
      gcTime: 0
    }
  }
});

afterEach(() => {
  queryClient.clear();
});

const renderForm = (definitions: DataBindingDefinition[], value: Record<string, unknown>, onChange: (val: Record<string, unknown>) => void) => {
  return render(
    <QueryClientProvider client={queryClient}>
      <CustomWidgetDataBindingsForm definitions={definitions} value={value} onChange={onChange} />
    </QueryClientProvider>
  );
};

describe('CustomWidgetDataBindingsForm', () => {
  it('renders device picker for Device type', async () => {
    server.use(
      http.get('/api/devices', () => {
        return HttpResponse.json(devicesFixture);
      })
    );

    const definitions: DataBindingDefinition[] = [
      { name: 'mainDevice', type: 'Device', required: true }
    ];
    renderForm(definitions, { mainDevice: testIds.kitchenLight }, vi.fn());

    expect(await screen.findByText('Kitchen Light')).toBeInTheDocument();
    expect(screen.getAllByText(/mainDevice/i).length).toBeGreaterThan(0);
  });

  it('renders room picker for Room type', async () => {
    server.use(
      http.get('/api/rooms', () => {
        return HttpResponse.json(roomsFixture);
      })
    );

    const definitions: DataBindingDefinition[] = [
      { name: 'targetRoom', type: 'Room', required: true }
    ];
    renderForm(definitions, { targetRoom: testIds.kitchenRoom }, vi.fn());

    expect(await screen.findByText('Kitchen')).toBeInTheDocument();
    expect(screen.getAllByText(/targetRoom/i).length).toBeGreaterThan(0);
  });
});

describe('CustomWidgetDataBindingsForm capability filtering', () => {
  const powerOutlet: TypedDeviceSummary = {
    ...devicesFixture[2],
    friendlyName: 'Gniazdko Pralka',
    capabilities: undefined,
    availabilityDescriptor: {
      deviceType: 'Outlet',
      capabilities: [
        { key: 'outlet.power.power', kind: 'Number', controllable: false, label: 'Power', unit: 'watt', isCritical: false },
        { key: 'outlet.power.voltage', kind: 'Number', controllable: false, label: 'Voltage', unit: 'volt', isCritical: false },
      ],
    },
  };

  const thermostat: TypedDeviceSummary = {
    ...devicesFixture[1],
    friendlyName: 'Termostat Salon',
    capabilities: undefined,
    availabilityDescriptor: {
      deviceType: 'Climate',
      capabilities: [
        { key: 'climate.currentTemperature', kind: 'Number', controllable: false, label: 'Current temperature', unit: 'celsius', isCritical: false },
      ],
    },
  };

  const serveDevices = (devices: TypedDeviceSummary[]) => {
    server.use(http.get('/api/devices', () => HttpResponse.json(devices)));
  };

  it('offers an outlet.power.power device for a Device binding asking for sensor.power', async () => {
    serveDevices([powerOutlet, thermostat]);

    renderForm([{ name: 'meter', type: 'Device', required: true, capability: 'sensor.power' }], {}, vi.fn());

    await userEvent.click(await screen.findByRole('combobox', { name: /meter/i }));

    expect(await screen.findByRole('option', { name: 'Gniazdko Pralka' })).toBeInTheDocument();
    expect(screen.queryByText(/No devices found/i)).not.toBeInTheDocument();
  });

  it('keeps a Device binding from offering a device that measures no watts', async () => {
    serveDevices([thermostat]);

    renderForm([{ name: 'meter', type: 'Device', required: true, capability: 'sensor.power' }], {}, vi.fn());

    await userEvent.click(await screen.findByRole('combobox', { name: /meter/i }));

    expect(screen.queryByRole('option', { name: 'Termostat Salon' })).not.toBeInTheDocument();
    expect(await screen.findByText(/No devices found/i)).toBeInTheDocument();
  });

  it('applies the same capability filter to a DeviceList binding', async () => {
    serveDevices([powerOutlet, thermostat]);

    renderForm([{ name: 'extraMeters', type: 'DeviceList', required: false, capability: 'sensor.power' }], {}, vi.fn());

    await userEvent.click(await screen.findByRole('combobox', { name: /extraMeters/i }));

    expect(await screen.findByRole('option', { name: /Gniazdko Pralka/ })).toBeInTheDocument();
    expect(screen.queryByRole('option', { name: /Termostat Salon/ })).not.toBeInTheDocument();
  });

  it('lists every device for a DeviceList binding that names no capability', async () => {
    serveDevices([powerOutlet, thermostat]);

    renderForm([{ name: 'anyDevices', type: 'DeviceList', required: false }], {}, vi.fn());

    await userEvent.click(await screen.findByRole('combobox', { name: /anyDevices/i }));

    expect(await screen.findByRole('option', { name: /Gniazdko Pralka/ })).toBeInTheDocument();
    expect(await screen.findByRole('option', { name: /Termostat Salon/ })).toBeInTheDocument();
  });
});

describe('CustomWidgetDataBindingsForm binding labels', () => {
  const bindingCases: ReadonlyArray<{ type: DataBindingDefinition['type']; name: string }> = [
    { type: 'Device', name: 'meter' },
    { type: 'DeviceList', name: 'extraMeters' },
    { type: 'Room', name: 'targetRoom' },
    { type: 'Scene', name: 'nightScene' },
  ];

  it.each(bindingCases)('names the $type binding control after the binding', async ({ type, name }) => {
    server.use(
      http.get('/api/devices', () => HttpResponse.json(devicesFixture)),
      http.get('/api/rooms', () => HttpResponse.json(roomsFixture)),
      http.get('/api/scenes', () => HttpResponse.json([])),
    );

    renderForm([{ name, type, required: true }], {}, vi.fn());

    expect(await screen.findByRole('combobox', { name: new RegExp(name, 'i') })).toBeInTheDocument();
  });

  it('gives two bindings of the same type distinct controls', async () => {
    server.use(http.get('/api/devices', () => HttpResponse.json(devicesFixture)));

    renderForm(
      [
        { name: 'primaryMeter', type: 'Device', required: true },
        { name: 'backupMeter', type: 'Device', required: false },
      ],
      {},
      vi.fn(),
    );

    const primary = await screen.findByRole('combobox', { name: /primaryMeter/i });
    const backup = await screen.findByRole('combobox', { name: /backupMeter/i });

    expect(primary).not.toBe(backup);
  });
});
