using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace TeklaMcp.Core.Ifc;

/// <summary>
/// One pass over an IFC (STEP) file: GlobalId → (IFC entity, Name) for every rooted object
/// (lot 4). Tekla's report properties gave no usable type or name for IFC reference objects
/// (NAME, TYPE, IFC_ENTITY empty on the field model), while the file states both on the line of
/// each object: <c>#12=IFCBEAM('3vB2YO$MX4xv5uCqZZG05x',#2,'Poutre 1',…);</c>. Relations,
/// property sets and quantities are skipped (they have GlobalIds too).
/// </summary>
public sealed class IfcEntityIndex
{
    public sealed class Entry
    {
        public string Entity { get; set; } = "";
        public string? Name { get; set; }
        public string? ObjectType { get; set; }
    }

    private readonly Dictionary<string, Entry> _byGuid = new Dictionary<string, Entry>(StringComparer.Ordinal);

    public int Count => _byGuid.Count;
    public long LinesRead { get; private set; }

    /// <summary>Statements with a GlobalId-sized first string that is not a valid IFC GlobalId (skipped).</summary>
    public int Rejected { get; private set; }
    public bool Truncated { get; private set; }

    /// <summary>Objects whose IfcObject.ObjectType the file fills (not $, not empty).</summary>
    public int ObjectTypesFilled { get; private set; }

    public IEnumerable<string> Guids => _byGuid.Keys;

    public bool TryGet(string? guid, out Entry entry)
    {
        entry = null!;
        return guid != null && _byGuid.TryGetValue(guid, out entry!);
    }

    public static IfcEntityIndex Read(string path, int maxEntries = 2_000_000)
    {
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16))
        using (var reader = new StreamReader(stream, Encoding.UTF8, true, 1 << 16))
            return Read(reader, maxEntries);
    }

    public static IfcEntityIndex Read(TextReader reader, int maxEntries = 2_000_000)
    {
        var index = new IfcEntityIndex();
        var statement = new StringBuilder();
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            index.LinesRead++;
            if (statement.Length == 0)
            {
                // A data statement starts with '#'; everything else (header, comments) is skipped fast.
                var trimmed = line.TrimStart();
                if (trimmed.Length == 0 || trimmed[0] != '#') continue;
                statement.Append(trimmed);
            }
            else
            {
                statement.Append(line);
            }
            if (!EndsStatement(statement)) continue;
            index.Add(statement.ToString());
            statement.Clear();
            if (index._byGuid.Count >= maxEntries)
            {
                index.Truncated = true;
                break;
            }
        }
        return index;
    }

    private static bool EndsStatement(StringBuilder sb)
    {
        for (var i = sb.Length - 1; i >= 0; i--)
        {
            var c = sb[i];
            if (c == ' ' || c == '\t') continue;
            return c == ';';
        }
        return false;
    }

    private void Add(string statement)
    {
        var eq = statement.IndexOf('=');
        var open = eq < 0 ? -1 : statement.IndexOf('(', eq);
        if (open < 0) return;
        var entity = statement.Substring(eq + 1, open - eq - 1).Trim().ToUpperInvariant();
        if (!entity.StartsWith("IFC", StringComparison.Ordinal) ||
            entity.StartsWith("IFCREL", StringComparison.Ordinal) ||
            entity.StartsWith("IFCPROPERTY", StringComparison.Ordinal) ||
            entity.StartsWith("IFCELEMENTQUANTITY", StringComparison.Ordinal) ||
            entity.StartsWith("IFCQUANTITY", StringComparison.Ordinal))
            return;

        var pos = open + 1;
        var guid = ReadString(statement, ref pos);
        if (guid == null || guid.Length != 22) return;
        // A rooted object's second attribute is its OwnerHistory: a #reference (IFC2X3) or $ (IFC4).
        // Materials, styles, persons… also start with a string that can be 22 characters long.
        var owner = PeekArgument(statement, pos);
        if (!(owner.StartsWith("#", StringComparison.Ordinal) || owner == "$")) return;
        if (!IsGlobalId(guid))
        {
            Rejected++;
            return;
        }
        if (!SkipArgument(statement, ref pos)) { _byGuid[guid] = new Entry { Entity = entity }; return; }
        var name = ReadString(statement, ref pos);
        string? objectType = null;
        if (pos < statement.Length && statement[pos - 1] == ',' && SkipArgument(statement, ref pos)) // description
            objectType = ReadString(statement, ref pos);
        if (!string.IsNullOrWhiteSpace(objectType)) ObjectTypesFilled++;
        _byGuid[guid] = new Entry { Entity = entity, Name = name, ObjectType = objectType };
    }

    /// <summary>An IFC GlobalId: 22 characters of the IFC base-64 alphabet, the first one 0–3.</summary>
    public static bool IsGlobalId(string? value)
    {
        if (value == null || value.Length != 22) return false;
        if (value[0] < '0' || value[0] > '3') return false;
        foreach (var c in value)
            if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_' || c == '$'))
                return false;
        return true;
    }

    private static string PeekArgument(string s, int pos)
    {
        while (pos < s.Length && s[pos] == ' ') pos++;
        var start = pos;
        while (pos < s.Length && s[pos] != ',' && s[pos] != ')') pos++;
        return s.Substring(start, pos - start).Trim();
    }

    /// <summary>Reads a quoted STEP string at pos (after optional spaces) and moves past the following comma.</summary>
    private static string? ReadString(string s, ref int pos)
    {
        while (pos < s.Length && s[pos] == ' ') pos++;
        if (pos >= s.Length) return null;
        if (s[pos] != '\'')
        {
            SkipArgument(s, ref pos);
            return null;
        }
        var sb = new StringBuilder();
        pos++;
        while (pos < s.Length)
        {
            var c = s[pos];
            if (c == '\'')
            {
                if (pos + 1 < s.Length && s[pos + 1] == '\'') { sb.Append('\''); pos += 2; continue; }
                pos++;
                break;
            }
            sb.Append(c);
            pos++;
        }
        while (pos < s.Length && s[pos] != ',' && s[pos] != ')') pos++;
        if (pos < s.Length && s[pos] == ',') pos++;
        return Decode(sb.ToString());
    }

    private static bool SkipArgument(string s, ref int pos)
    {
        var depth = 0;
        var inString = false;
        while (pos < s.Length)
        {
            var c = s[pos++];
            if (inString)
            {
                if (c == '\'') inString = false;
                continue;
            }
            if (c == '\'') inString = true;
            else if (c == '(') depth++;
            else if (c == ')') { if (depth == 0) return false; depth--; }
            else if (c == ',' && depth == 0) return true;
        }
        return false;
    }

    /// <summary>Decodes the STEP escapes IFC exporters use for accents: '' (apostrophe), \X\hh, \X2\hhhh…\X0\, \S\c.</summary>
    public static string Decode(string raw)
    {
        raw = raw.Replace("''", "'");
        if (raw.IndexOf('\\') < 0) return raw;
        var sb = new StringBuilder();
        var i = 0;
        while (i < raw.Length)
        {
            if (raw[i] == '\\' && i + 3 < raw.Length && raw[i + 1] == 'X' && raw[i + 2] == '2' && raw[i + 3] == '\\')
            {
                var end = raw.IndexOf("\\X0\\", i + 4, StringComparison.Ordinal);
                if (end < 0) break;
                var hex = raw.Substring(i + 4, end - i - 4);
                for (var k = 0; k + 4 <= hex.Length; k += 4)
                    sb.Append((char)Convert.ToInt32(hex.Substring(k, 4), 16));
                i = end + 4;
                continue;
            }
            if (raw[i] == '\\' && i + 4 < raw.Length && raw[i + 1] == 'X' && raw[i + 2] == '\\')
            {
                sb.Append((char)Convert.ToInt32(raw.Substring(i + 3, 2), 16));
                i += 5;
                continue;
            }
            if (raw[i] == '\\' && i + 3 < raw.Length && raw[i + 1] == 'S' && raw[i + 2] == '\\')
            {
                sb.Append((char)(raw[i + 3] + 128));
                i += 4;
                continue;
            }
            sb.Append(raw[i]);
            i++;
        }
        return sb.ToString();
    }
}
