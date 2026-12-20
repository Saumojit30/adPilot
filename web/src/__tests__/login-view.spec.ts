import { mount } from '@vue/test-utils'
import { createPinia } from 'pinia'
import { describe, expect, it } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { useAuthStore } from '../stores/auth'
import LoginView from '../views/LoginView.vue'
import { scenario } from './msw'

async function mountLogin() {
  const pinia = createPinia()
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/login', component: LoginView },
      { path: '/', component: { template: '<div>home</div>' } },
      { path: '/create-organization', component: { template: '<div>create</div>' } },
      { path: '/register', component: { template: '<div>register</div>' } },
    ],
  })
  await router.push('/login')
  const wrapper = mount(LoginView, { global: { plugins: [pinia, router] } })
  useAuthStore(pinia).initClientHooks(() => undefined)
  return wrapper
}

describe('login page', () => {
  it('renders field errors beside inputs', async () => {
    const wrapper = await mountLogin()
    await wrapper.find('#email').setValue('invalid@example.com')
    await wrapper.find('#password').setValue('Password123')
    await wrapper.find('form').trigger('submit')
    await vi.waitFor(() => expect(wrapper.text()).toContain('Email is invalid.'))
  })

  it('429 shows wait message and disables submit, no credential hint', async () => {
    scenario.loginStatus = 429
    const wrapper = await mountLogin()
    await wrapper.find('#email').setValue('a@example.com')
    await wrapper.find('#password').setValue('Password123')
    await wrapper.find('form').trigger('submit')
    await vi.waitFor(() => expect(wrapper.text()).toContain('Too many login attempts'))
    expect(wrapper.find('button[type=submit]').attributes('disabled')).toBeDefined()
    expect(wrapper.text()).not.toContain('incorrect')
  })

  it('invalid credentials shows generic message verbatim', async () => {
    scenario.loginStatus = 401
    const wrapper = await mountLogin()
    await wrapper.find('#email').setValue('a@example.com')
    await wrapper.find('#password').setValue('WrongPass123')
    await wrapper.find('form').trigger('submit')
    await vi.waitFor(() => expect(wrapper.text()).toContain('Email or password is incorrect.'))
  })
})
