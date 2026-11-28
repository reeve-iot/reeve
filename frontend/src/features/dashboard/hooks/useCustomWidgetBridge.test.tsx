import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import { useCustomWidgetBridge, normalizeHistoryRange, resolveCapabilityState } from './useCustomWidgetBridge';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import React from 'react';
import { testIds } from '../../../test/fixtures';
import { apiClient } from '../../../lib/api';
import { ApiError } from '../../../lib/apiErrors';
import { queryKeys } from '../../../lib/queryKeys';
import type { WidgetManifest } from '../widgets/custom/widgetManifestSchema';


const queryClient = new QueryClient();
const wrapper = ({ children }: { children: React.ReactNode }) => (
  <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
);

describe('normalizeHistoryRange', () => {
  it('drops a non-finite or non-positive-integer limit so a malformed range degrades gracefully', () => {
    expect(normalizeHistoryRange({ limit: NaN })).toBeUndefined();
    expect(normalizeHistoryRange({ limit: Infinity })).toBeUndefined();
    expect(normalizeHistoryRange({ limit: 3.7 })).toBeUndefined();
    expect(normalizeHistoryRange({ limit: -5 })).toBeUndefined();
    expect(normalizeHistoryRange({ limit: 0 })).toBeUndefined();
  });

  it('keeps a valid positive-integer limit and string timestamps', () => {
    expect(normalizeHistoryRange({ fromUtc: '2026-06-01T00:00:00Z', toUtc: '2026-06-02T00:00:00Z', limit: 50 }))
      .toEqual({ fromUtc: '2026-06-01T00:00:00Z', toUtc: '2026-06-02T00:00:00Z', limit: 50 });
  });

  it('ignores a non-string fromUtc/toUtc', () => {
    expect(normalizeHistoryRange({ fromUtc: 123, toUtc: {} })).toBeUndefined();
  });
});

describe('useCustomWidgetBridge', () => {
  const mockIframeRef = {
    current: {
      contentWindow: {
        postMessage: vi.fn()
      },
      style: {}
    }
  } as unknown as React.RefObject<HTMLIFrameElement>;

  const mockManifest: WidgetManifest = {
    id: 'test-widget',
    version: '1.0.0',
    displayName: 'Test Widget',
    entry: 'widget.js',
    minPlatformVersion: '1.0.0',
    dataBindings: [
      { name: 'boundDevice', type: 'Device', required: true }
    ],
    capabilities: ['action-execute']
  };

  beforeEach(() => {
    vi.clearAllMocks();
    vi.spyOn(apiClient.devices, 'sendCanonicalCommandByValue').mockResolvedValue(undefined as never)
    vi.spyOn(apiClient.devices, 'setRawProperties').mockResolvedValue(undefined as never)
  });

  const acceptedResponse = {
    commandLogId: 'c1',
    deviceId: testIds.kitchenLight,
    commandName: 'composite',
    status: 'Accepted',
    failureReason: null,
    createdAtUtc: '',
    completedAtUtc: ''
  };

  function dispatchCallAction(payload: Record<string, unknown>, requestId = 'req-1') {
    window.dispatchEvent(new MessageEvent('message', {
      data: { type: 'widget:call-action', requestId, payload },
      source: mockIframeRef.current!.contentWindow
    }));
  }

  it('forwards an object params as the canonical value map (composite write, no literal action key)', async () => {
    const config = { boundDevice: testIds.kitchenLight };
    vi.mocked(apiClient.devices.sendCanonicalCommandByValue).mockResolvedValue(acceptedResponse);

    renderHook(() => useCustomWidgetBridge(mockIframeRef, 'w1', config, mockManifest), { wrapper });

    dispatchCallAction({
      deviceId: testIds.kitchenLight,
      action: 'light.brightness',
      params: { 'light.brightness': 60, 'light.transition': 2 }
    });

    await vi.waitFor(() => {
      expect(apiClient.devices.sendCanonicalCommandByValue).toHaveBeenCalledWith(
        testIds.kitchenLight,
        { values: { 'light.brightness': 60, 'light.transition': 2 } },
      );
    });
    expect(apiClient.devices.setRawProperties).not.toHaveBeenCalled();
    const [, sentPayload] = vi.mocked(apiClient.devices.sendCanonicalCommandByValue).mock.calls[0];
    expect(sentPayload.values).not.toHaveProperty('action');
    expect(mockIframeRef.current!.contentWindow!.postMessage).toHaveBeenCalledWith(
      expect.objectContaining({
        type: 'widget:call-action',
        requestId: 'req-1',
        payload: expect.objectContaining({ status: 'Accepted' })
      }),
      '*'
    );
  });

  it('writes a scalar params value under the action capability key', async () => {
    const config = { boundDevice: testIds.kitchenLight };
    vi.mocked(apiClient.devices.sendCanonicalCommandByValue).mockResolvedValue(acceptedResponse);

    renderHook(() => useCustomWidgetBridge(mockIframeRef, 'w1', config, mockManifest), { wrapper });

    dispatchCallAction({ deviceId: testIds.kitchenLight, action: 'cover.state', params: 'open' });

    await vi.waitFor(() => {
      expect(apiClient.devices.sendCanonicalCommandByValue).toHaveBeenCalledWith(
        testIds.kitchenLight,
        { values: { 'cover.state': 'open' } },
      );
    });
    expect(apiClient.devices.setRawProperties).not.toHaveBeenCalled();
    const [, sentPayload] = vi.mocked(apiClient.devices.sendCanonicalCommandByValue).mock.calls[0];
    expect(sentPayload.values).not.toHaveProperty('action');
  });

  it('treats omitted params as a bare actuation writing {[action]: true}', async () => {
    const config = { boundDevice: testIds.kitchenLight };
    vi.mocked(apiClient.devices.sendCanonicalCommandByValue).mockResolvedValue(acceptedResponse);

    renderHook(() => useCustomWidgetBridge(mockIframeRef, 'w1', config, mockManifest), { wrapper });

    dispatchCallAction({ deviceId: testIds.kitchenLight, action: 'light.isOn' });

    await vi.waitFor(() => {
      expect(apiClient.devices.sendCanonicalCommandByValue).toHaveBeenCalledWith(
        testIds.kitchenLight,
        { values: { 'light.isOn': true } },
      );
    });
    expect(apiClient.devices.setRawProperties).not.toHaveBeenCalled();
    const [, sentPayload] = vi.mocked(apiClient.devices.sendCanonicalCommandByValue).mock.calls[0];
    expect(sentPayload.values).not.toHaveProperty('action');
  });

  it('resolves the zero-trust gate from widget.dataBindings, not only config', async () => {
    const config = {};
    const dataBindings = { boundDevice: testIds.kitchenLight };
    vi.mocked(apiClient.devices.sendCanonicalCommandByValue).mockResolvedValue(acceptedResponse);

    renderHook(() => useCustomWidgetBridge(mockIframeRef, 'w1', config, mockManifest, false, dataBindings), { wrapper });

    dispatchCallAction({ deviceId: testIds.kitchenLight, action: 'light.isOn', params: true });

    await vi.waitFor(() => {
      expect(apiClient.devices.sendCanonicalCommandByValue).toHaveBeenCalledWith(
        testIds.kitchenLight,
        { values: { 'light.isOn': true } },
      );
    });
  });

  it('delivers data-binding selections to the widget via onConfig, merged with config', async () => {
    const config = { theme: 'dark' };
    const dataBindings = { boundDevice: testIds.kitchenLight };

    renderHook(() => useCustomWidgetBridge(mockIframeRef, 'w1', config, mockManifest, false, dataBindings), { wrapper });

    window.dispatchEvent(new MessageEvent('message', {
      data: { type: 'widget:ready' },
      source: mockIframeRef.current!.contentWindow
    }));

    await vi.waitFor(() => {
      expect(mockIframeRef.current!.contentWindow!.postMessage).toHaveBeenCalledWith(
        expect.objectContaining({
          type: 'widget:config',
          payload: { theme: 'dark', boundDevice: testIds.kitchenLight }
        }),
        '*'
      );
    });
  });

  it('forwards the queryHistory range window to the history API (not dropped)', async () => {
    const config = {};
    const dataBindings = { boundDevice: testIds.kitchenLight };
    const getHistorySpy = vi.spyOn(apiClient.devices, 'getHistory').mockResolvedValue({
      deviceId: testIds.kitchenLight,
      fromUtc: '2026-06-01T00:00:00Z',
      toUtc: '2026-06-02T00:00:00Z',
      telemetry: [],
      stateEvents: [],
    });

    renderHook(() => useCustomWidgetBridge(mockIframeRef, 'w1', config, mockManifest, false, dataBindings), { wrapper });

    window.dispatchEvent(new MessageEvent('message', {
      data: {
        type: 'widget:query-history',
        requestId: 'h1',
        payload: {
          deviceId: testIds.kitchenLight,
          capability: 'sensor.power',
          range: { fromUtc: '2026-06-01T00:00:00Z', toUtc: '2026-06-02T00:00:00Z', limit: 50 }
        }
      },
      source: mockIframeRef.current!.contentWindow
    }));

    await vi.waitFor(() => {
      expect(getHistorySpy).toHaveBeenCalledWith(
        testIds.kitchenLight,
        'sensor.power',
        { fromUtc: '2026-06-01T00:00:00Z', toUtc: '2026-06-02T00:00:00Z', limit: 50 },
      );
    });

    getHistorySpy.mockRestore();
  });

  it('denies callAction for unbound device (zero-trust)', async () => {
    const config = { boundDevice: testIds.kitchenLight };
    renderHook(() => useCustomWidgetBridge(mockIframeRef, 'w1', config, mockManifest), { wrapper });

    const messageEvent = new MessageEvent('message', {
      data: {
        type: 'widget:call-action',
        requestId: 'req-1',
        payload: { deviceId: testIds.livingRoomLight, action: 'TurnOn' }
      },
      source: mockIframeRef.current!.contentWindow
    });

    window.dispatchEvent(messageEvent);

    await vi.waitFor(() => {
      expect(apiClient.devices.sendCanonicalCommandByValue).not.toHaveBeenCalled();
      expect(apiClient.devices.setRawProperties).not.toHaveBeenCalled();
      expect(mockIframeRef.current!.contentWindow!.postMessage).toHaveBeenCalledWith(
        expect.objectContaining({
          type: 'widget:call-action',
          requestId: 'req-1',
          error: expect.stringContaining('Access denied')
        }),
        '*'
      );
    });
  });

  it('denies callAction for a bound value that is not a device id, so it never becomes an API path', async () => {
    const steered = '../../plugins/repositories/sync?';
    const config = { boundDevice: steered };
    renderHook(() => useCustomWidgetBridge(mockIframeRef, 'w1', config, mockManifest), { wrapper });

    dispatchCallAction({ deviceId: steered, action: 'light.isOn', params: true });

    await vi.waitFor(() => {
      expect(mockIframeRef.current!.contentWindow!.postMessage).toHaveBeenCalledWith(
        expect.objectContaining({ type: 'widget:call-action', requestId: 'req-1', error: expect.stringContaining('Access denied') }),
        '*'
      );
    });
    expect(apiClient.devices.sendCanonicalCommandByValue).not.toHaveBeenCalled();
  });

  it('host JWT from localStorage never leaks into postMessage payloads sent to the widget', async () => {
    const fakeJwt = 'eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJ1c2VyMSJ9.fake-signature';
    const store: Record<string, string> = { accessToken: fakeJwt };
    vi.stubGlobal('localStorage', {
      getItem: (key: string) => store[key] ?? null,
      setItem: (key: string, value: string) => { store[key] = value; },
      removeItem: (key: string) => { delete store[key]; },
      clear: () => { Object.keys(store).forEach(k => delete store[k]); },
      get length() { return Object.keys(store).length; },
      key: (index: number) => Object.keys(store)[index] ?? null,
    } as Storage);

    const config = { boundDevice: testIds.kitchenLight };
    renderHook(() => useCustomWidgetBridge(mockIframeRef, 'w1', config, mockManifest), { wrapper });

    window.dispatchEvent(new MessageEvent('message', {
      data: { type: 'widget:ready' },
      source: mockIframeRef.current!.contentWindow
    }));

    await vi.waitFor(() => {
      const calls = vi.mocked(mockIframeRef.current!.contentWindow!.postMessage).mock.calls;
      expect(calls.length).toBeGreaterThan(0);
      for (const [message] of calls) {
        const serialized = JSON.stringify(message);
        expect(serialized).not.toContain(fakeJwt);
        expect(serialized).not.toContain('fake-signature');
      }
    });

    vi.unstubAllGlobals();
  });

  it('fetches the device detail on subscribe when the cache is empty', async () => {
    const emptyCacheClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const isolatedWrapper = ({ children }: { children: React.ReactNode }) => (
      <QueryClientProvider client={emptyCacheClient}>{children}</QueryClientProvider>
    );
    const getTypedDeviceSpy = vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue({
      id: testIds.kitchenLight,
      state: { state: 'ON' },
      canonicalState: { 'light.isOn': { kind: 'Toggle', toggle: true } },
    } as never);

    renderHook(
      () => useCustomWidgetBridge(mockIframeRef, 'w1', { boundDevice: testIds.kitchenLight }, mockManifest),
      { wrapper: isolatedWrapper },
    );

    window.dispatchEvent(new MessageEvent('message', {
      data: { type: 'widget:subscribe', payload: { deviceId: testIds.kitchenLight, capability: 'light.isOn' } },
      source: mockIframeRef.current!.contentWindow
    }));

    await vi.waitFor(() => {
      expect(getTypedDeviceSpy).toHaveBeenCalledWith(testIds.kitchenLight, expect.anything());
      expect(mockIframeRef.current!.contentWindow!.postMessage).toHaveBeenCalledWith(
        expect.objectContaining({
          type: 'widget:data-update',
          payload: { deviceId: testIds.kitchenLight, capability: 'light.isOn', state: true },
        }),
        '*'
      );
    });

    getTypedDeviceSpy.mockRestore();
  });

  describe('live updates past the query garbage-collection time', () => {
    const gcTime = 60_000;
    const lightKey = queryKeys.typedDevice(testIds.kitchenLight);
    const lightIsOn = (toggle: boolean) => ({
      id: testIds.kitchenLight,
      state: {},
      canonicalState: { 'light.isOn': { kind: 'Toggle', toggle } },
    });

    function realtimePatch(client: QueryClient, toggle: boolean) {
      client.setQueryData<ReturnType<typeof lightIsOn>>(lightKey, (current) =>
        current ? { ...current, canonicalState: { 'light.isOn': { kind: 'Toggle', toggle } } } : current,
      );
    }

    function dataUpdatesWith(toggle: boolean) {
      return vi.mocked(mockIframeRef.current!.contentWindow!.postMessage).mock.calls.filter(([message]) =>
        (message as { type: string }).type === 'widget:data-update' &&
        (message as { payload: { state: unknown } }).payload.state === toggle,
      );
    }

    function renderBridge() {
      const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000, gcTime } } });
      const isolatedWrapper = ({ children }: { children: React.ReactNode }) => (
        <QueryClientProvider client={client}>{children}</QueryClientProvider>
      );
      vi.spyOn(apiClient.devices, 'getTypedDevice').mockResolvedValue(lightIsOn(false) as never);
      const rendered = renderHook(
        ({ iframeRef }) => useCustomWidgetBridge(iframeRef, 'w1', { boundDevice: testIds.kitchenLight }, mockManifest),
        { wrapper: isolatedWrapper, initialProps: { iframeRef: mockIframeRef } },
      );
      return { client, ...rendered };
    }

    function subscribeToLight() {
      window.dispatchEvent(new MessageEvent('message', {
        data: { type: 'widget:subscribe', payload: { deviceId: testIds.kitchenLight, capability: 'light.isOn' } },
        source: mockIframeRef.current!.contentWindow
      }));
    }

    beforeEach(() => {
      vi.useFakeTimers();
    });

    afterEach(() => {
      vi.useRealTimers();
      vi.restoreAllMocks();
    });

    it('keeps forwarding realtime pushes for a bound device after the garbage-collection time', async () => {
      const { client } = renderBridge();
      subscribeToLight();
      await act(async () => { await vi.advanceTimersByTimeAsync(0); });
      expect(dataUpdatesWith(false).length).toBeGreaterThan(0);

      await act(async () => { await vi.advanceTimersByTimeAsync(gcTime * 2); });
      act(() => realtimePatch(client, true));

      expect(dataUpdatesWith(true)).toHaveLength(1);
    });

    it('keeps a subscription when the host re-renders with a new iframe ref without reloading the widget', async () => {
      const { client, rerender } = renderBridge();
      subscribeToLight();
      await act(async () => { await vi.advanceTimersByTimeAsync(0); });

      rerender({ iframeRef: { current: mockIframeRef.current } as React.RefObject<HTMLIFrameElement> });
      act(() => realtimePatch(client, true));

      expect(dataUpdatesWith(true)).toHaveLength(1);
    });

    it('releases the bound device query once the widget unmounts', async () => {
      const { client, unmount } = renderBridge();
      await act(async () => { await vi.advanceTimersByTimeAsync(0); });
      expect(client.getQueryCache().find({ queryKey: lightKey, exact: true })?.getObserversCount()).toBe(1);

      unmount();
      await act(async () => { await vi.advanceTimersByTimeAsync(gcTime * 2); });

      expect(client.getQueryCache().find({ queryKey: lightKey, exact: true })).toBeUndefined();
    });
  });

  it.each([
    ['removed', new ApiError('Device not found', 404, 'device.not-found'), [testIds.kitchenLight]],
    ['forbidden', new ApiError('Forbidden', 403), []],
  ])('reports a %s bound device only when it was deleted', async (_name, failure, expected) => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const isolatedWrapper = ({ children }: { children: React.ReactNode }) => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    );
    const getTypedDeviceSpy = vi.spyOn(apiClient.devices, 'getTypedDevice').mockRejectedValue(failure);

    const { result } = renderHook(
      () => useCustomWidgetBridge(mockIframeRef, 'w1', { boundDevice: testIds.kitchenLight }, mockManifest),
      { wrapper: isolatedWrapper },
    );
    window.dispatchEvent(new MessageEvent('message', {
      data: { type: 'widget:subscribe', payload: { deviceId: testIds.kitchenLight, capability: 'light.isOn' } },
      source: mockIframeRef.current!.contentWindow
    }));

    await vi.waitFor(() => expect(client.getQueryState(queryKeys.typedDevice(testIds.kitchenLight))?.status).toBe('error'));
    await act(async () => {});
    expect(result.current.removedDeviceIds).toEqual(expected);
    getTypedDeviceSpy.mockRestore();
  });

  it('resolves the canonical capability value rather than the raw vendor state key', () => {
    expect(resolveCapabilityState(
      { state: { temperature: 21.63 }, canonicalState: { 'sensor.temperature': { kind: 'Number', number: 21.63 } } } as never,
      'sensor.temperature',
    )).toBe(21.63);
  });

  it('falls back to the raw state map for a device without canonical state', () => {
    expect(resolveCapabilityState({ state: { humidity: 44 }, canonicalState: null } as never, 'humidity')).toBe(44);
  });

  it('handles widget:ready by sending config', async () => {
    const config = { boundDevice: testIds.kitchenLight, theme: 'dark' };
    renderHook(() => useCustomWidgetBridge(mockIframeRef, 'w1', config, mockManifest), { wrapper });

    const messageEvent = new MessageEvent('message', {
      data: { type: 'widget:ready' },
      source: mockIframeRef.current!.contentWindow
    });

    window.dispatchEvent(messageEvent);

    await vi.waitFor(() => {
      expect(mockIframeRef.current!.contentWindow!.postMessage).toHaveBeenCalledWith(
        expect.objectContaining({
          type: 'widget:config',
          payload: config
        }),
        '*'
      );
    });
  });
});
