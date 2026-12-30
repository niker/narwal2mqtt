import { createApp } from 'vue'
import { createPinia } from 'pinia'
import App from './App.vue'
import { router } from './router'
import { captureQueryToken, setOnUnauthorized } from './api'
import { useAuth } from './stores/auth'
import './style.css'

captureQueryToken()

const app = createApp(App)
app.use(createPinia())
app.use(router)

const auth = useAuth()
setOnUnauthorized(() => { auth.user = ''; auth.role = ''; router.push('/login') })
if (localStorage.getItem('narwal_token')) auth.fetchMe()

app.mount('#app')
