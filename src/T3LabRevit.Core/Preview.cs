using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;

namespace T3LabRevit.Core
{
    /// <summary>
    /// Review before apply for the write tools registered with preview: true (docs/review-before-apply.md).
    ///
    /// Dry run (dry_run=true): the tool runs for real, in its own transaction inside a TransactionGroup, so Revit's checks
    /// and failure processing happen as on apply; then the group is rolled back and nothing stays in the model or the Undo
    /// list. What changed is read from DocumentChanged (added / modified / deleted ids) and from the values of those
    /// elements before the roll back (after) and after it (before). The answer is the tool's own result plus dry_run,
    /// tool, changes, changes_total, warnings, errors, effects, can_apply and preview_token.
    ///
    /// Apply (preview_token=...): the token is redeemed (PreviewTokens: single use, 15 min, same tool, same argument hash,
    /// same model, and the model's change counter unchanged since the dry run) and the call runs once, one Undo step.
    /// Anything else is refused with stale_preview before Revit is touched.
    ///
    /// Main thread only (Revit API); the store and the counters are in PreviewTokens.cs.
    /// </summary>
    internal static class Preview
    {
        internal static readonly DocStates Docs = new DocStates();
        internal static readonly PreviewTokens Tokens = new PreviewTokens();

        /// <summary>Rows in one answer (changes_total counts them all), and elements whose values are compared one by one.</summary>
        const int MaxRows = 5000, MaxCompared = 2000;

        /// <summary>The health capability the Harness looks for.</summary>
        public const string Capability = "dry_run";

        sealed class Capture
        {
            public Document Doc;
            /// <summary>A dry run: its own commits and its roll back are not changes of the model.</summary>
            public bool DryRun;
            public bool RollingBack;
            public readonly HashSet<long> Added = new HashSet<long>(), Modified = new HashSet<long>(), Deleted = new HashSet<long>();
        }

        static Capture _capture;

        /// <summary>What identifies a model in this Revit: its path, or its title while it was never saved.</summary>
        public static string DocKey(Document doc)
        {
            string path = doc.PathName;
            return string.IsNullOrEmpty(path) ? "unsaved:" + doc.Title : path;
        }

        static bool Same(Document a, Document b) => a != null && b != null && (ReferenceEquals(a, b) || a.Equals(b));

        /// <summary>dry_run=true on a call, never throwing (Agent Cursors asks before the call is checked).</summary>
        public static bool IsDryRun(ToolDef def, Args args)
        {
            if (def == null || !def.Preview) return false;
            try { return args.Bool(Registry.DryRunArg, false); }
            catch (ToolError) { return false; }
        }

        // ---------------------------------------------------------------- model change tracking (Revit events, main thread)

        /// <summary>Application.DocumentChanged: every commit, undo and redo, by anyone (the user, another add-in, a tool).</summary>
        public static void OnDocumentChanged(object sender, DocumentChangedEventArgs e)
        {
            try
            {
                Document doc = e.GetDocument();
                DeleteGuard.Observe(doc, e);
                Capture c = _capture;
                bool ours = c != null && Same(c.Doc, doc);
                if (ours && !c.RollingBack)
                {
                    foreach (ElementId id in e.GetAddedElementIds()) c.Added.Add(Id.V(id));
                    foreach (ElementId id in e.GetModifiedElementIds()) c.Modified.Add(Id.V(id));
                    foreach (ElementId id in e.GetDeletedElementIds())
                    {
                        long v = Id.V(id);
                        if (!c.Added.Remove(v)) c.Deleted.Add(v);
                    }
                }
                // a dry run leaves the model as it was: its commit and roll back do not make earlier previews stale
                if (!(ours && c.DryRun)) Docs.Changed(DocKey(doc));
            }
            catch (Exception ex) { Log.Error("preview changed: " + ex.Message); }
        }

        /// <summary>Reload latest / synchronize with central bring other people's changes in: previews made before are stale.</summary>
        public static void OnReloaded(Document doc)
        {
            try { if (doc != null) Docs.Changed(DocKey(doc)); }
            catch (Exception ex) { Log.Error("preview reload: " + ex.Message); }
        }

        public static void OnClosing(Document doc)
        {
            try
            {
                if (doc == null) return;
                string key = DocKey(doc);
                Tokens.ForgetDocument(key);
                Docs.Forget(key);
            }
            catch (Exception ex) { Log.Error("preview close: " + ex.Message); }
        }

        // ---------------------------------------------------------------- dry run

        public static object DryRun(ToolContext ctx, ToolDef def, Args args, string argsHash)
        {
            Document doc = ctx.Doc;
            object result = null;
            bool blocked = false;
            var errors = new List<object>();
            var created = new List<Dictionary<string, object>>();
            var after = new Dictionary<long, Dictionary<string, Field>>();
            var cap = new Capture { Doc = doc, DryRun = true };
            _capture = cap;
            try
            {
                using (var group = new TransactionGroup(doc, "T3Lab MCP · preview · " + def.Title))
                {
                    if (group.Start() != TransactionStatus.Started)
                        throw new ToolError("Revit could not start a transaction (another edit is open). Nothing was changed.");
                    try
                    {
                        try { result = Rpc.InTransaction(ctx, def.Title, () => def.Handler(ctx, args)); }
                        catch (ToolError te) { blocked = true; errors.Add(Error(null, null, te.Message)); }
                        catch (Autodesk.Revit.Exceptions.ApplicationException re) { blocked = true; errors.Add(Error(null, null, "Revit: " + re.Message)); }

                        // the model as the call leaves it, read before the roll back
                        foreach (long v in cap.Added)
                        {
                            Element el = doc.GetElement(Id.Make(v));
                            if (el?.Category == null) continue;   // sketch planes, internal helpers
                            created.Add(Row(el, v, "exists", false, true, null));
                        }
                        foreach (long v in Compared(cap, args))
                        {
                            Element el = doc.GetElement(Id.Make(v));
                            if (el != null) after[v] = Fields(el);
                        }
                    }
                    finally
                    {
                        cap.RollingBack = true;
                        if (group.HasStarted() && !group.HasEnded()) group.RollBack();
                    }
                }
            }
            finally
            {
                if (_capture == cap) _capture = null;
            }

            // the model as it is again: before values, and what the call deleted
            var rows = new List<Dictionary<string, object>>();
            int modified = 0;
            foreach (KeyValuePair<long, Dictionary<string, Field>> kv in after)
            {
                Element el = doc.GetElement(Id.Make(kv.Key));
                if (el == null) continue;
                Dictionary<string, Field> before = Fields(el);
                bool any = false;
                foreach (KeyValuePair<string, Field> f in kv.Value)
                {
                    before.TryGetValue(f.Key, out Field b);
                    if (b != null && b.Key == f.Value.Key) continue;
                    any = true;
                    rows.Add(Row(el, kv.Key, f.Key, b?.Value, f.Value.Value, f.Value.Unit ?? b?.Unit));
                }
                foreach (KeyValuePair<string, Field> b in before)
                {
                    if (kv.Value.ContainsKey(b.Key)) continue;
                    any = true;
                    rows.Add(Row(el, kv.Key, b.Key, b.Value.Value, null, b.Value.Unit));
                }
                if (any) modified++;
            }
            // more modified elements than compared one by one: listed without their values
            foreach (long v in cap.Modified.Where(v => !after.ContainsKey(v) && !cap.Added.Contains(v) && !cap.Deleted.Contains(v)))
            {
                Element el = doc.GetElement(Id.Make(v));
                if (el?.Category == null) continue;
                modified++;
                rows.Add(Row(el, v, "modified", null, null, null));
            }
            int deleted = 0;
            foreach (long v in cap.Deleted)
            {
                Element el = doc.GetElement(Id.Make(v));
                if (el?.Category == null) continue;
                deleted++;
                rows.Add(Row(el, v, "exists", true, false, null));
            }

            var answer = result as Dictionary<string, object> ?? new Dictionary<string, object>();
            if (result != null && !(result is Dictionary<string, object>)) answer["result"] = result;
            errors.AddRange(Failed(answer));
            bool canApply = !blocked && result != null;
            List<Dictionary<string, object>> all = created.Concat(rows).ToList();
            string key = DocKey(doc);
            PreviewTicket ticket = canApply
                ? Tokens.Issue(def.Name, argsHash, key, doc.Title, Docs.Current(key),
                    new Stored { Rows = rows, Modified = modified, Deleted = deleted, DeletedIds = new HashSet<long>(cap.Deleted) })
                : null;

            answer["dry_run"] = true;
            answer["tool"] = def.Name;
            answer["changes"] = all.Take(MaxRows).Cast<object>().ToList();
            answer["changes_total"] = all.Count;
            answer["warnings"] = Warnings(ctx);
            answer["errors"] = errors;
            answer["effects"] = Effects(created.Count, modified, deleted);
            answer["can_apply"] = canApply;
            answer["preview_token"] = ticket?.Token;
            if (ticket != null) answer["expires_in_s"] = (int)Tokens.Ttl.TotalSeconds;
            answer["note"] = canApply
                ? "Nothing was changed. To apply exactly this, call the same tool with the same arguments and preview_token (once, within " +
                  (int)Tokens.Ttl.TotalMinutes + " min, while the model stays as it is). Ids of created elements are provisional."
                : "Nothing was changed, and this call cannot be applied as it is: see errors.";
            return answer;
        }

        /// <summary>What a token keeps for its apply: the reviewed rows of existing elements, and the counts.</summary>
        sealed class Stored
        {
            public List<Dictionary<string, object>> Rows;
            public int Modified, Deleted;
            /// <summary>Every id the dry run deleted, helpers included: the apply may delete these (the delete guard).</summary>
            public HashSet<long> DeletedIds;
        }

        /// <summary>Elements to compare: what Revit reported as modified, plus the element_ids the call names (in case it did not).</summary>
        static IEnumerable<long> Compared(Capture cap, Args args)
        {
            var named = new List<long>();
            try { named.AddRange(args.Ids("element_ids").Select(Id.V)); }
            catch (ToolError) { }
            return cap.Modified.Concat(named).Distinct().Where(v => !cap.Added.Contains(v) && !cap.Deleted.Contains(v)).Take(MaxCompared).ToList();
        }

        // ---------------------------------------------------------------- apply

        public static object Apply(ToolContext ctx, ToolDef def, Args args, string token, string argsHash)
        {
            Document doc = ctx.Doc;
            string key = DocKey(doc);
            PreviewRefusal why = Tokens.Redeem(token, def.Name, argsHash, key, Docs.Current(key), out PreviewTicket ticket);
            if (why != PreviewRefusal.None) throw new StalePreviewException(why, def.Name, ticket?.DocTitle ?? doc.Title);
            var stored = ticket.Payload as Stored ?? new Stored { Rows = new List<Dictionary<string, object>>() };
            // what the dry run showed was reviewed: its deletes are not hidden ones (DeleteGuard)
            ctx.ReviewedDeletes = stored.DeletedIds ?? new HashSet<long>();

            var cap = new Capture { Doc = doc, DryRun = false };
            _capture = cap;
            object result;
            try { result = Rpc.InTransaction(ctx, def.Title, () => def.Handler(ctx, args)); }
            finally
            {
                if (_capture == cap) _capture = null;
            }

            var created = new List<Dictionary<string, object>>();
            foreach (long v in cap.Added)
            {
                Element el = doc.GetElement(Id.Make(v));
                if (el?.Category != null) created.Add(Row(el, v, "exists", false, true, null));
            }
            List<Dictionary<string, object>> all = created.Concat(stored.Rows).ToList();
            var answer = result as Dictionary<string, object> ?? new Dictionary<string, object>();
            if (result != null && !(result is Dictionary<string, object>)) answer["result"] = result;
            answer["applied_preview"] = true;
            answer["changes"] = all.Take(MaxRows).Cast<object>().ToList();
            answer["changes_total"] = all.Count;
            answer["warnings"] = Warnings(ctx);
            answer["errors"] = Failed(answer);
            answer["effects"] = Effects(created.Count, stored.Modified, stored.Deleted);
            return answer;
        }

        // ---------------------------------------------------------------- rows

        static Dictionary<string, object> Effects(int created, int modified, int deleted) =>
            new Dictionary<string, object> { ["created"] = created, ["modified"] = modified, ["deleted"] = deleted };

        static Dictionary<string, object> Row(Element el, long id, string field, object before, object after, string unit)
        {
            var r = new Dictionary<string, object>
            {
                ["elementId"] = id,
                ["uniqueId"] = Safe(() => el.UniqueId),
                ["category"] = Safe(() => el.Category?.Name),
                ["name"] = Rv.SafeName(el),
                ["field"] = field,
                ["before"] = before,
                ["after"] = after,
            };
            if (unit != null) r["unit"] = unit;
            return r;
        }

        static Dictionary<string, object> Error(long? id, string field, string message) =>
            new Dictionary<string, object> { ["elementId"] = id, ["field"] = field, ["message"] = message };

        /// <summary>Per-element failures a tool reports in its result ("failed": [{element_id, parameter, error}]), as errors.</summary>
        static List<object> Failed(Dictionary<string, object> result)
        {
            var list = new List<object>();
            if (!result.TryGetValue("failed", out object f) || !(f is IEnumerable<object> items)) return list;
            foreach (object item in items)
            {
                if (!(item is Dictionary<string, object> d)) continue;
                long? id = null;
                foreach (string k in new[] { "element_id", "id", "elementId" })
                    if (d.TryGetValue(k, out object v) && v != null)
                    {
                        try { id = Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture); break; }
                        catch (Exception) { }
                    }
                d.TryGetValue("parameter", out object p);
                d.TryGetValue("error", out object m);
                if (m == null) d.TryGetValue("message", out m);
                list.Add(Error(id, p as string, Convert.ToString(m ?? "failed", System.Globalization.CultureInfo.InvariantCulture)));
            }
            return list;
        }

        /// <summary>Revit warnings of the call ({message, elementIds}), each message once.</summary>
        static List<object> Warnings(ToolContext ctx) =>
            ctx.WarningItems.GroupBy(w => w.Key)
                .Select(g => (object)new Dictionary<string, object>
                {
                    ["message"] = g.Key,
                    ["elementIds"] = g.SelectMany(w => w.Value).Distinct().Take(200).Cast<object>().ToList(),
                })
                .Take(50).ToList();

        static string Safe(Func<string> get)
        {
            try { return get(); }
            catch (Exception) { return null; }
        }

        // ---------------------------------------------------------------- element values

        /// <summary>One value of an element as the change list shows it; Key compares two of them.</summary>
        sealed class Field
        {
            public object Value;
            public string Unit, Key;
        }

        /// <summary>Name, text (text notes), location and every parameter, in tool units (mm, m2, m3, degrees).</summary>
        static Dictionary<string, Field> Fields(Element el)
        {
            var d = new Dictionary<string, Field>(StringComparer.Ordinal);
            void Add(string name, object value, string unit)
            {
                if (string.IsNullOrEmpty(name) || d.ContainsKey(name)) return;
                d[name] = new Field { Value = value, Unit = unit, Key = Json.Write(value) };
            }
            Add("Name", Rv.SafeName(el), null);
            if (el is TextNote note) Add("Text", Safe(() => note.Text), null);
            try { Add("Location", Rv.Location(el), null); }
            catch (Exception) { }
            try
            {
                foreach (Parameter p in el.Parameters)
                {
                    if (p?.Definition == null || Ignore(p)) continue;
                    Add(p.Definition.Name, Value(p), Rv.UnitOf(p));
                }
            }
            catch (Exception) { }
            return d;
        }

        /// <summary>Parameters Revit changes as a side effect of any edit (who edited it), not part of the change.</summary>
        static bool Ignore(Parameter p)
        {
            try { return p.Definition is InternalDefinition i && i.BuiltInParameter == BuiltInParameter.EDITED_BY; }
            catch (Exception) { return false; }
        }

        /// <summary>Numbers in tool units, yes/no as true/false, ids as the element name, other integers as Revit shows them.</summary>
        static object Value(Parameter p)
        {
            try
            {
                if (!p.HasValue) return null;
                switch (p.StorageType)
                {
                    case StorageType.ElementId: return Rv.SafeValueString(p) ?? Rv.Value(p);
                    case StorageType.Integer:
                    {
                        object v = Rv.Value(p);
                        if (v is bool) return v;
                        string shown = Rv.SafeValueString(p);
                        return string.IsNullOrEmpty(shown) ? v : shown;
                    }
                    default: return Rv.Value(p);
                }
            }
            catch (Exception) { return null; }
        }
    }

    /// <summary>An apply whose preview_token cannot be used; nothing ran. Rpc answers stale_preview.</summary>
    internal sealed class StalePreviewException : Exception
    {
        public readonly PreviewRefusal Why;

        public StalePreviewException(PreviewRefusal why, string tool, string document) : base(Text(why, tool, document))
        {
            Why = why;
        }

        static string Text(PreviewRefusal why, string tool, string document)
        {
            switch (why)
            {
                case PreviewRefusal.DocumentChanged: return $"'{document}' changed since the preview of {tool}. Nothing was changed.";
                case PreviewRefusal.ArgumentsChanged: return $"The arguments differ from the preview of {tool}. Nothing was changed.";
                case PreviewRefusal.ToolMismatch: return $"This preview_token is for another tool, not {tool}. Nothing was changed.";
                case PreviewRefusal.DocumentMismatch: return $"This preview_token is for another model, not '{document}'. Nothing was changed.";
                case PreviewRefusal.Expired: return $"The preview of {tool} expired. Nothing was changed.";
                case PreviewRefusal.Used: return $"This preview_token was already used (a token applies once). Nothing was changed.";
                default: return $"Unknown preview_token (Revit or the add-in may have restarted since the preview). Nothing was changed.";
            }
        }
    }
}
