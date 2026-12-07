# ADR 0010: A minimal polling controller instead of KubeOps

Status: accepted (2026-12-07). Amends ADR 0008 ("The `CapacityOverride` controller is written in .NET (KubeOps)").

## Context

ADR 0008 chose KubeOps so the capacity rules could live in the shared Domain project. The controller has one
resource type, one target kind (HorizontalPodAutoscaler), a handful of namespaces and a 15-second tolerance. Everything
else in ReapOps is Native AOT with source-generated configuration and JSON, and talks to the Kubernetes API through a
small `HttpClient` adapter. KubeOps brings its own hosting model, reflection-heavy serialization, a generated client and
watch machinery; its AOT story is unproven and it would be the only large framework in the codebase.

## Decision

`ReapOps.Controller` is a plain .NET Native AOT host:

- A `BackgroundService` lists `CapacityOverride` resources in each watched namespace every 15 seconds and reconciles each one
  through the Application use case `ReconcileOverrides`. There is no watch, no informer cache and no leader election (one replica,
  `Recreate` strategy).
- Kubernetes access is the same minimal `HttpClient` adapter as the read path (`KubernetesConnection`): GET lists, JSON merge
  patches for the HPA, the status subresource and finalizers. `Kubernetes:ApiUrl` (for example `kubectl proxy`) is supported for
  local runs; the in-cluster service account is the default.
- The rules (hard caps, maximum TTL, never lowering, one override per autoscaler, restore only when unchanged) are pure Domain code.
  The write port `ICapacityWriter` is only injected into `ReconcileOverrides`; architecture tests keep the diagnosis path away from it.
- The same binary has a `sweep` command, run as a separate CronJob every 5 minutes, which only restores expired overrides. Both
  processes are idempotent: the HPA carries `ops.reapops.dev/override` and `ops.reapops.dev/original-max-replicas`, and a restore
  only happens while those annotations still point at the override and the ceiling still equals its value.
- The CRD is plain YAML in the chart's `crds/` folder; there is no code generation.

## Consequences

- One small process with no framework beyond Microsoft.Extensions.Hosting that uses the same patterns, tests and AOT pipeline as the rest of ReapOps.
- Reaction time is up to one interval (15 s) instead of near-instant; acceptable for overrides that a human approved minutes earlier.
- Every cycle lists overrides in each namespace: fine for tens of resources, not for thousands. If that ever matters, a watch
  with a resourceVersion bookmark can be added to the same adapter.
- No optimistic concurrency on status writes (merge patches); the only writers are this controller and the sweeper, and both
  converge on the same end state.
- Finalizers are written as a whole list via merge patch, so a concurrent finalizer from another tool could be overwritten in a
  narrow race. No other tool sets finalizers on this resource today.
- If the controller ever needs more of the Kubernetes API surface (watches, leases, webhooks), revisit KubeOps or move to Go
  as ADR 0008 already allows, keeping the rules as a small shared spec.
