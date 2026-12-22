using System.Collections.Generic;

namespace TeklaMcp.Core.Models;

/// <summary>What <c>tekla_capture_view</c> should capture and what it may do to the view first.</summary>
public sealed class ViewCaptureRequest
{
    /// <summary>Tekla view name (e.g. "3D"). Empty = the active view.</summary>
    public string? ViewName { get; set; }

    /// <summary>Objects to zoom to / highlight / number.</summary>
    public List<string> Guids { get; set; } = new List<string>();

    /// <summary>Use the current Tekla selection as the targets.</summary>
    public bool UseSelection { get; set; }

    /// <summary>Zoom the view to the targets (when there are targets).</summary>
    public bool Zoom { get; set; } = true;

    /// <summary>Colour the targets (temporary representation).</summary>
    public bool Highlight { get; set; } = true;

    /// <summary>With <see cref="Highlight"/>: make every other object semi-transparent.</summary>
    public bool GhostOthers { get; set; } = true;

    /// <summary>Rotate the camera: the same presets / "dx,dy,dz" convention as the schematic view.</summary>
    public string? Direction { get; set; }

    /// <summary>Draw numbers at the targets as temporary graphics (active view only).</summary>
    public bool Labels { get; set; }

    /// <summary>Put camera and colours back after the capture (default).</summary>
    public bool Restore { get; set; } = true;

    public int MaxWidth { get; set; } = 1280;
    public int MaxHeight { get; set; } = 1024;

    /// <summary>jpeg (default, small) | png.</summary>
    public string Format { get; set; } = "jpeg";

    public int MaxTargets { get; set; } = 500;

    /// <summary>Longest wait for Tekla to redraw after a camera/colour change.</summary>
    public int SettleMilliseconds { get; set; } = 2500;

    /// <summary>Frame the view on this global box (mm) instead of on the targets.</summary>
    public Box3D? Box { get; set; }

    /// <summary>Part families to hide for the capture (temporary transparency HIDDEN).</summary>
    public List<PartFamily> Hide { get; set; } = new List<PartFamily>();

    /// <summary>Part families to colour for the capture (temporary state), each with its colour.</summary>
    public List<PartFamily> Colors { get; set; } = new List<PartFamily>();

    /// <summary>Optional clip plane inserted in the view for the capture, removed afterwards.</summary>
    public ClipPlaneSpec? ClipPlane { get; set; }

    /// <summary>
    /// With <see cref="ViewName"/>: bring that view to the front first when it is hidden behind
    /// another view, and make the previously active view active again afterwards.
    /// </summary>
    public bool ActivateView { get; set; }

    /// <summary>
    /// Capture in a temporary 3D view created for the occasion (copied from the named or active
    /// view), closed and deleted afterwards, so the user's views are never touched.
    /// </summary>
    public bool TemporaryView { get; set; }
}

/// <summary>A family of parts picked by name or class, optionally with a colour (capture setup).</summary>
public sealed class PartFamily
{
    /// <summary>"name" or "class" ("material" in the clash check's skipBetween/priority).</summary>
    public string Kind { get; set; } = "name";

    /// <summary>Exact value, case-insensitive; '*' matches any run of characters.</summary>
    public string Pattern { get; set; } = "";

    /// <summary>Colour as #RRGGBB (colour families only).</summary>
    public string? Color { get; set; }

    /// <summary>The spec as written back ("name:POTEAU", "class:3=#FF0000").</summary>
    public override string ToString() => Kind + ":" + Pattern + (Color != null ? "=" + Color : "");
}

/// <summary>A clip plane: a point on it and its normal (global mm), as Tekla's ClipPlane Location/UpVector.</summary>
public sealed class ClipPlaneSpec
{
    public Point3D Point { get; set; } = new Point3D();
    public Point3D Normal { get; set; } = new Point3D();
}

/// <summary>How many parts a hide/colour family matched.</summary>
public sealed class CaptureFamilyCount
{
    /// <summary>"hide" or "color".</summary>
    public string Action { get; set; } = "";
    public string Family { get; set; } = "";
    public int Matched { get; set; }
}

/// <summary>What the user sees of a view: compared before and after a capture with restore=true.</summary>
public sealed class ViewStateSnapshot
{
    public string ViewName { get; set; } = "";

    /// <summary>DISPLAY_3D or DISPLAY_VIEW_PLANE.</summary>
    public string DisplayType { get; set; } = "";
    public ViewCameraInfo? Camera { get; set; }
    public int ClipPlanes { get; set; }
    public string ActiveView { get; set; } = "";
    public List<string> OpenViews { get; set; } = new List<string>();
}

/// <summary>Camera of a Tekla model view as read by <c>ViewCamera.Select()</c>.</summary>
public sealed class ViewCameraInfo
{
    public Point3D Location { get; set; } = new Point3D();

    /// <summary>Direction the camera looks along (global).</summary>
    public Point3D Direction { get; set; } = new Point3D();
    public Point3D Up { get; set; } = new Point3D();

    /// <summary>
    /// Tekla's orthogonal zoom factor. The API documents meters per pixel; live values
    /// (Tekla 2023) look like millimetres per pixel — treat it as a relative measure.
    /// </summary>
    public double ZoomFactor { get; set; }
    public double FieldOfView { get; set; }
    public bool Perspective { get; set; }
}

/// <summary>One numbered/highlighted target on a capture.</summary>
public sealed class CaptureLegendEntry
{
    public string Label { get; set; } = "";
    public string Guid { get; set; } = "";
    public int Id { get; set; }
    public string Type { get; set; } = "";
    public string Name { get; set; } = "";
    public string Profile { get; set; } = "";
}

/// <summary>Result of <c>tekla_capture_view</c>.</summary>
public sealed class ViewCaptureResult
{
    public bool Captured { get; set; }
    public string Backend { get; set; } = "";

    /// <summary>"tekla-viewport" (pixels rendered by Tekla) or "mock-schematic" (mock stand-in).</summary>
    public string Source { get; set; } = "";

    public string? ViewName { get; set; }
    public string? ActiveViewName { get; set; }

    /// <summary>Model views currently open in Tekla.</summary>
    public List<string> OpenViews { get; set; } = new List<string>();

    public int Width { get; set; }
    public int Height { get; set; }
    public string MimeType { get; set; } = "";

    /// <summary>Camera at capture time (after any zoom/rotation, before restore).</summary>
    public ViewCameraInfo? Camera { get; set; }

    public int TargetsRequested { get; set; }
    public int TargetsFound { get; set; }
    public List<string> MissingGuids { get; set; } = new List<string>();

    public bool CameraChanged { get; set; }
    public bool CameraRestored { get; set; }
    public bool HighlightApplied { get; set; }
    public bool HighlightCleared { get; set; }
    public bool LabelsDrawn { get; set; }
    public bool LabelsCleared { get; set; }

    /// <summary>True when the view stopped changing before the settle budget ran out.</summary>
    public bool Settled { get; set; }
    public long CaptureMilliseconds { get; set; }

    public List<CaptureLegendEntry> Legend { get; set; } = new List<CaptureLegendEntry>();

    /// <summary>Hide/colour families with what each matched.</summary>
    public List<CaptureFamilyCount> Families { get; set; } = new List<CaptureFamilyCount>();
    public int HiddenObjects { get; set; }
    public int ColoredObjects { get; set; }

    /// <summary>Parts examined to resolve the families.</summary>
    public int FamilyScanObjects { get; set; }

    public bool ClipPlaneApplied { get; set; }
    public bool ClipPlaneRemoved { get; set; }

    /// <summary>The named view was brought to the front (activateView).</summary>
    public bool ViewActivated { get; set; }
    public bool ActiveViewRestored { get; set; }

    /// <summary>Name of the temporary view captured in (temporaryView), when one was created.</summary>
    public string? TemporaryView { get; set; }
    public bool TemporaryViewRemoved { get; set; }

    /// <summary>The view was switched between plane and 3D for the capture (direction on a plane view).</summary>
    public bool DisplayTypeChanged { get; set; }
    public bool DisplayTypeRestored { get; set; }

    /// <summary>The user's view before the capture and after the restore (live backend, restore=true).</summary>
    public ViewStateSnapshot? ViewStateBefore { get; set; }
    public ViewStateSnapshot? ViewStateAfter { get; set; }

    /// <summary>True when before and after match; null when not compared.</summary>
    public bool? ViewIdentical { get; set; }

    /// <summary>What differs between before and after, when something does.</summary>
    public List<string> ViewDifferences { get; set; } = new List<string>();

    /// <summary>Differences that do not show on screen (e.g. an orthogonal camera moved along its line of sight).</summary>
    public List<string> ViewNotes { get; set; } = new List<string>();

    /// <summary>How many tries it took to put the camera back (0 = not needed).</summary>
    public int CameraRestoreAttempts { get; set; }

    /// <summary>How many tries it took for the zoom/rotation to show in the view (0 = none asked).</summary>
    public int CameraApplyAttempts { get; set; }

    /// <summary>Zoom (mm/px) that frames the requested box in the captured window, when a box was zoomed to.</summary>
    public double? ExpectedZoomFactor { get; set; }

    /// <summary>Zoom Tekla actually ended at after framing.</summary>
    public double? ObtainedZoomFactor { get; set; }

    public string? Message { get; set; }
    public List<string> Warnings { get; set; } = new List<string>();

    /// <summary>The picture. Tools send it as an MCP image block and null it before serializing.</summary>
    public RenderedImage? Image { get; set; }
}
