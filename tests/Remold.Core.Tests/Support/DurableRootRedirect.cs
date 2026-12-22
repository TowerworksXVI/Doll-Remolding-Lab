using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace Remold.Core.Tests;

/// <summary>Gives this test process a durable root of its own. The settings file and the default library sit
/// there; under the test binaries, two runs at once would overwrite each other's.</summary>
internal static class DurableRootRedirect
{
    [ModuleInitializer]
    internal static void Redirect()
    {
        string root = Path.Combine(Path.GetTempPath(), "remold-tests", "durable-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        LabPaths.DurableRootOverride = root;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        };
    }
}
