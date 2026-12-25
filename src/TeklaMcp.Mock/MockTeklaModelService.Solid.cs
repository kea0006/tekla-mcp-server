using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using TeklaMcp.Core.Geometry;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Mock;

/// <summary>
/// Mock half of <c>tekla_get_part_solid</c>: a sample part is a box over its AABB, a part made by
/// CreateParts an oriented box along its reference line (<see cref="TryBoxFaces"/>); both are fed
/// through the same <see cref="SolidBuilder"/> caps as a live solid.
/// </summary>
public sealed partial class MockTeklaModelService
{
    public IReadOnlyList<PartSolidGeometry> GetPartSolids(PartSolidRequest request)
    {
        request ??= new PartSolidRequest();
        var result = new List<PartSolidGeometry>();
        foreach (var guid in request.Guids ?? new List<string>())
        {
            var solid = new PartSolidGeometry { Guid = guid, SolidType = (request.SolidType ?? "NORMAL").ToUpperInvariant() };
            result.Add(solid);

            var part = GetObjectByGuid(guid);
            if (part is null || !(part.MinX.HasValue && part.MaxX.HasValue && part.MinY.HasValue &&
                                  part.MaxY.HasValue && part.MinZ.HasValue && part.MaxZ.HasValue))
            {
                solid.Message = part is null ? "Object not found." : "The object has no solid (not a part).";
                continue;
            }

            solid.Found = true;
            solid.PartType = part.Type;
            // Same box as the structure and joint tools (axis grown by half a profile), so a fitted end shows.
            var box = StartOf(part) != null && EndOf(part) != null ? MockPartBox(part)
                : new Box3D(new Point3D(part.MinX.Value, part.MinY.Value, part.MinZ.Value), new Point3D(part.MaxX.Value, part.MaxY.Value, part.MaxZ.Value));
            solid.AabbMin = box.Min;
            solid.AabbMax = box.Max;

            var builder = new SolidBuilder(request.MaxFaces, request.MaxPoints);
            if (TryBoxFaces(part, out var oriented))
            {
                foreach (var (normal, loop) in oriented)
                    builder.Add(normal, part.Id, () => new[] { loop });
                builder.Fill(solid);
                solid.Message = "Mock solid: the profile's bounding rectangle swept along the reference line.";
                continue;
            }
            foreach (var (normal, loop) in SolidMath.BoxFaces(solid.AabbMin, solid.AabbMax))
                builder.Add(normal, part.Id, () => new[] { loop });
            builder.Fill(solid);
            solid.Message = "Mock solid: a box over the part's bounding box.";
        }
        return result;
    }

    /// <summary>Parts created through CreateParts: their solid is an oriented box (see <see cref="TryBoxFaces"/>).</summary>
    private readonly HashSet<string> _boxSolids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex SectionSize = new Regex(@"^[A-Za-z]*\s*(\d+(?:\.\d+)?)(?:\s*[*xX/]\s*(\d+(?:\.\d+)?))?");

    /// <summary>
    /// Mock section: height and width read from the profile name ("RHS300*200" → 300 × 200,
    /// "IPE300" → 300 × 150), centred on the reference line, height along global Z (or X for a
    /// vertical member). Enough geometry for the end and clash checks to give exact answers.
    /// </summary>
    private static bool TrySection(string? profile, out double height, out double width)
    {
        height = width = 0;
        var m = SectionSize.Match((profile ?? "").Trim());
        if (!m.Success) return false;
        height = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        width = m.Groups[2].Success ? double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : height / 2;
        return height > 0 && width > 0;
    }

    private bool TryBoxFaces(ModelObjectInfo part, out List<(Point3D Normal, List<Point3D> Loop)> faces)
    {
        faces = new List<(Point3D, List<Point3D>)>();
        if (!_boxSolids.Contains(part.Guid) || !TryEnds(part, out var start, out var end) ||
            !TrySection(part.Profile, out var h, out var w)) return false;
        faces = SolidShape.OrientedBoxFaces(start, end, new Point3D(0, 0, 1), w, h).ToList();
        return true;
    }

    private static bool TryEnds(ModelObjectInfo o, out Point3D start, out Point3D end)
    {
        start = end = new Point3D();
        if (!(o.StartX.HasValue && o.StartY.HasValue && o.StartZ.HasValue && o.EndX.HasValue && o.EndY.HasValue && o.EndZ.HasValue))
            return false;
        start = new Point3D(o.StartX.Value, o.StartY.Value, o.StartZ.Value);
        end = new Point3D(o.EndX.Value, o.EndY.Value, o.EndZ.Value);
        return true;
    }

    /// <summary>Bounding box of a spec-made member, so box-based reads agree with its solid.</summary>
    private static void SetBoxBounds(ModelObjectInfo info)
    {
        if (!TryEnds(info, out var start, out var end) || !TrySection(info.Profile, out var h, out var w)) return;
        var pts = SolidShape.OrientedBoxFaces(start, end, new Point3D(0, 0, 1), w, h).SelectMany(f => f.Loop).ToList();
        info.MinX = Math.Round(pts.Min(p => p.X), 2); info.MaxX = Math.Round(pts.Max(p => p.X), 2);
        info.MinY = Math.Round(pts.Min(p => p.Y), 2); info.MaxY = Math.Round(pts.Max(p => p.Y), 2);
        info.MinZ = Math.Round(pts.Min(p => p.Z), 2); info.MaxZ = Math.Round(pts.Max(p => p.Z), 2);
    }
}
