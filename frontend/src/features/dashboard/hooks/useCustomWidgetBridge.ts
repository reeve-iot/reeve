import { useEffect, useRef, useCallback, useMemo, useState } from 'react';
import { apiClient, type DeviceHistoryRange } from '../../../lib/api';
import { useQueries, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '../../../lib/queryKeys';
import type { TypedDeviceDetail } from '../../../contracts/typedDeviceContracts';
import type { WidgetManifest } from '../widgets/custom/widgetManifestSchema';
import { generateMockState, generateMockHistory } from '../widgets/custom/mockDataGenerator';
import { criticalItemsOfValues, type CriticalScope } from '../../devices/critical/criticalCommand';
import { confirmCriticalCommand } from '../../devices/critical/criticalConfirmation';
import { isRemovedTarget } from '../../../lib/missingReferences';

type WidgetMessage =
  | { type: 'widget:ready'; requestId?: string; payload?: never }
  | { type: 'widget:subscribe'; requestId?: string; payload: { deviceId: string; capability: string } }
  | { type: 'widget:call-action'; requestId?: string; payload: { deviceId: string; action: string; params?: unknown } }
  | { type: 'widget:query-history'; requestId?: string; payload: { deviceId: string; capability: string; range: unknown } }
  | { type: 'widget:log'; requestId?: string; payload: { level: string; message: string } }
  | { type: 'widget:resize'; requestId?: string; payload: { width: number; height: number } };

type MessageOf<T extends WidgetMessage['type']> = Extract<WidgetMessage, { type: T }>;

export function buildCanonicalCommandValues(action: string, params?: unknown): Record<string, unknown> {
  if (params !== null && typeof params === 'object' && !Array.isArray(params)) {
    const map = params as Record<string, unknown>;
    return Object.keys(map).length > 0 ? map : { [action]: true };
  }
  return { [action]: params ?? true };
}

export function normalizeHistoryRange(range: unknown): DeviceHistoryRange | undefined {
  if (range === null || typeof range !== 'object') return undefined;
  const r = range as Record<string, unknown>;
  const out: DeviceHistoryRange = {};
  if (typeof r.fromUtc === 'string') out.fromUtc = r.fromUtc;
  if (typeof r.toUtc === 'string') out.toUtc = r.toUtc;
  if (Number.isInteger(r.limit) && (r.limit as number) > 0) out.limit = r.limit as number;
  return Object.keys(out).length > 0 ? out : undefined;
}

export function resolveCapabilityState(
  device: TypedDeviceDetail | undefined | null,
  capability: string,
): unknown {
  if (!device) return undefined;
  const canonical = device.canonicalState?.[capability];
  if (canonical) {
    switch (canonical.kind) {
      case 'Toggle': return canonical.toggle ?? undefined;
      case 'Number': return canonical.number ?? undefined;
      case 'Enum':
      case 'Text':
      case 'OpenEnum': return canonical.text ?? undefined;
      case 'Color': return canonical.color ?? undefined;
    }
  }
  return device.state?.[capability];
}

const DEVICE_ID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

function isDeviceId(value: unknown): value is string {
  return typeof value === 'string' && DEVICE_ID.test(value);
}

export function useCustomWidgetBridge(
  iframeRef: React.RefObject<HTMLIFrameElement | null>,
  widgetId: string,
  config: Record<string, unknown>,
  manifest: WidgetManifest | null,
  isDesignMode: boolean = false,
  dataBindings: Record<string, unknown> = {}
) {
  const queryClient = useQueryClient();
  const subscriptions = useRef<Set<string>>(new Set());
  const [removedDeviceIds, setRemovedDeviceIds] = useState<readonly string[]>([]);

  const postMessage = useCallback((type: string, payload: unknown, requestId?: string, error?: string) => {
    if (iframeRef.current?.contentWindow) {
      iframeRef.current.contentWindow.postMessage({ type, requestId, payload, error }, '*');
    }
  }, [iframeRef]);

  const configKey = JSON.stringify({ ...config, ...dataBindings });
  const resolvedConfig = useMemo(() => JSON.parse(configKey) as Record<string, unknown>, [configKey]);

  const boundDeviceIds = useMemo(() => {
    if (!manifest) return new Set<string>();
    const ids = new Set<string>();
    for (const binding of manifest.dataBindings) {
      const value = resolvedConfig[binding.name];
      if (binding.type === 'Device' && isDeviceId(value)) {
        ids.add(value);
      } else if (binding.type === 'DeviceList' && Array.isArray(value)) {
        value.forEach(v => {
          if (isDeviceId(v)) ids.add(v);
        });
      }
    }
    return ids;
  }, [manifest, resolvedConfig]);

  useQueries({
    queries: isDesignMode
      ? []
      : [...boundDeviceIds].map((deviceId) => ({
          queryKey: queryKeys.typedDevice(deviceId),
          queryFn: ({ signal }: { signal: AbortSignal }) => apiClient.devices.getTypedDevice(deviceId, signal),
          notifyOnChangeProps: [],
        })),
  });

  const handleMessageRef = useRef<(event: MessageEvent) => Promise<void>>(async () => {});

  useEffect(() => {
    const readCriticalScope = async (deviceId: string): Promise<CriticalScope> => {
      try {
        const device = await queryClient.query({
          queryKey: queryKeys.typedDevice(deviceId),
          queryFn: ({ signal }) => apiClient.devices.getTypedDevice(deviceId, signal),
          staleTime: 30_000,
        });
        return { deviceName: device.friendlyName, capabilities: device.availabilityDescriptor?.capabilities ?? [] };
      } catch {
        return { deviceName: deviceId, capabilities: 'unknown' };
      }
    };

    const handleSubscribe = async (data: MessageOf<'widget:subscribe'>) => {
      const { deviceId, capability } = data.payload;

      if (isDesignMode) {
        postMessage('widget:data-update', {
          deviceId,
          capability,
          state: generateMockState(capability)
        });
        return;
      }

      if (!boundDeviceIds.has(deviceId)) {
        console.warn(`[Widget:${widgetId}] Subscription denied: Device ${deviceId} is not bound to this widget.`);
        return;
      }
      subscriptions.current.add(`${deviceId}:${capability}`);
      try {
        await queryClient.query({
          queryKey: queryKeys.typedDevice(deviceId),
          queryFn: ({ signal }) => apiClient.devices.getTypedDevice(deviceId, signal),
          staleTime: 30_000,
        });
        const device = queryClient.getQueryData<TypedDeviceDetail>(queryKeys.typedDevice(deviceId));
        if (!device) return;
        postMessage('widget:data-update', {
          deviceId,
          capability,
          state: resolveCapabilityState(device, capability),
        });
      } catch (error) {
        if (isRemovedTarget(error)) setRemovedDeviceIds((ids) => (ids.includes(deviceId) ? ids : [...ids, deviceId]));
      }
    };

    const handleCallAction = async (data: MessageOf<'widget:call-action'>) => {
      const { deviceId, action, params } = data.payload;

      if (isDesignMode) {
        postMessage('widget:call-action', { success: true }, data.requestId);
        return;
      }

      if (!boundDeviceIds.has(deviceId)) {
        postMessage('widget:call-action', null, data.requestId, 'Access denied: Device not bound to widget');
        return;
      }

      try {
        const values = buildCanonicalCommandValues(action, params);
        await confirmCriticalCommand(criticalItemsOfValues(deviceId, await readCriticalScope(deviceId), values));
        const result = await apiClient.devices.sendCanonicalCommandByValue(deviceId, { values });
        postMessage('widget:call-action', result, data.requestId);
      } catch (e: unknown) {
        const message = e instanceof Error ? e.message : 'Action failed';
        postMessage('widget:call-action', null, data.requestId, message);
      }
    };

    const handleQueryHistory = async (data: MessageOf<'widget:query-history'>) => {
      const { deviceId, capability, range } = data.payload;

      if (isDesignMode) {
        postMessage('widget:query-history', generateMockHistory(capability), data.requestId);
        return;
      }

      if (!boundDeviceIds.has(deviceId)) {
        postMessage('widget:query-history', null, data.requestId, 'Access denied: Device not bound to widget');
        return;
      }
      try {
        const history = await apiClient.devices.getHistory(deviceId, capability, normalizeHistoryRange(range));
        postMessage('widget:query-history', history, data.requestId);
      } catch (e: unknown) {
        const message = e instanceof Error ? e.message : 'History query failed';
        postMessage('widget:query-history', null, data.requestId, message);
      }
    };

    const handleResize = (data: MessageOf<'widget:resize'>) => {
      if (iframeRef.current) {
        const { height } = data.payload;
        if (typeof height === 'number') {
          iframeRef.current.style.height = `${height}px`;
        }
      }
    };

    handleMessageRef.current = async (event: MessageEvent) => {
      if (event.source !== iframeRef.current?.contentWindow) return;

      const data = event.data as WidgetMessage;

      switch (data.type) {
        case 'widget:ready':
          postMessage('widget:config', resolvedConfig);
          break;

        case 'widget:subscribe':
          await handleSubscribe(data);
          break;

        case 'widget:call-action':
          await handleCallAction(data);
          break;

        case 'widget:query-history':
          await handleQueryHistory(data);
          break;

        case 'widget:log':
          // The widget's values are arguments, never part of the format string a %s in them would steer.
          console.log('[Widget:%s] %s:', widgetId, data.payload.level, data.payload.message);
          break;

        case 'widget:resize':
          handleResize(data);
          break;
      }
    };

  }, [iframeRef, resolvedConfig, widgetId, boundDeviceIds, postMessage, queryClient, isDesignMode]);

  useEffect(() => {
    const listener = (event: MessageEvent) => { void handleMessageRef.current(event); };
    window.addEventListener('message', listener);
    return () => window.removeEventListener('message', listener);
  }, []);

  useEffect(() => {
    const subs = subscriptions.current;
    return () => subs.clear();
  }, [configKey]);

  useEffect(() => {
    const unsubscribe = queryClient.getQueryCache().subscribe((event) => {
      if (event.type === 'updated' &&
          Array.isArray(event.query.queryKey) &&
          event.query.queryKey[0] === queryKeys.typedDevices[0] &&
          event.query.queryKey.length === 2) {

        const deviceId = event.query.queryKey[1] as string;
        const device = event.query.state.data as TypedDeviceDetail | undefined;

        if (device) {
          for (const key of subscriptions.current) {
            const [subDeviceId, subCapability] = key.split(':');
            if (subDeviceId === deviceId) {
              postMessage('widget:data-update', {
                deviceId,
                capability: subCapability,
                state: resolveCapabilityState(device, subCapability)
              });
            }
          }
        }
      }
    });
    return () => unsubscribe();
  }, [queryClient, postMessage]);

  return useMemo(
    () => ({ removedDeviceIds: removedDeviceIds.filter((id) => boundDeviceIds.has(id)), configKey }),
    [removedDeviceIds, boundDeviceIds, configKey],
  );
}
