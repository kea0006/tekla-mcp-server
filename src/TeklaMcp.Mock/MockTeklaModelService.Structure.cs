using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core;
using TeklaMcp.Core.Ifc;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Rendering;
using TeklaMcp.Core.Structure;

namespace TeklaMcp.Mock;

/// <summary>
/// Mock half of the fork lot 3/4 tools. Parts are boxes around their axis (±100 mm), bolt groups
/// are the 16 base-plate bolts (one part each) plus four column-head groups (column + beam), and
/// the column heads carry one fitting each — enough to exercise every rule of the shift planner.
/// </summary>
public sealed partial class MockTeklaModelService
{
    private sealed class MockBoltGroup
    {
        public string Guid = "";
        public List<string> Parts = new List<string>();
        public List<Point3D> Positions = new List<Point3D>();
    }

    private List<MockBoltGroup>? _boltGroups;
    private List<ShiftChild>? _fittings;
    private Point3D _archStart = new Point3D(0, 3000, 4000);
    private Point3D _archApex = new Point3D(3000, 3000, 5000);
    private Point3D _archEnd = new Point3D(6000, 3000, 4000);

    private readonly ReferenceJobStore _referenceJobs = new ReferenceJobStore();
    private readonly List<ReferenceModelInfo> _referenceModels = new List<ReferenceModelInfo>
    {
        new ReferenceModelInfo
        {
            Id = 900, Guid = "rrrrrrrr-0000-0000-0000-000000000900", Title = "Mock KMD IFC",
            Filename = "mock-kmd.ifc", Position = new Point3D(0, 0, 0), RotationDeg = 0, Scale = 1, Visibility = "VISIBLE",
        },
    };

    private IEnumerable<ModelObjectInfo> MockParts() => _objects.Where(o => PartTypeNames.Contains(o.Type));

    private static Point3D? StartOf(ModelObjectInfo o) =>
        o.StartX.HasValue ? new Point3D(o.StartX.Value, o.StartY ?? 0, o.StartZ ?? 0) : null;

    private static Point3D? EndOf(ModelObjectInfo o) =>
        o.EndX.HasValue ? new Point3D(o.EndX.Value, o.EndY ?? 0, o.EndZ ?? 0) : null;

    /// <summary>A believable box: the axis grown by 100 mm (half a profile), else the stored box.</summary>
    private Box3D MockPartBox(ModelObjectInfo o)
    {
        if (o.Type == "PolyBeam" && o.Profile == ArchProfile)
        {
            var pts = CurrentArchPolyline(16);
            return new Box3D(
                new Point3D(pts.Min(p => p.X) - ArchDiameter / 2, pts.Min(p => p.Y) - ArchDiameter / 2, pts.Min(p => p.Z) - ArchDiameter / 2),
                new Point3D(pts.Max(p => p.X) + ArchDiameter / 2, pts.Max(p => p.Y) + ArchDiameter / 2, pts.Max(p => p.Z) + ArchDiameter / 2));
        }
        var s = StartOf(o);
        var e = EndOf(o);
        if (s != null && e != null)
            return new Box3D(
                new Point3D(Math.Min(s.X, e.X) - 100, Math.Min(s.Y, e.Y) - 100, Math.Min(s.Z, e.Z) - 100),
                new Point3D(Math.Max(s.X, e.X) + 100, Math.Max(s.Y, e.Y) + 100, Math.Max(s.Z, e.Z) + 100));
        return new Box3D(new Point3D(o.MinX ?? 0, o.MinY ?? 0, o.MinZ ?? 0), new Point3D(o.MaxX ?? 0, o.MaxY ?? 0, o.MaxZ ?? 0));
    }

    private List<Point3D> CurrentArchPolyline(int pieces)
    {
        var center = Core.Geometry.CurveMath.Circumcenter(_archStart, _archApex, _archEnd)!;
        var r = Vec.Distance(_archStart, center);
        var a0 = Math.Atan2(_archStart.Z - center.Z, _archStart.X - center.X);
        var a1 = Math.Atan2(_archEnd.Z - center.Z, _archEnd.X - center.X);
        var list = new List<Point3D>();
        for (var i = 0; i <= pieces; i++)
        {
            var a = a0 + (a1 - a0) * i / pieces;
            list.Add(new Point3D(center.X + r * Math.Cos(a), _archStart.Y, center.Z + r * Math.Sin(a)));
        }
        return list;
    }

    private static ModelObjectInfo CloneObject(ModelObjectInfo o) => new ModelObjectInfo
    {
        Guid = o.Guid, Id = o.Id, Type = o.Type, Name = o.Name, Class = o.Class, Profile = o.Profile, Material = o.Material,
        LengthMm = o.LengthMm, WeightKg = o.WeightKg, AssemblyPos = o.AssemblyPos,
        CenterX = o.CenterX, CenterY = o.CenterY, CenterZ = o.CenterZ,
        StartX = o.StartX, StartY = o.StartY, StartZ = o.StartZ, EndX = o.EndX, EndY = o.EndY, EndZ = o.EndZ,
        MinX = o.MinX, MinY = o.MinY, MinZ = o.MinZ, MaxX = o.MaxX, MaxY = o.MaxY, MaxZ = o.MaxZ,
    };

    private static bool InFilter(PartFilter filter, ModelObjectInfo o) =>
        filter.IsEmpty || filter.Families.Any(f => CaptureSetup.Matches(f, o.Name, o.Class));

    // ------------------------------------------------------------------ section ----

    public SectionScan SectionByPlane(SectionRequest request)
    {
        request = request ?? new SectionRequest();
        if (!PlaneFrame.TryCreate(request.Point, request.Normal, out var frame, out var error))
            throw new ArgumentException(error);
        var scan = new SectionScan { Backend = BackendName, Source = "mock-box" };
        foreach (var part in MockParts().Where(o => InFilter(request.Filter, o)))
        {
            if (scan.ScannedParts >= request.MaxParts)
            {
                scan.Truncated = true;
                break;
            }
            scan.ScannedParts++;
            var loop = SectionMath.CutBox(frame, MockPartBox(part));
            if (loop == null) continue;
            scan.Pieces.Add(new SectionPiece
            {
                Guid = part.Guid, Name = part.Name, Profile = part.Profile, Class = part.Class,
                Loops = new List<SectionLoop> { loop },
            });
        }
        scan.Warnings.Add("Mock: each part is cut as a box around its axis, not as its real profile.");
        return scan;
    }

    // ------------------------------------------------------------------ shift ----

    private List<MockBoltGroup> BoltGroups()
    {
        if (_boltGroups != null) return _boltGroups;
        _boltGroups = new List<MockBoltGroup>();
        var plates = _objects.Where(o => o.Name == "BASE PLATE").ToList();
        foreach (var bolt in _objects.Where(o => o.Type == "Bolt"))
        {
            var p = new Point3D(bolt.CenterX ?? 0, bolt.CenterY ?? 0, bolt.CenterZ ?? 0);
            var plate = plates.OrderBy(pl => Math.Abs((pl.CenterX ?? 0) - p.X) + Math.Abs((pl.CenterY ?? 0) - p.Y)).FirstOrDefault();
            _boltGroups.Add(new MockBoltGroup
            {
                Guid = bolt.Guid,
                Parts = plate != null ? new List<string> { plate.Guid } : new List<string>(),
                Positions = new List<Point3D> { p },
            });
        }
        var columns = _objects.Where(o => o.Name == "COLUMN").ToList();
        var beams = _objects.Where(o => o.Name == "BEAM" && o.Profile == "IPE400").ToList();
        _fittings = new List<ShiftChild>();
        for (var i = 0; i < columns.Count; i++)
        {
            var c = columns[i];
            var top = EndOf(c)!;
            var beam = beams.FirstOrDefault(b => StartOf(b) is Point3D s && Math.Abs(s.X - top.X) < 1 && Math.Abs(s.Y - top.Y) < 1)
                       ?? beams.FirstOrDefault(b => EndOf(b) is Point3D e && Math.Abs(e.X - top.X) < 1 && Math.Abs(e.Y - top.Y) < 1);
            _boltGroups.Add(new MockBoltGroup
            {
                Guid = "bbbbbbbb-0000-0000-0000-00000000000" + (i + 1),
                Parts = beam != null ? new List<string> { c.Guid, beam.Guid } : new List<string> { c.Guid },
                Positions = new List<Point3D>
                {
                    new Point3D(top.X - 50, top.Y, top.Z - 60),
                    new Point3D(top.X + 50, top.Y, top.Z - 60),
                },
            });
            _fittings.Add(new ShiftChild
            {
                Guid = "ffffffff-0000-0000-0000-00000000000" + (i + 1), FatherGuid = c.Guid, Kind = "Fitting",
                Position = new Point3D(top.X, top.Y, top.Z),
            });
        }
        return _boltGroups;
    }

    private ShiftScene BuildShiftScene()
    {
        var scene = new ShiftScene();
        foreach (var o in MockParts())
            scene.Parts.Add(new ShiftPart
            {
                Guid = o.Guid, Name = o.Name, Class = o.Class, Type = o.Type,
                Start = StartOf(o), End = EndOf(o), Box = MockPartBox(o), WeightKg = o.WeightKg ?? 0,
            });
        foreach (var g in BoltGroups())
            scene.BoltGroups.Add(new ShiftBoltGroup { Guid = g.Guid, PartGuids = g.Parts.ToList(), Positions = g.Positions.Select(Vec.Copy).ToList() });
        scene.Children.AddRange(_fittings!.Select(f => new ShiftChild { Guid = f.Guid, FatherGuid = f.FatherGuid, Kind = f.Kind, Position = Vec.Copy(f.Position) }));
        return scene;
    }

    public ShiftResult ShiftStructure(ShiftRequest request)
    {
        request = request ?? new ShiftRequest();
        var scene = BuildShiftScene();
        var plan = ShiftPlanner.Plan(scene, request);
        var result = new ShiftResult
        {
            Vector = Vec.Copy(request.Vector),
            PartsMoved = plan.Moved.Count,
            PartsStretched = plan.Stretched.Count,
            PartsFixed = plan.Fixed.Count,
            BoltGroupsMoved = plan.BoltsMoved.Count,
            BoltGroupsFollowing = plan.BoltsFollowing.Count,
            BoltGroupsStaying = plan.BoltsStaying.Count,
            ChildrenMoved = plan.ChildrenMoved.Count,
            WeightBeforeKg = Math.Round(MockParts().Sum(o => o.WeightKg ?? 0), 1),
            Warnings = plan.Warnings,
        };
        var write = result.Write;
        write.Applied = request.Apply;
        write.Backend = BackendName;
        write.PlannedCount = plan.Moved.Count + plan.Stretched.Count;
        var touched = new HashSet<string>(plan.Moved.Concat(plan.Stretched.Select(s => s.Guid)), StringComparer.OrdinalIgnoreCase);
        write.Preview = _objects.Where(o => touched.Contains(o.Guid)).Take(20).Select(CloneObject).ToList();
        write.PreviewTotal = touched.Count;
        write.PreviewTruncated = touched.Count > 20;
        if (write.PlannedCount > request.Limit)
            throw new ArgumentException("The shift touches " + write.PlannedCount + " parts, above limit=" + request.Limit +
                                        ": narrow scope or raise limit.");
        if (!request.Apply) return result;

        var v = request.Vector;
        var byGuid = _objects.ToDictionary(o => o.Guid, StringComparer.OrdinalIgnoreCase);
        foreach (var guid in plan.Moved)
        {
            var o = byGuid[guid];
            Translate(o, v, 1);
            if (o.Type == "PolyBeam" && o.Profile == ArchProfile)
            {
                _archStart = Vec.Add(_archStart, v);
                _archApex = Vec.Add(_archApex, v);
                _archEnd = Vec.Add(_archEnd, v);
            }
            write.ModifiedCount++;
        }
        foreach (var s in plan.Stretched)
        {
            var o = byGuid[s.Guid];
            var before = Vec.Distance(StartOf(o)!, EndOf(o)!);
            if (s.MovingEnd == "end") { o.EndX += v.X; o.EndY += v.Y; o.EndZ += v.Z; }
            else { o.StartX += v.X; o.StartY += v.Y; o.StartZ += v.Z; }
            Translate(o, v, 0.5, endsToo: false);
            var after = Vec.Distance(StartOf(o)!, EndOf(o)!);
            if (o.LengthMm.HasValue) o.LengthMm = o.LengthMm * after / before;
            if (o.WeightKg.HasValue) o.WeightKg = o.WeightKg * after / before;
            write.ModifiedCount++;
        }
        var following = new HashSet<string>(plan.BoltsFollowing.Concat(plan.BoltsMoved), StringComparer.OrdinalIgnoreCase);
        foreach (var g in _boltGroups!.Where(g => following.Contains(g.Guid)))
        {
            g.Positions = g.Positions.Select(p => Vec.Add(p, v)).ToList();
            if (byGuid.TryGetValue(g.Guid, out var row)) Translate(row, v, 1);
        }
        foreach (var f in _fittings!.Where(f => plan.ChildrenMoved.Contains(f.Guid)))
            f.Position = Vec.Add(f.Position, v);

        result.WeightAfterKg = Math.Round(MockParts().Sum(o => o.WeightKg ?? 0), 1);
        var boxes = MockParts().ToDictionary(o => o.Guid, MockPartBox, StringComparer.OrdinalIgnoreCase);
        var checkedGroups = _boltGroups.Where(g => following.Contains(g.Guid))
            .Select(g => new ShiftBoltGroup { Guid = g.Guid, PartGuids = g.Parts, Positions = g.Positions }).ToList();
        result.BoltGroupsChecked = checkedGroups.Count;
        result.BoltCheckFailures = ShiftPlanner.CheckBolts(checkedGroups, boxes);
        return result;
    }

    private static void Translate(ModelObjectInfo o, Point3D v, double k, bool endsToo = true)
    {
        var d = Vec.Scale(v, k);
        o.CenterX += d.X; o.CenterY += d.Y; o.CenterZ += d.Z;
        o.MinX += d.X; o.MinY += d.Y; o.MinZ += d.Z;
        o.MaxX += d.X; o.MaxY += d.Y; o.MaxZ += d.Z;
        if (!endsToo) return;
        o.StartX += d.X; o.StartY += d.Y; o.StartZ += d.Z;
        o.EndX += d.X; o.EndY += d.Y; o.EndZ += d.Z;
    }

    /// <summary>Test hook: the mock's bolt groups (guid → positions) and fittings, for before/after comparisons.</summary>
    public IReadOnlyDictionary<string, List<Point3D>> MockBoltPositions() =>
        BoltGroups().ToDictionary(g => g.Guid, g => g.Positions.Select(Vec.Copy).ToList(), StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, Point3D> MockFittingPositions()
    {
        BoltGroups();
        return _fittings!.ToDictionary(f => f.Guid, f => Vec.Copy(f.Position), StringComparer.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ clearance ----

    public ClearanceResult CheckClearance(ClearanceRequest request)
    {
        request = request ?? new ClearanceRequest();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        RayPart ToRay(ModelObjectInfo o)
        {
            var box = MockPartBox(o);
            var line = o.Type == "PolyBeam" && o.Profile == ArchProfile
                ? CurrentArchPolyline(32)
                : StartOf(o) is Point3D s && EndOf(o) is Point3D e ? new List<Point3D> { s, e }
                : new List<Point3D> { new Point3D(o.CenterX ?? 0, o.CenterY ?? 0, o.CenterZ ?? 0) };
            return new RayPart
            {
                Guid = o.Guid, Name = o.Name, Box = box, Centerline = line,
                Hits = (origin, dir, max) => ClearanceRunner.BoxHits(box, origin, dir, max),
            };
        }
        var a = MockParts().Where(o => !request.GroupA.IsEmpty && InFilter(request.GroupA, o)).Take(request.MaxPartsA).Select(ToRay).ToList();
        var b = MockParts().Where(o => InFilter(request.GroupB, o)).Take(request.MaxPartsB).Select(ToRay).ToList();
        var result = ClearanceRunner.Run(a, b, request);
        result.Backend = BackendName;
        result.Source = "mock-box";
        result.Warnings.Add("Mock: parts are boxes around their axis, so clearances are approximate.");
        result.ElapsedSeconds = Math.Round(clock.Elapsed.TotalSeconds, 2);
        return result;
    }

    // ------------------------------------------------------------------ clashes ----

    public ClashResult CheckClashes(ClashRequest request)
    {
        request = request ?? new ClashRequest();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        ClashPart ToClash(ModelObjectInfo o)
        {
            var box = MockPartBox(o);
            return new ClashPart
            {
                Guid = o.Guid, Name = o.Name, Profile = o.Profile, Material = o.Material, Class = o.Class, Box = box,
                Hits = (origin, dir, max) => ClearanceRunner.BoxHits(box, origin, dir, max),
            };
        }
        var parts = MockParts().ToList();
        var a = parts.Where(o => InFilter(request.GroupA, o)).Take(request.MaxParts).Select(ToClash).ToList();
        var b = request.GroupB.IsEmpty ? null
            : parts.Where(o => InFilter(request.GroupB, o)).Take(request.MaxParts).Select(ToClash).ToList();
        var result = ClashRunner.Run(a, b, request, (x, y) => MockLink(x.Guid, y.Guid));
        result.Backend = BackendName;
        result.Source = "mock-box";
        result.Warnings.Add("Mock: parts are boxes around their axis, so depths are approximate.");
        result.ElapsedSeconds = Math.Round(clock.Elapsed.TotalSeconds, 2);
        return result;
    }

    private string? MockLink(string a, string b)
    {
        var group = BoltGroups().FirstOrDefault(g => g.Parts.Any(p => Eq(p, a)) && g.Parts.Any(p => Eq(p, b)));
        if (group != null) return "bolt group " + group.Guid;
        var weld = Welds().FirstOrDefault(w => (Eq(w.Main, a) && Eq(w.Secondary, b)) || (Eq(w.Main, b) && Eq(w.Secondary, a)));
        return weld != null ? "weld " + weld.Guid : null;
    }

    // ------------------------------------------------------------------ bolts ----

    public BoltCreateResult CreateBoltGroup(BoltGroupSpec spec, bool apply)
    {
        spec = spec ?? new BoltGroupSpec();
        var frame = BoltLayout.Plan(spec.Positions, spec.Axis);
        var result = new BoltCreateResult
        {
            Origin = Vec.Round(frame.Origin), XDirection = Vec.Round(frame.X, 4), YDirection = Vec.Round(frame.Y, 4),
            Local = frame.Local, Warnings = frame.Warnings,
        };
        var write = result.Write;
        write.Applied = apply;
        write.Backend = BackendName;
        write.PlannedCount = 1;
        foreach (var guid in new[] { spec.PartToBoltToGuid, spec.PartToBeBoltedGuid }.Concat(spec.OtherPartGuids))
            if (!_objects.Any(o => Eq(o.Guid, guid) && PartTypeNames.Contains(o.Type)))
                throw new ArgumentException("Part '" + guid + "' not found.");
        var placed = frame.Local.Select(l => frame.ToGlobal(l[0], l[1])).ToList();
        result.Checks = BoltLayout.Compare(spec.Positions, placed);
        result.MaxDeviationMm = result.Checks.Max(c => c.DeviationMm ?? 0);
        if (!apply) return result;

        var guidNew = $"00000000-0000-0000-0001-{_nextId:D12}";
        var center = new Point3D(placed.Average(p => p.X), placed.Average(p => p.Y), placed.Average(p => p.Z));
        _objects.Add(new ModelObjectInfo
        {
            Guid = guidNew, Id = _nextId++, Type = "Bolt", Name = "M" + spec.BoltSize, Class = "0",
            Profile = "M" + spec.BoltSize, Material = spec.BoltStandard, AssemblyPos = "BOLT",
            CenterX = center.X, CenterY = center.Y, CenterZ = center.Z,
            MinX = center.X, MinY = center.Y, MinZ = center.Z, MaxX = center.X, MaxY = center.Y, MaxZ = center.Z,
        });
        BoltGroups().Add(new MockBoltGroup
        {
            Guid = guidNew,
            Parts = new[] { spec.PartToBoltToGuid, spec.PartToBeBoltedGuid }.Concat(spec.OtherPartGuids).ToList(),
            Positions = placed,
        });
        _udasByGuid[guidNew] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["MCP_ORIGIN"] = "tekla_create_bolt_group" };
        result.BoltGroupGuid = guidNew;
        write.CreatedCount = 1;
        write.CreatedGuids.Add(guidNew);
        return result;
    }

    // ------------------------------------------------------------------ polybeam points ----

    public WriteResult MovePolyBeamPoints(string guid, IReadOnlyList<Point3D> points, bool apply)
    {
        var result = new WriteResult { Operation = "move_polybeam_points", Applied = apply, Backend = BackendName, PlannedCount = 1 };
        var obj = _objects.FirstOrDefault(o => Eq(o.Guid, guid));
        if (obj == null) throw new ArgumentException("Part '" + guid + "' not found.");
        if (obj.Type != "PolyBeam" || obj.Profile != ArchProfile)
            throw new ArgumentException("The mock only has contour points for its arch PolyBeam.");
        if (points == null || points.Count != 3)
            throw new ArgumentException("The arch has 3 contour points; got " + (points?.Count ?? 0) + ".");
        result.Preview.Add(CloneObject(obj));
        if (!apply) return result;
        _archStart = Vec.Copy(points[0]);
        _archApex = Vec.Copy(points[1]);
        _archEnd = Vec.Copy(points[2]);
        obj.StartX = points[0].X; obj.StartY = points[0].Y; obj.StartZ = points[0].Z;
        obj.EndX = points[2].X; obj.EndY = points[2].Y; obj.EndZ = points[2].Z;
        var box = MockPartBox(obj);
        obj.MinX = box.Min.X; obj.MinY = box.Min.Y; obj.MinZ = box.Min.Z;
        obj.MaxX = box.Max.X; obj.MaxY = box.Max.Y; obj.MaxZ = box.Max.Z;
        result.ModifiedCount = 1;
        return result;
    }

    // ------------------------------------------------------------------ reference models ----

    public IReadOnlyList<ReferenceModelInfo> ListReferenceModels() => _referenceModels.Select(CloneReference).ToList();

    private static ReferenceModelInfo CloneReference(ReferenceModelInfo r) => new ReferenceModelInfo
    {
        Id = r.Id, Guid = r.Guid, Title = r.Title, Filename = r.Filename, ActiveFilePath = r.ActiveFilePath,
        Position = Vec.Copy(r.Position), RotationDeg = r.RotationDeg, Scale = r.Scale, Visibility = r.Visibility,
    };

    public ReferenceModelJob PlaceReferenceModel(ReferenceModelPlacement placement, bool apply, double waitSeconds)
    {
        placement = placement ?? new ReferenceModelPlacement();
        var existing = placement.ReferenceModelId.HasValue
            ? _referenceModels.FirstOrDefault(r => r.Id == placement.ReferenceModelId.Value)
              ?? throw new ArgumentException("No reference model with id " + placement.ReferenceModelId + ".")
            : null;
        var job = new ReferenceModelJob
        {
            Kind = existing != null ? "move" : "insert",
            Request = placement,
            Before = existing != null ? CloneReference(existing) : null,
            Backend = BackendName,
        };
        if (!apply)
        {
            job.Message = "Preview: nothing done. apply=true starts the job in the background.";
            return job;
        }
        return _referenceJobs.Start(job, j =>
        {
            j.Outcome = WriteOutcome.Unknown;
            var target = existing;
            if (target == null)
            {
                target = new ReferenceModelInfo
                {
                    Id = 900 + _referenceModels.Count, Guid = "rrrrrrrr-0000-0000-0000-0000000009" + _referenceModels.Count.ToString("00"),
                    Title = placement.Title ?? System.IO.Path.GetFileNameWithoutExtension(placement.File ?? "model"),
                    Filename = placement.File ?? "", Visibility = "VISIBLE",
                };
                _referenceModels.Add(target);
            }
            if (placement.Position != null) target.Position = Vec.Copy(placement.Position);
            if (placement.RotationDeg.HasValue) target.RotationDeg = placement.RotationDeg.Value;
            if (placement.Scale.HasValue) target.Scale = placement.Scale.Value;
            j.After = CloneReference(target);
            return true;
        }, waitSeconds);
    }

    public ReferenceModelJob? GetReferenceModelJob(string jobId) => _referenceJobs.Get(jobId);
}
