<script setup lang="ts">
import { ref, onMounted } from 'vue'
import { apiGet, apiPost, apiPut, apiDel } from '../api'
import { useDevices } from '../stores/devices'

const dm = useDevices()
const users = ref<any[]>([])
const tokens = ref<any[]>([])
const nu = ref({ username: '', password: '', role: 'user' })
const issued = ref<any>(null)
const err = ref('')
const origin = location.origin

async function load() {
  err.value = ''
  try {
    users.value = await apiGet('/api/admin/users')
    tokens.value = await apiGet('/api/admin/tokens')
  } catch (e: any) { err.value = e.message || 'Admin API unavailable' }
}

async function addUser() {
  if (!nu.value.username || !nu.value.password) return dm.toast('Username and password required', true)
  try {
    await apiPost('/api/admin/users', nu.value)
    nu.value = { username: '', password: '', role: 'user' }
    dm.toast('User created')
    await load()
  } catch (e: any) { dm.toast(e.message || 'Create failed', true) }
}

async function resetPw(u: any) {
  const p = window.prompt(`New password for ${u.username}:`)
  if (!p) return
  try { await apiPut(`/api/admin/users/${u.id}`, { password: p, role: u.role }); dm.toast('Password updated') }
  catch (e: any) { dm.toast(e.message || 'Update failed', true) }
}

async function delUser(u: any) {
  if (!window.confirm(`Delete user ${u.username}?`)) return
  try { await apiDel(`/api/admin/users/${u.id}`); dm.toast('User deleted'); await load() }
  catch (e: any) { dm.toast(e.message || 'Delete failed', true) }
}

async function mkToken() {
  const name = window.prompt('API token name:', 'home-assistant') || 'api-token'
  try {
    issued.value = await apiPost('/api/admin/tokens', { name })
    dm.toast('Token created — copy the secret now')
    await load()
  } catch (e: any) { dm.toast(e.message || 'Token create failed', true) }
}

async function delToken(t: any) {
  if (!window.confirm(`Revoke token "${t.name}"?`)) return
  try { await apiDel(`/api/admin/tokens/${t.id}`); dm.toast('Token revoked'); await load() }
  catch (e: any) { dm.toast(e.message || 'Revoke failed', true) }
}

onMounted(load)
</script>

<template>
  <h1>Administration</h1>
  <p v-if="err" class="err">{{ err }}</p>

  <div class="card">
    <h2>Users</h2>
    <table>
      <thead><tr><th>ID</th><th>Username</th><th>Role</th><th></th></tr></thead>
      <tbody>
        <tr v-for="u in users" :key="u.id">
          <td>{{ u.id }}</td>
          <td>{{ u.username }}</td>
          <td><span class="badge" :class="{ green: u.role === 'admin' }">{{ u.role }}</span></td>
          <td style="text-align:right">
            <button class="small" @click="resetPw(u)">Reset password</button>
            <button class="small danger" @click="delUser(u)">Delete</button>
          </td>
        </tr>
      </tbody>
    </table>
    <div class="row" style="margin-top:12px">
      <input v-model="nu.username" placeholder="new username" autocomplete="off" />
      <input v-model="nu.password" type="password" placeholder="password" autocomplete="new-password" />
      <select v-model="nu.role"><option value="user">user</option><option value="admin">admin</option></select>
      <button class="primary" @click="addUser">Add user</button>
    </div>
  </div>

  <div class="card" style="margin-top:14px">
    <h2>API tokens (OAuth2 client credentials)</h2>
    <table>
      <thead><tr><th>ID</th><th>Name</th><th>client_id</th><th>Created</th><th></th></tr></thead>
      <tbody>
        <tr v-for="t in tokens" :key="t.id">
          <td>{{ t.id }}</td>
          <td>{{ t.name }}</td>
          <td style="font-family:monospace">{{ t.clientId }}</td>
          <td class="dim">{{ (t.created || '').slice(0, 19).replace('T', ' ') }}</td>
          <td style="text-align:right"><button class="small danger" @click="delToken(t)">Revoke</button></td>
        </tr>
      </tbody>
    </table>
    <div class="row" style="margin-top:12px">
      <button class="primary" @click="mkToken">+ New token</button>
      <span class="dim" style="font-size:13px">The secret is shown only once at creation.</span>
    </div>

    <div v-if="issued" class="card" style="margin-top:12px; background: var(--card2)">
      <h2>New token — save these now</h2>
      <pre class="json">{{ JSON.stringify({ client_id: issued.client_id, client_secret: issued.client_secret }, null, 2) }}</pre>
      <p class="dim" style="font-size:13px">Obtain a JWT with:</p>
      <pre class="json">curl -X POST {{ origin }}/api/oauth/token \
  -d grant_type=client_credentials \
  -d client_id={{ issued.client_id }} \
  -d client_secret={{ issued.client_secret }}</pre>
    </div>
  </div>
</template>
