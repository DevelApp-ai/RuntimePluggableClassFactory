using System;

namespace PluginImplementations
{
    /// <summary>
    /// A contract that lives in the plugin's PRIVATE dependency assembly
    /// (not the host). A plugin class implementing it forces the plugin's
    /// type metadata to bind this dependency assembly at load time, which is
    /// the exact multi-file plugin shape PJR stages: bare DLLs in the plugin
    /// folder, no .deps.json, no host contract copies (PJR #40 regression
    /// fixture).
    /// </summary>
    public interface IExtendedSpecificInterface : ISpecificInterface
    {
        /// <summary>
        /// Name of the private dependency assembly serving this contract.
        /// </summary>
        string DependencyName { get; }
    }
}
