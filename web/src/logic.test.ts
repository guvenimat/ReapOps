import { describe, expect, it } from 'vitest'
import { defaultFilters, formatRoute, matchesIncident, matchesItem, parseRoute, type Filters } from './filters'
import { edgeHealth, edgeWidth, flowSeconds, formatRps, remaining } from './scales'

describe('filters and the URL', () => {
  it('round-trips every filter and the selection', () => {
    const route = {
      path: '/',
      selection: 'workload:reapseek/api',
      filters: { namespace: 'reapseek', severities: ['critical', 'warning'], statuses: ['open'], kind: 'slo_burn', service: 'reapseek-api', range: '6h', q: 'disk 90%' } as Filters,
    }
    const hash = formatRoute(route)
    expect(hash).toBe('#/?ns=reapseek&sev=critical%2Cwarning&status=open&kind=slo_burn&svc=reapseek-api&range=6h&q=disk+90%25&sel=workload%3Areapseek%2Fapi')
    expect(parseRoute(hash)).toEqual(route)
  })

  it('drops unknown values and keeps a canonical order', () => {
    const route = parseRoute('#/incidents?sev=info,bogus,critical&status=gone&range=99h')
    expect(route.path).toBe('/incidents')
    expect(route.filters.severities).toEqual(['critical', 'info'])
    expect(route.filters.statuses).toEqual([])
    expect(route.filters.range).toBe('1h')
    expect(formatRoute({ path: '/incidents', selection: null, filters: defaultFilters })).toBe('#/incidents')
  })

  it('treats an empty hash as the overview', () => {
    expect(parseRoute('')).toEqual({ path: '/', selection: null, filters: defaultFilters })
  })

  it('matches incidents by severity, kind group, namespace, text and range', () => {
    const now = Date.parse('2026-12-07T12:00:00Z')
    const incident = { fingerprint: 'reapseek-api/slo_burn:availability/availability', service: 'reapseek-api', title: 'Availability SLO burning', severity: 'critical' as const, status: 'open' as const, last_seen_at: '2026-12-07T11:59:00Z' }
    const f = (over: Partial<Filters>) => ({ ...defaultFilters, ...over })
    expect(matchesIncident(incident, f({ severities: ['critical'], kind: 'slo_burn', q: 'availability' }), now)).toBe(true)
    expect(matchesIncident(incident, f({ kind: 'slo_burn:availability' }), now)).toBe(true)
    expect(matchesIncident(incident, f({ kind: 'threshold' }), now)).toBe(false)
    expect(matchesIncident(incident, f({ namespace: 'reapseek' }), now, { 'reapseek-api': 'reapseek' })).toBe(true)
    expect(matchesIncident(incident, f({ namespace: 'other' }), now, { 'reapseek-api': 'reapseek' })).toBe(false)
    const old = { ...incident, status: 'resolved' as const, last_seen_at: '2026-12-07T09:00:00Z' }
    expect(matchesIncident(old, f({}), now)).toBe(false)
    expect(matchesIncident(old, f({ range: '6h' }), now)).toBe(true)
  })

  it('matches map items so that the rest can be dimmed', () => {
    const api = { name: 'api', namespace: 'reapseek', service: 'reapseek-api', severity: 'warning' as const, incident_kinds: ['threshold:pod-memory-near-limit'] }
    expect(matchesItem(api, { ...defaultFilters, kind: 'threshold' })).toBe(true)
    expect(matchesItem(api, { ...defaultFilters, severities: ['critical'] })).toBe(false)
    expect(matchesItem(api, { ...defaultFilters, q: 'REAPSEEK-API' })).toBe(true)
    expect(matchesItem({ ...api, severity: null, incident_kinds: [] }, { ...defaultFilters, severities: ['warning'] })).toBe(false)
  })
})

describe('edge scales', () => {
  it('colours by error ratio and marks edges without metrics as unknown', () => {
    expect(edgeHealth(0, 2)).toBe('ok')
    expect(edgeHealth(0.0099, 2)).toBe('ok')
    expect(edgeHealth(0.01, 2)).toBe('warn')
    expect(edgeHealth(0.05, 2)).toBe('bad')
    expect(edgeHealth(null, 2)).toBe('ok')
    expect(edgeHealth(0.5, null)).toBe('unknown')
  })

  it('grows thickness logarithmically with rps and caps it', () => {
    expect(edgeWidth(null)).toBe(1.5)
    expect(edgeWidth(0)).toBe(1.5)
    expect(edgeWidth(0.1)).toBeCloseTo(2.6, 1)
    expect(edgeWidth(1)).toBeGreaterThan(edgeWidth(0.1))
    expect(edgeWidth(100)).toBeGreaterThan(edgeWidth(1))
    expect(edgeWidth(1e9)).toBe(10)
  })

  it('animates faster with more traffic and not at all without it', () => {
    expect(flowSeconds(0)).toBe(0)
    expect(flowSeconds(null)).toBe(0)
    expect(flowSeconds(1000)).toBeLessThan(flowSeconds(0.5))
    expect(flowSeconds(1e9)).toBe(0.6)
  })

  it('formats rates and remaining time', () => {
    expect(formatRps(0.02)).toBe('1.2/min')
    expect(formatRps(2.2216)).toBe('2.22/s')
    expect(formatRps(null)).toBe('no data')
    const now = Date.parse('2026-12-07T12:00:00Z')
    expect(remaining('2026-12-07T12:38:00Z', now)).toBe('38m left')
    expect(remaining('2026-12-07T14:05:00Z', now)).toBe('2h 5m left')
    expect(remaining('2026-12-07T11:00:00Z', now)).toBe('expiring')
  })
})
