using DevelApp.RuntimePluggableClassFactory.FilePlugin;
using DevelApp.RuntimePluggableClassFactory.Security;
using PluginImplementations;
using System;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace RuntimePluggableClassFactory.Test
{
    /// <summary>
    /// Regression tests for the bare-DLL multi-file plugin layout (PJR #40):
    /// a plugin assembly plus one or more PRIVATE dependency DLLs staged in
    /// the plugin subfolder, WITHOUT a .deps.json and WITHOUT copies of the
    /// host contract assemblies.
    ///
    /// Before the fix, the collectible PluginLoadContext could only resolve
    /// dependencies through AssemblyDependencyResolver (a no-op without a
    /// deps.json), so binding fell through to the Default context, which only
    /// probes the host application directory: the plugin died in security
    /// validation with SEC998 ("Unable to load one or more of the requested
    /// types") and its executors never registered.
    ///
    /// The context must now probe the plugin folder for dependency DLLs while
    /// the host contract assemblies (the plugin interface T and the
    /// IPluginClass base contract) keep binding to the host copy.
    /// </summary>
    public class MultiFilePluginTests
    {
        private const string MultiFilePluginFolderName = "PluginImplementations_MultiFile";
        private const string MultiFilePluginTypeName = "MultiFileSpecificClassImpl";

        private readonly string _pluginPath;
        private readonly Uri _pluginUri;
        private readonly ITestOutputHelper _output;

        public MultiFilePluginTests(ITestOutputHelper output)
        {
            _output = output;
            string pathString = ".." + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + "PluginFolder";
            string assemblyPath = GetType().Assembly.Location;
            _pluginPath = Path.GetFullPath(pathString, assemblyPath);
            _pluginUri = new Uri(_pluginPath);
        }

        [Fact]
        public async Task MultiFilePlugin_WithoutDepsJson_LoadsAndExecutes()
        {
            // Arrange: the staged folder holds exactly the plugin DLL plus its
            // private dependency DLL - no .deps.json, no host contract copies.
            string stagedFolder = Path.Combine(_pluginPath, MultiFilePluginFolderName);
            Assert.True(Directory.Exists(stagedFolder), $"Staged multi-file plugin folder is missing: {stagedFolder}");
            Assert.True(
                File.Exists(Path.Combine(stagedFolder, "PluginImplementations_MultiFile.dll")),
                "The plugin DLL is not staged (did the fixture project's post-build step run?)");
            Assert.True(
                File.Exists(Path.Combine(stagedFolder, "PluginImplementations_MultiFileDependency.dll")),
                "The private dependency DLL is not staged (did the fixture project's post-build step run?)");
            Assert.False(
                File.Exists(Path.Combine(stagedFolder, "PluginImplementations.dll")),
                "The host contract assembly must not be staged in a plugin folder");
            Assert.False(
                Directory.EnumerateFiles(stagedFolder, "*.deps.json").Any(),
                "This fixture deliberately ships no .deps.json");

            var loader = new FilePluginLoader<ISpecificInterface>(
                _pluginUri,
                new DefaultPluginSecurityValidator(PluginSecuritySettings.CreateDefault()));

            bool invalidSecurityResult = false;
            loader.SecurityValidationFailed += (sender, args) =>
            {
                _output.WriteLine(
                    $"SecurityValidationFailed: {args.PluginFolder} valid={args.ValidationResult?.IsValid} risk={args.ValidationResult?.RiskLevel}");
                if (args.ValidationResult?.IsValid == false)
                {
                    invalidSecurityResult = true;
                }
            };

            // Act
            var plugins = await loader.ListAllPossiblePluginsAsync();
            var plugin = plugins.FirstOrDefault(p => p.PluginName.ToString() == MultiFilePluginTypeName);

            // Assert: the plugin was discovered (FirstOrDefault over a value
            // tuple boxes, so assert on the tuple content, not on null).
            Assert.True(
                plugin.Type != null && plugin.Type.Name == MultiFilePluginTypeName,
                "The multi-file plugin was not discovered: its dependency DLLs could not be resolved from the plugin folder and security validation rejected it (SEC998, PJR #40)");
            Assert.False(
                invalidSecurityResult,
                "The multi-file plugin must not be rejected by security validation");

            var instance = (ISpecificInterface)Activator.CreateInstance(plugin.Type);
            Assert.NotNull(instance);

            // Executing through the private dependency proves it was resolved
            // from the plugin folder AND actually loaded.
            Assert.True(instance.Execute("MultiFileMonster"));
            Assert.False(instance.Execute("Monster"));
        }

        [Fact]
        public async Task MultiFilePlugin_HostContractIdentityIsPreserved()
        {
            // Arrange
            var loader = new FilePluginLoader<ISpecificInterface>(_pluginUri);

            // Act
            var plugins = await loader.ListAllPossiblePluginsAsync();
            var plugin = plugins.FirstOrDefault(p => p.PluginName.ToString() == MultiFilePluginTypeName);
            Assert.True(
                plugin.Type != null && plugin.Type.Name == MultiFilePluginTypeName,
                "The multi-file plugin was not discovered (PJR #40)");

            // The implemented host contract is the HOST's type instance, not
            // a copy loaded from the plugin folder.
            Assert.NotNull(
                plugin.Type.GetInterfaces().FirstOrDefault(i => i == typeof(ISpecificInterface)));

            // The plugin assembly itself must live in a COLLECTIBLE context,
            // not the Default ALC: isolation and unloadability are preserved.
            AssemblyLoadContext context = AssemblyLoadContext.GetLoadContext(plugin.Type.Assembly);
            Assert.NotNull(context);
            Assert.NotSame(AssemblyLoadContext.Default, context);
        }

        [Fact]
        public async Task MultiFilePlugin_PrivateDependencyLoadsIntoThePluginContext()
        {
            // Arrange. NOTE: this test must NOT reference the dependency
            // assembly at compile time - a test-host reference would load it
            // into the Default ALC and let the plugin bind the HOST copy
            // instead of exercising the folder probe. Everything is asserted
            // through reflection over the plugin type.
            var loader = new FilePluginLoader<ISpecificInterface>(_pluginUri);

            // Act
            var plugins = await loader.ListAllPossiblePluginsAsync();
            var plugin = plugins.FirstOrDefault(p => p.PluginName.ToString() == MultiFilePluginTypeName);
            Assert.True(
                plugin.Type != null && plugin.Type.Name == MultiFilePluginTypeName,
                "The multi-file plugin was not discovered (PJR #40)");

            object instance = Activator.CreateInstance(plugin.Type);
            Assert.NotNull(instance);

            // The private dependency contract the plugin implements
            // (IExtendedSpecificInterface) comes from the dependency assembly:
            // reaching it proves the sibling DLL was probed from the plugin
            // folder and loaded into the plugin's OWN collectible context,
            // not pinned in the Default ALC.
            Type extendedInterface = plugin.Type.GetInterfaces()
                .FirstOrDefault(i => i.Name == "IExtendedSpecificInterface");
            Assert.True(
                extendedInterface != null,
                "The plugin's private dependency interface was not resolved");
            Assert.NotSame(
                AssemblyLoadContext.Default,
                AssemblyLoadContext.GetLoadContext(extendedInterface.Assembly));

            // Executing the dependency-backed member works end to end.
            var dependencyNameProperty = plugin.Type.GetProperty("DependencyName");
            Assert.True(dependencyNameProperty != null, "DependencyName property not found on the plugin");
            Assert.Equal(
                "PluginImplementations_MultiFileDependency",
                (string)dependencyNameProperty.GetValue(instance));
        }
    }
}
