using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using static T3LabRevit.Core.Sch;

namespace T3LabRevit.Core
{
    internal static class ViewTools
    {
        public static void Register()
        {
            Registry.Add("list_views", "List views", ToolKind.Read,
                "Views of the model (no sheets: use list_sheets). Filter by type (FloorPlan, CeilingPlan, EngineeringPlan, " +
                "AreaPlan, Section, Elevation, ThreeD, Drafting, Legend, Schedule, DraftingView), name, level or placement on a sheet.",
                Obj(P("type", Str("ViewType name, e.g. FloorPlan")),
                    P("name_contains", Str("Part of the view name")),
                    P("level", Str("Level name")),
                    P("placed", Bool("true = only views on a sheet, false = only views on no sheet")),
                    P("templates", Bool("true = list view templates instead")),
                    Limit, Offset),
                ListViews);

            Registry.Add("set_active_view", "Open a view", ToolKind.App,
                "Make a view (or sheet) the active view in Revit, by name or id.",
                ObjR("view", P("view", Str("View or sheet name, or id"))), SetActiveView, scope: ToolScope.Active);

            Registry.Add("create_view", "Create a view", ToolKind.Write,
                "Create a view: kind=floor_plan, ceiling_plan, structural_plan (level), 3d (isometric), drafting, duplicate " +
                "(view + mode plain | detailing | dependent), section (line = start and end mm, or element_id = through the middle " +
                "of its bounding box; depth_mm far clip, z_range, flip), elevation (interior elevations of a room: room, plan_view, " +
                "directions; name may hold {DIR}) or callout (view = parent plan, section or elevation; box {min, max} mm or " +
                "element_id). Optional name, scale, view template and view_type. Never overwrites: a name in use is refused. " +
                "Returns the new views (id, name, type).",
                ObjR("kind",
                    P("kind", Enum("View kind", "floor_plan", "ceiling_plan", "structural_plan", "3d", "drafting", "duplicate",
                        "section", "elevation", "callout")),
                    P("level", Str("Level name or id for plans (default: active view level)")),
                    P("view", Str("duplicate: view to duplicate; callout: parent view (default active)")),
                    P("mode", Enum("duplicate mode", "plain", "detailing", "dependent")),
                    P("name", Str("New view name. elevation: a pattern, {DIR} = NORTH, EAST, SOUTH or WEST (default: ROOM NAME - ELEVATION {DIR})")),
                    P("scale", Int("View scale, e.g. 100 for 1:100")),
                    P("template", Str("View template name to apply")),
                    P("view_type", Str("section, elevation, callout: view family type name (default: the first Section type, an Interior Elevation type, the type of the parent view)")),
                    P("line", Pts("section: [[x,y], [x,y]] start and end of the section line, mm. The view looks to the left of start to end (flip = the other side)")),
                    P("element_id", Int("section: cut through the middle of this element bounding box, along its longer side (or axis); callout: box around the element")),
                    P("axis", Enum("section with element_id: the section line runs along x or y (default: the longer side of the box)", "x", "y")),
                    P("depth_mm", Num("section: far clip, mm from the section line (default 5000; with element_id: to the far side of the box + margin)")),
                    P("z_range", Arr("section: [bottom, top] mm of the view (default: lowest level - 1000 to highest level + 4000; with element_id: the box + margin)", "{'type':'number'}")),
                    P("flip", Bool("section: look to the other side of the line (with element_id the view looks to +y for axis x, to +x for axis y)")),
                    P("margin_mm", Num("section and callout with element_id, elevation: margin around the element or room box, mm (default 300)")),
                    P("room", Str("elevation: room number, name or id")),
                    P("plan_view", Str("elevation: plan view the marker is placed in (default: a floor plan of the room level)")),
                    P("directions", Strs("elevation: which of north, east, south, west (default all four); the side of the room the view looks at, project north up")),
                    P("box", ObjAny("callout: {min:[x,y,z], max:[x,y,z]} mm, two opposite corners in model coordinates (in the plane of a section or elevation parent)"))),
                CreateView);

            Registry.Add("get_selection", "Get selection", ToolKind.Read,
                "Elements the user has selected in Revit (ids + summary).",
                Obj(Limit), GetSelection, scope: ToolScope.Active);

            Registry.Add("set_selection", "Select / zoom elements", ToolKind.App,
                "Select elements in Revit so the user sees them; zoom=true also zooms the active view to them. Empty list clears the selection.",
                Obj(Ids, P("zoom", Bool("Zoom to the elements (default true)"))), SetSelection, scope: ToolScope.Active);

            Registry.Add("view_graphics", "Color, hide or isolate in a view", ToolKind.Write,
                "Change how elements look in a view (active by default): action=color (rgb [r,g,b], transparency 0-100, solid fill), " +
                "reset (remove overrides), hide, unhide, isolate (temporary isolate), clear_temporary (end temporary hide/isolate).",
                ObjR("action",
                    P("action", Enum("What to do", "color", "reset", "hide", "unhide", "isolate", "clear_temporary")),
                    Ids,
                    P("rgb", "{'type':'array','items':{'type':'integer'},'description':'Colour [r, g, b] 0-255 (default orange)'}"),
                    P("transparency", Int("Surface transparency 0-100")),
                    P("view", Str("View name or id (default active)"))),
                ViewGraphics);

            Registry.Add("export_image", "Look at a view (image)", ToolKind.Read,
                "Render a view (default: the active one) to a PNG and return it so you can see the model. pixels = width (default 1400, " +
                "max 2400). save_path also keeps the file.",
                Obj(P("view", Str("View or sheet name or id (default active)")),
                    P("pixels", Int("Image width in pixels")),
                    P("save_path", Str("Optional .png path to keep"))),
                ExportImage, writesFiles: true);
        }

        static object ListViews(ToolContext c, Args a)
        {
            Document doc = c.Doc;
            bool templates = a.Bool("templates", false);
            string type = a.Str("type"), contains = a.Str("name_contains"), level = a.Str("level");
            var sheets = new Dictionary<long, string>();
            foreach (ViewSheet s in new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>())
                foreach (ElementId vid in s.GetAllPlacedViews()) sheets[Id.V(vid)] = s.SheetNumber;
            foreach (ScheduleSheetInstance si in new FilteredElementCollector(doc).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>())
            {
                if (doc.GetElement(si.OwnerViewId) is ViewSheet s) sheets[Id.V(si.ScheduleId)] = s.SheetNumber;
            }

            IEnumerable<View> views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                .Where(v => v.IsTemplate == templates && !(v is ViewSheet) && v.ViewType != ViewType.ProjectBrowser && v.ViewType != ViewType.SystemBrowser && v.ViewType != ViewType.Internal);
            if (!string.IsNullOrEmpty(type)) views = views.Where(v => string.Equals(v.ViewType.ToString(), type.Replace(" ", ""), StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(contains)) views = views.Where(v => v.Name.IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0);
            if (!string.IsNullOrEmpty(level)) views = views.Where(v => v.GenLevel != null && string.Equals(v.GenLevel.Name, level, StringComparison.OrdinalIgnoreCase));
            if (a.Has("placed"))
            {
                bool placed = a.Bool("placed", true);
                views = views.Where(v => sheets.ContainsKey(Id.V(v.Id)) == placed);
            }
            List<View> all = views.OrderBy(v => v.ViewType.ToString()).ThenBy(v => v.Name).ToList();
            int offset = a.Int("offset", 0), limit = a.Int("limit", 200);
            var rows = all.Skip(offset).Take(limit).Select(v =>
            {
                var d = new Dictionary<string, object> { ["id"] = Id.V(v.Id), ["name"] = v.Name, ["type"] = v.ViewType.ToString() };
                if (v.GenLevel != null) d["level"] = v.GenLevel.Name;
                try { if (v.ViewType != ViewType.Schedule && v.ViewType != ViewType.Legend) d["scale"] = v.Scale; } catch (Exception) { }
                if (Id.Valid(v.ViewTemplateId)) d["template"] = doc.GetElement(v.ViewTemplateId)?.Name;
                if (sheets.TryGetValue(Id.V(v.Id), out string sn)) d["sheet"] = sn;
                return (object)d;
            }).ToList();
            return new Dictionary<string, object> { ["total"] = all.Count, ["offset"] = offset, ["views"] = rows };
        }

        static object SetActiveView(ToolContext c, Args a)
        {
            View v = Rv.View(c.Doc, a.ReqStr("view"), null);
            if (v.IsTemplate) throw new ToolError($"'{v.Name}' is a view template and cannot be opened.");
            try { c.UiDoc.ActiveView = v; }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                c.UiDoc.RequestViewChange(v);   // modeless contexts: Revit switches right after this call
                return new Dictionary<string, object> { ["requested"] = v.Name, ["id"] = Id.V(v.Id) };
            }
            return new Dictionary<string, object> { ["active_view"] = v.Name, ["id"] = Id.V(v.Id), ["type"] = v.ViewType.ToString() };
        }

        static ViewFamilyType Vft(Document doc, ViewFamily family)
        {
            ViewFamilyType t = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                .FirstOrDefault(x => x.ViewFamily == family);
            if (t == null) throw new ToolError($"The model has no view type for {family}.");
            return t;
        }

        static object CreateView(ToolContext c, Args a)
        {
            Document doc = c.Doc;
            string kind = a.ReqStr("kind").ToLowerInvariant();
            if (kind == "section") return CreateSection(c, a);
            if (kind == "elevation") return CreateInteriorElevations(c, a);
            if (kind == "callout") return CreateCallout(c, a);
            View created;
            switch (kind)
            {
                case "floor_plan":
                case "ceiling_plan":
                case "structural_plan":
                {
                    Level lv = Rv.LevelOrDefault(doc, c.ActiveView, a.Str("level"));
                    ViewFamily f = kind == "floor_plan" ? ViewFamily.FloorPlan : kind == "ceiling_plan" ? ViewFamily.CeilingPlan : ViewFamily.StructuralPlan;
                    created = ViewPlan.Create(doc, Vft(doc, f).Id, lv.Id);
                    break;
                }
                case "3d":
                    created = View3D.CreateIsometric(doc, Vft(doc, ViewFamily.ThreeDimensional).Id);
                    break;
                case "drafting":
                    created = ViewDrafting.Create(doc, Vft(doc, ViewFamily.Drafting).Id);
                    break;
                case "duplicate":
                {
                    View src = Rv.View(doc, a.Str("view"), c.ActiveView);
                    string mode = (a.Str("mode") ?? "plain").ToLowerInvariant();
                    ViewDuplicateOption opt = mode == "dependent" ? ViewDuplicateOption.AsDependent
                        : mode == "detailing" ? ViewDuplicateOption.WithDetailing : ViewDuplicateOption.Duplicate;
                    if (!src.CanViewBeDuplicated(opt)) throw new ToolError($"'{src.Name}' cannot be duplicated as {mode}.");
                    created = doc.GetElement(src.Duplicate(opt)) as View;
                    break;
                }
                default: throw new ToolError("Unknown kind " + kind);
            }
            if (a.Has("name")) created.Name = a.Str("name");
            if (a.Has("scale")) created.Scale = a.Int("scale", 100);
            if (a.Has("template"))
            {
                View t = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                    .FirstOrDefault(v => v.IsTemplate && string.Equals(v.Name, a.Str("template"), StringComparison.OrdinalIgnoreCase));
                if (t == null) throw new ToolError($"No view template '{a.Str("template")}' (list_views templates=true).");
                created.ViewTemplateId = t.Id;
            }
            return new Dictionary<string, object> { ["id"] = Id.V(created.Id), ["name"] = created.Name, ["type"] = created.ViewType.ToString() };
        }

        // ---------------------------------------------------------------- sections, interior elevations, callouts
        // create_view kinds section / elevation / callout. The tool is a Write tool: the whole call is one transaction
        // (one Undo step). Every argument and every new name is checked before the first view is made, and an error later
        // rolls the whole call back, so a call never leaves half a set behind.
        // NEEDS VERIFICATION in Revit: none of this has been compiled or run against the Revit API here.

        const double MinSizeMm = 10;

        static readonly string[] Compass = { "north", "east", "south", "west" };

        /// <summary>A view family type of one of the families: by name (view_type), else the first one whose name holds prefer, else the first.</summary>
        static ViewFamilyType VftNamed(Document doc, ICollection<ViewFamily> families, string name, string prefer = null)
        {
            List<ViewFamilyType> all = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                .Where(t => families.Contains(t.ViewFamily)).ToList();
            if (all.Count == 0) throw new ToolError($"The model has no view type for {string.Join(" or ", families)}.");
            if (!string.IsNullOrWhiteSpace(name))
            {
                ViewFamilyType found = Rv.FindType(all, name);
                if (found == null) throw new ToolError($"No view type '{name}'. Available: " + string.Join(" | ", all.Select(t => t.Name).Take(40)));
                return found;
            }
            if (prefer != null)
            {
                ViewFamilyType p = all.FirstOrDefault(t => t.Name.IndexOf(prefer, StringComparison.OrdinalIgnoreCase) >= 0);
                if (p != null) return p;
            }
            return all[0];
        }

        static View TemplateArg(Document doc, Args a)
        {
            if (!a.Has("template")) return null;
            View t = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                .FirstOrDefault(v => v.IsTemplate && string.Equals(v.Name, a.Str("template"), StringComparison.OrdinalIgnoreCase));
            if (t == null) throw new ToolError($"No view template '{a.Str("template")}' (list_views templates=true).");
            return t;
        }

        static int ScaleArg(Args a, int def)
        {
            int s = a.Int("scale", def);
            if (s < 1 || s > 24000) throw new ToolError("scale must be between 1 and 24000 (100 = 1:100).");
            return s;
        }

        static double MarginArg(Args a)
        {
            double m = a.Num("margin_mm", 300);
            if (m < 0) throw new ToolError("margin_mm cannot be negative.");
            return U.Ft(m);
        }

        /// <summary>Refuses a name that is invalid or already used by a view of the same type (Revit names views per type).</summary>
        static void CheckFreeName(Document doc, ViewType type, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ToolError("A view name cannot be empty.");
            if (!NamingUtils.IsValidName(name)) throw new ToolError($"'{name}' is not a valid view name (no \\ : {{ }} [ ] | ; < > ? ` ~).");
            bool used = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                .Any(v => !v.IsTemplate && v.ViewType == type && string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
            if (used) throw new ToolError($"A {type} view named '{name}' already exists; nothing was made. Choose another name.");
        }

        static Dictionary<string, object> ViewRow(View v) =>
            new Dictionary<string, object> { ["id"] = Id.V(v.Id), ["name"] = v.Name, ["type"] = v.ViewType.ToString() };

        /// <summary>Name, scale and template of a new view (template last: it may override scale and far clip).</summary>
        static Dictionary<string, object> FinishView(View v, string name, Args a, View template)
        {
            if (!string.IsNullOrEmpty(name)) v.Name = name;
            if (a.Has("scale")) v.Scale = ScaleArg(a, 100);
            if (template != null)
            {
                if (!v.IsValidViewTemplate(template.Id)) throw new ToolError($"'{template.Name}' is not a template for a {v.ViewType} view.");
                v.ViewTemplateId = template.Id;
            }
            return ViewRow(v);
        }

        static double[] Dir(XYZ d) => new[] { Math.Round(d.X, 4), Math.Round(d.Y, 4), Math.Round(d.Z, 4) };

        /// <summary>
        /// The section box for a line in plan: origin = middle of the line, BasisX = start to end, BasisY = up, BasisZ =
        /// BasisX x up = towards the viewer (View.ViewDirection), so the view looks to the left of start to end.
        /// [ASSUMPTION] Revit takes the box Max.Z = 0 as the cut plane (the line) and Min.Z = -depth as the far clip, as in
        /// the Revit SDK section samples; the far clip offset is also set from the parameter after creation (SetFarClip).
        /// </summary>
        static BoundingBoxXYZ SectionBox(XYZ p0, XYZ p1, double bottom, double top, double depth)
        {
            XYZ a0 = new XYZ(p0.X, p0.Y, 0), a1 = new XYZ(p1.X, p1.Y, 0);
            XYZ v = a1 - a0;
            double len = v.GetLength();
            if (len < U.Ft(MinSizeMm)) throw new ToolError("The section line is shorter than 10 mm (its points are read in plan, x and y).");
            XYZ dir = v.Normalize();
            Transform t = Transform.Identity;
            t.Origin = a0 + v * 0.5;
            t.BasisX = dir;
            t.BasisY = XYZ.BasisZ;
            t.BasisZ = dir.CrossProduct(XYZ.BasisZ);
            return new BoundingBoxXYZ
            {
                Transform = t,
                Min = new XYZ(-len / 2, bottom, -depth),
                Max = new XYZ(len / 2, top, 0),
            };
        }

        /// <summary>
        /// Far clip of a section or elevation, in feet. clipWithLine also turns far clipping on.
        /// [ASSUMPTION] VIEWER_BOUND_FAR_CLIPPING value 1 = Clip with line (0 = No clip, 2 = Clip without line).
        /// </summary>
        static void SetFarClip(View v, double depth, bool clipWithLine, List<string> notes)
        {
            try
            {
                if (clipWithLine)
                {
                    Parameter clip = v.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING);
                    if (clip != null && !clip.IsReadOnly) clip.Set(1);
                }
                Parameter far = v.get_Parameter(BuiltInParameter.VIEWER_BOUND_OFFSET_FAR);
                if (far != null && !far.IsReadOnly) far.Set(depth);
                else notes.Add($"'{v.Name}': far clip offset is read only (a view template controls it?), left as Revit made it.");
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                notes.Add($"'{v.Name}': far clip not set ({ex.Message}).");
            }
        }

        /// <summary>Default height of a section: lowest level - 1000 mm to highest level + 4000 mm.</summary>
        static void LevelRange(Document doc, out double bottom, out double top)
        {
            List<double> el = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().Select(l => l.Elevation).ToList();
            double lo = el.Count > 0 ? el.Min() : 0, hi = el.Count > 0 ? el.Max() : 0;
            bottom = lo - U.Ft(1000);
            top = hi + U.Ft(4000);
        }

        static BoundingBoxXYZ ElementBox(Document doc, Args a)
        {
            Element e = Rv.Get(doc, a.IdOrNull("element_id"));
            BoundingBoxXYZ bb = e.get_BoundingBox(null);
            if (bb == null) throw new ToolError($"Element {Id.V(e.Id)} has no bounding box in the model.");
            // model boxes of elements are axis aligned in practice; apply a transform when there is one
            if (bb.Transform != null && !bb.Transform.IsIdentity)
            {
                List<XYZ> pts = Corners(bb.Min, bb.Max).Select(p => bb.Transform.OfPoint(p)).ToList();
                return new BoundingBoxXYZ
                {
                    Min = new XYZ(pts.Min(p => p.X), pts.Min(p => p.Y), pts.Min(p => p.Z)),
                    Max = new XYZ(pts.Max(p => p.X), pts.Max(p => p.Y), pts.Max(p => p.Z)),
                };
            }
            return bb;
        }

        static IEnumerable<XYZ> Corners(XYZ min, XYZ max)
        {
            foreach (double x in new[] { min.X, max.X })
                foreach (double y in new[] { min.Y, max.Y })
                    foreach (double z in new[] { min.Z, max.Z })
                        yield return new XYZ(x, y, z);
        }

        static object CreateSection(ToolContext c, Args a)
        {
            Document doc = c.Doc;
            bool byLine = a.Has("line"), byElement = a.Has("element_id");
            if (byLine == byElement) throw new ToolError("kind section needs either line ([[x,y],[x,y]] mm) or element_id.");
            ViewFamilyType vft = VftNamed(doc, new[] { ViewFamily.Section }, a.Str("view_type"));
            View template = TemplateArg(doc, a);
            if (a.Has("scale")) ScaleArg(a, 100);
            double margin = MarginArg(a);
            XYZ p0, p1;
            double bottom, top, depth;
            if (byLine)
            {
                List<XYZ> pts = a.Pts("line");
                if (pts.Count != 2) throw new ToolError("line must hold two points: [[x,y],[x,y]] mm (start, end).");
                p0 = pts[0];
                p1 = pts[1];
                LevelRange(doc, out bottom, out top);
                depth = a.Mm("depth_mm", 5000);
            }
            else
            {
                BoundingBoxXYZ bb = ElementBox(doc, a);
                double dx = bb.Max.X - bb.Min.X, dy = bb.Max.Y - bb.Min.Y;
                string axis = (a.Str("axis") ?? (dx >= dy ? "x" : "y")).Trim().ToLowerInvariant();
                if (axis != "x" && axis != "y") throw new ToolError("axis must be x or y.");
                double cx = (bb.Min.X + bb.Max.X) / 2, cy = (bb.Min.Y + bb.Max.Y) / 2;
                if (axis == "x")
                {   // start to end = +x: looks to +y
                    p0 = new XYZ(bb.Min.X - margin, cy, 0);
                    p1 = new XYZ(bb.Max.X + margin, cy, 0);
                    depth = a.Has("depth_mm") ? a.Mm("depth_mm", 0) : dy / 2 + margin;
                }
                else
                {   // start to end = -y: looks to +x
                    p0 = new XYZ(cx, bb.Max.Y + margin, 0);
                    p1 = new XYZ(cx, bb.Min.Y - margin, 0);
                    depth = a.Has("depth_mm") ? a.Mm("depth_mm", 0) : dx / 2 + margin;
                }
                bottom = bb.Min.Z - margin;
                top = bb.Max.Z + margin;
            }
            if (a.Bool("flip", false)) { XYZ t = p0; p0 = p1; p1 = t; }
            if (a.Has("z_range"))
            {
                System.Collections.IList z = a.List("z_range");
                if (z.Count != 2) throw new ToolError("z_range must be [bottom, top] in mm.");
                bottom = U.Ft(Args.ToDouble(z[0], "z_range"));
                top = U.Ft(Args.ToDouble(z[1], "z_range"));
            }
            if (top - bottom < U.Ft(MinSizeMm)) throw new ToolError("The top of the section must be at least 10 mm above its bottom (z_range).");
            if (depth < U.Ft(MinSizeMm)) throw new ToolError("depth_mm must be at least 10 mm.");
            BoundingBoxXYZ box = SectionBox(p0, p1, bottom, top, depth);
            string name = a.Str("name");
            if (name != null) CheckFreeName(doc, ViewType.Section, name);

            var notes = new List<string>();
            ViewSection v = ViewSection.CreateSection(doc, vft.Id, box);
            SetFarClip(v, depth, false, notes);
            Dictionary<string, object> row = FinishView(v, name, a, template);
            var result = new Dictionary<string, object>(row)
            {
                ["views"] = new List<object> { row },
                ["view_type"] = vft.Name,
                ["line"] = new List<object> { U.Pt(new XYZ(p0.X, p0.Y, 0)), U.Pt(new XYZ(p1.X, p1.Y, 0)) },
                ["looks_towards"] = Dir(box.Transform.BasisZ.Negate()),
                ["depth_mm"] = U.Mm(depth),
                ["z_range"] = new[] { U.Mm(bottom), U.Mm(top) },
            };
            if (notes.Count > 0) result["notes"] = notes;
            return result;
        }

        static Autodesk.Revit.DB.Architecture.Room FindRoom(Document doc, string key)
        {
            key = key.Trim();
            if (long.TryParse(key, out long idv) && doc.GetElement(Id.Make(idv)) is Autodesk.Revit.DB.Architecture.Room byId) return byId;
            List<Autodesk.Revit.DB.Architecture.Room> rooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms)
                .WhereElementIsNotElementType().OfType<Autodesk.Revit.DB.Architecture.Room>().ToList();
            var hits = rooms.Where(r => string.Equals(r.Number, key, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count == 0) hits = rooms.Where(r => string.Equals(RoomName(r), key, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count == 0) hits = rooms.Where(r => string.Equals(r.Name, key, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count == 1) return hits[0];
            if (hits.Count > 1)
                throw new ToolError($"{hits.Count} rooms match '{key}': " + string.Join(", ", hits.Take(20).Select(r => $"{r.Number} (id {Id.V(r.Id)})")) +
                                    ". Pass the room number or id.");
            throw new ToolError($"No room '{key}' (number, name or id). Use query_elements category Rooms.");
        }

        static string RoomName(Autodesk.Revit.DB.Architecture.Room r) => r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? r.Name;

        static string CompassOf(XYZ look) =>
            Math.Abs(look.X) >= Math.Abs(look.Y) ? (look.X >= 0 ? "east" : "west") : (look.Y >= 0 ? "north" : "south");

        static object CreateInteriorElevations(ToolContext c, Args a)
        {
            Document doc = c.Doc;
            Autodesk.Revit.DB.Architecture.Room room = FindRoom(doc, a.ReqStr("room"));
            if (!(room.Location is LocationPoint lp) || room.Area <= 0)
                throw new ToolError($"Room {room.Number} is not placed or not enclosed: it has no area.");
            BoundingBoxXYZ rb = room.get_BoundingBox(null);
            if (rb == null) throw new ToolError($"Room {room.Number} has no bounding box.");

            List<string> want = a.Has("directions") ? a.Strs("directions").Select(d => d.Trim().ToLowerInvariant()).Distinct().ToList() : Compass.ToList();
            foreach (string d in want)
                if (!Compass.Contains(d)) throw new ToolError($"Unknown direction '{d}': use north, east, south, west.");
            if (want.Count == 0) throw new ToolError("directions is empty.");

            ViewPlan plan;
            if (a.Has("plan_view"))
            {
                plan = Rv.View(doc, a.Str("plan_view"), null) as ViewPlan;
                if (plan == null || plan.IsTemplate) throw new ToolError($"'{a.Str("plan_view")}' is not a plan view.");
            }
            else
            {
                plan = c.ActiveView is ViewPlan av && !av.IsTemplate && av.GenLevel != null && av.GenLevel.Id == room.LevelId ? av
                    : new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                        .Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel != null && v.GenLevel.Id == room.LevelId)
                        .OrderBy(v => v.Name).FirstOrDefault();
                if (plan == null)
                    throw new ToolError($"No floor plan of level '{doc.GetElement(room.LevelId)?.Name}' for the elevation marker: " +
                                        "make one (create_view kind floor_plan) or pass plan_view.");
            }

            ViewFamilyType vft = VftNamed(doc, new[] { ViewFamily.Elevation }, a.Str("view_type"), "interior");
            View template = TemplateArg(doc, a);
            int scale = ScaleArg(a, 50);
            double margin = MarginArg(a);
            string pattern = a.Str("name");
            if (string.IsNullOrWhiteSpace(pattern)) pattern = RoomName(room).ToUpperInvariant() + " - ELEVATION {DIR}";
            else if (pattern.IndexOf("{DIR}", StringComparison.OrdinalIgnoreCase) < 0 && want.Count > 1) pattern += " - {DIR}";
            var names = new Dictionary<string, string>();
            foreach (string d in want)
            {
                string n = System.Text.RegularExpressions.Regex.Replace(pattern, @"\{DIR\}", d.ToUpperInvariant(),
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                CheckFreeName(doc, ViewType.Elevation, n);
                names[d] = n;
            }

            XYZ origin = lp.Point;
            var notes = new List<string>();
            ElevationMarker marker = ElevationMarker.CreateElevationMarker(doc, vft.Id, origin, scale);
            var made = new List<ViewSection>();
            for (int i = 0; i < 4; i++)
            {
                // [ASSUMPTION] which index faces which way is not relied on: the direction is read back from ViewDirection
                if (marker.IsAvailableIndex(i)) made.Add(marker.CreateElevation(doc, plan.Id, i));
            }
            doc.Regenerate();

            List<XYZ> corners = Corners(rb.Min - new XYZ(margin, margin, margin), rb.Max + new XYZ(margin, margin, margin)).ToList();
            var rows = new List<object>();
            var seen = new HashSet<string>();
            foreach (ViewSection v in made)
            {
                XYZ look = v.ViewDirection.Negate();  // ViewDirection points towards the viewer
                string dir = CompassOf(look);
                if (!want.Contains(dir) || !seen.Add(dir)) { doc.Delete(v.Id); continue; }

                // crop to the room box (+ margin), seen from this view
                BoundingBoxXYZ cb = v.CropBox;
                Transform inv = cb.Transform.Inverse;
                List<XYZ> local = corners.Select(p => inv.OfPoint(p)).ToList();
                cb.Min = new XYZ(local.Min(p => p.X), local.Min(p => p.Y), cb.Min.Z);
                cb.Max = new XYZ(local.Max(p => p.X), local.Max(p => p.Y), cb.Max.Z);
                v.CropBoxActive = true;
                v.CropBox = cb;
                // far clip just past the wall the view looks at
                XYZ flat = new XYZ(look.X, look.Y, 0).Normalize();
                double far = corners.Max(p => new XYZ(p.X - origin.X, p.Y - origin.Y, 0).DotProduct(flat));
                SetFarClip(v, Math.Max(far, U.Ft(MinSizeMm)), true, notes);

                Dictionary<string, object> row = FinishView(v, names[dir], a, template);
                row["direction"] = dir;
                rows.Add(row);
            }
            foreach (string d in want.Where(d => !seen.Contains(d)))
                notes.Add($"No elevation looking {d} was made by the marker.");
            if (rows.Count == 0) throw new ToolError("The elevation marker made no view in the directions asked; nothing was made.");

            var result = new Dictionary<string, object>
            {
                ["views"] = rows,
                ["marker_id"] = Id.V(marker.Id),
                ["room"] = new Dictionary<string, object> { ["id"] = Id.V(room.Id), ["number"] = room.Number, ["name"] = RoomName(room) },
                ["plan_view"] = plan.Name,
                ["view_type"] = vft.Name,
            };
            if (notes.Count > 0) result["notes"] = notes;
            return result;
        }

        static readonly ViewType[] CalloutParents =
        {
            ViewType.FloorPlan, ViewType.CeilingPlan, ViewType.EngineeringPlan, ViewType.AreaPlan,
            ViewType.Section, ViewType.Elevation, ViewType.Detail,
        };

        static XYZ OnPlane(XYZ p, XYZ origin, XYZ normal) => p - normal * (p - origin).DotProduct(normal);

        static object CreateCallout(ToolContext c, Args a)
        {
            Document doc = c.Doc;
            View parent = Rv.View(doc, a.Str("view"), c.ActiveView);
            if (parent.IsTemplate || !CalloutParents.Contains(parent.ViewType))
                throw new ToolError($"'{parent.Name}' ({parent.ViewType}) cannot hold a callout: use a plan, section, elevation or detail view.");
            bool byBox = a.Has("box"), byElement = a.Has("element_id");
            if (byBox == byElement) throw new ToolError("kind callout needs either box ({min:[x,y], max:[x,y]} mm) or element_id.");

            ViewFamilyType parentType = doc.GetElement(parent.GetTypeId()) as ViewFamilyType;
            ViewFamilyType vft;
            if (a.Has("view_type"))
            {
                var families = new List<ViewFamily> { ViewFamily.Detail };
                if (parentType != null) families.Add(parentType.ViewFamily);
                vft = VftNamed(doc, families, a.Str("view_type"));
            }
            else vft = parentType ?? throw new ToolError($"'{parent.Name}' has no view type; pass view_type.");
            View template = TemplateArg(doc, a);
            if (a.Has("scale")) ScaleArg(a, 50);

            XYZ p0, p1;
            if (byBox)
            {
                Args box = a.Obj("box");
                p0 = box.ReqPt("min");
                p1 = box.ReqPt("max");
            }
            else
            {
                BoundingBoxXYZ bb = ElementBox(doc, a);
                double m = MarginArg(a);
                p0 = bb.Min - new XYZ(m, m, m);
                p1 = bb.Max + new XYZ(m, m, m);
            }
            bool isPlan = parent is ViewPlan;
            if (isPlan)
            {
                double z = parent.GenLevel?.Elevation ?? 0;
                p0 = new XYZ(p0.X, p0.Y, z);
                p1 = new XYZ(p1.X, p1.Y, z);
            }
            else
            {
                p0 = OnPlane(p0, parent.Origin, parent.ViewDirection);
                p1 = OnPlane(p1, parent.Origin, parent.ViewDirection);
            }
            XYZ diag = p1 - p0;
            if (Math.Abs(diag.DotProduct(parent.RightDirection)) < U.Ft(MinSizeMm) || Math.Abs(diag.DotProduct(parent.UpDirection)) < U.Ft(MinSizeMm))
                throw new ToolError($"The callout box is less than 10 mm wide or high in '{parent.Name}': give two opposite corners.");

            string name = a.Str("name");
            if (name != null) CheckFreeName(doc, vft.ViewFamily == ViewFamily.Detail ? ViewType.Detail : parent.ViewType, name);

            View v;
            try { v = ViewSection.CreateCallout(doc, parent.Id, vft.Id, p0, p1); }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new ToolError($"Revit refused the callout in '{parent.Name}' with type '{vft.Name}': {ex.Message}");
            }
            Dictionary<string, object> row = FinishView(v, name, a, template);
            return new Dictionary<string, object>(row)
            {
                ["views"] = new List<object> { row },
                ["parent_view"] = new Dictionary<string, object> { ["id"] = Id.V(parent.Id), ["name"] = parent.Name },
                ["view_type"] = vft.Name,
                ["corners"] = new List<object> { U.Pt(p0), U.Pt(p1) },
            };
        }

        static object GetSelection(ToolContext c, Args a)
        {
            ICollection<ElementId> ids = c.UiDoc.Selection.GetElementIds();
            int limit = a.Int("limit", 200);
            return new Dictionary<string, object>
            {
                ["count"] = ids.Count,
                ["elements"] = ids.Take(limit).Select(i => c.Doc.GetElement(i)).Where(e => e != null).Select(e => (object)Rv.Summary(e)).ToList(),
            };
        }

        static object SetSelection(ToolContext c, Args a)
        {
            List<ElementId> ids = a.Ids("element_ids");
            Rv.GetMany(c.Doc, ids);
            c.UiDoc.Selection.SetElementIds(ids);
            if (ids.Count > 0 && a.Bool("zoom", true))
            {
                try { c.UiDoc.ShowElements(ids); }
                catch (Exception) { /* not visible in any view: selection still set */ }
            }
            return new Dictionary<string, object> { ["selected"] = ids.Count };
        }

        internal static ElementId SolidFill(Document doc)
        {
            foreach (FillPatternElement f in new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>())
            {
                FillPattern p = f.GetFillPattern();
                if (p.IsSolidFill && p.Target == FillPatternTarget.Drafting) return f.Id;
            }
            return ElementId.InvalidElementId;
        }

        static object ViewGraphics(ToolContext c, Args a)
        {
            Document doc = c.Doc;
            View view = Rv.View(doc, a.Str("view"), c.ActiveView);
            string action = a.ReqStr("action").ToLowerInvariant();
            List<ElementId> ids = a.Ids("element_ids");
            if (action != "clear_temporary" && ids.Count == 0) throw new ToolError("element_ids is empty.");
            if (ids.Count > 0) Rv.GetMany(doc, ids);
            switch (action)
            {
                case "color":
                {
                    List<string> rgb = a.Strs("rgb");
                    var col = rgb.Count == 3
                        ? new Color((byte)Args.ToDouble(rgb[0], "rgb"), (byte)Args.ToDouble(rgb[1], "rgb"), (byte)Args.ToDouble(rgb[2], "rgb"))
                        : new Color(234, 104, 12);
                    var ogs = new OverrideGraphicSettings();
                    ogs.SetProjectionLineColor(col);
                    ogs.SetCutLineColor(col);
                    ElementId solid = SolidFill(doc);
                    if (Id.Valid(solid))
                    {
                        ogs.SetSurfaceForegroundPatternId(solid);
                        ogs.SetSurfaceForegroundPatternColor(col);
                        ogs.SetCutForegroundPatternId(solid);
                        ogs.SetCutForegroundPatternColor(col);
                    }
                    if (a.Has("transparency")) ogs.SetSurfaceTransparency(Math.Max(0, Math.Min(100, a.Int("transparency", 0))));
                    foreach (ElementId id in ids) view.SetElementOverrides(id, ogs);
                    break;
                }
                case "reset":
                    foreach (ElementId id in ids) view.SetElementOverrides(id, new OverrideGraphicSettings());
                    break;
                case "hide":
                    view.HideElements(ids.Where(i => doc.GetElement(i).CanBeHidden(view)).ToList());
                    break;
                case "unhide":
                    view.UnhideElements(ids);
                    break;
                case "isolate":
                    view.IsolateElementsTemporary(ids);
                    break;
                case "clear_temporary":
                    view.DisableTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate);
                    break;
                default: throw new ToolError("Unknown action " + action);
            }
            return new Dictionary<string, object> { ["view"] = view.Name, ["action"] = action, ["elements"] = ids.Count };
        }

        static object ExportImage(ToolContext c, Args a)
        {
            Document doc = c.Doc;
            View view = Rv.View(doc, a.Str("view"), c.ActiveView);
            if (view.ViewType == ViewType.Schedule) throw new ToolError("A schedule has no image: use get_schedule_data.");
            int pixels = Math.Max(300, Math.Min(2400, a.Int("pixels", 1400)));
            string dir = Path.Combine(Path.GetTempPath(), "T3LabRevit", "img");
            Directory.CreateDirectory(dir);
            string prefix = Path.Combine(dir, "v" + DateTime.Now.ToString("HHmmssfff"));
            var opts = new ImageExportOptions
            {
                ExportRange = ExportRange.SetOfViews,
                FilePath = prefix,
                HLRandWFViewsFileType = ImageFileType.PNG,
                ShadowViewsFileType = ImageFileType.PNG,
                ImageResolution = ImageResolution.DPI_150,
                ZoomType = ZoomFitType.FitToPage,
                FitDirection = FitDirectionType.Horizontal,
                PixelSize = pixels,
            };
            opts.SetViewsAndSheets(new List<ElementId> { view.Id });
            doc.ExportImage(opts);
            string file = Directory.GetFiles(dir, Path.GetFileName(prefix) + "*.png").OrderByDescending(File.GetLastWriteTime).FirstOrDefault();
            if (file == null) throw new ToolError("Revit wrote no image for this view.");
            byte[] bytes = File.ReadAllBytes(file);
            string keep = a.Str("save_path");
            if (!string.IsNullOrEmpty(keep))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(keep)));
                File.Copy(file, keep, true);
            }
            try { File.Delete(file); } catch (Exception) { }
            return new ImageResult
            {
                Base64 = Convert.ToBase64String(bytes),
                Info = new Dictionary<string, object> { ["view"] = view.Name, ["type"] = view.ViewType.ToString(), ["bytes"] = bytes.Length, ["saved"] = keep },
            };
        }
    }
}
