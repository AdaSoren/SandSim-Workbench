using System;
using SandSim.App;

// SandSim Workbench tools app.  Usage: SandSim.App [--model NAME] [--shot FILE.png [--shot-preset auto|mover|constant]]
// --shot is a dev check: scripted event + Animation window, screenshot, exit (see SimWindow.Shot.cs).
string? model = null, shot = null, shotPreset = null;
for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] is "--model" or "--harness") model = args[i + 1];
    if (args[i] == "--shot") shot = args[i + 1];
    if (args[i] == "--shot-preset") shotPreset = args[i + 1];
}

using var window = new SimWindow(model);
if (shot != null) window.ShotPath = shot;
if (shotPreset != null) window.ShotPreset = shotPreset;
window.Run();
