namespace OpenRemote.Core.Remotes;

public sealed record RemoteControlDef(
    string Id,
    string Type, // button, slider, toggle, text, touchpad, custom_row
    string Label,
    string Action,
    string? Icon = null,
    string? Color = null,
    Dictionary<string, object?>? Params = null);

public sealed record RemoteDefinition(
    string Id,
    string Name,
    string Category,
    string Description,
    string Icon,
    bool IsBuiltIn,
    bool Enabled,
    List<RemoteControlDef> Controls);

public sealed class CustomRemoteFile
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = "Custom";
    public string Description { get; set; } = string.Empty;
    public string Icon { get; set; } = "sliders";
    public List<CustomRemoteButton> Buttons { get; set; } = new();
}

public sealed class CustomRemoteButton
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Kind { get; set; } = "combo"; // combo, key, text, launch, powershell, cmd
    public string Value { get; set; } = string.Empty;
    public string? Color { get; set; }
}

public sealed record ActionRequest(
    string RemoteId,
    string Action,
    Dictionary<string, object?>? Params = null);

public sealed record ActionResult(
    bool Ok,
    string? Message = null,
    object? Data = null);
