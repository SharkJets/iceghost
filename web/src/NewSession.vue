<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { api, Unauthorized, type MachineRow, type SessionRow } from './api'
import { agent, folder, foldersOf, isOffline, startModes } from './format'
import { guard } from './route'
import { ticker, usePoll } from './useNow'
import Icon from './Icon.vue'

const emit = defineEmits<{ unauth: [] }>()
const rows = ref<SessionRow[]>([])
const machines = ref<MachineRow[]>([])
const loaded = ref(false)
const now = ticker()
usePoll(async () => {
  try { [rows.value, machines.value] = await Promise.all([api<SessionRow[]>('/api/sessions'), api<MachineRow[]>('/api/machines')]); loaded.value = true }
  catch (e) { if (e instanceof Unauthorized) emit('unauth'); throw e }
}, 5000)

const why = (m: MachineRow) => isOffline(m.lastSeen, now.value) ? 'offline' : !m.agents ? 'update its runner' : !m.agents.length ? 'no agents found' : ''
const machineId = ref<number | null>(null)
const runtime = ref('')
const cwd = ref('')
const permission = ref('')
const text = ref('')
const err = ref('')
const busy = ref(false)

const machine = computed(() => machines.value.find(m => m.id === machineId.value))
const agents = computed(() => machine.value?.agents ?? [])
const folders = computed(() => foldersOf(rows.value, machineId.value))
const modes = computed(() => startModes[runtime.value])
// keep every choice valid as the lists arrive and change
watch([machines, now], () => {
  if (machine.value) return
  const stored = Number(localStorage.getItem('ig.machine'))
  const ok = machines.value.filter(m => !why(m))
  machineId.value = (ok.find(m => m.id === stored) ?? ok[0])?.id ?? null
})
watch(agents, a => { if (!a.includes(runtime.value)) runtime.value = a[0] ?? '' })
watch(folders, f => { if (!f.includes(cwd.value)) cwd.value = f[0] ?? '' })
watch(runtime, () => { permission.value = '' })

const ready = computed(() => !!machine.value && !why(machine.value) && !!runtime.value && !!cwd.value && !!text.value.trim())
const start = guard(async () => {
  if (!ready.value) return
  err.value = ''
  busy.value = true
  try {
    const { sessionId } = await api<{ sessionId: string }>('/api/sessions', 'POST', { machineId: machineId.value, runtime: runtime.value, cwd: cwd.value, text: text.value.trim(), permission: permission.value || null })
    location.replace(`#/s/${machineId.value}/${encodeURIComponent(sessionId)}`)
  }
  catch (e) { if (e instanceof Unauthorized) emit('unauth'); else err.value = e instanceof Error && !/^\d+$/.test(e.message) ? e.message : 'Could not start the session (text up to 100000 chars)' }
  finally { busy.value = false }
})
const field = 'min-h-12 w-full rounded-lg border border-edge bg-panel px-3 text-ink'
</script>
<template>
  <a href="#/" class="inline-flex min-h-11 items-center gap-1 text-link hover:underline"><Icon name="back" />All sessions</a>
  <form class="max-w-2xl space-y-5" @submit.prevent="start">
    <h1 class="text-2xl font-bold">New session</h1>
    <p v-if="loaded && !machines.some(m => !why(m))" role="status" class="rounded-lg border border-needs/60 bg-card px-3 py-2 text-sm text-needs">No machine can start a session right now. It has to be online and run an up-to-date runner.</p>
    <div class="grid gap-4 sm:grid-cols-2">
      <label class="min-w-0 space-y-1.5"><span class="block text-sm font-semibold">Machine</span>
        <select v-model="machineId" :class="field">
          <option v-for="m in machines" :key="m.id" :value="m.id" :disabled="!!why(m)">{{ m.name }}{{ why(m) ? ` (${why(m)})` : '' }}</option>
        </select></label>
      <label class="min-w-0 space-y-1.5"><span class="block text-sm font-semibold">Agent</span>
        <select v-model="runtime" :class="field"><option v-for="a in agents" :key="a" :value="a">{{ agent(a).name }}</option></select></label>
    </div>
    <label class="block space-y-1.5"><span class="block text-sm font-semibold">Folder</span>
      <select v-model="cwd" aria-describedby="folder-hint" :class="field"><option v-for="f in folders" :key="f" :value="f">{{ folder(f) }} · {{ f }}</option></select>
      <span id="folder-hint" class="block text-xs text-muted">Folders this machine has had a session in over the last 14 days.</span></label>
    <label v-if="modes" class="block space-y-1.5"><span class="block text-sm font-semibold">Permissions</span>
      <select v-model="permission" aria-describedby="perm-hint" :class="field"><option v-for="[v, l] in modes" :key="v" :value="v">{{ l }}</option></select>
      <span id="perm-hint" class="block text-xs text-muted">{{ runtime === 'claude' ? 'When Claude needs permission, you can allow or deny it from the session page.' : 'Codex can\'t ask for permission here: whatever this doesn\'t allow is refused.' }}</span></label>
    <label class="block space-y-1.5"><span class="block text-sm font-semibold">First message</span>
      <textarea v-model="text" rows="5" class="w-full resize-y rounded-xl border border-edge bg-panel p-3 text-ink" @keydown.enter.ctrl.prevent="start" @keydown.enter.meta.prevent="start"></textarea></label>
    <p v-if="err" role="alert" class="text-sm text-bad">{{ err }}</p>
    <button type="submit" :disabled="!ready || busy" class="flex min-h-12 items-center gap-2 rounded-xl bg-brand px-5 font-semibold text-white disabled:opacity-50"><Icon name="send" />{{ busy ? 'Starting...' : 'Start session' }}</button>
  </form>
</template>
