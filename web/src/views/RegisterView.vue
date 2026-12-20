<script setup lang="ts">
import { computed, ref } from 'vue'
import { RouterLink, useRouter } from 'vue-router'
import { ApiProblem } from '../api/client'
import FormField from '../components/FormField.vue'
import SubmitButton from '../components/SubmitButton.vue'
import { useAuthStore } from '../stores/auth'

const auth = useAuthStore()
const router = useRouter()
const displayName = ref('')
const email = ref('')
const password = ref('')
const pending = ref(false)
const formError = ref<string | null>(null)
const fieldErrors = ref<Record<string, string[]>>({})

// Client mirror of the T2 password policy; server errors stay
// authoritative (design §8).
const passwordHint = computed(() =>
  password.value.length === 0 ||
  (password.value.length >= 10 &&
    /[a-z]/.test(password.value) &&
    /[A-Z]/.test(password.value) &&
    /\d/.test(password.value))
    ? 'At least 10 characters with upper, lower and a digit.'
    : 'Needs 10+ characters with upper, lower and a digit.',
)

async function submit() {
  if (pending.value) return
  pending.value = true
  formError.value = null
  fieldErrors.value = {}
  try {
    await auth.register(email.value, password.value, displayName.value)
    password.value = ''
    await router.push('/create-organization')
  } catch (e) {
    if (e instanceof ApiProblem) {
      fieldErrors.value = e.errors ?? {}
      formError.value = e.detail ?? e.message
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
      <h1>Create your account</h1>
      <p v-if="formError" class="alert" role="alert">{{ formError }}</p>
      <FormField id="displayName" label="Display name" :error="fieldErrors.displayName?.[0]">
        <input id="displayName" v-model="displayName" autocomplete="name" required />
      </FormField>
      <FormField id="email" label="Email" :error="fieldErrors.email?.[0]">
        <input id="email" v-model="email" type="email" autocomplete="email" required />
      </FormField>
      <FormField
        id="password"
        label="Password"
        :error="fieldErrors.password?.[0]"
        :hint="passwordHint"
      >
        <input
          id="password"
          v-model="password"
          type="password"
          autocomplete="new-password"
          required
        />
      </FormField>
      <SubmitButton :pending="pending">Register</SubmitButton>
      <p class="muted">Already registered? <RouterLink to="/login">Log in</RouterLink></p>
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
