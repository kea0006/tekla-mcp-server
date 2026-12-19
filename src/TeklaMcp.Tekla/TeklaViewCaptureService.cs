using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using TeklaMcp.Core;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Rendering;
using TS = Tekla.Structures;
using TSG = Tekla.Structures.Geometry3d;
using TSM = Tekla.Structures.Model;
using TSMUI = Tekla.Structures.Model.UI;

namespace TeklaMcp.Tekla;

/// <summary>
/// Live half of <c>tekla_capture_view</c>. Orchestrates the Open API side — which view, camera
/// (<c>ViewCamera</c>), zoom (<c>ViewHandler.ZoomToBoundingBox</c>), temporary colours
/// (<c>ModelObjectVisualization</c>), numbers (<c>GraphicsDrawer.DrawText</c>) — around the pixel
/// copy in <see cref="TeklaWindowCapture"/>, and puts the user's view back afterwards.
///
/// Verified live (Tekla 2023, 2026-09-29): <c>ViewHandler.GetVisibleViews()</c> lists every open
/// view (covered ones too); <c>View.Name</c> is the bare name ("3D") while the window title is
/// "View 4 - 3D"; <c>ViewCamera.DirectionVector</c> is the direction the camera looks along.
/// The mutating calls (camera Modify, ZoomToBoundingBox, temporary states, DrawText and their
/// restore) are TODO(windows) until exercised on a live model — see docs/tekla-api-notes.md.
/// </summary>
public sealed partial class TeklaModelService
{
    private sealed class CameraState
    {
        public TSG.Point Location = new TSG.Point();
        public TSG.Vector Direction = new TSG.Vector();
        public TSG.Vector Up = new TSG.Vector();
        public double ZoomFactor;
        public double FieldOfView;

        public static CameraState From(TSMUI.ViewCamera camera) => new CameraState
        {
            Location = new TSG.Point(camera.Location),
            Direction = new TSG.Vector(camera.DirectionVector),
            Up = new TSG.Vector(camera.UpVector),
            ZoomFactor = camera.ZoomFactor,
            FieldOfView = camera.FieldOfView,
        };

        public void ApplyTo(TSMUI.ViewCamera camera)
        {
            camera.Location = new TSG.Point(Location);
            camera.DirectionVector = new TSG.Vector(Direction);
            camera.UpVector = new TSG.Vector(Up);
            camera.ZoomFactor = ZoomFactor;
            camera.FieldOfView = FieldOfView;
        }
    }

    public ViewCaptureResult CaptureView(ViewCaptureRequest request)
    {
        request = request ?? new ViewCaptureRequest();
        var result = new ViewCaptureResult { Backend = BackendName, Source = "tekla-viewport" };
        var clock = Stopwatch.StartNew();
        try
        {
            var model = GetConnectedModel();
            InGlobalWorkPlane(model, () =>
            {
                CaptureCore(model, request, result);
                return true;
            });
        }
        catch (Exception ex)
        {
            result.Message = ErrorText.Flatten(ex);
        }
        result.CaptureMilliseconds = clock.ElapsedMilliseconds;
        return result;
    }

    /// <summary>Everything a capture changed, so the finally block can put it back.</summary>
    private sealed class CaptureSession
    {
        public TSMUI.View? View;
        public TSMUI.ViewCamera? Camera;
        public CameraState? Saved;
        /// <summary>The same camera as read back by ReadCamera: what the restore must reach again.</summary>
        public ViewCameraInfo? SavedInfo;
        public bool Ghosted;
        public TSMUI.View.DisplayOrientationType? OriginalDisplayType;
        public TSMUI.ClipPlane? ClipPlane;
        public TSMUI.View? PreviouslyActiveView;
        public IntPtr PreviousFrame;
        public IntPtr MdiClient;
        public TSMUI.View? TemporaryView;
        public string ModelPath = "";
    }

    private static void CaptureCore(TSM.Model model, ViewCaptureRequest request, ViewCaptureResult result)
    {
        var session = new CaptureSession();
        try { session.ModelPath = model.GetInfo().ModelPath ?? ""; }
        catch { /* the window lookup falls back to the only Tekla window */ }

        // --- which view, which window ------------------------------------------------------
        var views = ReadVisibleViews();
        result.OpenViews = views.Select(v => v.Name ?? "").ToList();
        if (views.Count == 0)
        {
            result.Message = "No model view is open in Tekla.";
            return;
        }

        var window = TeklaWindowCapture.Find(session.ModelPath, out var windowError);
        if (window == null)
        {
            result.Message = windowError;
            return;
        }
        if (window.Minimized)
        {
            result.Message = "The Tekla window is minimized. Ask the user to restore it, then capture again.";
            return;
        }
        if (window.Views.Count == 0)
        {
            result.Message = windowError.Length > 0 ? windowError : "No model-view windows were found inside Tekla.";
            return;
        }
        session.MdiClient = window.MdiClient;

        var activeWindow = window.Active;
        var activeView = activeWindow == null ? null : views.FirstOrDefault(v => TeklaWindowCapture.TitleMatches(activeWindow.Title, v.Name));
        result.ActiveViewName = activeView?.Name ?? activeWindow?.Title;
        session.PreviousFrame = activeWindow?.Frame ?? IntPtr.Zero;
        session.PreviouslyActiveView = activeView;

        TSMUI.View? namedView = null;
        if (!string.IsNullOrWhiteSpace(request.ViewName))
        {
            var name = request.ViewName!.Trim();
            namedView = views.FirstOrDefault(v => string.Equals((v.Name ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase));
            if (namedView == null)
            {
                result.Message = "View '" + name + "' is not open. Open views: " + OpenViewList(result) + ".";
                return;
            }
        }

        // The view whose state the user sees and that must come back identical.
        var userView = request.TemporaryView ? activeView : (namedView ?? activeView);
        if (request.Restore && userView != null)
            result.ViewStateBefore = ReadViewState(userView, session.ModelPath);

        Bitmap? shot = null;
        try
        {
            TSMUI.View? view;
            TeklaWindowCapture.ViewWindow? viewWindow;
            if (request.TemporaryView)
            {
                var baseView = namedView ?? activeView ?? views[0];
                if (!OpenTemporaryView(baseView, session, result, out view, out viewWindow)) return;
                // Tekla fits a freshly opened view to its work area asynchronously; a zoom sent before
                // that lands is undone (field report, kea.6: box ignored, zoomFactor 71). Let it settle.
                TeklaWindowCapture.CaptureSettled(viewWindow.Surface, null, 3000, 300, out _, out _, out _)?.Dispose();
            }
            else if (namedView == null)
            {
                view = activeView;
                viewWindow = activeWindow;
                if (viewWindow == null)
                {
                    result.Message = "Tekla reports no active model view. Pass viewName (open views: " + OpenViewList(result) + ").";
                    return;
                }
            }
            else
            {
                view = namedView;
                var match = namedView;
                viewWindow = window.Views
                    .Where(w => TeklaWindowCapture.TitleMatches(w.Title, match.Name))
                    .OrderByDescending(w => w.Active)
                    .FirstOrDefault();
                if (viewWindow == null)
                {
                    result.Message = "View '" + match.Name + "' is open in Tekla but its window was not found (window titles: " +
                                     string.Join(", ", window.Views.Select(w => "'" + w.Title + "'")) + ").";
                    return;
                }
                if (viewWindow.Covered && request.ActivateView)
                    viewWindow = ActivateHiddenView(namedView, viewWindow, session, result);
            }
            result.ViewName = view?.Name ?? viewWindow.Title;
            session.View = view;

            if (viewWindow.Minimized)
            {
                result.Message = "View '" + result.ViewName + "' is minimized inside Tekla. Ask the user to restore it.";
                return;
            }
            if (viewWindow.Covered)
            {
                result.Message = "View '" + result.ViewName + "' is open but hidden behind '" + viewWindow.CoveredBy +
                                 "'. Only a view visible on screen can be captured: pass activateView=true to bring it " +
                                 "forward for the capture (the active view is restored afterwards), temporaryView=true to " +
                                 "capture in a temporary view, or ask the user to tile the view windows. Active view: '" +
                                 result.ActiveViewName + "'.";
                return;
            }

            // --- targets and families ----------------------------------------------------------
            var targets = ResolveCaptureTargets(model, request, result);
            var families = request.Hide.Count + request.Colors.Count > 0
                ? ResolveFamilies(model, request, result)
                : null;
            var wantsDirection = !string.IsNullOrWhiteSpace(request.Direction);
            var needsView = wantsDirection || request.Box != null || families != null || request.ClipPlane != null ||
                            (targets.Count > 0 && (request.Zoom || request.Highlight || request.Labels));
            if (needsView && view == null)
            {
                result.Message = "The window '" + viewWindow.Title + "' could not be matched to a Tekla view, so the camera and " +
                                 "colours cannot be changed. Capture without guids/direction/box/hide/color/clipPlane, or pass viewName.";
                return;
            }

            ViewProjection? projection = null;
            if (wantsDirection && !ViewProjection.TryCreate(request.Direction, out projection, out var directionError))
            {
                result.Message = directionError;
                return;
            }

            var legendBoxes = new List<(CaptureLegendEntry Entry, Box3D? Box)>();
            var budget = SchematicSolidBudget;
            for (var i = 0; i < targets.Count; i++)
            {
                var (mo, info) = targets[i];
                var item = ReadSchematicItem(mo, info, ref budget);
                var entry = new CaptureLegendEntry
                {
                    Label = (i + 1).ToString(CultureInfo.InvariantCulture),
                    Guid = info.Guid,
                    Id = info.Id,
                    Type = info.Type,
                    Name = info.Name,
                    Profile = info.Profile,
                };
                legendBoxes.Add((entry, item == null ? null : SchematicSceneTools.BoundsOf(item)));
                result.Legend.Add(entry);
            }

            // --- change the view, capture ------------------------------------------------------
            long? baseline = null;
            if (needsView && view != null)
            {
                using (var before = TeklaWindowCapture.Capture(viewWindow.Surface, out _))
                    if (before != null) baseline = TeklaWindowCapture.Fingerprint(before, out _);

                try { if (view.Select()) session.OriginalDisplayType = view.DisplayType; }
                catch { /* the display type is then not restored; the comparison says so */ }

                session.Camera = new TSMUI.ViewCamera { View = view };
                if (session.Camera.Select())
                {
                    session.Saved = CameraState.From(session.Camera);
                    session.SavedInfo = ReadCamera(view);
                }
                else
                {
                    result.Warnings.Add("The view camera could not be read; it cannot be restored if it changes.");
                }
            }

            if (projection != null && view != null && session.Camera != null)
            {
                if (view.DisplayType != TSMUI.View.DisplayOrientationType.DISPLAY_3D)
                {
                    // A plane view cannot rotate: switch it to 3D for the capture, back afterwards.
                    // TODO(windows): verify View.Modify() switches DisplayType on a visible view.
                    view.DisplayType = TSMUI.View.DisplayOrientationType.DISPLAY_3D;
                    if (view.Modify()) result.DisplayTypeChanged = true;
                    else result.Warnings.Add("'" + view.Name + "' is a plane view and Tekla refused to switch it to 3D, so " +
                                             "direction was ignored.");
                }
                if (view.DisplayType == TSMUI.View.DisplayOrientationType.DISPLAY_3D && result.DisplayTypeChanged)
                    session.Camera.Select();
            }

            Box3D? zoomBox = request.Box;
            if (zoomBox == null && targets.Count > 0 && request.Zoom)
            {
                zoomBox = UnionBox(legendBoxes.Select(l => l.Box));
                if (zoomBox != null)
                {
                    var size = Math.Max(zoomBox.Max.X - zoomBox.Min.X,
                        Math.Max(zoomBox.Max.Y - zoomBox.Min.Y, zoomBox.Max.Z - zoomBox.Min.Z));
                    zoomBox = SchematicSceneTools.Expand(zoomBox, Math.Max(500, size * 0.15));
                }
                else
                {
                    result.Warnings.Add("None of the targets has readable geometry, so the view was not zoomed.");
                }
            }

            var rotate = projection != null && view != null && session.Camera != null &&
                         view.DisplayType == TSMUI.View.DisplayOrientationType.DISPLAY_3D;
            if (view != null && (rotate || zoomBox != null))
            {
                var framingWarnings = new List<string>();
                bool ApplyFraming()
                {
                    framingWarnings.Clear();
                    var rotated = false;
                    if (rotate)
                    {
                        var camera = new TSMUI.ViewCamera { View = view };
                        camera.Select();
                        // TODO(windows): verify that Modify() keeps the target in view after a rotation.
                        camera.DirectionVector = new TSG.Vector(projection!.Forward.X, projection.Forward.Y, projection.Forward.Z);
                        camera.UpVector = new TSG.Vector(projection.Up.X, projection.Up.Y, projection.Up.Z);
                        rotated = camera.Modify();
                        if (rotated) result.CameraChanged = true;
                        else framingWarnings.Add("Tekla refused the camera rotation (ViewCamera.Modify returned false).");
                    }
                    var box = zoomBox;
                    if (box == null && rotated && view.WorkArea != null)
                        box = new Box3D(ToPoint3D(view.WorkArea.MinPoint), ToPoint3D(view.WorkArea.MaxPoint));
                    if (box != null)
                    {
                        if (TSMUI.ViewHandler.ZoomToBoundingBox(view, new TSG.AABB(ToPoint(box.Min), ToPoint(box.Max))))
                            result.CameraChanged = true;
                        else
                            framingWarnings.Add("Tekla refused ZoomToBoundingBox.");
                    }
                    return true;
                }

                // Apply, read the camera back, and apply again while it still shows the camera from
                // before (a view Tekla is still opening undoes an early zoom).
                var framing = CaptureSetup.Retry(
                    new List<Func<bool>> { ApplyFraming, ApplyFraming, ApplyFraming },
                    () => ReadCamera(view),
                    now => session.SavedInfo != null && now != null &&
                           CaptureSetup.CompareCamera(session.SavedInfo, now).Count == 0
                        ? new List<string> { "camera unchanged" }
                        : new List<string>(),
                    () => System.Threading.Thread.Sleep(300));
                result.CameraApplyAttempts = framing.Attempts;
                result.Warnings.AddRange(framingWarnings);
                if (!framing.Reached)
                    result.Warnings.Add("The camera did not change after " + framing.Attempts + " tries of zoom/rotation: " +
                                        "the view may already have been framed that way, or Tekla ignored the change.");
                if (zoomBox != null && framing.Last != null && !framing.Last.Perspective)
                {
                    var area = TeklaWindowCapture.ClientArea(viewWindow.Surface);
                    result.ExpectedZoomFactor = CaptureSetup.ExpectedZoom(zoomBox, framing.Last.Direction, framing.Last.Up, area.Width, area.Height);
                    if (result.ExpectedZoomFactor != null) result.ExpectedZoomFactor = Math.Round(result.ExpectedZoomFactor.Value, 2);
                    result.ObtainedZoomFactor = framing.Last.ZoomFactor;
                    var mismatch = CaptureSetup.ZoomMismatch(result.ExpectedZoomFactor, result.ObtainedZoomFactor);
                    if (mismatch != null) result.Warnings.Add(mismatch);
                }
            }

            if (targets.Count > 0 && request.Highlight && request.GhostOthers)
                session.Ghosted = TSMUI.ModelObjectVisualization.SetTransparencyForAll(TSMUI.TemporaryTransparency.SEMITRANSPARENT);

            if (families != null)
            {
                // Hide first: SetTransparency also resets the colour of the objects it touches.
                if (families.Hidden.Count > 0)
                {
                    if (TSMUI.ModelObjectVisualization.SetTransparency(families.Hidden, TSMUI.TemporaryTransparency.HIDDEN))
                        result.HiddenObjects = families.Hidden.Count;
                    else
                        result.Warnings.Add("Tekla refused to hide " + families.Hidden.Count + " parts (ModelObjectVisualization.SetTransparency).");
                }
                foreach (var group in families.Colored)
                {
                    CaptureSetup.ToRgb01(group.Key, out var r, out var g, out var b);
                    if (TSMUI.ModelObjectVisualization.SetTemporaryState(group.Value, new TSMUI.Color(r, g, b, 1.0)))
                        result.ColoredObjects += group.Value.Count;
                    else
                        result.Warnings.Add("Tekla refused to colour " + group.Value.Count + " parts " + group.Key + ".");
                }
            }

            if (targets.Count > 0 && request.Highlight)
            {
                // TODO(windows): verify the temporary states survive the redraw after a zoom.
                var ids = targets.Select(t => t.Mo.Identifier).ToList();
                if (TSMUI.ModelObjectVisualization.SetTemporaryState(ids, new TSMUI.Color(1.0, 0.0, 0.0, 1.0)))
                    result.HighlightApplied = true;
                else
                    result.Warnings.Add("Tekla refused the temporary highlight (ModelObjectVisualization.SetTemporaryState).");
            }

            if (request.ClipPlane != null && view != null)
            {
                // TODO(windows): verify which side of UpVector Tekla removes.
                var plane = new TSMUI.ClipPlane
                {
                    View = view,
                    Location = ToPoint(request.ClipPlane.Point),
                    UpVector = new TSG.Vector(request.ClipPlane.Normal.X, request.ClipPlane.Normal.Y, request.ClipPlane.Normal.Z),
                };
                if (plane.Insert())
                {
                    session.ClipPlane = plane;
                    result.ClipPlaneApplied = true;
                }
                else
                {
                    result.Warnings.Add("Tekla refused the clip plane (ClipPlane.Insert returned false).");
                }
            }

            if (targets.Count > 0 && request.Labels)
            {
                if (!viewWindow.Active)
                {
                    result.Warnings.Add("Numbers are drawn by Tekla only in the ACTIVE view; '" + result.ViewName +
                                        "' is not active, so no numbers were drawn (the legend still lists the targets).");
                }
                else
                {
                    // TODO(windows): verify DrawText placement and that RedrawView removes it.
                    var drawer = new TSMUI.GraphicsDrawer();
                    var color = new TSMUI.Color(0.75, 0.0, 0.0);
                    foreach (var (entry, box) in legendBoxes)
                    {
                        if (box == null) continue;
                        var center = new TSG.Point((box.Min.X + box.Max.X) / 2, (box.Min.Y + box.Max.Y) / 2, (box.Min.Z + box.Max.Z) / 2);
                        if (drawer.DrawText(center, entry.Label, color)) result.LabelsDrawn = true;
                    }
                }
            }

            var changed = result.CameraChanged || result.HighlightApplied || session.Ghosted || result.LabelsDrawn ||
                          result.HiddenObjects > 0 || result.ColoredObjects > 0 || result.ClipPlaneApplied ||
                          result.DisplayTypeChanged || result.ViewActivated || result.TemporaryView != null;
            string captureError;
            shot = changed
                ? CaptureSettled(viewWindow.Surface, baseline, request.SettleMilliseconds, result, out captureError)
                : TeklaWindowCapture.Capture(viewWindow.Surface, out captureError);
            if (!changed && shot != null) result.Settled = true;
            if (shot == null)
            {
                result.Message = captureError;
                return;
            }

            TeklaWindowCapture.Fingerprint(shot, out var uniform);
            if (uniform)
                result.Warnings.Add("The captured frame is a single colour: the view may be empty, not yet drawn, or not " +
                                    "rendered by the graphics driver for capture.");

            if (view != null) result.Camera = ReadCamera(view);
            result.Image = TeklaWindowCapture.Encode(shot, request.MaxWidth, request.MaxHeight, request.Format);
            result.Width = result.Image.Width;
            result.Height = result.Image.Height;
            result.MimeType = result.Image.MimeType;
            result.Captured = true;
        }
        finally
        {
            shot?.Dispose();
            if (request.Restore)
            {
                RestoreView(session, result);
            }
            else
            {
                // Our own temporary view never stays, whatever restore says.
                CloseTemporaryView(session, result);
                if (result.CameraChanged || result.HighlightApplied || session.Ghosted || result.LabelsDrawn ||
                    result.HiddenObjects > 0 || result.ColoredObjects > 0 || result.ClipPlaneApplied || result.DisplayTypeChanged)
                    result.Warnings.Add("restore=false: the view stays as captured (zoom, colours, hidden parts, clip plane, " +
                                        "3D display) for the user. Temporary colours and numbers disappear when Tekla redraws the view.");
            }

            if (request.Restore && result.ViewStateBefore != null && userView != null)
            {
                try
                {
                    result.ViewStateAfter = ReadViewState(userView, session.ModelPath);
                    result.ViewDifferences = CaptureSetup.Compare(result.ViewStateBefore, result.ViewStateAfter, out var viewNotes);
                    result.ViewNotes = viewNotes;
                    result.ViewIdentical = result.ViewDifferences.Count == 0;
                    if (result.ViewIdentical == false)
                        result.Warnings.Add("The view was not put back exactly: " + string.Join("; ", result.ViewDifferences) + ".");
                }
                catch (Exception ex)
                {
                    result.Warnings.Add("Could not read the view back after the restore: " + ErrorText.Flatten(ex));
                }
            }
        }
    }

    private static List<TSMUI.View> ReadVisibleViews()
    {
        var views = new List<TSMUI.View>();
        var enumerator = TSMUI.ViewHandler.GetVisibleViews();
        while (enumerator.MoveNext())
            if (enumerator.Current != null) views.Add(enumerator.Current);
        return views;
    }

    /// <summary>Display type, camera, clip planes of one view, plus Tekla's active and open views.</summary>
    private static ViewStateSnapshot ReadViewState(TSMUI.View view, string modelPath)
    {
        var state = new ViewStateSnapshot { ViewName = view.Name ?? "" };
        try { if (view.Select()) state.DisplayType = view.DisplayType.ToString(); }
        catch { state.DisplayType = "unreadable"; }
        state.Camera = ReadCamera(view);
        try { state.ClipPlanes = view.GetClipPlanes()?.Count ?? 0; }
        catch { state.ClipPlanes = -1; }
        state.OpenViews = ReadVisibleViews().Select(v => v.Name ?? "").ToList();
        var window = TeklaWindowCapture.Find(modelPath, out _);
        state.ActiveView = window?.Active?.Title ?? "";
        return state;
    }

    /// <summary>
    /// activateView: bring a covered view forward — <c>ViewHandler.SetActiveView</c> where the
    /// Tekla version has it (2024+, looked up at run time because the 2021 baseline lacks it),
    /// else MDI activation of its window — and wait for it to be on top.
    /// </summary>
    private static TeklaWindowCapture.ViewWindow ActivateHiddenView(
        TSMUI.View view, TeklaWindowCapture.ViewWindow viewWindow, CaptureSession session, ViewCaptureResult result)
    {
        if (!TrySetActiveView(view))
            TeklaWindowCapture.ActivateMdiChild(session.MdiClient, viewWindow.Frame);

        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 2000)
        {
            System.Threading.Thread.Sleep(150);
            var refreshed = TeklaWindowCapture.Find(session.ModelPath, out _);
            var current = refreshed?.Views.FirstOrDefault(w => w.Frame == viewWindow.Frame);
            if (current != null && !current.Covered)
            {
                result.ViewActivated = true;
                return current;
            }
        }
        result.Warnings.Add("activateView: '" + view.Name + "' did not come to the front within 2 s.");
        return viewWindow;
    }

    private static bool TrySetActiveView(TSMUI.View? view)
    {
        if (view == null) return false;
        try
        {
            var method = typeof(TSMUI.ViewHandler).GetMethod("SetActiveView",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, null,
                new[] { typeof(TSMUI.View) }, null);
            return method != null && method.Invoke(null, new object[] { view }) is bool ok && ok;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// temporaryView: a 3D copy of <paramref name="baseView"/> (coordinate systems, work area,
    /// depths, filter, representation), inserted, opened and found on screen. The finally block
    /// closes and deletes it. TODO(windows): verify Insert/ShowView/HideView/Delete live.
    /// </summary>
    private static bool OpenTemporaryView(
        TSMUI.View baseView, CaptureSession session, ViewCaptureResult result,
        out TSMUI.View? view, out TeklaWindowCapture.ViewWindow viewWindow)
    {
        view = null;
        viewWindow = new TeklaWindowCapture.ViewWindow();
        try { baseView.Select(); } catch { /* copy what the enumerator gave */ }

        var name = "MCP_CAPTURE_" + DateTime.Now.ToString("HHmmssfff", CultureInfo.InvariantCulture);
        var temp = new TSMUI.View
        {
            Name = name,
            ViewCoordinateSystem = baseView.ViewCoordinateSystem,
            DisplayCoordinateSystem = baseView.DisplayCoordinateSystem,
            WorkArea = baseView.WorkArea,
            ViewDepthUp = baseView.ViewDepthUp,
            ViewDepthDown = baseView.ViewDepthDown,
            DisplayType = TSMUI.View.DisplayOrientationType.DISPLAY_3D,
        };
        try { temp.ViewFilter = baseView.ViewFilter; } catch { }
        try { temp.CurrentRepresentation = baseView.CurrentRepresentation; } catch { }
        try { temp.VisibilitySettings = baseView.VisibilitySettings; } catch { }

        if (!temp.Insert())
        {
            result.Message = "Tekla refused to create the temporary view (View.Insert returned false). Capture without " +
                             "temporaryView, or with activateView=true.";
            return false;
        }
        session.TemporaryView = temp;
        result.TemporaryView = name;
        if (!TSMUI.ViewHandler.ShowView(temp))
        {
            result.Message = "Tekla created the temporary view but refused to open it (ViewHandler.ShowView returned false). " +
                             "It was deleted again. Capture without temporaryView, or with activateView=true.";
            return false;
        }

        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 4000)
        {
            System.Threading.Thread.Sleep(200);
            var window = TeklaWindowCapture.Find(session.ModelPath, out _);
            var found = window?.Views.FirstOrDefault(w => TeklaWindowCapture.TitleMatches(w.Title, name));
            if (found != null)
            {
                view = temp;
                viewWindow = found;
                return true;
            }
        }
        result.Message = "The temporary view '" + name + "' was opened but its window did not appear within 4 s. It was " +
                         "closed and deleted again.";
        return false;
    }

    private static void CloseTemporaryView(CaptureSession session, ViewCaptureResult result)
    {
        if (session.TemporaryView == null) return;
        try
        {
            if (session.TemporaryView.IsVisible()) TSMUI.ViewHandler.HideView(session.TemporaryView);
        }
        catch (Exception ex)
        {
            result.Warnings.Add("Could not close the temporary view: " + ErrorText.Flatten(ex));
        }
        try
        {
            result.TemporaryViewRemoved = session.TemporaryView.Delete();
            if (!result.TemporaryViewRemoved)
                result.Warnings.Add("Tekla refused to delete the temporary view '" + result.TemporaryView + "'; delete it by hand.");
        }
        catch (Exception ex)
        {
            result.Warnings.Add("Could not delete the temporary view '" + result.TemporaryView + "': " + ErrorText.Flatten(ex));
        }
        session.TemporaryView = null;
        ReactivatePreviousView(session, result, onlyIfChanged: true);
    }

    private static void ReactivatePreviousView(CaptureSession session, ViewCaptureResult result, bool onlyIfChanged)
    {
        if (session.PreviousFrame == IntPtr.Zero) return;
        try
        {
            if (onlyIfChanged)
            {
                var now = TeklaWindowCapture.Find(session.ModelPath, out _);
                if (now?.Active?.Frame == session.PreviousFrame) return;
            }
            if (!TrySetActiveView(session.PreviouslyActiveView))
                TeklaWindowCapture.ActivateMdiChild(session.MdiClient, session.PreviousFrame);
            System.Threading.Thread.Sleep(150);
            var after = TeklaWindowCapture.Find(session.ModelPath, out _);
            result.ActiveViewRestored = after?.Active?.Frame == session.PreviousFrame;
            if (!result.ActiveViewRestored)
                result.Warnings.Add("The previously active view could not be made active again.");
        }
        catch (Exception ex)
        {
            result.Warnings.Add("Could not re-activate the previous view: " + ErrorText.Flatten(ex));
        }
    }

    /// <summary>Puts back, in order: colours, clip plane, display type, camera, numbers, temporary view, active view.</summary>
    private static void RestoreView(CaptureSession session, ViewCaptureResult result)
    {
        var view = session.View;
        if (result.HighlightApplied || session.Ghosted || result.HiddenObjects > 0 || result.ColoredObjects > 0)
        {
            try { result.HighlightCleared = TSMUI.ModelObjectVisualization.ClearAllTemporaryStates(); }
            catch (Exception ex) { result.Warnings.Add("Could not clear the temporary colours: " + ErrorText.Flatten(ex)); }
        }
        if (session.ClipPlane != null)
        {
            try
            {
                result.ClipPlaneRemoved = session.ClipPlane.Delete();
                if (!result.ClipPlaneRemoved) result.Warnings.Add("Tekla refused to remove the clip plane (ClipPlane.Delete returned false).");
            }
            catch (Exception ex) { result.Warnings.Add("Could not remove the clip plane: " + ErrorText.Flatten(ex)); }
        }

        if (session.TemporaryView == null && view != null && session.OriginalDisplayType.HasValue)
        {
            // Restores the display type whatever changed it: our 3D switch, or Tekla turning a 3D view
            // into a plane view after a straight-down camera (field report, lot 2).
            try
            {
                if (view.Select() && view.DisplayType != session.OriginalDisplayType.Value)
                {
                    result.DisplayTypeChanged = true;
                    view.DisplayType = session.OriginalDisplayType.Value;
                    result.DisplayTypeRestored = view.Modify();
                    if (!result.DisplayTypeRestored)
                        result.Warnings.Add("Tekla refused to put the display type of '" + view.Name + "' back to " +
                                            session.OriginalDisplayType.Value + ".");
                    else if (session.Camera != null) session.Camera.Select();
                }
            }
            catch (Exception ex) { result.Warnings.Add("Could not restore the display type: " + ErrorText.Flatten(ex)); }
        }

        if (result.LabelsDrawn && view != null && session.TemporaryView == null)
        {
            try { result.LabelsCleared = TSMUI.ViewHandler.RedrawView(view); }
            catch (Exception ex) { result.Warnings.Add("Could not redraw the view to remove the numbers: " + ErrorText.Flatten(ex)); }
        }

        // The camera goes back LAST: a display-type switch or a redraw can move it again (field
        // report, kea.6: direction/up/zoom were back but the location was not).
        if (session.TemporaryView == null && (result.CameraChanged || result.DisplayTypeChanged) &&
            view != null && session.Saved != null)
            RestoreCamera(view, session, result);

        if (session.TemporaryView != null) CloseTemporaryView(session, result);
        else if (result.ViewActivated) ReactivatePreviousView(session, result, onlyIfChanged: false);
    }

    /// <summary>
    /// Puts the saved camera back and reads it again; while it still differs, tries again (full
    /// camera; direction/up/zoom first then the location; full camera after a longer pause).
    /// A remaining move along the line of sight of an orthogonal camera does not change the
    /// picture: it is retried, then reported as a note, not as a failed restore.
    /// </summary>
    private static void RestoreCamera(TSMUI.View view, CaptureSession session, ViewCaptureResult result)
    {
        var saved = session.Saved!;
        var pauseMs = 300;
        bool Full()
        {
            var camera = new TSMUI.ViewCamera { View = view };
            camera.Select();
            saved.ApplyTo(camera);
            return camera.Modify();
        }
        bool Split()
        {
            var camera = new TSMUI.ViewCamera { View = view };
            camera.Select();
            camera.DirectionVector = new TSG.Vector(saved.Direction);
            camera.UpVector = new TSG.Vector(saved.Up);
            camera.ZoomFactor = saved.ZoomFactor;
            camera.FieldOfView = saved.FieldOfView;
            var first = camera.Modify();
            System.Threading.Thread.Sleep(200);
            camera = new TSMUI.ViewCamera { View = view };
            camera.Select();
            camera.Location = new TSG.Point(saved.Location);
            return camera.Modify() && first;
        }
        bool FullAfterWait()
        {
            pauseMs = 800;
            System.Threading.Thread.Sleep(500);
            return Full();
        }

        var refused = 0;
        Func<bool> Counted(Func<bool> attempt) => () =>
        {
            var ok = attempt();
            if (!ok) refused++;
            return ok;
        };

        if (session.SavedInfo == null)
        {
            // Nothing to verify against: one plain restore, as before.
            try
            {
                result.CameraRestoreAttempts = 1;
                result.CameraRestored = Full();
                if (!result.CameraRestored) result.Warnings.Add("Tekla refused to restore the camera (ViewCamera.Modify returned false).");
            }
            catch (Exception ex) { result.Warnings.Add("Could not restore the camera: " + ErrorText.Flatten(ex)); }
            return;
        }

        var outcome = CaptureSetup.Retry(
            new List<Func<bool>> { Counted(Full), Counted(Split), Counted(FullAfterWait) },
            () => ReadCamera(view),
            now => CaptureSetup.StrictCameraDifferences(session.SavedInfo, now),
            () => System.Threading.Thread.Sleep(pauseMs));
        result.CameraRestoreAttempts = outcome.Attempts;
        var visible = CaptureSetup.CompareCamera(session.SavedInfo, outcome.Last);
        result.CameraRestored = visible.Count == 0;
        if (outcome.Errors.Count > 0)
            result.Warnings.Add("Camera restore: " + string.Join("; ", outcome.Errors.Distinct()));
        if (refused > 0)
            result.Warnings.Add("Tekla refused " + refused + " of " + outcome.Attempts + " camera restore tries (ViewCamera.Modify returned false).");
        if (!result.CameraRestored)
            result.Warnings.Add("The camera is not back as it was after " + outcome.Attempts + " tries: " + string.Join(", ", visible) + ".");
        else if (!outcome.Reached)
            result.Warnings.Add("The camera is back except for a move along its line of sight, which an orthogonal view does not show " +
                                "(Tekla kept recomputing it after " + outcome.Attempts + " tries).");
    }

    private sealed class FamilyMatches
    {
        public List<TS.Identifier> Hidden = new List<TS.Identifier>();
        public Dictionary<string, List<TS.Identifier>> Colored = new Dictionary<string, List<TS.Identifier>>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// One pass over the physical parts (the measured type chain), name and class only. A part in
    /// a hide family is hidden and not coloured; otherwise the first colour family that matches it
    /// colours it. Counts per family go to the result.
    /// </summary>
    private static FamilyMatches ResolveFamilies(TSM.Model model, ViewCaptureRequest request, ViewCaptureResult result)
    {
        var matches = new FamilyMatches();
        var hideCounts = new int[request.Hide.Count];
        var colorCounts = new int[request.Colors.Count];
        foreach (var mo in EnumerateParts(model))
        {
            if (!(mo is TSM.Part part)) continue;
            result.FamilyScanObjects++;
            var name = part.Name;
            var cls = part.Class;
            var hidden = false;
            for (var i = 0; i < request.Hide.Count; i++)
            {
                if (!CaptureSetup.Matches(request.Hide[i], name, cls)) continue;
                hideCounts[i]++;
                hidden = true;
            }
            if (hidden)
            {
                matches.Hidden.Add(part.Identifier);
                continue;
            }
            for (var i = 0; i < request.Colors.Count; i++)
            {
                if (!CaptureSetup.Matches(request.Colors[i], name, cls)) continue;
                colorCounts[i]++;
                var key = request.Colors[i].Color ?? "#FF0000";
                if (!matches.Colored.TryGetValue(key, out var list)) matches.Colored[key] = list = new List<TS.Identifier>();
                list.Add(part.Identifier);
                break;
            }
        }
        for (var i = 0; i < request.Hide.Count; i++)
            result.Families.Add(new CaptureFamilyCount { Action = "hide", Family = request.Hide[i].ToString(), Matched = hideCounts[i] });
        for (var i = 0; i < request.Colors.Count; i++)
            result.Families.Add(new CaptureFamilyCount { Action = "color", Family = request.Colors[i].ToString(), Matched = colorCounts[i] });
        foreach (var empty in result.Families.Where(f => f.Matched == 0))
            result.Warnings.Add("Family " + empty.Family + " (" + empty.Action + ") matched no part: check the name or class.");
        return matches;
    }

    private static List<(TSM.ModelObject Mo, ModelObjectInfo Info)> ResolveCaptureTargets(
        TSM.Model model, ViewCaptureRequest request, ViewCaptureResult result)
    {
        var targets = new List<(TSM.ModelObject, ModelObjectInfo)>();
        var max = Math.Max(1, request.MaxTargets);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(TSM.ModelObject mo)
        {
            var info = MapBasic(mo);
            if (info == null || !seen.Add(info.Guid)) return;
            if (targets.Count >= max) return;
            targets.Add((mo, info));
        }

        if (request.UseSelection)
        {
            foreach (var mo in Drain(new TSMUI.ModelObjectSelector().GetSelectedObjects()))
            {
                result.TargetsRequested++;
                Add(mo);
            }
        }
        foreach (var guid in request.Guids.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim())
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            result.TargetsRequested++;
            var mo = TrySelectObjectByGuid(model, guid);
            if (mo == null) result.MissingGuids.Add(guid);
            else Add(mo);
        }

        result.TargetsFound = targets.Count;
        if (result.TargetsRequested > targets.Count + result.MissingGuids.Count && targets.Count >= max)
            result.Warnings.Add("Only the first " + max + " targets were used (maxTargets).");
        return targets;
    }

    /// <summary>
    /// <see cref="TeklaWindowCapture.CaptureSettled"/> after a camera/colour change (200 ms head
    /// start), with its outcome as warnings.
    /// </summary>
    private static Bitmap? CaptureSettled(
        IntPtr surface, long? baseline, int budgetMs, ViewCaptureResult result, out string error)
    {
        var last = TeklaWindowCapture.CaptureSettled(
            surface, baseline, budgetMs, 200, out var settled, out var differsFromBaseline, out error);
        if (last == null) return null;
        result.Settled = settled;

        if (!result.Settled)
            result.Warnings.Add("The view was still changing after " + TeklaWindowCapture.ClampSettleBudget(budgetMs) +
                                " ms; the picture may show a redraw in progress.");
        else if (baseline.HasValue && !differsFromBaseline)
            result.Warnings.Add("The picture did not change after zoom/highlight — the targets may already have been framed, " +
                                "or Tekla did not apply the change.");
        return last;
    }

    private static ViewCameraInfo? ReadCamera(TSMUI.View view)
    {
        try
        {
            var camera = new TSMUI.ViewCamera { View = view };
            if (!camera.Select()) return null;
            return new ViewCameraInfo
            {
                Location = ToPoint3D(camera.Location),
                Direction = RoundVector(camera.DirectionVector),
                Up = RoundVector(camera.UpVector),
                ZoomFactor = Math.Round(camera.ZoomFactor, 4),
                FieldOfView = Math.Round(camera.FieldOfView, 3),
                Perspective = view.IsPerspectiveViewProjection(),
            };
        }
        catch
        {
            return null;
        }
    }

    private static Point3D RoundVector(TSG.Vector v) =>
        new Point3D(Math.Round(v.X, 4), Math.Round(v.Y, 4), Math.Round(v.Z, 4));

    private static Box3D? UnionBox(IEnumerable<Box3D?> boxes)
    {
        Box3D? total = null;
        foreach (var box in boxes)
        {
            if (box == null) continue;
            total = total == null
                ? new Box3D(new Point3D(box.Min.X, box.Min.Y, box.Min.Z), new Point3D(box.Max.X, box.Max.Y, box.Max.Z))
                : new Box3D(
                    new Point3D(Math.Min(total.Min.X, box.Min.X), Math.Min(total.Min.Y, box.Min.Y), Math.Min(total.Min.Z, box.Min.Z)),
                    new Point3D(Math.Max(total.Max.X, box.Max.X), Math.Max(total.Max.Y, box.Max.Y), Math.Max(total.Max.Z, box.Max.Z)));
        }
        return total;
    }

    private static string OpenViewList(ViewCaptureResult result) =>
        result.OpenViews.Count == 0 ? "none" : string.Join(", ", result.OpenViews.Select(v => "'" + v + "'"));
}
