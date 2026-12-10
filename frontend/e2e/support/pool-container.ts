import { spawnSync } from 'node:child_process'

export const POOL_CONTAINER_LABEL = 'reeve.e2e.pool'

const POOL_HOST_ENTRYPOINT = 'dotnet'
const POOL_HOST_ASSEMBLY = '/app/Reeve.PluginHost.dll'
const BACKEND_PORT = 8080
const TOKEN_VARIABLE = 'REEVE_POOL_TOKEN'
const FILES_DIRECTORY = '/var/lib/reeve'
const DOCKER_TIMEOUT_MS = 60_000

function stackPrefix() {
  return process.env.E2E_STACK_PREFIX ?? 'reeve-e2e'
}

function backendContainerName() {
  return process.env.E2E_BACKEND_CONTAINER ?? `${stackPrefix()}-backend`
}

function poolContainerName(poolId: string) {
  return `${stackPrefix()}-pool-${poolId}`
}

function docker(args: string[], env?: Record<string, string>) {
  const result = spawnSync('docker', args, {
    encoding: 'utf8',
    timeout: DOCKER_TIMEOUT_MS,
    env: env ? { ...process.env, ...env } : process.env,
  })
  const stderr = [result.error?.message, result.stderr].filter(Boolean).join(' ')
  return { status: result.status, stdout: result.stdout ?? '', stderr }
}

export function startPoolContainer(poolId: string, token: string) {
  const name = poolContainerName(poolId)
  const result = docker(
    [
      'run',
      '--detach',
      '--init',
      '--name', name,
      '--network', process.env.E2E_COMPOSE_NETWORK ?? 'reeve-e2e_default',
      '--label', `${POOL_CONTAINER_LABEL}=${stackPrefix()}`,
      '--env', `REEVE_POOL_ID=${poolId}`,
      '--env', `REEVE_POOL_URL=http://${backendContainerName()}:${BACKEND_PORT}`,
      '--env', TOKEN_VARIABLE,
      '--env', `REEVE_POOL_FILES_DIR=${FILES_DIRECTORY}`,
      '--entrypoint', POOL_HOST_ENTRYPOINT,
      process.env.E2E_BACKEND_IMAGE ?? 'reeve-e2e-backend:local',
      POOL_HOST_ASSEMBLY,
    ],
    { [TOKEN_VARIABLE]: token },
  )
  if (result.status !== 0) {
    throw new Error(`docker run for the pool container ${name} failed with status ${result.status}: ${result.stderr.trim()}`)
  }
}

export function stopPoolContainer(poolId: string) {
  const name = poolContainerName(poolId)
  const result = docker(['stop', name])
  if (result.status !== 0) {
    throw new Error(`docker stop of the pool container ${name} failed with status ${result.status}: ${result.stderr.trim()}`)
  }
}

export function removeLabelledPoolContainers() {
  const listed = docker([
    'ps', '--all', '--quiet', '--filter', `label=${POOL_CONTAINER_LABEL}=${stackPrefix()}`,
  ])
  if (listed.status !== 0) {
    throw new Error(`docker ps for the pool containers failed with status ${listed.status}: ${listed.stderr.trim()}`)
  }

  const ids = listed.stdout.split(/\s+/).filter((id) => id !== '')
  if (ids.length === 0) {
    return
  }

  const removed = docker(['rm', '--force', '--volumes', ...ids])
  if (removed.status !== 0) {
    throw new Error(`docker rm of the pool containers failed with status ${removed.status}: ${removed.stderr.trim()}`)
  }
}
