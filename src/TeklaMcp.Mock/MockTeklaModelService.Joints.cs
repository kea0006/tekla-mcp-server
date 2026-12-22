using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core;
using TeklaMcp.Core.Joints;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Structure;

namespace TeklaMcp.Mock;

/// <summary>Lot 7, joint tools: mock fittings move the part's end onto the plane; local clash check on mock boxes.</summary>
public sealed partial class MockTeklaModelService
{
    private readonly List<(string Guid, string PartGuid, FittingSpec Plane)> _jointFittings = new List<(string, string, FittingSpec)>();

    private ClashPart MockClashPart(ModelObjectInfo o)
    {
        var box = MockPartBox(o);
        return new ClashPart
        {
            Guid = o.Guid, Name = o.Name, Profile = o.Profile, Material = o.Material, Class = o.Class, Box = box,
            Hits = (origin, dir, max) => ClearanceRunner.BoxHits(box, origin, dir, max),
        };
    }

    public ClashResult CheckLocalClashes(LocalClashRequest request)
    {
        request = request ?? new LocalClashRequest();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var wanted = new HashSet<string>(request.Guids ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        var parts = MockParts().ToList();
        var a = parts.Where(o => wanted.Contains(o.Guid)).Select(MockClashPart).ToList();
        var b = parts.Where(o => !wanted.Contains(o.Guid)).Select(MockClashPart).ToList();
        var result = ClashRunner.Run(a, b, new ClashRequest
        {
            ToleranceMm = request.ToleranceMm, IncludeLinked = request.IncludeLinked, MaxPairs = 500, MaxSeconds = 20,
        }, (x, y) => MockLink(x.Guid, y.Guid));
        foreach (var missing in wanted.Where(g => a.All(p => !Eq(p.Guid, g))))
            result.Warnings.Add("Part " + missing + " not found: not checked.");
        result.Backend = BackendName;
        result.Source = "mock-box";
        result.Warnings.Add("Mock: parts are boxes around their axis, so the check is approximate.");
        result.ElapsedSeconds = Math.Round(clock.Elapsed.TotalSeconds, 2);
        return result;
    }

    public WriteResult FitPartEnd(FitPartEndSpec spec, bool apply)
    {
        spec = spec ?? new FitPartEndSpec();
        var result = new WriteResult { Operation = "fit_to_part", Applied = apply, Backend = BackendName, PlannedCount = 1 };
        var obj = _objects.FirstOrDefault(o => Eq(o.Guid, spec.PartGuid));
        if (obj == null || StartOf(obj) == null || EndOf(obj) == null)
            throw new ArgumentException("Part " + spec.PartGuid + " not found, or it has no start/end points.");
        result.Preview.Add(CloneObject(obj));
        var start = StartOf(obj)!;
        var end = EndOf(obj)!;
        var atEnd = Vec.Distance(end, spec.EndPoint) <= Vec.Distance(start, spec.EndPoint);
        var replaced = _jointFittings.Count(f => Eq(f.PartGuid, obj.Guid) &&
                                            (Vec.Distance(f.Plane.Origin, atEnd ? end : start) < Vec.Distance(f.Plane.Origin, atEnd ? start : end)));
        result.Message = spec.ReplaceEndFittings && replaced > 0
            ? replaced + " existing fitting(s) at this end " + (apply ? "replaced." : "would be replaced.")
            : null;
        if (!apply) return result;

        var normal = Vec.Unit(Vec.Cross(spec.Plane.AxisX, spec.Plane.AxisY))
                     ?? throw new ArgumentException("The fitting plane axes are parallel.");
        var from = atEnd ? start : end;
        var dir = Vec.Sub(atEnd ? end : start, from);
        var dn = Vec.Dot(normal, dir);
        if (Math.Abs(dn) < 1e-9) throw new ArgumentException("The fitting plane is parallel to the part's axis.");
        var k = Vec.Dot(normal, Vec.Sub(spec.Plane.Origin, from)) / dn;
        var moved = Vec.Add(from, Vec.Scale(dir, k));
        if (spec.ReplaceEndFittings)
        {
            var before = _jointFittings.Count;
            _jointFittings.RemoveAll(f => Eq(f.PartGuid, obj.Guid) &&
                                     Vec.Distance(f.Plane.Origin, atEnd ? end : start) < Vec.Distance(f.Plane.Origin, atEnd ? start : end));
            result.DeletedCount = before - _jointFittings.Count;
        }
        if (atEnd) { obj.EndX = moved.X; obj.EndY = moved.Y; obj.EndZ = moved.Z; }
        else { obj.StartX = moved.X; obj.StartY = moved.Y; obj.StartZ = moved.Z; }
        obj.LengthMm = Vec.Distance(StartOf(obj)!, EndOf(obj)!);
        var box = MockPartBox(obj);
        obj.MinX = box.Min.X; obj.MinY = box.Min.Y; obj.MinZ = box.Min.Z;
        obj.MaxX = box.Max.X; obj.MaxY = box.Max.Y; obj.MaxZ = box.Max.Z;
        var guid = Guid.NewGuid().ToString();
        _jointFittings.Add((guid, obj.Guid, spec.Plane));
        result.CreatedCount = 1;
        result.ModifiedCount = 1;
        result.CreatedGuids.Add(guid);
        return result;
    }

    // ------------------------------------------------------------------ joints ----

    private readonly Dictionary<string, HashSet<string>> _jointLinks = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _jointCuts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private void Link(string a, string b)
    {
        foreach (var (x, y) in new[] { (a, b), (b, a) })
        {
            if (!_jointLinks.TryGetValue(x, out var set)) _jointLinks[x] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.Add(y);
        }
    }

    public JointApplyResult ApplyJoint(JointSpec spec, bool apply)
    {
        var result = new JointApplyResult();
        var write = result.Write;
        write.Operation = spec.Origin.Replace("mcp:", "");
        write.Applied = apply;
        write.Backend = BackendName;
        write.PlannedCount = spec.Plates.Count + spec.Fits.Count + spec.Cuts.Count + spec.Welds.Count + spec.Bolts.Count;
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in spec.Plates) keys[p.Key] = Guid.NewGuid().ToString();
        string Ref(string k) => keys.TryGetValue(k, out var g) ? g : _objects.Any(o => Eq(o.Guid, k)) ? k : throw new ArgumentException("Part '" + k + "' not found.");
        foreach (var k in spec.Fits.Select(f => f.PartGuid).Concat(spec.Cuts.Select(c => c.Target)).Concat(spec.Welds.SelectMany(w => new[] { w.Main, w.Secondary }))
                     .Concat(spec.Bolts.SelectMany(b => new[] { b.PartToBoltToGuid, b.PartToBeBoltedGuid }.Concat(b.OtherPartGuids)))) Ref(k);
        if (!apply) return result;
        void Made(string kind, string key, string name, string guid, double? kg = null)
        {
            result.Created.Add(new JointCreated { Kind = kind, Key = key, Name = name, Guid = guid, WeightKg = kg });
            write.CreatedGuids.Add(guid);
            write.CreatedCount++;
        }
        foreach (var p in spec.Plates)
        {
            _objects.Add(new ModelObjectInfo
            {
                Guid = keys[p.Key], Type = "ContourPlate", Name = p.Name, Class = p.Class, Material = p.Material, Profile = "PL" + p.ThicknessMm, WeightKg = p.WeightKg,
                MinX = p.Contour.Min(c => c.X), MinY = p.Contour.Min(c => c.Y), MinZ = p.Contour.Min(c => c.Z),
                MaxX = p.Contour.Max(c => c.X), MaxY = p.Contour.Max(c => c.Y), MaxZ = p.Contour.Max(c => c.Z),
            });
            Made("plate", p.Key, p.Name, keys[p.Key], p.WeightKg);
        }
        foreach (var f in spec.Fits) Made("fitting", f.PartGuid, "", FitPartEnd(f, true).CreatedGuids[0]);
        foreach (var c in spec.Cuts)
        {
            var guid = Guid.NewGuid().ToString();
            _jointCuts.Add(guid);
            Made("cut", c.Target, "", guid);
        }
        foreach (var w in spec.Welds)
        {
            Link(Ref(w.Main), Ref(w.Secondary));
            Made("weld", w.Secondary, "a" + w.SizeAbove, Guid.NewGuid().ToString());
        }
        foreach (var b in spec.Bolts)
        {
            var guids = new[] { b.PartToBoltToGuid, b.PartToBeBoltedGuid }.Concat(b.OtherPartGuids).Select(Ref).ToList();
            foreach (var other in guids.Skip(1)) Link(guids[0], other);
            Made("bolts", b.PartToBoltToGuid, b.Positions.Count + " M" + b.BoltSize, Guid.NewGuid().ToString());
        }
        var kgTotal = Math.Round(spec.Plates.Sum(p => p.WeightKg), 2);
        result.ExplainedWeightKg = kgTotal;
        result.BalanceDelta = new BalanceDelta
        {
            Parts = spec.Plates.Count, BoltGroups = spec.Bolts.Count, Welds = spec.Welds.Count, WeightKg = kgTotal, Changed = true, Summary = "mock",
        };
        return result;
    }

    public bool DeleteJointCut(string guid) => _jointCuts.Remove(guid);

    public SplitPartResult SplitPart(SplitPartRequest request, bool apply)
    {
        var obj = _objects.FirstOrDefault(o => Eq(o.Guid, request.Guid)) ?? throw new ArgumentException("Part '" + request.Guid + "' not found.");
        var start = StartOf(obj);
        var end = EndOf(obj);
        if (start == null || end == null) throw new ArgumentException("Mock: only straight members are split.");
        var split = CurveSplit.Split(new List<(Point3D, string)> { (start, "none"), (end, "none") }, request.Point, request.Normal);
        var weight = obj.WeightKg ?? 0;
        var total = split.FirstLength + split.SecondLength;
        var result = new SplitPartResult
        {
            FirstGuid = obj.Guid, CutPoint = split.At, LengthBeforeMm = total, FirstLengthMm = split.FirstLength, SecondLengthMm = split.SecondLength,
            WeightBeforeKg = weight, ExpectedLossKg = weight * 2 * request.GapMm / total,
        };
        result.Write.Applied = apply;
        result.Write.Backend = BackendName;
        result.Write.PlannedCount = 2;
        if (!apply) return result;
        var a = Vec.Sub(split.At, Vec.Scale(split.Direction, request.GapMm));
        var b = Vec.Add(split.At, Vec.Scale(split.Direction, request.GapMm));
        var second = CloneObject(obj);
        second.Guid = Guid.NewGuid().ToString();
        obj.EndX = a.X; obj.EndY = a.Y; obj.EndZ = a.Z;
        second.StartX = b.X; second.StartY = b.Y; second.StartZ = b.Z;
        foreach (var o in new[] { obj, second })
        {
            o.LengthMm = Vec.Distance(StartOf(o)!, EndOf(o)!);
            o.WeightKg = weight * o.LengthMm / total;
        }
        _objects.Add(second);
        result.SecondGuid = second.Guid;
        result.FirstWeightKg = obj.WeightKg;
        result.SecondWeightKg = second.WeightKg;
        result.Write.CreatedCount = 1;
        result.Write.ModifiedCount = 1;
        result.Write.CreatedGuids.Add(second.Guid);
        return result;
    }

    private JointMember? MockMember(ModelObjectInfo o)
    {
        var s = StartOf(o);
        var e = EndOf(o);
        if (s == null || e == null || !PartTypeNames.Contains(o.Type)) return null;
        var axis = Vec.Unit(Vec.Sub(e, s));
        if (axis == null) return null;
        return new JointMember
        {
            Guid = o.Guid, Name = o.Name, Profile = o.Profile, ProfileType = "I", Start = s, End = e,
            Up = Math.Abs(axis.Z) > 0.9 ? new Point3D(1, 0, 0) : new Point3D(0, 0, 1),
        };
    }

    public JointSource ReadJoint(string partA, string partB, IReadOnlyList<string> extraParts) =>
        throw new ArgumentException("Mock: no joint is modelled between " + partA + " and " + partB + ".");

    public IReadOnlyList<JointMember> FindMembers(string profile) =>
        _objects.Where(o => Eq(o.Profile, profile)).Select(MockMember).Where(m => m != null).Select(m => m!).ToList();

    public IReadOnlyList<string> LinkedParts(string guid) =>
        _jointLinks.TryGetValue(guid, out var set) ? set.ToList() : new List<string>();

    public string? BeginJointView(Box3D box, string label) => "Mock : pas de vue Tekla, showProgress est ignoré.";
    public void ColorJointView(IReadOnlyList<string> guids, string role) { }
    public IReadOnlyList<string> EndJointView(double holdSeconds) => new List<string>();
}
