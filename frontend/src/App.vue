<script setup lang="ts">
import { useRoute, useRouter } from 'vue-router'
import { useAuth } from './stores/auth'
import { useDevices } from './stores/devices'
import { computed } from 'vue'

const auth = useAuth()
const devices = useDevices()
const route = useRoute()
const router = useRouter()
const showNav = computed(() => route.path !== '/login')
</script>

<template>
  <div class="shell">
    <header v-if="showNav" class="topbar">
      <span class="brand" @click="router.push('/')">🤖 Narwal Web</span>
      <nav>
        <router-link to="/">Devices</router-link>
        <router-link v-if="auth.isAdmin" to="/admin">Admin</router-link>
      </nav>
      <span class="spacer"></span>
      <span class="who">{{ auth.user }}<template v-if="auth.role"> · {{ auth.role }}</template></span>
      <button class="linkish" @click="auth.logout(); router.push('/login')">Log out</button>
    </header>
    <main><router-view /></main>
    <div v-if="devices.lastToast" class="toast" :class="{ err: devices.toastErr }">{{ devices.lastToast }}</div>
  </div>
</template>
