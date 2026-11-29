using DevelApp.RuntimePluggableClassFactory.Containerized.Interfaces;
using DevelApp.RuntimePluggableClassFactory.Containerized.Kubernetes;
using k8s;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace RuntimePluggableClassFactory.Containerized.Tests
{
    /// <summary>
    /// Live-cluster contract tests for the KubernetesOrchestrator (issues #56/#57
    /// acceptance criteria: real exec on a live cluster, batch pods). These are the
    /// tests the local k8s-testkit-style harness runs against a real cluster
    /// (kind/k3s/Talos). They stay hermetic in CI: without CRPCF_K8S_LIVE_TESTS=1
    /// every test is inconclusive and never touches a cluster.
    ///
    /// Environment:
    ///   CRPCF_K8S_LIVE_TESTS=1        gate (required)
    ///   KUBECONFIG                    kubeconfig of the target cluster (optional)
    ///   CRPCF_K8S_TEST_NAMESPACE      namespace to run in (default: default)
    ///   CRPCF_K8S_TEST_IMAGE          plugin image (default: busybox:latest)
    /// </summary>
    [TestClass]
    public class KubernetesLiveContractTests
    {
        private static bool Enabled => Environment.GetEnvironmentVariable("CRPCF_K8S_LIVE_TESTS") == "1";

        private static string Namespace =>
            Environment.GetEnvironmentVariable("CRPCF_K8S_TEST_NAMESPACE") ?? "default";

        private static string Image =>
            Environment.GetEnvironmentVariable("CRPCF_K8S_TEST_IMAGE") ?? "busybox:latest";

        private static KubernetesOrchestrator CreateLiveOrchestrator()
        {
            var config = KubernetesClientConfiguration.BuildConfigFromConfigFile();
            return new KubernetesOrchestrator(
                new Kubernetes(config),
                Options.Create(new KubernetesOrchestratorOptions
                {
                    Namespace = Namespace,
                    PodReadyMaxAttempts = 90,
                    PodReadyPollIntervalMs = 1000
                }),
                NullLogger<KubernetesOrchestrator>.Instance);
        }

        private static ContainerSpec ServerSpec() => new()
        {
            ImageName = Image.Split(':')[0],
            ImageTag = Image.Contains(':') ? Image.Split(':')[1] : "latest",
            Labels = new Dictionary<string, string> { ["crpcf.plugin-name"] = "live-exec" },
            Command = new List<string> { "/bin/sh", "-c", "sleep 600" },
            Security = new ContainerSecurity
            {
                RunAsNonRoot = false,
                ReadOnlyFileSystem = false
            }
        };

        [TestMethod]
        public async Task Live_ExecuteAsync_RunsRealExec_CapturesOutputAndExitCode()
        {
            if (!Enabled)
            {
                Assert.Inconclusive($"Set CRPCF_K8S_LIVE_TESTS=1 (and KUBECONFIG) to run against a live cluster.");
                return;
            }

            var orch = CreateLiveOrchestrator();
            var instance = await orch.CreateContainerAsync(ServerSpec());
            try
            {
                Assert.AreEqual(ContainerInstanceStatus.Running, instance.Status);

                var request = new ContainerExecutionRequest
                {
                    InputData = "hello-plugin",
                    Timeout = TimeSpan.FromSeconds(30)
                };
                request.ExecutionConfiguration["command"] =
                    new List<string> { "/bin/sh", "-c", "cat; echo errline >&2; exit 3" };

                var result = await orch.ExecuteAsync(instance, request);

                Assert.IsFalse(result.Success, $"stderr: {result.Error}");
                Assert.AreEqual(3, result.ExitCode);
                StringAssert.Contains(result.Output, "hello-plugin");
                StringAssert.Contains(result.Error, "errline");
            }
            finally
            {
                await orch.DestroyContainerAsync(instance);
            }
        }

        [TestMethod]
        public async Task Live_ExecuteAsync_SuccessCase_ExitZero()
        {
            if (!Enabled)
            {
                Assert.Inconclusive($"Set CRPCF_K8S_LIVE_TESTS=1 (and KUBECONFIG) to run against a live cluster.");
                return;
            }

            var orch = CreateLiveOrchestrator();
            var instance = await orch.CreateContainerAsync(ServerSpec());
            try
            {
                var request = new ContainerExecutionRequest
                {
                    InputData = "payload-123",
                    Timeout = TimeSpan.FromSeconds(30)
                };
                request.ExecutionConfiguration["command"] =
                    new List<string> { "/bin/sh", "-c", "cat" };

                var result = await orch.ExecuteAsync(instance, request);

                Assert.IsTrue(result.Success, $"error: {result.Error}");
                Assert.AreEqual(0, result.ExitCode);
                StringAssert.Contains(result.Output, "payload-123");
            }
            finally
            {
                await orch.DestroyContainerAsync(instance);
            }
        }

        [TestMethod]
        public async Task Live_CreateContainerAsync_BatchPod_CompletesWithStoppedStatus()
        {
            if (!Enabled)
            {
                Assert.Inconclusive($"Set CRPCF_K8S_LIVE_TESTS=1 (and KUBECONFIG) to run against a live cluster.");
                return;
            }

            var orch = CreateLiveOrchestrator();
            var spec = ServerSpec();
            spec.Labels["crpcf.plugin-name"] = "live-batch";
            spec.Command = new List<string> { "/bin/sh", "-c", "echo batch-done" };

            var instance = await orch.CreateContainerAsync(spec);
            try
            {
                Assert.AreEqual(ContainerInstanceStatus.Stopped, instance.Status,
                    "a completing (batch-style) pod must return Stopped, not a Ready-timeout");

                var status = await orch.GetStatusAsync(instance);
                Assert.AreEqual(ContainerInstanceStatus.Stopped, status.Status);
            }
            finally
            {
                await orch.DestroyContainerAsync(instance);
            }
        }
    }
}
