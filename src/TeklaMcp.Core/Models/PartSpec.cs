using System.Collections.Generic;
using System.ComponentModel;

namespace TeklaMcp.Core.Models;

/// <summary>
/// Declarative specification for ONE part to create. The same shape covers linear members
/// (beams/columns) and plates, selected by <see cref="Kind"/>. Coordinates are GLOBAL model
/// coordinates in millimetres. Generators build a list of these and submit them in one batch.
/// </summary>
public sealed class PartSpec
{
    /// <summary>
    /// "beam" | "column" | "plate" | "polybeam". A column is a vertical beam (Start below End).
    /// A polybeam follows <see cref="Contour"/>; indices in <see cref="ArcPointIndices"/> mark the
    /// points that are arc midpoints (CHAMFER_ARC_POINT), so a curved member is three points.
    /// </summary>
    [Description("beam, column, plate, or polybeam.")]
    public string Kind { get; set; } = "beam";

    /// <summary>Start point (beam/column). Bottom point for a column.</summary>
    [Description("Global start/bottom point for a beam or column.")]
    public Point3D? Start { get; set; }

    /// <summary>End point (beam/column). Top point for a column.</summary>
    [Description("Global end/top point for a beam or column.")]
    public Point3D? End { get; set; }

    /// <summary>Contour points for a plate (3+ points) or a polybeam (2+ points), in order.</summary>
    [Description("Global contour points: three or more for a plate, two or more for a polybeam.")]
    public List<Point3D> Contour { get; set; } = new List<Point3D>();

    /// <summary>
    /// Polybeam only: zero-based indices into <see cref="Contour"/> of the points that are arc
    /// midpoints. The arc runs through the previous point, this one and the next one.
    /// </summary>
    [Description("Polybeam only: zero-based Contour indices that are arc midpoints.")]
    public List<int> ArcPointIndices { get; set; } = new List<int>();

    /// <summary>Fitting planes cut into the created part right after it is inserted.</summary>
    [Description("Optional fitting planes applied to the created part.")]
    public List<FittingSpec> Fittings { get; set; } = new List<FittingSpec>();

    /// <summary>User-defined attributes written on the created part (declared type respected).</summary>
    [Description("Optional UDA values written on the created part.")]
    public Dictionary<string, string> Udas { get; set; } = new Dictionary<string, string>();

    /// <summary>Profile string, e.g. "HEA300", "IPE200", "PL20*400". For plates, "PL{thickness}".</summary>
    [Description("Tekla profile, e.g. HEA300, IPE200, or PL20*400.")]
    public string Profile { get; set; } = "";

    /// <summary>Material grade, e.g. "S355J2". Empty = model default.</summary>
    [Description("Material grade; empty uses the model default.")]
    public string Material { get; set; } = "";

    /// <summary>Tekla class (string). Empty = model default.</summary>
    [Description("Tekla class; empty uses the model default.")]
    public string Class { get; set; } = "";

    /// <summary>Object name, e.g. "COLUMN". Empty = model default.</summary>
    [Description("Object name; empty uses the model default.")]
    public string Name { get; set; } = "";

    /// <summary>Explicit Tekla Plane/Rotation/Depth positioning; null = model defaults.</summary>
    [Description("Explicit Plane/Rotation/Depth positioning; null uses defaults.")]
    public PartPosition? Position { get; set; }

    /// <summary>
    /// Optional source part GUID whose complete Position is copied before explicit
    /// <see cref="Position"/> fields override it.
    /// </summary>
    [Description("Optional source part GUID whose Position is copied first.")]
    public string? MatchPositionGuid { get; set; }

    /// <summary>Label of this row, so later rows of the same call can point at it (cutTarget, weldTo).</summary>
    [Description("Optional label of this spec; later specs of the same call can name it in cutTarget or weldTo.")]
    public string? RowId { get; set; }

    /// <summary>
    /// kind "cut" only: the part to cut — a GUID, or the RowId of an earlier spec of the same
    /// call. The cut body is a beam (Start/End) or a plate (Contour); it is deleted after the cut.
    /// </summary>
    [Description("kind 'cut' only: GUID or earlier rowId of the part to cut. The cut body (beam Start/End or plate Contour) is removed after cutting.")]
    public string? CutTarget { get; set; }

    /// <summary>Add this part to the assembly of that part (shop joint): a GUID or an earlier RowId.</summary>
    [Description("Optional GUID or earlier rowId: this part is added to that part's assembly as a secondary (shop joint).")]
    public string? WeldTo { get; set; }
}

/// <summary>
/// A fitting plane in GLOBAL coordinates: the plane through <see cref="Origin"/> spanned by
/// <see cref="AxisX"/> and <see cref="AxisY"/>. Tekla keeps the side of the part that holds its
/// reference line and removes the rest.
/// </summary>
public sealed class FittingSpec
{
    /// <summary>A point of the plane.</summary>
    public Point3D Origin { get; set; } = new Point3D();

    /// <summary>First in-plane direction.</summary>
    public Point3D AxisX { get; set; } = new Point3D(1, 0, 0);

    /// <summary>Second in-plane direction (not parallel to AxisX).</summary>
    public Point3D AxisY { get; set; } = new Point3D(0, 0, 1);
}
