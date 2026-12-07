export type Severity = 'info' | 'warning' | 'critical'
export type IncidentStatus = 'open' | 'acknowledged' | 'resolved'
export type Range = '15m' | '1h' | '6h' | '24h'

export type Filters = {
  namespace: string
  severities: Severity[]
  statuses: IncidentStatus[]
  kind: string
  service: string
  range: Range
  q: string
}

export const ranges: Range[] = ['15m', '1h', '6h', '24h']
export const severities: Severity[] = ['critical', 'warning', 'info']
export const statuses: IncidentStatus[] = ['open', 'acknowledged', 'resolved']
export const rangeMinutes: Record<Range, number> = { '15m': 15, '1h': 60, '6h': 360, '24h': 1440 }

export const defaultFilters: Filters = { namespace: '', severities: [], statuses: [], kind: '', service: '', range: '1h', q: '' }

export type Route = { path: string; filters: Filters; selection: string | null }

function list<T extends string>(value: string | null, allowed: readonly T[]): T[] {
  if (!value) return []
  const picked = value.split(',').map((v) => v.trim()).filter((v): v is T => (allowed as readonly string[]).includes(v))
  return allowed.filter((a) => picked.includes(a))
}

export function parseRoute(hash: string): Route {
  const raw = hash.startsWith('#') ? hash.slice(1) : hash
  const at = raw.indexOf('?')
  const path = (at >= 0 ? raw.slice(0, at) : raw) || '/'
  const params = new URLSearchParams(at >= 0 ? raw.slice(at + 1) : '')
  const range = params.get('range')
  return {
    path,
    selection: params.get('sel') || null,
    filters: {
      namespace: params.get('ns')?.trim() ?? '',
      severities: list(params.get('sev'), severities),
      statuses: list(params.get('status'), statuses),
      kind: params.get('kind')?.trim() ?? '',
      service: params.get('svc')?.trim() ?? '',
      range: ranges.includes(range as Range) ? (range as Range) : defaultFilters.range,
      q: params.get('q') ?? '',
    },
  }
}

export function formatRoute(route: Route): string {
  const f = route.filters
  const params = new URLSearchParams()
  if (f.namespace) params.set('ns', f.namespace)
  if (f.severities.length) params.set('sev', f.severities.join(','))
  if (f.statuses.length) params.set('status', f.statuses.join(','))
  if (f.kind) params.set('kind', f.kind)
  if (f.service) params.set('svc', f.service)
  if (f.range !== defaultFilters.range) params.set('range', f.range)
  if (f.q) params.set('q', f.q)
  if (route.selection) params.set('sel', route.selection)
  const query = params.toString()
  return `#${route.path}${query ? `?${query}` : ''}`
}

export function isFiltered(f: Filters): boolean {
  return !!(f.namespace || f.severities.length || f.statuses.length || f.kind || f.service || f.q)
}

export function kindOf(fingerprint: string): string {
  return fingerprint.split('/')[1] ?? ''
}

export function kindGroup(kind: string): string {
  const colon = kind.indexOf(':')
  return colon >= 0 ? kind.slice(0, colon) : kind
}

export type IncidentLike = { fingerprint: string; service: string; title: string; severity: Severity; status: IncidentStatus; last_seen_at: string }

export function matchesIncident(i: IncidentLike, f: Filters, now: number, serviceNamespaces: Record<string, string> = {}): boolean {
  if (f.severities.length && !f.severities.includes(i.severity)) return false
  if (f.statuses.length && !f.statuses.includes(i.status)) return false
  if (f.kind && kindGroup(kindOf(i.fingerprint)) !== f.kind && kindOf(i.fingerprint) !== f.kind) return false
  if (f.service && i.service !== f.service) return false
  if (f.namespace && serviceNamespaces[i.service] !== f.namespace) return false
  if (i.status === 'resolved' && now - new Date(i.last_seen_at).getTime() > rangeMinutes[f.range] * 60_000) return false
  if (f.q) {
    const q = f.q.toLowerCase()
    if (!i.title.toLowerCase().includes(q) && !i.fingerprint.toLowerCase().includes(q)) return false
  }
  return true
}

export type ItemLike = { name: string; namespace?: string; service?: string | null; severity: Severity | null; incident_kinds: string[] }

export function matchesItem(item: ItemLike, f: Filters): boolean {
  if (f.namespace && item.namespace !== undefined && item.namespace !== f.namespace) return false
  if (f.severities.length && (!item.severity || !f.severities.includes(item.severity))) return false
  if (f.kind && !item.incident_kinds.some((k) => k === f.kind || kindGroup(k) === f.kind)) return false
  if (f.service && item.service !== f.service) return false
  if (f.q && !`${item.namespace ?? ''}/${item.name} ${item.service ?? ''}`.toLowerCase().includes(f.q.toLowerCase())) return false
  return true
}
