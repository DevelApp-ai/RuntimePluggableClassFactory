# Measurement run — 2026-11-29 (Z13, real container runtime: k3s)

Raw data for the **container-runtime leg of measurement 2 (M2)** — [issue
#52](https://github.com/DevelApp-ai/RuntimePluggableClassFactory/issues/52),
closing the last unmeasured piece of the issue #28 measurement matrix. Unlike
the `*_sandbox` runs (produced by the in-repo
`RuntimePluggableClassFactory.Benchmarks` harness), this run was produced
externally by **k8s-testkit v11, suite 13**, driving the **released**
`DevelApp.RuntimePluggableClassFactory.Containerized.Kubernetes` **v2.1.22**
package's `KubernetesOrchestrator` against a live single-node k3s v1.37.2
cluster (WSL2) on the Z13 machine. The aggregates are transcribed from the
issue #52 comments (2026-11-29); per-sample raw arrays and the
kubelet/OS/kernel/containerd snapshot remain in the k8s-testkit results
(`results/measurements/13-rpcf-container-runtime.json`,
`13-environment-k3s.txt`) and are not duplicated here.

- Date: `2026-11-29` (v10 run 14:25:45Z, v11 run 14:48:10Z)
- Cluster: single-node k3s v1.37.2 (containerd), WSL2, Z13 machine
- Package under test: `...Containerized.Kubernetes` **v2.1.22** (stable release,
  2026-11-29) — includes the #56 real-exec, #57 batch-pod and #59 pod-name fixes
- RBAC: `pods/exec` granted with verbs `[create, get]` for the v11 run (the
  WebSocket exec handshake is an HTTP GET authorized with `get` — issue #61;
  the v10 run failed exec with `403 ... when status code '101' was expected`)
- Sampling: 8 cold-start samples after a warm-up image pull; 5 dispatch
  samples; throughput from a batch of 6 sequential pod creations
- Image build/pull intentionally excluded (RPCF ships NuGet packages, not a
  container image); warm-up pull before sampling

## Files

- `environment.json` — environment/provenance capture (cluster, package, RBAC, sampling)
- `m2d-container-runtime.json` — the measured numbers with scope labels and the comparison to the process-hosted leg

## Headline results

- **Cold start (pod create → Ready), 8 samples after warm-up pull:** mean
  **2008.4 ms**, p50 2008.2 ms, p95/max 2009.7 ms (v11 re-run: mean 2010.1 ms,
  p95 2016.7 ms). Dominated by the ~2 s Ready poll cadence
  (`KubernetesOrchestratorOptions.PodReadyPollIntervalMs` default 2000) —
  i.e. this is poll-interval + scheduling + container start, not a bare
  container start.
- **Destroy (graceful delete call):** mean **3.2 ms**, p95 3.6 ms (v11: 3.5 ms).
- **Sequential pod-creation throughput (batch of 6):** **0.498 pods/s**.
- **Dispatch (`ExecuteAsync` round-trip, 5 samples, command-bearing exec
  `/bin/sh -c true`):** mean **35 ms**, p95 50 ms — WebSocket exec
  (`v4.channel.k8s.io`), the path that needed the `get` verb on `pods/exec`
  (#61).

## Honest scope notes

- Single-node k3s on loopback: network transport for non-local pods and
  multi-node scheduling are **not** measured.
- Image build/pull excluded by design (see above).
- Cold start is poll-cadence-dominated (2 s `PodReadyPollIntervalMs`); with a
  watch-based wait or a shorter interval the number would drop toward the
  bare scheduling + containerd start time.
- Comparison with the process-hosted leg (`data/20261123_sandbox/m2c.json`,
  sandbox vCPU): cold deploy spawn-to-ready ~94 ms vs pod create→Ready
  ~2008 ms; per-call dispatch +0.11 ms @ 8 B (loopback pipe) vs 35 ms exec
  round-trip; ~8.5k exec/s through the single-replica host vs 0.498 pods/s
  sequential pod creation. Different environments — compare structurally,
  not as a controlled A/B (details in `m2d-container-runtime.json`).
