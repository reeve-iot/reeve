import { describe, it, expect, vi, beforeAll, afterEach, afterAll } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { CustomWidgetRunner } from './CustomWidgetRunner';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { http, HttpResponse } from 'msw';
import { setupServer } from 'msw/node';
import { testIds } from '../../../../test/fixtures';
import type { CustomWidget } from '../../types';

const server = setupServer(
  http.get('/api/widgets/installed/inst-hello/manifest', () => {
    return HttpResponse.json({
      id: 'hello-world',
      version: '1.0.0',
      displayName: 'Hello World',
      entry: 'widget.js',
      dataBindings: [
        { name: 'mainDevice', type: 'Device', required: true }
      ],
      capabilities: ['realtime'],
      minPlatformVersion: '1.0.0'
    });
  }),
  http.get('/api/widgets/installed/inst-hello/runtime.html', () => {
    return new HttpResponse('<html><body>Mock Runtime</body></html>', {
      headers: { 'Content-Type': 'text/html' }
    });
  })
);

beforeAll(() => server.listen());
afterEach(() => server.resetHandlers());
afterAll(() => server.close());

const queryClient = new QueryClient({
  defaultOptions: { queries: { retry: false } }
});

const renderWidget = (widget: CustomWidget) => {
  return render(
    <QueryClientProvider client={queryClient}>
      <MemoryRouter>
        <CustomWidgetRunner widget={widget} />
      </MemoryRouter>
    </QueryClientProvider>
  );
};

describe('CustomWidgetRunner', () => {
  it('renders iframe with correct src after loading manifest', async () => {
    const mockWidget: CustomWidget = {
      id: 'widget-1',
      type: 'custom',
      label: 'Custom Widget',
      installationId: 'inst-hello',
      repositoryId: 'repo-1',
      catalogWidgetId: 'hello-world',
      config: { mainDevice: testIds.kitchenLight },
      dataBindings: {}
    };

    renderWidget(mockWidget);

    expect(screen.getByRole('progressbar')).toBeInTheDocument();

    await waitFor(() => {
      const iframe = screen.getByTitle('Hello World') as HTMLIFrameElement;
      expect(iframe).toBeInTheDocument();
      expect(iframe.src).toContain('/api/widgets/installed/inst-hello/runtime.html');
      expect(iframe.getAttribute('sandbox')).toContain('allow-scripts');
      expect(iframe.getAttribute('sandbox')).not.toContain('allow-same-origin');
    });
  });

  it('iframe src never exposes the host JWT from localStorage', async () => {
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

    const mockWidget: CustomWidget = {
      id: 'widget-1',
      type: 'custom',
      label: 'Custom Widget',
      installationId: 'inst-hello',
      repositoryId: 'repo-1',
      catalogWidgetId: 'hello-world',
      config: { mainDevice: testIds.kitchenLight },
      dataBindings: {}
    };

    renderWidget(mockWidget);

    await waitFor(() => {
      const iframe = screen.getByTitle('Hello World') as HTMLIFrameElement;
      expect(iframe.src).not.toContain(fakeJwt);
      expect(iframe.src).not.toContain('fake-signature');
    });

    vi.unstubAllGlobals();
  });

  it('renders an installed widget for a viewer who may not browse the widget gallery', async () => {
    server.use(
      http.get('/api/widgets/gallery/:repoId/:widgetId', () => new HttpResponse(null, { status: 403 })),
      http.get('/api/widgets/installed/inst-1/manifest', () => HttpResponse.json({
        id: 'light-group',
        version: '1.0.0',
        displayName: 'Room Light Group',
        category: 'Lighting',
        entry: 'widget.js',
        dataBindings: [],
        capabilities: ['realtime'],
        minPlatformVersion: '2.1.0',
      })),
    );

    const mockWidget: CustomWidget = {
      id: 'widget-1',
      type: 'custom',
      label: 'Room Light Group',
      config: {},
      dataBindings: {},
      installationId: 'inst-1',
      repositoryId: 'repo-1',
      catalogWidgetId: 'light-group',
    };

    renderWidget(mockWidget);

    await waitFor(() => {
      const iframe = screen.getByTitle('Room Light Group') as HTMLIFrameElement;
      expect(iframe.src).toContain('/api/widgets/installed/inst-1/runtime.html');
      expect(iframe.src).not.toContain('entry=');
      expect(iframe.getAttribute('sandbox')).toBe('allow-scripts');
    });
  });

  it('renders a widget whose manifest carries only the required fields and an unlisted category', async () => {
    server.use(
      http.get('/api/widgets/installed/inst-minimal/manifest', () => HttpResponse.json({
        id: 'minimal',
        version: '0.1.0',
        displayName: 'Minimal',
        category: 'Garden',
      })),
    );

    renderWidget({
      id: 'widget-1',
      type: 'custom',
      label: 'Minimal',
      config: {},
      dataBindings: {},
      installationId: 'inst-minimal',
      repositoryId: 'repo-1',
      catalogWidgetId: 'minimal',
    });

    const iframe = (await screen.findByTitle('Minimal')) as HTMLIFrameElement;
    expect(iframe.src).toContain('/api/widgets/installed/inst-minimal/runtime.html');
    expect(screen.queryByText(/invalid widget manifest/i)).not.toBeInTheDocument();
  });

  it('prompts for configuration when no source is selected', async () => {
    const mockWidget: CustomWidget = {
      id: 'widget-1',
      type: 'custom',
      label: 'Custom Widget',
      config: {},
      dataBindings: {},
    };

    renderWidget(mockWidget);

    expect(await screen.findByText(/no widget selected/i)).toBeInTheDocument();
    expect(screen.queryByText(/failed to load widget manifest/i)).not.toBeInTheDocument();
  });

  const unconfiguredWidget: CustomWidget = {
    id: 'widget-unconfigured',
    type: 'custom',
    label: 'Custom Widget',
    config: {},
    dataBindings: {},
  };

  it('Advanced keeps the exact sentence that points at the widget configuration dialog', async () => {
    render(
      <QueryClientProvider client={queryClient}>
        <MemoryRouter>
          <CustomWidgetRunner widget={unconfiguredWidget} readOnly={false} />
        </MemoryRouter>
      </QueryClientProvider>,
    );

    expect(
      await screen.findByText('No widget selected — open the widget configuration to pick an installed widget.'),
    ).toBeInTheDocument();
    expect(screen.queryByText('This widget is not set up yet.')).not.toBeInTheDocument();
  });

  it('Basic says This widget is not set up yet. because it has no configuration dialog', async () => {
    render(
      <QueryClientProvider client={queryClient}>
        <MemoryRouter>
          <CustomWidgetRunner widget={unconfiguredWidget} readOnly />
        </MemoryRouter>
      </QueryClientProvider>,
    );

    expect(await screen.findByText('This widget is not set up yet.')).toBeInTheDocument();
    expect(
      screen.queryByText('No widget selected — open the widget configuration to pick an installed widget.'),
    ).not.toBeInTheDocument();
  });

  it('renders error if manifest fails to load', async () => {
    server.use(
      http.get('/api/widgets/installed/inst-missing/manifest', () => {
        return new HttpResponse(null, { status: 404 });
      })
    );

    const mockWidget: CustomWidget = {
      id: 'widget-1',
      type: 'custom',
      label: 'Custom Widget',
      installationId: 'inst-missing',
      repositoryId: 'repo-1',
      catalogWidgetId: 'gone',
      config: {},
      dataBindings: {}
    };

    renderWidget(mockWidget);

    await waitFor(() => {
      expect(screen.getByText(/Failed to load widget manifest/i)).toBeInTheDocument();
    });
  });
});
