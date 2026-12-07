import dagre from '@dagrejs/dagre'
import type { Topology } from './api'

export const card = { width: 236, height: 100 }
export const frame = { pad: 28, header: 76, gap: 96 }
export const unscheduled = '__unscheduled'

export type Placed = { id: string; x: number; y: number }
export type Frame = { id: string; x: number; y: number; width: number; height: number; members: Placed[] }

export function frameOf(primaryNode: string | null, nodes: Set<string>): string {
  return primaryNode && nodes.has(primaryNode) ? primaryNode : unscheduled
}

export function layout(topology: Topology): Frame[] {
  const nodeNames = new Set(topology.nodes.map((n) => n.name))
  const groups = new Map<string, string[]>()
  for (const n of topology.nodes) groups.set(n.name, [])
  for (const w of topology.workloads) {
    const f = frameOf(w.primary_node, nodeNames)
    if (!groups.has(f)) groups.set(f, [])
    groups.get(f)!.push(w.id)
  }
  const frames: Frame[] = []
  let cursor = 0
  for (const [id, members] of groups) {
    if (id === unscheduled && members.length === 0) continue
    const g = new dagre.graphlib.Graph()
    g.setGraph({ rankdir: 'LR', nodesep: 26, ranksep: 92, marginx: 0, marginy: 0 })
    g.setDefaultEdgeLabel(() => ({}))
    const set = new Set(members)
    for (const m of [...members].sort()) g.setNode(m, { width: card.width, height: card.height })
    for (const e of topology.edges) if (set.has(e.from) && set.has(e.to)) g.setEdge(e.from, e.to)
    dagre.layout(g)
    const placed = members.map((m) => {
      const n = g.node(m)
      return { id: m, x: frame.pad + n.x - card.width / 2, y: frame.header + n.y - card.height / 2 }
    })
    const graph = g.graph()
    const width = Math.max(360, (members.length ? graph.width ?? 0 : 0) + frame.pad * 2)
    const height = Math.max(200, frame.header + (members.length ? graph.height ?? 0 : 60) + frame.pad)
    frames.push({ id, x: cursor, y: 0, width, height, members: placed })
    cursor += width + frame.gap
  }
  return frames
}
