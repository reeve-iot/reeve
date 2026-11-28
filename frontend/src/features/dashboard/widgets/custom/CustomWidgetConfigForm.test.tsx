import { describe, it, expect, vi } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';
import { CustomWidgetConfigForm, type JSONSchema } from './CustomWidgetConfigForm';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DecimalGuardHost } from '../../../../test/decimalGuardHost';

const queryClient = new QueryClient({
  defaultOptions: { queries: { retry: false } }
});

const renderForm = (schema: JSONSchema, value: Record<string, unknown>, onChange: (val: Record<string, unknown>) => void) => {
  return render(
    <QueryClientProvider client={queryClient}>
      <DecimalGuardHost>
        <CustomWidgetConfigForm schema={schema} value={value} onChange={onChange} />
      </DecimalGuardHost>
    </QueryClientProvider>
  );
};

describe('CustomWidgetConfigForm', () => {
  it('renders string field', () => {
    const schema: JSONSchema = {
      type: 'object',
      properties: {
        title: { type: 'string', title: 'Widget Title' }
      }
    };
    const onChange = vi.fn();
    renderForm(schema, { title: 'Hello' }, onChange);

    const input = screen.getByLabelText(/Widget Title/i) as HTMLInputElement;
    expect(input.value).toBe('Hello');

    fireEvent.change(input, { target: { value: 'World' } });
    expect(onChange).toHaveBeenCalledWith({ title: 'World' });
  });

  it('renders number field', () => {
    const schema: JSONSchema = {
      type: 'object',
      properties: {
        count: { type: 'number', title: 'Count' }
      }
    };
    const onChange = vi.fn();
    renderForm(schema, { count: 10 }, onChange);

    const input = screen.getByLabelText(/Count/i) as HTMLInputElement;
    expect(input.value).toBe('10');

    fireEvent.change(input, { target: { value: '20' } });
    expect(onChange).toHaveBeenCalledWith({ count: 20 });
  });

  it('renders boolean switch', () => {
    const schema: JSONSchema = {
      type: 'object',
      properties: {
        enabled: { type: 'boolean', title: 'Enabled' }
      }
    };
    const onChange = vi.fn();
    renderForm(schema, { enabled: true }, onChange);

    const checkbox = screen.getByLabelText(/Enabled/i) as HTMLInputElement;
    expect(checkbox.checked).toBe(true);

    fireEvent.click(checkbox);
    expect(onChange).toHaveBeenCalledWith({ enabled: false });
  });

  it('renders enum select', async () => {
    const schema: JSONSchema = {
      type: 'object',
      properties: {
        theme: { type: 'string', title: 'Theme', enum: ['light', 'dark'], default: 'light' }
      }
    };
    const onChange = vi.fn();
    renderForm(schema, { theme: 'light' }, onChange);

    expect(screen.getAllByText(/Theme/i).length).toBeGreaterThan(0);
    expect(screen.getByText('light')).toBeInTheDocument();
  });

  it('renders nested object', () => {
    const schema: JSONSchema = {
      type: 'object',
      properties: {
        settings: {
          type: 'object',
          title: 'Settings',
          properties: {
            retries: { type: 'number', title: 'Retries' }
          }
        }
      }
    };
    renderForm(schema, { settings: { retries: 3 } }, vi.fn());

    expect(screen.getByText(/Settings/i)).toBeInTheDocument();
    expect(screen.getByLabelText(/Retries/i)).toBeInTheDocument();
  });

  it('shows error for invalid schema', () => {
    const schema = { type: 'string' } as JSONSchema;
    renderForm(schema, {}, vi.fn());

    expect(screen.getByText(/Invalid config schema/i)).toBeInTheDocument();
  });
});

describe('CustomWidgetConfigForm enum labels', () => {
  it('names the enum select after its schema title', async () => {
    const schema: JSONSchema = {
      type: 'object',
      properties: {
        unit: { type: 'string', title: 'Display unit', enum: ['W', 'kW'] }
      }
    };
    renderForm(schema, { unit: 'W' }, vi.fn());

    expect(screen.getByRole('combobox', { name: /Display unit/i })).toBeInTheDocument();
  });

  it('gives two enum properties distinct controls', () => {
    const schema: JSONSchema = {
      type: 'object',
      properties: {
        unit: { type: 'string', title: 'Display unit', enum: ['W', 'kW'] },
        scale: { type: 'string', title: 'Time scale', enum: ['hour', 'day'] }
      }
    };
    renderForm(schema, { unit: 'W', scale: 'day' }, vi.fn());

    const unit = screen.getByRole('combobox', { name: /Display unit/i });
    const scale = screen.getByRole('combobox', { name: /Time scale/i });

    expect(unit).not.toBe(scale);
  });
});
