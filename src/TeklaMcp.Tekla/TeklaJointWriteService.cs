using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core;
using TeklaMcp.Core.Geometry;
using TeklaMcp.Core.Joints;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Structure;
using TS = Tekla.Structures;
using TSG = Tekla.Structures.Geometry3d;
using TSM = Tekla.Structures.Model;

namespace TeklaMcp.Tekla;

/// <summary>
/// Lot 7, writing joints. ApplyJoint writes one joint and takes it back when a step fails or when the weight does
/// not add up; SplitPart rebuilds the two pieces from the reference line; ReadJoint reads a joint to copy it.
/// </summary>
public sealed partial class TeklaModelService
{
    private static double WeightOf(TSM.Part part)
    {
        var w = 0.0;
        part.GetReportProperty("WEIGHT", ref w);
        return w;
    }

    private static TSM.Fitting NewFitting(TSM.Part father, Point3D origin, Point3D x, Point3D y) => new TSM.Fitting
    {
        Father = father, Plane = new TSM.Plane { Origin = ToPoint(origin), AxisX = ToVector(x), AxisY = ToVector(y) },
    };

    /// <summary>Insert a flat plate from its mid-plane contour.</summary>
    private static TSM.ContourPlate NewPlate(IEnumerable<Point3D> contour, double thickness)
    {
        var plate = new TSM.ContourPlate();
        foreach (var p in contour) plate.AddContourPoint(new TSM.ContourPoint(ToPoint(p), null));
        plate.Profile.ProfileString = "PL" + thickness.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        plate.Position.Depth = TSM.Position.DepthEnum.MIDDLE;
        return plate;
    }

    private static TSM.BooleanPart InsertCut(TSM.Part target, TSM.Part body)
    {
        body.Class = TSM.BooleanPart.BooleanOperativeClassName;
        if (!body.Insert()) throw new InvalidOperationException("Tekla refused the body of a cut.");
        var cut = new TSM.BooleanPart { Father = target, Type = TSM.BooleanPart.BooleanTypeEnum.BOOLEAN_CUT };
        cut.SetOperativePart(body);
        var ok = cut.Insert();
        body.Delete();
        if (!ok) throw new InvalidOperationException("Tekla refused a cut on " + target.Name + ".");
        return cut;
    }

    /// <summary>
    /// Tekla accepts a bolt group whose standard is in no bolt assembly catalogue, without a word: the holes are there,
    /// the bolts, nuts and washers are not (no head, no weight, nothing in the lists) — seen live on 2026 with
    /// '8.8XOX' in the France environment. The API lists bolts, not bolt assemblies, so the catalogue file is searched.
    /// </summary>
    private static string? BoltStandardWarning(TSM.Model model, string standard)
    {
        try
        {
            var folders = new List<string> { model.GetInfo().ModelPath };
            foreach (var option in new[] { "XS_PROJECT", "XS_FIRM", "XS_PROFDB", "XS_SYSTEM" })
            {
                var value = "";
                if (TS.TeklaStructuresSettings.GetAdvancedOption(option, ref value) && !string.IsNullOrWhiteSpace(value))
                    folders.AddRange(value.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries));
            }
            var texts = folders.Select(f => System.IO.Path.Combine(f.Trim(), "assdb.db")).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(System.IO.File.Exists).Select(f => System.Text.Encoding.GetEncoding(28591).GetString(ReadShared(f))).ToList();
            if (texts.Count == 0 || texts.Any(t => t.Contains(standard))) return null;
            var grade = System.Text.RegularExpressions.Regex.Match(standard, @"\d+\.\d+").Value;
            var names = grade.Length == 0 ? new List<string>() : texts.SelectMany(t => System.Text.RegularExpressions.Regex.Matches(t, "SB" + System.Text.RegularExpressions.Regex.Escape(grade) + @"[A-Z_]*-EN 15048[-0-9]*|SB" + System.Text.RegularExpressions.Regex.Escape(grade) + "_[A-Z]+")
                .Cast<System.Text.RegularExpressions.Match>().Select(m => m.Value)).Distinct().Take(8).ToList();
            return HollowBolts(standard) + (names.Count > 0 ? " Noms disponibles : " + string.Join(", ", names) + "." : "");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[tekla] bolt assembly catalogue not read: " + ErrorText.Flatten(ex));
            return null;
        }
    }

    private static string HollowBolts(string standard) =>
        "Le type de boulon '" + standard + "' n'est pas dans le catalogue Tekla ouvert : les trous sont percés, mais Tekla ne met ni vis, ni écrou, ni rondelle (rien dans les listes de boulons).";

    private static byte[] ReadShared(string path)
    {
        using var file = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite);
        using var memory = new System.IO.MemoryStream();
        file.CopyTo(memory);
        return memory.ToArray();
    }

    public JointApplyResult ApplyJoint(JointSpec spec, bool apply)
    {
        var result = new JointApplyResult();
        var write = result.Write;
        write.Operation = (spec.Origin ?? "").Replace("mcp:", "");
        write.Applied = apply;
        write.Backend = BackendName;
        write.PlannedCount = spec.Plates.Count + spec.Fits.Count + spec.Cuts.Count + spec.Welds.Count + spec.Bolts.Count;
        var model = GetConnectedModel();
        return InGlobalWorkPlane(model, () =>
        {
            var parts = new Dictionary<string, TSM.Part>(StringComparer.OrdinalIgnoreCase);
            var keys = new HashSet<string>(spec.Plates.Select(p => p.Key), StringComparer.OrdinalIgnoreCase);
            TSM.Part Ref(string key)
            {
                if (parts.TryGetValue(key, out var known)) return known;
                return parts[key] = SelectPart(model, key);
            }
            // Every referenced part must exist before anything is written.
            foreach (var key in spec.Fits.Select(f => f.PartGuid).Concat(spec.Cuts.Select(c => c.Target))
                         .Concat(spec.Welds.SelectMany(w => new[] { w.Main, w.Secondary }))
                         .Concat(spec.Bolts.SelectMany(b => new[] { b.PartToBoltToGuid, b.PartToBeBoltedGuid }.Concat(b.OtherPartGuids)))
                         .Where(k => !keys.Contains(k)).Distinct(StringComparer.OrdinalIgnoreCase))
                Ref(key);
            foreach (var standard in spec.Bolts.Where(b => !b.HolesOnly).Select(b => b.BoltStandard).Distinct())
                if (BoltStandardWarning(model, standard) is string hollow) result.Warnings.Add(hollow);
            var progress = new WriteProgress();
            if (!apply) { Stamp(write, progress); return result; }

            var before = Balance(model, 20);
            var touched = spec.Fits.Select(f => f.PartGuid).Concat(spec.Cuts.Select(c => c.Target))
                .Where(k => !keys.Contains(k)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var touchedBefore = touched.Sum(k => WeightOf(Ref(k)));
            var undo = new Stack<Action>();
            try
            {
                void Made(string kind, string key, string name, TSM.ModelObject o, double? kg = null)
                {
                    undo.Push(() => { if (!o.Delete()) throw new InvalidOperationException("could not delete " + kind + " " + ModelGuid(o)); });
                    result.Created.Add(new JointCreated { Kind = kind, Key = key, Name = name, Guid = ModelGuid(o), WeightKg = kg });
                    write.CreatedGuids.Add(ModelGuid(o));
                    write.CreatedCount++;
                    if (kind == "plate" || kind == "bolts" || kind == "weld") o.SetUserProperty("MCP_ORIGIN", spec.Origin);
                }
                progress.BeginWrite();
                foreach (var p in spec.Plates)
                {
                    var plate = NewPlate(p.Contour, p.ThicknessMm);
                    plate.Name = p.Name;
                    plate.Class = p.Class;
                    plate.Material.MaterialString = p.Material;
                    if (!plate.Insert()) throw new InvalidOperationException("Tekla refused plate " + p.Name + ".");
                    parts[p.Key] = plate;
                    Made("plate", p.Key, p.Name, plate, p.WeightKg);
                }
                foreach (var f in spec.Fits)
                {
                    var part = Ref(f.PartGuid);
                    if (f.ReplaceEndFittings)
                        foreach (var old in EndFittings(part, f.EndPoint, f.OtherEndPoint))
                        {
                            var (o, x, y) = (ToPoint3D(old.Plane.Origin), ToPoint3D(old.Plane.AxisX), ToPoint3D(old.Plane.AxisY));
                            if (!old.Delete()) throw new InvalidOperationException("Tekla refused to delete an existing fitting of " + part.Name + ".");
                            write.DeletedCount++;
                            undo.Push(() => { if (!NewFitting(part, o, x, y).Insert()) throw new InvalidOperationException("could not put a fitting back on " + part.Name); });
                        }
                    var fitting = NewFitting(part, f.Plane.Origin, f.Plane.AxisX, f.Plane.AxisY);
                    if (!fitting.Insert()) throw new InvalidOperationException("Tekla refused the fitting on " + part.Name + ".");
                    Made("fitting", f.PartGuid, part.Name, fitting);
                }
                foreach (var c in spec.Cuts)
                {
                    var target = Ref(c.Target);
                    Made("cut", c.Target, target.Name, InsertCut(target, NewPlate(c.Contour, c.ThicknessMm)));
                }
                foreach (var w in spec.Welds)
                {
                    var weld = new TSM.Weld
                    {
                        MainObject = Ref(w.Main), SecondaryObject = Ref(w.Secondary), ShopWeld = true, AroundWeld = w.Around, ConnectAssemblies = false,
                        SizeAbove = w.SizeAbove, TypeAbove = w.SizeAbove > 0 ? TSM.BaseWeld.WeldTypeEnum.WELD_TYPE_FILLET : TSM.BaseWeld.WeldTypeEnum.WELD_TYPE_NONE,
                        SizeBelow = w.SizeBelow, TypeBelow = w.SizeBelow > 0 ? TSM.BaseWeld.WeldTypeEnum.WELD_TYPE_FILLET : TSM.BaseWeld.WeldTypeEnum.WELD_TYPE_NONE,
                    };
                    if (!weld.Insert()) throw new InvalidOperationException("Tekla refused the weld between " + Ref(w.Main).Name + " and " + Ref(w.Secondary).Name + ".");
                    Made("weld", w.Secondary, "a" + w.SizeAbove, weld);
                }
                model.CommitChanges();
                foreach (var b in spec.Bolts)
                {
                    string Guid(string key) => ModelGuid(Ref(key));
                    var copy = new BoltGroupSpec
                    {
                        Positions = b.Positions, Axis = b.Axis, PartToBoltToGuid = Guid(b.PartToBoltToGuid), PartToBeBoltedGuid = Guid(b.PartToBeBoltedGuid),
                        OtherPartGuids = b.OtherPartGuids.Select(Guid).ToList(), BoltSize = b.BoltSize, BoltStandard = b.BoltStandard, Tolerance = b.Tolerance,
                        CutLength = b.CutLength, ExtraLength = b.ExtraLength, Washer1 = b.Washer1, Washer2 = b.Washer2, Washer3 = b.Washer3, Nut1 = b.Nut1, Nut2 = b.Nut2,
                        HolesOnly = b.HolesOnly,
                    };
                    var made = CreateBoltGroup(copy, true);
                    if (made.BoltGroupGuid != null && model.SelectModelObject(new TS.Identifier(new Guid(made.BoltGroupGuid))) is TSM.BoltGroup group)
                    {
                        Made("bolts", b.PartToBoltToGuid, b.Positions.Count + " M" + b.BoltSize, group);
                        var head = 0.0;
                        if (!b.HolesOnly && result.Warnings.Count == 0 && group.GetReportProperty("HEAD_DIAMETER", ref head) && head <= 0) result.Warnings.Add(HollowBolts(b.BoltStandard));
                    }
                    if (made.Write.Errors.Count > 0) throw new InvalidOperationException("Bolts: " + string.Join("; ", made.Write.Errors));
                }
                model.CommitChanges();
                progress.Complete();

                foreach (var k in touched)
                    if (!HasSolid(Ref(k))) throw new InvalidOperationException("Tekla cannot build part " + k + " with this cut (its solid is lost).");

                // The balance must be explained: created plates + what the cuts and fittings changed.
                var after = Balance(model, 20);
                result.BalanceDelta = Core.Checkpoints.Balance.Compare(before, after);
                var plates = 0.0;
                foreach (var p in spec.Plates)
                {
                    var real = WeightOf(parts[p.Key]);
                    plates += real;
                    var made = result.Created.First(c => c.Kind == "plate" && c.Key == p.Key);
                    made.WeightKg = Math.Round(real, 2);
                    // Tekla may weigh the plate net of its cuts and holes: lighter is explained, heavier is not.
                    if (real > p.WeightKg * 1.02 + 0.05 || real < p.WeightKg * 0.5)
                        throw new InvalidOperationException("Plate " + p.Name + " weighs " + Math.Round(real, 2) + " kg instead of " + p.WeightKg + " kg.");
                }
                result.ExplainedWeightKg = Math.Round(plates + touched.Sum(k => WeightOf(Ref(k))) - touchedBefore, 2);
                if (result.BalanceDelta.WeightKg is double real2 && Math.Abs(real2 - result.ExplainedWeightKg.Value) > 0.3)
                    throw new InvalidOperationException("Unexpected weight change: the model changed by " + real2 + " kg, the joint explains " + result.ExplainedWeightKg + " kg.");
                if (result.BalanceDelta.Parts != spec.Plates.Count || result.BalanceDelta.BoltGroups != spec.Bolts.Count || result.BalanceDelta.Welds != spec.Welds.Count)
                    throw new InvalidOperationException("Unexpected balance: " + result.BalanceDelta.Summary + "; planned " + spec.Plates.Count + " part(s), " +
                                                        spec.Bolts.Count + " bolt group(s), " + spec.Welds.Count + " weld(s).");
                write.ModifiedCount = touched.Count;
                Stamp(write, progress);
            }
            catch (Exception ex)
            {
                write.Errors.Add(ErrorText.Flatten(ex));
                result.RolledBack = Undo(model, undo, before, write.Errors, out var left);
                if (left != null) result.BalanceDelta = left;
                write.Outcome = result.RolledBack ? WriteOutcome.NotWritten : WriteOutcome.Unknown;
                if (result.RolledBack)
                {
                    write.Message = "Nothing kept: the joint was taken back and the model's balance is as before.";
                    write.CreatedCount = write.DeletedCount = write.ModifiedCount = 0;
                    write.CreatedGuids.Clear();
                    result.Created.Clear();
                }
            }
            return result;
        });
    }

    public bool DeleteJointCut(string guid)
    {
        var model = GetConnectedModel();
        if (!(TrySelectObjectByGuid(model, guid) is TSM.BooleanPart cut) || !cut.Delete()) return false;
        model.CommitChanges();
        return true;
    }

    /// <summary>Runs the undo steps, then checks the balance is the one from before.</summary>
    private static bool Undo(TSM.Model model, Stack<Action> undo, ModelBalance before, List<string> errors, out BalanceDelta? left)
    {
        left = null;
        try
        {
            while (undo.Count > 0)
            {
                try { undo.Pop()(); }
                catch (Exception ex) when (!ConnectionErrors.IsTeklaConnectionFailure(ex)) { errors.Add("Undo: " + ErrorText.Flatten(ex)); }
            }
            model.CommitChanges();
            left = Core.Checkpoints.Balance.Compare(before, Balance(model, 20));
            if (!left.Changed) return true;
            errors.Add("The model is not back to its state before the call: " + left.Summary + ". Use Ctrl+Z in Tekla or a checkpoint.");
        }
        catch (Exception ex) { errors.Add("Undo stopped: " + ErrorText.Flatten(ex)); }
        return false;
    }

    private static List<TSM.Fitting> EndFittings(TSM.Part part, Point3D end, Point3D other) =>
        Drain(part.GetBooleans()).OfType<TSM.Fitting>().Where(f => f.Plane?.Origin != null &&
            Vec.Distance(ToPoint3D(f.Plane.Origin), end) < Vec.Distance(ToPoint3D(f.Plane.Origin), other)).ToList();

    // ------------------------------------------------------------------ split ----

    /// <summary>A copy of a part (not inserted): same profile, material, class, position, numbering, reference line.</summary>
    private static TSM.Part CloneOf(TSM.Part source)
    {
        TSM.Part copy;
        switch (source)
        {
            case TSM.PolyBeam poly:
                var pb = new TSM.PolyBeam(poly.Type);
                foreach (var p in ContourOf(poly.Contour)) pb.AddContourPoint(p);
                copy = pb;
                break;
            case TSM.ContourPlate plate:
                var cp = new TSM.ContourPlate();
                foreach (var p in ContourOf(plate.Contour)) cp.AddContourPoint(p);
                copy = cp;
                break;
            case TSM.Beam beam:
                copy = new TSM.Beam(beam.Type)
                {
                    StartPoint = new TSG.Point(beam.StartPoint), EndPoint = new TSG.Point(beam.EndPoint),
                    StartPointOffset = beam.StartPointOffset, EndPointOffset = beam.EndPointOffset,
                };
                break;
            default: throw new InvalidOperationException("A " + source.GetType().Name + " cannot be copied.");
        }
        copy.Profile.ProfileString = source.Profile.ProfileString;
        copy.Material.MaterialString = source.Material.MaterialString;
        copy.Name = source.Name;
        copy.Class = source.Class;
        copy.Finish = source.Finish;
        copy.PartNumber = source.PartNumber;
        copy.AssemblyNumber = source.AssemblyNumber;
        copy.CastUnitType = source.CastUnitType;
        copy.PourPhase = source.PourPhase;
        copy.DeformingData = source.DeformingData;
        copy.Position.Plane = source.Position.Plane;
        copy.Position.PlaneOffset = source.Position.PlaneOffset;
        copy.Position.Rotation = source.Position.Rotation;
        copy.Position.RotationOffset = source.Position.RotationOffset;
        copy.Position.Depth = source.Position.Depth;
        copy.Position.DepthOffset = source.Position.DepthOffset;
        return copy;
    }

    private static List<TSM.ContourPoint> ContourOf(TSM.Contour contour) =>
        contour.ContourPoints.Cast<TSM.ContourPoint>().Select(p => new TSM.ContourPoint(new TSG.Point(p.X, p.Y, p.Z), p.Chamfer)).ToList();

    private static List<(Point3D Point, string Chamfer)> ReferenceLine(TSM.Part part)
    {
        if (part is TSM.PolyBeam poly)
            return ContourOf(poly.Contour).Select(p => (ToPoint3D(p), CurveMath.NormalizeChamferType(p.Chamfer?.Type.ToString()))).ToList();
        if (part is TSM.Beam beam)
            return new List<(Point3D, string)> { (ToPoint3D(beam.StartPoint), "none"), (ToPoint3D(beam.EndPoint), "none") };
        throw new ArgumentException(part.Name + " is a " + part.GetType().Name + ": only beams, columns and PolyBeams are split.");
    }

    private static void SetReferenceLine(TSM.Part part, List<(Point3D Point, bool Arc)> line)
    {
        if (part is TSM.PolyBeam poly)
        {
            var contour = new TSM.Contour();
            foreach (var (p, arc) in line)
                contour.AddContourPoint(new TSM.ContourPoint(ToPoint(p), arc ? new TSM.Chamfer(0, 0, TSM.Chamfer.ChamferTypeEnum.CHAMFER_ARC_POINT) : new TSM.Chamfer()));
            poly.Contour = contour;
        }
        else if (part is TSM.Beam beam)
        {
            beam.StartPoint = ToPoint(line.First().Point);
            beam.EndPoint = ToPoint(line.Last().Point);
        }
    }

    public SplitPartResult SplitPart(SplitPartRequest request, bool apply)
    {
        var result = new SplitPartResult();
        var write = result.Write;
        write.Applied = apply;
        write.Backend = BackendName;
        write.PlannedCount = 2;
        var model = GetConnectedModel();
        return InGlobalWorkPlane(model, () =>
        {
            var part = SelectPart(model, request.Guid);
            result.FirstGuid = ModelGuid(part);
            var line = ReferenceLine(part);
            if (part is TSM.Beam b0)
            {
                if (Math.Abs(b0.StartPointOffset.Dy - b0.EndPointOffset.Dy) > 0.01 || Math.Abs(b0.StartPointOffset.Dz - b0.EndPointOffset.Dz) > 0.01)
                    throw new ArgumentException(part.Name + " has different end offsets (Dy/Dz) at its two ends: split it by hand.");
                var radius = 0.0;
                if (b0.GetReportProperty("RADIUS", ref radius) && Math.Abs(radius) > 1)
                    throw new ArgumentException(part.Name + " is a Beam bent by a radius: only straight beams and PolyBeams are split.");
            }
            if (Math.Abs(part.DeformingData.Angle) > 0.01 || Math.Abs(part.DeformingData.Angle2) > 0.01)
                throw new ArgumentException(part.Name + " is twisted (deforming angles): it is not split.");
            var split = CurveSplit.Split(line, request.Point, request.Normal);
            var n = Vec.Unit(request.Normal)!;
            if (Vec.Dot(n, split.Direction) < 0) n = Vec.Scale(n, -1); // from the first piece to the second
            var cos = Vec.Dot(n, split.Direction);
            if (cos < 0.17) throw new ArgumentException("The plane is nearly along the part (" + Math.Round(Math.Acos(cos) * 180 / Math.PI) + "° from square).");
            if (Math.Min(split.FirstLength, split.SecondLength) < Math.Max(50, 2 * request.GapMm))
                throw new ArgumentException("One of the pieces would be only " + Math.Round(Math.Min(split.FirstLength, split.SecondLength)) + " mm long.");
            result.CutPoint = Vec.Round(split.At, 2);
            result.CutAngleDeg = Math.Round(Math.Acos(Math.Min(1, cos)) * 180 / Math.PI, 2);
            result.FirstLengthMm = Math.Round(split.FirstLength, 1);
            result.SecondLengthMm = Math.Round(split.SecondLength, 1);
            result.LengthBeforeMm = Math.Round(split.FirstLength + split.SecondLength, 1);
            result.WeightBeforeKg = Math.Round(WeightOf(part), 2);

            bool Second(Point3D p) => Vec.Dot(Vec.Sub(p, request.Point), n) > 0;
            var solid = ReadFaces(part.GetSolid()) ?? throw new InvalidOperationException("The part's solid could not be read.");
            var volume = solid.Volume();
            var section = solid.Section(request.Point, n);
            if (section.Count == 0) throw new ArgumentException("The plane does not cut the part's solid.");
            var frame = Frame2.Create(request.Point, FitPlanner.InPlaneAxes(n).X, n);
            // Skew cut: each reference line runs on along the original curve until past the plane at every corner of the
            // section, so the end cut only removes steel. Tekla 2026 loses the solid of a curved PolyBeam otherwise.
            var firstLine = split.First;
            var secondLine = split.Second;
            if (cos < 0.99999)
            {
                var run = section[0].Max(p => Math.Abs(Vec.Dot(Vec.Sub(p, split.At), split.Direction))) + request.GapMm / cos + 5;
                run = Math.Min(run, 0.9 * Math.Min(split.FirstLength, split.SecondLength));
                firstLine = CurveSplit.Split(line, Vec.Add(split.At, Vec.Scale(split.Direction, run)), split.Direction).First;
                secondLine = CurveSplit.Split(line, Vec.Sub(split.At, Vec.Scale(split.Direction, run)), split.Direction).Second;
            }
            var area = Math.Abs(PlateMath.Area(section[0].Select(frame.To).ToList())) -
                       section.Skip(1).Where(l => PlateMath.Inside(frame.To(l[0]), section[0].Select(frame.To).ToList()))
                           .Sum(l => Math.Abs(PlateMath.Area(l.Select(frame.To).ToList())));
            var expectedVolume = volume - area * 2 * request.GapMm;
            var density = volume > 0 ? result.WeightBeforeKg / volume : 0;
            result.ExpectedLossKg = Math.Round(area * 2 * request.GapMm * density, 2);

            // Who goes where.
            var fittings = new List<TSM.Fitting>();
            var planes = new List<TSM.CutPlane>();
            var cuts = new List<(TSM.BooleanPart Cut, bool First, bool Second)>();
            foreach (var child in Drain(part.GetBooleans()))
            {
                switch (child)
                {
                    case TSM.Fitting f: if (Second(ToPoint3D(f.Plane.Origin))) fittings.Add(f); break;
                    case TSM.CutPlane c: if (Second(ToPoint3D(c.Plane.Origin))) planes.Add(c); break;
                    case TSM.BooleanPart b when b.OperativePart != null:
                        var body = ReadFaces(b.OperativePart.GetSolid());
                        var sides = (body?.Vertices ?? new List<Point3D>()).Select(Second).ToList();
                        if (sides.Count == 0) result.Warnings.Add("A cut could not be placed on either side: it stays on the first piece. Check it.");
                        else cuts.Add((b, sides.Any(s => !s), sides.Any(s => s)));
                        break;
                    default: result.Warnings.Add("A " + child.GetType().Name + " of the part stays on the first piece. Check it."); break;
                }
            }
            var bolts = new List<TSM.BoltGroup>();
            foreach (var g in Drain(part.GetBolts()).OfType<TSM.BoltGroup>())
            {
                var sides = ReadBolts(g).Select(Second).ToList();
                if (sides.Count > 0 && sides.All(s => s)) bolts.Add(g);
                else if (sides.Any(s => s)) result.Warnings.Add("Bolt group " + ModelGuid(g) + " lies on both sides of the cut: it stays on the first piece.");
            }
            Point3D? Centre(TSM.ModelObject? o)
            {
                var box = o is TSM.Part p ? SolidBox(p, out _) : null;
                return box == null ? null : Vec.Scale(Vec.Add(box.Min, box.Max), 0.5);
            }
            var welds = new List<TSM.BaseWeld>();
            foreach (var w in WeldsOf(part))
            {
                var other = Eq(ModelGuid(w.MainObject), result.FirstGuid) ? w.SecondaryObject : w.MainObject;
                var c = Centre(other);
                if (c != null && Second(c)) welds.Add(w);
            }
            if (fittings.Count + planes.Count > 0) result.MovedToSecond.Add((fittings.Count + planes.Count) + " end cut(s)");
            if (cuts.Any(c => c.Second)) result.MovedToSecond.Add(cuts.Count(c => c.Second) + " opening(s)");
            if (bolts.Count > 0) result.MovedToSecond.Add(bolts.Count + " bolt group(s)");
            if (welds.Count > 0) result.MovedToSecond.Add(welds.Count + " weld(s)");
            if (MapBasic(part) is ModelObjectInfo info) write.Preview.Add(info);
            var progress = new WriteProgress();
            if (!apply) { Stamp(write, progress); return result; }

            var before = Balance(model, 20);
            var undo = new Stack<Action>();
            try
            {
                progress.BeginWrite();
                var second = CloneOf(part);
                SetReferenceLine(second, secondLine);
                if (second is TSM.Beam sb) sb.StartPointOffset = new TSM.Offset { Dx = 0, Dy = sb.EndPointOffset.Dy, Dz = sb.EndPointOffset.Dz };
                if (!second.Insert()) throw new InvalidOperationException("Tekla refused the second piece.");
                undo.Push(() => second.Delete());
                result.SecondGuid = ModelGuid(second);
                write.CreatedCount = 1;
                write.CreatedGuids.Add(result.SecondGuid);

                foreach (var f in fittings)
                {
                    var (o, x, y) = (ToPoint3D(f.Plane.Origin), ToPoint3D(f.Plane.AxisX), ToPoint3D(f.Plane.AxisY));
                    if (!NewFitting(second, o, x, y).Insert()) throw new InvalidOperationException("Tekla refused an end cut on the second piece.");
                    if (!f.Delete()) throw new InvalidOperationException("Tekla refused to remove an end cut from the first piece.");
                    undo.Push(() => NewFitting(part, o, x, y).Insert());
                }
                foreach (var c in planes)
                {
                    TSM.CutPlane Copy(TSM.Part father) => new TSM.CutPlane { Father = father, Plane = c.Plane };
                    if (!Copy(second).Insert() || !c.Delete()) throw new InvalidOperationException("Tekla refused to move a cut plane.");
                    undo.Push(() => Copy(part).Insert());
                }
                foreach (var (cut, onFirst, onSecond) in cuts.Where(c => c.Second))
                {
                    var body = cut.OperativePart;
                    InsertCut(second, CloneOf(body));
                    if (onFirst) continue;
                    if (!cut.Delete()) throw new InvalidOperationException("Tekla refused to remove an opening from the first piece.");
                    undo.Push(() => InsertCut(part, CloneOf(body)));
                }
                var original = CloneOf(part);
                SetReferenceLine(part, firstLine);
                if (part is TSM.Beam fb) fb.EndPointOffset = new TSM.Offset { Dx = 0, Dy = fb.StartPointOffset.Dy, Dz = fb.StartPointOffset.Dz };
                if (!part.Modify()) throw new InvalidOperationException("Tekla refused to shorten the first piece.");
                undo.Push(() =>
                {
                    if (part is TSM.PolyBeam p) p.Contour = ((TSM.PolyBeam)original).Contour;
                    else if (part is TSM.Beam q)
                    {
                        var o = (TSM.Beam)original;
                        q.StartPoint = o.StartPoint; q.EndPoint = o.EndPoint; q.StartPointOffset = o.StartPointOffset; q.EndPointOffset = o.EndPointOffset;
                    }
                    part.Modify();
                });
                foreach (var (piece, sign) in new[] { (part, -1.0), (second, 1.0) })
                {
                    var fitting = NewFitting(piece, Vec.Add(request.Point, Vec.Scale(n, sign * request.GapMm)), frame.X, frame.Y);
                    if (!fitting.Insert()) throw new InvalidOperationException("Tekla refused the cut of a piece.");
                    undo.Push(() => fitting.Delete());
                }
                model.CommitChanges();

                // The pieces must hold the original's volume minus the gap, inside the original's box.
                var v1 = ReadFaces(part.GetSolid())?.Volume() ?? 0;
                var v2 = ReadFaces(second.GetSolid())?.Volume() ?? 0;
                result.FirstWeightKg = Math.Round(WeightOf(part), 2);
                result.SecondWeightKg = Math.Round(WeightOf(second), 2);
                if (Math.Abs(v1 + v2 - expectedVolume) > 0.003 * volume + 2000)
                    throw new InvalidOperationException("The pieces do not add up: " + Math.Round((v1 + v2) * density, 2) + " kg (" + Math.Round(v1 * density, 2) + " + " + Math.Round(v2 * density, 2) + ") instead of " +
                                                        Math.Round(expectedVolume * density, 2) + " kg.");
                double l1 = Length(part), l2 = Length(second);
                if (l1 <= 0 || l2 <= 0 || Math.Abs(l1 + l2 - split.FirstLength - split.SecondLength) > 0.05 * (split.FirstLength + split.SecondLength) + 500)
                    throw new InvalidOperationException("Wrong lengths after the cut: " + Math.Round(l1) + " and " + Math.Round(l2) + " mm.");
                var was = new Box3D(ToPoint3D(solidMin(solid)), ToPoint3D(solidMax(solid)));
                foreach (var piece in new[] { part, second })
                {
                    var box = SolidBox(piece, out _);
                    if (box == null || !Vec.Inside(was, box.Min, 2) || !Vec.Inside(was, box.Max, 2))
                        throw new InvalidOperationException("A piece leaves the original part's volume: the curve was deformed.");
                }

                // Only now the links: bolts, welds.
                foreach (var g in bolts)
                {
                    void Point(TSM.Part from, TSM.Part to)
                    {
                        var old = ModelGuid(from);
                        if (Eq(ModelGuid(g.PartToBoltTo), old)) g.PartToBoltTo = to;
                        if (Eq(ModelGuid(g.PartToBeBolted), old)) g.PartToBeBolted = to;
                        foreach (var o in (g.OtherPartsToBolt ?? new ArrayList()).OfType<TSM.Part>().Where(o => Eq(ModelGuid(o), old)).ToList())
                        {
                            g.RemoveOtherPartToBolt(o);
                            g.AddOtherPartToBolt(to);
                        }
                        if (!g.Modify()) throw new InvalidOperationException("Tekla refused to attach a bolt group to the other piece.");
                    }
                    undo.Push(() => Point(second, part));
                    Point(part, second);
                }
                foreach (var w in welds)
                {
                    var copy = CloneWeld(w, part, second);
                    if (!w.Delete()) throw new InvalidOperationException("Tekla refused to move a weld.");
                    undo.Push(() => CloneWeld(w, part, part).Insert());
                    if (!copy.Insert()) throw new InvalidOperationException("Tekla refused a weld on the second piece.");
                    undo.Push(() => copy.Delete());
                }
                CopyUdas(part, second);
                second.SetUserProperty("MCP_ORIGIN", "mcp:split_part");
                model.CommitChanges();
                progress.Complete();
                write.ModifiedCount = 1;
                result.BalanceDelta = Core.Checkpoints.Balance.Compare(before, Balance(model, 20));
                var explained = result.FirstWeightKg.Value + result.SecondWeightKg.Value - result.WeightBeforeKg;
                if (Math.Abs(explained + result.ExpectedLossKg) > 0.3)
                    result.Warnings.Add("Poids Tekla " + explained.ToString("+0.0;-0.0", System.Globalization.CultureInfo.InvariantCulture) + " kg : Tekla pèse un profilé sur sa longueur hors tout, donc une coupe biaise compte la chute. " +
                                        "La matière réelle est contrôlée sur les volumes : " + Math.Round((v1 + v2 - volume) * density, 2).ToString(System.Globalization.CultureInfo.InvariantCulture) + " kg.");
                if (result.BalanceDelta.Parts != 1 || result.BalanceDelta.BoltGroups != 0 || result.BalanceDelta.Welds != 0 ||
                    (result.BalanceDelta.WeightKg is double dw && Math.Abs(dw - explained) > 0.3))
                    throw new InvalidOperationException("Unexpected balance: " + result.BalanceDelta.Summary + " (weight explained by the cut: " + Math.Round(explained, 2) + " kg).");
                Stamp(write, progress);
            }
            catch (Exception ex)
            {
                write.Errors.Add(ErrorText.Flatten(ex));
                result.RolledBack = Undo(model, undo, before, write.Errors, out var left);
                result.BalanceDelta = left ?? result.BalanceDelta;
                write.Outcome = result.RolledBack ? WriteOutcome.NotWritten : WriteOutcome.Unknown;
                if (result.RolledBack)
                {
                    write.Message = "Nothing kept: the part is as before.";
                    write.CreatedCount = write.ModifiedCount = 0;
                    write.CreatedGuids.Clear();
                    result.SecondGuid = null;
                }
            }
            return result;
        });

        static double Length(TSM.Part p)
        {
            var l = 0.0;
            p.GetReportProperty("LENGTH", ref l);
            return l;
        }
        static TSG.Point solidMin(FaceSolid s) => new TSG.Point(s.Vertices.Min(v => v.X), s.Vertices.Min(v => v.Y), s.Vertices.Min(v => v.Z));
        static TSG.Point solidMax(FaceSolid s) => new TSG.Point(s.Vertices.Max(v => v.X), s.Vertices.Max(v => v.Y), s.Vertices.Max(v => v.Z));
    }

    /// <summary>The same weld with one of its parts replaced (not inserted).</summary>
    private static TSM.Weld CloneWeld(TSM.BaseWeld w, TSM.Part from, TSM.Part to)
    {
        TSM.ModelObject Swap(TSM.ModelObject o) => Eq(ModelGuid(o), ModelGuid(from)) ? to : o;
        var copy = new TSM.Weld
        {
            MainObject = Swap(w.MainObject), SecondaryObject = Swap(w.SecondaryObject), ShopWeld = w.ShopWeld, AroundWeld = w.AroundWeld,
            ConnectAssemblies = w.ConnectAssemblies, SizeAbove = w.SizeAbove, SizeBelow = w.SizeBelow, TypeAbove = w.TypeAbove, TypeBelow = w.TypeBelow,
            AngleAbove = w.AngleAbove, AngleBelow = w.AngleBelow, LengthAbove = w.LengthAbove, LengthBelow = w.LengthBelow, PitchAbove = w.PitchAbove,
            PitchBelow = w.PitchBelow, ContourAbove = w.ContourAbove, ContourBelow = w.ContourBelow, FinishAbove = w.FinishAbove, FinishBelow = w.FinishBelow,
            ReferenceText = w.ReferenceText,
        };
        if (w is TSM.Weld plain)
        {
            copy.Position = plain.Position;
            copy.Direction = plain.Direction;
        }
        return copy;
    }

    private static void CopyUdas(TSM.Part from, TSM.Part to)
    {
        var values = new Hashtable();
        if (!from.GetAllUserProperties(ref values)) return;
        foreach (DictionaryEntry e in values)
        {
            var name = e.Key.ToString();
            if (e.Value is int i) to.SetUserProperty(name, i);
            else if (e.Value is double d) to.SetUserProperty(name, d);
            else if (e.Value is string s) to.SetUserProperty(name, s);
        }
    }

    // ------------------------------------------------------------------ joint copy ----

    private static JointMember? MemberOf(TSM.Part part)
    {
        if (!(part is TSM.Beam) && !(part is TSM.PolyBeam)) return null;
        var line = (part.GetReferenceLine(false) ?? new ArrayList()).OfType<TSG.Point>().Select(ToPoint3D).ToList();
        var centre = (part.GetCenterLine(false) ?? new ArrayList()).OfType<TSG.Point>().Select(ToPoint3D).ToList();
        if (centre.Count >= 2) line = centre;
        if (line.Count < 2) return null;
        var type = "";
        part.GetReportProperty("PROFILE_TYPE", ref type);
        var cs = part.GetCoordinateSystem();
        var flange = 0.0;
        try { part.GetReportProperty("PROFILE.WIDTH", ref flange); } catch { flange = 0; } // TODO(windows): b of the section; 0 = not read
        return new JointMember
        {
            FlangeWidthMm = flange > 0 ? Math.Round(flange, 1) : 0,
            Guid = ModelGuid(part), Name = part.Name ?? "", Profile = part.Profile.ProfileString, ProfileType = type ?? "",
            Start = line.First(), End = line.Last(), Up = Vec.Unit(ToPoint3D(cs.AxisY)) ?? new Point3D(0, 0, 1), Curved = line.Count > 2,
        };
    }

    public IReadOnlyList<JointMember> FindMembers(string profile)
    {
        var model = GetConnectedModel();
        return InGlobalWorkPlane(model, () => EnumerateParts(model).OfType<TSM.Part>()
            .Where(p => (p is TSM.Beam || p is TSM.PolyBeam) && Eq(p.Profile?.ProfileString ?? "", profile))
            .Select(MemberOf).Where(m => m != null).Select(m => m!).ToList());
    }

    public IReadOnlyList<string> LinkedParts(string guid)
    {
        var model = GetConnectedModel();
        return InGlobalWorkPlane(model, () => LinksOf(SelectPart(model, guid)).Select(ModelGuid).Distinct().ToList());
    }

    private static IEnumerable<TSM.Part> PartsOf(TSM.BoltGroup g) =>
        new[] { g.PartToBoltTo, g.PartToBeBolted }.Concat((g.OtherPartsToBolt ?? new ArrayList()).OfType<TSM.Part>()).Where(p => p != null);

    private static List<TSM.Part> LinksOf(TSM.Part part)
    {
        var self = ModelGuid(part);
        return Drain(part.GetBolts()).OfType<TSM.BoltGroup>().SelectMany(PartsOf)
            .Concat(WeldsOf(part).SelectMany(w => new[] { w.MainObject, w.SecondaryObject }).OfType<TSM.Part>())
            .Where(p => !Eq(ModelGuid(p), self)).ToList();
    }

    /// <summary>
    /// A plate of a joint: a contour plate, or a flat bar modelled as a beam (profile PL10*200 — the usual way to
    /// model a gusset). Without the second case a gusset drawn as a flat bar made the whole joint invisible
    /// (live trial 2026-12-25: purlin cleat read as "no joint").
    /// </summary>
    private static bool IsPlateLike(TSM.Part part)
    {
        if (part is TSM.ContourPlate) return true;
        if (!(part is TSM.Beam)) return false;
        try
        {
            // TODO(windows): PROFILE_TYPE "B" = plate profile; the name test covers environments where it differs.
            var type = "";
            part.GetReportProperty("PROFILE_TYPE", ref type);
            if (string.Equals(type, "B", StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch { /* fall through to the name */ }
        return System.Text.RegularExpressions.Regex.IsMatch(part.Profile?.ProfileString ?? "", @"^(PL|PLT|FL|FLT|FPL)\s*\d", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    public JointSource ReadJoint(string partA, string partB, IReadOnlyList<string> extraParts)
    {
        var model = GetConnectedModel();
        return InGlobalWorkPlane(model, () =>
        {
            var a = SelectPart(model, partA);
            var b = SelectPart(model, partB);
            var result = new JointSource
            {
                A = MemberOf(a) ?? throw new ArgumentException(a.Name + " is not a beam."),
                B = MemberOf(b) ?? throw new ArgumentException(b.Name + " is not a beam."),
            };
            string ga = ModelGuid(a), gb = ModelGuid(b);
            // Plates joining A to B: reached from A and from B through welds and bolts between plates.
            var plates = new Dictionary<string, TSM.Part>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> Reach(TSM.Part from, string stop)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var queue = new Queue<TSM.Part>();
                queue.Enqueue(from);
                while (queue.Count > 0 && seen.Count < 300)
                    foreach (var next in LinksOf(queue.Dequeue()).Where(IsPlateLike))
                    {
                        var g = ModelGuid(next);
                        if (Eq(g, ga) || Eq(g, gb) || !seen.Add(g)) continue;
                        plates[g] = next;
                        queue.Enqueue(next);
                    }
                return seen;
            }
            var both = Reach(a, gb);
            both.IntersectWith(Reach(b, ga));
            foreach (var extra in extraParts)
            {
                var plate = SelectPart(model, extra);
                if (!IsPlateLike(plate)) throw new ArgumentException("Extra part " + extra + " is not a plate: only plates are copied.");
                both.Add(ModelGuid(plate));
                plates[ModelGuid(plate)] = plate;
            }
            var known = new HashSet<string>(both, StringComparer.OrdinalIgnoreCase) { ga, gb };
            var spec = result.Joint;
            foreach (var g in both)
            {
                var plate = plates[g];
                if (!(plate is TSM.ContourPlate))
                    result.Warnings.Add("Le plat " + plate.Name + " est un fer plat (" + plate.Profile.ProfileString + ", modélisé en poutre) : lu comme un plat ; une recopie le recrée en plat par contour.");
                var solid = ReadFaces(plate.GetSolid()) ?? throw new InvalidOperationException("No solid for " + plate.Name + ".");
                var big = solid.Faces.OrderByDescending(f => f.Loops.Max(l => SolidMath.LoopArea(l, f.Normal))).First();
                var n = big.Normal;
                var d = solid.Vertices.Select(v => Vec.Dot(v, n)).ToList();
                double thickness = d.Max() - d.Min(), level = (d.Max() + d.Min()) / 2;
                var outer = big.Loops.OrderByDescending(l => SolidMath.LoopArea(l, n)).First();
                var frame = Frame2.Create(outer[0], Vec.Sub(outer[1], outer[0]), n);
                var contour = PlateMath.Simplify(outer.Select(frame.To).ToList(), 0.05);
                spec.Plates.Add(new JointPlate
                {
                    Key = g, Name = plate.Name, Class = plate.Class, Material = plate.Material.MaterialString, ThicknessMm = Math.Round(thickness, 2),
                    Contour = contour.Select(p => frame.From(p, level - Vec.Dot(outer[0], n))).ToList(), WeightKg = Math.Round(PlateMath.WeightKg(contour, thickness), 2),
                });
                foreach (var hole in big.Loops.Where(l => l != outer && l.Count < 9))
                    spec.Cuts.Add(new JointCut { Target = g, ThicknessMm = thickness + 10, Contour = hole.Select(p => Vec.Add(p, Vec.Scale(n, level - Vec.Dot(p, n)))).ToList() });
            }
            var all = both.Select(g => (TSM.Part)plates[g]).Concat(new[] { a, b }).ToList();
            foreach (var w in all.SelectMany(WeldsOf).GroupBy(w => w.Identifier.ID).Select(g => g.First()))
            {
                string main = ModelGuid(w.MainObject), second = ModelGuid(w.SecondaryObject);
                if (!known.Contains(main) || !known.Contains(second)) continue;
                spec.Welds.Add(new JointWeld { Main = main, Secondary = second, SizeAbove = w.SizeAbove, SizeBelow = w.SizeBelow, Around = w.AroundWeld });
                if (!w.ShopWeld) result.Warnings.Add("Une soudure de l'assemblage modèle est une soudure chantier : elle est recopiée en soudure atelier.");
            }
            foreach (var g in all.SelectMany(p => Drain(p.GetBolts()).OfType<TSM.BoltGroup>()).GroupBy(g => g.Identifier.ID).Select(g => g.First()))
            {
                var guids = PartsOf(g).Select(ModelGuid).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (!guids.All(known.Contains)) continue;
                var cs = g.GetCoordinateSystem();
                spec.Bolts.Add(new BoltGroupSpec
                {
                    Positions = ReadBolts(g), Axis = Vec.Unit(Vec.Cross(ToPoint3D(cs.AxisX), ToPoint3D(cs.AxisY)))!,
                    PartToBoltToGuid = ModelGuid(g.PartToBoltTo), PartToBeBoltedGuid = ModelGuid(g.PartToBeBolted),
                    OtherPartGuids = (g.OtherPartsToBolt ?? new ArrayList()).OfType<TSM.Part>().Select(ModelGuid).ToList(),
                    BoltSize = g.BoltSize, BoltStandard = g.BoltStandard, Tolerance = g.Tolerance, CutLength = g.CutLength, ExtraLength = g.ExtraLength,
                    Washer1 = g.Washer1, Washer2 = g.Washer2, Washer3 = g.Washer3, Nut1 = g.Nut1, Nut2 = g.Nut2, HolesOnly = !g.Bolt,
                });
            }
            if (spec.Bolts.Count == 0 && spec.Welds.Count == 0) throw new ArgumentException("No joint found between " + a.Name + " and " + b.Name + ": no plate, bolt or weld links them.");

            // End cuts of A and B at the joint.
            var points = spec.Plates.SelectMany(p => p.Contour).Concat(spec.Bolts.SelectMany(x => x.Positions)).ToList();
            var node = Vec.Scale(points.Aggregate(new Point3D(), Vec.Add), 1.0 / Math.Max(1, points.Count));
            foreach (var (part, member) in new[] { (a, result.A), (b, result.B) })
            {
                var atEnd = Vec.Distance(member.End, node) < Vec.Distance(member.Start, node);
                Point3D end = atEnd ? member.End : member.Start, other = atEnd ? member.Start : member.End;
                if (points.Count > 0 && Vec.Distance(end, node) > 1000) continue;
                var first = true;
                foreach (var f in EndFittings(part, end, other))
                {
                    spec.Fits.Add(new FitPartEndSpec
                    {
                        PartGuid = member.Guid, EndPoint = end, OtherEndPoint = other, ReplaceEndFittings = first,
                        Plane = new FittingSpec { Origin = ToPoint3D(f.Plane.Origin), AxisX = ToPoint3D(f.Plane.AxisX), AxisY = ToPoint3D(f.Plane.AxisY) },
                    });
                    first = false;
                }
                var cuts = Drain(part.GetBooleans()).OfType<TSM.BooleanPart>().Count(c => c.OperativePart != null &&
                    SolidBox(c.OperativePart, out _) is Box3D box && FitPlanner.DistanceToBox(end, box) < 300);
                if (cuts > 0) result.Warnings.Add(cuts + " grugeage(s) de " + part.Name + " près de l'assemblage ne sont pas recopiés.");
            }
            return result;
        });
    }
}
