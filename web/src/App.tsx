import { useCallback, useEffect, useMemo, useState, type FormEvent } from 'react'
import { Activity, AlertTriangle, BarChart3, CheckCircle2, Database, FileClock, GitBranch, LayoutDashboard, ListChecks, Search, Server, Wrench, XCircle } from 'lucide-react'
import { api, ApiError, views, type Diagnosis, type IncidentChart, type IncidentDetail, type IncidentSummary, type Proposal, type Status } from './api'
import { AuditPage, KillSwitchControl, Proposals, type Draft } from './Approvals'
import { TimeChart, type Marker } from './charts'
import { formatRoute, matchesIncident, parseRoute, type Route } from './filters'
import { FilterBar, Overview, useRouteState } from './Overview'

function useRoute(): [Route, (r: Route, replace?: boolean) => void] {
  const [hash, setHash] = useState(location.hash)
  useEffect(() => {
    const on = () => setHash(location.hash)
    addEventListener('hashchange', on)
    return () => removeEventListener('hashchange', on)
  }, [])
  const route = useMemo(() => parseRoute(hash), [hash])
  const navigate = useCallback((r: Route, replace = false) => {
    const next = formatRoute(r)
    if (next === location.hash) return
    if (replace) {
      history.replaceState(null, '', next)
      setHash(next)
    } else location.hash = next
  }, [])
  return [route, navigate]
}

const time = (iso: string) => new Date(iso).toLocaleString('en-GB', { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', second: '2-digit' })

function since(iso: string) {
  const s = Math.max(0, Math.round((Date.now() - new Date(iso).getTime()) / 1000))
  if (s < 60) return `${s}s`
  if (s < 3600) return `${Math.round(s / 60)}m`
  if (s < 86400) return `${Math.round(s / 3600)}h`
  return `${Math.round(s / 86400)}d`
}

export function App() {
  const [user, setUser] = useState<string | null | undefined>(undefined)
  useEffect(() => {
    api.me().then((m) => setUser(m.name)).catch(() => setUser(null))
  }, [])
  if (user === undefined) return <div className="boot" aria-label="Loading" />
  if (user === null) return <Login onDone={setUser} />
  return <Console user={user} onLogout={() => api.logout().finally(() => setUser(null))} />
}

function Login({ onDone }: { onDone: (name: string) => void }) {
  const [name, setName] = useState('')
  const [password, setPassword] = useState('')
  const [error, setError] = useState<string>()
  async function submit(e: FormEvent) {
    e.preventDefault()
    try {
      onDone((await api.login(name, password)).name)
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'Sign-in failed')
    }
  }
  return (
    <main className="login">
      <form onSubmit={submit} className="card">
        <h1><span className="mark" />ReapOps</h1>
        <p className="muted">Operations console</p>
        <label>Your name<input value={name} onChange={(e) => setName(e.target.value)} autoComplete="name" required /></label>
        <label>Password<input type="password" value={password} onChange={(e) => setPassword(e.target.value)} autoComplete="current-password" required /></label>
        {error && <p className="error" role="alert">{error}</p>}
        <button className="primary" type="submit">Sign in</button>
      </form>
    </main>
  )
}

function Console({ user, onLogout }: { user: string; onLogout: () => void }) {
  const [route, navigate] = useRoute()
  const id = /^\/incidents\/([0-9a-f-]{36})$/.exec(route.path)?.[1]
  const section = id || route.path.startsWith('/incidents') ? 'incidents' : route.path === '/audit' ? 'audit' : 'overview'
  const nav = (path: string) => formatRoute({ ...route, path, selection: null })
  return (
    <div className="shell">
      <a className="skip" href="#main" onClick={(e) => { e.preventDefault(); document.getElementById('main')?.focus() }}>Skip to content</a>
      <header className="topbar">
        <a href={nav('/')} className="brand"><span className="mark" />ReapOps</a>
        <nav className="mainnav" aria-label="Main">
          <a href={nav('/')} aria-current={section === 'overview' ? 'page' : undefined}><LayoutDashboard size={15} aria-hidden /> Overview</a>
          <a href={nav('/incidents')} aria-current={section === 'incidents' ? 'page' : undefined}><AlertTriangle size={15} aria-hidden /> Incidents</a>
          <a href={nav('/audit')} aria-current={section === 'audit' ? 'page' : undefined}><FileClock size={15} aria-hidden /> Audit log</a>
        </nav>
        <span className="spacer" />
        <KillSwitchControl />
        <span className="muted small who">Signed in as <strong>{user}</strong></span>
        <button className="ghost small" onClick={onLogout}>Sign out</button>
      </header>
      <main id="main" tabIndex={-1} className={section === 'overview' ? 'wide' : ''}>
        {id ? <Detail id={id} /> : section === 'audit' ? <AuditPage /> : section === 'incidents' ? <List route={route} navigate={navigate} /> : <Overview route={route} navigate={navigate} />}
      </main>
    </div>
  )
}

function List({ route, navigate }: { route: Route; navigate: (r: Route, replace?: boolean) => void }) {
  const { setFilters } = useRouteState(route, navigate)
  const [items, setItems] = useState<IncidentSummary[]>()
  const [error, setError] = useState<string>()
  const [namespaces, setNamespaces] = useState<Record<string, string>>({})
  const [nsList, setNsList] = useState<string[]>([])
  const load = useCallback(() => api.incidents('').then((r) => { setItems(r.incidents); setError(undefined) }).catch((e: Error) => setError(e.message)), [])
  useEffect(() => {
    load()
    const t = setInterval(load, 15000)
    return () => clearInterval(t)
  }, [load])
  useEffect(() => {
    views.topology('').then((t) => {
      setNsList(t.namespaces)
      setNamespaces(Object.fromEntries(t.workloads.filter((w) => w.service).map((w) => [w.service!, w.namespace])))
    }).catch(() => undefined)
  }, [])
  const now = Date.now()
  const shown = (items ?? []).filter((i) => matchesIncident(i, route.filters, now, namespaces))
  const active = (items ?? []).filter((i) => i.status !== 'resolved')
  const services = [...new Set((items ?? []).map((i) => i.service))].sort()
  return (
    <>
      <div className="summary">
        <Stat label="Active" value={active.length} tone={active.length ? 'warn' : 'ok'} />
        <Stat label="Critical" value={active.filter((i) => i.severity === 'critical').length} tone={active.some((i) => i.severity === 'critical') ? 'bad' : 'ok'} />
        <Stat label="Acknowledged" value={active.filter((i) => i.status === 'acknowledged').length} />
        <Stat label="Shown" value={shown.length} />
      </div>
      <div className="toolbar"><h2>Incidents</h2></div>
      <FilterBar filters={route.filters} setFilters={setFilters} namespaces={nsList} services={services} showStatus />
      {error && !items ? <div className="card empty error-card" role="alert"><strong>Could not load incidents.</strong><span className="muted">{error}</span></div>
        : items === undefined ? <div className="card table-skeleton">{[0, 1, 2, 3].map((i) => <div key={i} className="skeleton row-skeleton" />)}</div>
          : shown.length === 0 ? (
            <div className="empty card"><CheckCircle2 size={28} aria-hidden className="ok-icon" /><strong>All quiet.</strong><span className="muted">No incidents match these filters.</span></div>
          ) : (
            <table className="card incidents">
              <thead><tr><th>Severity</th><th>Incident</th><th>Service</th><th>Status</th><th>Opened</th><th>Last seen</th></tr></thead>
              <tbody>
                {shown.map((i) => (
                  <tr key={i.id} data-testid="incident-row">
                    <td><Sev s={i.severity} /></td>
                    <td className="title"><a href={`#/incidents/${i.id}`}>{i.title}</a><small>{i.fingerprint}</small></td>
                    <td>{i.service}</td>
                    <td><span className={`status ${i.status}`}>{i.status}</span></td>
                    <td title={time(i.opened_at)}>{since(i.opened_at)} ago</td>
                    <td title={time(i.last_seen_at)}>{since(i.last_seen_at)} ago</td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
    </>
  )
}

function Stat({ label, value, tone }: { label: string; value: number; tone?: 'ok' | 'warn' | 'bad' }) {
  return <div className={`stat card ${tone ?? ''}`}><span>{label}</span><strong>{value}</strong></div>
}

function Sev({ s }: { s: IncidentSummary['severity'] }) {
  return <span className={`sev ${s}`}>{s}</span>
}

export function markersFor(d: IncidentDetail, proposals: Proposal[], chart: IncidentChart | null): Marker[] {
  const sec = (iso: string) => Math.round(Date.parse(iso) / 1000)
  const list: Marker[] = []
  for (const t of d.timeline) {
    if (t.kind === 'opened') list.push({ at: sec(t.at), label: 'opened', tone: 'warning' })
    else if (t.kind === 'escalated') list.push({ at: sec(t.at), label: 'escalated', tone: 'critical' })
    else if (t.kind === 'resolved') list.push({ at: sec(t.at), label: 'resolved', tone: 'ok' })
    else if (t.kind === 'execution_applied' && t.detail.startsWith('end_capacity_override')) list.push({ at: sec(t.at), label: 'override ended early', tone: 'muted' })
    else if (t.kind === 'execution_applied') list.push({ at: sec(t.at), label: 'override applied', tone: 'accent' })
    else if (t.kind === 'execution_expired') list.push({ at: sec(t.at), label: 'override restored', tone: 'muted' })
    else if (t.kind.startsWith('verification_') && t.kind !== 'verification_verifying') {
      const result = t.kind.slice('verification_'.length)
      list.push({ at: sec(t.at), label: result.replace('_', ' '), tone: result === 'verified' ? 'ok' : result === 'inconclusive' ? 'muted' : 'critical' })
    }
  }
  if (!d.timeline.some((t) => t.kind === 'opened')) list.push({ at: sec(d.summary.opened_at), label: 'opened', tone: 'warning' })
  for (const p of proposals) {
    list.push({ at: sec(p.created_at), label: `proposed ${p.action_id}`, tone: 'info' })
    for (const a of p.approvals) list.push({ at: sec(a.at), label: `approved by ${a.by}`, tone: 'info' })
  }
  for (const r of chart?.deploys ?? []) list.push({ at: sec(r.at), label: `deploy ${r.workload} rev ${r.revision}`, tone: 'accent' })
  return list.sort((a, b) => a.at - b.at)
}

function IncidentChartCard({ id, detail }: { id: string; detail: IncidentDetail }) {
  const [chart, setChart] = useState<{ data?: IncidentChart; error?: string }>({})
  const [proposals, setProposals] = useState<Proposal[]>([])
  useEffect(() => {
    let alive = true
    const load = () => {
      views.chart(id).then((data) => alive && setChart({ data })).catch((e: Error) => alive && setChart({ error: e.message }))
      api.proposals(id).then((r) => alive && setProposals(r.proposals)).catch(() => undefined)
    }
    load()
    const t = setInterval(load, 30_000)
    return () => {
      alive = false
      clearInterval(t)
    }
  }, [id])
  const markers = useMemo(() => markersFor(detail, proposals, chart.data ?? null), [detail, proposals, chart.data])
  return (
    <section className="card chart-card" aria-label="Incident chart">
      <div className="section-head">
        <h3><BarChart3 size={15} aria-hidden /> {chart.data?.title ?? 'Main metric'}</h3>
        {chart.data && <span className="muted small">{time(chart.data.start)} → {time(chart.data.end)}</span>}
      </div>
      {chart.error ? <p className="panel-note error" role="alert">Could not load the chart: {chart.error}</p>
        : !chart.data ? <div className="skeleton chart-skeleton" aria-label="Loading the chart" />
          : <TimeChart series={chart.data.series} unit={chart.data.unit} markers={markers} label={`${chart.data.title}, with ${markers.length} markers`} />}
      {markers.length > 0 && (
        <ul className="marker-legend" aria-label="Markers">
          {markers.map((m, i) => <li key={i} className={`mk ${m.tone}`}><time>{new Date(m.at * 1000).toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit' })}</time> {m.label}</li>)}
        </ul>
      )}
    </section>
  )
}

function Detail({ id }: { id: string }) {
  const [d, setD] = useState<IncidentDetail | null>()
  const [error, setError] = useState<string>()
  const [draft, setDraft] = useState<Draft | null>(null)
  const load = useCallback(() => api.incident(id).then(setD).catch(() => setD(null)), [id])
  useEffect(() => {
    load()
    const t = setInterval(load, 15000)
    return () => clearInterval(t)
  }, [load])
  async function act(action: (id: string) => Promise<void>) {
    setError(undefined)
    try {
      await action(id)
      await load()
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'The action failed')
    }
  }
  if (d === undefined) return <div className="detail"><div className="skeleton block tall" aria-label="Loading" /></div>
  if (d === null) return <div className="card empty"><strong>Incident not found.</strong><a href="#/incidents">Back to incidents</a></div>
  const s = d.summary
  const status: Status = s.status
  return (
    <div className="detail">
      <a href="#/incidents" className="back">← Incidents</a>
      <div className={`detail-head card sev-edge-${s.severity}`}>
        <div>
          <div className="row"><Sev s={s.severity} /><span className={`status ${status}`}>{status}</span><code>{s.fingerprint}</code></div>
          <h2>{s.title}</h2>
          <p className="muted">Opened {time(s.opened_at)} · last seen {time(s.last_seen_at)}{s.resolved_at ? ` · resolved ${time(s.resolved_at)}` : ''}</p>
          {d.acknowledged_by && <p className="muted">Acknowledged by {d.acknowledged_by}</p>}
          {d.resolution && <p className="muted">Resolution: {d.resolution}</p>}
        </div>
        {status !== 'resolved' && (
          <div className="actions">
            {status === 'open' && <button className="primary" onClick={() => act(api.acknowledge)} data-testid="acknowledge">Acknowledge</button>}
            <button className="ghost" onClick={() => act(api.resolve)} data-testid="resolve">Resolve</button>
          </div>
        )}
      </div>
      {error && <p className="error" role="alert">{error}</p>}
      <IncidentChartCard id={id} detail={d} />
      <div className="grid">
        <section className="card">
          <h3>Evidence</h3>
          <dl>
            {d.evidence.map((e) => (
              <div key={e.label}>
                <dt>{e.label}</dt>
                <dd>{e.value}{e.query && <code className="query">{e.query}</code>}</dd>
              </div>
            ))}
          </dl>
        </section>
        <section className="card">
          <h3>Timeline</h3>
          <ol className="timeline">
            {d.timeline.map((t, n) => (
              <li key={n} className={t.kind}><time>{time(t.at)}</time><span>{label(t)}</span></li>
            ))}
          </ol>
        </section>
      </div>
      <Proposals key={id} incidentId={id} active={status !== 'resolved'} draft={draft} setDraft={setDraft} />
      {d.diagnoses.length > 0 ? d.diagnoses.map((x) => (
        <DiagnosisCard key={x.id} d={x} onPropose={status !== 'resolved' ? (o) => setDraft({ diagnosis_id: x.id, action_id: o.action_id, parameters: { ...o.parameters } }) : undefined} />
      )) : (
        <p className="muted small">No diagnosis yet. The agent diagnoses new and escalated incidents when it is enabled.</p>
      )}
      <p className="muted small">ReapOps executes approved capacity raises (a temporary, capped CapacityOverride) and opens a pull request for approved resource and rate limit changes; every other approved proposal is recorded and audited and must be applied by hand.</p>
    </div>
  )
}

const toolIcon: Record<string, typeof Activity> = {
  query_metrics: BarChart3, list_metrics: Search, workload_status: Activity, recent_deploys: GitBranch, node_status: Server, incident_history: Database,
}

function TraceTimeline({ trace }: { trace: NonNullable<Diagnosis['trace']> }) {
  const [open, setOpen] = useState<number | null>(null)
  return (
    <div className="trace-visual" data-testid="trace">
      <h4><ListChecks size={13} aria-hidden /> What the agent looked at ({trace.length} tool calls)</h4>
      <ol className="trace-steps">
        {trace.map((t, i) => {
          const Icon = toolIcon[t.tool] ?? Wrench
          const args = Object.entries(t.arguments).map(([k, v]) => `${k}=${v}`).join(', ')
          return (
            <li key={i} className={`${t.is_error ? 'error' : ''} ${open === i ? 'open' : ''}`}>
              <button className="step" aria-expanded={open === i} onClick={() => setOpen(open === i ? null : i)} title={args}>
                <span className="step-no">{i + 1}</span>
                <span className="step-icon" aria-hidden>{t.is_error ? <XCircle size={14} /> : <Icon size={14} />}</span>
                <span className="step-text"><strong>{t.tool}</strong><small>{args || 'no arguments'}</small></span>
              </button>
            </li>
          )
        })}
      </ol>
      {open !== null && trace[open] && (
        <div className="step-output">
          <div className="row"><code>{trace[open].call_id}</code><strong>{trace[open].tool}</strong><span className="muted small">{Object.entries(trace[open].arguments).map(([k, v]) => `${k}=${v}`).join(', ')}</span></div>
          <pre>{trace[open].output}</pre>
        </div>
      )}
    </div>
  )
}

function DiagnosisCard({ d, onPropose }: { d: Diagnosis; onPropose?: (o: Diagnosis['options'][number]) => void }) {
  return (
    <section className="card diagnosis" data-testid="diagnosis">
      <div className="row">
        <h3>Diagnosis</h3>
        {d.mode === 'shadow' && <span className="status">Shadow, not reviewed</span>}
        <span className={`conf ${d.confidence}`}>{d.confidence} confidence</span>
        <span className="muted small">{d.status} · {d.model} · prompt {d.prompt_version} · {d.tool_calls} tool calls · {d.input_tokens + d.output_tokens} tokens ({d.cached_input_tokens} cached) · {time(d.created_at)}</span>
      </div>
      {d.summary && <p className="lead">{d.summary}</p>}
      {d.root_cause && <p><strong>Root cause:</strong> {d.root_cause}</p>}
      {d.evidence.length > 0 && (
        <>
          <h4>Evidence</h4>
          <ul>{d.evidence.map((e, n) => <li key={n}>{e.statement} <code>{e.sources.join(', ')}</code></li>)}</ul>
        </>
      )}
      {d.alternatives.length > 0 && (
        <>
          <h4>Ruled out</h4>
          <ul>{d.alternatives.map((a, n) => <li key={n}><strong>{a.hypothesis}</strong>: {a.why}</li>)}</ul>
        </>
      )}
      {d.options.length > 0 && (
        <>
          <h4>Options</h4>
          <ol className="options">
            {d.options.map((o, n) => (
              <li key={n}>
                <code>{o.action_id}</code>{Object.keys(o.parameters).length > 0 && <span className="muted"> {Object.entries(o.parameters).map(([k, v]) => `${k}=${v}`).join(', ')}</span>}
                <div>{o.rationale}</div>
                {onPropose && o.action_id !== 'observe' && (
                  <button className="ghost small" onClick={() => { onPropose(o); scrollTo({ top: 0, behavior: 'smooth' }) }} data-testid="propose">Propose</button>
                )}
              </li>
            ))}
          </ol>
        </>
      )}
      {d.notes.length > 0 && <ul className="notes">{d.notes.map((n, i) => <li key={i}>{n}</li>)}</ul>}
      {(d.trace ?? []).length > 0 && <TraceTimeline trace={d.trace!} />}
    </section>
  )
}

function label(t: { kind: string; detail: string }) {
  if (t.kind.startsWith('notification_')) {
    const decision = t.kind.slice('notification_'.length)
    const what = `${t.detail} notification`
    return decision === 'send' ? `Sent the ${what}` : decision === 'maintenance' ? `Held the ${what} (maintenance window)` : `Held the ${what} (rate limit)`
  }
  return t.detail
}
