import { describe, it, expect, vi, beforeAll, afterEach, afterAll } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { http, HttpResponse } from 'msw';
import { setupServer } from 'msw/node';
import { testIds } from '../../../../test/fixtures';
import { queryKeys } from '../../../../lib/queryKeys';
import { CustomWidgetRunner } from './CustomWidgetRunner';
import type { CustomWidget } from '../../types';

const INSTALLATION_ID = 'a3a3a3a3-3333-4333-8333-a3a3a3a3a3a3';

const server = setupServer(
  http.get(`/api/widgets/installed/${INSTALLATION_ID}/manifest`, () =>
    HttpResponse.json({
      id: 'hello-world',
      version: '1.0.0',
      displayName: 'Hello World',
      entry: 'widget.js',
      dataBindings: [{ name: 'mainDevice', type: 'Device', required: true }],
      capabilities: ['realtime'],
      minPlatformVersion: '1.0.0',
    })
  ),
  http.get(`/api/widgets/installed/${INSTALLATION_ID}/runtime.html`, () =>
    new HttpResponse('<html><body>Mock Runtime</body></html>', {
      headers: { 'Content-Type': 'text/html' },
    })
  )
);

beforeAll(() => server.listen());
afterEach(() => server.resetHandlers());
afterAll(() => server.close());

describe('CustomWidgetRunner — data-binding wiring', () => {
  it('forwards widget.dataBindings to the bridge so a device bound via the bindings UI is authorized, not denied', async () => {
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    queryClient.setQueryData(queryKeys.typedDevice(testIds.kitchenLight), {
      state: { 'light.isOn': true },
    });

    const widget: CustomWidget = {
      id: 'widget-1',
      type: 'custom',
      label: 'Custom Widget',
      installationId: INSTALLATION_ID,
    repositoryId: 'b4b4b4b4-4444-4444-8444-b4b4b4b4b4b4',
    catalogWidgetId: 'hello-world',
      config: {},
      dataBindings: { mainDevice: testIds.kitchenLight },
    };

    render(
      <QueryClientProvider client={queryClient}>
        <MemoryRouter>
          <CustomWidgetRunner widget={widget} />
        </MemoryRouter>
      </QueryClientProvider>
    );

    const iframe = (await screen.findByTitle('Hello World')) as HTMLIFrameElement;
    const widgetWindow = iframe.contentWindow!;
    const postSpy = vi.spyOn(widgetWindow, 'postMessage');

    const subscribe = () =>
      window.dispatchEvent(
        new MessageEvent('message', {
          source: widgetWindow,
          data: {
            type: 'widget:subscribe',
            payload: { deviceId: testIds.kitchenLight, capability: 'light.isOn' },
          },
        })
      );

    await waitFor(() => {
      subscribe();
      expect(postSpy).toHaveBeenCalledWith(
        expect.objectContaining({
          type: 'widget:data-update',
          payload: { deviceId: testIds.kitchenLight, capability: 'light.isOn', state: true },
        }),
        '*'
      );
    });
  });

  function renderRunner(queryClient: QueryClient, widget: CustomWidget) {
    const tree = (current: CustomWidget) => (
      <QueryClientProvider client={queryClient}>
        <MemoryRouter>
          <CustomWidgetRunner widget={current} />
        </MemoryRouter>
      </QueryClientProvider>
    );
    const view = render(tree(widget));
    return { rerender: (next: CustomWidget) => view.rerender(tree(next)) };
  }

  function sendFromWidget(widgetWindow: Window, data: unknown) {
    window.dispatchEvent(new MessageEvent('message', { source: widgetWindow, data }));
  }

  const boundWidget = (mainDevice: string): CustomWidget => ({
    id: 'widget-1',
    type: 'custom',
    label: 'Custom Widget',
    installationId: INSTALLATION_ID,
    repositoryId: 'b4b4b4b4-4444-4444-8444-b4b4b4b4b4b4',
    catalogWidgetId: 'hello-world',
    config: { title: 'Kitchen' },
    dataBindings: { mainDevice },
  });

  it('starts the widget again with the new binding when the binding changes while it runs', async () => {
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const { rerender } = renderRunner(queryClient, boundWidget(testIds.kitchenLight));
    const before = (await screen.findByTitle('Hello World')) as HTMLIFrameElement;

    rerender(boundWidget(testIds.patioOutlet));

    const after = (await screen.findByTitle('Hello World')) as HTMLIFrameElement;
    expect(after).not.toBe(before);
    const postSpy = vi.spyOn(after.contentWindow!, 'postMessage');
    sendFromWidget(after.contentWindow!, { type: 'widget:ready' });
    expect(postSpy).toHaveBeenCalledWith(
      expect.objectContaining({
        type: 'widget:config',
        payload: { title: 'Kitchen', mainDevice: testIds.patioOutlet },
      }),
      '*'
    );
  });

  it('keeps the running widget and its live updates when it re-renders with the same configuration', async () => {
    const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    queryClient.setQueryData(queryKeys.typedDevice(testIds.kitchenLight), { state: { 'light.isOn': true } });
    const { rerender } = renderRunner(queryClient, boundWidget(testIds.kitchenLight));
    const iframe = (await screen.findByTitle('Hello World')) as HTMLIFrameElement;
    const widgetWindow = iframe.contentWindow!;
    const postSpy = vi.spyOn(widgetWindow, 'postMessage');
    sendFromWidget(widgetWindow, {
      type: 'widget:subscribe',
      payload: { deviceId: testIds.kitchenLight, capability: 'light.isOn' },
    });
    await waitFor(() =>
      expect(postSpy).toHaveBeenCalledWith(
        expect.objectContaining({ type: 'widget:data-update', payload: expect.objectContaining({ state: true }) }),
        '*'
      )
    );

    rerender(boundWidget(testIds.kitchenLight));
    queryClient.setQueryData(queryKeys.typedDevice(testIds.kitchenLight), { state: { 'light.isOn': false } });

    expect(screen.getByTitle('Hello World')).toBe(iframe);
    expect(postSpy).toHaveBeenCalledWith(
      expect.objectContaining({
        type: 'widget:data-update',
        payload: { deviceId: testIds.kitchenLight, capability: 'light.isOn', state: false },
      }),
      '*'
    );
  });
});
