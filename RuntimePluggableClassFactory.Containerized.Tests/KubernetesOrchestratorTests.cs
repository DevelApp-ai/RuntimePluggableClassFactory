using DevelApp.RuntimePluggableClassFactory.Containerized.Interfaces;
using DevelApp.RuntimePluggableClassFactory.Containerized.Kubernetes;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RuntimePluggableClassFactory.Containerized.Tests
{
    /// <summary>
    /// Hermetic tests for the shipped KubernetesOrchestrator (issues #56/#57):
    /// real exec wiring is verified by mocking IKubernetes.NamespacedPodExecAsync
    /// (the WebSocket exec entry point), pod lifecycle by a fake cluster behind the
    /// orchestrator's virtual transport wrappers. No cluster, no network.
    /// </summary>
    [TestClass]
    public class KubernetesOrchestratorTests
    {
        private static KubernetesOrchestratorOptions FastOptions() => new()
        {
            Namespace = "test-ns",
            PodReadyMaxAttempts = 5,
            PodReadyPollIntervalMs = 1
        };

        private static ContainerSpec CreateSpec() => new()
        {
            ImageName = "crpcf/plugin-runtime",
            ImageTag = "1.0.0",
            Labels = new Dictionary<string, string> { ["crpcf.plugin-name"] = "demo" }
        };

        private static V1Pod PodWithPhase(string phase, string? reason = null) => new()
        {
            Status = new V1PodStatus { Phase = phase, Reason = reason }
        };

        private static V1Pod ReadyRunningPod() => new()
        {
            Status = new V1PodStatus
            {
                Phase = "Running",
                Conditions = new List<V1PodCondition>
                {
                    new() { Type = "Ready", Status = "True" }
                }
            }
        };

        private static V1Pod CreateContainerErrorPod() => new()
        {
            Status = new V1PodStatus
            {
                Phase = "Pending",
                Reason = "CreateContainerError",
                ContainerStatuses = new List<V1ContainerStatus>
                {
                    new()
                    {
                        Name = "plugin",
                        State = new V1ContainerState
                        {
                            Waiting = new V1ContainerStateWaiting
                            {
                                Reason = "CreateContainerError",
                                Message = "root user is not allowed"
                            }
                        }
                    }
                }
            }
        };

        private sealed class FakeClusterOrchestrator : KubernetesOrchestrator
        {
            public V1Pod? CreatedPod;
            public List<V1Pod> ReadSequence = new();
            public int ReadCount;

            public FakeClusterOrchestrator(KubernetesOrchestratorOptions options)
                : base(new Mock<IKubernetes>().Object, Options.Create(options),
                    NullLogger<KubernetesOrchestrator>.Instance)
            {
            }

            protected override Task<V1Pod> CreatePodAsync(V1Pod pod, CancellationToken cancellationToken)
            {
                CreatedPod = pod;
                return Task.FromResult(pod);
            }

            protected override Task<V1Pod> ReadPodAsync(string podName, CancellationToken cancellationToken)
            {
                ReadCount++;
                var index = Math.Min(ReadCount - 1, ReadSequence.Count - 1);
                return Task.FromResult(ReadSequence[index]);
            }
        }

        private sealed class OtherContainerInstance : ContainerInstance
        {
            public override string Platform => "Other";
        }

        // ------------------------------------------------------------------
        // Issue #57: CreateContainerAsync / pod model
        // ------------------------------------------------------------------

        [TestMethod]
        public async Task CreateContainerAsync_CompletingBatchPod_ReturnsStoppedNotTimeout()
        {
            var orch = new FakeClusterOrchestrator(FastOptions());
            orch.ReadSequence.Add(PodWithPhase("Pending"));
            orch.ReadSequence.Add(PodWithPhase("Succeeded"));

            var instance = await orch.CreateContainerAsync(CreateSpec());

            Assert.AreEqual(ContainerInstanceStatus.Stopped, instance.Status);
            Assert.IsTrue(instance.Id.StartsWith("plugin-demo-", StringComparison.Ordinal));
        }

        [TestMethod]
        public async Task CreateContainerAsync_ReadyLongRunningPod_ReturnsRunning()
        {
            var orch = new FakeClusterOrchestrator(FastOptions());
            orch.ReadSequence.Add(PodWithPhase("Pending"));
            orch.ReadSequence.Add(ReadyRunningPod());

            var instance = await orch.CreateContainerAsync(CreateSpec());

            Assert.AreEqual(ContainerInstanceStatus.Running, instance.Status);
        }

        [TestMethod]
        public async Task CreateContainerAsync_CreateContainerError_FailsFastWithReason()
        {
            var orch = new FakeClusterOrchestrator(FastOptions());
            orch.ReadSequence.Add(CreateContainerErrorPod());

            var ex = await Assert.ThrowsExceptionAsync<ContainerOrchestrationException>(
                () => orch.CreateContainerAsync(CreateSpec()));

            StringAssert.Contains(ex.Message, "CreateContainerError");
            Assert.AreEqual(1, orch.ReadCount, "failure must be detected on the first poll, not after the full timeout");
        }

        [TestMethod]
        public async Task CreateContainerAsync_FailedPhase_ThrowsWithReason()
        {
            var orch = new FakeClusterOrchestrator(FastOptions());
            orch.ReadSequence.Add(PodWithPhase("Failed", reason: "Evicted"));

            var ex = await Assert.ThrowsExceptionAsync<ContainerOrchestrationException>(
                () => orch.CreateContainerAsync(CreateSpec()));

            StringAssert.Contains(ex.Message, "phase=Failed");
            StringAssert.Contains(ex.Message, "Evicted");
        }

        [TestMethod]
        public async Task CreateContainerAsync_NeverReadyNorTerminal_TimesOut()
        {
            var orch = new FakeClusterOrchestrator(FastOptions());
            for (int i = 0; i < 5; i++)
            {
                orch.ReadSequence.Add(PodWithPhase("Pending"));
            }

            var ex = await Assert.ThrowsExceptionAsync<ContainerOrchestrationException>(
                () => orch.CreateContainerAsync(CreateSpec()));

            StringAssert.Contains(ex.Message, "Timeout");
            Assert.AreEqual(5, orch.ReadCount);
        }

        [TestMethod]
        public async Task CreateContainerAsync_AppliesCommandArgsAndSecurityOverrides()
        {
            var orch = new FakeClusterOrchestrator(FastOptions());
            orch.ReadSequence.Add(PodWithPhase("Succeeded"));

            var spec = CreateSpec();
            spec.Command = new List<string> { "/bin/sh" };
            spec.Args = new List<string> { "-c", "echo batch-done" };
            spec.Security = new ContainerSecurity
            {
                RunAsNonRoot = false,
                ReadOnlyFileSystem = false,
                RunAsUser = 65534
            };

            await orch.CreateContainerAsync(spec);

            var container = orch.CreatedPod!.Spec!.Containers.Single();
            CollectionAssert.AreEqual(new List<string> { "/bin/sh" }, container.Command!.ToList());
            CollectionAssert.AreEqual(new List<string> { "-c", "echo batch-done" }, container.Args!.ToList());
            Assert.AreEqual("Never", orch.CreatedPod.Spec.RestartPolicy);
            Assert.IsFalse(container.SecurityContext!.RunAsNonRoot);
            Assert.IsFalse(container.SecurityContext.ReadOnlyRootFilesystem);
            Assert.AreEqual(65534L, container.SecurityContext.RunAsUser);
        }

        [TestMethod]
        public async Task CreateContainerAsync_DefaultSpec_LeavesImageEntrypointUnchanged()
        {
            var orch = new FakeClusterOrchestrator(FastOptions());
            orch.ReadSequence.Add(PodWithPhase("Succeeded"));

            await orch.CreateContainerAsync(CreateSpec());

            var container = orch.CreatedPod!.Spec!.Containers.Single();
            Assert.IsNull(container.Command);
            Assert.IsNull(container.Args);
            Assert.IsTrue(container.SecurityContext!.RunAsNonRoot);
            Assert.IsTrue(container.SecurityContext.ReadOnlyRootFilesystem);
            Assert.IsNull(container.SecurityContext.RunAsUser);
        }

        // ------------------------------------------------------------------
        // Issue #59: pod-name generation (DNS-1123, 63-char cap, wrapping)
        // ------------------------------------------------------------------

        private static bool IsDns1123Subdomain(string name) =>
            Regex.IsMatch(name, "^[a-z0-9]([-a-z0-9.]*[a-z0-9])?$");

        [TestMethod]
        public async Task CreateContainerAsync_ShortPluginName_ReturnsInstanceWithValidPodName()
        {
            var orch = new FakeClusterOrchestrator(FastOptions());
            orch.ReadSequence.Add(PodWithPhase("Succeeded"));

            var instance = await orch.CreateContainerAsync(CreateSpec()); // label: demo

            Assert.IsTrue(IsDns1123Subdomain(instance.Id), $"pod name '{instance.Id}' is not DNS-1123");
            Assert.IsTrue(instance.Id.Length <= 63, $"pod name '{instance.Id}' exceeds 63 chars");
            Assert.IsTrue(instance.Id.StartsWith("plugin-demo-", StringComparison.Ordinal));
        }

        [TestMethod]
        public async Task CreateContainerAsync_LongPluginName_PodNameCappedAt63()
        {
            var orch = new FakeClusterOrchestrator(FastOptions());
            orch.ReadSequence.Add(PodWithPhase("Succeeded"));
            var spec = CreateSpec();
            spec.Labels["crpcf.plugin-name"] = new string('a', 80);

            var instance = await orch.CreateContainerAsync(spec);

            Assert.IsTrue(instance.Id.Length <= 63, $"pod name '{instance.Id}' exceeds 63 chars");
            Assert.IsTrue(IsDns1123Subdomain(instance.Id), $"pod name '{instance.Id}' is not DNS-1123");
            Assert.IsTrue(instance.Id.StartsWith("plugin-aaaa", StringComparison.Ordinal));
        }

        [TestMethod]
        public async Task CreateContainerAsync_InvalidCharsInPluginName_AreSanitizedToDns1123()
        {
            var orch = new FakeClusterOrchestrator(FastOptions());
            orch.ReadSequence.Add(PodWithPhase("Succeeded"));
            var spec = CreateSpec();
            spec.Labels["crpcf.plugin-name"] = "Harness_Web!! x";

            var instance = await orch.CreateContainerAsync(spec);

            Assert.IsTrue(IsDns1123Subdomain(instance.Id), $"pod name '{instance.Id}' is not DNS-1123");
            Assert.IsTrue(instance.Id.StartsWith("plugin-harness-web", StringComparison.Ordinal));
            Assert.IsFalse(Regex.IsMatch(instance.Id, "[_A-Z ]"), $"pod name '{instance.Id}' kept an invalid character");
        }

        [TestMethod]
        public async Task CreateContainerAsync_NoPluginNameLabel_UsesDefaultPrefix()
        {
            var orch = new FakeClusterOrchestrator(FastOptions());
            orch.ReadSequence.Add(PodWithPhase("Succeeded"));
            var spec = CreateSpec();
            spec.Labels.Remove("crpcf.plugin-name");

            var instance = await orch.CreateContainerAsync(spec);

            Assert.IsTrue(instance.Id.StartsWith("plugin-", StringComparison.Ordinal));
            Assert.IsTrue(IsDns1123Subdomain(instance.Id), $"pod name '{instance.Id}' is not DNS-1123");
        }

        [TestMethod]
        public async Task CreateContainerAsync_SpecFailure_SurfacesAsContainerOrchestrationException()
        {
            var orch = new FakeClusterOrchestrator(FastOptions());
            var spec = CreateSpec();
            spec.Labels = null!; // forces a failure inside pod-name/pod-definition generation

            var ex = await Assert.ThrowsExceptionAsync<ContainerOrchestrationException>(
                () => orch.CreateContainerAsync(spec));

            Assert.IsNotNull(ex.InnerException, "the raw exception must be preserved as InnerException");
        }

        // ------------------------------------------------------------------
        // Issue #56: ExecuteAsync over the real K8s exec API
        // ------------------------------------------------------------------

        private static Mock<IKubernetes> ExecMock(
            Func<ExecAsyncCallback, CancellationToken, Task<int>> run,
            Action<List<string>?>? onCommand = null)
        {
            var mock = new Mock<IKubernetes>();
            mock.Setup(m => m.NamespacedPodExecAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<IEnumerable<string>>(), It.IsAny<bool>(),
                    It.IsAny<ExecAsyncCallback>(), It.IsAny<CancellationToken>()))
                .Returns((string name, string ns, string container, IEnumerable<string> command,
                    bool tty, ExecAsyncCallback action, CancellationToken ct) =>
                {
                    onCommand?.Invoke(command.ToList());
                    return run(action, ct);
                });
            return mock;
        }

        private static KubernetesOrchestrator OrchestratorOver(Mock<IKubernetes> client)
            => new(client.Object, Options.Create(new KubernetesOrchestratorOptions { Namespace = "test-ns" }),
                NullLogger<KubernetesOrchestrator>.Instance);

        private static KubernetesContainerInstance Instance() => new()
        {
            Id = "p1",
            PodName = "p1",
            Namespace = "test-ns"
        };

        [TestMethod]
        public async Task ExecuteAsync_UsesK8sExecApi_SurfacesExitCodeStdoutStderrAndDeliversInputData()
        {
            List<string>? capturedCommand = null;
            string? capturedInput = null;
            var client = ExecMock(
                async (action, ct) =>
                {
                    using var stdin = new MemoryStream();
                    var stdout = new MemoryStream(Encoding.UTF8.GetBytes("{\"ok\":true}"));
                    var stderr = new MemoryStream(Encoding.UTF8.GetBytes("warn-line"));
                    await action(stdin, stdout, stderr);
                    capturedInput = Encoding.UTF8.GetString(stdin.ToArray());
                    return 0;
                },
                cmd => capturedCommand = cmd);

            var orch = OrchestratorOver(client);
            var result = await orch.ExecuteAsync(Instance(), new ContainerExecutionRequest
            {
                InputData = "{\"job\":42}",
                Timeout = TimeSpan.FromSeconds(5)
            });

            Assert.IsTrue(result.Success);
            Assert.AreEqual(0, result.ExitCode);
            Assert.AreEqual("{\"ok\":true}", result.Output);
            Assert.AreEqual("warn-line", result.Error);
            Assert.IsTrue(result.ExecutionTime >= TimeSpan.Zero);
            CollectionAssert.AreEqual(new List<string> { "/app/plugin-executor" }, capturedCommand!);
            Assert.AreEqual("{\"job\":42}", capturedInput, "InputData must reach the plugin over exec stdin");
            client.Verify(m => m.NamespacedPodExecAsync(
                "p1", "test-ns", "plugin",
                It.IsAny<IEnumerable<string>>(), false,
                It.IsAny<ExecAsyncCallback>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task ExecuteAsync_NonZeroExitCode_ReportsFailureWithStderr()
        {
            var client = ExecMock(
                async (action, ct) =>
                {
                    using var stdin = new MemoryStream();
                    var stdout = new MemoryStream();
                    var stderr = new MemoryStream(Encoding.UTF8.GetBytes("boom"));
                    await action(stdin, stdout, stderr);
                    return 3;
                });

            var orch = OrchestratorOver(client);
            var result = await orch.ExecuteAsync(Instance(), new ContainerExecutionRequest
            {
                InputData = "x",
                Timeout = TimeSpan.FromSeconds(5)
            });

            Assert.IsFalse(result.Success);
            Assert.AreEqual(3, result.ExitCode);
            Assert.AreEqual("boom", result.Error);
        }

        [TestMethod]
        public async Task ExecuteAsync_CommandOverrideFromExecutionConfiguration_IsUsed()
        {
            List<string>? capturedCommand = null;
            var client = ExecMock(
                async (action, ct) =>
                {
                    using var stdin = new MemoryStream();
                    await action(stdin, new MemoryStream(), new MemoryStream());
                    return 0;
                },
                cmd => capturedCommand = cmd);

            var orch = OrchestratorOver(client);
            var request = new ContainerExecutionRequest { Timeout = TimeSpan.FromSeconds(5) };
            request.ExecutionConfiguration["command"] = new List<string> { "/bin/sh", "-c", "cat" };

            var result = await orch.ExecuteAsync(Instance(), request);

            Assert.IsTrue(result.Success);
            CollectionAssert.AreEqual(new List<string> { "/bin/sh", "-c", "cat" }, capturedCommand!);
        }

        [TestMethod]
        public async Task ExecuteAsync_RequestTimeout_KillsExecAndReportsFailure()
        {
            var client = ExecMock(async (action, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return 0;
            });

            var orch = OrchestratorOver(client);
            var result = await orch.ExecuteAsync(Instance(), new ContainerExecutionRequest
            {
                InputData = "x",
                Timeout = TimeSpan.FromMilliseconds(100)
            });

            Assert.IsFalse(result.Success);
            Assert.AreEqual(-1, result.ExitCode);
            StringAssert.Contains(result.Error, "timed out");
        }

        [TestMethod]
        public async Task ExecuteAsync_ExecApiThrows_ReturnsFailedResultNotException()
        {
            var client = new Mock<IKubernetes>();
            client.Setup(m => m.NamespacedPodExecAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<IEnumerable<string>>(), It.IsAny<bool>(),
                    It.IsAny<ExecAsyncCallback>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("kubelet unreachable"));

            var orch = OrchestratorOver(client);
            var result = await orch.ExecuteAsync(Instance(), new ContainerExecutionRequest
            {
                InputData = "x",
                Timeout = TimeSpan.FromSeconds(5)
            });

            Assert.IsFalse(result.Success);
            Assert.AreEqual(-1, result.ExitCode);
            StringAssert.Contains(result.Error, "kubelet unreachable");
        }

        [TestMethod]
        public async Task ExecuteAsync_WrongInstanceType_ThrowsArgumentException()
        {
            var orch = OrchestratorOver(new Mock<IKubernetes>());

            await Assert.ThrowsExceptionAsync<ArgumentException>(
                () => orch.ExecuteAsync(new OtherContainerInstance(), new ContainerExecutionRequest()));
        }

        [TestMethod]
        public async Task GetStatusAsync_MapsPodPhaseToContainerStatus()
        {
            var orch = new FakeClusterOrchestrator(FastOptions());
            orch.ReadSequence.Add(PodWithPhase("Succeeded"));

            var status = await orch.GetStatusAsync(Instance());

            Assert.AreEqual(ContainerInstanceStatus.Stopped, status.Status);
            Assert.AreEqual("Succeeded", status.AdditionalInfo["podPhase"]);
        }
    }
}
