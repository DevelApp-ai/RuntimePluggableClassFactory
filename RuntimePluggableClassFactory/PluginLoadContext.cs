using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace DevelApp.RuntimePluggableClassFactory
{
    /// <summary>
    /// Collectible AssemblyLoadContext for plugin loading with unloading support
    /// Taken from the https://docs.microsoft.com/en-us/dotnet/core/tutorials/creating-app-with-plugin-support
    /// Enhanced for TDS requirements with collectible support.
    ///
    /// Managed dependency resolution order (PJR #40: bare-DLL multi-file
    /// plugins never loaded because the context could not resolve sibling
    /// DLLs staged in the plugin folder):
    /// 1. AssemblyDependencyResolver (.deps.json-guided; resolves NOTHING
    ///    when the plugin folder ships no deps.json - the documented
    ///    bare-DLL deployment shape)
    /// 2. host contract assemblies (the plugin interface T and the
    ///    IPluginClass base contract) always defer to the host's
    ///    AssemblyLoadContext so plugin types keep a single type identity
    ///    with the host
    /// 3. assemblies already loaded in the Default ALC defer to the host
    ///    (shared framework/library types keep one identity; a staged copy
    ///    of a host assembly never wins)
    /// 4. probe the plugin folder for SimpleName.dll - this is what makes
    ///    the multi-file layout (plugin DLL plus private dependency DLLs,
    ///    no deps.json) loadable
    /// 5. return null -> the Default ALC probes the host application
    ///    directory (the pre-existing behavior)
    /// </summary>
    internal class PluginLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;

        // Directory of the plugin. FilePluginLoader stages every plugin in
        // its own subfolder and passes that folder here; an assembly path is
        // also accepted.
        private readonly string _pluginDirectory;

        // Simple names of contract assemblies the HOST owns (typeof(T)'s
        // assembly and the IPluginClass base contract assembly). These must
        // always bind to the host copy so `typeof(T).IsAssignableFrom(pluginType)`
        // in the host and the plugin's implemented interface are the SAME type.
        private readonly HashSet<string> _hostContractAssemblyNames;

        // All files under the plugin folder (lazy, shared by the managed
        // probe index and the native library probe).
        private readonly Lazy<List<string>> _pluginFolderFiles;

        public PluginLoadContext(string pluginPath, IEnumerable<string?>? hostContractAssemblyNames = null)
            : base(isCollectible: true)
        {
            _resolver = new AssemblyDependencyResolver(pluginPath);

            _pluginDirectory = Directory.Exists(pluginPath)
                ? Path.GetFullPath(pluginPath)
                : Path.GetDirectoryName(Path.GetFullPath(pluginPath))!;

            _hostContractAssemblyNames = new HashSet<string>(
                (hostContractAssemblyNames ?? Enumerable.Empty<string?>())
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Select(name => name!),
                StringComparer.OrdinalIgnoreCase);

            _pluginFolderFiles = new Lazy<List<string>>(ListPluginFolderFiles);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // 1. .deps.json-guided resolution (kept for plugin deployments
            //    that ship a deps manifest; without one this resolves nothing).
            string? assemblyPath = _resolver.ResolveAssemblyToPath(assemblyName);
            if (assemblyPath != null)
            {
                return LoadFromAssemblyPath(assemblyPath);
            }

            // 2. Host contract assemblies: defer to the host copy so the
            //    plugin interface keeps a single type identity even when the
            //    binding happens before the host has loaded the contract.
            if (IsHostContractAssembly(assemblyName))
            {
                return null;
            }

            // 3. Assemblies the host already loaded: the host copy wins over
            //    any staged copy, keeping shared library types single-identity.
            if (IsLoadedInDefaultContext(assemblyName))
            {
                return null;
            }

            // 4. Probe the plugin folder for <SimpleName>.dll. Without this,
            //    a multi-file plugin whose dependency DLLs sit right next to
            //    the plugin DLL cannot load: binding fell through to the
            //    Default ALC, which only probes the host application
            //    directory, and the plugin failed security validation with
            //    SEC998 (unable to load one or more of the requested types).
            string? probedPath = ProbeManagedAssembly(assemblyName);
            if (probedPath != null)
            {
                return LoadFromAssemblyPath(probedPath);
            }

            // 5. Fall back to the Default context probing the host
            //    application directory (pre-existing behavior).
            return null;
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            // 1. .deps.json-guided resolution.
            string? libraryPath = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            if (libraryPath != null)
            {
                return LoadUnmanagedDllFromPath(libraryPath);
            }

            // 2. Probe the plugin folder for the native library by its plain
            //    name and the usual file-name shapes (name, name.dll,
            //    libname.so), covering bare-DLL plugins that ship their
            //    native dependencies next to the managed DLLs.
            string? probedLibraryPath = ProbeUnmanagedDll(unmanagedDllName);
            if (probedLibraryPath != null)
            {
                return LoadUnmanagedDllFromPath(probedLibraryPath);
            }

            return IntPtr.Zero;
        }

        private bool IsHostContractAssembly(AssemblyName assemblyName)
        {
            return assemblyName.Name != null
                && _hostContractAssemblyNames.Contains(assemblyName.Name);
        }

        private static bool IsLoadedInDefaultContext(AssemblyName assemblyName)
        {
            if (assemblyName.Name == null)
            {
                return false;
            }

            foreach (Assembly loaded in AssemblyLoadContext.Default.Assemblies)
            {
                if (string.Equals(loaded.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private List<string> ListPluginFolderFiles()
        {
            var files = new List<string>();
            if (!Directory.Exists(_pluginDirectory))
            {
                return files;
            }

            try
            {
                files.AddRange(Directory.EnumerateFiles(_pluginDirectory, "*", SearchOption.AllDirectories));
            }
            catch (Exception)
            {
                // A plugin folder that disappears mid-load yields an empty
                // probe list; binding then falls through to the Default ALC.
            }

            return files;
        }

        /// <summary>
        /// Finds a managed assembly staged anywhere under the plugin folder by
        /// its simple name. Files directly in the plugin folder win over
        /// files in nested folders (the FilePluginLoader itself scans
        /// recursively, so a nested layout stays loadable too).
        /// </summary>
        private string? ProbeManagedAssembly(AssemblyName assemblyName)
        {
            if (assemblyName.Name == null)
            {
                return null;
            }

            string? bestMatch = null;
            int bestDepth = int.MaxValue;
            foreach (string file in _pluginFolderFiles.Value)
            {
                if (!file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(file);
                if (!string.Equals(fileNameWithoutExtension, assemblyName.Name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Prefer the shallowest match.
                int depth = CountPathSeparators(file.AsSpan(_pluginDirectory.Length));
                if (depth < bestDepth)
                {
                    bestMatch = file;
                    bestDepth = depth;
                    if (depth == 0)
                    {
                        break;
                    }
                }
            }

            return bestMatch;
        }

        private string? ProbeUnmanagedDll(string unmanagedDllName)
        {
            if (string.IsNullOrWhiteSpace(unmanagedDllName))
            {
                return null;
            }

            string plainName = Path.GetFileNameWithoutExtension(unmanagedDllName);
            foreach (string file in _pluginFolderFiles.Value)
            {
                string fileName = Path.GetFileName(file);
                string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(fileName);
                if (string.Equals(fileName, unmanagedDllName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(fileNameWithoutExtension, plainName, StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }

                // Unix convention: lib<name>.so
                if (fileNameWithoutExtension.Length > 3
                    && fileNameWithoutExtension.StartsWith("lib", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(fileNameWithoutExtension.Substring(3), plainName, StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }
            }

            return null;
        }

        private static int CountPathSeparators(ReadOnlySpan<char> relativePath)
        {
            int count = 0;
            foreach (char c in relativePath)
            {
                if (c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar)
                {
                    count++;
                }
            }

            return count;
        }
    }
}
