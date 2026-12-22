using System.Collections.Generic;

namespace TeklaMcp.Core.Models;

// DTOs behind the fork lot 3 tools: section by plane, structure shift, clearance by rays,
// bolt group from positions. Geometry is global model millimetres unless a field says otherwise.

/// <summary>A part family filter: "name:ARBALETRIER; class:3; name:LIT*" (see CaptureSetup.TryParseFamilies).</summary>
public sealed class PartFilter
{
    public List<PartFamily> Families { get; set; } = new List<PartFamily>();

    /// <summary>An empty filter matches every part.</summary>
    public bool IsEmpty => Families.Count == 0;
}

// ------------------------------------------------------------------ section by plane ----

public sealed class SectionRequest
{
    /// <summary>A point on the plane (global mm).</summary>
    public Point3D Point { get; set; } = new Point3D();

    /// <summary>The plane normal (global); normalized by the backend.</summary>
    public Point3D Normal { get; set; } = new Point3D(0, 1, 0);

    /// <summary>Only these parts (empty = every part).</summary>
    public PartFilter Filter { get; set; } = new PartFilter();

    /// <summary>Cap on parts scanned.</summary>
    public int MaxParts { get; set; } = 5000;
}

/// <summary>One closed loop of a cut, in plane coordinates (u, z).</summary>
public sealed class SectionLoop
{
    /// <summary>The outer polygon of the cut face; false for a hole inside it.</summary>
    public bool Outer { get; set; } = true;

    public List<double[]> Points { get; set; } = new List<double[]>();
}

/// <summary>One part cut by the plane.</summary>
public sealed class SectionPiece
{
    public string Guid { get; set; } = "";
    public string Name { get; set; } = "";
    public string Profile { get; set; } = "";
    public string Class { get; set; } = "";
    public List<SectionLoop> Loops { get; set; } = new List<SectionLoop>();
    public double UMin { get; set; }
    public double UMax { get; set; }
    public double ZMin { get; set; }
    public double ZMax { get; set; }
}

/// <summary>What the backend found; the file, image and summary are made by Core.</summary>
public sealed class SectionScan
{
    public List<SectionPiece> Pieces { get; set; } = new List<SectionPiece>();
    public int ScannedParts { get; set; }
    public bool Truncated { get; set; }
    public List<string> Warnings { get; set; } = new List<string>();
    public string Backend { get; set; } = "";

    /// <summary>"solid-faces" (Tekla Solid.IntersectAllFaces) or "mock-box" (the mock's boxes).</summary>
    public string Source { get; set; } = "";
}

public sealed class SectionSummaryRow
{
    public string Guid { get; set; } = "";
    public string Name { get; set; } = "";
    public string Profile { get; set; } = "";
    public int Loops { get; set; }
    public double UMin { get; set; }
    public double UMax { get; set; }
    public double ZMin { get; set; }
    public double ZMax { get; set; }
}

public sealed class SectionResult
{
    public string Plane { get; set; } = "";
    /// <summary>Global direction of the plane's u axis.</summary>
    public Point3D UAxis { get; set; } = new Point3D();
    /// <summary>Global direction of the plane's z axis (global Z projected on the plane).</summary>
    public Point3D ZAxis { get; set; } = new Point3D();
    public int ScannedParts { get; set; }
    public int CutParts { get; set; }
    public int Loops { get; set; }
    public int Points { get; set; }
    public bool Truncated { get; set; }
    public string? Path { get; set; }
    public string? Format { get; set; }
    /// <summary>Contours in the answer, only when no file path was given (capped).</summary>
    public List<SectionPiece>? Pieces { get; set; }
    public bool PiecesTruncated { get; set; }
    /// <summary>One line per cut part (capped at 200), contours excluded.</summary>
    public List<SectionSummaryRow> Summary { get; set; } = new List<SectionSummaryRow>();
    public bool SummaryTruncated { get; set; }
    public string Source { get; set; } = "";
    public List<string> Warnings { get; set; } = new List<string>();
    public string Backend { get; set; } = "";
    /// <summary>Wall time of the whole call (scan + file + picture), seconds.</summary>
    public double ElapsedSeconds { get; set; }
    public RenderedImage? Image { get; set; }
}

// ------------------------------------------------------------------ structure shift ----

public sealed class ShiftRequest
{
    public Point3D Vector { get; set; } = new Point3D();

    /// <summary>Parts that stay where they are (base plates, anchors…).</summary>
    public PartFilter Fixed { get; set; } = new PartFilter();

    /// <summary>Parts stretched instead of moved: the end that lies further along the vector moves (columns).</summary>
    public PartFilter Stretch { get; set; } = new PartFilter();

    /// <summary>Only parts in this filter are concerned (empty = the whole model).</summary>
    public PartFilter Scope { get; set; } = new PartFilter();

    public bool Apply { get; set; }

    /// <summary>Refuse above this many parts to move or stretch.</summary>
    public int Limit { get; set; } = 5000;
}

/// <summary>A part as the shift planner sees it.</summary>
public sealed class ShiftPart
{
    public string Guid { get; set; } = "";
    public string Name { get; set; } = "";
    public string Class { get; set; } = "";
    public string Type { get; set; } = "";
    public Point3D? Start { get; set; }
    public Point3D? End { get; set; }
    public Box3D? Box { get; set; }
    public double WeightKg { get; set; }
}

/// <summary>A bolt group: the parts it bolts (to-bolt-to first) and its bolt positions.</summary>
public sealed class ShiftBoltGroup
{
    public string Guid { get; set; } = "";
    public List<string> PartGuids { get; set; } = new List<string>();
    public List<Point3D> Positions { get; set; } = new List<Point3D>();
}

/// <summary>A child of a part that does not move by itself when the part is stretched (fitting, cut).</summary>
public sealed class ShiftChild
{
    public string Guid { get; set; } = "";
    public string FatherGuid { get; set; } = "";
    public string Kind { get; set; } = "";
    public Point3D Position { get; set; } = new Point3D();
}

public sealed class ShiftScene
{
    public List<ShiftPart> Parts { get; set; } = new List<ShiftPart>();
    public List<ShiftBoltGroup> BoltGroups { get; set; } = new List<ShiftBoltGroup>();
    public List<ShiftChild> Children { get; set; } = new List<ShiftChild>();
}

public sealed class ShiftStretch
{
    public string Guid { get; set; } = "";
    /// <summary>"start" or "end": the point that moves.</summary>
    public string MovingEnd { get; set; } = "";
}

public sealed class ShiftPlan
{
    public List<string> Moved { get; set; } = new List<string>();
    public List<ShiftStretch> Stretched { get; set; } = new List<ShiftStretch>();
    public List<string> Fixed { get; set; } = new List<string>();
    /// <summary>Bolt groups moved explicitly (several parts, or near the moving end of a stretched part).</summary>
    public List<string> BoltsMoved { get; set; } = new List<string>();
    /// <summary>Single-part bolt groups on a moved part: they follow it, moving them again would move them twice.</summary>
    public List<string> BoltsFollowing { get; set; } = new List<string>();
    public List<string> BoltsStaying { get; set; } = new List<string>();
    /// <summary>Fittings/cuts of stretched parts moved explicitly.</summary>
    public List<string> ChildrenMoved { get; set; } = new List<string>();
    public List<string> Warnings { get; set; } = new List<string>();
}

public sealed class ShiftResult
{
    public WriteResult Write { get; set; } = new WriteResult { Operation = "shift_structure" };
    public Point3D Vector { get; set; } = new Point3D();
    public int PartsMoved { get; set; }
    public int PartsStretched { get; set; }
    public int PartsFixed { get; set; }
    public int BoltGroupsMoved { get; set; }
    public int BoltGroupsFollowing { get; set; }
    public int BoltGroupsStaying { get; set; }
    public int ChildrenMoved { get; set; }
    public double? WeightBeforeKg { get; set; }
    public double? WeightAfterKg { get; set; }
    /// <summary>Bolt groups checked after the shift: every bolt inside the boxes of its parts.</summary>
    public int BoltGroupsChecked { get; set; }
    /// <summary>Bolt groups with a bolt outside the boxes of ALL its parts (box check, not the exact solid).</summary>
    public List<string> BoltCheckFailures { get; set; } = new List<string>();
    public List<string> Warnings { get; set; } = new List<string>();
}

// ------------------------------------------------------------------ clearance ----

public sealed class ClearanceRequest
{
    public PartFilter GroupA { get; set; } = new PartFilter();
    public PartFilter GroupB { get; set; } = new PartFilter();
    /// <summary>Direction the rays go from A towards B (global, default up).</summary>
    public Point3D Direction { get; set; } = new Point3D(0, 0, 1);
    public double StepMm { get; set; } = 100;
    /// <summary>Rays longer than this find nothing (mm).</summary>
    public double MaxDistanceMm { get; set; } = 20000;
    public int MaxSamples { get; set; } = 5000;
    /// <summary>Rays spread across A's real width (measured on A at each sample, edges 3 mm inside) plus one on the axis; the gap starts at A's last exit.</summary>
    public int RaysAcross { get; set; } = 5;
    public int MaxPartsA { get; set; } = 200;
    public int MaxPartsB { get; set; } = 3000;
}

public sealed class ClearanceHit
{
    public double ClearanceMm { get; set; }
    /// <summary>The ray origin on A's centerline.</summary>
    public Point3D At { get; set; } = new Point3D();
    /// <summary>Where the ray leaves A.</summary>
    public Point3D FromPoint { get; set; } = new Point3D();
    /// <summary>Where the ray meets B.</summary>
    public Point3D ToPoint { get; set; } = new Point3D();
    public string PartAGuid { get; set; } = "";
    public string PartAName { get; set; } = "";
    public string PartBGuid { get; set; } = "";
    public string PartBName { get; set; } = "";
}

public sealed class ClearancePartSummary
{
    public string Guid { get; set; } = "";
    public string Name { get; set; } = "";
    public int Samples { get; set; }
    public int SamplesWithHit { get; set; }
    public ClearanceHit? Minimum { get; set; }
    public double? MaximumMm { get; set; }
}

public sealed class ClearanceResult
{
    public ClearanceHit? Minimum { get; set; }
    public List<ClearancePartSummary> PerPart { get; set; } = new List<ClearancePartSummary>();
    public int PartsA { get; set; }
    public int PartsB { get; set; }
    public int Samples { get; set; }
    public int Rays { get; set; }
    public bool Truncated { get; set; }
    public string Source { get; set; } = "";
    public List<string> Warnings { get; set; } = new List<string>();
    public string Backend { get; set; } = "";
    public double ElapsedSeconds { get; set; }
}

// ------------------------------------------------------------------ bolts by positions ----

public sealed class BoltGroupSpec
{
    /// <summary>Wanted bolt positions, global mm (the bolt axis passes through each).</summary>
    public List<Point3D> Positions { get; set; } = new List<Point3D>();

    /// <summary>Bolt axis direction (global), from the head towards the nut.</summary>
    public Point3D Axis { get; set; } = new Point3D(0, 0, 1);

    public string PartToBoltToGuid { get; set; } = "";
    public string PartToBeBoltedGuid { get; set; } = "";
    public List<string> OtherPartGuids { get; set; } = new List<string>();

    public double BoltSize { get; set; } = 20;
    /// <summary>
    /// TDA default for every tool that bolts: class 8.8 galvanised, ISO 4017 / 4032 / 7089, CE marked (EN 15048).
    /// It is in the France catalogue; the ISO 4014 variant starts at M16x65, too long for thin plates.
    /// </summary>
    public const string DefaultStandard = "SB8.8G-EN 15048";

    public string BoltStandard { get; set; } = DefaultStandard;
    public double Tolerance { get; set; } = 2;
    public double CutLength { get; set; } = 100;
    public double ExtraLength { get; set; }

    /// <summary>Tekla's bolt assembly: washer 1 under the head, washers 2 and 3 on the nut side. In the default standard washer 2 is a spring washer (NFE 25515) and washer 3 the flat one (ISO 7089).</summary>
    public bool Washer1 { get; set; }
    public bool Washer2 { get; set; }
    public bool Washer3 { get; set; } = true;
    public bool Nut1 { get; set; } = true;
    public bool Nut2 { get; set; }

    /// <summary>Holes only (no bolt).</summary>
    public bool HolesOnly { get; set; }
}

public sealed class BoltPositionCheck
{
    public int Index { get; set; }
    public Point3D Requested { get; set; } = new Point3D();
    public Point3D? Actual { get; set; }
    public double? DeviationMm { get; set; }
}

public sealed class BoltCreateResult
{
    public WriteResult Write { get; set; } = new WriteResult { Operation = "create_bolt_group" };
    public string? BoltGroupGuid { get; set; }
    /// <summary>The bolt group frame the layout chose: origin, x direction, y direction (global).</summary>
    public Point3D Origin { get; set; } = new Point3D();
    public Point3D XDirection { get; set; } = new Point3D();
    public Point3D YDirection { get; set; } = new Point3D();
    /// <summary>Local (x, y) of each bolt in that frame.</summary>
    public List<double[]> Local { get; set; } = new List<double[]>();
    public List<BoltPositionCheck> Checks { get; set; } = new List<BoltPositionCheck>();
    public double? MaxDeviationMm { get; set; }
    /// <summary>A uniform offset Tekla added and that was corrected by moving the base line once.</summary>
    public Point3D? CorrectedOffset { get; set; }
    public List<string> Warnings { get; set; } = new List<string>();
}

// ------------------------------------------------------------------ curved beam offset ----

public sealed class ArcOffsetPlan
{
    public string Guid { get; set; } = "";
    public double DistanceMm { get; set; }
    /// <summary>"inward" (towards the centre) or "outward".</summary>
    public string Direction { get; set; } = "inward";
    public List<Point3D> Before { get; set; } = new List<Point3D>();
    public List<Point3D> After { get; set; } = new List<Point3D>();
    public Point3D Center { get; set; } = new Point3D();
    public double RadiusBefore { get; set; }
    public double RadiusAfter { get; set; }
    public double? RadiusReadBack { get; set; }
    public WriteResult? Write { get; set; }
    public List<string> Warnings { get; set; } = new List<string>();
}

// ------------------------------------------------------------------ reference models (lot 4) ----

public sealed class ReferenceModelInfo
{
    public int Id { get; set; }
    public string Guid { get; set; } = "";
    public string Title { get; set; } = "";
    public string Filename { get; set; } = "";
    public string? ActiveFilePath { get; set; }
    public Point3D Position { get; set; } = new Point3D();
    public double RotationDeg { get; set; }
    public double Scale { get; set; } = 1;
    public string? Visibility { get; set; }
}

/// <summary>Insert a reference model (File) or move an existing one (ReferenceModelId).</summary>
public sealed class ReferenceModelPlacement
{
    public int? ReferenceModelId { get; set; }
    public string? File { get; set; }
    public string? Title { get; set; }
    public Point3D? Position { get; set; }
    public double? RotationDeg { get; set; }
    public double? Scale { get; set; }
}

/// <summary>A background insertion/placement: poll it with its id.</summary>
public sealed class ReferenceModelJob
{
    public string JobId { get; set; } = "";
    /// <summary>"insert" or "move".</summary>
    public string Kind { get; set; } = "";
    /// <summary>planned (preview), running, done, failed.</summary>
    public string State { get; set; } = "planned";
    public string Outcome { get; set; } = WriteOutcome.Planned;
    public bool Applied { get; set; }
    public string StartedAt { get; set; } = "";
    public string? FinishedAt { get; set; }
    public double ElapsedSeconds { get; set; }
    public ReferenceModelPlacement Request { get; set; } = new ReferenceModelPlacement();
    public ReferenceModelInfo? Before { get; set; }
    public ReferenceModelInfo? After { get; set; }
    public WriteTarget? Target { get; set; }
    public string? Message { get; set; }
    public List<string> Warnings { get; set; } = new List<string>();
    public string Backend { get; set; } = "";
}
