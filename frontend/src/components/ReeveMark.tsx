export function ReeveMark({ size = 28 }: { size?: number }) {
  return (
    <svg width={size} height={size} viewBox="0 0 60 60" fill="none"
         stroke="currentColor" strokeWidth={4} strokeLinecap="round" aria-hidden="true" focusable="false">
      <line x1="12" y1="10" x2="12" y2="50" /><line x1="22" y1="10" x2="22" y2="50" />
      <line x1="32" y1="10" x2="32" y2="50" /><line x1="42" y1="10" x2="42" y2="50" />
      <line x1="6" y1="48" x2="48" y2="12" stroke="#C9A267" />
    </svg>
  )
}
