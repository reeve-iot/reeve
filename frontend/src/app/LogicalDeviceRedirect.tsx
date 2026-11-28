import { Navigate, useParams } from 'react-router-dom'

export function LogicalDeviceRedirect() {
  const { deviceId } = useParams<{ deviceId: string }>()
  return <Navigate to={deviceId ? `/app/logical-devices/${deviceId}` : '/app/logical-devices'} replace />
}
