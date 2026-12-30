// API client with JWT handling. Token also accepted via ?access_token= (HA iframe / SignalR).
const LS_KEY = 'narwal_token'

export function getToken(): string { return localStorage.getItem(LS_KEY) || '' }
export function setToken(t: string) { localStorage.setItem(LS_KEY, t) }
export function clearToken() { localStorage.removeItem(LS_KEY) }

// capture ?access_token= / ?token= once (Home Assistant iframe), then strip from URL
export function captureQueryToken() {
  const q = new URLSearchParams(location.search)
  const t = q.get('access_token') || q.get('token')
  if (t) {
    setToken(t)
    q.delete('access_token'); q.delete('token')
    const qs = q.toString()
    history.replaceState(null, '', location.pathname + (qs ? '?' + qs : ''))
  }
}

export class ApiError extends Error {
  status: number
  constructor(status: number, msg: string) { super(msg); this.status = status }
}

let onUnauthorized: (() => void) | null = null
export function setOnUnauthorized(fn: () => void) { onUnauthorized = fn }

async function request(path: string, init: RequestInit = {}): Promise<any> {
  const headers: Record<string, string> = { ...(init.headers as any || {}) }
  const tok = getToken()
  if (tok) headers['Authorization'] = 'Bearer ' + tok
  const res = await fetch(path, { ...init, headers })
  if (res.status === 401) { clearToken(); onUnauthorized?.(); throw new ApiError(401, 'unauthorized') }
  const text = await res.text()
  let data: any = null
  try { data = text ? JSON.parse(text) : null } catch { data = text }
  if (!res.ok) throw new ApiError(res.status, (data && data.error) || res.statusText)
  return data
}

export const apiGet = (p: string) => request(p)
export const apiPost = (p: string, body?: any) => request(p, {
  method: 'POST',
  headers: body !== undefined ? { 'Content-Type': 'application/json' } : {},
  body: body !== undefined ? JSON.stringify(body) : undefined,
})
export const apiPut = (p: string, body: any) => request(p, {
  method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body),
})
export const apiDel = (p: string) => request(p, { method: 'DELETE' })

export async function oauthPassword(username: string, password: string): Promise<any> {
  const res = await fetch('/api/oauth/token', {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
    body: new URLSearchParams({ grant_type: 'password', username, password }),
  })
  const data = await res.json().catch(() => ({}))
  if (!res.ok) throw new ApiError(res.status, data.error_description || data.error || res.statusText)
  return data
}

// URL for <img> endpoints — token via query string
export function imgUrl(path: string): string {
  const sep = path.includes('?') ? '&' : '?'
  return `${path}${sep}access_token=${encodeURIComponent(getToken())}&t=${Date.now()}`
}
