export async function fetchExternal<T = unknown>(url: string): Promise<T> {
  const response = await fetch(url)
  if (!response.ok) {
    throw new Error(`External fetch failed: ${response.status} ${response.statusText} — ${url}`)
  }
  return response.json() as Promise<T>
}
