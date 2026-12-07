import { memo, useEffect, useMemo, useRef, useState } from 'react'
import {
  BaseEdge, Background, BackgroundVariant, Controls, EdgeLabelRenderer, Handle, MarkerType, Position, ReactFlow, getBezierPath, useReactFlow,
  type Edge, type EdgeProps, type Node, type NodeProps,
} from '@xyflow/react'
import '@xyflow/react/dist/style.css'
import { Activity, AlertTriangle, Box, Database, Globe, Inbox, Mail, Search, Server, Zap } from 'lucide-react'
import type { Topology, TopoEdge, TopoNode, TopoWorkload } from './api'
import { matchesItem, type Filters } from './filters'
import { card, layout } from './layout'
import { roleLabel } from './roles'
import { edgeHealth, edgeWidth, flowSeconds, formatMs, formatPercent, formatRps, remaining } from './scales'

type Select = (selection: string) => void

type ServerData = { node: TopoNode | null; dim: boolean; selected: boolean; onSelect: Select; width: number; height: number }
type WorkloadData = { w: TopoWorkload; dim: boolean; selected: boolean; onSelect: Select; now: number }
type TrafficData = { e: TopoEdge; dim: boolean; hovered: boolean; selected: boolean }

const roleIcon: Record<string, typeof Box> = {
  database: Database, cache: Zap, search: Search, queue: Inbox, telemetry: Activity, mail: Mail, web: Globe, service: Box,
}


function Meter({ label, value }: { label: string; value: number | null }) {
  const tone = value == null ? 'unknown' : value >= 90 ? 'bad' : value >= 75 ? 'warn' : 'ok'
  return (
    <span className={`meter ${tone}`} title={`${label} ${value == null ? 'no data' : `${value.toFixed(0)}%`}`}>
      <span className="meter-label">{label}</span>
      <span className="meter-track"><span style={{ width: `${Math.min(100, value ?? 0)}%` }} /></span>
      <span className="meter-value">{value == null ? '–' : `${value.toFixed(0)}%`}</span>
    </span>
  )
}

const ServerNode = memo(function ServerNode({ data }: NodeProps<Node<ServerData>>) {
  const n = data.node
  const pulse = n?.severity ? `pulse-${n.severity}` : ''
  return (
    <div className={`server-frame ${data.dim ? 'dim' : ''} ${data.selected ? 'selected' : ''} ${pulse}`} style={{ width: data.width, height: data.height }}>
      {n ? (
        <button className="server-head" onClick={() => data.onSelect(`node:${n.name}`)} aria-label={`Server ${n.name}${n.ready ? '' : ', not ready'}`}>
          <span className="server-title">
            <Server size={16} aria-hidden />
            <strong>{n.name}</strong>
            <span className={`chip ${n.ready ? 'ok' : 'bad'}`}>{n.ready ? 'Ready' : 'Not ready'}</span>
            {n.pressures.map((p) => <span key={p} className="chip bad">{p}</span>)}
            {n.incidents > 0 && <span className={`chip sev-${n.severity}`}><AlertTriangle size={11} aria-hidden /> {n.incidents}</span>}
          </span>
          <span className="server-meters">
            <Meter label="CPU" value={n.usage.cpu_percent} />
            <Meter label="Mem" value={n.usage.memory_percent} />
            <Meter label="Disk" value={n.usage.disk_percent} />
          </span>
        </button>
      ) : (
        <div className="server-head static"><span className="server-title"><Server size={16} aria-hidden /><strong>Not scheduled</strong><span className="chip warn">No node</span></span></div>
      )}
    </div>
  )
})

function hpaText(w: TopoWorkload, now: number) {
  const h = w.hpa
  if (!h) return null
  if (h.override_expires_at) return { text: `↑${h.max} · ${remaining(h.override_expires_at, now)}`, title: `Override raises the ceiling${h.original_max != null ? ` from ${h.original_max}` : ''} to ${h.max}`, raised: true }
  return { text: `${h.current}/${h.max}`, title: `Autoscaler: ${h.current} replicas, range ${h.min} to ${h.max}`, raised: false, atMax: h.current >= h.max }
}

const WorkloadNode = memo(function WorkloadNode({ data }: NodeProps<Node<WorkloadData>>) {
  const w = data.w
  const Icon = roleIcon[w.role] ?? Box
  const hpa = hpaText(w, data.now)
  const unhealthy = w.ready < w.replicas
  return (
    <div className={`wl role-${w.role} ${data.dim ? 'dim' : ''} ${data.selected ? 'selected' : ''} ${w.severity ? `pulse-${w.severity}` : ''}`} style={{ width: card.width, height: card.height }}>
      <Handle type="target" position={Position.Left} className="handle" isConnectable={false} />
      <button className="wl-body" onClick={() => data.onSelect(`workload:${w.id}`)} aria-label={`${roleLabel[w.role] ?? 'Workload'} ${w.name}, ${w.ready} of ${w.replicas} ready${w.incidents ? `, ${w.incidents} open incidents` : ''}`}>
        <span className="wl-icon" aria-hidden><Icon size={18} /></span>
        <span className="wl-text">
          <strong>{w.name}</strong>
          <small>{roleLabel[w.role] ?? w.role} · {w.kind === 'StatefulSet' ? 'StatefulSet' : 'Deployment'}</small>
        </span>
        <span className="wl-badges">
          <span className={`chip ${unhealthy ? 'warn' : 'quiet'}`} title="Ready replicas">{w.ready}/{w.replicas}</span>
          {hpa && <span className={`chip ${hpa.raised ? 'accent' : hpa.atMax ? 'warn' : 'quiet'}`} title={hpa.title}>{hpa.raised ? '' : 'HPA '}{hpa.text}</span>}
          {w.incidents > 0 && <span className={`chip sev-${w.severity}`} title={`${w.incidents} open incidents`}><AlertTriangle size={11} aria-hidden /> {w.incidents}</span>}
        </span>
      </button>
      <Handle type="source" position={Position.Right} className="handle" isConnectable={false} />
    </div>
  )
})

const TrafficEdge = memo(function TrafficEdge(props: EdgeProps<Edge<TrafficData>>) {
  const { sourceX, sourceY, targetX, targetY, sourcePosition, targetPosition, data, markerEnd } = props
  const [path, lx, ly] = getBezierPath({ sourceX, sourceY, targetX, targetY, sourcePosition, targetPosition })
  if (!data) return null
  const e = data.e
  const health = edgeHealth(e.error_ratio, e.rps)
  const width = edgeWidth(e.rps)
  const seconds = flowSeconds(e.rps)
  return (
    <g className={`traffic ${health} ${data.dim ? 'dim' : ''} ${data.selected ? 'selected' : ''}`}>
      <BaseEdge path={path} markerEnd={markerEnd} interactionWidth={22} className="edge-base" style={{ strokeWidth: width }} />
      {seconds > 0 && <path d={path} className="edge-flow" style={{ strokeWidth: Math.max(1.6, width * 0.5), animationDuration: `${seconds}s` }} />}
      {(health === 'warn' || health === 'bad' || data.hovered || data.selected) && (
        <EdgeLabelRenderer>
          <div className="edge-label-wrap" style={{ transform: `translate(-50%, -50%) translate(${lx}px, ${ly}px)` }}>
            {(health === 'warn' || health === 'bad') && <span className={`edge-icon ${health}`} aria-hidden><AlertTriangle size={12} /></span>}
            {data.hovered && (
              <span className="edge-tip">
                <strong>{e.kind}</strong> {formatRps(e.rps)} · err {formatPercent(e.error_ratio)} · p95 {formatMs(e.p95_ms)}
                <small>{e.sources.join(' + ').replaceAll('_', ' ')}</small>
              </span>
            )}
          </div>
        </EdgeLabelRenderer>
      )}
    </g>
  )
})

function FitOnResize({ container, moved }: { container: React.RefObject<HTMLDivElement | null>; moved: React.RefObject<boolean> }) {
  const flow = useReactFlow()
  useEffect(() => {
    const el = container.current
    if (!el) return
    let last = el.clientWidth
    const ro = new ResizeObserver(() => {
      if (Math.abs(el.clientWidth - last) < 4) return
      last = el.clientWidth
      if (!moved.current) requestAnimationFrame(() => flow.fitView({ padding: 0.06, maxZoom: 1, duration: 200 }))
    })
    ro.observe(el)
    return () => ro.disconnect()
  }, [flow])
  return null
}

const nodeTypes = { server: ServerNode, workload: WorkloadNode }
const edgeTypes = { traffic: TrafficEdge }

const healthColor: Record<string, string> = { ok: '#2dd4bf', warn: '#f5a524', bad: '#f2546b', unknown: '#5d6879' }

export default function TopologyMap({ topology, filters, selection, onSelect, now }: {
  topology: Topology; filters: Filters; selection: string | null; onSelect: Select; now: number
}) {
  const [hovered, setHovered] = useState<string | null>(null)
  const container = useRef<HTMLDivElement>(null)
  const moved = useRef(false)
  const frames = useMemo(() => layout(topology), [topology])
  const nodeNames = useMemo(() => new Set(topology.nodes.map((n) => n.name)), [topology])

  const { nodes, edges } = useMemo(() => {
    const byId = new Map(topology.workloads.map((w) => [w.id, w]))
    const visible = new Set(topology.workloads.filter((w) => !filters.namespace || w.namespace === filters.namespace).map((w) => w.id))
    const matches = new Set(topology.workloads.filter((w) => matchesItem(w, filters)).map((w) => w.id))
    const nodes: Node[] = []
    for (const f of frames) {
      const n = topology.nodes.find((x) => x.name === f.id) ?? null
      const nodeMatches = n ? matchesItem({ name: n.name, severity: n.severity, incident_kinds: n.incident_kinds }, { ...filters, namespace: '', service: '' }) : false
      const anyChild = f.members.some((m) => matches.has(m.id))
      nodes.push({
        id: `frame:${f.id}`, type: 'server', position: { x: f.x, y: f.y }, draggable: false, selectable: false,
        width: f.width, height: f.height, style: { width: f.width, height: f.height }, zIndex: 0,
        data: { node: n, dim: !nodeMatches && !anyChild, selected: selection === `node:${f.id}`, onSelect, width: f.width, height: f.height } satisfies ServerData,
      })
      for (const p of f.members) {
        if (!visible.has(p.id)) continue
        nodes.push({
          id: p.id, type: 'workload', position: { x: f.x + p.x, y: f.y + p.y }, width: card.width, height: card.height,
          draggable: false, selectable: false, zIndex: 10,
          data: { w: byId.get(p.id)!, dim: !matches.has(p.id), selected: selection === `workload:${p.id}`, onSelect, now } satisfies WorkloadData,
        })
      }
    }
    const edges: Edge[] = topology.edges.filter((e) => visible.has(e.from) && visible.has(e.to)).map((e) => {
      const health = edgeHealth(e.error_ratio, e.rps)
      return {
        id: e.id, source: e.from, target: e.to, type: 'traffic', zIndex: 1,
        markerEnd: { type: MarkerType.ArrowClosed, color: healthColor[health], width: 16, height: 16 },
        data: { e, dim: !(matches.has(e.from) || matches.has(e.to)), hovered: hovered === e.id, selected: selection === `edge:${e.id}` } satisfies TrafficData,
      }
    })
    return { nodes, edges }
  }, [frames, topology, filters, selection, hovered, onSelect, now])

  return (
    <div className="map-canvas" data-testid="topology-map" ref={container}>
      <ReactFlow
        nodes={nodes} edges={edges} nodeTypes={nodeTypes} edgeTypes={edgeTypes}
        fitView fitViewOptions={{ padding: 0.06, maxZoom: 1 }} minZoom={0.2} maxZoom={2}
        nodesDraggable={false} nodesConnectable={false} nodesFocusable={false} edgesFocusable={false} elementsSelectable={false}
        onEdgeClick={(_, e) => onSelect(`edge:${e.id}`)}
        onEdgeMouseMove={(_, e) => setHovered((h) => (h === e.id ? h : e.id))} onEdgeMouseLeave={() => setHovered(null)}
        onMoveStart={(event) => { if (event) moved.current = true }}
        proOptions={{ hideAttribution: true }} forceColorMode="dark"
      >
        <FitOnResize container={container} moved={moved} />
        <Background variant={BackgroundVariant.Dots} gap={22} size={1.2} color="#2a3242" />
        <Controls showInteractive={false} position="bottom-right" />
      </ReactFlow>
      <div className="map-legend" aria-label="Legend">
        <span><i className="lg ok" /> healthy</span>
        <span><i className="lg warn" /> errors ≥ 1%</span>
        <span><i className="lg bad" /> errors ≥ 5%</span>
        <span><i className="lg unknown" /> configured, no metrics</span>
        <span className="muted">thickness = requests/s</span>
      </div>
      {frames.length === 0 || nodeNames.size === 0 ? <div className="map-empty">No nodes reported by the cluster.</div> : null}
      {topology.workloads.length === 0 && <div className="map-empty">No workloads in the watched namespaces.</div>}
    </div>
  )
}
