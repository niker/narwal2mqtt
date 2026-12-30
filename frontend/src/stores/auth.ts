import { defineStore } from 'pinia'
import { oauthPassword, apiGet, setToken, clearToken, getToken } from '../api'

export const useAuth = defineStore('auth', {
  state: () => ({
    user: '' as string,
    role: '' as string,
    checked: false,
  }),
  getters: {
    loggedIn: () => !!getToken(),
    isAdmin: (s) => s.role === 'admin',
  },
  actions: {
    async login(username: string, password: string) {
      const r = await oauthPassword(username, password)
      setToken(r.access_token)
      await this.fetchMe()
    },
    async fetchMe() {
      this.checked = true
      try {
        const me = await apiGet('/api/auth/me')
        this.user = me.username
        this.role = me.role
      } catch {
        this.user = ''
        this.role = ''
      }
    },
    logout() {
      clearToken()
      this.user = ''
      this.role = ''
    },
  },
})
