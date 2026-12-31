export type Severity = 'info' | 'warning' | 'critical'
export type Status = 'open' | 'acknowledged' | 'resolved'

export type IncidentSummary = {
  id: string; fingerprint: string; service: string; title: string; severity: Severity; status: Status
  opened_at: string; last_seen_at: string; resolved_at: string | null
}
export type Evidence = { label: string; value: string; query: string | null }
export type TimelineEntry = { kind: string; detail: string; at: string }
export type Diagnosis = {
  id: string; status: 'completed' | 'escalated' | 'failed'; mode: 'off' | 'shadow' | 'visible'; model: string; prompt_version: string
  summary: string; root_cause: string; confidence: 'low' | 'medium' | 'high'
  evidence: { statement: string; sources: string[] }[]
  alternatives: { hypothesis: string; why: string }[]
  options: { action_id: string; parameters: Record<string, string>; rationale: string }[]
  notes: string[]; tool_calls: number; input_tokens: number; output_tokens: number; created_at: string
  cached_input_tokens: number
  trace: { call_id: string; tool: string; arguments: Record<string, string>; output: string; is_error: boolean }[] | null
}
export type IncidentDetail = {
  summary: IncidentSummary; evidence: Evidence[]; acknowledged_by: string | null; acknowledged_at: string | null
  resolution: string | null; timeline: TimelineEntry[]; diagnoses: Diagnosis[]
}
export type Risk = 'none' | 'low' | 'medium' | 'high'
export type Proposal = {
  id: string; incident_id: string; diagnosis_id: string | null; action_id: string; parameters: Record<string, string>; risk: Risk
  hash: string; required_approvals: number; status: 'pending' | 'approved' | 'rejected' | 'expired'; created_by: string; created_at: string
  expires_at: string; closed_by: string | null; close_reason: string | null; closed_at: string | null
  approvals: { by: string; hash: string; at: string }[]; blocked: string | null; execution: Execution | null
}
export type Execution = {
  status: 'held' | 'created' | 'applied' | 'expired' | 'rejected' | 'failed' | 'unsupported'; message: string | null
  target: string | null; override_ref: string | null; pull_request_url: string | null; expires_at: string | null; updated_at: string
  verification: Verification | null
}
export type Verification = {
  status: 'verifying' | 'verified' | 'not_improved' | 'worse' | 'inconclusive'; started_at: string; ends_at: string
  detail: string | null; decided_at: string | null; follow_up_proposal_id: string | null
}
export type CatalogAction = { id: string; description: string; risk: Risk; rollback: string; parameters: string[] }
export type KillSwitch = { execution_enabled: boolean; changed_by: string | null; changed_at: string | null; reason: string | null }
export type AuditEntry = {
  id: number; at: string; actor: string; action: string; target_type: string; target_id: string; proposal_hash: string | null
  reason: string | null; details: Record<string, string>
}
export type Me = { name: string; named_account: boolean }

export class ApiError extends Error {
  constructor(public status: number, message: string) {
    super(message)
  }
}

async function call<T>(method: string, path: string, body?: unknown): Promise<T> {
  const res = await fetch(`/api${path}`, {
    method,
    headers: body === undefined ? undefined : { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
    credentials: 'same-origin',
  })
  if (res.status === 204) return undefined as T
  const data = await res.json().catch(() => null)
  if (!res.ok) throw new ApiError(res.status, data?.error ?? 'Something went wrong')
  return data as T
}

export const api = {
  me: () => call<Me>('GET', '/me'),
  login: (name: string, password: string) => call<Me>('POST', '/auth/login', { name, password }),
  logout: () => call<void>('POST', '/auth/logout'),
  incidents: (status: string) => call<{ incidents: IncidentSummary[] }>('GET', `/incidents${status ? `?status=${status}` : ''}`),
  incident: (id: string) => call<IncidentDetail>('GET', `/incidents/${id}`),
  acknowledge: (id: string) => call<void>('POST', `/incidents/${id}/acknowledge`),
  resolve: (id: string) => call<void>('POST', `/incidents/${id}/resolve`),
  actions: () => call<{ actions: CatalogAction[] }>('GET', '/actions'),
  proposals: (incidentId: string) => call<{ proposals: Proposal[]; named_accounts: boolean }>('GET', `/incidents/${incidentId}/proposals`),
  propose: (incidentId: string, body: { diagnosis_id: string | null; action_id: string; parameters: Record<string, string> }) =>
    call<Proposal>('POST', `/incidents/${incidentId}/proposals`, body),
  approve: (id: string, hash: string) => call<Proposal>('POST', `/proposals/${id}/approve`, { hash }),
  reject: (id: string, hash: string, reason: string) => call<Proposal>('POST', `/proposals/${id}/reject`, { hash, reason }),
  killSwitch: () => call<KillSwitch>('GET', '/settings/kill-switch'),
  setKillSwitch: (execution_enabled: boolean, reason: string) => call<KillSwitch>('POST', '/settings/kill-switch', { execution_enabled, reason }),
  audit: (page: number) => call<{ entries: AuditEntry[]; page: number; page_size: number }>('GET', `/audit?page=${page}&page_size=50`),
}

export type NodeUsage = { cpu_percent: number | null; memory_percent: number | null; disk_percent: number | null }
export type HpaBadge = { min: number; max: number; current: number; desired: number; original_max: number | null; override_expires_at: string | null }
export type PodSpot = { name: string; node: string | null; phase: string; reason: string | null }
export type TopoNode = {
  name: string; ready: boolean; pressures: string[]; usage: NodeUsage; incidents: number; severity: Severity | null; incident_kinds: string[]
}
export type TopoWorkload = {
  id: string; namespace: string; name: string; kind: string; role: string; replicas: number; ready: number; hpa: HpaBadge | null
  service: string | null; pods: PodSpot[]; primary_node: string | null; incidents: number; severity: Severity | null; incident_kinds: string[]
}
export type TopoEdge = {
  id: string; from: string; to: string; kind: string; sources: string[]; rps: number | null; error_ratio: number | null; p95_ms: number | null
  client: string; server: string; metric_source: string
}
export type Topology = { at: string; namespaces: string[]; nodes: TopoNode[]; workloads: TopoWorkload[]; edges: TopoEdge[]; warnings: string[] }
export type SloStatus = { service: string; slo: string; objective: number; budget_remaining: number | null; burn1h: number | null }
export type Overview = {
  incidents: { critical: number; warning: number; info: number; acknowledged: number }; slos: SloStatus[]
  nodes_ready: number | null; nodes_total: number | null; pending_approvals: number; kill_switch: KillSwitch
}
export type Resources = { cpu_millis: number; memory_bytes: number }
export type PodPlacement = { namespace: string; name: string; workload: string; node: string | null; phase: string; requests: Resources; reason: string | null }
export type NodeStatus = {
  node: {
    name: string; conditions: Record<string, string>; capacity: Resources; allocatable: Resources; kubelet_version: string; os_image: string
    kernel_version: string; taints: string[]; unschedulable: boolean
  }
  requested: Resources; requests_from_metrics: boolean; usage: NodeUsage; pods: PodPlacement[]
}
export type DeployMark = { workload: string; revision: number; at: string; images: string[]; change_cause: string | null }
export type WorkloadDetail = {
  id: string; service: string | null; slos: SloStatus[]; deploys: DeployMark[]
  proposals: { id: string; incident_id: string; action_id: string; status: string; created_at: string; parameters: Record<string, string> }[]
}
export type MetricSeries = { labels: Record<string, string>; points: { at: string; value: number }[] }
export type MetricRange = { series: string; unit: string; start: string; end: string; step_seconds: number; data: MetricSeries[] }
export type IncidentChart = { title: string; unit: string | null; start: string; end: string; step_seconds: number; series: MetricSeries[]; deploys: DeployMark[] }
export type RangeQuery = { series: string; minutes: number; node?: string; workload?: string; client?: string; server?: string; source?: string }

export const views = {
  overview: () => call<Overview>('GET', '/overview'),
  topology: (namespace: string) => call<Topology>('GET', `/topology${namespace ? `?namespace=${encodeURIComponent(namespace)}` : ''}`),
  node: (name: string) => call<NodeStatus>('GET', `/nodes/${encodeURIComponent(name)}`),
  workload: (id: string) => call<WorkloadDetail>('GET', `/workloads/${id.split('/').map(encodeURIComponent).join('/')}`),
  chart: (id: string) => call<IncidentChart>('GET', `/incidents/${id}/chart`),
  range: (q: RangeQuery) => {
    const params = new URLSearchParams()
    for (const [k, v] of Object.entries(q)) if (v !== undefined && v !== '') params.set(k, String(v))
    return call<MetricRange>('GET', `/metrics/range?${params}`)
  },
}
