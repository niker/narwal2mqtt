<script setup lang="ts">
import { onMounted, onUnmounted } from 'vue'
import { useRouter } from 'vue-router'
import { useDevices } from '../stores/devices'
import { taskLabel } from '../labels'

const dm = useDevices()
const router = useRouter()
let timer: number | undefined

onMounted(async () => {
  await dm.load().catch(() => {})
  timer = window.setInterval(() => dm.devices.forEach(d => dm.refresh(d.deviceId).catch(() => {})), 5000)
})
onUnmounted(() => timer && clearInterval(timer))

function battCls(s: any) { return s?.battery <= 20 ? 'err' : '' }
</script>

<template>
  <h1>Devices</h1>
  <p v-if="!dm.devices.length" class="dim">No vacuums found (cloud login may still be warming up — reload).</p>
  <div class="grid" style="grid-template-columns: repeat(auto-fill, minmax(300px, 1fr))">
    <div v-for="d in dm.devices" :key="d.deviceId" class="card devcard" @click="router.push('/device/' + d.deviceId)">
      <div class="row" style="justify-content:space-between">
        <strong style="font-size:17px">{{ d.name }}</strong>
        <span class="badge" :class="dm.states[d.deviceId]?.online ? 'green' : 'red'">
          {{ dm.states[d.deviceId]?.online ? 'online' : 'offline' }}</span>
      </div>
      <div class="row" style="justify-content:space-between; margin-top:10px">
        <span>{{ taskLabel(dm.states[d.deviceId]) }}</span>
        <span class="batt" :class="battCls(dm.states[d.deviceId])">{{ Math.round(dm.states[d.deviceId]?.battery ?? 0) }}%</span>
      </div>
      <div class="bar"><div :style="{ width: (dm.states[d.deviceId]?.battery ?? 0) + '%' }"></div></div>
      <div style="margin-top:10px">
        <span v-if="dm.states[d.deviceId]?.tanksAttention" class="badge red">💧 tanks</span>
        <span v-if="dm.states[d.deviceId]?.stationContact === 'Charging'" class="badge green">charging</span>
        <span v-else-if="dm.states[d.deviceId]?.stationContact === 'Contacted'" class="badge">docked</span>
        <span v-if="dm.states[d.deviceId]?.working" class="badge">{{ Math.round(dm.states[d.deviceId].working.progress) }}% · {{ dm.states[d.deviceId].working.coveredAreaM2?.toFixed?.(1) }} m²</span>
        <span v-for="e in (dm.states[d.deviceId]?.errors || []).filter((x: any) => x.code > 0)" :key="e.code" class="badge red">⚠ {{ e.detail || 'error ' + e.code }}</span>
      </div>
      <div class="dim" style="font-size:12px; margin-top:10px">{{ d.firmwareVersion }} · {{ d.sn }}</div>
    </div>
  </div>
</template>
