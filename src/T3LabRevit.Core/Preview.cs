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
                        try { result = Invoke(ctx, def, args); }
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
                if (Diff(el, kv.Key, Fields(el), kv.Value, rows)) modified++;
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

        /// <summary>
        /// The call once: in its own transaction (one Undo step), or, for a tool that opens it itself (send_code_to_revit with
        /// transaction=true; nothing to open with transaction=false), straight to the handler.
        /// </summary>
        static object Invoke(ToolContext ctx, ToolDef def, Args args) =>
            def.Tx ? Rpc.InTransaction(ctx, def.Title, () => def.Handler(ctx, args)) : def.Handler(ctx, args);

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
            try { result = Invoke(ctx, def, args); }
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
            // read back what the user reviewed: did each value land as the dry run showed it?
            answer["verify"] = WriteCheck.Compare(Reviewed(stored.Rows), Reader(doc));
            return answer;
        }

        /// <summary>
        /// What the reviewed rows promise: every value as the dry run showed it after the call, and the deleted elements gone.
        /// Rows without values ("modified", more elements than were compared) promise nothing one by one.
        /// </summary>
        static IEnumerable<WriteCheck.Expect> Reviewed(List<Dictionary<string, object>> rows)
        {
            foreach (Dictionary<string, object> r in rows ?? new List<Dictionary<string, object>>())
            {
                if (!(r.TryGetValue("field", out object f) && f is string field) || field == WriteCheck.ModifiedField) continue;
                if (!(r.TryGetValue("elementId", out object idv) && idv is long id)) continue;
                r.TryGetValue("uniqueId", out object uid);
                r.TryGetValue("after", out object after);
                yield return new WriteCheck.Expect
                {
                    Id = id,
                    UniqueId = uid as string,
                    Field = field,
                    Expected = new WriteCheck.Value { Shown = after, Key = Json.Write(after) },
                };
            }
        }

        // ---------------------------------------------------------------- after every direct write (no preview_token)

        /// <summary>The health capability: every write answers model_changes, and an apply by token answers verify.</summary>
        public const string VerifyCapability = "write_verify";

        /// <summary>Rows in one direct write's answer (changes_total counts them all): the agent reads it after every write.</summary>
        const int MaxRecordRows = 200;

        /// <summary>Who an element was, kept from before the call: a deleted element can no longer say.</summary>
        sealed class Who
        {
            public string UniqueId, Category, Name;

            public static Who Of(Element el) => new Who { UniqueId = Safe(() => el.UniqueId), Category = Safe(() => el.Category?.Name), Name = Rv.SafeName(el) };
        }

        /// <summary>
        /// A write without preview_token (docs/review-before-apply.md, "After every write"). The call runs as before, one Undo
        /// step; its answer gets model_changes: {effects, changes, changes_total, deleted_other, verify}.
        ///
        /// - changes: created elements (exists false → true), the element_ids the call names (each changed value, before →
        ///   after, or exists true → false when it went), and other elements Revit changed ("modified", without values).
        /// - effects.deleted counts the named elements only; deleted_other counts what else went (Revit's joins and helpers;
        ///   the delete guard has already refused a hidden delete of the user's elements unless allow_delete was given).
        /// - verify: the values the call left just before the commit (after a regeneration), compared with the model after
        ///   it, for the values the call changed on the named elements and for the elements its result names (element_ids:
        ///   they still exist, and where they are). A call with its own transactions (send_code_to_revit) is not_checked.
        /// </summary>
        public static object Record(ToolContext ctx, ToolDef def, Args args, bool ownTransactions)
        {
            Document doc = ctx.Doc;
            var named = new List<long>();
            try { named.AddRange(args.Ids("element_ids").Select(Id.V).Distinct().Take(MaxCompared)); }
            catch (ToolError) { }
            var before = new Dictionary<long, Dictionary<string, Field>>();
            var who = new Dictionary<long, Who>();
            foreach (long v in named)
            {
                Element el = doc.GetElement(Id.Make(v));
                if (el == null) continue;
                before[v] = Fields(el);
                who[v] = Who.Of(el);
            }

            // null value: the call deleted it
            var intended = new Dictionary<long, Dictionary<string, Field>>();
            var cap = new Capture { Doc = doc, DryRun = false };
            _capture = cap;
            object result;
            try
            {
                if (ownTransactions) result = def.Handler(ctx, args);
                else result = Rpc.InTransaction(ctx, def.Title, () =>
                {
                    object r = def.Handler(ctx, args);
                    try { doc.Regenerate(); }
                    catch (Exception) { }
                    foreach (long v in named.Concat(ResultIds(r)).Distinct().Take(MaxCompared))
                    {
                        Element el = doc.GetElement(Id.Make(v));
                        intended[v] = el == null ? null : Fields(el);
                        if (el != null && !who.ContainsKey(v)) who[v] = Who.Of(el);
                    }
                    return r;
                });
            }
            finally
            {
                if (_capture == cap) _capture = null;
            }

            var rows = new List<Dictionary<string, object>>();
            int created = 0, modified = 0, deleted = 0;
            foreach (long v in cap.Added)
            {
                Element el = doc.GetElement(Id.Make(v));
                if (el?.Category == null) continue;   // sketch planes, internal helpers
                created++;
                rows.Add(Row(el, v, WriteCheck.ExistsField, false, true, null));
            }
            foreach (KeyValuePair<long, Dictionary<string, Field>> kv in before)
            {
                Element el = doc.GetElement(Id.Make(kv.Key));
                if (el == null)
                {
                    deleted++;
                    rows.Add(RowOf(kv.Key, who[kv.Key], WriteCheck.ExistsField, true, false, null));
                    continue;
                }
                Dictionary<string, Field> now = Fields(el);
                if (Diff(el, kv.Key, kv.Value, now, rows)) modified++;
            }
            foreach (long v in cap.Modified.Where(v => !before.ContainsKey(v) && !cap.Added.Contains(v) && !cap.Deleted.Contains(v)))
            {
                Element el = doc.GetElement(Id.Make(v));
                if (el?.Category == null) continue;
                modified++;
                rows.Add(Row(el, v, WriteCheck.ModifiedField, null, null, null));
            }
            int deletedOther = cap.Deleted.Count(v => !before.ContainsKey(v));

            // what the call meant to leave: the values it changed on the named elements, and the elements its result names
            var uids = who.ToDictionary(k => k.Key, k => k.Value.UniqueId);
            var expect = new List<WriteCheck.Expect>();
            if (!ownTransactions)
            {
                expect.AddRange(WriteCheck.Changed(Check(before), Check(intended.Where(k => before.ContainsKey(k.Key))), uids));
                foreach (KeyValuePair<long, Dictionary<string, Field>> kv in intended.Where(k => !before.ContainsKey(k.Key) && k.Value != null))
                {
                    uids.TryGetValue(kv.Key, out string uid);
                    expect.Add(new WriteCheck.Expect { Id = kv.Key, UniqueId = uid, Field = WriteCheck.ExistsField, Expected = new WriteCheck.Value { Shown = true, Key = "true" } });
                    if (kv.Value.TryGetValue("Location", out Field loc))
                        expect.Add(new WriteCheck.Expect { Id = kv.Key, UniqueId = uid, Field = "Location", Expected = new WriteCheck.Value { Shown = loc.Value, Key = loc.Key } });
                }
            }

            var answer = result as Dictionary<string, object> ?? new Dictionary<string, object>();
            if (result != null && !(result is Dictionary<string, object>)) answer["result"] = result;
            answer["model_changes"] = new Dictionary<string, object>
            {
                ["effects"] = Effects(created, modified, deleted),
                ["deleted_other"] = deletedOther,
                ["changes"] = rows.Take(MaxRecordRows).Cast<object>().ToList(),
                ["changes_total"] = rows.Count,
                ["verify"] = WriteCheck.Compare(expect, Reader(doc)),
            };
            return answer;
        }

        /// <summary>Items one read_back call reads.</summary>
        const int MaxReadBack = 2000;

        /// <summary>
        /// read_back: the current value of each {unique_id or element_id, field}, as the change rows show it (Fields). A client
        /// whose apply timed out compares them with the rows it reviewed, by uniqueId, to see which landed.
        /// </summary>
        public static object ReadBack(ToolContext ctx, Args args)
        {
            Document doc = ctx.Doc;
            List<Args> items = args.Objs("items");
            if (items.Count > MaxReadBack) throw new ToolError($"At most {MaxReadBack} items per call; split the list.");
            var cache = new Dictionary<long, Dictionary<string, Field>>();
            var list = new List<object>();
            foreach (Args it in items)
            {
                string uid = it.Str("unique_id");
                ElementId byId = it.IdOrNull("element_id");
                string field = it.Str("field") ?? WriteCheck.ExistsField;
                Element el = null;
                if (!string.IsNullOrEmpty(uid))
                {
                    try { el = doc.GetElement(uid); }
                    catch (Exception) { el = null; }
                }
                if (el == null && byId != null && string.IsNullOrEmpty(uid)) el = doc.GetElement(byId);
                var row = new Dictionary<string, object>
                {
                    ["unique_id"] = el != null ? Safe(() => el.UniqueId) : uid,
                    ["element_id"] = el != null ? (object)Id.V(el.Id) : (byId != null ? (object)Id.V(byId) : null),
                    ["field"] = field,
                    ["exists"] = el != null,
                };
                if (field == WriteCheck.ExistsField) row["value"] = el != null;
                else if (el != null)
                {
                    long key = Id.V(el.Id);
                    if (!cache.TryGetValue(key, out Dictionary<string, Field> fields)) cache[key] = fields = Fields(el);
                    fields.TryGetValue(field, out Field f);
                    row["value"] = f?.Value;
                    if (f?.Unit != null) row["unit"] = f.Unit;
                }
                else row["value"] = null;
                list.Add(row);
            }
            return new Dictionary<string, object> { ["items"] = list, ["count"] = list.Count };
        }

        /// <summary>The changed values of one element as rows (before → after); true when anything changed.</summary>
        static bool Diff(Element el, long id, Dictionary<string, Field> before, Dictionary<string, Field> after, List<Dictionary<string, object>> rows)
        {
            bool any = false;
            foreach (KeyValuePair<string, Field> f in after)
            {
                before.TryGetValue(f.Key, out Field b);
                if (b != null && b.Key == f.Value.Key) continue;
                any = true;
                rows.Add(Row(el, id, f.Key, b?.Value, f.Value.Value, f.Value.Unit ?? b?.Unit));
            }
            foreach (KeyValuePair<string, Field> b in before)
            {
                if (after.ContainsKey(b.Key)) continue;
                any = true;
                rows.Add(Row(el, id, b.Key, b.Value.Value, null, b.Value.Unit));
            }
            return any;
        }

        /// <summary>The element_ids a tool's result names (created or changed elements), as ids.</summary>
        static IEnumerable<long> ResultIds(object result)
        {
            var ids = new List<long>();
            if (!(result is Dictionary<string, object> d) || !d.TryGetValue("element_ids", out object x) || x is string || !(x is System.Collections.IEnumerable items))
                return ids;
            foreach (object item in items)
            {
                try { ids.Add(Convert.ToInt64(item, System.Globalization.CultureInfo.InvariantCulture)); }
                catch (Exception) { }
            }
            return ids;
        }

        /// <summary>An element's values now, for WriteCheck; null when it no longer exists.</summary>
        static Func<long, IDictionary<string, WriteCheck.Value>> Reader(Document doc) => id =>
        {
            Element el = doc.GetElement(Id.Make(id));
            return el == null ? null : Check(Fields(el));
        };

        static IDictionary<string, WriteCheck.Value> Check(Dictionary<string, Field> fields) =>
            fields?.ToDictionary(f => f.Key, f => new WriteCheck.Value { Shown = f.Value.Value, Key = f.Value.Key }, StringComparer.Ordinal);

        static IDictionary<long, IDictionary<string, WriteCheck.Value>> Check(IEnumerable<KeyValuePair<long, Dictionary<string, Field>>> byId)
        {
            var d = new Dictionary<long, IDictionary<string, WriteCheck.Value>>();
            foreach (KeyValuePair<long, Dictionary<string, Field>> kv in byId) d[kv.Key] = Check(kv.Value);
            return d;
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

        /// <summary>A row of an element that is no longer in the model, from what it was before the call.</summary>
        static Dictionary<string, object> RowOf(long id, Who w, string field, object before, object after, string unit)
        {
            var r = new Dictionary<string, object>
            {
                ["elementId"] = id,
                ["uniqueId"] = w?.UniqueId,
                ["category"] = w?.Category,
                ["name"] = w?.Name,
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
