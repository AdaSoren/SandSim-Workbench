using System;
using SandSim.App;

// SandSim Workbench tools app.  Usage: SandSim.App [--model NAME]
string? model = null;
for (int i = 0; i < args.Length - 1; i++)
    if (args[i] is "--model" or "--harness") model = args[i + 1];

using var window = new SimWindow(model);
window.Run();
