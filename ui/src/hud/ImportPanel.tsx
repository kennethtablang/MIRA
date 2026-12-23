import { useEffect, useRef, useState } from 'react'
import { api } from '../api'
import { countFiles, errorMessage, formatBytes, useData } from '../lib'
import type { Device, ImportStatus } from '../types'
import { Alert, Meter, Panel } from './Hud'

/** Adds files that are already on this PC to a phone's library. */
export function ImportPanel({ devices, onChanged, onClose }: { devices: Device[]; onChanged: () => void; onClose: () => void }) {
  const status = useData(() => api.get<ImportStatus>('/import'), 1000)
  const active = devices.filter((d) => d.status === 'Active')
  const [device, setDevice] = useState('')
  const [mediaOnly, setMediaOnly] = useState(true)
  const [album, setAlbum] = useState('')
  const [busy, setBusy] = useState<'pick' | 'start'>()
  const [error, setError] = useState<string>()

  const s = status.data
  const run = s?.run
  const running = !!run?.running
  const wasRunning = useRef(false)
  useEffect(() => {
    if (wasRunning.current && !running) onChanged()
    wasRunning.current = running
  }, [running, onChanged])

  const target = active.length === 1 ? active[0].id : device
  const group = mediaOnly ? s?.media : s?.all
  const finished = !!run && !running && !!run.finishedAt && s!.added + s!.already + s!.failedCount > 0

  // After a complete import there is nothing left to do with this folder.
  const ready = !!s?.folder && !running && !(finished && !run?.message && s.failedCount === 0)

  async function act(kind: 'pick' | 'start', action: () => Promise<unknown>) {
    setBusy(kind)
    setError(undefined)
    try {
      await action()
    } catch (e) {
      setError(errorMessage(e))
    } finally {
      await status.refresh()
      setBusy(undefined)
    }
  }

  async function close() {
    if (!running) await api.del('/import').catch(() => undefined)
    onClose()
  }

  return (
    <Panel title="Add files from this PC" actions={<button className="btn btn-small" onClick={close}>{running ? 'Hide' : 'Close'}</button>}>
      <p className="muted">
        For photos and files that are already on this computer, an SD card or another drive. MIRA copies them into its library and shows them on the
        phone you choose. The originals stay where they are.
      </p>
      {active.length === 0 && <Alert tone="warn" title="Pair a phone first">Files in the library belong to a phone, so pair one under Devices first.</Alert>}
      {error && <Alert tone="danger" title="Not added">{error}</Alert>}

      {running && run && s && (
        <>
          <Meter percent={run.total ? (run.checked / run.total) * 100 : 0} active label="Adding files" />
          <div className="muted mono">{run.checked.toLocaleString()} of {run.total.toLocaleString()} files</div>
        </>
      )}
      {finished && s && (
        <Alert tone={s.failedCount > 0 ? 'warn' : 'info'} title={run?.message ? 'Not finished' : 'Finished'}>
          {countFiles(s.added)} added. {s.already > 0 && `${countFiles(s.already)} already in the library or its trash. `}
          {s.failedCount > 0 && `${countFiles(s.failedCount)} could not be read: ${s.failed.join(', ')}${s.failedCount > s.failed.length ? '…' : ''}. `}
          {run?.message}
        </Alert>
      )}
      {!running && !finished && run?.message && <Alert tone="warn" title="Not finished">{run.message}</Alert>}

      {ready && s && (
        <div className="form-stack">
          <dl className="facts">
            <dt>Folder</dt>
            <dd className="mono wrap">{s.folder}</dd>
            <dt>Contains</dt>
            <dd>{countFiles(s.media.files)} with photos and videos ({formatBytes(s.media.bytes)}), {countFiles(s.all.files)} in total ({formatBytes(s.all.bytes)})</dd>
          </dl>
          {active.length > 1 && (
            <label className="field">
              <span className="field-label">Show them on</span>
              <select value={device} onChange={(e) => setDevice(e.target.value)}>
                <option value="">Choose a phone…</option>
                {active.map((d) => <option key={d.id} value={d.id}>{d.name}</option>)}
              </select>
            </label>
          )}
          <label className="field">
            <span className="field-label">Album (optional)</span>
            <input value={album} maxLength={100} onChange={(e) => setAlbum(e.target.value)} placeholder="No album" />
          </label>
          <label className="check">
            <input type="checkbox" checked={mediaOnly} onChange={(e) => setMediaOnly(e.target.checked)} />
            Only photos and videos
          </label>
        </div>
      )}

      <div className="actions">
        {running ? (
          <button className="btn" onClick={() => act('start', () => api.post('/import/stop'))}>Stop</button>
        ) : (
          <>
            {ready && (
              <button className="btn btn-primary" disabled={!!busy || !target || !group?.files}
                onClick={() => act('start', () => api.post('/import/start', { deviceId: target, mediaOnly, album: album.trim() || null }))}>
                Add {countFiles(group?.files ?? 0)}
              </button>
            )}
            <button className={`btn ${ready ? '' : 'btn-primary'}`} disabled={!!busy || active.length === 0} onClick={() => act('pick', () => api.post('/import/pick'))}>
              {busy === 'pick' ? 'Looking…' : s?.folder ? 'Choose another folder' : 'Choose folder'}
            </button>
          </>
        )}
      </div>
    </Panel>
  )
}
