using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Autodesk.Revit.DB;
using static T3LabRevit.Core.Sch;

namespace T3LabRevit.Core
{
    /// <summary>
    /// Edit, overwrite and remove beyond move / delete, after t3lab-revit-api's edit_elements, manage_sheet and type tools:
    /// change an element's type, pin / unpin, put it at an exact place (point or line), duplicate / rename / delete types,
    /// and rename / renumber / re-title / duplicate / delete sheets.
    /// </summary>
    internal static class ElementTools
    {
        public static void Register()
        {
            Registry.Add("edit_elements", "Change type, pin, place exactly", ToolKind.Write,
                "Edit elements in place, one Undo step. action=change_type (type: another type of the same category, e.g. a wall " +
                "type or Family: Type), pin / unpin, set_location (point [x,y,z] mm for a point-based element: column, furniture, " +
                "door; or start + end [x,y,z] mm for a line-based one: wall, beam, line), offset (vector [dx,dy,dz] mm on the " +
                "location only, no copy). Elements that fail are listed with the reason; the others are still changed.",
                ObjR("element_ids,action", Ids,
                    P("action", Enum("What to do", "change_type", "pin", "unpin", "set_location", "offset")),
                    P("type", Str("change_type: type label (Family: Type), name or id")),
                    P("point", Pt("set_location: new point [x, y, z] mm")),
                    P("start", Pt("set_location: new line start [x, y, z] mm")),
                    P("end", Pt("set_location: new line end [x, y, z] mm")),
                    P("vector", Pt("offset: [dx, dy, dz] mm"))),
                Edit);

            Registry.Add("manage_types", "Duplicate, rename or delete types", ToolKind.Write,
                "Element types (wall / floor types, family symbols, title blocks...; list_types shows them). action=duplicate " +
                "(type, new_name: a copy to edit with set_parameter target=type), rename (type, new_name), delete (types: list; " +
                "instances of a deleted type are deleted with it, so dry_run=true first reports how many).",
                ObjR("action",
                    P("action", Enum("What to do", "duplicate", "rename", "delete")),
                    P("type", Str("duplicate / rename: type label (Family: Type), name or id")),
                    P("types", Strs("delete: type labels, names or ids")),
                    P("new_name", Str("duplicate / rename: the new type name")),
                    P("dry_run", Bool("delete: report only"))),
                ManageTypes, destructive: true);

            Registry.Add("manage_sheets", "Rename, renumber, duplicate or delete sheets", ToolKind.Write,
                "Sheets after creation (create_sheets makes them). Sheets by number or id. action=rename (sheet, name), renumber " +
                "(sheet, number; or renumber many with sheets + prefix / start), title_block (sheets, title_block: swap the title " +
                "block type), duplicate (sheet, number?, name?, with_views=true copies the placed views as dependent-free " +
                "duplicates on Revit 2023+), delete (sheets; dry_run=true reports the views that would come off).",
                ObjR("action",
                    P("action", Enum("What to do", "rename", "renumber", "title_block", "duplicate", "delete")),
                    P("sheet", Str("One sheet: number or id")),
                    P("sheets", Strs("Several sheets: numbers or ids")),
                    P("name", Str("rename / duplicate: sheet name")),
                    P("number", Str("renumber / duplicate: sheet number")),
                    P("prefix", Str("renumber many: number prefix, e.g. A-")),
                    P("start", Int("renumber many: first number (default 1)")),
                    P("digits", Int("renumber many: zero padding (default 3)")),
                    P("title_block", Str("title_block: title block type (Family: Type)")),
                    P("with_views", Bool("duplicate: also duplicate the placed views (Revit 2023+)")),
                    P("dry_run", Bool("delete: report only"))),
                ManageSheets, destructive: true);
        }

        // ---------------------------------------------------------------- edit_elements

        static object Edit(ToolContext c, Args a)
        {
            Document doc = c.Doc;
            List<ElementId> ids = a.Ids("element_ids");
            if (ids.Count == 0) throw new ToolError("element_ids is empty.");
            List<Element> els = Rv.GetMany(doc, ids);
            string action = a.ReqStr("action").ToLowerInvariant();
            var done = new List<object>();
            var failed = new List<object>();
            ElementType target = null;
            if (action == "change_type")
            {
                string want = a.ReqStr("type");
                Category cat = els[0].Category;
                var candidates = new FilteredElementCollector(doc).WhereElementIsElementType().Cast<ElementType>()
                    .Where(t => cat == null || (t.Category != null && Id.V(t.Category.Id) == Id.V(cat.Id))).ToList();
                target = Rv.FindType(candidates, want) ?? throw new ToolError(
                    $"No {cat?.Name ?? ""} type '{want}'. Available: " + string.Join(" | ", candidates.Select(Rv.TypeLabel).Take(40)));
            }
            foreach (Element e in els)
            {
                try
                {
                    switch (action)
                    {
                        case "change_type":
                            if (!e.IsValidType(target.Id)) throw new ToolError($"{Rv.TypeLabel(target)} is not a valid type for this element.");
                            e.ChangeTypeId(target.Id);
                            break;
                        case "pin":
                        case "unpin":
                            e.Pinned = action == "pin";
                            break;
                        case "set_location":
                            if (e.Location is LocationPoint lp)
                            {
                                XYZ p = a.ReqPt("point");
                                lp.Point = p;
                            }
                            else if (e.Location is LocationCurve lc)
                            {
                                XYZ s = a.ReqPt("start"), en = a.ReqPt("end");
                                if (s.DistanceTo(en) < 1e-6) throw new ToolError("start and end are the same point.");
                                lc.Curve = Line.CreateBound(s, en);
                            }
                            else throw new ToolError("It has no point or line location (a floor, room or sketch-based element): use transform_elements.");
                            break;
                        case "offset":
                        {
                            XYZ v = a.ReqPt("vector");
                            if (e.Location == null || !e.Location.Move(v)) throw new ToolError("Its location cannot be moved: use transform_elements.");
                            break;
                        }
                        default: throw new ToolError("Unknown action " + action);
                    }
                    done.Add(Id.V(e.Id));
                }
                catch (Exception ex) when (ex is ToolError || ex is Autodesk.Revit.Exceptions.ApplicationException)
                {
                    failed.Add(new Dictionary<string, object> { ["element_id"] = Id.V(e.Id), ["error"] = ex.Message });
                }
            }
            var result = new Dictionary<string, object> { ["action"] = action, ["changed"] = done.Count, ["element_ids"] = done, ["failed"] = failed };
            if (target != null) result["type"] = Rv.TypeLabel(target);
            return result;
        }

        // ---------------------------------------------------------------- manage_types

        static ElementType FindAnyType(Document doc, string name)
        {
            var all = new FilteredElementCollector(doc).WhereElementIsElementType().Cast<ElementType>().ToList();
            return Rv.FindType(all, name) ?? throw new ToolError($"No type '{name}'. list_types shows the names and ids.");
        }

        static object ManageTypes(ToolContext c, Args a)
        {
            Document doc = c.Doc;
            string action = a.ReqStr("action").ToLowerInvariant();
            switch (action)
            {
                case "duplicate":
                {
                    ElementType t = FindAnyType(doc, a.ReqStr("type"));
                    string name = a.ReqStr("new_name");
                    ElementType copy = t.Duplicate(name);
                    return new Dictionary<string, object> { ["duplicated"] = Rv.TypeLabel(t), ["type_id"] = Id.V(copy.Id), ["type"] = Rv.TypeLabel(copy) };
                }
                case "rename":
                {
                    ElementType t = FindAnyType(doc, a.ReqStr("type"));
                    string old = Rv.TypeLabel(t);
                    t.Name = a.ReqStr("new_name");
                    return new Dictionary<string, object> { ["renamed"] = old, ["type"] = Rv.TypeLabel(t), ["type_id"] = Id.V(t.Id) };
                }
                case "delete":
                {
                    List<string> names = a.Strs("types");
                    if (names.Count == 0) throw new ToolError("types is empty.");
                    List<ElementType> types = names.Select(n => FindAnyType(doc, n)).ToList();
                    var ids = types.Select(t => t.Id).ToList();
                    var instances = new FilteredElementCollector(doc).WhereElementIsNotElementType()
                        .Where(e => ids.Any(i => Id.V(i) == Id.V(e.GetTypeId()))).Count();
                    if (a.Bool("dry_run", false))
                        return new Dictionary<string, object>
                        {
                            ["dry_run"] = true, ["types"] = types.Select(t => (object)Rv.TypeLabel(t)).ToList(), ["instances_deleted_with_them"] = instances,
                        };
                    foreach (ElementId id in ids) c.AskedDeletes.Add(Id.V(id));   // their instances are the delete guard's
                    ICollection<ElementId> deleted = doc.Delete(ids);
                    return new Dictionary<string, object>
                    {
                        ["deleted_types"] = types.Count, ["deleted_total"] = deleted.Count, ["instances_deleted_with_them"] = instances,
                    };
                }
                default: throw new ToolError("Unknown action " + action);
            }
        }

        // ---------------------------------------------------------------- manage_sheets

        static List<ViewSheet> AllSheets(Document doc) =>
            new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Where(s => !s.IsTemplate).ToList();

        static ViewSheet Sheet(List<ViewSheet> all, string key)
        {
            string k = (key ?? "").Trim();
            ViewSheet s = all.FirstOrDefault(x => string.Equals(x.SheetNumber, k, StringComparison.OrdinalIgnoreCase));
            if (s == null && long.TryParse(k, out long idv)) s = all.FirstOrDefault(x => Id.V(x.Id) == idv);
            return s ?? throw new ToolError($"No sheet '{key}' (by number or id). list_sheets shows them.");
        }

        static List<ViewSheet> Sheets(List<ViewSheet> all, Args a)
        {
            var keys = a.Strs("sheets");
            if (keys.Count == 0 && a.Has("sheet")) keys.Add(a.Str("sheet"));
            if (keys.Count == 0) throw new ToolError("Give sheet or sheets (numbers or ids).");
            return keys.Select(k => Sheet(all, k)).ToList();
        }

        static object ManageSheets(ToolContext c, Args a)
        {
            Document doc = c.Doc;
            string action = a.ReqStr("action").ToLowerInvariant();
            List<ViewSheet> all = AllSheets(doc);
            switch (action)
            {
                case "rename":
                {
                    ViewSheet s = Sheet(all, a.ReqStr("sheet"));
                    string old = s.Name;
                    s.Name = a.ReqStr("name");
                    return new Dictionary<string, object> { ["sheet"] = s.SheetNumber, ["old_name"] = old, ["name"] = s.Name };
                }
                case "renumber":
                {
                    List<ViewSheet> targets = Sheets(all, a);
                    var rows = new List<object>();
                    if (targets.Count == 1 && a.Has("number"))
                    {
                        string old = targets[0].SheetNumber;
                        targets[0].SheetNumber = a.Str("number");
                        rows.Add(new Dictionary<string, object> { ["old"] = old, ["new"] = targets[0].SheetNumber });
                    }
                    else
                    {
                        string prefix = a.Str("prefix") ?? "";
                        int n = a.Int("start", 1), digits = Math.Max(1, a.Int("digits", 3));
                        // two passes: temporary numbers first, so a new number that another sheet still holds is free
                        var old = targets.Select(s => s.SheetNumber).ToList();
                        foreach (ViewSheet s in targets) s.SheetNumber = "~t3lab~" + Id.V(s.Id);
                        for (int i = 0; i < targets.Count; i++)
                        {
                            targets[i].SheetNumber = prefix + (n + i).ToString().PadLeft(digits, '0');
                            rows.Add(new Dictionary<string, object> { ["old"] = old[i], ["new"] = targets[i].SheetNumber });
                        }
                    }
                    return new Dictionary<string, object> { ["renumbered"] = rows.Count, ["sheets"] = rows };
                }
                case "title_block":
                {
                    var tbs = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_TitleBlocks).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().ToList();
                    FamilySymbol tb = Rv.FindType(tbs, a.ReqStr("title_block"))
                                      ?? throw new ToolError($"No title block '{a.Str("title_block")}'. Loaded: " + string.Join(" | ", tbs.Select(Rv.TypeLabel)));
                    int changed = 0;
                    foreach (ViewSheet s in Sheets(all, a))
                    {
                        foreach (Element inst in new FilteredElementCollector(doc, s.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType())
                        {
                            inst.ChangeTypeId(tb.Id);
                            changed++;
                        }
                    }
                    return new Dictionary<string, object> { ["title_block"] = Rv.TypeLabel(tb), ["changed"] = changed };
                }
                case "duplicate":
                    return Duplicate(doc, Sheet(all, a.ReqStr("sheet")), a, all);
                case "delete":
                {
                    List<ViewSheet> targets = Sheets(all, a);
                    var rows = targets.Select(s => (object)new Dictionary<string, object>
                    {
                        ["number"] = s.SheetNumber, ["name"] = s.Name, ["views_on_it"] = s.GetAllPlacedViews().Count,
                    }).ToList();
                    if (a.Bool("dry_run", false)) return new Dictionary<string, object> { ["dry_run"] = true, ["sheets"] = rows };
                    foreach (ViewSheet s in targets) c.AskedDeletes.Add(Id.V(s.Id));
                    doc.Delete(targets.Select(s => s.Id).ToList());
                    return new Dictionary<string, object> { ["deleted"] = targets.Count, ["sheets"] = rows };
                }
                default: throw new ToolError("Unknown action " + action);
            }
        }

        /// <summary>ViewSheet.Duplicate (Revit 2023+) by reflection, so one source builds for 2022; on 2022 a new sheet with the same title block.</summary>
        static object Duplicate(Document doc, ViewSheet src, Args a, List<ViewSheet> all)
        {
            ViewSheet copy = null;
            bool withViews = a.Bool("with_views", false), viewsCopied = false;
            Type optType = typeof(ViewSheet).Assembly.GetType("Autodesk.Revit.DB.SheetDuplicateOption");
            if (optType != null)
            {
                MethodInfo dup = typeof(ViewSheet).GetMethod("Duplicate", new[] { optType });
                if (dup != null)
                {
                    object opt = System.Enum.Parse(optType, withViews ? "DuplicateSheetWithViewsOnly" : "DuplicateEmptySheet");
                    copy = doc.GetElement((ElementId)dup.Invoke(src, new[] { opt })) as ViewSheet;
                    viewsCopied = withViews;
                }
            }
            if (copy == null)
            {
                Element tb = new FilteredElementCollector(doc, src.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType().FirstOrDefault();
                copy = ViewSheet.Create(doc, tb?.GetTypeId() ?? ElementId.InvalidElementId);
                copy.Name = src.Name;
            }
            if (a.Has("number")) copy.SheetNumber = a.Str("number");
            if (a.Has("name")) copy.Name = a.Str("name");
            return new Dictionary<string, object>
            {
                ["from"] = src.SheetNumber, ["sheet_id"] = Id.V(copy.Id), ["number"] = copy.SheetNumber, ["name"] = copy.Name,
                ["views_copied"] = viewsCopied, ["note"] = withViews && !viewsCopied ? "This Revit has no sheet duplicate with views (2023+): an empty sheet with the same title block was made." : null,
            };
        }
    }
}
