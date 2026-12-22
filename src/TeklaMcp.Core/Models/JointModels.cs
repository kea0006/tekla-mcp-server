using System.Collections.Generic;

namespace TeklaMcp.Core.Models;

// ------------------------------------------------------------------ local clash check (lot 7) ----

/// <summary>Clash check of a few parts against every part near them (the answer of the joint tools).</summary>
public sealed class LocalClashRequest
{
    /// <summary>The parts just written (or about to be checked).</summary>
    public List<string> Guids { get; set; } = new List<string>();

    /// <summary>Neighbours: parts whose box meets the checked parts' boxes grown by this margin (mm).</summary>
    public double MarginMm { get; set; } = 50;

    public double ToleranceMm { get; set; } = 1;

    public bool IncludeLinked { get; set; }
}

// ------------------------------------------------------------------ fit to part ----

/// <summary>A fitting at one end of a part (backend primitive of tekla_fit_to_part).</summary>
public sealed class FitPartEndSpec
{
    public string PartGuid { get; set; } = "";
    public FittingSpec Plane { get; set; } = new FittingSpec();
    /// <summary>The end being fitted and the other end: existing fittings nearer this end are replaced.</summary>
    public Point3D EndPoint { get; set; } = new Point3D();
    public Point3D OtherEndPoint { get; set; } = new Point3D();
    public bool ReplaceEndFittings { get; set; } = true;
    public string Origin { get; set; } = "mcp:fit_to_part";
}

/// <summary>Where and how part A is cut against a face of part B.</summary>
public sealed class FitPlan
{
    public string PartGuid { get; set; } = "";
    public string AgainstGuid { get; set; } = "";
    /// <summary>"square" (cut perpendicular to A's axis) or "parallel" (cut parallel to B's face).</summary>
    public string Mode { get; set; } = "square";
    public double GapMm { get; set; }
    /// <summary>"start" or "end" of A.</summary>
    public string End { get; set; } = "";
    public Point3D EndPoint { get; set; } = new Point3D();
    /// <summary>A's axis at that end, pointing out of the part (the tangent for a curved PolyBeam).</summary>
    public Point3D Tangent { get; set; } = new Point3D();
    /// <summary>The face of B: its outward normal and where A's axis meets its plane.</summary>
    public Point3D FaceNormal { get; set; } = new Point3D();
    public Point3D FacePoint { get; set; } = new Point3D();
    /// <summary>"axis" when A's axis meets the face, "section" when only A's section does.</summary>
    public string FaceFoundBy { get; set; } = "axis";
    /// <summary>Angle between A's axis and the face normal (0 = A square to the face).</summary>
    public double AngleDeg { get; set; }
    /// <summary>The cut plane: a point, its normal and two in-plane axes (the Tekla fitting plane).</summary>
    public Point3D CutOrigin { get; set; } = new Point3D();
    public Point3D CutNormal { get; set; } = new Point3D();
    public Point3D AxisX { get; set; } = new Point3D();
    public Point3D AxisY { get; set; } = new Point3D();
    /// <summary>How far the end moves along A's axis: negative = shortened, positive = lengthened (mm).</summary>
    public double EndMoveMm { get; set; }
    /// <summary>Points of A's section used (0 = axis only).</summary>
    public int SectionPoints { get; set; }
    public List<string> Warnings { get; set; } = new List<string>();
}

public sealed class FitToPartResult
{
    public FitPlan Plan { get; set; } = new FitPlan();
    public WriteResult Write { get; set; } = new WriteResult { Operation = "fit_to_part" };
    /// <summary>After apply: smallest distance from A's solid to B's face plane, measured on the solid (mm).</summary>
    public double? MeasuredGapMm { get; set; }
    /// <summary>After apply: A against every part near it, on the solids.</summary>
    public ClashResult? LocalCheck { get; set; }
    public List<string> Warnings { get; set; } = new List<string>();
}
