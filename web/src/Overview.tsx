import { lazy, Suspense, useCallback, useEffect, useMemo, useState } from 'react'
import { Filter, Search, X } from 'lucide-react'
import { api, views, type IncidentSummary, type Overview as OverviewData, type Topology } from './api'
import { EdgeDrawer, NodeDrawer, SloRow, WorkloadDrawer } from './Drawers'
import { defaultFilters, isFiltered, ranges, severities, statuses, type Filters, type Route } from './filters'

const TopologyMap = lazy(() => import('./TopologyMap'))

export const kindOptions = [
  ['slo_burn', 'SLO burn'], ['anomaly', 'Anomaly'], ['threshold', 'Threshold'], ['autoscaler_at_max', 'Autoscaler at max'],
  ['crash_loop', 'Crash loop'], ['oom_killed', 'OOM killed'], ['restarts', 'Restarts'], ['node_not_ready', 'Node not ready'],
  ['node_memory_pressure', 'Node memory pressure'], ['node_disk_pressure', 'Node disk pressure'], ['node_pid_pressure', 'Node PID pressure'],
  ['signal_unavailable', 'Signal unavailable'],
] as const

export function useRouteState(route: Route, navigate: (r: Route, replace?: boolean) => void) {
  const setFilters = useCallback((f: Partial<Filters>, replace = false) => navigate({ ...route, filters: { ...route.filters, ...f } }, replace), [route, navigate])
  const select = useCallback((selection: string | null) => navigate({ ...route, selection }), [route, navigate])
  return { setFilters, select }
}

function toggle<T>(list: T[], v: T): T[] {
  return list.includes(v) ? list.filter((x) => x !== v) : [...list, v]
}

export function FilterBar({ filters, setFilters, namespaces, services, showStatus }: {
  filters: Filters; setFilters: (f: Partial<Filters>, replace?: boolean) => void; namespaces: string[]; services: string[]; showStatus: boolean
}) {
  const [q, setQ] = useState(filters.q)
  useEffect(() => setQ(filters.q), [filters.q])
  useEffect(() => {
    if (q === filters.q) return
    const t = setTimeout(() => setFilters({ q }, true), 250)
    return () => clearTimeout(t)
  }, [q])
  return (
    <div className="filterbar" role="search" aria-label="Filters">
      <span className="filter-icon" aria-hidden><Filter size={15} /></span>
      <label className="search">
        <Search size={14} aria-hidden />
        <input value={q} onChange={(e) => setQ(e.target.value)} placeholder="Search names and titles" aria-label="Search" />
      </label>
      <select aria-label="Namespace" value={filters.namespace} onChange={(e) => setFilters({ namespace: e.target.value })}>
        <option value="">All namespaces</option>
        {namespaces.map((n) => <option key={n} value={n}>{n}</option>)}
      </select>
      <div className="seg" role="group" aria-label="Severity">
        {severities.map((s) => (
          <button key={s} className={`seg-btn sev-toggle ${s} ${filters.severities.includes(s) ? 'on' : ''}`} aria-pressed={filters.severities.includes(s)}
            onClick={() => setFilters({ severities: toggle(filters.severities, s) })}>{s}</button>
        ))}
      </div>
      {showStatus && (
        <div className="seg" role="group" aria-label="Status">
          {statuses.map((s) => (
            <button key={s} className={`seg-btn ${filters.statuses.includes(s) ? 'on' : ''}`} aria-pressed={filters.statuses.includes(s)}
              onClick={() => setFilters({ statuses: toggle(filters.statuses, s) })}>{s}</button>
          ))}
        </div>
      )}
      <select aria-label="Incident kind" value={filters.kind} onChange={(e) => setFilters({ kind: e.target.value })}>
        <option value="">Any kind</option>
        {kindOptions.map(([v, l]) => <option key={v} value={v}>{l}</option>)}
      </select>
      <select aria-label="Service" value={filters.service} onChange={(e) => setFilters({ service: e.target.value })}>
        <option value="">All services</option>
        {services.map((s) => <option key={s} value={s}>{s}</option>)}
      </select>
      <div className="seg" role="group" aria-label="Time range">
        {ranges.map((r) => (
          <button key={r} className={`seg-btn ${filters.range === r ? 'on' : ''}`} aria-pressed={filters.range === r} onClick={() => setFilters({ range: r })}>{r}</button>
        ))}
      </div>
      {isFiltered(filters) && (
        <button className="ghost small clear" onClick={() => setFilters({ ...defaultFilters, range: filters.range })}><X size={13} aria-hidden /> Clear</button>
      )}
    </div>
  )
}

function Kpi({ label, value, sub, tone, href }: { label: string; value: string | number; sub?: string; tone?: string; href?: string }) {
  const body = <><span className="kpi-label">{label}</span><strong className="kpi-value">{value}</strong>{sub && <span className="kpi-sub">{sub}</span>}</>
  return href ? <a className={`kpi card ${tone ?? ''}`} href={href}>{body}</a> : <div className={`kpi card ${tone ?? ''}`}>{body}</div>
}

function Kpis({ data, error }: { data?: OverviewData; error?: string }) {
  if (error && !data) return <div className="kpis-row"><div className="card kpi error-card" role="alert">Could not load the overview: {error}</div></div>
  if (!data) return <div className="kpis-row">{[0, 1, 2, 3, 4].map((i) => <div key={i} className="card kpi skeleton" aria-hidden />)}</div>
  const c = data.incidents
  const active = c.critical + c.warning + c.info
  const worstSlo = [...data.slos].sort((a, b) => (a.budget_remaining ?? 2) - (b.budget_remaining ?? 2))
  return (
    <div className="kpis-row">
      <a className={`kpi card ${c.critical ? 'bad' : c.warning ? 'warn' : 'ok'}`} href="#/incidents?status=open,acknowledged">
        <span className="kpi-label">Open incidents</span>
        <strong className="kpi-value">{active}</strong>
        <span className="kpi-split">
          <span className="sev critical">{c.critical} critical</span><span className="sev warning">{c.warning} warning</span>{c.info > 0 && <span className="sev info">{c.info} info</span>}
        </span>
      </a>
      <div className="kpi card slo-kpi">
        <span className="kpi-label">Error budget left</span>
        {worstSlo.length === 0 ? <span className="kpi-sub">No SLOs configured</span> : worstSlo.slice(0, 2).map((s) => <SloRow key={`${s.service}/${s.slo}`} s={s} />)}
      </div>
      <Kpi label="Servers ready" value={data.nodes_total == null ? '–' : `${data.nodes_ready}/${data.nodes_total}`}
        sub={data.nodes_total == null ? 'cluster unreachable' : data.nodes_ready === data.nodes_total ? 'all ready' : 'some not ready'}
        tone={data.nodes_total == null ? 'warn' : data.nodes_ready === data.nodes_total ? 'ok' : 'bad'} />
      <Kpi label="Pending approvals" value={data.pending_approvals} sub={data.pending_approvals ? 'waiting for an operator' : 'nothing waiting'} tone={data.pending_approvals ? 'warn' : ''} />
      <Kpi label="Execution" value={data.kill_switch.execution_enabled ? 'Allowed' : 'Stopped'}
        sub={data.kill_switch.execution_enabled ? 'kill switch not engaged' : `stopped${data.kill_switch.changed_by ? ` by ${data.kill_switch.changed_by}` : ''}${data.kill_switch.reason ? `: ${data.kill_switch.reason}` : ''}`}
        tone={data.kill_switch.execution_enabled ? 'ok' : 'bad'} />
    </div>
  )
}

export function Overview({ route, navigate }: { route: Route; navigate: (r: Route, replace?: boolean) => void }) {
  const { filters, selection } = route
  const { setFilters, select } = useRouteState(route, navigate)
  const [overview, setOverview] = useState<{ data?: OverviewData; error?: string }>({})
  const [topology, setTopology] = useState<{ data?: Topology; error?: string }>({})
  const [incidents, setIncidents] = useState<IncidentSummary[]>([])
  const [now, setNow] = useState(Date.now())

  useEffect(() => {
    let alive = true
    const load = () => {
      setNow(Date.now())
      views.overview().then((data) => alive && setOverview({ data })).catch((e: Error) => alive && setOverview((s) => ({ ...s, error: e.message })))
      views.topology('').then((data) => alive && setTopology({ data })).catch((e: Error) => alive && setTopology((s) => ({ ...s, error: e.message })))
      api.incidents('').then((r) => alive && setIncidents(r.incidents)).catch(() => undefined)
    }
    load()
    const t = setInterval(load, 15_000)
    return () => {
      alive = false
      clearInterval(t)
    }
  }, [])

  const t = topology.data
  const services = useMemo(() => [...new Set([...(t?.workloads.map((w) => w.service).filter((s): s is string => !!s) ?? []), ...(overview.data?.slos.map((s) => s.service) ?? [])])].sort(), [t, overview.data])
  const close = () => select(null)
  const [kind, ...rest] = (selection ?? '').split(':')
  const target = rest.join(':')

  return (
    <div className="overview">
      <Kpis data={overview.data} error={overview.error} />
      <FilterBar filters={filters} setFilters={setFilters} namespaces={t?.namespaces ?? []} services={services} showStatus={false} />
      <div className={`map-area ${selection ? 'with-drawer' : ''}`}>
        <section className="card map-card" aria-label="Topology map">
          <div className="map-title">
            <h2>Topology</h2>
            <span className="muted small">
              {t ? `${t.nodes.length} servers · ${t.workloads.length} workloads · ${t.edges.length} connections · updated ${new Date(t.at).toLocaleTimeString('en-GB')}` : 'Loading…'}
            </span>
            {topology.error && t && <span className="chip warn" role="status">Refresh failed, showing the last data</span>}
          </div>
          {t?.warnings.length ? <p className="panel-note warn">{t.warnings.join(' · ')}</p> : null}
          {!t ? (topology.error
            ? <div className="map-state error" role="alert">Could not load the topology: {topology.error}</div>
            : <div className="map-state"><div className="skeleton map-skeleton" aria-label="Loading the map" /></div>)
            : (
              <Suspense fallback={<div className="map-state"><div className="skeleton map-skeleton" aria-label="Loading the map" /></div>}>
                <TopologyMap topology={t} filters={filters} selection={selection} onSelect={select} now={now} />
              </Suspense>
            )}
        </section>
        {t && kind === 'node' && <NodeDrawer name={target} topology={t} incidents={incidents} range={filters.range} onSelect={select} onClose={close} />}
        {t && kind === 'workload' && <WorkloadDrawer id={target} topology={t} incidents={incidents} range={filters.range} onSelect={select} onClose={close} now={now} />}
        {t && kind === 'edge' && <EdgeDrawer id={target} topology={t} range={filters.range} onSelect={select} onClose={close} />}
      </div>
    </div>
  )
}
