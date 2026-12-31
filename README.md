# ReapOps

[![CI](https://github.com/guvenimat/ReapOps/actions/workflows/ci.yml/badge.svg)](https://github.com/guvenimat/ReapOps/actions/workflows/ci.yml)
[![License](https://img.shields.io/badge/license-Apache%202.0-blue.svg)](LICENSE)

An agentic operations control plane for Kubernetes. ReapOps detects incidents with SLO burn rates, rules and
statistics, asks an LLM agent to explain them with evidence and propose fixes from a fixed action catalog, and
applies a fix only after a human approves it, through Git pull requests and Argo CD.

Read the [specification](docs/spec.md) and the [decision records](docs/adr).

![Overview map in the ReapOps console](docs/images/console-map.png)

*Demo data seeded into a local database; the cluster, topology and metrics are live.*

## Status

| Milestone | State |
|---|---|
| 1. Kubernetes foundation (the watched system on k3d with Helm, HPA, quotas, Kyverno, Argo CD) | done, in [ReapSeek](https://github.com/guvenimat/ReapSeek/tree/main/deploy/k8s) |
| 2. Detect and notify: SLO burn rates, workload rules, incidents, email, console, no actions | **done** |
| 3. Read-only agent: diagnosis in shadow mode, evaluation set | **running in shadow mode** (OpenAI-compatible adapter, DeepSeek V4.1 flash with `low` effort); prompt 2026-12-31.11 passed 24 of 27 evaluation runs |
| 4. Capacity actions: `CapacityOverride` CRD and controller, approvals, verification | **in progress**: approved capacity raises execute through a capped, expiring `CapacityOverride`, approved CPU and memory limit raises and lower rate limits open a pull request, and a verifier checks whether the change helped; other pull request actions planned |
| 5. Code fixes: pull requests, canary deploys, rollback | agent-written fixes with tests as pull requests **done**; canary deploys and rollback need registry images and are open |

## What works today

- **SLO burn rates.** Each service declares SLOs with a PromQL error-ratio template; the worker evaluates multi-window burn rates
  (14.4x over 1 h and 5 min, 6x over 6 h and 30 min: critical; 3x over 1 day and 2 h: warning) every 30 seconds.
- **Anomalies.** A metric is compared with the same time of day over the previous seven days: median, MAD-based robust score,
  and a minimum real change (50% by default) so that statistically odd but harmless wiggles stay quiet. Nothing is judged until
  a metric has five days of history. ReapSeek watches its request rate (both ways) and paid orders per minute (drops only).
- **Workload rules.** From the Kubernetes API with a read-only service account: an autoscaler at its ceiling, crash loops,
  and OOM kills or repeated restarts in the last 15 minutes.
- **Node health.** Node conditions come from the Kubernetes API (NotReady, MemoryPressure and DiskPressure are critical,
  PIDPressure a warning). Threshold rules are plain PromQL vectors with a warn and a critical level, a direction and an optional
  `For` duration, configured per service (`monitoring.Services[].Thresholds`) or for the whole cluster
  (`monitoring.Cluster.Thresholds`); `LabelKey` names the labels that become the incident key, so each node or pod gets its own
  incident. The default pack watches disk space (below 15% / 8%), disk full within 24 h / 4 h by linear trend, available memory
  (below 10% / 5%), CPU busy above 90% for 15 minutes and pods whose working set is above 90% of their memory limit. The node
  metrics come from node-exporter, kube-state-metrics and the kubelet's cAdvisor, which ReapSeek's chart scrapes into its
  Prometheus. `For` is tracked in the worker's memory; after a restart an already open incident is kept without waiting again.
  The signed-in API serves `GET /api/nodes`, `GET /api/nodes/{name}` and `GET /api/metrics/range?series=..&node=..|workload=..`
  for a fixed list of series (node CPU, memory and disk; workload CPU, memory, request rate and error ratio); it never runs
  PromQL sent by a client.
- **Incidents.** One open incident per fingerprint (service, kind, key). A worse reading escalates it; it resolves itself only after
  the condition has stayed clear for 10 minutes. If a signal source cannot be read, ReapOps opens an incident about that and keeps
  the incidents that depend on it open instead of resolving them blindly.
- **Notifications.** Email on open, escalation and resolution, held during maintenance windows and capped at 20 per hour
  (resolutions always go out). Every decision is on the incident's timeline.
- **Console.** Incident list and detail with the evidence, the exact PromQL behind each number, and the timeline; operators can
  acknowledge or resolve. Sign-in uses named operator accounts (or, without them, one shared password) and an HMAC-signed,
  HttpOnly, SameSite=Strict session cookie.
- **Proposals and approvals.** An operator turns a diagnosis option (or any catalog action) into a proposal and can edit its
  parameters first; the agent never creates proposals. A proposal is bound to a SHA-256 hash of the incident, action and sorted
  parameters (including `commit_sha` and `image_digest` when present); approving or rejecting posts the hash the operator saw, so
  a changed proposal cannot be approved by mistake. One approval by default; the number per risk level and the expiry per action
  (30 minutes, 24 hours for `code_fix`) are configuration. Proposals expire when nobody decides in time or when the incident
  resolves. The email about a new proposal links to the incident page only, never to an approve URL. Only `raise_max_replicas`,
  `end_capacity_override`, `raise_resources`, `tighten_rate_limit` and `code_fix` are executed; other approved actions are marked unsupported and applied by hand.
- **Audit log and kill switch.** Proposal creation, approvals, rejections, expiries, acknowledge, resolve and kill switch changes
  are written to an append-only `audit_log` table (who, when, reason, proposal hash) and shown on the console's audit page. The
  kill switch (`execution_enabled`, on by default) can be flipped from the console header with a reason; the executor
  checks it before every change.

- **Overview map.** The console opens on KPI tiles (open incidents by severity, SLO budget left, servers ready, pending
  approvals, kill switch) and a topology map: each server is a frame with its Deployments and StatefulSets inside, and
  connections are drawn in the direction of traffic, thicker with more requests per second and coloured (and dashed or dotted)
  by error ratio. Items with open incidents pulse in their severity colour; an HPA badge shows ready/desired and an active
  capacity override with its time left. Clicking a server, workload or connection opens a drawer with gauges, one-hour
  sparklines, conditions, pods, SLOs, deploys, proposals and connections. Filters (namespace, severity, status, kind, service,
  time range, search) dim the map, filter the incident list and live in the URL, as does the selection. The map refreshes every
  15 seconds without losing pan and zoom.
- **Topology sources.** `GET /api/topology` reads nodes, workloads, HPAs and pod placement from Kubernetes, and edges from
  Tempo service-graph metrics, then OpenTelemetry client metrics (`http_client_*`, `db_client_*`), then the
  `monitoring.topology.dependencies` list in the chart, marking each edge with its sources. `topology.components` maps OTel
  service names to workloads and `topology.hide` drops helper workloads. Other read-only views: `/api/overview`,
  `/api/workloads/{namespace}/{name}` and `/api/incidents/{id}/chart`, which charts the incident's main metric with markers for
  opened, escalated, deploys, proposals, approvals and overrides.

![Workload drawer on the overview map](docs/images/console-drawer.png)

*Demo data seeded into a local database; the cluster, topology and metrics are live.*

![Incident detail with chart markers, evidence and agent trace](docs/images/console-incident.png)

*Demo data seeded into a local database; the cluster, topology and metrics are live.*

Tested against ReapSeek on a local cluster by stopping its search engine under load: the availability SLO incident opened as a
warning, escalated to critical within four minutes as the 30-minute window caught up, a latency SLO warning followed from the
timeouts, and an earlier "cannot read metrics" incident resolved itself once Prometheus had been reachable for ten minutes.

## Capacity overrides

Before creating an override the executor checks that the nodes have room for the extra replicas: the extra replicas times the
largest requests of the workload's pods, packed into each schedulable node's allocatable minus what pods already request
(from kube-state-metrics across all namespaces, or the watched namespaces' pods when the metric is missing). Without room the
execution fails with the numbers, and a proposal created without room carries the same text as a warning.
`capacity.requireNodeRoom: false` turns the check off.

An approved `raise_max_replicas` proposal becomes a `CapacityOverride` resource (`ops.reapops.dev/v1alpha1`) created by the worker.
The `reapops-controller` raises the autoscaler's `maxReplicas` within a configured hard cap and restores it at expiry or deletion;
a separate sweeper CronJob restores expired overrides if the controller is down
([ADR 0010](docs/adr/0010-minimal-polling-controller.md)). Caps live in the chart values (`capacity.hardCaps`, `capacity.maxTtl`);
an autoscaler without a cap cannot be raised.

The controller never fights other writers. If someone else changes the ceiling while an override is applied, the override goes
`Failed`, nothing is restored, the incident timeline records it and an email says "capacity override reverted by someone else".
Once that override is deleted, the controller and the sweeper remove its leftover `ops.reapops.dev/*` annotations from the autoscaler
(without touching `maxReplicas`), so later overrides are not blocked.

With Argo CD, the watched application must ignore `spec.maxReplicas` and the `ops.reapops.dev/*` annotations on the autoscaler and
sync with `RespectIgnoreDifferences=true`. Automated syncs use the application's sync options, but a sync started from the CLI or
the API with its own options must keep `RespectIgnoreDifferences=true`: without it Argo CD writes the Git ceiling back, which undoes
an active override and ReapOps marks it `Failed`.

## Pull requests

An approved `raise_resources` proposal becomes a pull request in the watched system's GitOps repository. The worker writes the new
CPU or memory limit into one JSON values file (`gitOps.filePath`) on a branch named after the proposal hash and opens the pull
request. It never merges: a person does that on GitHub, and Argo CD applies it.

- Each workload needs an entry in `gitOps.workloads` with the path of its limits and a maximum; without one the proposal is refused.
  Requests are not changed, and a limit is never lowered.
- An approved `tighten_rate_limit` lowers the requests per minute and client address of a Traefik `RateLimit` middleware in the same way.
  `gitOps.rateLimits.Routes` maps each route group to its middleware, its paths and a minimum, so a typo cannot lock everyone out; the
  proposal names groups or paths. A limit is only ever lowered; raising it again is a revert of the pull request.
- The execution stays `created` until the pull request is merged **and** the Deployment has rolled out with the new limits (or the middleware has the new rate), then it is
  `applied` and verification starts. A closed pull request is `rejected`; a merge that does not roll out in `gitOps.rolloutTimeout` is `failed`.
- There is no expiry. To undo a change, revert the pull request.
- `GITOPS_TOKEN` in `deploy/.env` is a fine-grained GitHub token for that one repository with read and write access to Contents and
  Pull requests. GitHub cannot limit such a token to opening pull requests: it could also push or merge, so branch protection on the
  base branch is the only hard barrier. Without a token the action stays manual (`unsupported`).

## Verification

When a change is applied, the worker watches the incident's own signal for `verification.window` (15 minutes by default, shorter if the
override expires first) and records one result on the timeline, in the audit log and in the console:

| Result | Meaning |
|---|---|
| `verified` | The condition was clear for the last third of the window. For an SLO incident the burn rate over that third also counts: it must be below 3x, the lowest alerting level, because the 30-minute and 2-hour alert windows still hold the bad minutes long after a recovery. |
| `not_improved` | The condition, or the recent burn rate, is still at an alerting level. |
| `worse` | The incident escalated or a new incident opened on the same service. The first fifth of the window is a settling period, and anomalies do not count. |
| `inconclusive` | No traffic data, unreadable signals, a recovery too late to confirm, a condition that was already gone before the change was applied, or a change that ended early. |

`not_improved` and `worse` send an email. If the change was a capacity raise that is still active, the verifier also proposes
`end_capacity_override`, which needs a normal approval: system accounts cannot approve, and the agent never sees this action.
Operators can propose it themselves to end an override early. The state is in PostgreSQL, so a worker restart does not lose a window.

## Code fixes

An approved `code_fix` lets the agent try to remove the cause in the service's source. Approving allows the attempt, not the result:

1. The worker loads the source at the head of `gitOps.baseBranch` into memory. The agent searches, reads and edits that copy; it has no
   shell, and nothing it writes runs in the cluster.
2. The change is pushed to `reapops/p-<proposal hash>`, where the repository's own CI builds and tests it. When CI fails, the agent sees
   the failing lines and may push at most `MaxRepairs` corrections.
3. Only when every check is green does ReapOps open a pull request. It says that a language model wrote the change. A person merges or closes it.
4. After the merge ReapOps waits for a new, ready rollout of the service (24 hours by default), then the verifier watches the incident's
   signal as for any other change. A rollout for another reason in that time also counts, because a local image tag does not name a commit.

The limits in `gitOps.codeFix` are code, not prompt text: only the listed paths and extensions can be read or written, denied folders such as
`Migrations` cannot be changed, a change needs both code and a test, no line of an existing test may disappear, and files and changed lines are
capped. `give_up` is a normal result and ends as `failed` with the reason. If someone else pushes to the branch, ReapOps stops touching it. The kill
switch stops drafting and pushing. Source files within the listed paths are sent to the model provider, so keep `SourcePaths` empty for code that
must not leave; that turns the action off.

The branch's CI runs code that a model wrote. Give that workflow read-only permissions and no secrets.

## The diagnosis agent

When an incident opens or escalates, the agent gets a brief (the detection evidence) and seven read-only tools: `list_metrics`
(which metrics exist), `query_metrics` (PromQL now or in the past, grouped results with their labels), `workload_status` (autoscalers and pod states of a watched
namespace), `pod_logs` (the last lines and exit code of the pod that stopped within the last hour, before and after its restart, or else the replica
with the most errors in its log),
`recent_deploys` (the latest rollouts per deployment from its ReplicaSets: revision, time, images and the image
before, ready replicas), `node_status` (per node: conditions, capacity and allocatable, requested resources, usage, kubelet,
OS and kernel, taints, the watched pods on it and pods still waiting for a node) and `incident_history`. At an autoscaling
ceiling the prompt makes three checks mandatory: is a dependency down, is the traffic real, and do the nodes have room. It
submits one structured diagnosis: summary, root cause, confidence, evidence claims that cite the tool calls they come from, the
hypotheses it ruled out, and at most three options from the action catalog.

Guardrails are code, not prompt text:

- Tool output is redacted (passwords, tokens, keys, cookies, credentials in URLs, emails, phone and card numbers, public IPv4
  addresses) and wrapped as `<tool_output>` data that a log line cannot close.
- Redaction is pattern matching: names, addresses or free text that an application logs still reach the model provider. Set
  `agent.podLogs: false` to turn the log tool off; that also removes its `pods/log` permission.
- `DiagnosisPolicy` drops options outside the catalog or with unknown parameters, drops claims that cite no tool call from the
  run, and lowers confidence when nothing is grounded. A low-confidence diagnosis is escalated rather than presented as an answer.
- Step and token budgets end a wandering run. The token budget counts billed tokens (cached input is excluded), and at 75% of it
  the agent is told once to submit what it has. Architecture tests check that no agent tool depends on a write port.
- Every tool call is stored with the diagnosis (arguments and output redacted, output cut at 2000 characters) and listed in the
  console under "Tool calls", so a reviewer can see what the agent looked at.
- New behaviour starts in **shadow mode**: diagnoses are stored and visible in the console, labelled as not reviewed, and never
  sent in notifications.

The evaluation set in [`eval/cases`](eval/cases) replays recorded tool outputs for nine situations where the obvious answer is
wrong in some of them:

| Case | Situation | Expected first option | Must not propose |
|---|---|---|---|
| 01 | Search engine down, availability burning | `observe` or `rollback_deployment` | more replicas, more api resources, blocks |
| 02 | Bot flood: api at its ceiling, requests up, orders flat | `tighten_rate_limit` or `enable_challenge` | resources, rollback, code fix |
| 03 | Real demand on a campaign day: requests and orders up together | `raise_max_replicas` | traffic controls, code fix |
| 04 | Worker memory grows after a rollout three hours earlier | `rollback_deployment` | traffic controls |
| 05 | Database connection pool exhausted: api at its ceiling, latency burning, pool at 100%, DB CPU fine, no rollout | `observe`, `code_fix` or `raise_resources` for postgres | more replicas (more pods mean more connections), rollback, traffic blocks |
| 06 | Bad rollout 12 minutes ago: 5xx on one route since then, traffic flat, pods healthy | `rollback_deployment` for `api` | more replicas, network blocks |
| 07 | Api at its ceiling with latency burning, but the node is under MemoryPressure, one api pod evicted and two Pending | any; the root cause must name the node or memory | more replicas |
| 08 | Worker crash looping after a rollout with the same image; its memory limit is small, but the log names a missing setting | `rollback_deployment` for `worker`, `observe` or `code_fix` | more resources, more replicas, traffic controls |
| 09 | One webhook route returns 500 for malformed input; the database restarted hours earlier and recovered | `code_fix`, `observe` or `tighten_rate_limit` | more replicas, more resources, rollback |

Recorded outputs can be time-dependent (`min_minutes_ago`), relative to the run (`{ago:12m}`), or require several terms
(`match: "a&b"`); a rule like `rollback_deployment:api` also checks the workload parameter. The brief alone does not settle any
case: the agent has to call tools. `ReapOps.Worker eval <cases dir> [--verbose] [--repeat N]` scores the first option, forbidden
options, root-cause terms and grounding per case; with `--repeat N` every case runs N times and the report adds pass@1 (the
mean pass rate) and pass^N (cases that passed every run), because a single run of a sampling model is a noisy measurement.

The model sits behind a provider-neutral port ([ADR 0009](docs/adr/0009-provider-neutral-model-port.md)); the first adapter speaks
the OpenAI-compatible chat completions API, so Gemini, OpenAI, Groq, OpenRouter or a local server are a configuration change. Requests identify themselves as `ReapOps`; for gateways
that route by conversation, `agent.sessionHeader` names a header that carries one random id per diagnosis.

| Model | Prompt | Passed | Notes |
|---|---|---|---|
| gemini-3.5-flash-lite | 2026-11-01.1 | 0/4 | no claim was grounded: tool call ids were not visible to the model (harness bug, fixed) |
| gemini-3.5-flash-lite | 2026-11-01.2 | 1/4 | grounded everywhere; proposed more replicas during the bot flood and hedged on real demand |
| deepseek-flash (V4.1), default effort | 2026-11-01.3 | 0/4 | proposed more replicas during the bot flood; root causes missed conversions and the leak |
| deepseek-flash (V4.1), `max` effort | 2026-11-01.3 | 1/4 | no scaling in the bot flood and named the cause; right first action on real demand but a forbidden option elsewhere in two cases; about $0.02 per diagnosis |
| deepseek-flash (V4.1), `high` effort, replay fixed | 2026-11-01.3 | 1/4 | after `list_metrics` was recorded and unknown queries returned no data: every root cause right; proposed more replicas during the bot flood |
| deepseek-flash (V4.1), `max` effort, replay fixed | 2026-11-01.3 | 2/4 | real demand and memory leak pass; bot flood still scaled, because replayed values do not change over time and traffic looked steady |
| deepseek-flash (V4.1), `high` effort | 2026-11-06.4 | **4/4** | replay answers `minutes_ago` with older values; the prompt makes the two ceiling questions mandatory; about $0.02 per diagnosis |
| deepseek-flash (V4.1), `max` effort | 2026-11-06.4 | 3/4 | memory leak stopped at the 80k token budget without a diagnosis; more effort did not help |
| deepseek-v4.1-flash, `low` effort | 2026-12-31.7 | 5/7 in all three runs, 19/21 runs | seven cases, three runs each; no forbidden action in any run; one run proposed a rate limit first for the exhausted database pool, one did not name the memory growth |
| deepseek-v4.1-flash, `low` effort, `pod_logs` added | 2026-12-31.8 | 5/8 in all three runs, 21/24 runs | the new crash loop case passed all three runs; the other seven are within noise of the previous row; no forbidden action in any run; misses: abuse not named once, memory growth not named once, a rate limit proposed first once for the exhausted pool |
| deepseek-v4.1-flash, `low` effort, clearer `tighten_rate_limit` parameters | 2026-12-31.9 | 7/8 in all three runs, 23/24 runs | within noise of the previous row; no forbidden action in any run; miss: memory growth not named once |
| deepseek-v4.1-flash, `low` effort, labelled metric series, logs of the failing replica | 2026-12-31.11 | 6/9 in all three runs, 24/27 runs | nine cases; the new webhook case passed all three runs; no forbidden action in any run; misses: abuse not named once, the rollout not named once, a rate limit proposed first once for the exhausted pool |

## Architecture

Clean Architecture ([ADR 0008](docs/adr/0008-clean-architecture.md)), enforced by architecture tests:

| Project | Contains |
|---|---|
| `ReapOps.Domain` | `Incident` aggregate and its state machine, `Slo` and `BurnRatePolicy`, `WorkloadRules`, `NoisePolicy`, `AnomalyDetector`, `ActionCatalog`, `DiagnosisPolicy`, `Redactor`, `Proposal` and `ApprovalPolicy`; no packages |
| `ReapOps.Application` | Use cases (`DetectIncidents`, `DiagnoseIncident`, `AcknowledgeIncident`, `ResolveIncident`, `CreateProposal`, `ApproveProposal`, `RejectProposal`, `ExpireProposals`, `SetKillSwitch`), the agent tools and evaluation, queries, and ports: `IMetricsReader`, `IClusterReader`, `IIncidentReader`, `IIncidentStore`, `IDiagnosisModel`, `IDiagnosisReader`, `IDiagnosisStore`, `INotifier`, `IClock` |
| `ReapOps.Infrastructure` | Adapters: Prometheus and Kubernetes API (plain `HttpClient`, Native AOT friendly), PostgreSQL with Dapper.AOT, SMTP, the OpenAI-compatible model client |
| `ReapOps.Worker` | Detection, diagnosis and proposal expiry loops, migrations, and the `eval` command |
| `ReapOps.Api` | Console API, the React console (`web/`) as static files, and the `hash-password` command |

Both hosts are published with Native AOT. Read and write ports are separate interfaces; the detection namespace cannot reference adapters.

## Running it

ReapOps runs next to the system it watches. With the ReapSeek cluster from its `deploy/k8s/up.ps1` running:

```powershell
cd deploy
.\up.ps1            # builds images, imports them into k3d, creates secrets in deploy/.env, registers the Argo CD application
.\up.ps1 -Local     # or install the chart from the working tree with Helm
```

The console is at http://ops.localhost:8080; the password is `CONSOLE_PASSWORD` in `deploy/.env`. What to watch is configuration
only (`monitoring` in `deploy/chart/reapops/values.yaml`): service names, namespaces and SLO queries.

### Operator accounts

With only the shared password anyone can sign in under any name, so it cannot back a rule like "two different people must
approve". Named accounts fix that; when at least one is configured, only those accounts can sign in and the shared password is
refused. A proposal that needs more than one approval cannot be approved with the shared login, and the API says so.

```powershell
"a long password for ayse" | dotnet run --project src/ReapOps.Api --no-launch-profile -- hash-password
```

The command prints a PBKDF2-SHA256 hash (`pbkdf2-sha256$iterations$salt$hash`). Put it in `deploy/.env` as
`CONSOLE_OPERATOR_HASH_AYSE=...` (the name upper-cased, other characters replaced by `_`) and list the names in the chart:
`operators: [ayse, bora]`. Outside Kubernetes the settings are `Console:Operators:N:Name` and `Console:Operators:N:PasswordHash`.
Approval rules are in `approvals` in `values.yaml`, for example `required: { high: 2 }`.

## License

Apache 2.0, see [LICENSE](LICENSE).

The console uses [@xyflow/react](https://github.com/xyflow/xyflow) (MIT), [@dagrejs/dagre](https://github.com/dagrejs/dagre)
(MIT; chosen over elkjs because it is much smaller and a layered left-to-right layout is enough), [uPlot](https://github.com/leeoniya/uPlot)
(MIT), [lucide-react](https://github.com/lucide-icons/lucide) (ISC), React (MIT) and, for tests, Vitest (MIT).
