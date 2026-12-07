import { useEffect, useRef, useState, type ReactNode } from 'react'
import { ArrowRight, X } from 'lucide-react'
import { views, type IncidentSummary, type NodeStatus, type Topology, type TopoEdge, type WorkloadDetail } from './api'
import { Sparkline } from './charts'
import { rangeMinutes, type Range } from './filters'
import { edgeHealth, formatBytes, formatCpu, formatMs, formatPercent, formatRps, remaining } from './scales'
import { roleLabel } from './roles'

const tone = { cpu: '#2dd4bf', memory: '#818cf8', disk: '#f5a524', rps: '#5b9cf6', err: '#f2546b', latency: '#f472b6', restarts: '#a3e635' }

export function Drawer({ title, kicker, onClose, children }: { title: string; kicker: string; onClose: () => void; children: ReactNode }) {
  const ref = useRef<HTMLElement>(null)
  useEffect(() => {
    ref.current?.focus({ preventScroll: true })
    const on = (e: KeyboardEvent) => e.key === 'Escape' && onClose()
    addEventListener('keydown', on)
    return () => removeEventListener('keydown', on)
  }, [title])
  return (
    <aside className="drawer" ref={ref} tabIndex={-1} aria-label={`${kicker} ${title}`} data-testid="drawer">
      <div className="drawer-head">
        <div><span className="kicker">{kicker}</span><h2>{title}</h2></div>
        <button className="icon-button" onClick={onClose} aria-label="Close details"><X size={18} /></button>
      </div>
      <div className="drawer-body">{children}</div>
    </aside>
  )
}

function useLoad<T>(load: () => Promise<T>, key: string, refreshMs = 30_000) {
  const [state, setState] = useState<{ key: string; data?: T; error?: string }>({ key })
  useEffect(() => {
    let alive = true
    const run = () => load().then((data) => alive && setState({ key, data })).catch((e: Error) => alive && setState((s) => ({ key, data: s.key === key ? s.data : undefined, error: e.message })))
    run()
    const t = setInterval(run, refreshMs)
    return () => {
      alive = false
      clearInterval(t)
    }
  }, [key])
  return state.key === key ? state : { key }
}

function Section({ title, children, aside }: { title: string; children: ReactNode; aside?: ReactNode }) {
  return <section className="drawer-section"><div className="section-head"><h3>{title}</h3>{aside}</div>{children}</section>
}

function Gauge({ label, value }: { label: string; value: number | null }) {
  const r = 30
  const c = 2 * Math.PI * r
  const v = value == null ? 0 : Math.min(100, Math.max(0, value))
  const t = value == null ? 'unknown' : v >= 90 ? 'bad' : v >= 75 ? 'warn' : 'ok'
  return (
    <figure className={`gauge ${t}`} aria-label={`${label} ${value == null ? 'no data' : `${v.toFixed(0)} percent`}`}>
      <svg viewBox="0 0 80 80" aria-hidden>
        <circle cx="40" cy="40" r={r} className="gauge-track" />
        <circle cx="40" cy="40" r={r} className="gauge-fill" strokeDasharray={`${(v / 100) * c} ${c}`} transform="rotate(-90 40 40)" />
        <text x="40" y="45" textAnchor="middle">{value == null ? '–' : `${v.toFixed(0)}%`}</text>
      </svg>
      <figcaption>{label}</figcaption>
    </figure>
  )
}

function Bars({ label, capacity, allocatable, requested, format }: { label: string; capacity: number; allocatable: number; requested: number; format: (v: number) => string }) {
  const max = Math.max(capacity, allocatable, requested, 1)
  const pct = allocatable > 0 ? Math.round((requested / allocatable) * 100) : 0
  return (
    <div className="bars">
      <div className="bars-head"><span>{label}</span><span className="muted">{pct}% of allocatable requested</span></div>
      {[['Capacity', capacity, 'cap'], ['Allocatable', allocatable, 'alloc'], ['Requested', requested, pct >= 90 ? 'req bad' : pct >= 75 ? 'req warn' : 'req']].map(([name, v, cls]) => (
        <div key={name as string} className="bar-row">
          <span className="bar-name">{name}</span>
          <span className="bar-track"><span className={`bar-fill ${cls}`} style={{ width: `${((v as number) / max) * 100}%` }} /></span>
          <span className="bar-value">{format(v as number)}</span>
        </div>
      ))}
    </div>
  )
}

function IncidentLinks({ items }: { items: IncidentSummary[] }) {
  if (items.length === 0) return <p className="panel-note">No open incidents.</p>
  return (
    <ul className="link-list">
      {items.map((i) => (
        <li key={i.id}>
          <a href={`#/incidents/${i.id}`}><span className={`sev ${i.severity}`}>{i.severity}</span><span className="link-title">{i.title}</span></a>
        </li>
      ))}
    </ul>
  )
}

function State({ error, loading }: { error?: string; loading: boolean }) {
  if (error) return <p className="panel-note error" role="alert">Could not load: {error}</p>
  if (loading) return <div className="skeleton block" aria-label="Loading" />
  return null
}

export function NodeDrawer({ name, topology, incidents, range, onSelect, onClose }: {
  name: string; topology: Topology; incidents: IncidentSummary[]; range: Range; onSelect: (s: string) => void; onClose: () => void
}) {
  const state = useLoad<NodeStatus>(() => views.node(name), `node:${name}`)
  const minutes = rangeMinutes[range]
  const n = state.data
  const mine = incidents.filter((i) => i.status !== 'resolved' && i.fingerprint.split('/')[2] === name)
  const workloadIds = new Set(topology.workloads.map((w) => w.id))
  return (
    <Drawer kicker="Server" title={name} onClose={onClose}>
      <State error={state.error} loading={!n && !state.error} />
      {n && (
        <>
          <div className="chips">
            {Object.entries(n.node.conditions).map(([k, v]) => {
              const good = k === 'Ready' ? v === 'True' : v === 'False'
              const text = k === 'Ready' ? (good ? 'Ready' : 'Not ready') : good ? `No ${k.replace('Pressure', ' pressure').toLowerCase()}` : k.replace('Pressure', ' pressure')
              return <span key={k} className={`chip ${good ? 'ok' : 'bad'}`} title={`${k}=${v}`}>{good ? '✓' : '✕'} {text}</span>
            })}
            {n.node.unschedulable && <span className="chip warn">Cordoned</span>}
          </div>
          <div className="gauges">
            <Gauge label="CPU" value={n.usage.cpu_percent} />
            <Gauge label="Memory" value={n.usage.memory_percent} />
            <Gauge label="Disk" value={n.usage.disk_percent} />
          </div>
          <Section title={`Last ${range}`}>
            <div className="sparks">
              <Sparkline label="CPU busy" tone={tone.cpu} q={{ series: 'node_cpu', node: name, minutes }} />
              <Sparkline label="Memory used" tone={tone.memory} q={{ series: 'node_memory', node: name, minutes }} />
              <Sparkline label="Disk used" tone={tone.disk} q={{ series: 'node_disk', node: name, minutes }} />
            </div>
          </Section>
          <Section title="Resources" aside={<span className="muted small">{n.requests_from_metrics ? 'requests: all namespaces' : 'requests: watched namespaces'}</span>}>
            <Bars label="CPU" capacity={n.node.capacity.cpu_millis} allocatable={n.node.allocatable.cpu_millis} requested={n.requested.cpu_millis} format={formatCpu} />
            <Bars label="Memory" capacity={n.node.capacity.memory_bytes} allocatable={n.node.allocatable.memory_bytes} requested={n.requested.memory_bytes} format={formatBytes} />
          </Section>
          <Section title="System">
            <dl className="facts">
              <div><dt>Kubelet</dt><dd>{n.node.kubelet_version || '–'}</dd></div>
              <div><dt>OS</dt><dd>{n.node.os_image || '–'}</dd></div>
              <div><dt>Kernel</dt><dd>{n.node.kernel_version || '–'}</dd></div>
              <div><dt>Taints</dt><dd>{n.node.taints.length ? n.node.taints.map((t) => <code key={t}>{t}</code>) : 'none'}</dd></div>
            </dl>
          </Section>
          <Section title={`Pods (${n.pods.length})`} aside={<span className="muted small">watched namespaces</span>}>
            {n.pods.length === 0 ? <p className="panel-note">No pods from the watched namespaces on this server.</p> : (
              <ul className="pod-list">
                {n.pods.map((p) => {
                  const id = `${p.namespace}/${p.workload}`
                  return (
                    <li key={p.name}>
                      {workloadIds.has(id)
                        ? <button className="link" onClick={() => onSelect(`workload:${id}`)}>{p.name}</button>
                        : <span>{p.name}</span>}
                      <span className={`phase ${p.phase.toLowerCase()}`}>{p.phase}{p.reason ? ` (${p.reason})` : ''}</span>
                      <span className="muted small">{formatCpu(p.requests.cpu_millis)} · {formatBytes(p.requests.memory_bytes)}</span>
                    </li>
                  )
                })}
              </ul>
            )}
          </Section>
          <Section title="Open incidents"><IncidentLinks items={mine} /></Section>
        </>
      )}
    </Drawer>
  )
}

function EdgeRow({ e, other, onSelect }: { e: TopoEdge; other: string; onSelect: (s: string) => void }) {
  const h = edgeHealth(e.error_ratio, e.rps)
  return (
    <li>
      <button className="link edge-row" onClick={() => onSelect(`edge:${e.id}`)}>
        <i className={`lg ${h}`} aria-hidden /> <span>{other}</span> <span className="muted small">{e.kind} · {formatRps(e.rps)} · err {formatPercent(e.error_ratio)}</span>
      </button>
    </li>
  )
}

export function WorkloadDrawer({ id, topology, incidents, range, onSelect, onClose, now }: {
  id: string; topology: Topology; incidents: IncidentSummary[]; range: Range; onSelect: (s: string) => void; onClose: () => void; now: number
}) {
  const w = topology.workloads.find((x) => x.id === id)
  const state = useLoad<WorkloadDetail>(() => views.workload(id), `workload:${id}`, 60_000)
  if (!w) return <Drawer kicker="Workload" title={id} onClose={onClose}><p className="panel-note">This workload is not in the current view.</p></Drawer>
  const minutes = rangeMinutes[range]
  const d = state.data
  const mine = incidents.filter((i) => i.status !== 'resolved' && (
    (w.service && i.service === w.service) || i.fingerprint.split('/')[2] === w.name || i.fingerprint.split('/')[2]?.startsWith(`${w.namespace}/${w.name}-`)))
  const incoming = topology.edges.filter((e) => e.to === id)
  const outgoing = topology.edges.filter((e) => e.from === id)
  const name = (x: string) => x.split('/')[1] ?? x
  return (
    <Drawer kicker={roleLabel[w.role] ?? 'Workload'} title={w.name} onClose={onClose}>
      <div className="chips">
        <span className="chip quiet">{w.namespace}</span>
        <span className="chip quiet">{w.kind}</span>
        <span className={`chip ${w.ready < w.replicas ? 'warn' : 'ok'}`}>{w.ready}/{w.replicas} ready</span>
        {w.primary_node && <button className="chip link-chip" onClick={() => onSelect(`node:${w.primary_node}`)}>on {w.primary_node}</button>}
        {w.service && <span className="chip quiet">service {w.service}</span>}
      </div>
      {w.hpa && (
        <Section title="Autoscaling">
          <div className="hpa">
            <div><span className="big">{w.hpa.current}</span><span className="muted"> current</span></div>
            <div><span className="big">{w.hpa.desired}</span><span className="muted"> desired</span></div>
            <div><span className="big">{w.hpa.min}–{w.hpa.max}</span><span className="muted"> range</span></div>
          </div>
          {w.hpa.override_expires_at && (
            <p className="callout accent">Capacity override active: ceiling raised {w.hpa.original_max != null ? `from ${w.hpa.original_max} ` : ''}to {w.hpa.max}, {remaining(w.hpa.override_expires_at, now)}.</p>
          )}
        </Section>
      )}
      {d && d.slos.length > 0 && (
        <Section title="Service level objectives">
          <div className="slo-list">
            {d.slos.map((s) => <SloRow key={s.slo} s={s} />)}
          </div>
        </Section>
      )}
      <Section title={`Last ${range}`}>
        <div className="sparks">
          {w.service && <Sparkline label="Requests" tone={tone.rps} q={{ series: 'workload_rps', workload: id, minutes }} />}
          {w.service && <Sparkline label="Error ratio" tone={tone.err} q={{ series: 'workload_error_ratio', workload: id, minutes }} />}
          {w.service && <Sparkline label="Latency p95" tone={tone.latency} q={{ series: 'workload_latency_p95', workload: id, minutes }} />}
          <Sparkline label="CPU" tone={tone.cpu} q={{ series: 'workload_cpu', workload: id, minutes }} />
          <Sparkline label="Memory" tone={tone.memory} q={{ series: 'workload_memory', workload: id, minutes }} />
          <Sparkline label="Restarts (15 min)" tone={tone.restarts} q={{ series: 'workload_restarts', workload: id, minutes }} />
        </div>
      </Section>
      <Section title="Connections">
        {incoming.length + outgoing.length === 0 ? <p className="panel-note">No known connections.</p> : (
          <div className="edge-columns">
            <div><h4>Called by</h4>{incoming.length ? <ul className="link-list">{incoming.map((e) => <EdgeRow key={e.id} e={e} other={name(e.from)} onSelect={onSelect} />)}</ul> : <p className="panel-note">none</p>}</div>
            <div><h4>Calls</h4>{outgoing.length ? <ul className="link-list">{outgoing.map((e) => <EdgeRow key={e.id} e={e} other={name(e.to)} onSelect={onSelect} />)}</ul> : <p className="panel-note">none</p>}</div>
          </div>
        )}
      </Section>
      <Section title="Recent deploys">
        <State error={state.error} loading={!d && !state.error} />
        {d && (d.deploys.length === 0 ? <p className="panel-note">No rollouts recorded (StatefulSets have no ReplicaSet history).</p> : (
          <ol className="deploys">
            {d.deploys.map((r) => (
              <li key={r.revision}>
                <span className="rev">rev {r.revision}</span>
                <time title={new Date(r.at).toLocaleString('en-GB')}>{ago(r.at, now)}</time>
                <code>{r.images.map((i) => i.split('/').pop()).join(', ')}</code>
              </li>
            ))}
          </ol>
        ))}
      </Section>
      <Section title="Open incidents"><IncidentLinks items={mine} /></Section>
      {d && d.proposals.length > 0 && (
        <Section title="Pending proposals">
          <ul className="link-list">
            {d.proposals.map((p) => <li key={p.id}><a href={`#/incidents/${p.incident_id}`}><code>{p.action_id}</code> <span className="muted small">{Object.entries(p.parameters).map(([k, v]) => `${k}=${v}`).join(', ')}</span></a></li>)}
          </ul>
        </Section>
      )}
    </Drawer>
  )
}

export function SloRow({ s }: { s: { slo: string; service: string; objective: number; budget_remaining: number | null; burn1h: number | null } }) {
  const b = s.budget_remaining
  const t = b == null ? 'unknown' : b < 0.1 ? 'bad' : b < 0.5 ? 'warn' : 'ok'
  return (
    <div className={`slo ${t}`}>
      <div className="slo-head"><strong>{s.slo}</strong><span className="muted small">objective {(s.objective * 100).toFixed(1)}%</span></div>
      <div className="bar-track"><span className="bar-fill" style={{ width: `${Math.max(0, Math.min(1, b ?? 0)) * 100}%` }} /></div>
      <div className="slo-foot">
        <span>{b == null ? 'no traffic data in 30 d' : b < 0 ? 'budget exhausted' : `${(b * 100).toFixed(0)}% budget left (30 d)`}</span>
        <span className="muted">burn 1 h {s.burn1h == null ? '–' : `${s.burn1h.toFixed(1)}x`}</span>
      </div>
    </div>
  )
}

function ago(iso: string, now: number) {
  const m = Math.round((now - Date.parse(iso)) / 60_000)
  if (m < 60) return `${m} min ago`
  if (m < 1440) return `${Math.round(m / 60)} h ago`
  return `${Math.round(m / 1440)} d ago`
}

export function EdgeDrawer({ id, topology, range, onSelect, onClose }: { id: string; topology: Topology; range: Range; onSelect: (s: string) => void; onClose: () => void }) {
  const e = topology.edges.find((x) => x.id === id)
  if (!e) return <Drawer kicker="Connection" title={id} onClose={onClose}><p className="panel-note">This connection is not in the current view.</p></Drawer>
  const minutes = rangeMinutes[range]
  const name = (x: string) => x.split('/')[1] ?? x
  const measured = e.metric_source !== 'config'
  const q = (series: string) => ({ series, client: e.client, server: e.server, source: e.metric_source, minutes })
  const h = edgeHealth(e.error_ratio, e.rps)
  return (
    <Drawer kicker={`${e.kind} connection`} title={`${name(e.from)} → ${name(e.to)}`} onClose={onClose}>
      <div className="edge-ends">
        <button className="chip link-chip" onClick={() => onSelect(`workload:${e.from}`)}>{name(e.from)}</button>
        <ArrowRight size={16} aria-hidden />
        <button className="chip link-chip" onClick={() => onSelect(`workload:${e.to}`)}>{name(e.to)}</button>
      </div>
      <div className="kpis three">
        <div className="kpi-mini"><span>Requests</span><strong>{formatRps(e.rps)}</strong></div>
        <div className={`kpi-mini ${h}`}><span>Errors</span><strong>{formatPercent(e.error_ratio)}</strong></div>
        <div className="kpi-mini"><span>p95</span><strong>{formatMs(e.p95_ms)}</strong></div>
      </div>
      <p className="muted small">Sources: {e.sources.map((s) => s.replaceAll('_', ' ')).join(', ')}{measured ? ` · charts from ${e.metric_source.replaceAll('_', ' ')} (${e.client} → ${e.server})` : ''}</p>
      {measured ? (
        <Section title={`Last ${range}`}>
          <div className="sparks">
            <Sparkline label="Requests" tone={tone.rps} q={q('edge_rps')} />
            <Sparkline label="Error ratio" tone={tone.err} q={q('edge_error_ratio')} />
            <Sparkline label="Latency p95" tone={tone.latency} q={q('edge_p95')} />
          </div>
        </Section>
      ) : <p className="callout">This connection comes from configuration only; no traces or client metrics describe it yet.</p>}
    </Drawer>
  )
}
