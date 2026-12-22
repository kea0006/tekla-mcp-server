using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core;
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
}
