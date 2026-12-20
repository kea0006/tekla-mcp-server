using System;
using System.Text;

namespace TeklaMcp.Core.Ifc;

/// <summary>
/// IFC GlobalId (22 characters, buildingSMART base64 alphabet) ⇄ ordinary GUID. Tekla's own API
/// talks about "IFC guid (short)" and "TS guid (long)" (<c>Operation.ConvertIfcGuidToTsGuid</c>), so a
/// reference object can be linked to the file through either form; this conversion is the
/// Tekla-free one, byte order as in the GUID's text form (as IfcOpenShell does).
/// </summary>
public static class IfcGuid
{
    private const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz_$";

    /// <summary>The 22-character GlobalId of a GUID.</summary>
    public static string Compress(Guid guid)
    {
        var hex = guid.ToString("N");
        var bytes = new int[16];
        for (var i = 0; i < 16; i++) bytes[i] = Convert.ToInt32(hex.Substring(2 * i, 2), 16);
        var text = new StringBuilder(22);
        Append(text, bytes[0], 2);
        for (var i = 1; i < 16; i += 3) Append(text, (bytes[i] << 16) | (bytes[i + 1] << 8) | bytes[i + 2], 4);
        return text.ToString();
    }

    /// <summary>The GUID of a 22-character GlobalId; false when it is not one.</summary>
    public static bool TryExpand(string? globalId, out Guid guid)
    {
        guid = Guid.Empty;
        if (globalId == null || globalId.Length != 22) return false;
        var bytes = new byte[16];
        if (!TryValue(globalId, 0, 2, out var first) || first > 255) return false;
        bytes[0] = (byte)first;
        for (int i = 1, at = 2; i < 16; i += 3, at += 4)
        {
            if (!TryValue(globalId, at, 4, out var v)) return false;
            bytes[i] = (byte)(v >> 16);
            bytes[i + 1] = (byte)(v >> 8);
            bytes[i + 2] = (byte)v;
        }
        var hex = new StringBuilder(32);
        foreach (var b in bytes) hex.Append(b.ToString("x2"));
        return Guid.TryParseExact(hex.ToString(), "N", out guid);
    }

    /// <summary>
    /// A value read from Tekla as a 22-character GlobalId: a GlobalId stays as it is (it is case
    /// sensitive), a GUID in any usual text form (braces, upper case) is compressed. Null otherwise.
    /// </summary>
    public static string? ToGlobalId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value!.Trim();
        if (text.Length == 22 && IfcEntityIndex.IsGlobalId(text)) return text;
        var bare = text.Trim('{', '}');
        if (bare.StartsWith("ID", StringComparison.OrdinalIgnoreCase)) bare = bare.Substring(2); // Tekla "ID…" GUID text
        return Guid.TryParse(bare, out var guid) ? Compress(guid) : null;
    }

    private static void Append(StringBuilder text, int value, int digits)
    {
        var chars = new char[digits];
        for (var i = digits - 1; i >= 0; i--)
        {
            chars[i] = Alphabet[value % 64];
            value /= 64;
        }
        text.Append(chars);
    }

    private static bool TryValue(string text, int at, int digits, out int value)
    {
        value = 0;
        for (var i = 0; i < digits; i++)
        {
            var d = Alphabet.IndexOf(text[at + i]);
            if (d < 0) return false;
            value = value * 64 + d;
        }
        return true;
    }
}
