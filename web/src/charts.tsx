import { useEffect, useMemo, useRef, useState } from 'react'
import uPlot from 'uplot'
import 'uplot/dist/uPlot.min.css'
import { views, type MetricRange, type MetricSeries, type RangeQuery } from './api'
import { formatBytes, formatMs, formatPercent, formatRps } from './scales'

export function formatValue(unit: string | null | undefined, v: number | null | undefined): string {
  if (v == null || !Number.isFinite(v)) return 'no data'
  switch (unit) {
    case '%': return `${v.toFixed(1)}%`
    case 'ratio': return formatPercent(v, 2)
    case 'bytes': return formatBytes(v)
    case 'ms': return formatMs(v)
    case 'requests/s': return formatRps(v)
    case 'cores': return `${v.toFixed(2)} cores`
    case 'h': return `${v.toFixed(1)} h`
    default: return Math.abs(v) >= 100 ? `${Math.round(v)}${unit ? ` ${unit}` : ''}` : `${Number(v.toFixed(2))}${unit ? ` ${unit}` : ''}`
  }
}

export function formatTick(unit: string | null | undefined, v: number): string {
  switch (unit) {
    case '%': return `${Number(v.toFixed(v < 10 ? 1 : 0))}%`
    case 'ratio': return `${Number((v * 100).toFixed(v < 0.1 ? 2 : 1))}%`
    case 'bytes': return formatBytes(v)
    case 'ms': return formatMs(v)
    case 'cores': return v < 1 ? `${Number((v * 1000).toPrecision(3))}m` : `${Number(v.toPrecision(3))}`
    default: return `${Number(v.toPrecision(3))}`
  }
}

export type Aligned = { x: number[]; ys: (number | null)[][]; labels: string[] }

export function align(series: MetricSeries[]): Aligned {
  const xs = new Set<number>()
  for (const s of series) for (const p of s.points) xs.add(Math.round(Date.parse(p.at) / 1000))
  const x = [...xs].sort((a, b) => a - b)
  const index = new Map(x.map((t, i) => [t, i]))
  const ys = series.map((s) => {
    const row: (number | null)[] = new Array(x.length).fill(null)
    for (const p of s.points) row[index.get(Math.round(Date.parse(p.at) / 1000))!] = p.value
    return row
  })
  const labels = series.map((s) => {
    const entries = Object.entries(s.labels).filter(([k]) => k !== '__name__')
    return entries.length ? entries.map(([, v]) => v).join(' / ') : 'value'
  })
  return { x, ys, labels }
}

export function useRange(q: RangeQuery | null, refreshMs = 30_000) {
  const key = q ? JSON.stringify(q) : ''
  const [state, setState] = useState<{ key: string; data?: MetricRange; error?: string }>({ key })
  useEffect(() => {
    if (!q) return
    let alive = true
    const load = () => views.range(q).then((data) => alive && setState({ key, data })).catch((e: Error) => alive && setState({ key, error: e.message }))
    load()
    const t = setInterval(load, refreshMs)
    return () => {
      alive = false
      clearInterval(t)
    }
  }, [key])
  return state.key === key ? state : { key }
}

const palette = ['#2dd4bf', '#818cf8', '#f5a524', '#f472b6', '#5b9cf6', '#a3e635']

function css(name: string) {
  return getComputedStyle(document.documentElement).getPropertyValue(name).trim() || '#8b95a7'
}

function usePlot(container: React.RefObject<HTMLDivElement | null>, make: (width: number) => uPlot | null, deps: unknown[]) {
  useEffect(() => {
    const el = container.current
    if (!el) return
    let plot = make(el.clientWidth || 300)
    const ro = new ResizeObserver(() => plot?.setSize({ width: el.clientWidth || 300, height: plot.height }))
    ro.observe(el)
    return () => {
      ro.disconnect()
      plot?.destroy()
      plot = null
    }
  }, deps)
}

export function Sparkline({ q, tone, label }: { q: RangeQuery | null; tone?: string; label: string }) {
  const state = useRange(q)
  const ref = useRef<HTMLDivElement>(null)
  const aligned = useMemo(() => (state.data ? align(state.data.data) : null), [state.data])
  const last = aligned?.ys[0]?.findLast((v) => v != null) ?? null
  usePlot(ref, (width) => {
    if (!aligned || aligned.x.length < 2 || !ref.current) return null
    const color = tone ?? css('--accent')
    return new uPlot({
      width, height: 44, legend: { show: false }, cursor: { show: false }, select: { show: false } as uPlot.Select,
      axes: [{ show: false }, { show: false }], scales: { x: { time: true } },
      series: [{}, { stroke: color, width: 1.5, fill: `${color}22`, points: { show: false } }],
    }, [aligned.x, aligned.ys[0] ?? []] as uPlot.AlignedData, ref.current)
  }, [aligned, tone])
  return (
    <div className="spark">
      <div className="spark-head"><span>{label}</span><strong>{state.data ? formatValue(state.data.unit, last) : state.error ? '—' : '…'}</strong></div>
      {state.error ? <p className="panel-note error">Could not load: {state.error}</p>
        : !state.data ? <div className="skeleton spark-skeleton" aria-label="Loading" />
          : aligned!.x.length < 2 ? <p className="panel-note">No data in this range</p>
            : <div ref={ref} className="spark-plot" role="img" aria-label={`${label}: latest ${formatValue(state.data.unit, last)}`} />}
    </div>
  )
}

export type Marker = { at: number; label: string; tone: 'critical' | 'warning' | 'ok' | 'info' | 'accent' | 'muted' }

export function TimeChart({ series, unit, markers, height = 240, label }: { series: MetricSeries[]; unit: string | null; markers: Marker[]; height?: number; label: string }) {
  const ref = useRef<HTMLDivElement>(null)
  const aligned = useMemo(() => align(series), [series])
  usePlot(ref, (width) => {
    if (!ref.current || aligned.x.length < 2) return null
    const grid = css('--border')
    const muted = css('--muted')
    const tones: Record<Marker['tone'], string> = {
      critical: css('--critical'), warning: css('--warning'), ok: css('--ok'), info: css('--info'), accent: css('--accent'), muted,
    }
    const drawMarkers = (u: uPlot) => {
      const ctx = u.ctx
      const { top, height: h } = u.bbox
      ctx.save()
      ctx.font = `${11 * devicePixelRatio}px Inter Variable, system-ui, sans-serif`
      let lane = 0
      for (const m of markers) {
        const x = u.valToPos(m.at, 'x', true)
        if (x < u.bbox.left || x > u.bbox.left + u.bbox.width) continue
        ctx.strokeStyle = tones[m.tone]
        ctx.fillStyle = tones[m.tone]
        ctx.lineWidth = 1.5 * devicePixelRatio
        ctx.setLineDash([4 * devicePixelRatio, 3 * devicePixelRatio])
        ctx.beginPath()
        ctx.moveTo(x, top)
        ctx.lineTo(x, top + h)
        ctx.stroke()
        ctx.setLineDash([])
        const y = top + (12 + (lane % 4) * 15) * devicePixelRatio
        ctx.fillText(m.label, x + 4 * devicePixelRatio, y)
        lane++
      }
      ctx.restore()
    }
    return new uPlot({
      width, height,
      legend: { show: series.length > 1 },
      scales: { x: { time: true } },
      axes: [
        { stroke: muted, grid: { stroke: grid, width: 1 }, ticks: { stroke: grid } },
        { stroke: muted, grid: { stroke: grid, width: 1 }, ticks: { stroke: grid }, size: 72, label: unit && unit !== '%' && unit !== 'ratio' ? unit : undefined, labelSize: 18, values: (_u, vals) => vals.map((v) => formatTick(unit, v)) },
      ],
      series: [{}, ...aligned.labels.map((l, i) => ({
        label: l, stroke: palette[i % palette.length], width: 2, fill: i === 0 ? `${palette[0]}18` : undefined, points: { show: false },
        value: (_u: uPlot, v: number | null) => formatValue(unit, v),
      }))],
      hooks: { draw: [drawMarkers] },
    }, [aligned.x, ...aligned.ys] as uPlot.AlignedData, ref.current)
  }, [aligned, markers, unit, height])
  if (aligned.x.length < 2) return <p className="panel-note">No data for this window.</p>
  return <div ref={ref} className="chart-plot" role="img" aria-label={label} />
}
