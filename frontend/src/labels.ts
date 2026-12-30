// Human-readable labels mirroring backend wire enums (serialized as strings).
export const TASK_LABELS: Record<string, string> = {
  Unspecified: 'Unknown', Idle: 'Idle', Sweep: 'Vacuuming', Mop: 'Mopping',
  SweepThenMop: 'Vacuum → mop', SweepAndMop: 'Vacuum & mop', SmartClean: 'Smart clean',
  BuildMap: 'Building map', Parking: 'Docking', Departure: 'Leaving dock', Recall: 'Returning to dock',
  NetConfig: 'Network setup', Upgrade: 'Upgrading', Relocalization: 'Relocalizing',
  WashAndDryMop: 'Washing & drying mop', Pairing: 'Pairing', UpdateMap: 'Updating map',
  CompositeClean: 'Cleaning', DustGathering: 'Dust gathering', DryStationBag: 'Drying station bag',
  Telecontrol: 'Manual control', MaintainFloor: 'Maintaining floor', SearchPerson: 'Searching person',
  VideoCruise: 'Video cruise', SearchPet: 'Searching pet', WaitingCommand: 'Waiting',
}
export const FAN_LEVELS = ['Mute', 'Normal', 'Strong', 'Deep', 'Super']
export const FAN_LABELS: Record<string, string> = { Mute: 'Quiet', Normal: 'Normal', Strong: 'Strong', Deep: 'Deep', Super: 'Max' }
export const MOP_LEVELS = ['Dry', 'Normal', 'Wet']
export const CLEAN_MODES = [
  { value: 'Sweep', label: 'Vacuum only' },
  { value: 'Mop', label: 'Mop only' },
  { value: 'Sync', label: 'Vacuum & mop' },
  { value: 'SweepThenMop', label: 'Vacuum then mop' },
]
export const QUICK_PROFILES = [
  { value: 'QuickClean', label: 'Quick clean' },
  { value: 'Vacuum', label: 'Vacuum only' },
  { value: 'Mop', label: 'Mop only' },
  { value: 'Sync', label: 'Vacuum & mop' },
  { value: 'SweepThenMop', label: 'Vacuum → mop' },
]
export const TANK_TEXT = ['Unknown', 'Installed', 'Missing'] // generic installed/missing-ish enums vary
export function taskLabel(s: any): string {
  if (!s) return 'No data'
  let l = TASK_LABELS[s.task] || s.task || 'Unknown'
  if (s.paused) l += ' (paused)'
  return l
}
export function fmtDuration(sec: number): string {
  if (!sec || sec < 0) return '—'
  const m = Math.floor(sec / 60)
  return m >= 60 ? `${Math.floor(m / 60)}h ${m % 60}m` : `${m}m ${Math.floor(sec % 60)}s`
}
