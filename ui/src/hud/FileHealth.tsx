import { useState } from 'react'
import { api } from '../api'
import { errorMessage, formatBytes, formatDate, useData } from '../lib'
import type { DesktopSettings, Integrity, Mirror } from '../types'
import { Alert, Meter, Panel, StatusTag } from './Hud'

export function FileHealthPanel({ mirror, onRepair }: { mirror?: Mirror; onRepair: () => Promise<unknown> }) {
  const health = useData(() => api.get<Integrity>('/integrity'), 3000)
  const [error, setError] = useState<string>()
  const h = health.data
  const run = h?.run
  const bad = h ? h.missing + h.damaged : 0
  const repairable = h?.problems.filter((p) => p.hasCopy).length ?? 0

  async function control(action: 'run' | 'stop') {
    setError(undefined)
    try {
      await api.post(`/integrity/${action}`)
      await health.refresh()
    } catch (e) {
      setError(errorMessage(e))
    }
  }

  async function repair() {
    setError(undefined)
    try {
      await api.post('/mirror/repair')
      await onRepair()
    } catch (e) {
      setError(errorMessage(e))
    }
  }

  return (
    <Panel title="File health" tone={bad > 0 ? 'danger' : 'default'}>
      <p className="muted">
        MIRA re-reads every stored file about once a month and compares it with the fingerprint from when it was backed up. This finds a failing
        drive and files changed or deleted outside MIRA.
      </p>
      {(error ?? health.error) && <Alert tone="danger" title="File health unavailable">{error ?? health.error}</Alert>}
      <dl className="facts">
        <dt>Result</dt>
        <dd>
          {!h ? '…' : bad > 0 ? <StatusTag tone="danger">{bad} with problems</StatusTag>
            : h.healthy > 0 ? <StatusTag tone="success">{h.healthy.toLocaleString()} healthy</StatusTag> : 'No files checked yet'}
        </dd>
        <dt>Not yet checked</dt>
        <dd className="mono">{h?.notChecked.toLocaleString() ?? '…'}</dd>
      </dl>
      {run?.running && (
        <>
          <Meter percent={run.total ? (run.checked / run.total) * 100 : 0} active label="File health check" />
          <div className="muted mono">{run.checked.toLocaleString()} of {run.total.toLocaleString()} files</div>
        </>
      )}
      {run && !run.running && run.message && <p className="note">{run.message}</p>}
      {h && h.problems.length > 0 && (
        <>
          <Alert tone="danger" title="Files with problems"
            action={repairable > 0 && <button className="btn" disabled={!mirror?.isAvailable || mirror.run.running} onClick={repair}>Repair from second copy</button>}>
            {repairable > 0 && (mirror?.isAvailable ? `${repairable} can be repaired from the second copy. ` : `Connect the second drive to repair ${repairable} of them. `)}
            If the original is still on a phone, copy it from there. If several files are damaged, the drive may be failing: replace it soon.
          </Alert>
          <table className="hud-table">
            <thead><tr><th>File</th><th>Phone</th><th>Problem</th><th className="num">Size</th><th>Checked</th></tr></thead>
            <tbody>
              {h.problems.map((p) => (
                <tr key={p.fileId}>
                  <td title={p.relativePath}>{p.name}</td>
                  <td>{p.deviceName ?? '—'}</td>
                  <td><StatusTag tone="danger">{p.health === 'Missing' ? 'Missing' : 'Damaged'}</StatusTag>{p.hasCopy && <span className="muted small"> has a second copy</span>}</td>
                  <td className="num mono">{formatBytes(p.sizeBytes)}</td>
                  <td className="mono">{formatDate(p.checkedAt)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </>
      )}
      <div className="actions">
        {run?.running
          ? <button className="btn" onClick={() => control('stop')}>Stop checking</button>
          : <button className="btn" onClick={() => control('run')} disabled={!h}>Check all files now</button>}
      </div>
    </Panel>
  )
}

export function BackgroundPanel() {
  const settings = useData(() => api.get<DesktopSettings>('/desktop/settings'))
  const [error, setError] = useState<string>()

  async function save(next: DesktopSettings) {
    setError(undefined)
    try {
      await api.put('/desktop/settings', next)
    } catch (e) {
      setError(errorMessage(e))
    }
    await settings.refresh()
  }

  const s = settings.data
  if (!s) return null
  return (
    <Panel title="Background">
      <div className="checks">
        <label className="check">
          <input type="checkbox" checked={s.keepRunning} onChange={(e) => save({ ...s, keepRunning: e.target.checked })} />
          Keep MIRA running when I close the window
        </label>
        <label className="check">
          <input type="checkbox" checked={s.startWithWindows} onChange={(e) => save({ ...s, startWithWindows: e.target.checked })} />
          Start MIRA when I sign in to Windows
        </label>
        <label className="check">
          <input type="checkbox" checked={s.notifications} onChange={(e) => save({ ...s, notifications: e.target.checked })} />
          Notify me when something needs attention
        </label>
      </div>
      {error && <Alert tone="danger" title="Not saved">{error}</Alert>}
      <p className="note">
        While MIRA runs in the background, its icon is next to the clock. Click it to open MIRA, or right-click it to exit. Phones can't connect while
        the PC is asleep or turned off.
      </p>
    </Panel>
  )
}
