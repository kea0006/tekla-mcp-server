using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using TeklaMcp.Core;
using TeklaMcp.Core.Geometry;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Structure;
using TS = Tekla.Structures;
using TSG = Tekla.Structures.Geometry3d;
using TSM = Tekla.Structures.Model;
using TSS = Tekla.Structures.Solid;

namespace TeklaMcp.Tekla;

/// <summary>
/// Lot 7, joint tools: the parts for a clash check (shared by tekla_check_clashes and the local check every
/// joint tool answers with), the local check itself, and the fitting primitive of tekla_fit_to_part.
/// Geometry decisions live in Core (<c>FitPlanner</c>, <c>ClashRunner</c>).
/// </summary>
public sealed partial class TeklaModelService
{
    /// <summary>
    /// Parts for <see cref="ClashRunner"/>: report box (trusted after it matched the solid on the first 3 parts),
    /// solids read lazily and cached, oriented boxes, links by bolt groups and welds, stage timings.
    /// </summary>
    private sealed class ClashSource
    {
        private readonly Dictionary<string, TSM.Part> _parts = new Dictionary<string, TSM.Part>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, TSM.Solid?> _solids = new Dictionary<string, TSM.Solid?>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Dictionary<string, string>> _links = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, FaceSolid?> _faces = new Dictionary<string, FaceSolid?>(StringComparer.OrdinalIgnoreCase);
        private readonly Stopwatch _solidClock = new Stopwatch();
        private readonly List<string> _warnings = new List<string>();
        private int _solidsRead;
        private int _solidBoxes;
        private bool _useReportBox = true;
        private int _reportChecks;

        /// <summary>Always read boxes from the solid (just-written parts: the report values may lag).</summary>
        public bool SolidBoxesOnly { get; set; }

        public ClashPart? Make(TSM.Part part)
        {
            var guid = ModelGuid(part);
            var box = _useReportBox && !SolidBoxesOnly ? ReportBox(part) : null;
            if (box != null && _reportChecks < 3)
            {
                _reportChecks++;
                var solidBox = SolidBox(part, out var checkedSolid);
                _solids[guid] = checkedSolid;
                if (solidBox != null && (Vec.Distance(solidBox.Min, box.Min) > 5 || Vec.Distance(solidBox.Max, box.Max) > 5))
                {
                    _useReportBox = false;
                    _warnings.Add("BOUNDING_BOX_* report values differ from the solid's box (" + part.Name +
                                  "): boxes are taken from the solids (slower).");
                    box = solidBox;
                }
            }
            if (box == null)
            {
                box = SolidBox(part, out var solid);
                if (box == null) return null;
                _solids[guid] = solid;
                if (_useReportBox && !SolidBoxesOnly) _solidBoxes++;
            }
            _parts[guid] = part;
            return new ClashPart
            {
                Guid = guid, Name = part.Name ?? "", Profile = part.Profile?.ProfileString ?? "", Box = box,
                Material = part.Material?.MaterialString ?? "", Class = part.Class ?? "",
                // Read only for parts of a box-overlap pair: the solid is needed for the rays anyway.
                Oriented = () => OrientedBox(part, FacesOf(guid)),
                Hits = (origin, dir, max) =>
                {
                    // The faces are read once per part; rays are then computed here. Tekla's own intersection
                    // only serves a solid whose faces could not be read.
                    var faces = FacesOf(guid);
                    if (faces != null) return faces.Hits(origin, dir, max);
                    var solid = SolidOf(guid) ?? throw new InvalidOperationException("no solid");
                    var list = new List<double>();
                    foreach (var hit in solid.Intersect(new TSG.LineSegment(ToPoint(origin), ToPoint(Vec.Add(origin, Vec.Scale(dir, max))))) ?? new ArrayList())
                        if (hit is TSG.Point point) list.Add(Vec.Dot(Vec.Sub(ToPoint3D(point), origin), dir));
                    return list;
                },
            };
        }

        private TSM.Solid? SolidOf(string guid)
        {
            if (_solids.TryGetValue(guid, out var known)) return known;
            _solidClock.Start();
            try { SolidBox(_parts[guid], out known); }
            finally { _solidClock.Stop(); }
            _solidsRead++;
            _solids[guid] = known;
            return known;
        }

        private FaceSolid? FacesOf(string guid)
        {
            if (_faces.TryGetValue(guid, out var known)) return known;
            var solid = SolidOf(guid);
            _solidClock.Start();
            try { known = solid == null ? null : ReadFaces(solid); }
            catch { known = null; }
            finally { _solidClock.Stop(); }
            _faces[guid] = known;
            return known;
        }

        public string? Link(ClashPart a, ClashPart b) => LinksOf(a.Guid).TryGetValue(b.Guid, out var link) ? link : null;

        private Dictionary<string, string> LinksOf(string guid)
        {
            if (_links.TryGetValue(guid, out var known)) return known;
            var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var part = _parts[guid];
            // TODO(windows): GetBolts/GetWelds per part, only for parts of a box-overlap pair.
            foreach (var bolt in Drain(part.GetBolts()).OfType<TSM.BoltGroup>())
            {
                var name = "bolt group " + ModelGuid(bolt);
                foreach (var other in new[] { bolt.PartToBoltTo, bolt.PartToBeBolted }
                             .Concat((bolt.GetOtherPartsToBolt() ?? new ArrayList()).OfType<TSM.Part>()))
                    if (other != null) found[ModelGuid(other)] = name;
            }
            foreach (var weld in Drain(part.GetWelds()).OfType<TSM.BaseWeld>())
            {
                var name = "weld " + ModelGuid(weld);
                foreach (var other in new[] { weld.MainObject, weld.SecondaryObject })
                    if (other != null && !found.ContainsKey(ModelGuid(other))) found[ModelGuid(other)] = name;
            }
            found.Remove(guid);
            _links[guid] = found;
            return found;
        }

        /// <summary>Warnings and timings (solid reads are counted apart from the stage that triggered them).</summary>
        public void Finish(ClashResult result, double boxesSeconds)
        {
            result.Warnings.InsertRange(0, _warnings);
            var t = result.Timings;
            t.BoxesSeconds = Math.Round(boxesSeconds, 2);
            t.SolidsSeconds = Math.Round(_solidClock.Elapsed.TotalSeconds, 2);
            t.SolidsRead = _solidsRead;
            var inOriented = Math.Min(t.SolidsSeconds, t.OrientedBoxesSeconds);
            t.OrientedBoxesSeconds = Math.Round(t.OrientedBoxesSeconds - inOriented, 2);
            t.RaysSeconds = Math.Round(Math.Max(0, t.RaysSeconds - (t.SolidsSeconds - inOriented)), 2);
            if (_solidBoxes > 0)
                result.Warnings.Add(_solidBoxes + " part(s) had no BOUNDING_BOX_* report values: their box came from the solid.");
        }
    }

    /// <summary>The solid's faces in the current (global) work plane; null when it has none.</summary>
    private static FaceSolid? ReadFaces(TSM.Solid solid)
    {
        var result = new FaceSolid();
        var faces = solid.GetFaceEnumerator();
        while (faces.MoveNext())
            if (faces.Current is TSS.Face face) result.Add(ToPoint3D(face.Normal), FaceLoops(face));
        return result.FaceCount >= 4 ? result : null;
    }

    public ClashResult CheckLocalClashes(LocalClashRequest request)
    {
        request = request ?? new LocalClashRequest();
        var model = GetConnectedModel();
        var clock = Stopwatch.StartNew();
        return InGlobalWorkPlane(model, () =>
        {
            var source = new ClashSource { SolidBoxesOnly = true };
            var a = new List<ClashPart>();
            var missing = new List<string>();
            foreach (var g in request.Guids ?? new List<string>())
            {
                var part = Guid.TryParse(g, out var guid) ? model.SelectModelObject(new TS.Identifier(guid)) as TSM.Part : null;
                var clash = part != null ? source.Make(part) : null;
                if (clash == null) missing.Add(g); else a.Add(clash);
            }
            var b = new List<ClashPart>();
            if (a.Count > 0)
            {
                var m = Math.Max(0, request.MarginMm);
                var lo = new Point3D(a.Min(p => p.Box.Min.X) - m, a.Min(p => p.Box.Min.Y) - m, a.Min(p => p.Box.Min.Z) - m);
                var hi = new Point3D(a.Max(p => p.Box.Max.X) + m, a.Max(p => p.Box.Max.Y) + m, a.Max(p => p.Box.Max.Z) + m);
                var mine = new HashSet<string>(a.Select(p => p.Guid), StringComparer.OrdinalIgnoreCase);
                // TODO(windows): GetObjectsByBoundingBox, as in tekla_render_schematic (approximate boxes: every hit re-checked).
                foreach (var mo in Drain(model.GetModelObjectSelector().GetObjectsByBoundingBox(ToPoint(lo), ToPoint(hi))))
                {
                    if (!(mo is TSM.Part part) || mine.Contains(ModelGuid(part))) continue;
                    var clash = source.Make(part);
                    if (clash != null) b.Add(clash);
                }
            }
            var boxesSeconds = clock.Elapsed.TotalSeconds;
            var result = ClashRunner.Run(a, b, new ClashRequest
            {
                ToleranceMm = request.ToleranceMm, IncludeLinked = request.IncludeLinked, MaxPairs = 500, MaxSeconds = 20,
            }, source.Link);
            source.Finish(result, boxesSeconds);
            foreach (var g in missing) result.Warnings.Add("Part " + g + " not found: not checked.");
            result.Backend = BackendName;
            result.Source = "local:box-filter+oriented-boxes+face-rays";
            result.ElapsedSeconds = Math.Round(clock.Elapsed.TotalSeconds, 2);
            return result;
        });
    }

    public WriteResult FitPartEnd(FitPartEndSpec spec, bool apply)
    {
        spec = spec ?? new FitPartEndSpec();
        var result = new WriteResult { Operation = "fit_to_part", Applied = apply, Backend = BackendName, PlannedCount = 1 };
        var model = GetConnectedModel();
        return InGlobalWorkPlane(model, () =>
        {
            if (!Guid.TryParse(spec.PartGuid, out var g) || !(model.SelectModelObject(new TS.Identifier(g)) is TSM.Part part))
                throw new ArgumentException("'" + spec.PartGuid + "' is not a part in the open model.");
            if (MapBasic(part) is ModelObjectInfo info) result.Preview.Add(info);
            // Existing fittings of this end: nearer the fitted end than the other end.
            var old = Drain(part.GetBooleans()).OfType<TSM.Fitting>()
                .Where(f => f.Plane?.Origin != null &&
                            Vec.Distance(ToPoint3D(f.Plane.Origin), spec.EndPoint) < Vec.Distance(ToPoint3D(f.Plane.Origin), spec.OtherEndPoint))
                .ToList();
            if (old.Count > 0)
                result.Message = old.Count + " existing fitting(s) at this end " +
                                 (spec.ReplaceEndFittings ? (apply ? "replaced." : "would be replaced.") : "kept (replaceEndFittings=false): Tekla applies them all.");
            var progress = new WriteProgress();
            if (!apply) return Stamp(result, progress);
            try
            {
                progress.BeginWrite();
                var hadSolid = HasSolid(part);
                if (spec.ReplaceEndFittings)
                    foreach (var f in old)
                    {
                        if (!f.Delete()) throw new InvalidOperationException("Tekla refused to delete an existing fitting of " + spec.PartGuid + ".");
                        result.DeletedCount++;
                    }
                // Pattern verified live on Tekla 2026 in tekla_create_parts (Father + Plane{Origin, AxisX, AxisY}).
                // Curved PolyBeam ends too (verified live, 2026).
                var fitting = new TSM.Fitting
                {
                    Father = part,
                    Plane = new TSM.Plane
                    {
                        Origin = ToPoint(spec.Plane.Origin),
                        AxisX = new TSG.Vector(spec.Plane.AxisX.X, spec.Plane.AxisX.Y, spec.Plane.AxisX.Z),
                        AxisY = new TSG.Vector(spec.Plane.AxisY.X, spec.Plane.AxisY.Y, spec.Plane.AxisY.Z),
                    },
                };
                if (!fitting.Insert()) throw new InvalidOperationException("Tekla refused the fitting on " + spec.PartGuid + ".");
                result.CreatedCount = 1;
                result.ModifiedCount = 1;
                result.CreatedGuids.Add(ModelGuid(fitting));
                try { fitting.SetUserProperty("MCP_ORIGIN", spec.Origin); } catch { /* fittings may not take UDAs */ }
                model.CommitChanges();
                if (hadSolid && !HasSolid(part))
                {
                    // Seen live on a curved PolyBeam with a skew end cut: Tekla accepts it and the part has no volume left.
                    fitting.Delete();
                    if (spec.ReplaceEndFittings)
                        foreach (var f in old) NewFitting(part, ToPoint3D(f.Plane.Origin), ToPoint3D(f.Plane.AxisX), ToPoint3D(f.Plane.AxisY)).Insert();
                    model.CommitChanges();
                    result.CreatedCount = result.ModifiedCount = result.DeletedCount = 0;
                    result.CreatedGuids.Clear();
                    result.Errors.Add("Tekla cannot build the part with this end cut (its solid is lost): the cut was taken back. Try mode='square'.");
                }
                progress.Complete();
            }
            catch (Exception ex)
            {
                progress.Fail(ex);
                result.Errors.Add(ErrorText.Flatten(ex));
            }
            return Stamp(result, progress);
        });
    }

    private static bool HasSolid(TSM.Part part) => (ReadFaces(part.GetSolid())?.Volume() ?? 0) > 1;
}
