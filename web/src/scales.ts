export type EdgeHealth = 'ok' | 'warn' | 'bad' | 'unknown'

export const errorThresholds = { warn: 0.01, bad: 0.05 }

export function edgeHealth(errorRatio: number | null | undefined, rps: number | null | undefined): EdgeHealth {
  if (rps == null) return 'unknown'
  if (errorRatio == null) return 'ok'
  if (errorRatio >= errorThresholds.bad) return 'bad'
  if (errorRatio >= errorThresholds.warn) return 'warn'
  return 'ok'
}

export function edgeWidth(rps: number | null | undefined): number {
  if (rps == null || !(rps > 0)) return 1.5
  return Math.round(Math.min(10, 2 + 2 * Math.log10(1 + rps * 10)) * 10) / 10
}

export function flowSeconds(rps: number | null | undefined): number {
  if (rps == null || !(rps > 0)) return 0
  return Math.round(Math.max(0.6, Math.min(4, 2.4 / Math.log10(2 + rps))) * 10) / 10
}

export function formatRps(rps: number | null | undefined): string {
  if (rps == null) return 'no data'
  if (rps === 0) return '0/s'
  if (rps < 0.1) return `${(rps * 60).toFixed(1)}/min`
  if (rps < 10) return `${rps.toFixed(2)}/s`
  return `${Math.round(rps)}/s`
}

export function formatPercent(ratio: number | null | undefined, digits = 1): string {
  if (ratio == null) return 'no data'
  return `${(ratio * 100).toFixed(digits)}%`
}

export function formatMs(ms: number | null | undefined): string {
  if (ms == null) return 'no data'
  if (ms >= 1000) return `${(ms / 1000).toFixed(2)} s`
  return `${ms < 10 ? ms.toFixed(1) : Math.round(ms)} ms`
}

export function formatBytes(bytes: number): string {
  const units = ['B', 'KiB', 'MiB', 'GiB', 'TiB']
  let v = bytes
  let u = 0
  while (v >= 1024 && u < units.length - 1) {
    v /= 1024
    u++
  }
  return `${v >= 100 || u === 0 ? Math.round(v) : v.toFixed(1)} ${units[u]}`
}

export function formatCpu(millis: number): string {
  return millis >= 1000 ? `${(millis / 1000).toFixed(millis % 1000 === 0 ? 0 : 1)} cores` : `${millis}m`
}

export function gaugeTone(percent: number | null | undefined): 'ok' | 'warn' | 'bad' | 'unknown' {
  if (percent == null) return 'unknown'
  if (percent >= 90) return 'bad'
  if (percent >= 75) return 'warn'
  return 'ok'
}

export function remaining(expiresAt: string | null | undefined, now: number): string | null {
  if (!expiresAt) return null
  const minutes = Math.round((new Date(expiresAt).getTime() - now) / 60_000)
  if (minutes <= 0) return 'expiring'
  if (minutes < 60) return `${minutes}m left`
  const h = Math.floor(minutes / 60)
  return `${h}h ${minutes % 60}m left`
}
