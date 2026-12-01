using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace RevitAgent
{
    /// <summary>
    /// Writes the model's walls, floors, doors, windows, stairs and railings as triangle meshes (metres, Y up)
    /// plus each element's check result read back from its Comments, so a web viewer can show what the agent found.
    /// Read-only: it never changes the model.
    /// </summary>
    public static class SceneExport
    {
        static readonly (BuiltInCategory cat, string name)[] Cats =
        {
            (BuiltInCategory.OST_Walls, "Wall"), (BuiltInCategory.OST_Floors, "Floor"),
            (BuiltInCategory.OST_Roofs, "Roof"), (BuiltInCategory.OST_Doors, "Door"),
            (BuiltInCategory.OST_Windows, "Window"), (BuiltInCategory.OST_Stairs, "Stair"),
            (BuiltInCategory.OST_StairsRailing, "Railing"), (BuiltInCategory.OST_Railings, "Railing"),
        };

        const double FtToM = 0.3048;

        public static JsonObject Build(Document doc)
        {
            var opts = new Options { DetailLevel = ViewDetailLevel.Fine, ComputeReferences = false };
            var elements = new JsonArray();
            int tris = 0;
            foreach (var (cat, name) in Cats)
            {
                var col = new FilteredElementCollector(doc).OfCategory(cat).WhereElementIsNotElementType();
                foreach (var e in col)
                {
                    var verts = new List<double>();
                    var idx = new List<int>();
                    try { Collect(e.get_Geometry(opts), Transform.Identity, verts, idx); } catch { continue; }
                    if (idx.Count == 0) continue;
                    tris += idx.Count / 3;
                    string comment = e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "";
                    string status = "", note = "";
                    var m = System.Text.RegularExpressions.Regex.Match(comment, @"^AD check (PASS|FAIL|REVIEW):\s*(.*)$",
                        System.Text.RegularExpressions.RegexOptions.Singleline);
                    if (m.Success) { status = m.Groups[1].Value; note = m.Groups[2].Value.Trim(); }
                    elements.Add(new JsonObject
                    {
                        ["id"] = e.Id.Value,
                        ["category"] = name,
                        ["name"] = e.Name,
                        ["status"] = status,
                        ["note"] = note,
                        ["v"] = new JsonArray(verts.Select(d => (JsonNode)JsonValue.Create(Math.Round(d, 4))).ToArray()),
                        ["i"] = new JsonArray(idx.Select(k => (JsonNode)JsonValue.Create(k)).ToArray()),
                    });
                }
            }
            return new JsonObject
            {
                ["model"] = doc.Title,
                ["exported"] = DateTime.Now.ToString("s", CultureInfo.InvariantCulture),
                ["units"] = "metres, Y up",
                ["triangles"] = tris,
                ["elements"] = elements,
            };
        }

        static void Collect(GeometryElement geo, Transform tf, List<double> v, List<int> idx)
        {
            if (geo == null) return;
            foreach (var obj in geo)
            {
                if (obj is GeometryInstance gi) Collect(gi.GetInstanceGeometry(), tf, v, idx);
                else if (obj is Solid s && s.Volume > 1e-9)
                    foreach (Face f in s.Faces) AddMesh(f.Triangulate(0.5), tf, v, idx);
                else if (obj is Mesh mesh) AddMesh(mesh, tf, v, idx);
            }
        }

        static void AddMesh(Mesh m, Transform tf, List<double> v, List<int> idx)
        {
            if (m == null) return;
            int b = v.Count / 3;
            foreach (var p0 in m.Vertices)
            {
                var p = tf.OfPoint(p0);
                // Revit is Z-up in feet; three.js is Y-up: (x, z, -y)
                v.Add(p.X * FtToM); v.Add(p.Z * FtToM); v.Add(-p.Y * FtToM);
            }
            for (int t = 0; t < m.NumTriangles; t++)
            {
                var tri = m.get_Triangle(t);
                idx.Add(b + (int)tri.get_Index(0)); idx.Add(b + (int)tri.get_Index(1)); idx.Add(b + (int)tri.get_Index(2));
            }
        }
    }
}
