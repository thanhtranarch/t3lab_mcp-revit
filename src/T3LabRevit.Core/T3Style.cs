using System;
using System.Collections.Generic;
using System.Globalization;

namespace T3LabRevit.Core
{
    /// <summary>
    /// How Agent Cursors looks and speaks, the same in T3Lab Revit MCP and T3Lab CAD MCP (same file in both repos, other
    /// namespace), taken from t3lab-revit-api core/agent_cursors.py: the bar's light / dark palettes, action colours, agent
    /// colours, the cursor tag (pastel wash + dark ink) and every word on the bar. Colours are T3 Lattice, the design system of
    /// T3Lab Harness (design/design-system/tokens.css): Light = Paper, Dark = Night, the data colours for actions and agents.
    /// Orange (data-5) marks an external AI app's cursor and nothing else; the brand orange is the logo's signal dot only.
    /// Plain ARGB numbers: each UI (WPF in Revit, WinForms and transients in AutoCAD) makes its own brushes.
    /// </summary>
    internal static class T3Style
    {
        internal sealed class Palette
        {
            public uint Bg, Card, Line, Text, Text2, Muted, Faint, Accent, Ok, Bad, Warn, Info, Track;
        }

        /// <summary>Paper. Accent is the primary ink (buttons), not orange.</summary>
        public static readonly Palette Light = new Palette
        {
            Bg = 0xFFFFFFFF, Card = 0xFFF5F5F5, Line = 0xFFEBEBEB, Text = 0xFF0A0A0A, Text2 = 0xFF52525B, Muted = 0xFF5F5F69,
            Faint = 0xFF7A7A84, Accent = 0xFF0A0A0A, Ok = 0xFF2E9A41, Bad = 0xFFD93A2B, Warn = 0xFFB08F00, Info = 0xFF0B9DB8,
            Track = 0xFFE3E3E3,
        };

        /// <summary>Night. Accent is the primary ink (buttons), not orange.</summary>
        public static readonly Palette Dark = new Palette
        {
            Bg = 0xFF141416, Card = 0xFF1B1B1E, Line = 0xFF222226, Text = 0xFFECECEF, Text2 = 0xFFA1A1AA, Muted = 0xFF8B8B95,
            Faint = 0xFF6E6E78, Accent = 0xFFF4F4F5, Ok = 0xFF5ACB6A, Bad = 0xFFF0503F, Warn = 0xFFEFD443, Info = 0xFF3FD0E8,
            Track = 0xFF2E2E33,
        };

        /// <summary>The T3Lab logo's signal orange: the dot before the bar's title, nothing else.</summary>
        public const uint Signal = 0xFFEA680C;

        public static Palette For(bool dark) => dark ? Dark : Light;

        /// <summary>Colour of an action, by its ActionKind name (Read, Create, Modify, Delete, View, File, Code / Command).</summary>
        public static uint Action(string kind)
        {
            switch (kind)
            {
                case "Create": return 0xFF2E9A41;    // data-4 green
                case "Modify": return 0xFF2563EB;    // data-7 blue
                case "Delete": return 0xFFD93A2B;    // data-8 red
                case "View": return 0xFF6E4FD6;      // data-6 violet
                case "File": return 0xFF0B9DB8;      // data-1 cyan
                case "Code":
                case "Command": return 0xFFB08F00;   // data-3 yellow (orange is for external AI apps)
                default: return 0xFF7A7A84;          // Read: neutral
            }
        }

        // ---------------------------------------------------------------- agents

        /// <summary>An AI app outside T3Lab (Claude, ChatGPT, Cursor, ...): T3 Lattice data-5, the external agent of the harness.</summary>
        public const uint External = 0xFFD2681A;
        /// <summary>T3Lab Harness itself: its coordinator cyan (data-1).</summary>
        public const uint Harness = 0xFF0B9DB8;
        /// <summary>An app that sent no name.</summary>
        public const uint Neutral = 0xFF7A7A84;
        /// <summary>A second agent at the same time: blue, violet, magenta, green, yellow (never orange, red or cyan).</summary>
        public static readonly uint[] Spare = { 0xFF2563EB, 0xFF6E4FD6, 0xFFC42B7E, 0xFF2E9A41, 0xFFB08F00 };

        /// <summary>Display name and colour of an AI app from its MCP clientInfo.name: orange for an external app, cyan for
        /// T3Lab Harness, grey for no name. The names are unchanged; the colour is the role, as in the harness.</summary>
        public static string Agent(string clientName, out uint color)
        {
            string key = string.IsNullOrWhiteSpace(clientName) ? "ai" : clientName.Trim();
            string lower = key.ToLowerInvariant();
            color = External;
            if (lower.Contains("t3lab harness") || lower.Contains("t3lab-harness") || lower.Contains("t3lab_harness")) { color = Harness; return "T3Lab Harness"; }
            if (lower.Contains("claude-code") || lower == "claude code") return "Claude Code";
            if (lower.Contains("claude")) return "Claude";
            if (lower.Contains("cursor")) return "Cursor";
            if (lower.Contains("codex") || lower.Contains("openai") || lower.Contains("chatgpt")) return "ChatGPT";
            if (lower.Contains("gemini") || lower.Contains("antigravity")) return "Gemini";
            if (lower.Contains("copilot") || lower.Contains("vscode") || lower.Contains("visual studio")) return "Copilot";
            if (lower.Contains("windsurf") || lower.Contains("cascade")) return "Windsurf";
            if (key == "ai") { color = Neutral; return "AI"; }
            return key.Length > 16 ? key.Substring(0, 16) : key;
        }

        /// <summary>Colour of the n-th extra chat of one app ("Claude Code 2").</summary>
        public static uint Extra(string name, int n) => Spare[(StableHash(name) + n) % Spare.Length];

        /// <summary>The colour a new agent gets: its own (n = 1) unless a live agent has it, else the first free spare, so two
        /// agents at the same time never share a colour (two external apps are not both orange).</summary>
        public static uint Distinct(uint wanted, string name, int n, IEnumerable<uint> used)
        {
            var taken = new HashSet<uint>(used);
            if (n == 1 && !taken.Contains(wanted)) return wanted;
            int start = (StableHash(name) + n) % Spare.Length;
            for (int i = 0; i < Spare.Length; i++)
            {
                uint c = Spare[(start + i) % Spare.Length];
                if (!taken.Contains(c)) return c;
            }
            return Extra(name, n);
        }

        /// <summary>Same number in every run (string.GetHashCode changes per process on .NET 8+).</summary>
        static int StableHash(string s)
        {
            unchecked
            {
                int h = 17;
                foreach (char c in s) h = h * 31 + c;
                return h & 0x7FFFFFFF;
            }
        }

        // ---------------------------------------------------------------- the cursor tag

        /// <summary>Tag ink on the pastel wash: 10:1 or better on every colour here (white on the solid colour was ~3:1).</summary>
        public const uint TagInk = 0xFF0A0A0A;

        /// <summary>The colour mixed into white: amount 0 = white, 1 = the colour.</summary>
        public static uint Wash(uint color, double amount = 0.2)
        {
            uint Mix(int shift) => (uint)Math.Round(255 + (((color >> shift) & 0xFF) - 255.0) * amount);
            return 0xFF000000 | (Mix(16) << 16) | (Mix(8) << 8) | Mix(0);
        }

        // ---------------------------------------------------------------- states and words

        /// <summary>Mark of a finished step, by its StepState name (Ok, Refused, Busy, Failed, Running).</summary>
        public static string Mark(string state) =>
            state == "Ok" ? "✓" : state == "Refused" ? "⏸" : state == "Busy" ? "–" : state == "Failed" ? "✕" : "…";

        public static uint MarkColor(string state, Palette p) =>
            state == "Ok" ? p.Ok : state == "Refused" || state == "Busy" ? p.Warn : state == "Failed" ? p.Bad : p.Muted;

        /// <summary>A plan task: ✓ done, ▸ now, ○ to do.</summary>
        public static string TaskMark(bool done, bool now) => done ? "✓" : now ? "▸" : "○";

        public const string Title = "T3Lab Agent Cursors", Recent = "RECENT", Empty = "Waiting for an AI app", Thinking = "Waiting for the agent";
        public const string Pause = "Pause", Resume = "Resume", Select = "Select", Replay = "Replay", Clear = "Clear", Follow = "Follow";
        public const string PausedNote = "Paused: AI changes are refused until you press Resume. Read-only tools still run.";
        public const string PauseTip = "Pause AI changes: tools that change the model or write files are refused until you press Resume";
        public const string ReplayTip = "Show the AI's last changes again, one by one, with its cursor";
        public const string ClearTip = "Forget the list, the goals and the changed items";
        public const string CloseTip = "Hide the bar (Agent Cursors stays on; the ribbon button shows it again)";
        /// <summary>The bar keeps FeedSize steps and FilesMax files; FeedShown / FilesShown rows show, the rest scroll
        /// (t3lab-revit-api 2026-12-02: every file listed, earlier steps a scroll away). Same numbers in t3style.rb (SketchUp).</summary>
        public const int FeedSize = 30, FeedShown = 6, FilesMax = 30, FilesShown = 5, AgentRows = 3;
        public const string FilesTitle = "FILES", NoFiles = "No file yet.", NoSteps = "Nothing yet.", BackgroundTag = "background";
        public const string BackgroundTip = "Open in the background: no window, the user does not see it";

        public static string MoreSteps(int n) => $"{n} steps · scroll for more";
        public static string MoreFiles(int n) => $"{n} files · scroll for more";

        /// <summary>A FILES row's right side: "3 calls · 12 s".</summary>
        public static string FileMeta(int calls, DateTime when) => $"{calls} calls · {AgoShort(when)}";

        /// <summary>The add-in writes the app's theme here (dark / light) for MCP Settings and the Agent Bar, whose theme Auto
        /// follows it; it removes the file when the app closes (no app: they draw Night).</summary>
        public static void WriteHostTheme(string dataDir, bool? dark)
        {
            try
            {
                string path = System.IO.Path.Combine(dataDir, "host_theme");
                if (dark == null)
                {
                    if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
                    return;
                }
                System.IO.Directory.CreateDirectory(dataDir);
                System.IO.File.WriteAllText(path, dark.Value ? "dark" : "light");
            }
            catch (Exception)
            {
                // the look of two windows: never worth an error in the app
            }
        }

        public static string EmptyHint(string host) =>
            $"When Claude, ChatGPT, Cursor or another AI app works in {host} through T3Lab MCP, each step shows here.";

        /// <summary>"Show on model" (Revit) / "Show on drawing" (AutoCAD).</summary>
        public static string ShowOn(string place) => "Show on " + place;

        public static string ShowOnTip(string place) => $"Move a cursor per AI app over the {place} and frame what it creates, changes and deletes";
        public static string FollowTip(string host) => $"Zoom {host} to what the AI changes";
        public static string SelectTip(string items) => $"Select every {items} the AI created or changed here, and zoom to them";
        public static string SelectLabel(int touched) => touched > 0 ? $"{Select} ({touched})" : Select;

        public static string Counts(int calls, int changes) => $"{calls} calls · {changes} changes";
        public static string StepOf(int step, int tasks, bool done) => done ? "Done" : $"Step {Math.Max(1, step)}/{tasks}";

        /// <summary>The second line of a feed row: "3 changed · 1.2 s", or the error.</summary>
        public static string Detail(string state, int changed, double seconds, string error) =>
            state == "Ok" ? (changed > 0 ? $"{changed} changed · " : "") + seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s" : error ?? "";

        /// <summary>"now", "12 s ago", "3 min ago", "14:05".</summary>
        public static string Ago(DateTime when)
        {
            double s = (DateTime.Now - when).TotalSeconds;
            if (s < 5) return "now";
            if (s < 60) return (int)s + " s ago";
            if (s < 3600) return (int)(s / 60) + " min ago";
            return when.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        /// <summary>The bar's first line: "2 agents", with the state of them all (Paused, Working, Waiting, Thinking, Idle).</summary>
        public static string AgentsSummary(int n) => n == 1 ? "1 agent" : $"{n} agents";

        public static string Overall(bool paused, bool working, bool waiting, bool thinking) =>
            paused ? "Paused" : working ? "Working" : waiting ? "Waiting" : thinking ? "Thinking" : "Idle";

        /// <summary>The time column of RECENT: "now", "18 s", "3 min", "14:05".</summary>
        public static string AgoShort(DateTime when) => Ago(when).Replace(" ago", "");

        /// <summary>Three pulsing dots for "thinking" (one step every half second).</summary>
        public static string Dots() => new string('·', 1 + (int)(DateTime.Now.Ticks / TimeSpan.TicksPerMillisecond / 500 % 3));
    }
}
