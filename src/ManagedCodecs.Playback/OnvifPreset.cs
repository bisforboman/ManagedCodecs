namespace ManagedCodecs.Playback;

/// <summary>A position saved in a PTZ camera (<see cref="OnvifPtz.GetPresetsAsync"/>), for <see cref="OnvifPtz.GoToPresetAsync"/>.</summary>
public sealed class OnvifPreset
{
    internal OnvifPreset(string token, string name)
    {
        Token = token;
        Name = name;
    }

    /// <summary>The preset's token, the camera's name for it in ONVIF requests.</summary>
    public string Token { get; }

    /// <summary>The preset's name as the camera shows it; the token when it has none.</summary>
    public string Name { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{Name} ({Token})";
}
