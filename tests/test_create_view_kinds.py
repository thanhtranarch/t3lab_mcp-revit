"""create_view kinds section / elevation / callout: the advertised arguments, without Revit.

    python -I tests/test_create_view_kinds.py

Checks the shipped snapshot (what the bridge lists while Revit is closed) against the source, the argument shapes the
drawing-set skills rely on, that every argument the schema offers is read by the handler, and that the handler uses the
Revit API members it is meant to (ViewSection.CreateSection / CreateCallout, ElevationMarker). Standard library only.
"""
import json
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, "scripts"))
import gen_tools_snapshot as gen  # noqa: E402

SNAPSHOT = os.path.join(ROOT, "bridge", "tools_snapshot.json")
VIEW_TOOLS = os.path.join(ROOT, "src", "T3LabRevit.Core", "Tools", "ViewTools.cs")
failed = 0


def check(label, ok, detail=""):
    global failed
    print(("PASS " if ok else "FAIL ") + label + ("" if ok else "  -> " + str(detail)[:300]))
    failed += 0 if ok else 1


def main():
    with open(SNAPSHOT, encoding="utf-8") as f:
        shipped = {t["name"]: t for t in json.load(f)["tools"]}
    generated = {t["name"]: t for t in gen.tools()}
    tool = shipped.get("create_view")
    check("create_view is in the snapshot", tool is not None)
    if tool is None:
        return
    check("snapshot create_view = source", tool == generated.get("create_view"), "run python scripts/gen_tools_snapshot.py")

    schema = tool["inputSchema"]
    props = schema["properties"]
    check("only kind is required", schema.get("required") == ["kind"], schema.get("required"))
    kinds = props["kind"]["enum"]
    for k in ("floor_plan", "ceiling_plan", "structural_plan", "3d", "drafting", "duplicate"):
        check("old kind kept: " + k, k in kinds, kinds)
    for k in ("section", "elevation", "callout"):
        check("new kind: " + k, k in kinds, kinds)

    want = {
        "line": "array", "element_id": "integer", "axis": "string", "depth_mm": "number", "z_range": "array",
        "flip": "boolean", "margin_mm": "number", "room": "string", "plan_view": "string", "directions": "array",
        "box": "object", "view_type": "string", "view": "string", "name": "string", "scale": "integer", "template": "string",
        "level": "string", "mode": "string",
    }
    for name, typ in sorted(want.items()):
        got = props.get(name, {}).get("type")
        check("argument {} is {}".format(name, typ), got == typ, got)
    check("line is a list of points", props["line"].get("items", {}).get("type") == "array", props["line"])
    check("z_range holds numbers", props["z_range"].get("items") == {"type": "number"}, props["z_range"])
    check("directions holds strings", props["directions"].get("items") == {"type": "string"}, props["directions"])
    check("axis is x or y", props["axis"].get("enum") == ["x", "y"], props["axis"])
    check("document pin advertised (works in any open model)", "revit_document" in props)
    check("not read only (a write tool)", tool["annotations"]["readOnlyHint"] is False)

    texts = [tool["description"]] + [p.get("description", "") for p in props.values()]
    check("no quote characters in descriptions", not any("'" in t or '"' in t for t in texts))
    for k in ("section", "elevation", "callout"):
        check("description names kind " + k, k in tool["description"])

    with open(VIEW_TOOLS, encoding="utf-8") as f:
        src = f.read()
    # every argument the schema offers is read by the handler (a.Str("x"), a.Has("x"), ...)
    read = set(re.findall(r'\ba\.(?:Str|ReqStr|Has|Int|Num|Mm|Bool|Pts|Strs|List|Obj|IdOrNull)\("([a-z_]+)"', src))
    # revit_document and allow_delete are taken out by Rpc.Execute before the handler runs (the pin, the delete guard)
    missing = sorted(n for n in props if n not in ("revit_document", "allow_delete") and n not in read)
    check("every create_view argument is read by the handler", not missing, missing)

    for api in ("ViewSection.CreateSection(", "ViewSection.CreateCallout(", "ElevationMarker.CreateElevationMarker(",
                "marker.CreateElevation(", "IsAvailableIndex(", "BuiltInParameter.VIEWER_BOUND_OFFSET_FAR",
                "NamingUtils.IsValidName("):
        check("uses " + api.rstrip("("), api in src)
    reg = re.search(r'Registry\.Add\("create_view", "[^"]*", (ToolKind\.\w+)', src)
    check("create_view is a Write tool (one transaction per call)", reg is not None and reg.group(1) == "ToolKind.Write",
          reg and reg.group(1))
    check("no own transaction in the new kinds", "new Transaction(" not in src)
    check("never c.UiDoc in the new kinds (scope Any)", "c.UiDoc" not in src[src.index("static object CreateSection("):src.index("static object GetSelection(")])


if __name__ == "__main__":
    main()
    print("\n{} failure(s)".format(failed))
    sys.exit(1 if failed else 0)
