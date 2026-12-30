<script setup lang="ts">
import { ref } from 'vue'
import { useRouter } from 'vue-router'
import { useAuth } from '../stores/auth'

const auth = useAuth()
const router = useRouter()
const username = ref('admin')
const password = ref('')
const busy = ref(false)
const err = ref('')

async function submit() {
  busy.value = true; err.value = ''
  try {
    await auth.login(username.value, password.value)
    router.push('/')
  } catch (e: any) {
    err.value = e.message || 'Login failed'
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <div class="login-wrap">
    <div class="card login-card">
      <h1>🤖 Narwal Web</h1>
      <form @submit.prevent="submit">
        <input v-model="username" placeholder="Username" autocomplete="username" />
        <input v-model="password" type="password" placeholder="Password" autocomplete="current-password" />
        <button class="primary" :disabled="busy">{{ busy ? 'Signing in…' : 'Sign in' }}</button>
        <p v-if="err" class="err">{{ err }}</p>
        <p class="dim" style="font-size:13px">Default account: admin / admin</p>
      </form>
    </div>
  </div>
</template>
