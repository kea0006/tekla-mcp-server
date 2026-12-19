using TeklaMcp.Core.Models;

namespace TeklaMcp.Core.Ifc;

/// <summary>Region filter of the reference export (lot 4): the object's box meets the region box.</summary>
public static class ReferenceRegion
{
    /// <summary>True when the object has a box and it meets <paramref name="region"/> (touching counts).</summary>
    public static bool Meets(ReferenceGeometryInfo info, Box3D region) =>
        info.MinX.HasValue && info.MinY.HasValue && info.MinZ.HasValue &&
        info.MaxX.HasValue && info.MaxY.HasValue && info.MaxZ.HasValue &&
        Meets(info.MinX.Value, info.MinY.Value, info.MinZ.Value, info.MaxX.Value, info.MaxY.Value, info.MaxZ.Value, region);

    public static bool Meets(double minX, double minY, double minZ, double maxX, double maxY, double maxZ, Box3D region) =>
        minX <= region.Max.X && maxX >= region.Min.X &&
        minY <= region.Max.Y && maxY >= region.Min.Y &&
        minZ <= region.Max.Z && maxZ >= region.Min.Z;
}
