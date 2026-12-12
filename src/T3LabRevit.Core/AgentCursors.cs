using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using static T3LabRevit.Core.Sch;

namespace T3LabRevit.Core
{
    /// <summary>What kind of work a call does: picks the colour on the bar and on the model.</summary>
    internal enum ActionKind { Read, Create, Modify, Delete, File, View, Code }

    internal enum StepState { Running, Ok, Failed, Refused, Busy }

    /// <summary>One tool call as the Agent Cursors bar shows it.</summary>
    internal sealed class AgentStep
    {
        public string Agent, Tool, Caption, Error;
        public ActionKind Action;
        public DateTime Started = DateTime.Now;
        public double Seconds;
        public StepState State = StepState.Running;
        public string Document = "";                                   // title of the model it ran in
        public bool Background;                                        // that model has no window (opened in the background)
        public readonly List<long> Named = new List<long>();           // ids from the arguments and the result
        public readonly List<long> Created = new List<long>(), Modified = new List<long>();
        public readonly List<BoundingBoxXYZ> DeletedBoxes = new List<BoundingBoxXYZ>(); // taken before the call ran
        public int DeletedCount;
        // the fair queue (Conductor): in line, then holding the slot, then running on Revit's thread
        public volatile bool Queued, OnMain;
        public int Ahead;
        public string Behind;
        public DateTime Granted, RunStarted;
        public int Changed => Created.Count + Modified.Count + DeletedCount;
    }

    internal sealed class AgentInfo
    {
        public string Key, Name;
        public uint Argb;
        public System.Windows.Media.Color Color;
        public string Goal;
        public List<string> Tasks = new List<string>();
        public int Step;
        public bool PlanDone;
        public AgentStep Current;
        public DateTime LastSeen = DateTime.Now;
        public DateTime? LastEnd;
        public int Calls, Changes;
    }

    /// <summary>
    /// Agent Cursors for Revit: a live view of what each AI app does in the model through MCP (after the T3Lab pyRevit
    /// feature of the same name). The bar (CursorUi.Hud) lists each agent, its goal and tasks (t3lab_narrate), what runs
    /// now and the last steps, with Pause; "Show on the model" also moves a cursor per agent over the Revit view and frames
    /// what a call created, changed or is about to delete. Changes are taken from Revit's DocumentChanged event.
    /// Off by default (ribbon Add-Ins > T3Lab MCP > Agent Cursors). Begin / End run on the socket thread and only record; every UI
    /// update goes to the bar's own thread and can never fail a tool call.
    /// </summary>
    internal static class AgentCursors
    {
        public const string NarrateTool = "t3lab_narrate", ControlTool = "agent_cursors";
        const int FeedSize = T3Style.FeedSize, PlanMax = 8, TaskMax = 60, GoalMax = 90, MaxCapture = 200, MaxTouched = 5000, MaxBoxes = 12, MaxPath = 8;
        /// <summary>After a call, the agent is "thinking" (waiting for its model) this long, then idle.</summary>
        internal const double ThinkS = 20, BlockedAfterS = 2;

        static readonly object Gate = new object();
        static readonly Dictionary<string, AgentInfo> Agents = new Dictionary<string, AgentInfo>(StringComparer.OrdinalIgnoreCase);
        static readonly List<AgentStep> Feed = new List<AgentStep>();
        static readonly Dictionary<string, HashSet<long>> Touched = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, FileEntry> Files = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
        static AgentStep _capturing;     // main thread only

        public static volatile bool Enabled, Paused, ShowOnModel, Follow;

        [ThreadStatic] public static string CurrentAgent;

        static string SettingsFile => Path.Combine(Log.DataDir, "agent_cursors.json");

        // ---------------------------------------------------------------- settings

        public static void Load()
        {
            try
            {
                if (File.Exists(SettingsFile))
                {
                    var a = new Args(Json.Parse(File.ReadAllText(SettingsFile)));
                    Enabled = a.Bool("enabled", false);
                    ShowOnModel = a.Bool("show_on_model", true);
                    Follow = a.Bool("follow", false);
                }
                else ShowOnModel = true;
            }
            catch (Exception ex) { Log.Error("agent cursors settings: " + ex.Message); }
            if (Enabled) Refresh(true);
        }

        static void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile));
                File.WriteAllText(SettingsFile, Json.Write(new Dictionary<string, object>
                {
                    ["enabled"] = Enabled,
                    ["show_on_model"] = ShowOnModel,
                    ["follow"] = Follow,
                }));
            }
            catch (Exception ex) { Log.Error("agent cursors settings: " + ex.Message); }
        }

        /// <summary>Ribbon: on; the bar again when it was closed; off.</summary>
        public static string Toggle()
        {
            if (Enabled && !CursorUi.HudVisible)
            {
                Refresh(true);
                return "T3Lab Agent Cursors: bar shown. Press Agent Cursors again to turn it off.";
            }
            SetEnabled(!Enabled);
            return Enabled ? "T3Lab Agent Cursors: on. The bar shows what each AI app does." : "T3Lab Agent Cursors: off.";
        }

        public static void SetEnabled(bool on)
        {
            Enabled = on;
            if (!on) Paused = false;
            Save();
            if (on) Refresh(true);
            else CursorUi.HideAll();
        }

        public static void SetOption(string name, bool value)
        {
            if (name == "show_on_model") { ShowOnModel = value; if (!value) CursorUi.ClearModel(); }
            else if (name == "follow") Follow = value;
            Save();
            Refresh(false);
        }

        public static void SetPaused(bool paused)
        {
            Paused = paused;
            Refresh(false);
        }

        public static void Shutdown()
        {
            CursorUi.Shutdown();
            Paused = false;
            lock (Gate)
            {
                Agents.Clear();
                Retired.Clear();
                Feed.Clear();
                Touched.Clear();
            }
        }

        public static void ForgetDocument(string title)
        {
            if (string.IsNullOrEmpty(title)) return;
            lock (Gate)
            {
                Touched.Remove(title);
                foreach (AgentStep s in Feed.Where(x => string.Equals(x.Document, title, StringComparison.OrdinalIgnoreCase)))
                {
                    s.Named.Clear(); s.Created.Clear(); s.Modified.Clear(); s.DeletedBoxes.Clear();
                }
            }
        }

        // ---------------------------------------------------------------- agents

        internal static System.Windows.Media.Color Rgb(byte r, byte g, byte b) => System.Windows.Media.Color.FromRgb(r, g, b);

        /// <summary>A T3Style colour (ARGB) as a WPF colour.</summary>
        internal static System.Windows.Media.Color C(uint argb) =>
            System.Windows.Media.Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

        /// <summary>Display name and colour of an AI app (T3Style.Agent, shared with T3Lab CAD MCP).</summary>
        static string Known(string rawName, out uint color) => T3Style.Agent(rawName, out color);

        /// <summary>
        /// One agent per chat: the key is "name#session" (the bridge's process id). A second chat of the same app is
        /// "Claude Code 2" in another colour, so two chats never share one cursor.
        /// </summary>
        static AgentInfo AgentFor(string clientKey)
        {
            string key = string.IsNullOrWhiteSpace(clientKey) ? "ai" : clientKey.Trim();
            if (Agents.TryGetValue(key, out AgentInfo known)) return known;
            string name = Known(BaseName(key), out uint color);
            List<AgentInfo> same = Agents.Values.Where(a => Known(BaseName(a.Key), out uint unused) == name).ToList();
            // a new chat inherits the name and colour of a chat of the same app that went quiet (bridges restart: names must
            // not climb to "7"); it starts with an empty plan, and the quiet one is retired, never shared by two live chats
            AgentInfo quiet = same.FirstOrDefault(a => a.Current == null && (DateTime.Now - a.LastSeen).TotalMinutes > QuietMinutes);
            AgentInfo info;
            if (quiet != null)
            {
                Agents.Remove(quiet.Key);
                Retired[quiet.Key] = quiet;
                info = new AgentInfo { Key = key, Name = quiet.Name, Argb = quiet.Argb, Color = quiet.Color };
            }
            else
            {
                int n = 1;
                string label = name;
                while (same.Any(a => a.Name == label)) label = name + " " + ++n;
                uint argb = T3Style.Distinct(color, name, n, Agents.Values.Select(a => a.Argb));
                info = new AgentInfo { Key = key, Name = label, Argb = argb, Color = C(argb) };
            }
            Agents[key] = info;
            return info;
        }

        static IEnumerable<AgentInfo> AllAgents() => Agents.Values;

        /// <summary>Agents a newer chat replaced: their steps in the feed keep their name and colour. A retired chat that comes back is a new agent.</summary>
        static readonly Dictionary<string, AgentInfo> Retired = new Dictionary<string, AgentInfo>(StringComparer.OrdinalIgnoreCase);

        const double QuietMinutes = 5;

        static string BaseName(string key)
        {
            int hash = key.LastIndexOf('#');
            return hash > 0 ? key.Substring(0, hash) : key;
        }

        /// <summary>Who an agent is, for messages (no registration): "Claude Code".</summary>
        public static string Label(string clientKey) => Known(BaseName(clientKey ?? "ai"), out uint unused);

        /// <summary>"claude-code#4812" from the bridge's client {name, version, session}.</summary>
        public static string ClientKey(object raw)
        {
            if (raw is Dictionary<string, object> d)
            {
                var a = new Args(d);
                string name = a.Str("name");
                string session = a.Str("session");
                return string.IsNullOrEmpty(session) ? name : (name ?? "ai") + "#" + session;
            }
            return raw as string;
        }

        // ---------------------------------------------------------------- calls (socket thread)

        public static AgentStep Begin(ToolDef def, Args args, string client)
        {
            if (!Enabled || def.Name == NarrateTool || def.Name == ControlTool) return null;
            var step = new AgentStep
            {
                Tool = def.Name,
                Action = ActionOf(def, args),
                Caption = Describe(def, args),
                Document = Entry.ActiveDocument,
            };
            AddIds(step.Named, args.Raw("element_ids"));
            AgentInfo agent;
            lock (Gate)
            {
                agent = AgentFor(client);
                step.Agent = agent.Key;
                agent.Current = step;
                agent.LastSeen = DateTime.Now;
                agent.Calls++;
            }
            Refresh(false);
            if (ShowOnModel) CursorUi.PointerState(agent.Name, CursorUi.PointerMode.Working, step.Caption + "…");
            return step;
        }

        /// <summary>The call has to wait for its turn (Conductor, socket thread).</summary>
        public static void Queued(AgentStep step, int ahead, string runningClient)
        {
            if (step == null) return;
            step.Ahead = ahead;
            step.Behind = runningClient == null ? null : NameOf(runningClient);
            step.Queued = true;
            Refresh(false);
        }

        /// <summary>The call holds Revit's slot; Revit may still be blocked by a dialog until OnMain.</summary>
        public static void Granted(AgentStep step)
        {
            if (step == null) return;
            step.Granted = DateTime.Now;
            bool was = step.Queued;
            step.Queued = false;
            if (was) Refresh(false);
        }

        /// <summary>The model a call works in (main thread, once resolved); another than the active one shows on its caption.</summary>
        public static void SetDocument(AgentStep step, string title, bool active, bool background = false)
        {
            if (step == null || string.IsNullOrEmpty(title)) return;
            step.Document = title;
            step.Background = background;
            if (!active)
            {
                step.Caption += " · in " + title;
                Refresh(false);
            }
        }

        public static void OnMain(AgentStep step)
        {
            if (step == null) return;
            step.RunStarted = DateTime.Now;
            step.OnMain = true;
        }

        static string NameOf(string clientKey)
        {
            lock (Gate) return Agents.TryGetValue(clientKey, out AgentInfo a) ? a.Name : Label(clientKey);
        }

        static void AddIds(List<long> into, object raw)
        {
            if (raw is IList list && !(raw is string))
            {
                foreach (object o in list)
                {
                    if (into.Count >= MaxCapture) return;
                    if (TryLong(o, out long v)) into.Add(v);
                }
            }
            else if (raw != null && TryLong(raw, out long one)) into.Add(one);
        }

        static bool TryLong(object o, out long v)
        {
            v = 0;
            try
            {
                if (o is string s) return long.TryParse(s, out v);
                if (o is IConvertible) { v = Convert.ToInt64(o); return true; }
            }
            catch (Exception) { }
            return false;
        }

        public const string PausedMessage =
            "The user paused AI changes in Revit (T3Lab Agent Cursors bar). Read-only tools still work; ask the user to press " +
            "Resume on the bar, then try again.";

        static readonly HashSet<string> SafeWhilePaused = new HashSet<string>
        {
            NarrateTool, ControlTool, "set_active_view", "set_selection", "export_image", "reload_addin",
        };

        /// <summary>While paused: refuse anything that changes the model or writes files. Never throws.</summary>
        public static bool Blocks(ToolDef def, Args args)
        {
            try
            {
                if (!Enabled || !Paused || SafeWhilePaused.Contains(def.Name)) return false;
                if (def.Kind == ToolKind.Read) return def.WritesFiles && !string.IsNullOrEmpty(args.Str("csv_path"));
                if (Preview.IsDryRun(def, args)) return false;   // review before apply: rolled back, changes nothing
                if (def.Name == "purge_unused" && args.Bool("dry_run", true)) return false;
                return true;
            }
            catch (Exception) { return def.Kind != ToolKind.Read; }
        }

        public static void End(AgentStep step, bool ok, bool refused, bool busy, string error, object result)
        {
            if (step == null) return;
            step.Seconds = (DateTime.Now - step.Started).TotalSeconds;
            step.State = busy ? StepState.Busy : refused ? StepState.Refused : ok ? StepState.Ok : StepState.Failed;
            step.Queued = false;
            step.Error = error;
            if (ok && result != null) CollectResultIds(result, step.Named, 0);
            AgentInfo agent;
            lock (Gate)
            {
                agent = Agents.TryGetValue(step.Agent, out AgentInfo a) ? a : null;
                if (agent != null)
                {
                    if (agent.Current == step) agent.Current = null;
                    agent.LastSeen = DateTime.Now;
                    agent.LastEnd = DateTime.Now;
                    agent.Changes += step.Changed;
                }
                Feed.Insert(0, step);
                if (Feed.Count > FeedSize) Feed.RemoveAt(Feed.Count - 1);
                NoteFile(step);
                if (step.State == StepState.Ok && !string.IsNullOrEmpty(step.Document) && IsChange(step))
                {
                    if (!Touched.TryGetValue(step.Document, out HashSet<long> set))
                        Touched[step.Document] = set = new HashSet<long>();
                    foreach (long id in step.Created.Concat(step.Modified).Concat(step.Named))
                        if (set.Count < MaxTouched) set.Add(id);
                }
            }
            Refresh(false);
            if (!ShowOnModel || agent == null) return;
            if (step.State == StepState.Ok || step.DeletedBoxes.Count > 0) Entry.Main?.Post(app => ShowOnModelNow(app, agent, step));
            else CursorUi.PointerState(agent.Name, CursorUi.PointerMode.Done, step.State == StepState.Busy ? "waiting for Revit" : step.State == StepState.Refused ? "paused" : "failed");
        }

        static bool IsChange(AgentStep s) => s.Action != ActionKind.Read && s.Action != ActionKind.View;

        /// <summary>A model on the FILES list of the bar (under Gate).</summary>
        internal sealed class FileEntry
        {
            public string Name;
            public bool Background;
            public int Calls, Changes;
            public DateTime Last;
            public readonly List<string> AgentKeys = new List<string>();
        }

        /// <summary>FILES: every model the agents worked in, newest first, at most FilesMax (under Gate).</summary>
        static void NoteFile(AgentStep step)
        {
            if (string.IsNullOrEmpty(step.Document)) return;
            if (!Files.TryGetValue(step.Document, out FileEntry f)) Files[step.Document] = f = new FileEntry { Name = step.Document };
            f.Background = step.Background;
            f.Calls++;
            if (step.State == StepState.Ok) f.Changes += step.Changed;
            f.Last = DateTime.Now;
            if (!f.AgentKeys.Contains(step.Agent)) f.AgentKeys.Add(step.Agent);
            while (Files.Count > T3Style.FilesMax) Files.Remove(Files.OrderBy(x => x.Value.Last).First().Key);
        }

        public static void Narrate(string client, string goal, List<string> tasks, int step, bool done)
        {
            string name;
            lock (Gate)
            {
                AgentInfo agent = AgentFor(client);
                if (goal != null) agent.Goal = Clip(goal, GoalMax);
                if (tasks != null && tasks.Count > 0)
                {
                    agent.Tasks = tasks.Take(PlanMax).Select(t => Clip(t, TaskMax)).ToList();
                    agent.Step = 1;
                    agent.PlanDone = false;
                }
                if (step > 0) agent.Step = Math.Min(step, Math.Max(1, agent.Tasks.Count));
                if (done) { agent.PlanDone = true; agent.Step = agent.Tasks.Count; }
                agent.LastSeen = DateTime.Now;
                name = agent.Name;
            }
            Refresh(false);
            if (done && Enabled && ShowOnModel) CursorUi.PointerState(name, CursorUi.PointerMode.Finished, "done");
        }

        static string Clip(string s, int max) => s.Length <= max ? s : s.Substring(0, max - 1) + "…";

        // ---------------------------------------------------------------- change capture (main thread)

        /// <summary>Before a call runs: arm DocumentChanged capture for writes, remember the boxes of what a delete / move names.</summary>
        /// <summary>doc: the model the call works in (the pinned one, not always the active one). capture=false: a dry run.</summary>
        public static void StartCapture(AgentStep step, ToolDef def, Document doc, bool capture = true)
        {
            _capturing = null;
            if (step == null || def.Kind == ToolKind.Read || !capture) return;
            _capturing = step;
            try
            {
                if (doc == null || (def.Name != "delete_elements" && def.Name != "transform_elements")) return;
                foreach (long id in step.Named.Take(MaxBoxes))
                {
                    BoundingBoxXYZ b = doc.GetElement(Id.Make(id))?.get_BoundingBox(null);
                    if (b != null) step.DeletedBoxes.Add(b);
                }
                if (def.Name == "transform_elements") step.DeletedBoxes.Clear(); // only deletes show "before" boxes
            }
            catch (Exception ex) { Log.Error("agent cursors before: " + ex.Message); }
        }

        public static void EndCapture(AgentStep step)
        {
            if (_capturing == step) _capturing = null;
        }

        /// <summary>Application.DocumentChanged: raised at each commit, on the main thread.</summary>
        public static void OnDocumentChanged(object sender, DocumentChangedEventArgs e)
        {
            AgentStep step = _capturing;
            if (step == null) return;
            try
            {
                Document doc = e.GetDocument();
                lock (Gate)
                {
                    foreach (ElementId id in e.GetAddedElementIds())
                    {
                        if (step.Created.Count >= MaxCapture) break;
                        if (doc.GetElement(id)?.Category != null) step.Created.Add(Id.V(id));
                    }
                    var created = new HashSet<long>(step.Created);
                    foreach (ElementId id in e.GetModifiedElementIds())
                    {
                        if (step.Modified.Count >= MaxCapture) break;
                        long v = Id.V(id);
                        Element el = doc.GetElement(id);
                        if (!created.Contains(v) && el?.Category != null && !(el is Autodesk.Revit.DB.View) && !step.Modified.Contains(v)) step.Modified.Add(v);
                    }
                    step.DeletedCount += e.GetDeletedElementIds().Count;
                }
            }
            catch (Exception ex) { Log.Error("agent cursors capture: " + ex.Message); }
        }

        // ---------------------------------------------------------------- captions

        static readonly Dictionary<string, ActionKind> Kinds = new Dictionary<string, ActionKind>
        {
            ["create_walls"] = ActionKind.Create, ["create_floor"] = ActionKind.Create, ["create_levels"] = ActionKind.Create,
            ["create_grids"] = ActionKind.Create, ["place_family_instance"] = ActionKind.Create, ["create_rooms"] = ActionKind.Create,
            ["load_family"] = ActionKind.Create, ["create_view"] = ActionKind.Create, ["create_sheets"] = ActionKind.Create,
            ["place_views_on_sheet"] = ActionKind.Create, ["create_annotation"] = ActionKind.Create, ["create_schedule"] = ActionKind.Create,
            ["delete_elements"] = ActionKind.Delete, ["purge_unused"] = ActionKind.Delete,
            ["place_line_based"] = ActionKind.Create, ["transfer_elements"] = ActionKind.Create, ["tag_all_in_view"] = ActionKind.Create,
            ["create_view_filter"] = ActionKind.Create, ["create_project_parameter"] = ActionKind.Create,
            ["manage_links"] = ActionKind.File, ["schedule_roundtrip"] = ActionKind.File, ["export_room_data"] = ActionKind.Read,
            ["manage_document"] = ActionKind.File, ["export_documents"] = ActionKind.File, ["send_code_to_revit"] = ActionKind.Code,
            ["set_active_view"] = ActionKind.View, ["set_selection"] = ActionKind.View, ["export_image"] = ActionKind.View,
        };

        static readonly Dictionary<string, string> Verbs = new Dictionary<string, string>
        {
            ["get_revit_context"] = "Checking Revit", ["query_elements"] = "Finding elements", ["get_element_info"] = "Reading elements",
            ["list_types"] = "Reading types", ["list_datums"] = "Reading levels and grids", ["list_views"] = "Reading views",
            ["list_sheets"] = "Reading sheets", ["get_schedule_data"] = "Reading a schedule", ["model_overview"] = "Checking the model",
            ["get_warnings"] = "Reading warnings", ["get_selection"] = "Reading the selection", ["export_image"] = "Looking at the view",
            ["set_active_view"] = "Opening a view", ["set_selection"] = "Selecting", ["set_parameter"] = "Setting parameters",
            ["create_walls"] = "Drawing walls", ["create_floor"] = "Drawing a floor", ["create_levels"] = "Adding levels",
            ["create_grids"] = "Adding grids", ["place_family_instance"] = "Placing families", ["create_rooms"] = "Placing rooms",
            ["load_family"] = "Loading a family", ["create_view"] = "Creating a view", ["create_sheets"] = "Creating sheets",
            ["place_views_on_sheet"] = "Placing views", ["create_annotation"] = "Annotating", ["create_schedule"] = "Creating a schedule",
            ["view_graphics"] = "Changing graphics", ["export_documents"] = "Exporting", ["manage_document"] = "Working on files",
            ["delete_elements"] = "Deleting", ["transform_elements"] = "Transforming",
            ["list_worksets"] = "Reading worksets", ["manage_worksets"] = "Changing worksets", ["set_element_workset"] = "Moving to a workset",
            ["list_links"] = "Reading links", ["manage_links"] = "Working on links", ["manage_groups"] = "Working on groups",
            ["list_materials"] = "Reading materials", ["manage_material"] = "Changing materials", ["get_material_quantities"] = "Counting materials",
            ["manage_revisions"] = "Working on revisions", ["project_storage"] = "Storing notes", ["manage_view_templates"] = "Working on view templates",
            ["list_view_filters"] = "Reading view filters", ["create_view_filter"] = "Adding a view filter", ["manage_view"] = "Changing a view",
            ["list_project_parameters"] = "Reading parameters", ["create_project_parameter"] = "Adding a parameter",
            ["purge_unused"] = "Purging", ["join_geometry"] = "Joining geometry", ["split_element"] = "Splitting",
            ["rehost_to_level"] = "Changing levels", ["rename_elements"] = "Renaming", ["tag_all_in_view"] = "Tagging",
            ["edit_text_notes"] = "Editing text notes", ["place_line_based"] = "Placing beams", ["transfer_elements"] = "Copying from another model",
            ["export_room_data"] = "Reading rooms", ["schedule_roundtrip"] = "Schedule round trip", ["send_code_to_revit"] = "Running Python",
        };

        static ActionKind ActionOf(ToolDef def, Args args)
        {
            if (def.Name == "transform_elements")
                return string.Equals(args.Str("operation"), "copy", StringComparison.OrdinalIgnoreCase) || args.Bool("copy", false) ? ActionKind.Create : ActionKind.Modify;
            if (Preview.IsDryRun(def, args)) return ActionKind.Read;
            if (def.Name == "purge_unused" && args.Bool("dry_run", true)) return ActionKind.Read;
            if (def.Name == "manage_types" || def.Name == "manage_sheets")
            {
                string act = (args.Str("action") ?? "").ToLowerInvariant();
                if (act == "delete") return args.Bool("dry_run", false) ? ActionKind.Read : ActionKind.Delete;
                if (act == "duplicate") return ActionKind.Create;
            }
            if (Kinds.TryGetValue(def.Name, out ActionKind k)) return k;
            switch (def.Kind)
            {
                case ToolKind.Read: return ActionKind.Read;
                case ToolKind.App: return ActionKind.File;
                default: return ActionKind.Modify;
            }
        }

        /// <summary>"Moving 3 elements", "Setting parameters · 12 elements", "Exporting PDF".</summary>
        static string Describe(ToolDef def, Args args)
        {
            int count = args.List("element_ids")?.Count ?? args.List("walls")?.Count ?? args.List("points")?.Count ?? args.List("items")?.Count ?? 0;
            string things = count == 1 ? "1 element" : count + " elements";
            switch (def.Name)
            {
                case "transform_elements":
                {
                    string op = (args.Str("operation") ?? "").ToLowerInvariant();
                    string verb = op == "move" ? "Moving" : op == "rotate" ? "Rotating" : op == "mirror" ? "Mirroring" : op == "copy" ? "Copying" : "Transforming";
                    return verb + " " + things;
                }
                case "export_documents": return "Exporting " + (args.Str("format") ?? "").ToUpperInvariant();
                case "manage_document":
                {
                    string act = (args.Str("action") ?? "").ToLowerInvariant();
                    return act == "open" ? "Opening a model" : act == "save" || act == "save_as" ? "Saving" : act == "sync" ? "Syncing with central"
                        : act == "close" ? "Closing a model" : act == "new" ? "Creating a model" : "Switching model";
                }
                case "delete_elements": return (Preview.IsDryRun(def, args) ? "Checking delete of " : "Deleting ") + things;
                case "set_parameter": return "Setting parameters" + (count > 0 ? " · " + things : "");
                case "set_active_view": return "Opening " + (args.Str("view") ?? "a view");
                case "send_code_to_revit": return string.IsNullOrWhiteSpace(args.Str("purpose")) ? "Running Python" : Clip(args.Str("purpose").Trim(), 60);
                case "purge_unused": return args.Bool("dry_run", true) ? "Checking unused" : "Purging unused";
            }
            if (Verbs.TryGetValue(def.Name, out string caption)) return caption;
            string human = def.Name.Replace('_', ' ');
            return char.ToUpperInvariant(human[0]) + human.Substring(1);
        }

        static readonly HashSet<string> IdKeys = new HashSet<string> { "id", "element_ids", "created_ids", "viewport_id" };

        static void CollectResultIds(object value, List<long> into, int depth)
        {
            if (depth > 4 || into.Count >= MaxCapture) return;
            switch (value)
            {
                case Dictionary<string, object> d:
                    if (d.TryGetValue("element_ids", out object ids)) { AddIds(into, ids); return; }
                    foreach (var kv in d)
                        if (kv.Value is IList && !(kv.Value is string)) CollectResultIds(kv.Value, into, depth + 1);
                    break;
                case IList list:
                    foreach (object o in list)
                    {
                        if (into.Count >= MaxCapture) return;
                        if (o is Dictionary<string, object> row && row.TryGetValue("id", out object id) && TryLong(id, out long v) && depth > 0) into.Add(v);
                        else CollectResultIds(o, into, depth + 1);
                    }
                    break;
            }
        }

        // ---------------------------------------------------------------- snapshot for the bar

        internal enum AgentState { Idle, Thinking, Queued, Blocked, Working, Paused }

        internal sealed class AgentView
        {
            public string Name, Status, Goal, Now, Behind;
            public System.Windows.Media.Color Color;
            public List<string> Tasks;
            public int Step, Calls, Changes, Ahead;
            public bool PlanDone, Working;
            public AgentState State;
            public ActionKind NowAction;
            public DateTime NowStarted;
            public DateTime? LastEnd;
        }

        internal sealed class StepView
        {
            public string Agent, Caption, Error;
            public System.Windows.Media.Color Color;
            public ActionKind Action;
            public StepState State;
            public double Seconds;
            public DateTime When;
            public int Changed;
        }

        internal sealed class FileView
        {
            public string Name;
            public bool Background, Active;
            public int Calls, Changes;
            public DateTime When;
            public List<System.Windows.Media.Color> Agents = new List<System.Windows.Media.Color>();
            public List<string> AgentNames = new List<string>();
        }

        internal sealed class View
        {
            public List<AgentView> Agents = new List<AgentView>();
            public List<StepView> Feed = new List<StepView>();
            public List<FileView> Files = new List<FileView>();
            public bool Paused, ShowOnModel, Follow, Dark;
            public int Touched;
        }

        internal static View Snapshot()
        {
            lock (Gate)
            {
                string active = Entry.ActiveDocument ?? "";
                var v = new View
                {
                    Paused = Paused, ShowOnModel = ShowOnModel, Follow = Follow, Dark = Entry.DarkTheme,
                    Touched = Touched.TryGetValue(active, out HashSet<long> set) ? set.Count : 0,
                };
                foreach (AgentInfo a in AllAgents().OrderByDescending(x => x.LastSeen))
                {
                    AgentStep cur = a.Current;
                    AgentState state = StateOf(a, cur);
                    v.Agents.Add(new AgentView
                    {
                        Name = a.Name, Color = a.Color, Goal = a.Goal, Tasks = a.Tasks.ToList(), Step = a.Step, PlanDone = a.PlanDone,
                        Working = cur != null, Now = cur?.Caption, NowAction = cur?.Action ?? ActionKind.Read,
                        NowStarted = cur == null ? DateTime.Now : cur.OnMain ? cur.RunStarted : cur.Granted != default ? cur.Granted : cur.Started,
                        State = state, Status = StatusText(state, cur), Ahead = cur?.Ahead ?? 0, Behind = cur?.Behind,
                        LastEnd = a.LastEnd, Calls = a.Calls, Changes = a.Changes,
                    });
                }
                foreach (AgentStep s in Feed)
                {
                    AgentInfo a = Agents.TryGetValue(s.Agent, out AgentInfo live) ? live : Retired.TryGetValue(s.Agent, out AgentInfo old) ? old : null;
                    v.Feed.Add(new StepView
                    {
                        Agent = a?.Name ?? Label(s.Agent),
                        Color = a?.Color ?? C(T3Style.Action("Read")),
                        Caption = s.Caption, Error = s.Error, Action = s.Action, State = s.State, Seconds = s.Seconds,
                        When = s.Started.AddSeconds(s.Seconds), Changed = s.Changed,
                    });
                }
                foreach (FileEntry f in Files.Values.OrderByDescending(x => x.Last))
                {
                    var fv = new FileView
                    {
                        Name = f.Name, Background = f.Background, Calls = f.Calls, Changes = f.Changes, When = f.Last,
                        Active = string.Equals(f.Name, active, StringComparison.OrdinalIgnoreCase),
                    };
                    foreach (string key in f.AgentKeys)
                    {
                        AgentInfo a = Agents.TryGetValue(key, out AgentInfo live) ? live : Retired.TryGetValue(key, out AgentInfo old) ? old : null;
                        fv.AgentNames.Add(a?.Name ?? Label(key));
                        fv.Agents.Add(a?.Color ?? C(T3Style.Action("Read")));
                    }
                    v.Files.Add(fv);
                }
                return v;
            }
        }

        static AgentState StateOf(AgentInfo a, AgentStep cur)
        {
            if (Paused) return AgentState.Paused;
            if (cur != null)
            {
                if (cur.Queued) return AgentState.Queued;
                bool waitsForRevit = !cur.OnMain && cur.Granted != default && (DateTime.Now - cur.Granted).TotalSeconds > BlockedAfterS;
                return waitsForRevit ? AgentState.Blocked : AgentState.Working;
            }
            if (!a.PlanDone && a.LastEnd.HasValue && (DateTime.Now - a.LastEnd.Value).TotalSeconds < ThinkS) return AgentState.Thinking;
            return AgentState.Idle;
        }

        static string StatusText(AgentState state, AgentStep cur)
        {
            switch (state)
            {
                case AgentState.Paused: return "Paused";
                case AgentState.Queued: return cur.Ahead > 0 ? $"In line · {cur.Ahead} ahead" : "In line · next";
                case AgentState.Blocked: return "Waiting for Revit";
                case AgentState.Working: return "Working";
                case AgentState.Thinking: return "Thinking";
                default: return "Idle";
            }
        }

        static void Refresh(bool reveal)
        {
            if (!Enabled) return;
            try { CursorUi.ShowBar(Snapshot(), reveal); }
            catch (Exception ex) { Log.Error("agent cursors bar: " + ex.Message); }
        }

        // ---------------------------------------------------------------- on the model (main thread)

        /// <summary>After a call: Follow zooms Revit to it, then the cursor glides there and frames what it touched.</summary>
        static void ShowOnModelNow(UIApplication app, AgentInfo agent, AgentStep step)
        {
            try
            {
                UIDocument uidoc = app.ActiveUIDocument;
                if (Follow && IsChange(step) && uidoc != null && string.Equals(uidoc.Document.Title, step.Document, StringComparison.OrdinalIgnoreCase))
                {
                    List<ElementId> ids = ElementsOf(uidoc.Document, step).Select(e => e.Id).ToList();
                    try { if (ids.Count > 0) uidoc.ShowElements(ids); }
                    catch (Exception) { /* not shown in any view */ }
                }
                CursorUi.Frame frame = BuildFrame(app, agent, step);
                if (frame != null) CursorUi.ShowFrame(frame);
            }
            catch (Exception ex) { Log.Error("agent cursors overlay: " + ex.Message); }
        }

        /// <summary>Bar button Replay: the last changes in this model, oldest first, shown again one by one (main thread).</summary>
        public static void Replay()
        {
            Entry.Main?.Post(app =>
            {
                try
                {
                    UIDocument uidoc = app.ActiveUIDocument;
                    if (uidoc == null) { CursorUi.Toast("Open a model to replay what the AI changed in it."); return; }
                    string title = uidoc.Document.Title;
                    List<KeyValuePair<AgentInfo, AgentStep>> steps;
                    lock (Gate)
                        steps = Feed.Where(s => s.State == StepState.Ok && IsChange(s) && string.Equals(s.Document, title, StringComparison.OrdinalIgnoreCase))
                            .Reverse().Select(s => new KeyValuePair<AgentInfo, AgentStep>(Find(s.Agent), s)).Where(kv => kv.Key != null).ToList();
                    List<CursorUi.Frame> frames = steps.Select(kv => BuildFrame(app, kv.Key, kv.Value))
                        .Where(f => f != null && (f.Boxes.Count > 0 || f.Path.Count > 0)).ToList();
                    if (frames.Count == 0) { CursorUi.Toast("No change to replay in this model."); return; }
                    CursorUi.Replay(frames);
                }
                catch (Exception ex) { Log.Error("agent cursors replay: " + ex.Message); }
            });
        }

        static AgentInfo Find(string key)
        {
            lock (Gate) return Agents.TryGetValue(key, out AgentInfo a) ? a : Retired.TryGetValue(key, out AgentInfo r) ? r : null;
        }

        static List<Element> ElementsOf(Document doc, AgentStep step)
        {
            List<long> ids;
            lock (Gate) ids = step.Created.Concat(step.Modified).Concat(step.Named).Distinct().ToList();
            return ids.Select(i => doc.GetElement(Id.Make(i))).Where(e => e != null).Take(MaxCapture).ToList();
        }

        /// <summary>
        /// Screen rectangles (physical px) of what a step touched, in every open view of the active model, coloured like the
        /// bar (created, changed, deleted, read: T3Style), plus the draw-along path. Null when the step's model is not active.
        /// </summary>
        static CursorUi.Frame BuildFrame(UIApplication app, AgentInfo agent, AgentStep step)
        {
            try
            {
                UIDocument uidoc = app.ActiveUIDocument;
                if (uidoc == null || !string.Equals(uidoc.Document.Title, step.Document, StringComparison.OrdinalIgnoreCase)) return null;
                Document doc = uidoc.Document;
                List<Element> elements = ElementsOf(doc, step);
                HashSet<long> created;
                lock (Gate) created = new HashSet<long>(step.Created);
                var made = CursorUi.ToMedia(T3Style.Action("Create"));
                var changed = CursorUi.ToMedia(T3Style.Action(IsChange(step) ? "Modify" : "Read"));
                var frame = new CursorUi.Frame
                {
                    Agent = agent.Name, Color = agent.Color, Caption = step.Caption, Action = step.Action,
                    Failed = step.State != StepState.Ok, Change = IsChange(step),
                    Subject = IsChange(step) ? Subject(elements) : null,
                };
                var labels = new Dictionary<long, string>();
                foreach (UIView uiv in uidoc.GetOpenUIViews())
                {
                    if (!(doc.GetElement(uiv.ViewId) is Autodesk.Revit.DB.View view)) continue;
                    if (view is View3D v3 && v3.IsPerspective) continue;
                    if (view.ViewType == ViewType.Schedule || view.ViewType == ViewType.ProjectBrowser) continue;
                    Projector p = Projector.For(uiv, view);
                    if (p == null) continue;
                    frame.Views.Add(p.Rect);
                    foreach (Element e in elements.Take(MaxBoxes))
                    {
                        BoundingBoxXYZ b = null;
                        try { b = e.get_BoundingBox(view); } catch (Exception) { }
                        if (b == null) continue;
                        long key = Id.V(e.Id);
                        if (!labels.TryGetValue(key, out string label)) labels[key] = label = Subject(e);
                        CursorUi.Box r = p.Project(b, label, false);
                        if (r == null) continue;
                        r.Color = created.Contains(key) ? made : changed;
                        frame.Boxes.Add(r);
                    }
                    foreach (BoundingBoxXYZ b in step.DeletedBoxes.Take(MaxBoxes))
                    {
                        CursorUi.Box r = p.Project(b, "deleted", true);
                        if (r == null) continue;
                        r.Color = CursorUi.ToMedia(T3Style.Action("Delete"));
                        frame.Boxes.Add(r);
                    }
                    // draw-along: in the active view the cursor follows each new wall, grid, beam or line from start to end
                    if (step.Action == ActionKind.Create && step.State == StepState.Ok && view.Id == doc.ActiveView?.Id)
                        AddPath(frame, p, elements, step);
                }
                return frame;
            }
            catch (Exception ex)
            {
                Log.Error("agent cursors frame: " + ex.Message);
                return null;
            }
        }

        static void AddPath(CursorUi.Frame frame, Projector p, List<Element> elements, AgentStep step)
        {
            HashSet<long> created;
            lock (Gate) created = new HashSet<long>(step.Created);
            foreach (Element e in elements)
            {
                if (frame.Path.Count >= MaxPath) return;
                if (!created.Contains(Id.V(e.Id))) continue;
                Curve c = null;
                try { c = e is Grid g ? g.Curve : e is CurveElement ce ? ce.GeometryCurve : (e.Location as LocationCurve)?.Curve; }
                catch (Exception) { }
                if (c == null || !c.IsBound) continue;
                IList<XYZ> pts;
                try { pts = c is Line ? new[] { c.GetEndPoint(0), c.GetEndPoint(1) } : c.Tessellate(); }
                catch (Exception) { continue; }
                if (pts.Count > 9) pts = Enumerable.Range(0, 9).Select(i => pts[i * (pts.Count - 1) / 8]).ToList();
                CursorUi.Seg seg = p.Polyline(pts);
                if (seg != null) frame.Path.Add(seg);
            }
        }

        /// <summary>What a step made, for the cursor tag: "Wall 3450 × 200", "Door 0915 x 2134mm", "Wall ×3"; null if mixed.</summary>
        static string Subject(List<Element> elements)
        {
            if (elements.Count == 0) return null;
            if (elements.Count == 1) return Subject(elements[0]);
            string cat = Singular(elements[0].Category?.Name);
            if (cat == null || elements.Any(e => Singular(e.Category?.Name) != cat)) return null;
            return cat + " ×" + elements.Count;
        }

        static string Subject(Element e)
        {
            string cat = Singular(e.Category?.Name) ?? e.GetType().Name;
            try
            {
                switch (e)
                {
                    case Wall w when w.Location is LocationCurve wl:
                        return $"{cat} {Mm(wl.Curve.Length)} × {Mm(w.Width)}";
                    case Dimension d:
                        return d.NumberOfSegments > 1 ? $"{cat} ×{d.NumberOfSegments}" : $"{cat} {d.ValueString}";
                    case Grid g:
                        return $"{cat} {g.Name}";
                    case Level l:
                        return $"{cat} {l.Name}";
                    case TextNote t:
                        return $"{cat} \"{Clip((t.Text ?? "").Trim(), 24)}\"";
                    case SpatialElement s:
                        string room = s.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString();
                        return $"{cat} {s.Number} {room}".Trim();
                    case ViewSheet sheet:
                        return $"Sheet {sheet.SheetNumber}";
                    case FamilyInstance fi:
                        return $"{cat} {fi.Symbol?.Name}".Trim();
                }
                if (e.Location is LocationCurve lc) return $"{cat} {Mm(lc.Curve.Length)}";
                ElementType type = Rv.TypeElement(e);
                return type != null ? $"{cat} · {type.Name}" : cat;
            }
            catch (Exception) { return cat; }
        }

        static string Mm(double feet) => Math.Round(feet * U.MmPerFt).ToString("0", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>"Walls" -> "Wall", "Assemblies" -> "Assembly"; other words (and other languages) as they are.</summary>
        internal static string Singular(string category)
        {
            if (string.IsNullOrWhiteSpace(category)) return null;
            string c = category.Trim();
            if (c.EndsWith("ies", StringComparison.Ordinal) && c.Length > 4) return c.Substring(0, c.Length - 3) + "y";
            if (c.EndsWith("s", StringComparison.Ordinal) && !c.EndsWith("ss", StringComparison.Ordinal) && c.Length > 3) return c.Substring(0, c.Length - 1);
            return c;
        }

        /// <summary>Model point -> screen pixel for one open, non-perspective view (zoom corners + window rectangle).</summary>
        sealed class Projector
        {
            XYZ _right, _up;
            double _u0, _u1, _v0, _v1;
            public CursorUi.Rect Rect;

            public static Projector For(UIView uiv, Autodesk.Revit.DB.View view)
            {
                IList<XYZ> c = uiv.GetZoomCorners();
                Rectangle w = uiv.GetWindowRectangle();
                if (c == null || c.Count < 2 || w.Right - w.Left < 20 || w.Bottom - w.Top < 20) return null;
                var p = new Projector { _right = view.RightDirection, _up = view.UpDirection };
                p._u0 = c[0].DotProduct(p._right); p._u1 = c[1].DotProduct(p._right);
                p._v0 = c[0].DotProduct(p._up); p._v1 = c[1].DotProduct(p._up);
                if (Math.Abs(p._u1 - p._u0) < 1e-9 || Math.Abs(p._v1 - p._v0) < 1e-9) return null;
                p.Rect = new CursorUi.Rect { L = w.Left, T = w.Top, R = w.Right, B = w.Bottom };
                return p;
            }

            void ToScreen(XYZ q, out double x, out double y)
            {
                x = Rect.L + (q.DotProduct(_right) - _u0) / (_u1 - _u0) * (Rect.R - Rect.L);
                y = Rect.B - (q.DotProduct(_up) - _v0) / (_v1 - _v0) * (Rect.B - Rect.T);
            }

            /// <summary>Model points -> screen points, clamped to the view; null when the curve is off screen or a dot.</summary>
            public CursorUi.Seg Polyline(IList<XYZ> pts)
            {
                var seg = new CursorUi.Seg();
                bool inside = false;
                foreach (XYZ q in pts)
                {
                    ToScreen(q, out double x, out double y);
                    if (x >= Rect.L && x <= Rect.R && y >= Rect.T && y <= Rect.B) inside = true;
                    seg.Points.Add(new System.Windows.Point(Math.Max(Rect.L, Math.Min(Rect.R, x)), Math.Max(Rect.T, Math.Min(Rect.B, y))));
                }
                if (!inside || seg.Points.Count < 2) return null;
                double span = seg.Points.Zip(seg.Points.Skip(1), (u, v) => (v - u).Length).Sum();
                return span < 6 ? null : seg;
            }

            public CursorUi.Box Project(BoundingBoxXYZ b, string label, bool deleted)
            {
                Transform t = b.Transform ?? Transform.Identity;
                double l = double.MaxValue, top = double.MaxValue, r = double.MinValue, bot = double.MinValue;
                foreach (double x in new[] { b.Min.X, b.Max.X })
                    foreach (double y in new[] { b.Min.Y, b.Max.Y })
                        foreach (double z in new[] { b.Min.Z, b.Max.Z })
                        {
                            ToScreen(t.OfPoint(new XYZ(x, y, z)), out double sx, out double sy);
                            l = Math.Min(l, sx); r = Math.Max(r, sx); top = Math.Min(top, sy); bot = Math.Max(bot, sy);
                        }
                // clip to the view; nothing left = not on screen
                double cl = Math.Max(l, Rect.L), cr = Math.Min(r, Rect.R), ct = Math.Max(top, Rect.T), cb = Math.Min(bot, Rect.B);
                if (cr - cl < 1 || cb - ct < 1) return null;
                return new CursorUi.Box { L = cl, T = ct, R = cr, B = cb, Label = label, Deleted = deleted };
            }
        }

        // ---------------------------------------------------------------- bar buttons

        static List<ElementId> TouchedIds(Document doc)
        {
            List<long> ids;
            lock (Gate) ids = Touched.TryGetValue(doc.Title, out HashSet<long> set) ? set.ToList() : new List<long>();
            return ids.Select(Id.Make).Where(i => doc.GetElement(i) != null).ToList();
        }

        public static void SelectTouched(bool zoom)
        {
            Entry.Main?.Post(app =>
            {
                UIDocument uidoc = app.ActiveUIDocument;
                if (uidoc == null) return;
                List<ElementId> ids = TouchedIds(uidoc.Document);
                if (ids.Count == 0) { CursorUi.Toast("Nothing the AI changed is left in this model."); return; }
                uidoc.Selection.SetElementIds(ids);
                if (zoom)
                {
                    try { uidoc.ShowElements(ids); } catch (Exception) { }
                }
                CursorUi.Toast(ids.Count + " elements the AI changed are selected.");
            });
        }

        public static void ClearFeed()
        {
            lock (Gate)
            {
                Feed.Clear();
                Files.Clear();
                Touched.Clear();
                Retired.Clear();
                foreach (AgentInfo a in AllAgents()) { a.Goal = null; a.Tasks.Clear(); a.Step = 0; a.Calls = 0; a.Changes = 0; }
            }
            CursorUi.ClearModel();
            Refresh(false);
        }

        // ---------------------------------------------------------------- t3lab_narrate

        public static void Register()
        {
            Registry.Add(NarrateTool, "Show goal and steps", ToolKind.Read,
                "Tell the user what you are doing in Revit: your goal and task list appear on the T3Lab Agent Cursors bar and the current " +
                "task is ticked off as you go. Call it at the start of multi-step work (goal + tasks), with step=N when you move to " +
                "task N, and done=true at the end. Changes nothing in the model.",
                Obj(P("goal", Str("What you are doing, one short line")),
                    P("tasks", Strs("The steps you plan, short (max 8)")),
                    P("step", Int("The task you are on now, 1-based")),
                    P("done", Bool("All tasks are finished"))),
                NarrateHandler, needsDocument: false, background: true);

            Registry.Add(ControlTool, "Agent Cursors", ToolKind.App,
                "The T3Lab Agent Cursors bar that shows the user what AI apps do in Revit. action=status (default): on or off, paused, " +
                "options and each agent with its state. on: turn it on and show the bar. pause: refuse changes from every AI app until the " +
                "user presses Resume. Only the user turns it off or resumes, on the bar or the ribbon.",
                Obj(P("action", Enum("What to do (default status)", "status", "on", "pause"))),
                ControlHandler, needsDocument: false, background: true);
        }

        static object ControlHandler(ToolContext unused, Args a)
        {
            string action = (a.Str("action") ?? "status").Trim().ToLowerInvariant();
            switch (action)
            {
                case "status": break;
                case "on":
                    if (!Enabled) SetEnabled(true);
                    else Refresh(true);
                    break;
                case "pause":
                    if (!Enabled) SetEnabled(true);
                    SetPaused(true);
                    break;
                case "off":
                case "resume":
                    // the bar is the user's oversight: an AI app never hides its own work or lifts the user's pause
                    throw new ToolError("Only the user turns Agent Cursors off or resumes AI changes, on the bar or the ribbon.");
                default:
                    throw new ToolError("action: status, on or pause.");
            }
            View v = Snapshot();
            return new Dictionary<string, object>
            {
                ["enabled"] = Enabled,
                ["paused"] = v.Paused,
                ["show_on_model"] = v.ShowOnModel,
                ["follow"] = v.Follow,
                ["agents"] = v.Agents.Select(x => (object)new Dictionary<string, object>
                {
                    ["name"] = x.Name, ["state"] = x.Status, ["calls"] = x.Calls, ["changes"] = x.Changes, ["goal"] = x.Goal,
                }).ToList(),
            };
        }


        static object NarrateHandler(ToolContext unused, Args a)
        {
            List<string> tasks = a.Has("tasks") ? a.Strs("tasks").Where(t => !string.IsNullOrWhiteSpace(t)).ToList() : null;
            Narrate(CurrentAgent, a.Str("goal"), tasks, a.Int("step", 0), a.Bool("done", false));
            var result = new Dictionary<string, object> { ["shown"] = Enabled };
            if (!Enabled) result["note"] = "Agent Cursors is off in Revit; the user turns it on with Add-Ins > T3Lab MCP > Agent Cursors on the ribbon.";
            return result;
        }
    }
}
