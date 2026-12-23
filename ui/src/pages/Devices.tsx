import { useEffect, useState } from 'react'
import QRCode from 'qrcode'
import { api } from '../api'
import { countFiles, errorMessage, formatAgo, formatDate, useData } from '../lib'
import type { Device, PairingCreated, PairingStatus, ServerStatus } from '../types'
import { Alert, PageHeader, Panel, StatusTag } from '../hud/Hud'
import { Radar } from '../hud/Radar'

export function DevicesPage({ status }: { status?: ServerStatus }) {
  const devices = useData(() => api.get<Device[]>('/devices'), 5000)
  const [pairing, setPairing] = useState<PairingCreated>()
  const [error, setError] = useState<string>()
  const [moving, setMoving] = useState<Device>()
  const [moved, setMoved] = useState<string>()
  const active = devices.data?.filter((d) => d.status === 'Active') ?? []
  const running = status?.deviceApi.state === 'Running'

  async function startPairing() {
    setError(undefined)
    try {
      setPairing(await api.post<PairingCreated>('/devices/pairing'))
    } catch (e) {
      setError(errorMessage(e))
    }
  }

  return (
    <>
      <PageHeader title="Devices" subtitle="Only phones you pair here can back up to or restore from this computer." />

      {status && !status.storage.isAvailable && (
        <Alert tone="warn" title="Storage not ready">Phones can pair, but uploads will wait until a storage drive is ready.</Alert>
      )}
      {error && <Alert tone="danger" title="Pairing failed">{error}</Alert>}

      <div className="devices-grid">
        <Panel title="Last seen">
          <Radar devices={devices.data ?? []} />
          <p className="note">Nearer the centre means seen more recently. Faded contacts have not checked in for a while.</p>
        </Panel>

        <div className="stack">
        {pairing ? (
          <PairingPanel
            pairing={pairing}
            onDone={() => {
              setPairing(undefined)
              void devices.refresh()
            }}
          />
        ) : (
          <Panel title="Pair new device">
            <p className="muted">
              Generates a one-time code and QR code, valid for 10 minutes. Scan it with the MIRA app on the phone while both are on the same network.
            </p>
            {!running && <Alert tone="warn" title="Server not running">Start the server in Settings to pair a device.</Alert>}
            <div className="actions">
              <button className="btn btn-primary" onClick={startPairing} disabled={!running}>
                Generate pairing code
              </button>
            </div>
          </Panel>
        )}

      <Panel title="Paired phones">
        {moved && <Alert tone="info" title="Backups moved">{moved}</Alert>}
        {devices.data?.length === 0 && <p className="empty">No devices paired yet.</p>}
        {devices.data && devices.data.length > 0 && (
          <table className="hud-table">
            <thead>
              <tr>
                <th>Device</th>
                <th>Status</th>
                <th className="num">Backups</th>
                <th>Last contact</th>
                <th />
              </tr>
            </thead>
            <tbody>
              {devices.data.map((d) => (
                <DeviceRow key={d.id} device={d} onChanged={devices.refresh}
                  onMove={active.length > 0 ? () => { setMoved(undefined); setMoving(d) } : undefined} />
              ))}
            </tbody>
          </table>
        )}
        {moving && (
          <MoveBackups key={moving.id} from={moving} targets={active} onCancel={() => setMoving(undefined)}
            onMoved={(message) => { setMoving(undefined); setMoved(message); void devices.refresh() }} />
        )}
        <p className="note">
          New phone, or the app was reinstalled? Pair it, revoke the old entry, then choose <strong>Move backups</strong> on that entry. The phone then
          sees its earlier files and albums.
        </p>
      </Panel>
        </div>
      </div>
    </>
  )
}

function DeviceRow({ device, onChanged, onMove }: { device: Device; onChanged: () => void; onMove?: () => void }) {
  const [confirming, setConfirming] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string>()

  async function revoke() {
    setBusy(true)
    try {
      await api.del(`/devices/${device.id}`)
      onChanged()
    } catch (e) {
      setError(errorMessage(e))
    } finally {
      setBusy(false)
      setConfirming(false)
    }
  }

  const revoked = device.status === 'Revoked'
  return (
    <tr className={revoked ? 'dim' : ''}>
      <td>
        <span className="strong">{device.name}</span>
        <div className="muted small">{device.platform}, paired {formatDate(device.registeredAt)}</div>
      </td>
      <td>
        {revoked ? <StatusTag tone="danger">Revoked</StatusTag> : device.isOnline ? <StatusTag tone="success">Online</StatusTag> : <StatusTag tone="default">Offline</StatusTag>}
      </td>
      <td className="num mono">{device.backupCount.toLocaleString()}</td>
      <td className="mono" title={formatDate(device.lastSeenAt)}>{formatAgo(device.lastSeenAt)}</td>
      <td className="row-actions">
        {error && <span className="error-text">{error}</span>}
        {revoked && device.backupCount > 0 && onMove && (
          <button className="btn btn-small" onClick={onMove}>Move backups</button>
        )}
        {!revoked && !confirming && (
          <button className="btn btn-small" onClick={() => setConfirming(true)}>
            Revoke
          </button>
        )}
        {!revoked && confirming && (
          <>
            <button className="btn btn-small btn-danger" onClick={revoke} disabled={busy}>
              Confirm revoke
            </button>
            <button className="btn btn-small" onClick={() => setConfirming(false)} disabled={busy}>
              Cancel
            </button>
          </>
        )}
      </td>
    </tr>
  )
}

function MoveBackups({ from, targets, onMoved, onCancel }: { from: Device; targets: Device[]; onMoved: (message: string) => void; onCancel: () => void }) {
  const [target, setTarget] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string>()
  const to = targets.find((t) => t.id === target)

  async function move() {
    if (!to) return
    setBusy(true)
    setError(undefined)
    try {
      const { moved } = await api.post<{ moved: number }>(`/devices/${from.id}/move`, { toDeviceId: to.id })
      onMoved(`${countFiles(moved)} from ${from.name} now belong to ${to.name}.`)
    } catch (e) {
      setError(errorMessage(e))
      setBusy(false)
    }
  }

  return (
    <div className="confirm-panel">
      <label className="field">
        <span className="field-label">Move backups of {from.name} to</span>
        <select value={target} onChange={(e) => setTarget(e.target.value)} disabled={busy}>
          <option value="">Choose a phone…</option>
          {targets.map((t) => <option key={t.id} value={t.id}>{`${t.name}, paired ${formatDate(t.registeredAt)}`}</option>)}
        </select>
      </label>
      {to && <p className="muted">{to.name} will see all backups and albums of {from.name}. This can't be undone.</p>}
      {error && <Alert tone="danger" title="Not moved">{error}</Alert>}
      <div className="actions">
        <button className="btn btn-primary" onClick={move} disabled={busy || !to}>{busy ? 'Moving…' : 'Move'}</button>
        <button className="btn" onClick={onCancel} disabled={busy}>Cancel</button>
      </div>
    </div>
  )
}

function PairingPanel({ pairing, onDone }: { pairing: PairingCreated; onDone: () => void }) {
  const [qr, setQr] = useState<string>()
  const [state, setState] = useState<PairingStatus>()
  const [now, setNow] = useState(() => Date.now())

  useEffect(() => {
    // Kept black-on-white: phone cameras need the contrast to scan reliably.
    void QRCode.toDataURL(pairing.qrPayload, { margin: 1, width: 232, errorCorrectionLevel: 'M' }).then(setQr)
  }, [pairing.qrPayload])

  useEffect(() => {
    const poll = window.setInterval(async () => {
      setNow(Date.now())
      try {
        setState(await api.get<PairingStatus>(`/devices/pairing/${pairing.id}`))
      } catch {
        /* transient; keep polling */
      }
    }, 1500)
    return () => window.clearInterval(poll)
  }, [pairing.id])

  const remaining = Math.max(0, Math.round((new Date(pairing.expiresAt).getTime() - now) / 1000))
  const expired = state?.state === 'Expired' || remaining === 0
  const completed = state?.state === 'Completed'

  async function cancel() {
    if (!completed && !expired) await api.del(`/devices/pairing/${pairing.id}`).catch(() => undefined)
    onDone()
  }

  return (
    <Panel title="Pairing channel" tone={completed ? 'success' : expired ? 'warn' : 'default'} className="pairing">
      <div className="pairing-body">
        <div className="pairing-qr">
          <span className="br br-tl" aria-hidden />
          <span className="br br-tr" aria-hidden />
          <span className="br br-bl" aria-hidden />
          <span className="br br-br" aria-hidden />
          {qr && !expired && !completed ? <img src={qr} alt="Pairing QR code" width={232} height={232} /> : <div className="qr-void">{completed ? 'LINKED' : 'EXPIRED'}</div>}
        </div>
        <div className="pairing-info">
          {completed ? (
            <>
              <div className="pair-headline tone-success-text">Linked: {state?.deviceName}</div>
              <p className="muted">The device can now back up to this computer.</p>
              <button className="btn btn-primary" onClick={onDone}>Done</button>
            </>
          ) : expired ? (
            <>
              <div className="pair-headline tone-warn-text">Code expired</div>
              <p className="muted">Pairing codes are valid for a short time and can be used once. Generate a new one to continue.</p>
              <button className="btn" onClick={onDone}>Close</button>
            </>
          ) : (
            <>
              <ol className="steps">
                <li>Open MIRA on the phone and choose <strong>Pair with computer</strong>.</li>
                <li>Scan the code, or type the code below.</li>
                <li>Keep both on the same network or private VPN.</li>
              </ol>
              <div className="pair-code" aria-label={`Pairing code ${pairing.code.split('').join(' ')}`}>{pairing.code}</div>
              <dl className="facts compact">
                <dt>Address</dt>
                <dd className="mono">
                  {pairing.connection.addresses.length ? pairing.connection.addresses.map((a) => `${a}:${pairing.connection.port}`).join('\n') : 'No network found'}
                </dd>
                <dt>Expires</dt>
                <dd className={`mono ${remaining < 60 ? 'tone-warn-text' : ''}`}>
                  T-{Math.floor(remaining / 60)}:{String(remaining % 60).padStart(2, '0')}
                </dd>
              </dl>
              <button className="btn" onClick={cancel}>Cancel</button>
            </>
          )}
        </div>
      </div>
    </Panel>
  )
}
