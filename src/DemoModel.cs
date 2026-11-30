using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;

namespace RevitAgent
{
    /// <summary>
    /// Builds a small test house in an empty project: a hall (corridor) with four rooms off it, doors
    /// of four widths, and a stair with a riser that is deliberately too high. Gives the agent known
    /// passes and failures to find.
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    public sealed class DemoModelCommand : IExternalCommand
    {
        static double Ft(double mm) => UnitUtils.ConvertToInternalUnits(mm, UnitTypeId.Millimeters);
        static XYZ P(double x, double y) => new XYZ(Ft(x), Ft(y), 0);

        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
        {
            var doc = data.Application.ActiveUIDocument?.Document;
            if (doc == null) { message = "Open a project first."; return Result.Failed; }
            var level = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).FirstOrDefault();
            var doorSym = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Doors).OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>().FirstOrDefault(s => s.FamilyName.IndexOf("Single", StringComparison.OrdinalIgnoreCase) >= 0)
                ?? new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Doors).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().FirstOrDefault();
            if (level == null || doorSym == null)
            {
                message = "Needs a project made from the Architectural template (a level and a door family).";
                return Result.Failed;
            }

            var report = new List<string>();
            using (var t = new Transaction(doc, "Design agent: demo model"))
            {
                t.Start();
                // A first floor 2700 mm up, so 12 risers give 225 mm each (5 mm over the 220 mm private-stair limit).
                var top = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                              .FirstOrDefault(l => l.Name == "Demo first floor");
                if (top == null) { top = Level.Create(doc, level.Elevation + Ft(2700)); top.Name = "Demo first floor"; }

                // Walls: 8 m x 7.2 m box, hall between y = 3000 and y = 4200 (centre lines), partitions at x = 4000.
                var lines = new List<Line>
                {
                    Line.CreateBound(P(0, 0), P(8000, 0)), Line.CreateBound(P(8000, 0), P(8000, 7200)),
                    Line.CreateBound(P(8000, 7200), P(0, 7200)), Line.CreateBound(P(0, 7200), P(0, 0)),
                    Line.CreateBound(P(0, 3000), P(8000, 3000)), Line.CreateBound(P(0, 4200), P(8000, 4200)),
                    Line.CreateBound(P(4000, 0), P(4000, 3000)), Line.CreateBound(P(4000, 4200), P(4000, 7200)),
                };
                var walls = lines.Select(l => Wall.Create(doc, l, level.Id, false)).ToList();
                foreach (var w in walls) w.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE)?.Set(top.Id);

                // Door types of four leaf widths.
                if (!doorSym.IsActive) doorSym.Activate();
                FamilySymbol Type(double widthMm)
                {
                    var name = $"Demo {widthMm:0} wide";
                    var existing = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
                        .FirstOrDefault(s => s.FamilyName == doorSym.FamilyName && s.Name == name);
                    var sym = existing ?? (FamilySymbol)doorSym.Duplicate(name);
                    (sym.get_Parameter(BuiltInParameter.DOOR_WIDTH) ?? sym.get_Parameter(BuiltInParameter.FAMILY_WIDTH_PARAM))?.Set(Ft(widthMm));
                    if (!sym.IsActive) sym.Activate();
                    return sym;
                }
                var doors = new (double x, double y, int wall, double width, string mark)[]
                {
                    (2000, 3000, 4, 686, "D01"), (6000, 3000, 4, 762, "D02"),
                    (2000, 4200, 5, 838, "D03"), (6000, 4200, 5, 926, "D04"),
                };
                doc.Regenerate();
                foreach (var d in doors)
                {
                    var fi = doc.Create.NewFamilyInstance(P(d.x, d.y), Type(d.width), walls[d.wall], level,
                        Autodesk.Revit.DB.Structure.StructuralType.NonStructural);
                    fi.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(d.mark);
                    report.Add($"{d.mark}: leaf {d.width:0} mm");
                }
                doc.Regenerate();

                // Rooms.
                var plan = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                    .FirstOrDefault(v => !v.IsTemplate && v.GenLevel?.Id == level.Id);
                var rooms = new (double x, double y, string name)[]
                {
                    (2000, 1500, "Bedroom 1"), (6000, 1500, "Bedroom 2"), (4000, 3600, "Hall"),
                    (2000, 5700, "Living Room"), (6000, 5700, "Kitchen"),
                };
                foreach (var r in rooms)
                {
                    var room = doc.Create.NewRoom(level, new UV(Ft(r.x), Ft(r.y)));
                    room.Name = r.name;
                    if (plan != null) doc.Create.NewRoomTag(new LinkElementId(room.Id), new UV(Ft(r.x), Ft(r.y)), plan.Id);
                }
                t.Commit();

                // Stair: 12 risers over 2700 mm gives 225 mm risers (above the 220 mm private-stair maximum).
                ElementId stairsId;
                using (var scope = new StairsEditScope(doc, "Design agent: demo stair"))
                {
                    stairsId = scope.Start(level.Id, top.Id);
                    using (var tr = new Transaction(doc, "run"))
                    {
                        tr.Start();
                        var stairs = (Stairs)doc.GetElement(stairsId);
                        stairs.DesiredRisersNumber = 12;
                        stairs.ActualTreadDepth = Ft(240);
                        StairsRun.CreateStraightRun(doc, stairsId, Line.CreateBound(P(9000, 500), P(9000, 500 + 11 * 240)),
                            StairsRunJustification.Center);
                        tr.Commit();
                    }
                    scope.Commit(new QuietFailures());
                }
                using (var tr = new Transaction(doc, "Design agent: stair railing"))
                {
                    tr.Start();
                    var railType = new FilteredElementCollector(doc).OfClass(typeof(RailingType)).FirstElementId();
                    if (railType != ElementId.InvalidElementId && Railing.IsValidHostForNewRailing(doc, stairsId))
                        Railing.Create(doc, stairsId, railType, RailingPlacementPosition.Treads);
                    tr.Commit();
                }
                var st = (Stairs)doc.GetElement(stairsId);
                report.Add($"Stair: {st.ActualRisersNumber} risers, rise {UnitUtils.ConvertFromInternalUnits(st.ActualRiserHeight, UnitTypeId.Millimeters):0.0} mm, going {UnitUtils.ConvertFromInternalUnits(st.ActualTreadDepth, UnitTypeId.Millimeters):0} mm");
            }
            TaskDialog.Show("Design agent", "Demo model built:\n" + string.Join("\n", report));
            return Result.Succeeded;
        }
    }

    sealed class QuietFailures : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor fa)
        {
            foreach (var f in fa.GetFailureMessages())
                if (f.GetSeverity() == FailureSeverity.Warning) fa.DeleteWarning(f);
            return FailureProcessingResult.Continue;
        }
    }
}
