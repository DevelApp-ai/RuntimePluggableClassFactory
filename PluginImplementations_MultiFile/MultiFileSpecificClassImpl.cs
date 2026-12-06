using DevelApp.Utility.Model;
using System;

namespace PluginImplementations
{
    /// <summary>
    /// Multi-file plugin fixture (PJR #40): implements IExtendedSpecificInterface
    /// from its PRIVATE dependency assembly (PluginImplementations_MultiFileDependency),
    /// so loading its type metadata requires binding that sibling DLL. Staged as a
    /// bare DLL next to the dependency DLL, without a .deps.json.
    /// </summary>
    public class MultiFileSpecificClassImpl : IExtendedSpecificInterface
    {
        private readonly DependencyGreeter _greeter = new DependencyGreeter();

        public IdentifierString Name
        {
            get
            {
                return GetType().Name;
            }
        }

        public string Description
        {
            get
            {
                return "A multi-file test plugin whose dependency DLL is staged next to it";
            }
        }

        public SemanticVersionNumber Version
        {
            get
            {
                return GetType().Assembly.GetName().Version;
            }
        }

        public NamespaceString Module
        {
            get
            {
                return "Test";
            }
        }

        public string DependencyName
        {
            get
            {
                return _greeter.Name;
            }
        }

        public bool Execute(string wordGuess)
        {
            // Executes through the private dependency: proves the sibling
            // DLL was resolved, loaded and invoked.
            return _greeter.Matches(wordGuess);
        }
    }
}
