using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using ModelContextProtocol.Server;
using TeklaMcp.Core;
using TeklaMcp.Core.Joints;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Structure;

namespace TeklaMcp.Server.Tools;

/// <summary>
/// Lot 7: tools that model connections (fit to part, end plates, cleats, notches, copy a joint). Each one
/// previews by default, names its parts by GUID, computes its local frame itself, and answers after apply
/// with what it created plus a clash check of the touched parts against their neighbours on the solids.
/// </summary>
[McpServerToolType]
[Toolset(ToolExposure.Model)]
public static class ModelJointTools
{
    [McpServerTool(Name = "tekla_fit_to_part", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Cut part A so that its end stops against a face of part B, with a Tekla fitting at that end. mode='square' " +
        "(default): the cut is perpendicular to A's axis, placed where the first point of A's section reaches B's " +
        "face; mode='parallel': the cut is B's face moved by gapMm. The gap is measured perpendicular to B's face. " +
        "The face is the face of B that A's axis (else A's section) runs into, facing A; a curved PolyBeam uses its " +
        "tangent at that end. Existing fittings of that end are replaced (replaceEndFittings). Preview by default " +
        "(the plan: end, face, angle, cut plane, how far the end moves); after apply: the fitting GUID, the gap " +
        "measured on A's solid, and a clash check of A against every part near it (localCheck).")]
    public static FitToPartResult FitToPart(
        ITeklaModelService model,
        [Description("GUID of part A, the part to cut.")]
        string partGuid,
        [Description("GUID of part B, the part to fit against.")]
        string againstGuid,
        [Description("'square' (default: cut perpendicular to A's axis) or 'parallel' (cut parallel to B's face).")]
        string mode = "square",
        [Description("Gap between A and B's face, mm, measured perpendicular to the face (default 0; negative = A enters B).")]
        double gapMm = 0,
        [Description("Which end of A: 'auto' (default: the end nearer B), 'start' or 'end'.")]
        string end = "auto",
        [Description("Delete the fittings already at that end of A first (default true).")]
        bool replaceEndFittings = true,
        [Description("false (default) = preview; true = write.")]
        bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)]
        string? expectedModelPath = null)
    {
        var m = (mode ?? "square").Trim().ToLowerInvariant();
        if (m == "equerre" || m == "d'équerre") m = "square";
        if (m != "square" && m != "parallel") throw new ModelContextProtocol.McpException("mode must be 'square' or 'parallel'.");
        var which = (end ?? "auto").Trim().ToLowerInvariant();
        if (which != "auto" && which != "start" && which != "end")
            throw new ModelContextProtocol.McpException("end must be 'auto', 'start' or 'end'.");
        if (Math.Abs(gapMm) > 1000) throw new ModelContextProtocol.McpException("gapMm must be between -1000 and 1000.");
        var target = ToolHelpers.ResolveTarget(model, expectedModelPath);
        var a = (partGuid ?? "").Trim();
        var b = (againstGuid ?? "").Trim();
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            throw new ModelContextProtocol.McpException("partGuid and againstGuid are the same part.");

        var result = new FitToPartResult();
        var geometry = model.GetPartCurveGeometry(new PartCurveGeometryRequest { Guid = a });
        if (!geometry.Found) throw new ModelContextProtocol.McpException("Part A " + a + " not found. " + geometry.Message);
        var ends = FitPlanner.Ends(geometry)
                   ?? throw new ModelContextProtocol.McpException("Part A " + a + " (" + geometry.Type + ") has no centerline to fit: " +
                                                                 "a beam, column or PolyBeam is expected.");
        var solids = model.GetPartSolids(new PartSolidRequest { Guids = new List<string> { a, b }, MaxFaces = 5000, MaxPoints = 50000 });
        var solidA = solids.FirstOrDefault(s => string.Equals(s.Guid, a, StringComparison.OrdinalIgnoreCase));
        var solidB = solids.FirstOrDefault(s => string.Equals(s.Guid, b, StringComparison.OrdinalIgnoreCase));
        if (solidB == null || !solidB.Found || solidB.AabbMin == null || solidB.AabbMax == null)
            throw new ModelContextProtocol.McpException("Part B " + b + " not found or without a solid. " + solidB?.Message);
        if (solidB.Truncated) result.Warnings.Add("B's solid has more faces than read (" + solidB.TruncatedReason + "): the face may be missed.");
        var boxB = new Box3D(solidB.AabbMin, solidB.AabbMax);

        bool atEnd;
        if (which == "auto")
        {
            var ds = FitPlanner.DistanceToBox(ends.Start, boxB);
            var de = FitPlanner.DistanceToBox(ends.End, boxB);
            if (Math.Abs(ds - de) < 1)
            {
                var c = new Point3D((boxB.Min.X + boxB.Max.X) / 2, (boxB.Min.Y + boxB.Max.Y) / 2, (boxB.Min.Z + boxB.Max.Z) / 2);
                atEnd = Vec.Distance(ends.End, c) <= Vec.Distance(ends.Start, c);
            }
            else atEnd = de < ds;
        }
        else atEnd = which == "end";
        var endPoint = atEnd ? ends.End : ends.Start;
        var otherPoint = atEnd ? ends.Start : ends.End;
        var tangent = atEnd ? ends.EndOut : ends.StartOut;

        var verticesA = solidA != null && solidA.Found
            ? solidA.Faces.SelectMany(f => f.Loops.SelectMany(l => l.Vertices)).ToList()
            : new List<Point3D>();
        var section = FitPlanner.SectionOffsets(verticesA, endPoint, tangent);
        var faces = solidB.Faces.Where(f => f.Loops.Count > 0).Select(f => new FitPlanner.Face
        {
            Normal = f.Normal,
            Loop = f.Loops[Math.Max(0, Math.Min(f.OuterLoopIndex, f.Loops.Count - 1))].Vertices,
        }).ToList();
        try
        {
            result.Plan = FitPlanner.Plan(endPoint, tangent, section, faces, m, gapMm);
        }
        catch (ArgumentException ex) { throw new ModelContextProtocol.McpException(ex.Message); }
        result.Plan.PartGuid = geometry.Guid;
        result.Plan.AgainstGuid = b;
        result.Plan.End = atEnd ? "end" : "start";

        var write = model.FitPartEnd(new FitPartEndSpec
        {
            PartGuid = geometry.Guid,
            Plane = new FittingSpec { Origin = result.Plan.CutOrigin, AxisX = result.Plan.AxisX, AxisY = result.Plan.AxisY },
            EndPoint = endPoint,
            OtherEndPoint = otherPoint,
            ReplaceEndFittings = replaceEndFittings,
        }, apply);
        write.Target = target;
        result.Write = ToolHelpers.FailIfNothingApplied(write);
        if (!apply || write.CreatedCount == 0) return result;

        // Read back from the model: the gap on A's new solid, then A against its neighbours.
        var after = model.GetPartSolids(new PartSolidRequest { Guids = new List<string> { geometry.Guid }, MaxFaces = 5000, MaxPoints = 50000 })
            .FirstOrDefault();
        if (after != null && after.Found)
        {
            var near = FitPlanner.NearEnd(after.Faces.SelectMany(f => f.Loops.SelectMany(l => l.Vertices)), result.Plan.EndPoint, tangent);
            var gap = FitPlanner.MinDistance(near, result.Plan.FacePoint, result.Plan.FaceNormal);
            if (gap is double g)
            {
                result.MeasuredGapMm = Math.Round(g, 1);
                if (Math.Abs(g - gapMm) > 1)
                    result.Warnings.Add("Gap measured on A's solid after the cut: " + Math.Round(g, 1) + " mm (asked " + gapMm +
                                        " mm). Check the fitting in Tekla.");
            }
        }
        result.LocalCheck = model.CheckLocalClashes(new LocalClashRequest { Guids = new List<string> { geometry.Guid } });
        return result;
    }
}
