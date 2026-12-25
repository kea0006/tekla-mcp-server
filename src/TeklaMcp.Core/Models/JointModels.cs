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
    public BalanceDelta? BalanceDelta { get; set; }
    /// <summary>After apply: A against every part near it, on the solids.</summary>
    public ClashResult? LocalCheck { get; set; }
    public List<string> Warnings { get; set; } = new List<string>();
}

// ------------------------------------------------------------------ joint write (one call = one joint) ----

/// <summary>A flat plate of a joint: contour on its mid plane (global mm).</summary>
public sealed class JointPlate
{
    /// <summary>Name used by the welds, bolts and cuts of the same joint ("p1").</summary>
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Class { get; set; } = "4";
    public string Material { get; set; } = "S275JR";
    public double ThicknessMm { get; set; }
    public List<Point3D> Contour { get; set; } = new List<Point3D>();
    /// <summary>Weight from the contour, kg; the created plate must weigh this.</summary>
    public double WeightKg { get; set; }
}

/// <summary>Boolean cut: a plate-shaped body (mid-plane contour × thickness) removed from a part.</summary>
public sealed class JointCut
{
    /// <summary>GUID, or the key of a plate of the same joint.</summary>
    public string Target { get; set; } = "";
    public double ThicknessMm { get; set; }
    public List<Point3D> Contour { get; set; } = new List<Point3D>();
}

public sealed class JointWeld
{
    public string Main { get; set; } = "";
    public string Secondary { get; set; } = "";
    public double SizeAbove { get; set; } = 5;
    public double SizeBelow { get; set; }
    public bool Around { get; set; } = true;
}

/// <summary>Everything one joint writes. References are GUIDs or plate keys.</summary>
public sealed class JointSpec
{
    public string Origin { get; set; } = "";
    public List<JointPlate> Plates { get; set; } = new List<JointPlate>();
    public List<FitPartEndSpec> Fits { get; set; } = new List<FitPartEndSpec>();
    public List<JointCut> Cuts { get; set; } = new List<JointCut>();
    public List<JointWeld> Welds { get; set; } = new List<JointWeld>();
    public List<BoltGroupSpec> Bolts { get; set; } = new List<BoltGroupSpec>();
}

public sealed class JointCreated
{
    /// <summary>plate, fitting, cut, weld or bolts.</summary>
    public string Kind { get; set; } = "";
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Guid { get; set; } = "";
    public double? WeightKg { get; set; }
}

/// <summary>What a joint write did, with the model's balance before and after.</summary>
public sealed class JointApplyResult
{
    public WriteResult Write { get; set; } = new WriteResult();
    public List<JointCreated> Created { get; set; } = new List<JointCreated>();
    public BalanceDelta? BalanceDelta { get; set; }
    /// <summary>Weight change explained by the created plates and the parts cut (kg); must equal the balance.</summary>
    public double? ExplainedWeightKg { get; set; }
    /// <summary>True when something failed and everything this call had written was taken back.</summary>
    public bool RolledBack { get; set; }
    public List<string> Warnings { get; set; } = new List<string>();
}

// ------------------------------------------------------------------ answers ----

/// <summary>Answer of the joint tools: the plan, what was written, the balance and the local clash check.</summary>
public sealed class JointResult
{
    public string Tool { get; set; } = "";
    /// <summary>What the joint is made of, in plain words.</summary>
    public List<string> Summary { get; set; } = new List<string>();
    /// <summary>Key figures of the plan (mm, degrees, kg).</summary>
    public Dictionary<string, double> Figures { get; set; } = new Dictionary<string, double>();
    public JointSpec Plan { get; set; } = new JointSpec();
    public JointApplyResult? Applied { get; set; }
    public ClashResult? LocalCheck { get; set; }
    public WriteTarget? Target { get; set; }
    public string Outcome { get; set; } = "";
    public List<string> Warnings { get; set; } = new List<string>();
}

// ------------------------------------------------------------------ split ----

public sealed class SplitPartRequest
{
    public string Guid { get; set; } = "";
    public Point3D Point { get; set; } = new Point3D();
    public Point3D Normal { get; set; } = new Point3D();
    /// <summary>Gap on each side of the plane, mm.</summary>
    public double GapMm { get; set; }
}

public sealed class SplitPartResult
{
    public WriteResult Write { get; set; } = new WriteResult { Operation = "split_part" };
    /// <summary>The original part (keeps its GUID) and the new one.</summary>
    public string FirstGuid { get; set; } = "";
    public string? SecondGuid { get; set; }
    public Point3D CutPoint { get; set; } = new Point3D();
    /// <summary>Angle between the plane's normal and the part's axis (0 = square cut).</summary>
    public double CutAngleDeg { get; set; }
    /// <summary>Reference line lengths, mm: before, and the two pieces (gap not deducted).</summary>
    public double LengthBeforeMm { get; set; }
    public double FirstLengthMm { get; set; }
    public double SecondLengthMm { get; set; }
    public double WeightBeforeKg { get; set; }
    public double? FirstWeightKg { get; set; }
    public double? SecondWeightKg { get; set; }
    /// <summary>Weight of the material removed by the gap (expected), kg.</summary>
    public double ExpectedLossKg { get; set; }
    /// <summary>What goes to the second piece: cuts, fittings, bolt groups, welds.</summary>
    public List<string> MovedToSecond { get; set; } = new List<string>();
    public BalanceDelta? BalanceDelta { get; set; }
    public bool RolledBack { get; set; }
    public ClashResult? LocalCheck { get; set; }
    public List<string> Warnings { get; set; } = new List<string>();
}

// ------------------------------------------------------------------ joint copy ----

/// <summary>A straight or curved member as the copy tool sees it.</summary>
public sealed class JointMember
{
    public string Guid { get; set; } = "";
    public string Name { get; set; } = "";
    public string Profile { get; set; } = "";
    /// <summary>Tekla PROFILE_TYPE: I, U, L, M (tube), RO…</summary>
    public string ProfileType { get; set; } = "";
    public Point3D Start { get; set; } = new Point3D();
    public Point3D End { get; set; } = new Point3D();
    /// <summary>Section axis along the profile's depth (the part's own Y).</summary>
    public Point3D Up { get; set; } = new Point3D();
    public bool Curved { get; set; }
    /// <summary>Flange width of the section (b), mm; 0 when the backend could not read it.</summary>
    public double FlangeWidthMm { get; set; }
}

/// <summary>An existing joint between A and B, ready to be written again elsewhere.</summary>
public sealed class JointSource
{
    public JointMember A { get; set; } = new JointMember();
    public JointMember B { get; set; } = new JointMember();
    /// <summary>The joint in place, with GUIDs as keys.</summary>
    public JointSpec Joint { get; set; } = new JointSpec();
    public List<string> Warnings { get; set; } = new List<string>();
}

public sealed class JointCopySite
{
    public string PartA { get; set; } = "";
    public string PartAName { get; set; } = "";
    public string PartB { get; set; } = "";
    public string PartBName { get; set; } = "";
    public Point3D At { get; set; } = new Point3D();
    /// <summary>Difference with the validated joint: angle of B, and position of B's end (mm).</summary>
    public double AngleDeviationDeg { get; set; }
    public double PositionDeviationMm { get; set; }
    public bool Mirrored { get; set; }
    /// <summary>planned, copied, already_joined, failed or not_reached.</summary>
    public string Status { get; set; } = "planned";
    public string? Note { get; set; }
    public double? WeightKg { get; set; }
    public List<string> CreatedGuids { get; set; } = new List<string>();
    public int Clashes { get; set; }
}

public sealed class JointCopyResult
{
    public List<string> Summary { get; set; } = new List<string>();
    public List<JointCopySite> Sites { get; set; } = new List<JointCopySite>();
    public int Similar { get; set; }
    public int AlreadyJoined { get; set; }
    public int Copied { get; set; }
    public BalanceDelta? BalanceDelta { get; set; }
    public ClashResult? LocalCheck { get; set; }
    public WriteTarget? Target { get; set; }
    public string Outcome { get; set; } = "";
    public List<string> Warnings { get; set; } = new List<string>();
}
