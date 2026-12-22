using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using TeklaMcp.Core;
using TeklaMcp.Core.Models;
using TeklaMcp.Core.Rendering;
using TeklaMcp.Core.Structure;
using TSG = Tekla.Structures.Geometry3d;
using TSM = Tekla.Structures.Model;
using TSMUI = Tekla.Structures.Model.UI;

namespace TeklaMcp.Tekla;

/// <summary>
/// showProgress of the joint tools: zoom on the joint, temporary colours, a temporary arrow with a label. Everything
/// is remembered before it is changed and put back by EndJointView, the camera last and read back.
/// Calls missing from older Tekla versions are looked up at run time.
/// </summary>
public sealed partial class TeklaModelService
{
    private sealed class JointView
    {
        public TSMUI.View View = null!;
        public CameraState? Camera;
        public ViewCameraInfo? CameraInfo;
        public readonly Dictionary<string, TSM.ModelObject> Coloured = new Dictionary<string, TSM.ModelObject>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Temporary colours the user already had on the parts coloured here.</summary>
        public readonly Dictionary<string, TSMUI.Color> Previous = new Dictionary<string, TSMUI.Color>(StringComparer.OrdinalIgnoreCase);
        public readonly List<int> Graphics = new List<int>();
        public bool Drawn;
    }

    private JointView? _jointView;

    private static object? CallUi(Type type, object? target, string name, params object[] args)
    {
        var method = type.GetMethod(name, args.Select(a => a.GetType()).ToArray()) ??
                     type.GetMethods().FirstOrDefault(m => m.Name == name && m.GetParameters().Length == args.Length);
        return method?.Invoke(target, args);
    }

    public string? BeginJointView(Box3D box, string label)
    {
        try
        {
            var model = GetConnectedModel();
            return InGlobalWorkPlane(model, () =>
            {
                var views = ReadVisibleViews();
                var active = CallUi(typeof(TSMUI.ViewHandler), null, "GetActiveView") as TSMUI.View;
                var view = active != null && active.Select() && Is3D(active) ? active : views.FirstOrDefault(v => v.Select() && Is3D(v));
                if (view == null) return "showProgress : aucune vue 3D ouverte dans Tekla, rien n'est affiché.";
                var state = new JointView { View = view };
                var camera = new TSMUI.ViewCamera { View = view };
                if (!camera.Select()) return "showProgress : la caméra de la vue n'a pas pu être lue, la vue n'est pas touchée.";
                state.Camera = CameraState.From(camera);
                state.CameraInfo = ReadCamera(view);
                _jointView = state;
                var lo = new TSG.Point(box.Min.X - 400, box.Min.Y - 400, box.Min.Z - 400);
                var hi = new TSG.Point(box.Max.X + 400, box.Max.Y + 400, box.Max.Z + 700);
                TSMUI.ViewHandler.ZoomToBoundingBox(view, new TSG.AABB(lo, hi));
                // Arrow from above, its tip on top of the joint.
                var tip = new TSG.Point((box.Min.X + box.Max.X) / 2, (box.Min.Y + box.Max.Y) / 2, box.Max.Z + 30);
                var tail = new TSG.Point(tip.X, tip.Y, tip.Z + 450);
                var colour = new TSMUI.Color(0.0, 0.2, 1.0);
                DrawTemporary(state, new[] { tail, tip }, colour);
                DrawTemporary(state, new[] { new TSG.Point(tip.X - 60, tip.Y, tip.Z + 110), tip, new TSG.Point(tip.X + 60, tip.Y, tip.Z + 110) }, colour);
                var drawer = new TSMUI.GraphicsDrawer();
                if (CallUi(typeof(TSMUI.GraphicsDrawer), drawer, "DrawTextToView", tail, label, colour, view) is int id && id != 0) state.Graphics.Add(id);
                else state.Drawn |= drawer.DrawText(tail, label, colour);
                return (string?)null;
            });
        }
        catch (Exception ex) { return "showProgress : " + ErrorText.Flatten(ex); }
    }

    private static bool Is3D(TSMUI.View view) => view.DisplayType == TSMUI.View.DisplayOrientationType.DISPLAY_3D;

    private static void DrawTemporary(JointView state, TSG.Point[] points, TSMUI.Color colour)
    {
        var drawer = new TSMUI.GraphicsDrawer();
        var line = new TSMUI.GraphicPolyLine(colour, 3, TSMUI.GraphicPolyLine.LineType.Solid) { PolyLine = new TSG.PolyLine(new ArrayList(points)) };
        if (CallUi(typeof(TSMUI.GraphicsDrawer), drawer, "DrawPolyLine", line) is int id && id != 0) { state.Graphics.Add(id); return; }
        for (var i = 0; i + 1 < points.Length; i++) state.Drawn |= drawer.DrawLineSegment(points[i], points[i + 1], colour);
    }

    public void ColorJointView(IReadOnlyList<string> guids, string role)
    {
        var state = _jointView;
        if (state == null || guids.Count == 0) return;
        try
        {
            var model = GetConnectedModel();
            var colour = role == "clash" ? new TSMUI.Color(0.95, 0.05, 0.05) : role == "modified" ? new TSMUI.Color(1.0, 0.55, 0.0) : new TSMUI.Color(0.1, 0.75, 0.2);
            var objects = new List<TSM.ModelObject>();
            foreach (var g in guids)
            {
                if (!(TrySelectObjectByGuid(model, g) is TSM.Part part)) continue;
                if (!state.Coloured.ContainsKey(g))
                {
                    if (CallUi(typeof(TSMUI.ModelObjectVisualization), null, "GetTempRepresentation", part) is TSMUI.Color had) state.Previous[g] = had;
                    state.Coloured[g] = part;
                }
                objects.Add(part);
            }
            if (objects.Count > 0) TSMUI.ModelObjectVisualization.SetTemporaryState(objects, colour);
        }
        catch (Exception ex) { Console.Error.WriteLine("[tekla] showProgress colours: " + ErrorText.Flatten(ex)); }
    }

    public IReadOnlyList<string> EndJointView(double holdSeconds)
    {
        var warnings = new List<string>();
        var state = _jointView;
        _jointView = null;
        if (state == null) return warnings;
        if (holdSeconds > 0) System.Threading.Thread.Sleep((int)(Math.Min(holdSeconds, 5) * 1000));
        void Step(string what, Func<bool> action)
        {
            try { if (!action()) warnings.Add("showProgress : " + what + " non confirmé par Tekla."); }
            catch (Exception ex) { warnings.Add("showProgress : " + what + " : " + ErrorText.Flatten(ex)); }
        }
        if (state.Coloured.Count > 0)
            Step("retour des couleurs", () =>
            {
                var list = state.Coloured.Values.Where(o => { try { return o.Select(); } catch { return false; } }).ToList();
                if (list.Count == 0) return true;
                var one = CallUi(typeof(TSMUI.ModelObjectVisualization), null, "ClearTemporaryStates", list);
                var ok = one is bool b ? b : TSMUI.ModelObjectVisualization.ClearAllTemporaryStates();
                foreach (var had in state.Previous)
                    TSMUI.ModelObjectVisualization.SetTemporaryState(new List<TSM.ModelObject> { state.Coloured[had.Key] }, had.Value);
                return ok;
            });
        if (state.Graphics.Count > 0)
            Step("retrait du repère", () => { CallUi(typeof(TSMUI.GraphicsDrawer), new TSMUI.GraphicsDrawer(), "RemoveTemporaryGraphicsObjects", state.Graphics); return true; });
        if (state.Drawn) Step("retrait du repère", () => TSMUI.ViewHandler.RedrawView(state.View));
        // The camera last: a redraw can move it.
        Step("retour de la caméra", () =>
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var camera = new TSMUI.ViewCamera { View = state.View };
                camera.Select();
                state.Camera!.ApplyTo(camera);
                camera.Modify();
                System.Threading.Thread.Sleep(150 + 250 * attempt);
                if (state.CameraInfo == null || CaptureSetup.CompareCamera(state.CameraInfo, ReadCamera(state.View)).Count == 0) return true;
            }
            return false;
        });
        return warnings;
    }
}
