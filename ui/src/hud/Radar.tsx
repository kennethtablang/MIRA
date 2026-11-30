import type { CSSProperties } from 'react'
import { formatAgo } from '../lib'
import type { Device } from '../types'
import { hash01, polar, tickLines } from './geometry'

const HOUR = 3600_000

/** Closer to the centre = seen more recently. Opacity fades as the last contact gets stale. */
function placement(device: Device, now: number) {
  const age = device.lastSeenAt ? now - new Date(device.lastSeenAt).getTime() : Number.POSITIVE_INFINITY
  if (device.status === 'Revoked') return { radius: 0.9, opacity: 0.35, kind: 'revoked' as const }
  if (device.isOnline) return { radius: 0.28, opacity: 1, kind: 'online' as const }
  if (age < 24 * HOUR) return { radius: 0.5, opacity: 0.8, kind: 'recent' as const }
  if (age < 7 * 24 * HOUR) return { radius: 0.7, opacity: 0.55, kind: 'stale' as const }
  return { radius: 0.86, opacity: 0.38, kind: 'stale' as const }
}

/** Radar sweep with paired devices as blips. Decorative summary; the device table below is the source of truth. */
export function Radar({ devices }: { devices: Device[] }) {
  const now = Date.now()
  const online = devices.filter((d) => d.isOnline).length
  const ticks = tickLines(100, 100, 72, 0, 360, (i) => (i % 6 === 0 ? 92 : 95), 98)

  return (
    <div className="radar" role="img" aria-label={`${devices.length} paired devices, ${online} online`}>
      <svg viewBox="0 0 200 200" aria-hidden>
        {[0.25, 0.5, 0.75, 1].map((f) => (
          <circle key={f} cx={100} cy={100} r={90 * f} className={f === 1 ? 'ring' : 'ring ring-faint'} />
        ))}
        <line x1={100} y1={10} x2={100} y2={190} className="ring ring-faint" />
        <line x1={10} y1={100} x2={190} y2={100} className="ring ring-faint" />
        {ticks.map((t) => (
          <line key={t.i} x1={t.x1} y1={t.y1} x2={t.x2} y2={t.y2} className={t.i % 6 === 0 ? 'tick major' : 'tick'} />
        ))}
      </svg>
      <div className="radar-sweep" aria-hidden />
      {devices.map((d) => {
        const p = placement(d, now)
        const [x, y] = polar(50, 50, 45 * p.radius, hash01(d.id) * 360)
        return (
          <div
            key={d.id}
            className={`blip blip-${p.kind}`}
            style={{ left: `${x}%`, top: `${y}%`, opacity: p.opacity } as CSSProperties}
            title={`${d.name} · ${d.status === 'Revoked' ? 'revoked' : d.isOnline ? 'online' : `last seen ${formatAgo(d.lastSeenAt)}`}`}
          >
            <span className="blip-dot" />
            <span className="blip-label">{d.name}</span>
          </div>
        )
      })}
      <div className="radar-legend">
        <span>CONTACTS {devices.filter((d) => d.status === 'Active').length}</span>
        <span className="tone-success-text">ONLINE {online}</span>
      </div>
    </div>
  )
}
