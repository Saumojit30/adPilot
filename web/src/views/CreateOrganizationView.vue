<script setup lang="ts">
import { ref } from 'vue'
import { useRouter } from 'vue-router'
import { ApiProblem } from '../api/client'
import FormField from '../components/FormField.vue'
import SubmitButton from '../components/SubmitButton.vue'
import { useAuthStore } from '../stores/auth'

const auth = useAuthStore()
const router = useRouter()
const name = ref('')
const reportingCurrency = ref('INR')
const sensitivity = ref('Medium')
const pending = ref(false)
const formError = ref<string | null>(null)
const fieldErrors = ref<Record<string, string[]>>({})

async function submit() {
  if (pending.value) return
  pending.value = true
  formError.value = null
  fieldErrors.value = {}
  try {
    await auth.createOrganization(name.value, reportingCurrency.value, sensitivity.value)
    await router.push('/')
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

async function logout() {
  await auth.logout()
  await router.push('/login')
}
</script>

<template>
  <main class="auth-page">
    <form class="card auth-card" @submit.prevent="submit">
      <h1>Create organization</h1>
      <p class="muted">
        {{
          auth.hasOrganization
            ? 'You will be Owner of the new organization.'
            : 'You need an organization to use AdPilot. You will be its Owner.'
        }}
      </p>
      <p v-if="formError" class="alert" role="alert">{{ formError }}</p>
      <FormField id="name" label="Organization name" :error="fieldErrors.name?.[0]">
        <input id="name" v-model="name" required />
      </FormField>
      <FormField
        id="reportingCurrency"
        label="Reporting currency"
        :error="fieldErrors.reportingCurrency?.[0]"
      >
        <select id="reportingCurrency" v-model="reportingCurrency">
          <option>INR</option>
          <option>USD</option>
          <option>EUR</option>
          <option>GBP</option>
        </select>
      </FormField>
      <FormField id="sensitivity" label="Anomaly sensitivity" :error="fieldErrors.sensitivity?.[0]">
        <select id="sensitivity" v-model="sensitivity">
          <option>Low</option>
          <option>Medium</option>
          <option>High</option>
        </select>
      </FormField>
      <SubmitButton :pending="pending">Create organization</SubmitButton>
      <p><button type="button" class="btn" @click="logout">Log out</button></p>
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
  width: min(460px, 100%);
}
.auth-card h1 {
  margin-top: 0;
  font-size: 24px;
}
</style>
