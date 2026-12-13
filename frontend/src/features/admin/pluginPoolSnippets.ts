export const POOL_IMAGE_PLACEHOLDER = '<the backend image and tag>'

export const POOL_IMAGE_NOTE =
  'The pool runs exactly the image and tag of the backend: the handshake refuses any other build.'

export const POOL_TOKEN_FILE_NOTE =
  'Keep each token file as deploy/secrets/ is kept: the directory at mode 0700 and the file at mode 0644, owned by ' +
  'the operator. On another machine, use a directory only the operator can read and the file at mode 0644.'

export const POOL_URL_PLACEHOLDER = '<the URL the pool dials>'

export const POOL_URL_HINT =
  'A container cannot reach a loopback address. Use the origin this panel is published at.'

export const POOL_OVERLAY_FILE = 'deploy/docker-compose.plugin-pool.yml'

export const POOL_OVERLAY_TOKEN_FILE = 'deploy/secrets/plugin-pool-token'

interface PoolSnippetInput {
  poolId: string
  token: string
  url: string
}

export function composeTokenFile(poolId: string): string {
  return `secrets/reeve-pool-token-${poolId}`
}

function quoted(value: string): string {
  return JSON.stringify(value)
}

export function overlayEnvLines({ poolId }: Pick<PoolSnippetInput, 'poolId'>): string {
  return `REEVE_POOL_ID=${poolId}\n`
}

export function composeSnippet({ poolId, url }: Omit<PoolSnippetInput, 'token'>): string {
  const secret = `reeve_pool_token_${poolId}`
  const volume = `pool-files-${poolId}`
  return [
    '# ' + POOL_IMAGE_NOTE,
    'services:',
    `  plugin-pool-${poolId}:`,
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
    `      REEVE_POOL_ID: ${quoted(poolId)}`,
    `      REEVE_POOL_URL: ${quoted(url)}`,
    `      REEVE_POOL_TOKEN_FILE: /run/secrets/${secret}`,
    '      # Plugin files the pool fetches go here.',
    '      REEVE_POOL_FILES_DIR: /var/lib/reeve',
    '    secrets:',
    `      - ${secret}`,
    '    # A plugin cannot change the image’s files, so nothing it runs can alter what the pool is made of.',
    '    read_only: true',
    '    cap_drop:',
    '      - ALL',
    '    security_opt:',
    '      - no-new-privileges:true',
    '    deploy:',
    '      resources:',
    '        limits:',
    '          memory: 1G',
    '    # Temporary files, kept in memory: the rest of the root is read-only.',
    '    tmpfs:',
    '      - /tmp',
    '    volumes:',
    '      # Mounted at the directory the image made for its user, so the volume takes that owner.',
    `      - ${volume}:/var/lib/reeve`,
    'volumes:',
    `  ${volume}:`,
    'secrets:',
    `  ${secret}:`,
    `    file: ./${composeTokenFile(poolId)}`,
    '',
  ].join('\n')
}

export function helmSnippet({ poolId, token, url }: PoolSnippetInput): string {
  return [
    '# ' + POOL_IMAGE_NOTE + ' The chart uses the backend’s own image and tag.',
    `# A pool started from the chart connects to the backend at its Service; ${url} is for a pool run elsewhere.`,
    'pools:',
    `  - id: ${quoted(poolId)}`,
    `    token: ${quoted(token)}`,
    '    # Optional: the pool container’s environment, rendered last so it wins.',
    '    # extraEnv:',
    '    #   - name: DOTNET_gcServer',
    '    #     value: "0"',
    '',
  ].join('\n')
}
