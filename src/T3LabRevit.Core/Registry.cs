using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace T3LabRevit.Core
{
    internal enum ToolKind
    {
        /// <summary>Reads only: no transaction.</summary>
        Read,
        /// <summary>Changes the model: one Transaction = one Undo step; warnings dismissed, errors roll back.</summary>
        Write,
        /// <summary>Application level (documents, active view, selection): no transaction.</summary>
        App,
    }

    /// <summary>
    /// Which models a tool can work in. Any: the active one, another open one or one opened in the background (pinned with
    /// revit_document). Active: the active model only (it uses the UI: selection, the active view, the Python engine).
    /// scripts/check_tool_scopes.py proves that no tool declared Any reaches the UI side.
    /// </summary>
    internal enum ToolScope { Any, Active }

    internal delegate object ToolHandler(ToolContext ctx, Args args);

    internal sealed class ToolContext
    {
        public UIApplication App;
        /// <summary>Null when the call works in a model that is not the active one (pinned with revit_document).</summary>
        public UIDocument UiDoc;
        public Document Doc;
        /// <summary>Revit warnings dismissed during the call's transaction (reported back to the AI).</summary>
        public readonly List<string> Warnings = new List<string>();
        /// <summary>The same warnings with the elements Revit names in each (the change list of a dry run shows them).</summary>
        public readonly List<KeyValuePair<string, List<long>>> WarningItems = new List<KeyValuePair<string, List<long>>>();
        /// <summary>
        /// Elements the call was asked to delete (delete_elements names them, a delete action names its types or sheets, purge
        /// deletes what is unused). The delete guard (DeleteGuard.cs) lets those go; anything else deleted needs allow_delete.
        /// </summary>
        public readonly HashSet<long> AskedDeletes = new HashSet<long>();
        /// <summary>An apply by preview_token: the deletes its dry run showed (they were reviewed). Null for any other call.</summary>
        public HashSet<long> ReviewedDeletes;

        /// <summary>The model's active view, or null in a model that is not the active one (tools then need a view argument).</summary>
        public View ActiveView => UiDoc?.ActiveView;

        /// <summary>The UI of the model, for a branch of a tool that needs it; elsewhere a clear refusal, never a null.</summary>
        public UIDocument RequireUi(string what) =>
            UiDoc ?? throw new NeedsActiveException($"{what} needs the active model: '{Doc?.Title}' is not active in Revit.");

        /// <summary>The user's selection in the active model.</summary>
        public ICollection<ElementId> SelectedIds() => RequireUi("The selection").Selection.GetElementIds();
    }

    /// <summary>A pinned call reached something only the active model has; nothing was changed. Rpc answers needs_active_document.</summary>
    internal sealed class NeedsActiveException : Exception
    {
        public NeedsActiveException(string message) : base(message) { }
    }

    internal sealed class ToolDef
    {
        public string Name, Title, Description;
        public Dictionary<string, object> Schema;
        public ToolKind Kind;
        public ToolHandler Handler;
        public bool NeedsDocument = true;
        /// <summary>Write tools only: false = the handler opens its own transaction(s).</summary>
        public bool Tx = true;
        public bool Destructive;
        /// <summary>Runs on the socket thread, never touches the Revit API (t3lab_narrate).</summary>
        public bool Background;
        /// <summary>A Read tool that can also write a file (CSV, image): not advertised as read-only.</summary>
        public bool WritesFiles;
        public ToolScope Scope;
        /// <summary>
        /// Review before apply (Preview.cs, docs/review-before-apply.md): dry_run=true runs the call and rolls it back, returning
        /// the change list and a preview_token; preview_token=... applies exactly that preview, refused when the model changed.
        /// </summary>
        public bool Preview;
    }

    /// <summary>Tool result rendered as an MCP image block plus a JSON text block.</summary>
    internal sealed class ImageResult
    {
        public string Base64;
        public string MimeType = "image/png";
        public object Info;
    }

    internal static class Registry
    {
        static Dictionary<string, ToolDef> _tools = new Dictionary<string, ToolDef>();
        static readonly List<string> Order = new List<string>();

        public static int Count => _tools.Count;

        public static IEnumerable<ToolDef> All => Order.Select(n => _tools[n]);

        public static void Build()
        {
            _tools = new Dictionary<string, ToolDef>(StringComparer.Ordinal);
            Order.Clear();
            StatusTools.Register();
            AgentCursors.Register();
            DocumentTools.Register();
            ViewTools.Register();
            QueryTools.Register();
            ParameterTools.Register();
            CreateTools.Register();
            ModifyTools.Register();
            AnnotationTools.Register();
            SheetTools.Register();
            ScheduleTools.Register();
            ExportTools.Register();
            ModelTools.Register();
            ManageTools.Register();
            TemplateTools.Register();
            EditTools.Register();
            ElementTools.Register();
            CodeTools.Register();
        }

        public static void Add(string name, string title, ToolKind kind, string description, string schema, ToolHandler handler,
            bool needsDocument = true, bool tx = true, bool destructive = false, bool background = false, bool writesFiles = false,
            ToolScope scope = ToolScope.Any, bool preview = false)
        {
            if (!_tools.ContainsKey(name)) Order.Add(name);
            _tools[name] = new ToolDef
            {
                Name = name,
                Title = title,
                Kind = kind,
                Description = description,
                Schema = Json.Schema(schema),
                Handler = handler,
                NeedsDocument = needsDocument,
                Tx = tx && kind == ToolKind.Write,
                Destructive = destructive,
                Background = background,
                WritesFiles = writesFiles,
                Scope = scope,
                // a write in the call's own transaction, or one that opens exactly one itself (send_code_to_revit, which the
                // static check keeps from opening more): previewed inside a rolled-back group, applied by token
                Preview = preview && kind == ToolKind.Write,
            };
        }

        /// <summary>The argument that sends a call to another open model (stripped before the tool runs, Rpc.Execute).</summary>
        public const string DocumentPin = "revit_document";

        const string PinDescription =
            "Model to work in: title or path of an open model, also one opened in the background (manage_document open background=true). " +
            "Default: the active model. It does not switch the model the user sees";

        /// <summary>Tools that can work in any open model advertise the pin (scripts/gen_tools_snapshot.py adds the same).</summary>
        public static bool TakesPin(ToolDef t) => t.NeedsDocument && t.Scope == ToolScope.Any;

        public static ToolDef Get(string name) => _tools.TryGetValue(name, out var t) ? t : null;

        public static object ListJson()
        {
            var tools = All.Select(t => (object)new Dictionary<string, object>
            {
                ["name"] = t.Name,
                ["title"] = t.Title,
                ["description"] = t.Description,
                ["inputSchema"] = Advertised(t),
                ["annotations"] = new Dictionary<string, object>
                {
                    ["title"] = t.Title,
                    ["readOnlyHint"] = t.Kind == ToolKind.Read && !t.WritesFiles,
                    ["destructiveHint"] = t.Destructive,
                    ["openWorldHint"] = false,
                },
            }).ToList();
            return new Dictionary<string, object> { ["tools"] = tools };
        }

        /// <summary>The arguments of review before apply, added to every tool with Preview (scripts/gen_tools_snapshot.py adds the same).</summary>
        public const string DryRunArg = "dry_run";
        public const string PreviewTokenArg = "preview_token";

        const string DryRunDescription =
            "Preview only: run every check, change nothing (rolled back) and return changes [{elementId, uniqueId, category, name, field, " +
            "before, after}], warnings, errors and a preview_token";

        const string PreviewTokenDescription =
            "Apply exactly what a dry run previewed: the preview_token it returned, with the same arguments. Refused (stale_preview, " +
            "nothing changed) when the model changed since the preview";

        /// <summary>
        /// The delete guard's argument (DeleteGuard.cs, docs/delete-guard.md), added to every write tool (scripts/gen_tools_snapshot.py
        /// adds the same). The name is DeleteConsent.AllowArg.
        /// </summary>
        public const string AllowDeleteArg = "allow_delete";

        const string AllowDeleteDescription =
            "Only after the user agreed to it: let this call delete the elements a delete_needs_consent answer listed (elements it " +
            "does not name, such as doors with their wall). Without it such a call is rolled back and changes nothing";

        /// <summary>The tools that take dry_run + preview_token (health lists them; the Harness stages exactly these).</summary>
        public static IEnumerable<string> PreviewTools => All.Where(t => t.Preview).Select(t => t.Name);

        /// <summary>
        /// The schema as tools/list shows it: plus revit_document for Any tools, plus dry_run / preview_token for Preview tools,
        /// plus allow_delete for Write tools.
        /// A copy: the stored schema is shared, never changed.
        /// </summary>
        static Dictionary<string, object> Advertised(ToolDef t)
        {
            if (!TakesPin(t) && !t.Preview && t.Kind != ToolKind.Write) return t.Schema;
            var copy = new Dictionary<string, object>(t.Schema);
            var props = t.Schema.TryGetValue("properties", out object p) && p is Dictionary<string, object> d
                ? new Dictionary<string, object>(d) : new Dictionary<string, object>();
            if (t.Preview)
            {
                props[DryRunArg] = new Dictionary<string, object> { ["type"] = "boolean", ["description"] = DryRunDescription };
                props[PreviewTokenArg] = new Dictionary<string, object> { ["type"] = "string", ["description"] = PreviewTokenDescription };
            }
            if (t.Kind == ToolKind.Write) props[AllowDeleteArg] = new Dictionary<string, object> { ["type"] = "boolean", ["description"] = AllowDeleteDescription };
            if (TakesPin(t)) props[DocumentPin] = new Dictionary<string, object> { ["type"] = "string", ["description"] = PinDescription };
            copy["properties"] = props;
            return copy;
        }
    }

    /// <summary>Helpers to write JSON schemas compactly (single quotes, no quotes inside descriptions).</summary>
    internal static class Sch
    {
        public static string Obj(params string[] props) => ObjR("", props);

        /// <summary>Object schema; required is a comma-separated list of property names.</summary>
        public static string ObjR(string required, params string[] props)
        {
            string req = string.IsNullOrEmpty(required)
                ? ""
                : ",'required':[" + string.Join(",", required.Split(',').Select(r => "'" + r.Trim() + "'")) + "]";
            return "{'type':'object','properties':{" + string.Join(",", props) + "}" + req + "}";
        }

        public static string P(string name, string schema) => "'" + name + "':" + schema;
        public static string Str(string d) => "{'type':'string','description':'" + d + "'}";
        public static string Num(string d) => "{'type':'number','description':'" + d + "'}";
        public static string Int(string d) => "{'type':'integer','description':'" + d + "'}";
        public static string Bool(string d) => "{'type':'boolean','description':'" + d + "'}";
        public static string Any(string d) => "{'description':'" + d + "'}";
        public static string Strs(string d) => "{'type':'array','items':{'type':'string'},'description':'" + d + "'}";
        public static string IdList(string d) => "{'type':'array','items':{'type':'integer'},'description':'" + d + "'}";
        public static string Pt(string d) => "{'type':'array','items':{'type':'number'},'minItems':2,'maxItems':3,'description':'" + d + "'}";
        public static string Pts(string d) => "{'type':'array','items':{'type':'array','items':{'type':'number'}},'description':'" + d + "'}";
        public static string Enum(string d, params string[] values) =>
            "{'type':'string','enum':[" + string.Join(",", values.Select(v => "'" + v + "'")) + "],'description':'" + d + "'}";
        public static string ObjAny(string d) => "{'type':'object','description':'" + d + "'}";
        public static string Arr(string d, string itemSchema) => "{'type':'array','items':" + itemSchema + ",'description':'" + d + "'}";

        public const string Ids = "'element_ids':{'type':'array','items':{'type':'integer'},'description':'Element ids (from query_elements, get_selection or a create tool)'}";
        public const string Limit = "'limit':{'type':'integer','description':'Max rows returned (default 200)'}";
        public const string Offset = "'offset':{'type':'integer','description':'Rows to skip, for paging'}";
    }
}
