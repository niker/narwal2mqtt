<script setup lang="ts">
import { ref, computed, watch, onMounted, onUnmounted } from 'vue'
import { useRouter } from 'vue-router'
import { useDevices } from '../stores/devices'
import { apiGet, apiPost, apiPut, apiDel, imgUrl } from '../api'
import {
  taskLabel, fmtDuration, TANK_TEXT,
  FAN_LEVELS, FAN_LABELS, MOP_LEVELS, CLEAN_MODES,
} from '../labels'

const props = defineProps<{ id: string }>()
const dm = useDevices()
const router = useRouter()

const st = computed<any>(() => dm.states[props.id] || {})
const dev = computed(() => dm.devices.find(d => d.deviceId === props.id))
const working = computed<any>(() => st.value.working || null)
const isWorking = computed(() => {
  const t = st.value.task
  return !!t && t !== 'Idle' && t !== 'Unspecified'
})

// ---- map image (backend-rendered PNG, token via query) + vector overlay ----
const mapUrl = ref('')
const mapFailed = ref(false)
const meta = ref<any>(null)
let mapTimer: number | undefined
let tickTimer: number | undefined
function refreshMap() { mapUrl.value = imgUrl(`/api/devices/${props.id}/map.png`) }
function refreshMeta() { apiGet(`/api/devices/${props.id}/map/meta`).then(m => { meta.value = m }).catch(() => {}) }

// pose/path (grid-cell units, y-up) -> image pixels, same transform as backend renderer
const toPx = computed<null | ((x: number, y: number) => [number, number])>(() => {
  const m = meta.value
  if (!m?.width) return null
  const H = m.height
  const bl = m.border?.left ?? 0, bb = m.border?.bottom ?? 0
  // vendor mapping: col = x - border.left, row = H-1-(y - border.bottom)
  return (x: number, y: number): [number, number] => [x - bl, H - 1 - (y - bb)]
})
const pathPolys = computed<string[]>(() => {
  const f = toPx.value
  if (!f || !meta.value?.path?.length) return []
  const polys: string[] = []; let cur: string[] = []
  for (const p of meta.value.path as ([number, number] | null)[]) {
    if (!p) { if (cur.length > 1) polys.push(cur.join(' ')); cur = []; continue }
    const [x, y] = f(p[0], p[1]); cur.push(`${x.toFixed(1)},${y.toFixed(1)}`)
  }
  if (cur.length > 1) polys.push(cur.join(' '))
  return polys
})
const robot = computed(() => {
  const f = toPx.value, p = meta.value?.pose
  if (!f || !p) return null
  const [cx, cy] = f(p.x, p.y)
  const th = p.theta ?? 0
  // cell-frame heading (cos t, sin t) -> screen (cos t, -sin t)
  return { cx, cy, x2: cx + 7 * Math.cos(th), y2: cy - 7 * Math.sin(th) }
})

// ---- selects follow live state ----
const fan = ref('Normal')
const mop = ref('Normal')
watch(() => dm.states[props.id], (s: any) => {
  if (s?.fanLevel && FAN_LEVELS.includes(s.fanLevel)) fan.value = s.fanLevel
  if (s?.mopHumidity && MOP_LEVELS.includes(s.mopHumidity)) mop.value = s.mopHumidity
}, { immediate: true })

// ---- quick start: cloud-synced custom profiles first (shared with the vendor app), then standard presets ----
const profiles = ref<any[]>([])
async function loadProfiles() {
  try { profiles.value = await apiGet(`/api/devices/${props.id}/quick-profiles`) }
  catch { profiles.value = [] }
}
function runProfile(p: any) {
  if (p.kind === 'cloud') cmd(() => apiPost(`/api/devices/${props.id}/quick-start`, { schemeId: String(p.id) }))
  else cmd(() => dm.quickStart(props.id, p.profile))
}

// ---- full-fidelity profile editor: ordered steps, per-step strategy, drawn zones ----
interface Step {
  zoneType: number // 1 = room, 2 = drawn zone
  zoneId: number   // room id, or 1 for zones (vendor convention)
  mode: string; fanLevel: string; mopHumidity: string
  times: number; smart: boolean
  bounds?: { x: number; y: number }[] // selectionBounds in cell coords (y-up) for zones
}
const editing = ref(false)
const editId = ref('') // '' = new profile
const formName = ref('')
const steps = ref<Step[]>([])
function ensureRooms() { if (!dm.rooms[props.id]) dm.loadRooms(props.id).catch(() => {}) }
function defaultStep(): Step {
  return { zoneType: 1, zoneId: dm.rooms[props.id]?.[0]?.id ?? 1, mode: 'Sync', fanLevel: 'Strong', mopHumidity: 'Normal', times: 1, smart: false }
}
function newProfile() {
  editId.value = ''; formName.value = ''; steps.value = [defaultStep()]
  editing.value = true; ensureRooms()
}
async function editProfile(p: any) {
  ensureRooms()
  editId.value = String(p.id); formName.value = p.name
  try {
    const d = await apiGet(`/api/devices/${props.id}/custom-profiles/${editId.value}`)
    steps.value = (d.items || []).map((it: any) => ({
      zoneType: it.zoneType, zoneId: Number(it.zoneId), mode: it.mode,
      fanLevel: it.fanLevel, mopHumidity: it.mopHumidity,
      times: it.times || 1, smart: !!it.smart,
      bounds: it.selectionBounds || undefined,
    }))
    editing.value = true
  } catch (e: any) { dm.toast(e?.message || 'Cannot load profile', true) }
}
function addStep() { steps.value.push(defaultStep()) }
function removeStep(i: number) { steps.value.splice(i, 1) }
function moveStep(i: number, d: number) {
  const j = i + d
  if (j < 0 || j >= steps.value.length) return
  const [s] = steps.value.splice(i, 1); steps.value.splice(j, 0, s)
}
function stepRoomName(s: Step): string {
  return rooms.value.find(r => r.id === s.zoneId)?.name ?? `room ${s.zoneId}`
}
async function saveProfile() {
  if (!formName.value.trim()) { dm.toast('Profile needs a name', true); return }
  if (!steps.value.length) { dm.toast('Add at least one step', true); return }
  const items = steps.value.map((s, i) => ({
    zoneType: s.zoneType, zoneId: s.zoneId, mode: s.mode, fanLevel: s.fanLevel,
    mopHumidity: s.mopHumidity, times: Math.min(3, Math.max(1, s.times || 1)),
    smart: s.smart, order: i + 1,
    selectionBounds: s.zoneType === 2 && s.bounds?.length ? s.bounds : null,
  }))
  const body = { name: formName.value.trim(), items }
  try {
    const res = editId.value
      ? await apiPut(`/api/devices/${props.id}/custom-profiles/${editId.value}`, body)
      : await apiPost(`/api/devices/${props.id}/custom-profiles`, body)
    if (res && res.ok === false) { dm.toast(res.error || 'Save failed', true); return }
    dm.toast('Profile saved')
    editing.value = false; loadProfiles()
  } catch (e: any) { dm.toast(e?.message || 'Save failed', true) }
}
async function deleteProfile() {
  if (!editId.value) { editing.value = false; return }
  try {
    const res = await apiDel(`/api/devices/${props.id}/custom-profiles/${editId.value}`)
    if (res && res.ok === false) { dm.toast(res.error || 'Delete failed', true); return }
    dm.toast('Profile deleted')
    editing.value = false
    loadProfiles()
  } catch (e: any) { dm.toast(e?.message || 'Delete failed', true) }
}

// ---- zone drawing on the map while editing a profile ----
const drawFor = ref(-1) // step index currently being drawn (-1 = none)
const draft = ref<null | { x0: number; y0: number; x1: number; y1: number }>(null) // cell coords
let dragging = false
function cellFromEvent(ev: PointerEvent): [number, number] | null {
  const m = meta.value; const el = ev.currentTarget as Element
  if (!m?.width || !el) return null
  const r = el.getBoundingClientRect()
  const col = (ev.clientX - r.left) / r.width * m.width
  const row = (ev.clientY - r.top) / r.height * m.height // screen rows go down
  const bl = m.border?.left ?? 0, bb = m.border?.bottom ?? 0
  return [Math.round(col) + bl, Math.round(m.height - 1 - row) + bb] // world cells, y-up
}
function zoneDown(ev: PointerEvent) {
  if (drawFor.value < 0) return
  const c = cellFromEvent(ev); if (!c) return
  dragging = true
  draft.value = { x0: c[0], y0: c[1], x1: c[0], y1: c[1] };
  (ev.currentTarget as Element | null)?.setPointerCapture?.(ev.pointerId)
}
function zoneMove(ev: PointerEvent) {
  if (!dragging || drawFor.value < 0) return
  const c = cellFromEvent(ev); if (!c || !draft.value) return
  draft.value = { ...draft.value, x1: c[0], y1: c[1] }
}
function zoneUp() {
  if (!dragging) return
  dragging = false
  const d = draft.value, i = drawFor.value
  if (d && i >= 0 && Math.abs(d.x1 - d.x0) > 2 && Math.abs(d.y1 - d.y0) > 2) {
    const x0 = Math.min(d.x0, d.x1), x1 = Math.max(d.x0, d.x1)
    const y0 = Math.min(d.y0, d.y1), y1 = Math.max(d.y0, d.y1)
    // same ring order the vendor app writes: BL → TL → TR → BR
    steps.value[i].bounds = [{ x: x0, y: y0 }, { x: x0, y: y1 }, { x: x1, y: y1 }, { x: x1, y: y0 }]
    steps.value[i].zoneType = 2; steps.value[i].zoneId = 1
  }
  draft.value = null; drawFor.value = -1
}
function zoneRect(bounds?: { x: number; y: number }[]) {
  const m = meta.value
  if (!m?.width || !bounds?.length) return null
  const xs = bounds.map(p => p.x), ys = bounds.map(p => p.y)
  const bl = m.border?.left ?? 0, bb = m.border?.bottom ?? 0
  const c0 = Math.min(...xs) - bl, c1 = Math.max(...xs) - bl
  const r0 = m.height - 1 - (Math.max(...ys) - bb), r1 = m.height - 1 - (Math.min(...ys) - bb)
  // SVG <rect> needs width/height attributes — w/h would be silently ignored
  return { x: c0, y: r0, width: Math.max(1, c1 - c0), height: Math.max(1, r1 - r0) }
}
function draftRect() {
  const d = draft.value
  return d ? zoneRect([{ x: d.x0, y: d.y0 }, { x: d.x1, y: d.y1 }]) : null
}

// ---- tabs (advanced / raw cloud data) ----
type TabKey = 'consumables' | 'history' | 'settings'
const TABS: { key: TabKey; label: string }[] = [
  { key: 'consumables', label: 'Consumables' },
  { key: 'history', label: 'History' },
  { key: 'settings', label: 'Settings' },
]
const tab = ref<TabKey>('consumables')
const cloudData = ref<Record<string, any>>({})
async function loadTab(t: TabKey = tab.value) {
  try { cloudData.value[t] = await apiGet(`/api/devices/${props.id}/${t}`) }
  catch (e: any) { cloudData.value[t] = { error: e.message } }
}
watch(tab, () => loadTab())
function onAdvToggle(ev: Event) {
  if ((ev.target as HTMLDetailsElement).open && cloudData.value[tab.value] === undefined) loadTab()
}

// ---- room-targeted cleaning ----
const rooms = computed<any[]>(() => dm.rooms[props.id] || [])
const selected = ref<number[]>([])
const mode = ref('Sync') // default Vacuum & mop; persisted per user in prefs
apiGet('/api/auth/prefs').then((p: any) => {
  const m = p?.cleanMode
  if (m && CLEAN_MODES.some(x => x.value === m)) mode.value = m
}).catch(() => {})
watch(mode, (m) => apiPut('/api/auth/prefs', { cleanMode: m }).catch(() => {}))
const times = ref(1)
function toggleRoom(id: number) {
  const i = selected.value.indexOf(id)
  if (i >= 0) selected.value.splice(i, 1); else selected.value.push(id)
}
function roomColor(c: number): string {
  return '#' + (c >>> 0).toString(16).padStart(6, '0').slice(-6)
}
const DAY_NAMES: Record<string, string> = { SUN: 'Sun', MON: 'Mon', TUE: 'Tue', WED: 'Wed', THU: 'Thu', FRI: 'Fri', SAT: 'Sat' }
function cronInfo(cron: string): { time: string; days: string } {
  const f = (cron || '').split(/\s+/)
  const time = `${(f[2] ?? '0').padStart(2, '0')}:${(f[1] ?? '0').padStart(2, '0')}`
  let days = 'Every day'
  const dow = f[5]  // Quartz: sec min hour dayOfMonth month dayOfWeek [year]
  if (dow && dow !== '?' && dow !== '*') {
    const set = dow.split(',')
    if (set.length < 7) days = set.map(d => DAY_NAMES[d] || d).join(', ')
  }
  return { time, days }
}
const MODE_TEXT: Record<string, string> = {
  CLEAN_MODE_SWEEP: 'vacuum', CLEAN_MODE_MOP: 'mop', CLEAN_MODE_SWEEP_AND_MOP: 'vacuum & mop',
  CLEAN_MODE_SYNC_SWEEP_AND_MOP: 'vacuum & mop', CLEAN_MODE_SWEEP_THEN_MOP: 'vacuum then mop',
}
function schedMode(m?: string): string {
  return (m && MODE_TEXT[m]) || (m || '').replace(/^CLEAN_MODE_/, '').toLowerCase().replace(/_/g, ' ')
}
function roomNameOf(id: number): string { return rooms.value.find(r => r.id === id)?.name ?? `Room ${id}` }
function zoneBadges(s: any): string[] {
  const zs: any[] = s.zones || []
  if (!zs.length) return ['Whole home']
  const modes = new Set(zs.map(z => schedMode(z.mode)))
  const all = [...modes][0]
  if (modes.size === 1) {
    if (rooms.value.length && zs.length >= rooms.value.length) return [`All rooms · ${all}`]
    return [`${zs.map(z => roomNameOf(z.zoneId)).join(', ')} · ${all}`]
  }
  return zs.map(z => `${roomNameOf(z.zoneId)} · ${schedMode(z.mode)}`)
}
// ---- schedules panel (collapsible, above advanced) ----
const scheds = ref<any[]>([])
const schedLoaded = ref(false)
const tick = ref(Date.now())
async function loadScheds() {
  try { scheds.value = await apiGet(`/api/devices/${props.id}/schedules`) } catch { scheds.value = [] }
  schedLoaded.value = true
}
function onSchedToggle(ev: Event) {
  if ((ev.target as HTMLDetailsElement).open && !schedLoaded.value) loadScheds()
}
function toggleSched(s: any) {
  cmd(async () => {
    const r = await apiPost(`/api/devices/${props.id}/schedules/${s.id}/toggle`, {})
    if (r && r.ok === false) throw new Error(r.error || 'Toggle failed')
    s.enable = r?.enable ?? !s.enable
    dm.toast(s.enable ? 'Schedule enabled' : 'Schedule disabled')
  })
}
function runSched(s: any) {
  cmd(async () => {
    const r = await apiPost(`/api/devices/${props.id}/schedules/${s.id}/run-now`, {})
    if (r && r.ok === false) throw new Error(r.error || 'Start failed')
    dm.toast('Running scheduled task now')
  })
}
const DOW_NUM: Record<string, number> = { SUN: 0, MON: 1, TUE: 2, WED: 3, THU: 4, FRI: 5, SAT: 6 }
function cronVals(fld: string, max: number): number[] {
  const out: number[] = []
  for (const part of fld.split(',')) {
    const m = part.match(/^(\d+)-(\d+)(?:\/(\d+))?$/)
    const s2 = part.match(/^(\d+)\/(\d+)$/)
    if (part === '*' || part === '?') { for (let i = 0; i <= max; i++) out.push(i) }
    else if (m) { const st = +m[1], en = +m[2], step = +(m[3] || 1); for (let i = st; i <= en; i += step) out.push(i) }
    else if (s2) { const step = +s2[2]; for (let i = 0; i <= max; i += step) out.push(i) }
    else if (/^\d+$/.test(part)) out.push(+part)
    else if (DOW_NUM[part.toUpperCase()] !== undefined) out.push(DOW_NUM[part.toUpperCase()])
  }
  return out
}
function nextRun(cron: string): Date | null {
  const f = (cron || '').split(/\s+/)
  if (f.length < 6) return null
  const sec = cronVals(f[0], 59), min = cronVals(f[1], 59), hrs = cronVals(f[2], 23)
  const mons = cronVals(f[4], 12).filter(x => x >= 1)
  const dom = cronVals(f[3], 31), dow = cronVals(f[5], 6)
  const domSpec = f[3] !== '?' && f[3] !== '*'
  const dowSpec = f[5] !== '?' && f[5] !== '*'
  const now = new Date()
  for (let i = 0; i < 400; i++) {
    const d = new Date(now.getFullYear(), now.getMonth(), now.getDate() + i)
    if (!mons.includes(d.getMonth() + 1)) continue
    const domOk = dom.includes(d.getDate()), dowOk = dow.includes(d.getDay())
    if (domSpec && dowSpec) { if (!domOk && !dowOk) continue } // Quartz: OR when both set
    else if (domSpec) { if (!domOk) continue }
    else if (dowSpec) { if (!dowOk) continue }
    for (const h of hrs) for (const mi of min) for (const sc of sec) {
      const t = new Date(d.getFullYear(), d.getMonth(), d.getDate(), h, mi, sc)
      if (t > now) return t
    }
  }
  return null
}
function nextRelText(s: any): string {
  void tick.value
  if (s.enable === false) return ''
  const t = nextRun(s.cron)
  if (!t) return ''
  const diff = Math.round((t.getTime() - Date.now()) / 1000)
  if (diff < 60) return 'in <1 min'
  if (diff < 3600) return `in ${Math.floor(diff / 60)} min`
  if (diff < 86400) return `in ${Math.floor(diff / 3600)}h ${Math.floor((diff % 3600) / 60)}m`
  return `in ${Math.floor(diff / 86400)}d ${Math.floor((diff % 86400) / 3600)}h`
}
function nextAbsText(s: any): string {
  void tick.value
  if (s.enable === false) return ''
  const t = nextRun(s.cron)
  if (!t) return ''
  const days = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat']
  const hh = String(t.getHours()).padStart(2, '0'), mm = String(t.getMinutes()).padStart(2, '0')
  return `${days[t.getDay()]} ${hh}:${mm}`
}
function schedOnText(s: any): string {
  const parts: string[] = []
  const rel = nextRelText(s)
  if (rel) parts.push('next ' + rel)
  const abs = nextAbsText(s)
  if (abs) parts.push(abs)
  return parts.join(' · ')
}

function startRooms() {
  cmd(() => dm.startClean(props.id, {
    mode: mode.value,
    whole: selected.value.length === 0,
    rooms: selected.value,
    fanLevel: fan.value,
    mopHumidity: mop.value,
    times: times.value,
  }))
}

function cmd(fn: () => Promise<any>) {
  fn().catch((e: any) => dm.toast(e?.message || 'Request failed', true))
}

onMounted(async () => {
  if (!dm.devices.length) dm.load().catch(() => {})
  refreshMap()
  refreshMeta()
  loadProfiles()
  ensureRooms()
  mapTimer = window.setInterval(() => { refreshMap(); refreshMeta() }, 5000)
  tickTimer = window.setInterval(() => { tick.value = Date.now() }, 30_000)
})
onUnmounted(() => {
  if (mapTimer) clearInterval(mapTimer)
  if (tickTimer) clearInterval(tickTimer)
})
</script>

<template>
  <div class="row" style="margin-bottom:12px">
    <button class="linkish" @click="router.push('/')">← back</button>
    <h1 style="margin:0">{{ dev?.name || props.id }}</h1>
    <span class="badge" :class="st.online ? 'green' : 'red'">{{ st.online ? 'online' : 'offline' }}</span>
  </div>

  <div v-if="st.tanksAttention" class="tanks-banner">
    💧 Water tanks need attention — cleaning may be paused. Check / refill the clean-water tank and reinsert it firmly.
  </div>

  <div class="grid cols2">
    <div class="card">
      <div class="row" style="justify-content:space-between">
        <span style="font-size:18px">{{ taskLabel(st) }}</span>
        <span class="batt" :class="{ err: (st.battery ?? 0) <= 20 }">{{ Math.round(st.battery ?? 0) }}%</span>
      </div>
      <div class="bar"><div :style="{ width: (st.battery ?? 0) + '%' }"></div></div>

      <div style="margin-top:10px">
        <span v-if="st.stationContact === 'Charging'" class="badge green">charging</span>
        <span v-else-if="st.stationContact === 'Contacted'" class="badge">docked</span>
        <template v-if="working">
          <span class="badge">{{ Math.round(working.progress) }}% · {{ working.coveredAreaM2?.toFixed?.(1) }} m²</span>
          <span class="badge">{{ fmtDuration(working.timeConsumingS) }} elapsed</span>
          <span v-if="working.remainedTimeS > 0" class="badge">{{ fmtDuration(working.remainedTimeS) }} left</span>
        </template>
        <span v-for="e in (st.errors || []).filter((x: any) => x.code > 0)" :key="e.code" class="badge red">⚠ {{ e.detail || 'error ' + e.code }}</span>
      </div>

      <div class="row" style="margin-top:14px">
        <button v-if="isWorking && !st.paused" :disabled="!st.online" @click="cmd(() => dm.pause(props.id))">⏸ Pause</button>
        <button v-else-if="st.paused" class="primary" @click="cmd(() => dm.resume(props.id))">▶ Resume</button>
        <button class="danger" :disabled="!isWorking" @click="cmd(() => dm.stop(props.id))">■ Stop</button>
        <button :disabled="!st.online" @click="cmd(() => dm.returnDock(props.id))">⌂ Return to dock</button>
      </div>

      <h2 style="margin-top:16px">Quick start</h2>
      <div class="chips">
        <span v-for="p in profiles" :key="p.kind + (p.id || p.profile)" style="display:inline-flex;gap:3px;align-items:center">
          <button class="chip small" :disabled="!st.online" @click="runProfile(p)">{{ p.name }}</button>
          <button v-if="p.kind === 'cloud'" class="small" title="edit profile" @click="editProfile(p)">✎</button>
        </span>
        <button class="chip small" title="define a new custom profile (rooms, mode, fan, mop, passes)" @click="newProfile">+ new profile</button>
      </div>

      <div v-if="editing" class="editor">
        <h2>{{ editId ? 'Edit' : 'New' }} quick profile</h2>
        <input v-model="formName" placeholder="Profile name" style="min-width:200px" />
        <p class="dim" style="font-size:13px;margin:6px 0">Steps run in order — each has its own target (room or drawn zone) and strategy.</p>
        <div v-for="(s, i) in steps" :key="i" class="step">
          <div class="step-head">
            <span class="step-num">{{ i + 1 }}</span>
            <select v-if="s.zoneType === 1" v-model.number="s.zoneId" title="room to clean" style="min-width:130px">
              <option v-for="r in rooms" :key="r.id" :value="r.id">{{ r.name }}</option>
            </select>
            <span v-else class="badge zone">▦ drawn zone</span>
            <button class="small" :class="{ on: drawFor === i }"
              :title="s.zoneType === 2 ? 'redraw this zone on the map' : 'draw a zone for this step on the map'"
              @click="drawFor = drawFor === i ? -1 : i">▦ Draw zone</button>
            <span style="flex:1"></span>
            <button class="small" :disabled="i === 0" title="move up" @click="moveStep(i, -1)">↑</button>
            <button class="small" :disabled="i === steps.length - 1" title="move down" @click="moveStep(i, 1)">↓</button>
            <button class="small danger" title="remove step" @click="removeStep(i)">✕</button>
          </div>
          <div class="step-strategy">
            <label>Mode
              <select v-model="s.mode" title="cleaning strategy">
                <option v-for="m in CLEAN_MODES" :key="m.value" :value="m.value">{{ m.label }}</option>
              </select>
            </label>
            <label>Fan
              <select v-model="s.fanLevel" title="fan speed">
                <option v-for="f in FAN_LEVELS" :key="f" :value="f">{{ FAN_LABELS[f] || f }}</option>
              </select>
            </label>
            <label>Mop
              <select v-model="s.mopHumidity" title="mop humidity">
                <option v-for="m in MOP_LEVELS" :key="m" :value="m">{{ m }}</option>
              </select>
            </label>
            <label>Passes
              <input type="number" v-model.number="s.times" min="1" max="3" style="width:52px" title="passes" />
            </label>
            <label class="chk" title="smart pathing for this step"><input type="checkbox" v-model="s.smart" /> smart</label>
          </div>
        </div>
        <div class="row" style="margin-top:8px">
          <button class="small" @click="addStep">+ add step</button>
          <span v-if="drawFor >= 0" class="dim" style="font-size:13px">Drag a rectangle on the map for step {{ drawFor + 1 }}…</span>
        </div>
        <div class="row" style="margin-top:10px">
          <button class="primary" @click="saveProfile">Save</button>
          <button @click="editing = false; drawFor = -1">Cancel</button>
          <button v-if="editId" class="danger" @click="deleteProfile">Delete</button>
        </div>
      </div>

      <h2 style="margin-top:16px">Clean specific rooms</h2>
      <p v-if="!rooms.length" class="dim">No rooms yet — map a floor first (build map / a clean run discovers rooms).</p>
      <div class="roomgrid">
        <button v-for="r in rooms" :key="r.id" class="roomchip"
          :class="{ on: selected.includes(r.id) }" @click="toggleRoom(r.id)">
          <span class="swatch" :style="{ background: roomColor(r.color) }"></span>
          {{ r.name }}
        </button>
      </div>
      <div v-if="rooms.length" class="row" style="margin-top:8px">
        <button class="linkish small" @click="selected = rooms.map(r => r.id)">select all</button>
        <button class="linkish small" :disabled="!selected.length" @click="selected = []">clear</button>
      </div>
      <div class="cleanbar">
        <label>Mode
          <select v-model="mode">
            <option v-for="m in CLEAN_MODES" :key="m.value" :value="m.value">{{ m.label }}</option>
          </select>
        </label>
        <label>Passes
          <input type="number" v-model.number="times" min="1" max="3" style="width:64px" />
        </label>
        <span style="flex:1"></span>
        <button class="primary" :disabled="!st.online" @click="startRooms">
          {{ selected.length ? `▶ Clean ${selected.length} room(s)` : '▶ Clean whole map' }}
        </button>
      </div>

      <template v-if="working?.roomTimes?.length">
        <h2 style="margin-top:16px">Rooms this run</h2>
        <div class="row">
          <span v-for="rt in working.roomTimes" :key="rt.roomId" class="badge">
            {{ rooms.find(r => r.id === rt.roomId)?.name || ('room ' + rt.roomId) }}:
            {{ [rt.sweep && 'vac', rt.mop && 'mop', rt.sync && 'both'].filter(Boolean).join('+') || 'done' }}
          </span>
        </div>
      </template>
    </div>

    <div class="card mapbox">
      <div v-if="mapUrl && !mapFailed" style="position:relative">
        <img :src="mapUrl" alt="floor plan" @error="mapFailed = true" />
        <svg
          v-if="meta && toPx"
          :viewBox="`0 0 ${meta.width} ${meta.height}`"
          style="position:absolute;inset:0;width:100%;height:100%;pointer-events:none"
          preserveAspectRatio="none"
        >
          <polyline v-for="(pts, i) in pathPolys" :key="i" :points="pts" fill="none" stroke="#006eff" stroke-width="2" stroke-linejoin="round" stroke-linecap="round" opacity="0.9" />
          <g v-if="robot">
            <circle :cx="robot?.cx" :cy="robot?.cy" r="4.5" fill="#222" stroke="#fff" stroke-width="1.5" />
            <line :x1="robot?.cx" :y1="robot?.cy" :x2="robot?.x2" :y2="robot?.y2" stroke="#fff" stroke-width="1.5" />
          </g>
        </svg>
        <svg
          v-if="meta && editing"
          :viewBox="`0 0 ${meta.width} ${meta.height}`"
          style="position:absolute;inset:0;width:100%;height:100%"
          :style="{ pointerEvents: drawFor >= 0 ? 'auto' : 'none', cursor: drawFor >= 0 ? 'crosshair' : 'default' }"
          preserveAspectRatio="none"
          @pointerdown="zoneDown" @pointermove="zoneMove" @pointerup="zoneUp"
        >
          <template v-for="(s, i) in steps" :key="'z' + i">
            <rect v-if="zoneRect(s.bounds)" v-bind="zoneRect(s.bounds)"
              fill="rgba(30,110,255,0.20)" stroke="#1e6eff" :stroke-width="i === drawFor ? 2.5 : 1.5" />
          </template>
          <rect v-if="draftRect()" v-bind="draftRect()" fill="rgba(30,110,255,0.35)" stroke="#1e6eff" stroke-width="2.5" />
        </svg>
      </div>
      <div v-else class="dim" style="padding:24px">{{ mapFailed ? 'No map available yet — start a clean to build one.' : 'Loading map…' }}</div>
    </div>
  </div>

  <div class="card" style="margin-top:14px">
    <div class="row">
      <button class="small" :disabled="!st.hasStation || !st.online" @click="cmd(() => dm.washMop(props.id))">Wash mop</button>
      <button class="small" :disabled="!st.hasStation || !st.online" @click="cmd(() => dm.dryMop(props.id))">Dry mop</button>
      <button class="small" :disabled="!st.hasStation || !st.online" @click="cmd(() => dm.washDryMop(props.id))">Wash & dry mop</button>
      <button class="small" :disabled="!st.hasStation || !st.online" @click="cmd(() => dm.dustGather(props.id))">Dust gathering</button>
      <span style="flex:1"></span>
      <label class="dim" style="font-size:13px">Fan
        <select v-model="fan" @change="cmd(() => dm.setFan(props.id, fan))">
          <option v-for="f in FAN_LEVELS" :key="f" :value="f">{{ FAN_LABELS[f] || f }}</option>
        </select>
      </label>
      <label class="dim" style="font-size:13px">Mop
        <select v-model="mop" @change="cmd(() => dm.setMop(props.id, mop))">
          <option v-for="m in MOP_LEVELS" :key="m" :value="m">{{ m }}</option>
        </select>
      </label>
      <label class="dim" style="font-size:13px">Default mode
        <select v-model="mode">
          <option v-for="m in CLEAN_MODES" :key="m.value" :value="m.value">{{ m.label }}</option>
        </select>
      </label>
    </div>
    <div class="row" style="margin-top:10px">
      <span class="badge">Dust bin: {{ TANK_TEXT[st.dustBoxState] ?? st.dustBoxState ?? '—' }}</span>
      <span class="badge">Dust bag: {{ TANK_TEXT[st.dustBagState] ?? st.dustBagState ?? '—' }}</span>
      <span class="badge">Clean water: {{ TANK_TEXT[st.cleanWaterTank] ?? st.cleanWaterTank ?? '—' }}</span>
      <span class="badge">Dirty water: {{ TANK_TEXT[st.sewageTank] ?? st.sewageTank ?? '—' }}</span>
      <span class="badge" v-if="(st.heavyDetergentRemainPercent ?? -1) >= 0">Detergent: {{ st.heavyDetergentRemainPercent }}%</span>
    </div>
  </div>

  <details class="card" style="margin-top:14px" @toggle="onSchedToggle">
    <summary class="linkish" style="cursor:pointer">Schedules</summary>
    <p v-if="!schedLoaded" class="dim">Loading…</p>
    <p v-else-if="!scheds.length" class="dim">No scheduled tasks.</p>
    <div v-else class="sched">
      <div v-for="s in scheds" :key="s.id" class="schedrow" :class="{ off: s.enable === false }">
        <span class="sched-time">{{ cronInfo(s.cron).time }}</span>
        <div style="min-width:0;flex:1">
          <div class="sched-title">{{ cronInfo(s.cron).days }}
            <span class="sched-rel" v-if="s.enable === false || schedOnText(s)">({{ s.enable === false ? 'off' : schedOnText(s) }})</span></div>
          <div class="sched-zones">
            <span v-for="(b, i) in zoneBadges(s)" :key="i" class="badge">{{ b }}</span>
          </div>
        </div>
        <div class="sched-actions">
          <button class="small" @click="toggleSched(s)">{{ s.enable === false ? 'Enable' : 'Disable' }}</button>
          <button class="small" title="Start now with these settings" @click="runSched(s)">▶ Run now</button>
        </div>
      </div>
    </div>
  </details>

  <details class="card" style="margin-top:14px" @toggle="onAdvToggle">
    <summary class="linkish" style="cursor:pointer">Advanced — cloud data</summary>
    <div class="tabs" style="margin-top:10px">
      <button v-for="t in TABS" :key="t.key" :class="{ on: tab === t.key }" @click="tab = t.key">{{ t.label }}</button>
      <button class="small" title="reload this tab" @click="loadTab()">↻</button>
    </div>
    <p v-if="cloudData[tab] === undefined" class="dim">Loading…</p>
    <pre v-else class="json">{{ JSON.stringify(cloudData[tab], null, 2) }}</pre>
  </details>
</template>

<style scoped>
.editor { margin-top: 10px; padding: 12px; border: 1px solid var(--line);
  border-radius: var(--ri); background: rgba(0, 0, 0, .14); }
.step { display: flex; flex-direction: column; gap: 8px; margin-top: 9px; padding: 10px 12px;
  background: var(--card2); border: 1px solid var(--line); border-radius: var(--ri); }
.step-head { display: flex; align-items: center; gap: 7px; flex-wrap: wrap; }
.step-num { width: 23px; height: 23px; border-radius: 50%; background: var(--acc); color: #06231a;
  font-weight: 700; font-size: 12px; display: inline-flex; align-items: center;
  justify-content: center; flex: none; }
.step-strategy { display: flex; align-items: center; gap: 14px; flex-wrap: wrap;
  border-top: 1px dashed var(--line); padding-top: 9px; font-size: 12px; color: var(--dim); }
.step-strategy label { display: inline-flex; align-items: center; gap: 5px; }
.step-strategy select, .step-strategy input[type='number'] { padding: 5px 7px; font-size: 13px; }
.step-strategy .chk { cursor: pointer; }
button.on { border-color: var(--acc); color: var(--acc); }
.badge.zone { color: #6db1ff; border-color: #1e6eff; }
.roomgrid { display: flex; flex-wrap: wrap; gap: 8px; margin-top: 10px; }
.roomchip { display: inline-flex; align-items: center; gap: 8px; padding: 9px 14px;
  border-radius: 999px; background: var(--card2); border: 1px solid var(--line);
  cursor: pointer; font-size: 13px; transition: border-color .15s, box-shadow .15s; }
.roomchip:hover { border-color: var(--acc); }
.roomchip.on { border-color: var(--acc); color: var(--acc);
  box-shadow: 0 0 0 1px var(--acc) inset; font-weight: 600; }
.roomchip .swatch { width: 13px; height: 13px; border-radius: 3px; flex: none;
  border: 1px solid rgba(255, 255, 255, .35); box-shadow: 0 0 4px rgba(0, 0, 0, .35); }
.cleanbar { display: flex; align-items: center; gap: 14px; flex-wrap: wrap;
  margin-top: 12px; padding: 11px 13px; background: rgba(0, 0, 0, .14);
  border: 1px solid var(--line); border-radius: var(--ri); font-size: 12px; color: var(--dim); }
.cleanbar label { display: inline-flex; align-items: center; gap: 6px; }
.cleanbar select, .cleanbar input[type='number'] { padding: 6px 8px; font-size: 13px; }
.mapbox img { display: block; width: 100%; border-radius: var(--rp);
  filter: drop-shadow(0 3px 16px rgba(0, 0, 0, .45)); }
.sched { display: flex; flex-direction: column; gap: 9px; margin-top: 10px; }
.schedrow { display: flex; gap: 14px; align-items: flex-start; padding: 10px 13px;
  background: var(--card2); border: 1px solid var(--line); border-radius: var(--ri); }
.schedrow.off { opacity: .45; }
.sched-time { font-size: 21px; font-weight: 700; font-variant-numeric: tabular-nums; min-width: 62px; }
.sched-title { font-weight: 600; display: flex; align-items: center; gap: 8px; }
.sched-rel { font-weight: 400; font-size: 13px; color: var(--dim); }
.sched-zones { display: flex; gap: 6px; flex-wrap: wrap; margin-top: 6px; }
.sched-actions { display: flex; flex-direction: column; gap: 6px; margin-left: auto; flex: none; }
</style>
