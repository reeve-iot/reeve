export const POOL_IMAGE_PLACEHOLDER = '<the backend image and tag>'

export const POOL_IMAGE_NOTE =
  'The pool runs exactly the image and tag of the backend: the handshake refuses any other build.'

export const POOL_URL_HINT =
  'A container cannot reach a loopback address. Use the origin this panel is published at, or '
  + 'http://backend:8080 inside the backend’s own Compose project.'

interface PoolSnippetInput {
  poolId: string
  token: string
  url: string
}

export function composeSnippet({ poolId, token, url }: PoolSnippetInput): string {
  return [
    '# ' + POOL_IMAGE_NOTE,
    'services:',
    '  plugin-pool:',
    `    image: ${POOL_IMAGE_PLACEHOLDER}`,
    '    # The pool host is not the image’s default program.',
    '    entrypoint: ["dotnet", "/app/Reeve.PluginHost.dll"]',
    '    # Reaps the child processes a plugin leaves behind.',
    '    init: true',
    '    # A pool that ends comes back and connects again.',
    '    restart: unless-stopped',
    '    # Time for a shutdown request to end the plugins it runs.',
    '    stop_grace_period: 30s',
    '    environment:',
    `      REEVE_POOL_ID: ${poolId}`,
    `      REEVE_POOL_URL: ${url}`,
    '      REEVE_POOL_TOKEN_FILE: /run/secrets/reeve_pool_token',
    '      # Plugin files the pool fetches go here.',
    '      REEVE_POOL_FILES_DIR: /var/lib/reeve',
    '    secrets:',
    '      - reeve_pool_token',
    '    # Nothing in the image is written to.',
    '    read_only: true',
    '    cap_drop:',
    '      - ALL',
    '    tmpfs:',
    '      - /tmp',
    '    volumes:',
    '      # Mounted at the directory the image made for its user, so the volume takes that owner.',
    '      - pool-files:/var/lib/reeve',
    'volumes:',
    '  pool-files:',
    '# Docker Compose 2.23.1 or later reads inline secret content.',
    'secrets:',
    '  reeve_pool_token:',
    `    content: ${token}`,
    '',
  ].join('\n')
}

export function helmSnippet({ poolId, token, url }: PoolSnippetInput): string {
  return [
    '# ' + POOL_IMAGE_NOTE + ' The chart uses the backend’s own image and tag.',
    `# A pool started from the chart connects to the backend at its Service; ${url} is for a pool run elsewhere.`,
    'pools:',
    `  - id: ${poolId}`,
    `    token: ${token}`,
    '',
  ].join('\n')
}
