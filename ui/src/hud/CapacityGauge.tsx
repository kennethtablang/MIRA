import { formatBytes } from '../lib'
import { arcPath, polar, tickLines } from './geometry'
import { useCountUp } from './motion'

const C = 150
const START = 225
const SWEEP = 270
const R = 112

/** 270° radial capacity gauge with tick marks and a % readout. */
export function CapacityGauge({
  totalBytes,
  freeBytes,
  lowSpace,
  available,
}: {
  totalBytes: number | null
  freeBytes: number | null
  lowSpace: boolean
  available: boolean
}) {
  const known = available && totalBytes != null && freeBytes != null && totalBytes > 0
  const target = known ? ((totalBytes! - freeBytes!) / totalBytes!) * 100 : 0
  const pct = useCountUp(target, 900)
  const tone = !available ? 'danger' : lowSpace ? 'warn' : 'default'
  const ticks = tickLines(C, C, 51, START, SWEEP, (i) => (i % 5 === 0 ? 124 : 129), 134)
  const [mx, my] = polar(C, C, R, START + (SWEEP * pct) / 100)
  const track = arcPath(C, C, R, START, START + SWEEP)

  const label = known
    ? `Storage ${Math.round(target)} percent used, ${formatBytes(freeBytes)} free of ${formatBytes(totalBytes)}`
    : 'Storage capacity unknown'

  return (
    <div className={`gauge tone-${tone}`} role="img" aria-label={label}>
      <svg viewBox="0 0 300 300" aria-hidden>
        {ticks.map((t) => (
          <line key={t.i} x1={t.x1} y1={t.y1} x2={t.x2} y2={t.y2} className={t.i % 5 === 0 ? 'tick major' : 'tick'} />
        ))}
        {[0, 25, 50, 75, 100].map((v) => {
          const [x, y] = polar(C, C, 146, START + (SWEEP * v) / 100)
          return (
            <text key={v} x={x} y={y} className="gauge-scale" textAnchor="middle" dominantBaseline="middle">
              {v}
            </text>
          )
        })}
        <path d={track} className="gauge-track" />
        {known && <path d={track} className="gauge-fill" pathLength={100} strokeDasharray={`${pct} 100`} />}
        {known && <circle cx={mx} cy={my} r={5} className="gauge-marker" />}
        <path d={arcPath(C, C, 96, START, START + SWEEP)} className="ring ring-faint" />
      </svg>
      <div className="gauge-center">
        {known ? (
          <>
            <div className="gauge-value">
              {Math.round(pct)}
              <span>%</span>
            </div>
            <div className="gauge-label">Capacity used</div>
          </>
        ) : (
          <>
            <div className="gauge-value gauge-offline">{available ? '—' : 'OFFLINE'}</div>
            <div className="gauge-label">{available ? 'No data' : 'Drive unavailable'}</div>
          </>
        )}
      </div>
    </div>
  )
}
