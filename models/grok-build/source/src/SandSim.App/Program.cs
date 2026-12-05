using System;
using SandSim.App;

// Default: the harness testing tools (any registered sim). --legacy: Grok Build's original viewer.
if (Array.IndexOf(args, "--legacy") >= 0)
{
    using var legacy = new LegacySimWindow();
    legacy.Run();
}
else
{
    using var window = new SimWindow();
    window.Run();
}
