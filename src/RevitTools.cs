using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;

namespace RevitAgent
{
    /// <summary>
    /// Revit tools the model can call. Reading tools never change the model; the only writing tool
    /// (flag_elements) records results in each element's Comments inside one named transaction,
    /// so a person can see and undo it.
    /// </summary>
    public sealed class RevitTools
    {
        readonly UIDocument _uidoc;
        Document Doc => _uidoc.Document;
        public double ClearWidthAllowanceMm = 50;   // leaf width minus stop/lining, used only when no clear-width parameter exists
        public readonly List<string> Log = new List<string>();
        public readonly HashSet<string> SeenSources = new HashSet<string>();
        // element id -> (compliant, sources) from the rule checks run in this conversation
        readonly Dictionary<long, (bool ok, string src)> _checked = new Dictionary<long, (bool, string)>();

        public RevitTools(UIDocument uidoc) { _uidoc = uidoc; }

        static double Mm(double feet) => Math.Round(UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Millimeters), 0);

        public static JsonArray Declarations()
        {
            JsonObject Obj(params (string name, JsonObject schema)[] props)
            {
                var p = new JsonObject();
                foreach (var (n, s) in props) p[n] = s;
                return new JsonObject { ["type"] = "object", ["properties"] = p };
            }
            JsonObject S(string type, string desc = "") => new JsonObject { ["type"] = type, ["description"] = desc };
            JsonObject Tool(string name, string desc, JsonObject parameters, params string[] required)
            {
                if (required.Length > 0) parameters["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray());
                return new JsonObject { ["name"] = name, ["description"] = desc, ["parameters"] = parameters };
            }
            JsonObject Ids() => new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer" } };
            JsonObject Jur() => S("string", "england or iran: the jurisdiction from project_location, or as the user states");
            return new JsonArray(
                Tool("project_location", "Where the project is: Revit site location, latitude/longitude and project address, and the jurisdiction whose rules apply (england, iran or unknown).", Obj()),
                Tool("list_doors", "List doors in the open Revit model with id, mark, level, type, leaf width and clear opening width (mm), and the rooms either side.",
                    Obj(("level", S("string", "Optional level name filter")))),
                Tool("list_stairs", "List stairs with id, level, actual riser height and tread depth (mm) and number of risers.", Obj()),
                Tool("list_railings", "List railings with id, type, top rail height (mm) and whether they are hosted on a stair.", Obj()),
                Tool("room_width", "Approximate clear width (mm) of a room such as a corridor or hall, from the short side of its plan bounding box.",
                    Obj(("room_name", S("string"))), "room_name"),
                Tool("search_guidance", "Search the loaded regulations: Approved Documents K, M1, O (England) and IR4 (Iran Topic 4). Returns paragraph ids and text.",
                    Obj(("query", S("string")), ("document", S("string", "K, M1, O or IR4"))), "query"),
                Tool("check_door", "Check doorways against the rules of the jurisdiction. Pass the element_ids the values belong to; elements can only be flagged after they have been checked.",
                    Obj(("category", S("string", "M4(1) or M4(2)")), ("clear_width_mm", S("number")),
                        ("corridor_width_mm", S("number")), ("approach", S("string", "head-on or not head-on")),
                        ("jurisdiction", Jur()), ("door_role", S("string", "internal or main_entrance")), ("element_ids", Ids())),
                    "category", "clear_width_mm", "corridor_width_mm", "approach", "jurisdiction"),
                Tool("check_stair", "Check stair rise and going against the rules of the jurisdiction. Pass the element_ids the values belong to.",
                    Obj(("stair_type", S("string", "private, utility or general_access")), ("rise_mm", S("number")), ("going_mm", S("number")),
                        ("jurisdiction", Jur()), ("element_ids", Ids())),
                    "stair_type", "rise_mm", "going_mm", "jurisdiction"),
                Tool("check_guarding", "Check a guarding height against the rules of the jurisdiction. Pass the element_ids the values belong to.",
                    Obj(("location", S("string", "Location key, e.g. dwelling_stair_landing or dwelling_balcony_roof_edge")), ("height_mm", S("number")),
                        ("jurisdiction", Jur()), ("element_ids", Ids())),
                    "location", "height_mm", "jurisdiction"),
                Tool("flag_elements", "Write a check result into the Comments of elements and select them in Revit. Use after checks, once per result group.",
                    Obj(("element_ids", Ids()), ("status", S("string", "PASS, FAIL or REVIEW")), ("note", S("string", "Short reason with the clause reference"))),
                    "element_ids", "status", "note"),
                Tool("final_answer", "Finish with a short summary for the architect.",
                    Obj(("answer", S("string")),
                        ("citations", new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } })),
                    "answer", "citations")
            );
        }

        public JsonNode Run(string name, JsonNode? args)
        {
            switch (name)
            {
                case "project_location": return ProjectLocation();
                case "list_doors": return ListDoors(args.Str("level"));
                case "list_stairs": return ListStairs();
                case "list_railings": return ListRailings();
                case "room_width": return RoomWidth(args.Str("room_name"));
                case "search_guidance":
                    {
                        var r = Service.Post("/search", new JsonObject { ["query"] = args.Str("query"), ["k"] = 4,
                            ["document"] = string.IsNullOrEmpty(args.Str("document")) ? null : args.Str("document") });
                        if (r is JsonArray arr) foreach (var h in arr) SeenSources.Add(h.Str("id"));
                        return new JsonObject { ["results"] = r.DeepClone() };
                    }
                case "check_door":
                case "check_stair":
                case "check_guarding":
                    {
                        var body = (args?.DeepClone() as JsonObject) ?? new JsonObject();
                        var forIds = body.Ids("element_ids");
                        body.Remove("element_ids");
                        var r = Service.Post("/check/" + name.Substring(6), body);
                        if (r["sources"] is JsonArray src) foreach (var s in src) SeenSources.Add(s?.ToString() ?? "");
                        if (r["compliant"] is JsonValue cv && cv.TryGetValue<bool>(out var ok))
                        {
                            var srcs = string.Join(", ", (r["sources"] as JsonArray)?.Select(x => x?.ToString()) ?? Array.Empty<string>());
                            foreach (var id in forIds) _checked[id] = (ok, srcs);
                        }
                        return r;
                    }
                case "flag_elements": return Flag(args.Ids("element_ids"), args.Str("status", "REVIEW"), args.Str("note"));
                default: return new JsonObject { ["error"] = "unknown tool " + name };
            }
        }

        // ---------------------------------------------------------------- reading
        static Parameter? FindParam(Element e, params string[] names)
        {
            foreach (var n in names)
            {
                var p = e.LookupParameter(n);
                if (p != null && p.HasValue && p.StorageType == StorageType.Double) return p;
            }
            return null;
        }

        JsonNode ListDoors(string level)
        {
            var phase = Doc.Phases.Size > 0 ? Doc.Phases.get_Item(Doc.Phases.Size - 1) : null;
            var arr = new JsonArray();
            foreach (var fi in new FilteredElementCollector(Doc).OfCategory(BuiltInCategory.OST_Doors)
                         .WhereElementIsNotElementType().OfType<FamilyInstance>())
            {
                var lvl = Doc.GetElement(fi.LevelId) as Level;
                if (!string.IsNullOrEmpty(level) && !string.Equals(lvl?.Name, level, StringComparison.OrdinalIgnoreCase)) continue;
                var wp = new[] { fi.get_Parameter(BuiltInParameter.DOOR_WIDTH), fi.Symbol.get_Parameter(BuiltInParameter.DOOR_WIDTH),
                                 fi.Symbol.get_Parameter(BuiltInParameter.FAMILY_WIDTH_PARAM), fi.Symbol.LookupParameter("Width"),
                                 fi.LookupParameter("Width") }
                         .FirstOrDefault(p => p != null && p.HasValue && p.StorageType == StorageType.Double && p.AsDouble() > 0);
                double? leaf = wp != null && wp.HasValue ? Mm(wp.AsDouble()) : null;
                var cp = FindParam(fi, "Clear Width", "Clear Opening Width", "Effective Clear Width")
                         ?? FindParam(fi.Symbol, "Clear Width", "Clear Opening Width", "Effective Clear Width");
                double? clear = cp != null ? Mm(cp.AsDouble()) : leaf.HasValue ? leaf - ClearWidthAllowanceMm : null;
                Room? from = null, to = null;
                try { from = phase != null ? fi.get_FromRoom(phase) : fi.FromRoom; to = phase != null ? fi.get_ToRoom(phase) : fi.ToRoom; } catch { }
                arr.Add(new JsonObject
                {
                    ["id"] = fi.Id.Value,
                    ["mark"] = fi.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString() ?? "",
                    ["level"] = lvl?.Name ?? "",
                    ["type"] = $"{fi.Symbol.FamilyName}: {fi.Symbol.Name}",
                    ["leaf_width_mm"] = leaf,
                    ["clear_width_mm"] = clear,
                    ["clear_width_source"] = cp != null ? "parameter" : $"estimated: leaf width minus {ClearWidthAllowanceMm} mm",
                    ["from_room"] = from?.Name ?? "",
                    ["to_room"] = to?.Name ?? ""
                });
            }
            Log.Add($"list_doors -> {arr.Count}");
            return new JsonObject { ["doors"] = arr, ["count"] = arr.Count };
        }

        JsonNode ProjectLocation()
        {
            var site = Doc.SiteLocation;
            double lat = site.Latitude * 180 / Math.PI, lon = site.Longitude * 180 / Math.PI;
            string address = Doc.ProjectInformation?.Address ?? "";
            string place = site.PlaceName ?? "";
            string jur = "unknown";
            if (lat > 25 && lat < 40 && lon > 44 && lon < 63.5) jur = "iran";
            else if (lat > 49.8 && lat < 56 && lon > -6 && lon < 2) jur = "england";
            string text = (place + " " + address).ToLowerInvariant();
            if (text.Contains("iran") || text.Contains("isfahan") || text.Contains("tehran")) jur = "iran";
            else if (text.Contains("england") || text.Contains("london")) jur = "england";
            bool looksDefault = place.IndexOf("Boston", StringComparison.OrdinalIgnoreCase) >= 0 && string.IsNullOrWhiteSpace(address);
            Log.Add($"project_location -> {jur}");
            return new JsonObject
            {
                ["place_name"] = place, ["latitude"] = Math.Round(lat, 4), ["longitude"] = Math.Round(lon, 4),
                ["project_address"] = address, ["jurisdiction"] = jur,
                ["note"] = looksDefault ? "Revit's default location (Boston) appears unchanged, so the location is probably not set; ask the user or use what they stated."
                                        : (jur == "unknown" ? "No rules are loaded for this location; do not check, tell the user." : "")
            };
        }

        JsonNode ListStairs()
        {
            var arr = new JsonArray();
            foreach (var s in new FilteredElementCollector(Doc).OfCategory(BuiltInCategory.OST_Stairs)
                         .WhereElementIsNotElementType().OfType<Stairs>())
            {
                arr.Add(new JsonObject
                {
                    ["id"] = s.Id.Value,
                    ["level"] = (Doc.GetElement(s.get_Parameter(BuiltInParameter.STAIRS_BASE_LEVEL_PARAM)?.AsElementId() ?? ElementId.InvalidElementId) as Level)?.Name ?? "",
                    ["type"] = Doc.GetElement(s.GetTypeId())?.Name ?? "",
                    ["riser_height_mm"] = Mm(s.ActualRiserHeight),
                    ["tread_depth_mm"] = Mm(s.ActualTreadDepth),
                    ["risers"] = s.ActualRisersNumber
                });
            }
            Log.Add($"list_stairs -> {arr.Count}");
            return new JsonObject { ["stairs"] = arr, ["count"] = arr.Count };
        }

        JsonNode ListRailings()
        {
            var arr = new JsonArray();
            foreach (var r in new FilteredElementCollector(Doc).OfCategory(BuiltInCategory.OST_StairsRailing)
                         .WhereElementIsNotElementType().OfType<Railing>())
            {
                var t = Doc.GetElement(r.GetTypeId()) as RailingType;
                var host = r.HostId != ElementId.InvalidElementId ? Doc.GetElement(r.HostId) : null;
                arr.Add(new JsonObject
                {
                    ["id"] = r.Id.Value,
                    ["type"] = t?.Name ?? "",
                    ["top_rail_height_mm"] = t != null ? Mm(t.TopRailHeight) : null,
                    ["hosted_on"] = host is Stairs ? "stair" : host != null ? host.Category?.Name : "none"
                });
            }
            Log.Add($"list_railings -> {arr.Count}");
            return new JsonObject { ["railings"] = arr, ["count"] = arr.Count };
        }

        JsonNode RoomWidth(string roomName)
        {
            var rooms = new FilteredElementCollector(Doc).OfCategory(BuiltInCategory.OST_Rooms)
                .WhereElementIsNotElementType().OfType<Room>()
                .Where(r => r.Area > 0 && r.Name.IndexOf(roomName ?? "", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            var arr = new JsonArray();
            foreach (var r in rooms)
            {
                var bb = r.get_BoundingBox(null);
                if (bb == null) continue;
                double w = Math.Min(bb.Max.X - bb.Min.X, bb.Max.Y - bb.Min.Y);
                arr.Add(new JsonObject { ["room"] = r.Name, ["id"] = r.Id.Value, ["approx_width_mm"] = Mm(w) });
            }
            return new JsonObject { ["rooms"] = arr, ["note"] = "Bounding-box short side: exact for rectangular rooms, an overestimate for L-shaped ones." };
        }

        // ---------------------------------------------------------------- writing
        JsonNode Flag(long[] ids, string status, string note)
        {
            note = System.Text.RegularExpressions.Regex.Replace(note ?? "", @"^\s*(PASS|FAIL|REVIEW)\s*[:\-–]\s*", "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var refused = new JsonArray();
            var allowed = new List<long>();
            foreach (var id in ids)
            {
                if (!_checked.TryGetValue(id, out var c))
                    refused.Add($"{id}: not checked yet; call a check_* tool with this element id first");
                else if (status == "PASS" && !c.ok)
                    refused.Add($"{id}: the rule check returned non-compliant, so it cannot be marked PASS");
                else if (status == "FAIL" && c.ok)
                    refused.Add($"{id}: the rule check returned compliant, so it cannot be marked FAIL");
                else allowed.Add(id);
            }
            var good = allowed.Select(i => new ElementId(i)).Where(i => Doc.GetElement(i) != null).ToList();
            if (good.Count == 0) return new JsonObject { ["error"] = "nothing flagged", ["refused"] = refused };
            using (var t = new Transaction(Doc, "Design agent: " + status))
            {
                t.Start();
                foreach (var id in good)
                    Doc.GetElement(id).get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set($"AD check {status}: {note}");
                t.Commit();
            }
            if (status == "FAIL" || status == "REVIEW")
            {
                var sel = _uidoc.Selection.GetElementIds().ToList();
                sel.AddRange(good);
                _uidoc.Selection.SetElementIds(sel.Distinct().ToList());
            }
            Log.Add($"flag {status} -> {good.Count}");
            return new JsonObject { ["flagged"] = good.Count, ["status"] = status, ["refused"] = refused };
        }
    }
}
