/** Polar → cartesian with 0° at 12 o'clock, clockwise. */
export function polar(cx: number, cy: number, r: number, deg: number): [number, number] {
  const a = ((deg - 90) * Math.PI) / 180
  return [cx + r * Math.cos(a), cy + r * Math.sin(a)]
}

export function arcPath(cx: number, cy: number, r: number, startDeg: number, endDeg: number): string {
  const [x0, y0] = polar(cx, cy, r, startDeg)
  const [x1, y1] = polar(cx, cy, r, endDeg)
  const large = endDeg - startDeg > 180 ? 1 : 0
  return `M ${x0.toFixed(2)} ${y0.toFixed(2)} A ${r} ${r} 0 ${large} 1 ${x1.toFixed(2)} ${y1.toFixed(2)}`
}

export function tickLines(cx: number, cy: number, count: number, startDeg: number, sweepDeg: number, inner: (i: number) => number, outer: number) {
  return Array.from({ length: count }, (_, i) => {
    const deg = startDeg + (sweepDeg * i) / (sweepDeg === 360 ? count : count - 1)
    const [x1, y1] = polar(cx, cy, inner(i), deg)
    const [x2, y2] = polar(cx, cy, outer, deg)
    return { i, x1, y1, x2, y2 }
  })
}

/** Stable pseudo-random number in [0, 1) from a string (used to place radar blips). */
export function hash01(text: string): number {
  let h = 2166136261
  for (let i = 0; i < text.length; i++) {
    h ^= text.charCodeAt(i)
    h = Math.imul(h, 16777619)
  }
  return ((h >>> 0) % 10000) / 10000
}
