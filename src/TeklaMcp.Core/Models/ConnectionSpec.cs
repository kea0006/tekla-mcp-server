using System.Collections.Generic;
using System.ComponentModel;

namespace TeklaMcp.Core.Models;

/// <summary>Declarative custom/system connection to create.</summary>
public sealed class ConnectionSpec
{
    [Description("Exact component/connection name; copying from a listed connection is safest for non-ASCII names.")]
    public string Name { get; set; } = "";
    [Description("Tekla component number; -1 for a custom component.")]
    public int Number { get; set; } = -1;
    [Description("Primary model-part GUID.")]
    public string PrimaryGuid { get; set; } = "";
    [Description("One or more secondary model-part GUIDs.")]
    public List<string> SecondaryGuids { get; set; } = new List<string>();
    [Description("Optional connection up vector in global model coordinates.")]
    public Point3D? UpVector { get; set; }
    [Description("Optional saved connection attributes filename.")]
    public string AttributesFile { get; set; } = "";
    [Description("Tekla AutoDirectionType enum name; normally NA.")]
    public string AutoDirection { get; set; } = "NA";
    [Description("Delete components already attached to the same primary/secondary pair before " +
                 "inserting. Tekla refuses a second connection on an existing pair, so swapping a " +
                 "node type requires this.")]
    public bool ReplaceExisting { get; set; }
    [Description("With ReplaceExisting: delete only the components of THIS component (same number, " +
                 "or same name for a custom one) on the pair, and leave other components in place.")]
    public bool ReplaceSameComponentOnly { get; set; }
    [Description("Component attributes set before insertion (on top of AttributesFile).")]
    public List<ComponentAttribute> Attributes { get; set; } = new List<ComponentAttribute>();
}

/// <summary>One component attribute: Tekla's SetAttribute is typed, so the type travels with it.</summary>
public sealed class ComponentAttribute
{
    [Description("Attribute name as in the component's dialog files, e.g. tpl1.")]
    public string Name { get; set; } = "";
    [Description("double | int | string.")]
    public string Type { get; set; } = "double";
    [Description("Value as text (invariant culture for numbers).")]
    public string Value { get; set; } = "";
}
