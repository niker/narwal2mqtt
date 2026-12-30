import * as signalR from '@microsoft/signalr'
import { getToken } from './api'

let conn: signalR.HubConnection | null = null
const handlers = new Map<string, (data: any) => void>()

export function liveOn(evt: string, fn: (data: any) => void) {
  handlers.set(evt, fn)
  conn?.on(evt, fn)
}
export function liveOff(evt: string) {
  handlers.delete(evt)
  // unregistration happens on next reconnect; stale handler is harmless
}

export function connectLive() {
  if (conn) return conn
  conn = new signalR.HubConnectionBuilder()
    .withUrl('/hubs/narwal', { accessTokenFactory: () => getToken() })
    .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
    .configureLogging(signalR.LogLevel.Warning)
    .build()
  for (const [evt, fn] of handlers) conn.on(evt, fn)
  conn.start().catch(() => { /* retries via reconnect logic below */ })
  conn.onclose(() => { setTimeout(() => conn?.start().catch(() => {}), 3000) })
  return conn
}

export function disconnectLive() {
  conn?.stop().catch(() => {})
  conn = null
  handlers.clear()
}
