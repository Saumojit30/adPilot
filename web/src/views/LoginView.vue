<script setup lang="ts">
import { onUnmounted, ref } from 'vue'
import { RouterLink, useRouter } from 'vue-router'
import { ApiProblem } from '../api/client'
import FormField from '../components/FormField.vue'
import SubmitButton from '../components/SubmitButton.vue'
import { useAuthStore } from '../stores/auth'

const auth = useAuthStore()
const router = useRouter()
const email = ref('')
const password = ref('')
const pending = ref(false)
const formError = ref<string | null>(null)
const fieldErrors = ref<Record<string, string[]>>({})
const rateLimitedSeconds = ref(0)
let rateTimer: ReturnType<typeof setInterval> | null = null

onUnmounted(() => {
  if (rateTimer) clearInterval(rateTimer)
})

function startRateLimitCountdown() {
  rateLimitedSeconds.value = 30
  if (rateTimer) clearInterval(rateTimer)
  rateTimer = setInterval(() => {
    rateLimitedSeconds.value--
    if (rateLimitedSeconds.value <= 0 && rateTimer) clearInterval(rateTimer)
  }, 1_000)
}

async function submit() {
  if (pending.value || rateLimitedSeconds.value > 0) return
  pending.value = true
  formError.value = null
  fieldErrors.value = {}
  try {
    await auth.login(email.value, password.value)
    password.value = ''
    await router.push(auth.hasOrganization ? '/' : '/create-organization')
  } catch (e) {
    if (e instanceof ApiProblem) {
      if (e.code === 'auth.rate_limited') {
        // Generic wait message; no credential hint (design §8).
        formError.value = 'Too many login attempts. Please wait and try again.'
        startRateLimitCountdown()
      } else if (e.errors) {
        fieldErrors.value = e.errors
        formError.value = e.detail ?? e.message
      } else {
        // Generic invalid-credentials text verbatim from the API.
        formError.value = e.detail ?? e.message
      }
    } else {
      formError.value = 'Something went wrong. Please try again.'
    }
  } finally {
    pending.value = false
  }
}
</script>

<template>
  <main class="auth-page">
    <form class="card auth-card" @submit.prevent="submit">
      <h1>Log in to AdPilot</h1>
      <p v-if="auth.sessionExpiredNotice" class="alert" role="alert">
        Your session expired. Please log in again.
      </p>
      <p v-if="formError" class="alert" role="alert">{{ formError }}</p>
      <FormField id="email" label="Email" :error="fieldErrors.email?.[0]">
        <input id="email" v-model="email" type="email" autocomplete="email" required />
      </FormField>
      <FormField id="password" label="Password" :error="fieldErrors.password?.[0]">
        <input
          id="password"
          v-model="password"
          type="password"
          autocomplete="current-password"
          required
        />
      </FormField>
      <SubmitButton :pending="pending" :disabled="rateLimitedSeconds > 0">
        {{ rateLimitedSeconds > 0 ? `Wait ${rateLimitedSeconds}s` : 'Log in' }}
      </SubmitButton>
      <p class="muted">No account? <RouterLink to="/register">Register</RouterLink></p>
    </form>
  </main>
</template>

<style scoped>
.auth-page {
  display: grid;
  place-items: center;
  min-height: 100vh;
  padding: 24px;
}
.auth-card {
  width: min(420px, 100%);
}
.auth-card h1 {
  margin-top: 0;
  font-size: 24px;
}
</style>
