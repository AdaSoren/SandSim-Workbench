using System;
using SandSim.App;
using SandSim.Workbench;

// SandSim Workbench tools app.  Usage: SandSim.App [--model NAME] [--shot FILE.png [--shot-preset auto|mover|constant]
//                                                   [--shot-save FILE.sandpack] [--shot-package FILE.sandpack [--shot-frame N]
//                                                   [--shot-gas heat|brightness|alpha]]]
// --shot is a dev check: scripted event + Animation window (or, with --shot-package, Load package...), screenshot, exit
// (see SimWindow.Shot.cs). --shot-gas switches the main view to Game with that gas colour mode.
// Gas options (models that list them in model.json "simOptions" only): --gas-pool on|off --gas-gather on|off --gas-pin LIST|off.
// They preset the Sim panel's Gas options.
try { args = SimOptions.TakeArgs(args); }
catch (ArgumentException e) { Console.Error.WriteLine(e.Message); return 1; }

string? model = null, shot = null, shotPreset = null, shotSave = null, shotPackage = null;
int? shotFrame = null;
GasColourMode? shotGas = null;
string? shotScript = null; // --shot-script anim|package|options (same as SANDSIM_APP_SHOT_SCRIPT)
for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] is "--model" or "--harness") model = args[i + 1];
    if (args[i] == "--shot") shot = args[i + 1];
    if (args[i] == "--shot-preset") shotPreset = args[i + 1];
    if (args[i] == "--shot-save") shotSave = args[i + 1];
    if (args[i] == "--shot-package") shotPackage = args[i + 1];
    if (args[i] == "--shot-frame" && int.TryParse(args[i + 1], out int f)) shotFrame = f;
    if (args[i] == "--shot-gas" && Enum.TryParse<GasColourMode>(args[i + 1], true, out var gm)) shotGas = gm;
    if (args[i] == "--shot-script") shotScript = args[i + 1];
}

using var window = new SimWindow(model);
if (shot != null) window.ShotPath = shot;
if (shotPreset != null) window.ShotPreset = shotPreset;
if (shotSave != null) window.ShotSave = shotSave;
if (shotPackage != null) window.ShotPackage = shotPackage;
if (shotFrame != null) window.ShotFrame = shotFrame;
if (shotGas != null) window.ShotGas = shotGas;
if (shotScript != null) window.ShotScriptName = shotScript;
window.Run();
return 0;
