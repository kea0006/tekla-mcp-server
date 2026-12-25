using System.Collections.Generic;

namespace TeklaMcp.Core.Models;

/// <summary>A joint between two parts, described for reading and checking (nothing is written).</summary>
public sealed class JointReading
{
    public JointReadMember A { get; set; } = new JointReadMember();
    public JointReadMember B { get; set; } = new JointReadMember();
    public List<string> Summary { get; set; } = new List<string>();
    public List<JointReadPlate> Plates { get; set; } = new List<JointReadPlate>();
    public List<JointReadBoltGroup> BoltGroups { get; set; } = new List<JointReadBoltGroup>();
    public List<JointReadWeld> Welds { get; set; } = new List<JointReadWeld>();
    /// <summary>End cuts (fittings) of A and B at the joint.</summary>
    public int EndCuts { get; set; }
    /// <summary>What a reader should look at: an edge distance or a pitch under the minimum, washers, a site weld.</summary>
    public List<string> Findings { get; set; } = new List<string>();
    public List<string> Warnings { get; set; } = new List<string>();
}

public sealed class JointReadMember
{
    public string Guid { get; set; } = "";
    public string Name { get; set; } = "";
    public string Profile { get; set; } = "";
    /// <summary>Flange width of the section, mm; null when not read.</summary>
    public double? FlangeWidthMm { get; set; }
}

public sealed class JointReadPlate
{
    public string Guid { get; set; } = "";
    public string Name { get; set; } = "";
    public string Material { get; set; } = "";
    public string Class { get; set; } = "";
    public double ThicknessMm { get; set; }
    /// <summary>Sides of the smallest rectangle around the outline, along its longest edge (mm).</summary>
    public double LengthMm { get; set; }
    public double WidthMm { get; set; }
    public int OutlinePoints { get; set; }
    public double WeightKg { get; set; }
}

public sealed class JointReadBoltGroup
{
    public int Index { get; set; }
    public double BoltSize { get; set; }
    public string BoltStandard { get; set; } = "";
    public int Count { get; set; }
    /// <summary>Bolt size plus the group's tolerance (mm).</summary>
    public double HoleMm { get; set; }
    public bool HolesOnly { get; set; }
    /// <summary>Washer under the head, and the two washers on the nut side, as Tekla holds them.</summary>
    public bool WasherHead { get; set; }
    public int WashersNut { get; set; }
    public int Nuts { get; set; }
    /// <summary>Parts held by the group: name and GUID.</summary>
    public List<JointReadMember> Parts { get; set; } = new List<JointReadMember>();
    /// <summary>Smallest centre distance between two bolts of the group (mm); null for one bolt.</summary>
    public double? MinPitchMm { get; set; }
    /// <summary>2.2 x d0, not rounded.</summary>
    public double PitchLimitMm { get; set; }
    /// <summary>1.2 x d0, not rounded.</summary>
    public double EdgeLimitMm { get; set; }
    /// <summary>Per plate of the joint held by the group: smallest distance from a bolt centre to the outline.</summary>
    public List<JointReadEdge> Edges { get; set; } = new List<JointReadEdge>();
    public List<Point3D> Positions { get; set; } = new List<Point3D>();
}

public sealed class JointReadEdge
{
    public string PlateGuid { get; set; } = "";
    public string PlateName { get; set; } = "";
    public double MinEdgeMm { get; set; }
    /// <summary>False when a bolt centre is outside the plate's outline.</summary>
    public bool AllInside { get; set; } = true;
}

public sealed class JointReadWeld
{
    public string Main { get; set; } = "";
    public string MainName { get; set; } = "";
    public string Secondary { get; set; } = "";
    public string SecondaryName { get; set; } = "";
    public double SizeAbove { get; set; }
    public double SizeBelow { get; set; }
    public bool Around { get; set; }
}
