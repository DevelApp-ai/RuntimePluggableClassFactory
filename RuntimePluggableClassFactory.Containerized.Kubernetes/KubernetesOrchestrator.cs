using DevelApp.RuntimePluggableClassFactory.Containerized.Interfaces;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DevelApp.RuntimePluggableClassFactory.Containerized.Kubernetes
{
    /// <summary>
    /// Kubernetes implementation of container orchestrator
    /// </summary>
    public class KubernetesOrchestrator : IContainerOrchestrator
    {
        private const string ContainerName = "plugin";

        private readonly IKubernetes _client;
        private readonly KubernetesOrchestratorOptions _options;
        private readonly ILogger<KubernetesOrchestrator> _logger;

        public string PlatformName => "Kubernetes";

        public KubernetesOrchestrator(
            IKubernetes client,
            IOptions<KubernetesOrchestratorOptions> options,
            ILogger<KubernetesOrchestrator> logger)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task<ContainerInstance> CreateContainerAsync(
            ContainerSpec spec,
            CancellationToken cancellationToken = default)
        {
            string podName = string.Empty;
            V1Pod? pod;

            try
            {
                podName = GeneratePodName(spec);
                pod = CreatePodDefinition(spec, podName);

                await CreatePodAsync(pod, cancellationToken);

                _logger.LogInformation("Created pod {PodName} in namespace {Namespace}",
                    podName, _options.Namespace);

                // Wait until the pod is ready (long-running server style) or has
                // reached a terminal phase: batch-style plugin pods complete and
                // reach Succeeded without ever reporting the Ready condition.
                var finalPod = await WaitForPodReadyOrTerminalAsync(podName, cancellationToken);

                return new KubernetesContainerInstance
                {
                    Id = podName,
                    PodName = podName,
                    Namespace = _options.Namespace,
                    CreatedAt = DateTime.UtcNow,
                    Status = MapPodStatusToContainerStatus(finalPod.Status?.Phase),
                    Labels = spec.Labels
                };
            }
            catch (ContainerOrchestrationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to create pod {PodName}", podName);
                throw new ContainerOrchestrationException($"Failed to create container: {ex.Message}", ex);
            }
        }

        public async Task<ContainerExecutionResult> ExecuteAsync(
            ContainerInstance container,
            ContainerExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            if (container is not KubernetesContainerInstance k8sContainer)
                throw new ArgumentException("Invalid container instance type");

            var stopwatch = Stopwatch.StartNew();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (request.Timeout > TimeSpan.Zero)
            {
                timeoutCts.CancelAfter(request.Timeout);
            }

            try
            {
                var execCommand = BuildExecutionCommand(request);

                var execResult = await ExecInPodAsync(
                    k8sContainer, execCommand, request.InputData ?? string.Empty, timeoutCts.Token);

                stopwatch.Stop();

                return new ContainerExecutionResult
                {
                    Success = execResult.ExitCode == 0,
                    Output = execResult.Output,
                    Error = execResult.ExitCode == 0
                        ? execResult.Error
                        : (string.IsNullOrEmpty(execResult.Error)
                            ? $"Plugin process exited with code {execResult.ExitCode}"
                            : execResult.Error),
                    ExitCode = execResult.ExitCode,
                    ExecutionTime = stopwatch.Elapsed
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                stopwatch.Stop();
                throw;
            }
            catch (OperationCanceledException)
            {
                stopwatch.Stop();
                _logger.LogWarning("Execution in pod {PodName} timed out after {Timeout}",
                    k8sContainer.PodName, request.Timeout);

                return new ContainerExecutionResult
                {
                    Success = false,
                    Error = $"Execution timed out after {request.Timeout}",
                    ExitCode = -1,
                    ExecutionTime = stopwatch.Elapsed
                };
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                _logger.LogError(ex, "Failed to execute command in pod {PodName}",
                    k8sContainer.PodName);

                return new ContainerExecutionResult
                {
                    Success = false,
                    Error = ex.Message,
                    ExitCode = -1,
                    ExecutionTime = stopwatch.Elapsed
                };
            }
        }

        public async Task<ContainerStatus> GetStatusAsync(
            ContainerInstance container,
            CancellationToken cancellationToken = default)
        {
            if (container is not KubernetesContainerInstance k8sContainer)
                throw new ArgumentException("Invalid container instance type");

            try
            {
                var pod = await ReadPodAsync(k8sContainer.PodName, cancellationToken);

                var status = MapPodStatusToContainerStatus(pod.Status?.Phase);

                return new ContainerStatus
                {
                    Status = status,
                    StatusMessage = pod.Status?.Message ?? string.Empty,
                    LastUpdated = DateTime.UtcNow,
                    AdditionalInfo = new Dictionary<string, object>
                    {
                        ["podPhase"] = pod.Status?.Phase ?? "Unknown",
                        ["nodeName"] = pod.Spec?.NodeName ?? string.Empty
                    }
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to get status for pod {PodName}", k8sContainer.PodName);
                return new ContainerStatus
                {
                    Status = ContainerInstanceStatus.Unknown,
                    StatusMessage = ex.Message,
                    LastUpdated = DateTime.UtcNow
                };
            }
        }

        public async Task DestroyContainerAsync(
            ContainerInstance container,
            CancellationToken cancellationToken = default)
        {
            if (container is not KubernetesContainerInstance k8sContainer)
                throw new ArgumentException("Invalid container instance type");

            try
            {
                await DeletePodAsync(k8sContainer.PodName, cancellationToken);

                _logger.LogInformation("Deleted pod {PodName} from namespace {Namespace}",
                    k8sContainer.PodName, k8sContainer.Namespace);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to delete pod {PodName}", k8sContainer.PodName);
                throw;
            }
        }

        public async Task<IEnumerable<ContainerInstance>> ListContainersAsync(
            ContainerListOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var labelSelector = options?.LabelSelector != null
                    ? string.Join(",", options.LabelSelector.Select(kv => $"{kv.Key}={kv.Value}"))
                    : "crpcf.plugin=true";

                var pods = await ListPodsAsync(labelSelector, cancellationToken);

                return pods.Items.Select(pod => new KubernetesContainerInstance
                {
                    Id = pod.Metadata.Name,
                    PodName = pod.Metadata.Name,
                    Namespace = pod.Metadata.NamespaceProperty,
                    CreatedAt = pod.Metadata.CreationTimestamp ?? DateTime.MinValue,
                    Status = MapPodStatusToContainerStatus(pod.Status?.Phase),
                    Labels = pod.Metadata.Labels?.ToDictionary(kv => kv.Key, kv => kv.Value) ?? new Dictionary<string, string>()
                }).Cast<ContainerInstance>();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to list containers");
                return Array.Empty<ContainerInstance>();
            }
        }

        private V1Pod CreatePodDefinition(ContainerSpec spec, string podName)
        {
            return new V1Pod
            {
                Metadata = new V1ObjectMeta
                {
                    Name = podName,
                    NamespaceProperty = _options.Namespace,
                    Labels = new Dictionary<string, string>(spec.Labels)
                    {
                        ["crpcf.plugin"] = "true",
                        ["crpcf.created-by"] = "crpcf-orchestrator"
                    }
                },
                Spec = new V1PodSpec
                {
                    RestartPolicy = "Never",
                    ServiceAccountName = _options.ServiceAccount,
                    SecurityContext = new V1PodSecurityContext
                    {
                        RunAsNonRoot = spec.Security.RunAsNonRoot,
                        FsGroup = 65534 // nobody group
                    },
                    Containers = new List<V1Container>
                    {
                        new V1Container
                        {
                            Name = ContainerName,
                            Image = $"{spec.ImageName}:{spec.ImageTag}",
                            ImagePullPolicy = "Always",
                            Command = spec.Command.Count > 0 ? spec.Command.ToList() : null,
                            Args = spec.Args.Count > 0 ? spec.Args.ToList() : null,
                            Env = spec.EnvironmentVariables.Select(kv =>
                                new V1EnvVar { Name = kv.Key, Value = kv.Value }).ToList(),
                            Resources = new V1ResourceRequirements
                            {
                                Limits = new Dictionary<string, ResourceQuantity>
                                {
                                    ["memory"] = new ResourceQuantity($"{spec.Resources.MemoryLimitBytes}"),
                                    ["cpu"] = new ResourceQuantity($"{spec.Resources.CpuLimit}")
                                },
                                Requests = new Dictionary<string, ResourceQuantity>
                                {
                                    ["memory"] = new ResourceQuantity($"{spec.Resources.MemoryLimitBytes / 2}"),
                                    ["cpu"] = new ResourceQuantity($"{spec.Resources.CpuLimit / 2}")
                                }
                            },
                            SecurityContext = new V1SecurityContext
                            {
                                ReadOnlyRootFilesystem = spec.Security.ReadOnlyFileSystem,
                                RunAsNonRoot = spec.Security.RunAsNonRoot,
                                RunAsUser = spec.Security.RunAsUser,
                                AllowPrivilegeEscalation = spec.Security.AllowPrivilegeEscalation,
                                Capabilities = new V1Capabilities
                                {
                                    Drop = new List<string> { "ALL" },
                                    Add = spec.Security.AllowedCapabilities.ToList()
                                }
                            }
                        }
                    }
                }
            };
        }

        private async Task<V1Pod> WaitForPodReadyOrTerminalAsync(string podName, CancellationToken cancellationToken)
        {
            for (int attempt = 0; attempt < _options.PodReadyMaxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    var pod = await ReadPodAsync(podName, cancellationToken);

                    var failure = GetPodFailure(pod);
                    if (failure != null)
                    {
                        throw new ContainerOrchestrationException($"Pod {podName} failed to start: {failure}");
                    }

                    if (pod.Status?.Phase == "Succeeded")
                    {
                        _logger.LogInformation("Pod {PodName} completed (phase Succeeded)", podName);
                        return pod;
                    }

                    if (IsPodReady(pod))
                    {
                        _logger.LogInformation("Pod {PodName} is ready", podName);
                        return pod;
                    }
                }
                catch (Exception ex) when (!(ex is ContainerOrchestrationException))
                {
                    _logger.LogWarning(ex, "Error checking pod status, attempt {Attempt}", attempt + 1);
                }

                await Task.Delay(_options.PodReadyPollIntervalMs, cancellationToken);
            }

            throw new ContainerOrchestrationException($"Timeout waiting for pod {podName} to become ready or complete");
        }

        private static bool IsPodReady(V1Pod pod)
        {
            return pod.Status?.Conditions?.Any(c =>
                c.Type == "Ready" && c.Status == "True") == true;
        }

        private static string? GetPodFailure(V1Pod pod)
        {
            var status = pod.Status;
            if (status == null)
            {
                return null;
            }

            if (status.Phase == "Failed")
            {
                return $"phase=Failed reason={status.Reason} message={status.Message}";
            }

            if (status.Phase == "Pending" && !string.IsNullOrEmpty(status.Reason))
            {
                return $"reason={status.Reason} message={status.Message}";
            }

            foreach (var containerStatus in status.ContainerStatuses ?? new List<V1ContainerStatus>())
            {
                var waiting = containerStatus.State?.Waiting;
                if (waiting?.Reason is "ErrImagePull" or "ImagePullBackOff" or "InvalidImageName"
                    or "ErrImageNeverPull" or "CreateContainerError" or "CreateContainerConfigError"
                    or "RunContainerError" or "CrashLoopBackOff")
                {
                    return $"container {containerStatus.Name} waiting: {waiting.Reason}: {waiting.Message}";
                }

                var terminated = containerStatus.State?.Terminated;
                if (terminated != null && terminated.ExitCode != 0)
                {
                    return $"container {containerStatus.Name} terminated: exitCode={terminated.ExitCode} reason={terminated.Reason} message={terminated.Message}";
                }
            }

            return null;
        }

        private static string GeneratePodName(ContainerSpec spec)
        {
            var prefix = spec.Labels.TryGetValue("crpcf.plugin-name", out var pluginName)
                && !string.IsNullOrWhiteSpace(pluginName)
                ? $"plugin-{pluginName}"
                : "plugin";

            // Pod names must be DNS-1123 subdomains (lowercase alphanumerics,
            // '-' and '.', starting/ending alphanumeric); the plugin-name label
            // flows into the name, so sanitize it. The prefix is capped so the
            // "-{32-char guid}" suffix always fits within the 63-char limit.
            var sanitized = SanitizeDns1123(prefix);
            if (sanitized.Length > 30)
            {
                sanitized = sanitized[..30].TrimEnd('-', '.');
                if (sanitized.Length == 0)
                {
                    sanitized = "plugin";
                }
            }

            return $"{sanitized}-{Guid.NewGuid():N}"; // K8s name limit: 63 chars
        }

        private static string SanitizeDns1123(string value)
        {
            var sb = new StringBuilder(value.Length);
            foreach (var c in value.ToLowerInvariant())
            {
                sb.Append(c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '.'
                    ? c
                    : '-');
            }

            var result = sb.ToString().Trim('-', '.');
            return result.Length > 0 ? result : "plugin";
        }

        private static IList<string> BuildExecutionCommand(ContainerExecutionRequest request)
        {
            if (request.ExecutionConfiguration.TryGetValue("command", out var value)
                && value is IEnumerable<string> configured && configured.Any())
            {
                return configured.ToList();
            }

            // Default plugin protocol: the consumer-provided plugin-executor
            // entrypoint reads InputData from stdin and writes the execution
            // result to stdout, errors to stderr.
            return new List<string> { "/app/plugin-executor" };
        }

        /// <summary>
        /// Executes a command in the plugin container over the Kubernetes exec API
        /// (WebSocket transport, v4.channel.k8s.io channel-multiplexed subprotocol).
        /// <paramref name="inputData"/> is written to the
        /// process stdin; stdout/stderr are captured and the process exit code is
        /// returned. Virtual so tests and local harnesses can substitute a fake
        /// transport without a cluster.
        /// </summary>
        protected virtual async Task<PodExecResult> ExecInPodAsync(
            KubernetesContainerInstance container,
            IList<string> command,
            string inputData,
            CancellationToken cancellationToken)
        {
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();

            var exitCode = await _client.NamespacedPodExecAsync(
                container.PodName,
                container.Namespace,
                ContainerName,
                command,
                tty: false,
                async (stdIn, stdOut, stdErr) =>
                {
                    var input = Encoding.UTF8.GetBytes(inputData);
                    if (input.Length > 0)
                    {
                        await stdIn.WriteAsync(input, 0, input.Length, cancellationToken);
                        await stdIn.FlushAsync(cancellationToken);
                    }

                    await Task.WhenAll(
                        CopyToStringAsync(stdOut, stdout, cancellationToken),
                        CopyToStringAsync(stdErr, stderr, cancellationToken));
                },
                cancellationToken);

            return new PodExecResult
            {
                ExitCode = exitCode,
                Output = stdout.ToString(),
                Error = stderr.ToString()
            };
        }

        private static async Task CopyToStringAsync(Stream stream, StringBuilder target, CancellationToken cancellationToken)
        {
            var buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
            {
                target.Append(Encoding.UTF8.GetString(buffer, 0, read));
            }
        }

        protected virtual Task<V1Pod> CreatePodAsync(V1Pod pod, CancellationToken cancellationToken)
            => _client.CoreV1.CreateNamespacedPodAsync(pod, _options.Namespace, cancellationToken: cancellationToken);

        protected virtual Task<V1Pod> ReadPodAsync(string podName, CancellationToken cancellationToken)
            => _client.CoreV1.ReadNamespacedPodAsync(podName, _options.Namespace, cancellationToken: cancellationToken);

        protected virtual Task DeletePodAsync(string podName, CancellationToken cancellationToken)
            => _client.CoreV1.DeleteNamespacedPodAsync(podName, _options.Namespace, cancellationToken: cancellationToken);

        protected virtual Task<V1PodList> ListPodsAsync(string labelSelector, CancellationToken cancellationToken)
            => _client.CoreV1.ListNamespacedPodAsync(
                namespaceParameter: _options.Namespace,
                labelSelector: labelSelector,
                cancellationToken: cancellationToken);

        private static ContainerInstanceStatus MapPodStatusToContainerStatus(string? podPhase)
        {
            return podPhase switch
            {
                "Pending" => ContainerInstanceStatus.Creating,
                "Running" => ContainerInstanceStatus.Running,
                "Succeeded" => ContainerInstanceStatus.Stopped,
                "Failed" => ContainerInstanceStatus.Failed,
                _ => ContainerInstanceStatus.Unknown
            };
        }
    }

    /// <summary>
    /// Kubernetes container instance
    /// </summary>
    public class KubernetesContainerInstance : ContainerInstance
    {
        public string PodName { get; set; } = string.Empty;
        public string Namespace { get; set; } = string.Empty;
        public override string Platform => "Kubernetes";
    }

    /// <summary>
    /// Kubernetes orchestrator configuration options
    /// </summary>
    public class KubernetesOrchestratorOptions
    {
        public string Namespace { get; set; } = "crpcf-plugins";
        public string ServiceAccount { get; set; } = "crpcf-sa";
        public string? ImagePullSecret { get; set; }
        public Dictionary<string, string> NodeSelector { get; set; } = new();
        public Dictionary<string, string> Tolerations { get; set; } = new();
        /// <summary>
        /// Max status polls while waiting for a pod to become ready or reach a
        /// terminal phase (default 30).
        /// </summary>
        public int PodReadyMaxAttempts { get; set; } = 30;
        /// <summary>
        /// Delay between pod status polls in milliseconds (default 2000).
        /// </summary>
        public int PodReadyPollIntervalMs { get; set; } = 2000;
    }

    /// <summary>
    /// Container orchestration exception
    /// </summary>
    public class ContainerOrchestrationException : Exception
    {
        public ContainerOrchestrationException(string message) : base(message) { }
        public ContainerOrchestrationException(string message, Exception innerException) : base(message, innerException) { }
    }

    /// <summary>
    /// Raw result of a Kubernetes exec call: process exit code plus captured
    /// stdout/stderr.
    /// </summary>
    public class PodExecResult
    {
        public int ExitCode { get; set; }
        public string Output { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
    }
}