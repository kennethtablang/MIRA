import { useState } from 'react'
import { api } from '../api'
import { countFiles, errorMessage, formatDate, useData } from '../lib'
import type { RecoveryPoint } from '../types'
import { Alert, Panel } from './Hud'

/** Offers the library of an earlier MIRA found on a connected drive. Shows nothing if there is none. */
export function RecoveryPanel() {
  const points = useData(() => api.get<RecoveryPoint[]>('/recovery'), 15000)
  const [chosen, setChosen] = useState('')
  const [confirm, setConfirm] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string>()

  const list = points.data ?? []
  const id = (p: RecoveryPoint) => [p.volumeIdentifier, p.folder, p.name].join('|')
  const point = list.find((p) => id(p) === chosen) ?? list[0]
  if (!point) return null

  async function restore() {
    setBusy(true)
    setError(undefined)
    try {
      await api.post('/recovery/restore', { volumeIdentifier: point.volumeIdentifier, folder: point.folder, name: point.name })
      // MIRA closes and opens again now, so the button stays disabled.
    } catch (e) {
      setError(errorMessage(e))
      setBusy(false)
      setConfirm(false)
    }
  }

  const drive = (p: RecoveryPoint) => [p.driveLetter, p.volumeLabel].filter(Boolean).join(' ') || 'a connected drive'
  return (
    <Panel title="Earlier library found">
      <p>
        {drive(point)} holds the library of an earlier MIRA with {countFiles(point.files)}. You can bring it back with its albums and favorites, for
        example after moving to a new PC.
      </p>
      <label className="field">
        <span className="field-label">Saved state</span>
        <select value={id(point)} onChange={(e) => setChosen(e.target.value)} disabled={busy}>
          {list.map((p) => (
            <option key={id(p)} value={id(p)}>{`${formatDate(p.savedAt)} · ${countFiles(p.files)} · ${drive(p)}`}</option>
          ))}
        </select>
      </label>
      {error && <Alert tone="danger" title="Not restored">{error}</Alert>}
      {confirm ? (
        <div className="confirm-panel">
          <p>
            MIRA will close and open again with this library. Phones have to be paired again. Then go to Devices and use <strong>Move backups</strong>{' '}
            to give each phone its old files. Files backed up after this state was saved stay on the drive, but MIRA won't list them.
          </p>
          <div className="actions">
            <button className="btn btn-primary" onClick={restore} disabled={busy}>{busy ? 'Restoring…' : 'Restore and restart'}</button>
            <button className="btn" onClick={() => setConfirm(false)} disabled={busy}>Cancel</button>
          </div>
        </div>
      ) : (
        <div className="actions">
          <button className="btn btn-primary" onClick={() => setConfirm(true)}>Restore this library</button>
        </div>
      )}
    </Panel>
  )
}
