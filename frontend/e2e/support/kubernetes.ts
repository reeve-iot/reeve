import { spawn } from 'node:child_process'
import { KUBE_NAMESPACE } from './env'
import { waitFor } from './api'

const INSTANCE_LABEL = 'reeve-iot.dev/workload-instance'
const SIMULATOR_NODE_PORT = 30179
const SIMULATOR_PORT = 5179

interface KubeObject {
  metadata: { name: string; deletionTimestamp?: string }
}

interface KubePod extends KubeObject {
  status?: { podIP?: string }
}

export interface WorkloadPod {
  name: string
  ip: string
}

async function kubectl(args: string[], input?: string): Promise<string> {
  return new Promise((resolve, reject) => {
    const child = spawn('kubectl', ['--namespace', KUBE_NAMESPACE, ...args], { stdio: ['pipe', 'pipe', 'pipe'] })
    let stdout = ''
    let stderr = ''
    child.stdout.on('data', (chunk: Buffer) => { stdout += chunk.toString() })
    child.stderr.on('data', (chunk: Buffer) => { stderr += chunk.toString() })
    child.on('error', (error) => reject(new Error(`kubectl could not start: ${error.message}`)))
    child.on('close', (code) => {
      if (code === 0) {
        resolve(stdout)
      } else {
        reject(new Error(`kubectl ${args.join(' ')} exited ${code}: ${stderr.trim()}`))
      }
    })
    child.stdin.end(input ?? '')
  })
}

async function listByInstance<T extends KubeObject>(kind: 'pods' | 'deployments', instanceId: string): Promise<T[]> {
  const body = JSON.parse(await kubectl(['get', kind, '-l', `${INSTANCE_LABEL}=${instanceId}`, '-o', 'json'])) as { items: T[] }
  return body.items
}

export async function workloadPods(instanceId: string): Promise<WorkloadPod[]> {
  const pods = await listByInstance<KubePod>('pods', instanceId)
  return pods
    .filter((pod) => !pod.metadata.deletionTimestamp)
    .map((pod) => ({ name: pod.metadata.name, ip: pod.status?.podIP ?? '' }))
}

export async function workloadPodOn(instanceId: string, ip: string): Promise<WorkloadPod> {
  const pods = await workloadPods(instanceId)
  const pod = pods.find((candidate) => candidate.ip === ip)
  if (!pod) {
    throw new Error(
      `no pod labelled ${INSTANCE_LABEL}=${instanceId} has the address ${ip} a pool silo advertises; pods: ${pods.map((candidate) => `${candidate.name}=${candidate.ip}`).join(', ')}`,
    )
  }
  return pod
}

export async function workloadPodNames(instanceId: string): Promise<string[]> {
  return (await workloadPods(instanceId)).map((pod) => pod.name).sort()
}

export async function requireWorkloadPods(instanceId: string, expected: number): Promise<string[]> {
  return waitFor(`${expected} pod(s) labelled ${INSTANCE_LABEL}=${instanceId} in namespace ${KUBE_NAMESPACE}`, async () => {
    const names = await workloadPodNames(instanceId)
    if (names.length === 0) {
      throw new Error(
        `no pod carries ${INSTANCE_LABEL}=${instanceId}: either the Kubernetes provider labels its pods with another key or the instance id is not its value. List them with: kubectl -n ${KUBE_NAMESPACE} get pods --show-labels`,
      )
    }
    return names.length === expected ? names : null
  }, 180_000, 2_000)
}

export async function deletePod(name: string): Promise<void> {
  await kubectl(['delete', 'pod', name, '--wait=false'])
}

export async function waitForPodDeletion(name: string): Promise<void> {
  await kubectl(['wait', '--for=delete', `pod/${name}`, '--timeout=120s'])
}

export async function restartWorkloadDeployment(instanceId: string, timeoutSeconds: number): Promise<void> {
  const deployments = await listByInstance('deployments', instanceId)
  if (deployments.length !== 1) {
    throw new Error(
      `expected one Deployment labelled ${INSTANCE_LABEL}=${instanceId}, found ${deployments.length}. List them with: kubectl -n ${KUBE_NAMESPACE} get deployments --show-labels`,
    )
  }
  const target = `deployment/${deployments[0].metadata.name}`
  await kubectl(['rollout', 'restart', target])
  await kubectl(['rollout', 'status', target, `--timeout=${timeoutSeconds}s`])
}

export async function exposeSimulator(instanceId: string): Promise<void> {
  await requireWorkloadPods(instanceId, 1)
  const service = {
    apiVersion: 'v1',
    kind: 'Service',
    metadata: { name: 'e2e-simulator' },
    spec: {
      type: 'NodePort',
      selector: { [INSTANCE_LABEL]: instanceId },
      ports: [{ name: 'http', port: SIMULATOR_PORT, targetPort: SIMULATOR_PORT, nodePort: SIMULATOR_NODE_PORT }],
    },
  }
  await kubectl(['apply', '-f', '-'], JSON.stringify(service))
}
