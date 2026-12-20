<script setup lang="ts">
import { computed, ref } from 'vue'
import { ApiProblem, apiRequest } from '../api/client'
import type { AdAccountDto, SyncRunDto } from '../api/types'
import EmptyState from '../components/EmptyState.vue'
import ErrorState from '../components/ErrorState.vue'
import FormField from '../components/FormField.vue'
import LoadingSkeleton from '../components/LoadingSkeleton.vue'
import PageHeader from '../components/PageHeader.vue'
import SubmitButton from '../components/SubmitButton.vue'
import { useFetch } from '../composables/useFetch'
import { channelLabel, formatRelativeTime } from '../lib/format'
import { useAuthStore } from '../stores/auth'

// Minimal ad-accounts page (T9 decision 5, design §2): list with
// connection health, connect, sync-now, disconnect. Deliberately
// thin — no edit, no purge UI (API-only), no sync-run history beyond
// last status. Affordances gate on permissions[]; the API enforces
// (hiding is UX, never security).
const auth = useAuthStore()
const accounts = useFetch<AdAccountDto[]>(() => '/ad-accounts')

const canWrite = computed(() => auth.permissions.includes('adaccounts.write'))
const canSync = computed(() => auth.permissions.includes('adaccounts.sync'))

const channel = ref('google')
const externalAccountId = ref('')
const credential = ref('')
const displayName = ref('')
const connecting = ref(false)
const formError = ref<string | null>(null)
const fieldErrors = ref<Record<string, string[]>>({})
const notice = ref<string | null>(null)
const busyId = ref<string | null>(null)

function problemText(e: unknown): string {
  return e instanceof ApiProblem ? (e.detail ?? e.message) : 'Request failed'
}

async function connect() {
  connecting.value = true
  formError.value = null
  fieldErrors.value = {}
  notice.value = null
  try {
    const created = await apiRequest<AdAccountDto>('/ad-accounts', {
      method: 'POST',
      body: {
        channel: channel.value,
        externalAccountId: externalAccountId.value,
        credential: credential.value,
        ...(displayName.value ? { displayName: displayName.value } : {}),
      },
    })
    notice.value = `Connected ${created.displayName}. Queue a sync to pull its data.`
    credential.value = ''
    externalAccountId.value = ''
    displayName.value = ''
    await accounts.reload()
  } catch (e) {
    if (e instanceof ApiProblem && e.errors) fieldErrors.value = e.errors
    formError.value = problemText(e)
  } finally {
    connecting.value = false
  }
}

async function syncNow(account: AdAccountDto) {
  busyId.value = account.id
  notice.value = null
  formError.value = null
  try {
    const run = await apiRequest<SyncRunDto>(`/ad-accounts/${account.id}/sync`, {
      method: 'POST',
      body: {},
    })
    notice.value = `Sync ${run.status.toLowerCase()} for ${account.displayName} (${run.fromDate} to ${run.toDate}).`
    await accounts.reload()
  } catch (e) {
    formError.value = problemText(e)
  } finally {
    busyId.value = null
  }
}

async function disconnect(account: AdAccountDto) {
  if (!window.confirm(`Disconnect ${account.displayName}? Its data is kept.`)) return
  busyId.value = account.id
  notice.value = null
  formError.value = null
  try {
    await apiRequest(`/ad-accounts/${account.id}`, { method: 'DELETE' })
    notice.value = `Disconnected ${account.displayName}.`
    await accounts.reload()
  } catch (e) {
    formError.value = problemText(e)
  } finally {
    busyId.value = null
  }
}
</script>

<template>
  <PageHeader title="Ad accounts" subtitle="Connected channels and sync health" />

  <p v-if="notice" class="notice" role="status">{{ notice }}</p>
  <p v-if="formError" class="alert" role="alert">{{ formError }}</p>

  <LoadingSkeleton v-if="accounts.loading.value" />
  <ErrorState
    v-else-if="accounts.error.value"
    :problem="accounts.error.value"
    @retry="accounts.reload"
  />
  <template v-else-if="accounts.data.value">
    <EmptyState
      v-if="accounts.data.value.length === 0"
      title="No ad accounts connected"
      :message="
        canWrite
          ? 'Connect your first Google, Meta or Amazon account below.'
          : 'An Admin connects ad accounts for this organization.'
      "
    />
    <section v-else class="card">
      <div class="table-scroll">
        <table>
          <thead>
            <tr>
              <th scope="col">Account</th>
              <th scope="col">Channel</th>
              <th scope="col">Status</th>
              <th scope="col">Last sync</th>
              <th scope="col">Last error</th>
              <th scope="col"><span class="sr-only">Actions</span></th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="account in accounts.data.value" :key="account.id">
              <th scope="row">
                {{ account.displayName }}
                <span class="muted external"
                  >{{ account.externalAccountId }} · {{ account.currency }}</span
                >
              </th>
              <td>{{ channelLabel(account.channel) }}</td>
              <td>{{ account.status }}</td>
              <td :title="account.lastSyncUtc ?? undefined">
                {{ formatRelativeTime(account.lastSyncUtc) }}
              </td>
              <td class="error-cell">{{ account.lastError ?? '—' }}</td>
              <td class="actions">
                <button
                  v-if="canSync && account.status !== 'Disconnected'"
                  type="button"
                  class="btn"
                  :disabled="busyId === account.id"
                  @click="syncNow(account)"
                >
                  Sync now
                </button>
                <button
                  v-if="canWrite && account.status !== 'Disconnected'"
                  type="button"
                  class="btn"
                  :disabled="busyId === account.id"
                  @click="disconnect(account)"
                >
                  Disconnect
                </button>
              </td>
            </tr>
          </tbody>
        </table>
      </div>
    </section>

    <section v-if="canWrite" class="card">
      <h2>Connect account</h2>
      <form @submit.prevent="connect">
        <FormField id="channel" label="Channel" :error="fieldErrors.channel?.[0]">
          <select id="channel" v-model="channel">
            <option value="google">Google</option>
            <option value="meta">Meta</option>
            <option value="amazon">Amazon</option>
          </select>
        </FormField>
        <FormField
          id="externalAccountId"
          label="External account ID"
          :error="fieldErrors.externalAccountId?.[0]"
        >
          <input id="externalAccountId" v-model="externalAccountId" required />
        </FormField>
        <FormField
          id="credential"
          label="Credential"
          hint="Stored only as encrypted ciphertext; never shown again."
          :error="fieldErrors.credential?.[0]"
        >
          <input id="credential" v-model="credential" type="password" required autocomplete="off" />
        </FormField>
        <FormField
          id="displayName"
          label="Display name (optional)"
          :error="fieldErrors.displayName?.[0]"
        >
          <input id="displayName" v-model="displayName" />
        </FormField>
        <SubmitButton :pending="connecting">Connect</SubmitButton>
      </form>
    </section>
    <p v-else class="muted">Connecting and syncing accounts requires an Admin.</p>
  </template>
</template>

<style scoped>
section.card {
  margin-bottom: 16px;
}
section.card h2 {
  margin-top: 0;
}
.notice {
  background: var(--surface-2);
  border: 1px solid var(--border);
  border-radius: var(--radius);
  padding: 12px 16px;
}
.table-scroll {
  overflow-x: auto;
}
table {
  border-collapse: collapse;
  width: 100%;
  font-size: 14px;
}
th,
td {
  text-align: left;
  padding: 8px 10px;
  border-bottom: 1px solid var(--border);
  white-space: nowrap;
}
.external {
  display: block;
  font-weight: 400;
  font-size: 12px;
}
.error-cell {
  white-space: normal;
  color: var(--danger);
}
.actions {
  display: flex;
  gap: 8px;
}
.sr-only {
  position: absolute;
  width: 1px;
  height: 1px;
  overflow: hidden;
  clip: rect(0 0 0 0);
}
</style>
