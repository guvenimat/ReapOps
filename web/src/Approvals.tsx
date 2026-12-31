import { useCallback, useEffect, useState, type FormEvent } from 'react'
import { api, ApiError, type AuditEntry, type CatalogAction, type KillSwitch, type Proposal, type Verification } from './api'

export type Draft = { diagnosis_id: string | null; action_id: string; parameters: Record<string, string> }

const time = (iso: string) => new Date(iso).toLocaleString('en-GB', { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', second: '2-digit' })
const message = (err: unknown, fallback: string) => (err instanceof ApiError ? err.message : fallback)

function useNow(ms: number) {
  const [now, setNow] = useState(Date.now())
  useEffect(() => {
    const t = setInterval(() => setNow(Date.now()), ms)
    return () => clearInterval(t)
  }, [ms])
  return now
}

function countdown(iso: string, now: number) {
  const s = Math.round((new Date(iso).getTime() - now) / 1000)
  if (s <= 0) return 'expired'
  const h = Math.floor(s / 3600)
  const m = Math.floor((s % 3600) / 60)
  const r = s % 60
  return h > 0 ? `${h}h ${m}m left` : `${m}m ${String(r).padStart(2, '0')}s left`
}

export function KillSwitchControl() {
  const [state, setState] = useState<KillSwitch>()
  const [error, setError] = useState<string>()
  const load = useCallback(() => api.killSwitch().then(setState).catch(() => undefined), [])
  useEffect(() => {
    load()
    const t = setInterval(load, 15000)
    return () => clearInterval(t)
  }, [load])
  if (!state) return null
  async function toggle() {
    const enable = !state!.execution_enabled
    const reason = prompt(enable ? 'Why is execution being allowed again?' : 'Why stop all execution?')
    if (!reason?.trim()) return
    setError(undefined)
    try {
      setState(await api.setKillSwitch(enable, reason.trim()))
    } catch (err) {
      setError(message(err, 'Could not change the kill switch'))
    }
  }
  const title = state.changed_by ? `Changed by ${state.changed_by} ${state.changed_at ? time(state.changed_at) : ''}: ${state.reason ?? ''}` : 'Default setting'
  return (
    <div className="kill-switch" title={error ?? title}>
      <span className={`status ${state.execution_enabled ? 'resolved' : 'engaged'}`} data-testid="kill-switch-state">
        {state.execution_enabled ? 'Execution allowed' : 'Kill switch on'}
      </span>
      <button className="ghost small" onClick={toggle} data-testid="kill-switch-toggle">
        {state.execution_enabled ? 'Stop execution' : 'Allow execution'}
      </button>
      {error && <span className="error small">{error}</span>}
    </div>
  )
}

export function Proposals({ incidentId, active, draft, setDraft }: { incidentId: string; active: boolean; draft: Draft | null; setDraft: (d: Draft | null) => void }) {
  const [items, setItems] = useState<Proposal[]>()
  const [named, setNamed] = useState(false)
  const [actions, setActions] = useState<CatalogAction[]>([])
  const load = useCallback(() => api.proposals(incidentId).then((r) => { setItems(r.proposals); setNamed(r.named_accounts) }).catch(() => setItems([])), [incidentId])
  useEffect(() => {
    load()
    const t = setInterval(load, 15000)
    return () => clearInterval(t)
  }, [load])
  useEffect(() => {
    api.actions().then((r) => setActions(r.actions)).catch(() => setActions([]))
  }, [])
  return (
    <section className="card proposals" data-testid="proposals">
      <div className="row">
        <h3>Proposals</h3>
        {!named && <span className="muted small">Shared console login: proposals that need more than one approval cannot be approved.</span>}
        {active && !draft && actions.length > 0 && (
          <button className="ghost small" onClick={() => setDraft({ diagnosis_id: null, action_id: actions[0].id, parameters: {} })}>Propose an action</button>
        )}
      </div>
      {draft && <ProposeForm key={JSON.stringify(draft)} incidentId={incidentId} draft={draft} actions={actions} onDone={() => { setDraft(null); load() }} onCancel={() => setDraft(null)} />}
      {items === undefined ? <p className="muted small">Loading…</p> : items.length === 0 ? (
        <p className="muted small">No proposals. Nothing is changed without one; approved capacity raises are executed, and approved resource and rate limit changes become a pull request for you to merge. An approved code fix is written by the agent and becomes a pull request only after CI passes.</p>
      ) : items.map((p) => <ProposalCard key={p.id} p={p} onChange={load}
        onEnd={active && !draft ? (override) => setDraft({ diagnosis_id: null, action_id: 'end_capacity_override', parameters: { override } }) : undefined} />)}
    </section>
  )
}

function ProposeForm({ incidentId, draft, actions, onDone, onCancel }: { incidentId: string; draft: Draft; actions: CatalogAction[]; onDone: () => void; onCancel: () => void }) {
  const [actionId, setActionId] = useState(draft.action_id)
  const [values, setValues] = useState<Record<string, string>>(draft.parameters)
  const [error, setError] = useState<string>()
  const action = actions.find((a) => a.id === actionId)
  const keys = action ? [...action.parameters, ...Object.keys(values).filter((k) => !action.parameters.includes(k) && (k === 'commit_sha' || k === 'image_digest'))] : []
  async function submit(e: FormEvent) {
    e.preventDefault()
    setError(undefined)
    const parameters = Object.fromEntries(keys.map((k) => [k, values[k] ?? '']))
    try {
      await api.propose(incidentId, { diagnosis_id: draft.diagnosis_id, action_id: actionId, parameters })
      onDone()
    } catch (err) {
      setError(message(err, 'Could not create the proposal'))
    }
  }
  return (
    <form className="propose" onSubmit={submit} data-testid="propose-form">
      <label>Action
        <select value={actionId} onChange={(e) => setActionId(e.target.value)}>
          {actions.map((a) => <option key={a.id} value={a.id}>{a.id} ({a.risk} risk)</option>)}
        </select>
      </label>
      {action && <p className="muted small">{action.description} Rollback: {action.rollback}.</p>}
      {keys.map((k) => (
        <label key={k}>{k}<input value={values[k] ?? ''} onChange={(e) => setValues({ ...values, [k]: e.target.value })} required /></label>
      ))}
      {error && <p className="error small" role="alert">{error}</p>}
      <div className="actions">
        <button className="primary" type="submit">Create proposal</button>
        <button className="ghost" type="button" onClick={onCancel}>Cancel</button>
      </div>
    </form>
  )
}

const executionClass: Record<string, string> = {
  held: 'pending', created: 'pending', applied: 'resolved', expired: 'expired', rejected: 'rejected', failed: 'engaged', unsupported: 'expired',
}

const verificationClass: Record<Verification['status'], string> = {
  verifying: 'pending', verified: 'resolved', not_improved: 'engaged', worse: 'engaged', inconclusive: 'expired',
}

export function verificationProgress(v: Verification, now: number) {
  const start = Date.parse(v.started_at)
  const total = Date.parse(v.ends_at) - start
  return total <= 0 ? 100 : Math.round(Math.min(1, Math.max(0, (now - start) / total)) * 100)
}

function VerificationRow({ v, now }: { v: Verification; now: number }) {
  const progress = verificationProgress(v, now)
  return (
    <div className="small verification" data-testid="verification">
      <span className={`status ${verificationClass[v.status]}`}>{v.status.replace('_', ' ')}</span>
      {v.detail && <span className="muted"> {v.detail}</span>}
      {v.status === 'verifying' && (
        <div className="meter-track" role="progressbar" aria-label="Verification progress" aria-valuenow={progress} aria-valuemin={0} aria-valuemax={100}>
          <span style={{ width: `${progress}%` }} />
        </div>
      )}
      {v.follow_up_proposal_id && <p className="muted">A proposal to end the override is on this incident.</p>}
    </div>
  )
}

function ProposalCard({ p, onChange, onEnd }: { p: Proposal; onChange: () => void; onEnd?: (override: string) => void }) {
  const now = useNow(1000)
  const [error, setError] = useState<string>()
  async function decide(run: () => Promise<Proposal>) {
    setError(undefined)
    try {
      await run()
      onChange()
    } catch (err) {
      setError(message(err, 'The decision failed'))
      onChange()
    }
  }
  function reject() {
    const reason = prompt('Why reject this proposal?')
    if (reason?.trim()) decide(() => api.reject(p.id, p.hash, reason.trim()))
  }
  return (
    <div className={`proposal ${p.status}`} data-testid="proposal">
      <div className="row">
        <code className="action">{p.action_id}</code>
        <span className={`status ${p.status === 'approved' ? 'resolved' : p.status}`}>{p.status}</span>
        <span className={`risk ${p.risk}`}>{p.risk} risk</span>
        <span className="muted small">{p.approvals.length}/{p.required_approvals} approvals</span>
        {p.status === 'pending' && <span className="muted small">{countdown(p.expires_at, now)}</span>}
        <span className="muted small" title={p.hash}>hash {p.hash.slice(0, 12)}</span>
      </div>
      <ul className="params">{Object.entries(p.parameters).map(([k, v]) => <li key={k}><code>{k}</code> {v}</li>)}</ul>
      <p className="muted small">
        Proposed by {p.created_by} {time(p.created_at)}
        {p.approvals.map((a) => ` · approved by ${a.by} ${time(a.at)}`).join('')}
        {p.closed_at && p.status !== 'approved' ? ` · ${p.status}${p.closed_by ? ` by ${p.closed_by}` : ''}: ${p.close_reason ?? ''}` : ''}
      </p>
      {p.blocked && <p className="error small">{p.blocked}</p>}
      {p.execution && (
        <p className="small execution" data-testid="execution">
          <span className={`status ${executionClass[p.execution.status]}`}>execution {p.execution.status}</span>
          {p.execution.status === 'applied' && p.execution.expires_at && <span className="muted"> until {time(p.execution.expires_at)} ({countdown(p.execution.expires_at, now)})</span>}
          {p.execution.message && <span className="muted"> · {p.execution.message}</span>}
          {p.execution.pull_request_url?.startsWith('https://') && <> · <a href={p.execution.pull_request_url} target="_blank" rel="noreferrer">View pull request</a></>}
        </p>
      )}
      {p.execution?.verification && <VerificationRow v={p.execution.verification} now={now} />}
      {onEnd && p.execution?.status === 'applied' && p.execution.override_ref && (
        <div className="actions"><button className="ghost small" onClick={() => onEnd(p.execution!.override_ref!)}>Propose ending it early</button></div>
      )}
      {p.status === 'pending' && (
        <div className="actions">
          <button className="primary" onClick={() => decide(() => api.approve(p.id, p.hash))} disabled={!!p.blocked} data-testid="approve">Approve</button>
          <button className="ghost" onClick={reject} data-testid="reject">Reject</button>
        </div>
      )}
      {error && <p className="error small" role="alert">{error}</p>}
    </div>
  )
}

export function AuditPage() {
  const [page, setPage] = useState(0)
  const [entries, setEntries] = useState<AuditEntry[]>()
  useEffect(() => {
    api.audit(page).then((r) => setEntries(r.entries)).catch(() => setEntries([]))
  }, [page])
  return (
    <>
      <div className="toolbar">
        <h2>Audit log</h2>
        <div className="actions">
          <button className="ghost" disabled={page === 0} onClick={() => setPage(page - 1)}>Newer</button>
          <button className="ghost" disabled={(entries?.length ?? 0) < 50} onClick={() => setPage(page + 1)}>Older</button>
        </div>
      </div>
      {entries === undefined ? <p className="muted">Loading…</p> : entries.length === 0 ? (
        <div className="empty card"><span className="muted">No audit entries.</span></div>
      ) : (
        <table className="card audit" data-testid="audit">
          <thead><tr><th>When</th><th>Who</th><th>Action</th><th>Target</th><th>Reason</th><th>Details</th></tr></thead>
          <tbody>
            {entries.map((e) => (
              <tr key={e.id}>
                <td>{time(e.at)}</td>
                <td>{e.actor}</td>
                <td><code>{e.action}</code></td>
                <td>{e.target_type} <code title={e.target_id}>{/^[0-9a-f-]{36}$/.test(e.target_id) ? `…${e.target_id.slice(-8)}` : e.target_id}</code>{e.proposal_hash && <code title={e.proposal_hash}> #{e.proposal_hash.slice(0, 12)}</code>}</td>
                <td>{e.reason}</td>
                <td className="muted small">{Object.entries(e.details).map(([k, v]) => `${k}=${v}`).join(', ')}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </>
  )
}
