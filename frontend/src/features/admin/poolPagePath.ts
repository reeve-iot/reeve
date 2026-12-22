export function poolPagePath(poolId: string): string {
  return `/app/admin/plugin-pools/${encodeURIComponent(poolId)}`
}
