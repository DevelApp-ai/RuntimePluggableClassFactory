using System;

namespace PluginImplementations
{
    /// <summary>
    /// Helper type in the plugin's private dependency assembly. Used at
    /// RUNTIME by the multi-file plugin fixture so a successful test proves
    /// the dependency was actually loaded and executed, not just bound.
    /// </summary>
    public class DependencyGreeter
    {
        public string Name
        {
            get
            {
                return GetType().Assembly.GetName().Name ?? "unknown";
            }
        }

        public bool Matches(string wordGuess)
        {
            return string.Equals(wordGuess, "MultiFileMonster", StringComparison.Ordinal);
        }
    }
}
