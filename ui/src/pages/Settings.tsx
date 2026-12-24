import { useState } from 'react'
import { api } from '../api'
import { FULL_NAME, errorMessage, formatDate } from '../lib'
import type { ServerStatus } from '../types'
import { BackgroundPanel } from '../hud/FileHealth'
import { UpdatePanel } from '../hud/Updates'
import { Alert, PageHeader, Panel, StatusTag } from '../hud/Hud'

export function SettingsPage({ status, onChanged }: { status?: ServerStatus; onChanged: () => void }) {
  const [busy, setBusy] = useState<string>()
  const [error, setError] = useState<string>()

  async function control(action: 'start' | 'stop' | 'restart') {
    setBusy(action)
    setError(undefined)
    try {
      await api.post(`/server/device-api/${action}`)
      onChanged()
    } catch (e) {
      setError(errorMessage(e))
    } finally {
      setBusy(undefined)
    }
  }

  const link = status?.deviceApi
  const running = link?.state === 'Running'
  const tone = running ? 'success' : link?.state === 'Error' ? 'danger' : 'warn'

  return (
    <>
      <PageHeader title="Settings" />

      <div className="settings-cols">
      <Panel title="Server control" tone={link?.state === 'Error' ? 'danger' : 'default'}>
        <p className="muted">
          Phones connect while MIRA is open. Exiting MIRA stops the server, and phones keep their backups queued until it runs again.
        </p>
        {link?.error && <Alert tone="danger" title="Server error">{link.error}</Alert>}
        {error && <Alert tone="danger" title="Command failed">{error}</Alert>}
        <dl className="facts">
          <dt>Status</dt>
          <dd>
            <StatusTag tone={tone}>{link?.state ?? '…'}</StatusTag>
            {link?.startedAt && <span className="muted mono"> since {formatDate(link.startedAt)}</span>}
          </dd>
        </dl>
        <div className="actions">
          <button className="btn btn-primary" onClick={() => control('start')} disabled={!!busy || running}>
            {busy === 'start' ? 'Starting…' : 'Start'}
          </button>
          <button className="btn" onClick={() => control('stop')} disabled={!!busy || !running}>
            {busy === 'stop' ? 'Stopping…' : 'Stop'}
          </button>
          <button className="btn" onClick={() => control('restart')} disabled={!!busy}>
            {busy === 'restart' ? 'Restarting…' : 'Restart'}
          </button>
        </div>
      </Panel>

      <BackgroundPanel />

      <Panel title="Connection">
        <p className="muted">
          Phones on the same Wi-Fi use one of these addresses. Windows may ask you to allow MIRA through the firewall the first time it runs. For
          access away from home, use a private VPN. Never expose this port to the internet.
        </p>
        <dl className="facts">
          <dt>Computer</dt>
          <dd className="mono">{link?.connection.serverName ?? '…'}</dd>
          <dt>Endpoints</dt>
          <dd className="mono">{link?.connection.addresses.map((a) => `https://${a}:${link.connection.port}`).join('\n') || '—'}</dd>
          <dt>Cert SHA-256</dt>
          <dd className="mono small wrap">{link?.connection.certificateSha256.match(/.{1,2}/g)?.join(':').toUpperCase() ?? '…'}</dd>
        </dl>
      </Panel>

      {status && status.update.state !== 'Disabled' && <UpdatePanel update={status.update} onChanged={onChanged} />}

      <Panel title="Application data">
        <dl className="facts">
          <dt>Name</dt>
          <dd>MIRA, {FULL_NAME}</dd>
          <dt>Data folder</dt>
          <dd className="mono wrap">{status?.dataDirectory ?? '…'}</dd>
          <dt>Build</dt>
          <dd className="mono">{status?.version ?? '…'}</dd>
        </dl>
        <p className="note">
          The data folder holds MIRA's database, logs and certificate, not your backed-up files. Updates keep it. If you ever
          replace MIRA's files by hand, close MIRA first and keep the Data folder.
        </p>
      </Panel>
      </div>
    </>
  )
}
