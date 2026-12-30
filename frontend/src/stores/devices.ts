import { defineStore } from 'pinia'
import { apiGet, apiPost, apiPut } from '../api'
import { liveOn, connectLive } from '../live'

export interface Device { deviceId: string; name: string; productId: string; firmwareVersion?: string; sn?: string }

export const useDevices = defineStore('devices', {
  state: () => ({
    devices: [] as Device[],
    states: {} as Record<string, any>,
    rooms: {} as Record<string, any[]>,
    lastToast: '' as string,
    toastErr: false,
    live: false,
  }),
  actions: {
    toast(msg: string, err = false) {
      this.lastToast = msg
      this.toastErr = err
      setTimeout(() => { if (this.lastToast === msg) this.lastToast = '' }, 5000)
    },
    async handle(r: any, okMsg = 'Done') {
      // CommandResult {ok,error} from every control endpoint
      if (r && r.ok) this.toast(okMsg)
      else this.toast((r && r.error) || 'Command failed', true)
      return r
    },
    async load() {
      this.devices = await apiGet('/api/devices')
      for (const d of this.devices) await this.refresh(d.deviceId).catch(() => {})
      this.setupLive()
    },
    async refresh(id: string) {
      const s = await apiGet(`/api/devices/${id}/state`)
      if (s && !s.error) this.states[id] = s
    },
    async loadRooms(id: string) {
      this.rooms[id] = await apiGet(`/api/devices/${id}/rooms`)
    },
    setupLive() {
      if (this.live) return
      this.live = true
      for (const d of this.devices) {
        liveOn(`state:${d.deviceId}`, () => this.refresh(d.deviceId))
        liveOn(`working:${d.deviceId}`, () => this.refresh(d.deviceId))
      }
      liveOn('devices', () => this.load())
      connectLive()
    },
    // ---- commands ----
    quickStart(id: string, profile: string) { return apiPost(`/api/devices/${id}/quick-start`, { profile }).then((r: any) => this.handle(r, 'Started')) },
    startClean(id: string, body: any) { return apiPost(`/api/devices/${id}/clean/start`, body).then((r: any) => this.handle(r, 'Cleaning started')) },
    pause(id: string) { return apiPost(`/api/devices/${id}/pause`).then((r: any) => this.handle(r)) },
    resume(id: string) { return apiPost(`/api/devices/${id}/resume`).then((r: any) => this.handle(r)) },
    stop(id: string) { return apiPost(`/api/devices/${id}/stop`).then((r: any) => this.handle(r)) },
    returnDock(id: string) { return apiPost(`/api/devices/${id}/return-dock`).then((r: any) => this.handle(r, 'Returning')) },
    washMop(id: string) { return apiPost(`/api/devices/${id}/wash-mop`).then((r: any) => this.handle(r)) },
    dryMop(id: string) { return apiPost(`/api/devices/${id}/dry-mop`).then((r: any) => this.handle(r)) },
    washDryMop(id: string) { return apiPost(`/api/devices/${id}/wash-dry-mop`).then((r: any) => this.handle(r)) },
    dustGather(id: string) { return apiPost(`/api/devices/${id}/dust-gather`).then((r: any) => this.handle(r)) },
    setFan(id: string, level: string) { return apiPut(`/api/devices/${id}/fan-level`, { level }).then((r: any) => this.handle(r, `Fan: ${level}`)) },
    setMop(id: string, level: string) { return apiPut(`/api/devices/${id}/mop-humidity`, { level }).then((r: any) => this.handle(r, `Mop humidity: ${level}`)) },
  },
})
