using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;

namespace T3LabRevit.Core
{
    /// <summary>
    /// The delete guard (docs/delete-guard.md): a write may not delete elements nobody asked for, in any mode of any client.
    ///
    /// Every write call that changes a model (the write tools, an apply by preview_token, send_code_to_revit) runs inside a
    /// TransactionGroup while DocumentChanged collects the ids it deletes. When it is done, the ids the call was asked to delete
    /// (ToolContext.AskedDeletes) and those its preview showed (ToolContext.ReviewedDeletes) are taken out. Anything left is a
    /// hidden delete: unless the call has allow_delete=true, the group is rolled back (nothing changed, no Undo entry) and the
    /// call answers delete_needs_consent with how many, which categories and which elements. Otherwise the group is assimilated:
    /// one Undo step, named as before.
    ///
    /// Revit's own helpers (elements without a category, such as sketch planes) are not the user's: when only those went, the
    /// call runs once more, without the group. That needs a call that does the same twice, so send_code_to_revit (its code may
    /// write files) and an apply by token (spent) are refused instead.
    ///
    /// A dry run is not guarded: it is rolled back anyway and lists every delete. Main thread only (Revit API).
    /// </summary>
    internal static class DeleteGuard
    {
        sealed class Watch
        {
            public Document Doc;
            public bool RollingBack;
            public readonly HashSet<long> Added = new HashSet<long>(), Deleted = new HashSet<long>();
        }

        static Watch _watch;

        /// <summary>From Preview.OnDocumentChanged (one handler for both): the ids a guarded call adds and deletes.</summary>
        public static void Observe(Document doc, DocumentChangedEventArgs e)
        {
            Watch w = _watch;
            if (w == null || w.RollingBack || doc == null || !(ReferenceEquals(w.Doc, doc) || w.Doc.Equals(doc))) return;
            foreach (ElementId id in e.GetAddedElementIds()) w.Added.Add(Id.V(id));
            foreach (ElementId id in e.GetDeletedElementIds())
            {
                long v = Id.V(id);
                if (!w.Added.Remove(v)) w.Deleted.Add(v);   // made and removed by the same call: nothing of the model's
            }
        }

        /// <summary>
        /// Runs a write call under the guard. undoName is the Undo entry the call makes ("T3Lab MCP · " is added); allowed is
        /// allow_delete=true; canRunAgain says whether the call may run a second time when only Revit's helpers went.
        /// </summary>
        public static object Run(ToolContext ctx, ToolDef def, string undoName, bool allowed, bool canRunAgain, Func<object> call)
        {
            Document doc = ctx.Doc;
            if (_watch != null) return call();   // a call inside a guarded call: the outer one guards
            var w = new Watch { Doc = doc };
            _watch = w;
            List<long> hidden;
            object result;
            try
            {
                using (var group = new TransactionGroup(doc, "T3Lab MCP · " + undoName))
                {
                    if (group.Start() != TransactionStatus.Started)
                        throw new ToolError("Revit could not start a transaction (another edit is open). Nothing was changed.");
                    try
                    {
                        result = call();
                    }
                    catch
                    {
                        w.RollingBack = true;
                        if (group.HasStarted() && !group.HasEnded()) group.RollBack();
                        throw;
                    }
                    hidden = DeleteConsent.Unasked(w.Deleted, ctx.AskedDeletes, ctx.ReviewedDeletes, allowed);
                    if (hidden.Count == 0)
                    {
                        if (group.Assimilate() != TransactionStatus.Committed)
                            throw new ToolError("Revit did not keep the change (its transaction group was not committed).");
                        return result;
                    }
                    w.RollingBack = true;
                    group.RollBack();
                }
            }
            finally
            {
                if (_watch == w) _watch = null;
            }

            // rolled back: the deleted elements are in the model again, so we can say what they are
            var items = new List<DeleteConsent.Item>();
            bool onlyHelpers = true;
            foreach (long v in hidden)
            {
                Element el = doc.GetElement(Id.Make(v));
                bool helper = el != null && el.Category == null;
                if (!helper) onlyHelpers = false;
                items.Add(new DeleteConsent.Item
                {
                    Id = v,
                    UniqueId = Safe(() => el?.UniqueId),
                    Category = Safe(() => el?.Category?.Name),
                    Name = el == null ? null : Rv.SafeName(el),
                });
            }
            if (onlyHelpers && canRunAgain)
            {
                Log.Info($"{def.Name}: only Revit helpers were deleted ({items.Count}); running it again without the guard");
                ctx.Warnings.Clear();
                ctx.WarningItems.Clear();
                ctx.AskedDeletes.Clear();
                return call();
            }
            // the user's elements first; helpers are listed only when nothing else went
            List<DeleteConsent.Item> shown = items.Where(i => i.Category != null).ToList();
            throw new DeleteNeedsConsentException(def.Name, shown.Count > 0 ? shown : items);
        }

        static string Safe(Func<string> get)
        {
            try { return get(); }
            catch (Exception) { return null; }
        }
    }
}
