import { createRouter, createWebHistory } from 'vue-router'
import { getToken } from './api'

const routes = [
  { path: '/login', component: () => import('./views/LoginView.vue') },
  { path: '/', component: () => import('./views/DashboardView.vue') },
  { path: '/device/:id', component: () => import('./views/DeviceView.vue'), props: true },
  { path: '/admin', component: () => import('./views/AdminView.vue') },
  { path: '/:pathMatch(.*)*', redirect: '/' },
]

export const router = createRouter({ history: createWebHistory(), routes })

router.beforeEach((to) => {
  if (!getToken() && to.path !== '/login') return '/login'
  if (getToken() && to.path === '/login') return '/'
})
