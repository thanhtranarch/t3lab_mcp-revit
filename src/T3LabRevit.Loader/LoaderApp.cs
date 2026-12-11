using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace T3LabRevit.Loader
{
    /// <summary>Entry point Revit calls through T3LabRevit.addin: starts the MCP server and adds the T3Lab MCP panel to the Add-Ins tab.</summary>
    public sealed class LoaderApp : IExternalApplication
    {
        public Result OnStartup(UIControlledApplication application)
        {
            CoreHost.Uic = application;
            if (Settings.AutoStart)
            {
                try { CoreHost.Start(application); }
                catch (Exception ex) { Settings.StartError = CoreHost.Unwrap(ex).Message; }
            }
            try { T3Ribbon.Create(application); }
            catch (Exception) { /* the server still runs; the panel is a convenience */ }
            return Result.Succeeded;
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            try { CoreHost.Stop(); }
            catch { /* Revit is closing */ }
            return Result.Succeeded;
        }
    }

    /// <summary>%APPDATA%\T3LabRevit\autostart.off turns the start with Revit off.</summary>
    internal static class Settings
    {
        internal static string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "T3LabRevit");   // add-ins from before the 1.0.0 fold: T3LabRevitMCP (install.ps1 moves it)
        static string OffFlag => Path.Combine(DataDir, "autostart.off");
        internal static string StartError;

        internal static bool AutoStart
        {
            get => !File.Exists(OffFlag);
            set
            {
                try
                {
                    if (value) { if (File.Exists(OffFlag)) File.Delete(OffFlag); }
                    else { Directory.CreateDirectory(DataDir); File.WriteAllText(OffFlag, "T3Lab Revit MCP does not start with Revit while this file exists."); }
                }
                catch { }
            }
        }
    }

    [Transaction(TransactionMode.Manual)]
    public sealed class StartStopCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
        {
            try
            {
                if (CoreHost.Running)
                {
                    CoreHost.Stop();
                    Settings.AutoStart = false;
                    CoreHost.Show("T3Lab Revit MCP", "Server stopped. AI apps can no longer reach this Revit.\nIt stays off at the next Revit start until you press Start again.");
                }
                else
                {
                    CoreHost.Start(data.Application);
                    Settings.AutoStart = true;
                    Settings.StartError = null;
                    CoreHost.Show("T3Lab Revit MCP", CoreHost.Status());
                }
            }
            catch (Exception ex) { CoreHost.Show("T3Lab Revit MCP", "Could not start: " + CoreHost.Unwrap(ex).Message); }
            return Result.Succeeded;
        }
    }

    [Transaction(TransactionMode.Manual)]
    public sealed class StatusCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
        {
            string text = CoreHost.Status();
            if (!string.IsNullOrEmpty(Settings.StartError)) text += "\n\nLast start error: " + Settings.StartError;
            var td = new TaskDialog("T3Lab Revit MCP")
            {
                MainInstruction = CoreHost.Running ? "MCP server is running" : "MCP server is stopped",
                MainContent = text,
                FooterText = "Connect an AI app: Connect AI button, or run install.ps1 -ConnectOnly",
            };
            td.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "Open the log folder");
            if (td.Show() == TaskDialogResult.CommandLink1)
            {
                try
                {
                    string logs = Path.Combine(Settings.DataDir, "logs");
                    Directory.CreateDirectory(logs);
                    Process.Start(new ProcessStartInfo("explorer.exe", "\"" + logs + "\"") { UseShellExecute = true });
                }
                catch { }
            }
            return Result.Succeeded;
        }
    }

    [Transaction(TransactionMode.Manual)]
    public sealed class AgentCursorsCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
        {
            try
            {
                if (!CoreHost.Running) CoreHost.Start(data.Application);
                string text = CoreHost.ToggleAgentCursors();
                if (!string.IsNullOrEmpty(text) && text.StartsWith("T3Lab Revit MCP is stopped", StringComparison.Ordinal))
                    CoreHost.Show("T3Lab Agent Cursors", text);
            }
            catch (Exception ex) { CoreHost.Show("T3Lab Agent Cursors", CoreHost.Unwrap(ex).Message); }
            return Result.Succeeded;
        }
    }

    [Transaction(TransactionMode.Manual)]
    public sealed class ReloadCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
        {
            try
            {
                CoreHost.Reload(data.Application);
                CoreHost.Show("T3Lab Revit MCP", "Core reloaded.\n" + CoreHost.Status());
            }
            catch (Exception ex) { CoreHost.Show("T3Lab Revit MCP", "Reload failed: " + CoreHost.Unwrap(ex).Message); }
            return Result.Succeeded;
        }
    }

    /// <summary>Runs the installer's client step (%APPDATA%\T3LabRevit\install.ps1 -ConnectOnly) in a console the user can read.</summary>
    [Transaction(TransactionMode.Manual)]
    public sealed class ConnectCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
        {
            string script = Path.Combine(Settings.DataDir, "install.ps1");
            var td = new TaskDialog("Connect an AI app")
            {
                MainInstruction = "Connect Claude, ChatGPT (Codex), Cursor, VS Code or Gemini to this Revit",
                MainContent = "This adds the server 't3lab-revit-mcp' to every AI app found on this PC " +
                              "(config files are backed up first). Restart the AI app afterwards.\n\n" +
                              "Any AI with a terminal can also do it for you: give it the link\n" +
                              "https://github.com/thanhtranarch/t3lab_revitmcp and ask it to connect Revit.",
                CommonButtons = TaskDialogCommonButtons.Cancel,
            };
            td.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "Connect all AI apps found", "Claude Desktop, Claude Code, Codex, Cursor, VS Code, Gemini CLI, Windsurf, Antigravity");
            td.AddCommandLink(TaskDialogCommandLinkId.CommandLink2, "Check only", "List what is installed and connected, change nothing");
            TaskDialogResult r = td.Show();
            if (r != TaskDialogResult.CommandLink1 && r != TaskDialogResult.CommandLink2) return Result.Cancelled;
            if (!File.Exists(script))
            {
                CoreHost.Show("Connect an AI app", "The installer is missing: " + script + "\nRun the one-line install from the README again.");
                return Result.Succeeded;
            }
            string mode = r == TaskDialogResult.CommandLink1 ? "-ConnectOnly" : "-Check";
            try
            {
                Process.Start(new ProcessStartInfo("powershell.exe",
                    $"-NoProfile -ExecutionPolicy Bypass -NoExit -File \"{script}\" {mode}") { UseShellExecute = true });
            }
            catch (Exception ex) { CoreHost.Show("Connect an AI app", "Could not start PowerShell: " + ex.Message); }
            return Result.Succeeded;
        }
    }

    /// <summary>
    /// MCP Settings (ribbon): %APPDATA%\T3LabRevit\t3lab_mcp_settings.py in its own window (pythonw: no console behind it).
    /// Same window as T3Lab CAD MCP's Settings button and the Agent Bar's; bridge.py settings on the command line.
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    public sealed class SettingsCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
        {
            string script = Path.Combine(Settings.DataDir, "t3lab_mcp_settings.py");
            if (!File.Exists(script))
            {
                CoreHost.Show("T3Lab MCP Settings", "The settings window is missing: " + script + "\nRun the one-line install from the README again.");
                return Result.Succeeded;
            }
            string python = Python.Find();
            if (python == null)
            {
                CoreHost.Show("T3Lab MCP Settings", "No Python 3 found. Run the one-line install from the README again: it sets one up.");
                return Result.Succeeded;
            }
            string windowed = Path.Combine(Path.GetDirectoryName(python) ?? "", "pythonw.exe");
            try
            {
                Process.Start(new ProcessStartInfo(File.Exists(windowed) ? windowed : python, $"-I \"{script}\" --host=Revit")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                });
            }
            catch (Exception ex) { CoreHost.Show("T3Lab MCP Settings", "Could not open MCP Settings: " + ex.Message); }
            return Result.Succeeded;
        }
    }

    /// <summary>The Python install.ps1 set up (embedded) or found: the same search as T3Lab CAD MCP's Connect.</summary>
    internal static class Python
    {
        internal static string Find()
        {
            var candidates = new List<string> { Path.Combine(Settings.DataDir, "python", "python.exe") };
            foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                string d = dir.Trim().Trim('"');
                // the WindowsApps python.exe is a stub that opens the Store unless Store Python is installed: tried last
                if (d.Length > 0 && d.IndexOf("WindowsApps", StringComparison.OrdinalIgnoreCase) < 0) candidates.Add(Path.Combine(d, "python.exe"));
            }
            foreach (string root in new[]
                     {
                         Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python"),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     })
            {
                try
                {
                    candidates.AddRange(Directory.GetDirectories(root, "Python3*").OrderByDescending(VersionOf).Select(d => Path.Combine(d, "python.exe")));
                }
                catch (Exception) { /* no such folder */ }
            }
            foreach (string exe in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
                if (File.Exists(exe) && Ask(exe, "-I -c \"import sys; print(sys.version_info[0])\"") == "3") return exe;
            string viaLauncher = Ask("py.exe", "-3 -c \"import sys; print(sys.executable)\"");
            return !string.IsNullOrEmpty(viaLauncher) && File.Exists(viaLauncher) ? viaLauncher : null;
        }

        /// <summary>"Python312" -> 312, so 3.12 sorts above 3.9.</summary>
        static int VersionOf(string dir)
        {
            string digits = new string(Path.GetFileName(dir).Where(char.IsDigit).ToArray());
            return int.TryParse(digits, out int v) ? v : 0;
        }

        /// <summary>First line of a short command's output, or null (5 s at most: this runs on Revit's main thread).</summary>
        static string Ask(string exe, string args)
        {
            try
            {
                using (Process p = Process.Start(new ProcessStartInfo(exe, args)
                       {
                           UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                       }))
                {
                    if (p == null) return null;
                    string line = p.StandardOutput.ReadLine();
                    if (!p.WaitForExit(5000))
                    {
                        try { p.Kill(); } catch (Exception) { }
                        return null;
                    }
                    return p.ExitCode == 0 ? line?.Trim() : null;
                }
            }
            catch (Exception) { return null; }
        }
    }

    /// <summary>The ribbon buttons need no document.</summary>
    public sealed class AlwaysAvailable : IExternalCommandAvailability
    {
        public bool IsCommandAvailable(UIApplication app, CategorySet selected) => true;
    }
}
