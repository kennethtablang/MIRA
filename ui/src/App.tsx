import { useCallback, useState } from 'react'
import { api, bootstrap } from './api'
import { storageLabel, useData } from './lib'
import type { ServerStatus } from './types'
import { BootSequence } from './hud/BootSequence'
import { UpdateNotice } from './hud/Updates'
import { NavBar, type StatusChip } from './hud/NavBar'
import { Overview } from './pages/Overview'
import { LibraryPage, type View } from './pages/Library'
import { StoragePage } from './pages/Storage'
import { DevicesPage } from './pages/Devices'
import { ActivityPage } from './pages/Activity'
import { SettingsPage } from './pages/Settings'

const pages = [
  { id: 'overview', label: 'Overview' },
  { id: 'library', label: 'Library' },
  { id: 'storage', label: 'Storage' },
  { id: 'devices', label: 'Devices' },
  { id: 'activity', label: 'Activity' },
  { id: 'settings', label: 'Settings' },
] as const

export type PageId = (typeof pages)[number]['id']

export default function App() {
  const [page, setPage] = useState<PageId>('overview')
  const [libraryStart, setLibraryStart] = useState<{ view: View; open: string }>()
  const [booting, setBooting] = useState(true)
  const finishBoot = useCallback(() => setBooting(false), [])
  const status = useData(() => api.get<ServerStatus>('/server/status'), 3000)

  function navigate(next: PageId) {
    setLibraryStart(undefined)
    setPage(next)
  }

  if (!bootstrap) {
    return (
      <div className="standalone">
        <h1>MIRA</h1>
        <p>This interface runs inside the MIRA desktop app. Launch MIRA.exe to manage your server.</p>
      </div>
    )
  }

  const s = status.data
  const chips: StatusChip[] = [
    {
      label: 'Server',
      value: s ? s.deviceApi.state : status.error ? 'No link' : '…',
      tone: !s ? 'idle' : s.deviceApi.state === 'Running' ? 'success' : s.deviceApi.state === 'Error' ? 'danger' : 'warn',
    },
    {
      label: 'Storage',
      value: s ? (s.storage.isLowSpace ? 'Low space' : storageLabel(s.storage.availability)) : '…',
      tone: !s ? 'idle' : !s.storage.isAvailable ? 'danger' : s.storage.isLowSpace ? 'warn' : 'success',
    },
  ]

  return (
    <div className="app">
      <div className="backdrop" aria-hidden>
        <div className="scanlines" />
        <div className="scan-band" />
      </div>

      {booting && <BootSequence onDone={finishBoot} />}

      <NavBar items={pages} current={page} onSelect={navigate} status={chips} />

      <main className={`content ${booting ? 'is-booting' : 'booted'}`} key={page}>
        {s && page !== 'settings' && <UpdateNotice update={s.update} onChanged={status.refresh} />}
        {page === 'overview' && <Overview status={s} statusError={status.error} onNavigate={navigate} onOpenPhoto={(view, open) => { setLibraryStart({ view, open }); setPage('library') }} />}
        {page === 'library' && <LibraryPage start={libraryStart} />}
        {page === 'storage' && <StoragePage onChanged={status.refresh} />}
        {page === 'devices' && <DevicesPage status={s} />}
        {page === 'activity' && <ActivityPage />}
        {page === 'settings' && <SettingsPage status={s} onChanged={status.refresh} />}
      </main>
    </div>
  )
}
