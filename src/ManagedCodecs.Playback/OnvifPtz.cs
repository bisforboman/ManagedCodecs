using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using ManagedCodecs.Playback.Onvif;

namespace ManagedCodecs.Playback;

/// <summary>
/// Moves an ONVIF camera that pans, tilts or zooms (<see cref="OnvifDevice.GetPtzAsync"/>): with a speed until told to
/// stop, to a preset, and home; and saves presets. Calls may be made from any thread and without waiting for the one before: they reach the
/// camera one at a time, in the order made, so a stop is never overtaken by the move before it. Each returns when the
/// camera has taken the request, not when the movement is done. docs/decisions/2026-12-29-live-ptz.md.
/// </summary>
public sealed class OnvifPtz : IDisposable
{
    // The spaces every PTZ node that can move so shall have (PTZ 5.7.3.1, 5.7.3.3): -1 to 1. Named in every request, as the
    // profile's default may be another, such as degrees a second.
    private const string PanTiltSpace = "http://www.onvif.org/ver10/tptz/PanTiltSpaces/VelocityGenericSpace";
    private const string ZoomSpace = "http://www.onvif.org/ver10/tptz/ZoomSpaces/VelocityGenericSpace";

    private readonly OnvifClient _client;
    private readonly Uri _service;
    private readonly string _profile;
    private readonly bool _hasPresets;
    private readonly object _lock = new();
    private Task _last = Task.CompletedTask;

    internal OnvifPtz(OnvifClient client, Uri service, string profile, bool canPanTilt, bool canZoom, bool hasPresets)
    {
        _client = client;
        _service = service;
        _profile = profile;
        CanPanTilt = canPanTilt;
        CanZoom = canZoom;
        _hasPresets = hasPresets;
    }

    /// <summary>Whether the camera pans and tilts (ONVIF doesn't tell one from the other).</summary>
    public bool CanPanTilt { get; }

    /// <summary>Whether the camera zooms.</summary>
    public bool CanZoom { get; }

    /// <summary>
    /// Moves at the given speeds, from -1 to 1 of the camera's fastest, until <see cref="StopAsync"/>, another move or the
    /// timeout; 0 stops that movement. A movement the camera can't make (<see cref="CanPanTilt"/>,
    /// <see cref="CanZoom"/>) is left out.
    /// </summary>
    /// <param name="pan">Positive to the right (clockwise), negative to the left.</param>
    /// <param name="tilt">Positive up, negative down.</param>
    /// <param name="zoom">Positive in (tele), negative out (wide).</param>
    /// <param name="timeout">
    /// When the camera stops by itself, if nothing more comes; null for the camera's own default. For a button held down
    /// longer than that, call again. A camera may refuse a timeout outside the range it supports.
    /// </param>
    /// <param name="cancellationToken">Cancels the request, not the movement.</param>
    /// <exception cref="ArgumentOutOfRangeException">A speed not from -1 to 1, or a timeout that isn't positive.</exception>
    /// <exception cref="UnauthorizedAccessException">The camera refused the credentials (a user that may only watch, perhaps).</exception>
    /// <exception cref="HttpRequestException">The camera didn't answer, or answered with an error.</exception>
    /// <exception cref="InvalidDataException">An answer that isn't ONVIF's.</exception>
    public Task MoveAsync(float pan, float tilt, float zoom, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        CheckSpeed(pan, nameof(pan));
        CheckSpeed(tilt, nameof(tilt));
        CheckSpeed(zoom, nameof(zoom));
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "The timeout isn't positive.");
        }

        var velocity = new XElement(OnvifSoap.Ptz + "Velocity");
        if (CanPanTilt)
        {
            velocity.Add(new XElement(
                OnvifSoap.Schema + "PanTilt",
                new XAttribute("x", Number(pan)),
                new XAttribute("y", Number(tilt)),
                new XAttribute("space", PanTiltSpace)));
        }

        if (CanZoom)
        {
            velocity.Add(new XElement(OnvifSoap.Schema + "Zoom", new XAttribute("x", Number(zoom)), new XAttribute("space", ZoomSpace)));
        }

        return CallAsync(
            "ContinuousMove",
            cancellationToken,
            velocity,
            timeout is { } t ? new XElement(OnvifSoap.Ptz + "Timeout", XmlConvert.ToString(t)) : null);
    }

    /// <summary>Stops every movement, one to a preset or home too.</summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="UnauthorizedAccessException">The camera refused the credentials.</exception>
    /// <exception cref="HttpRequestException">The camera didn't answer, or answered with an error.</exception>
    /// <exception cref="InvalidDataException">An answer that isn't ONVIF's.</exception>
    public Task StopAsync(CancellationToken cancellationToken = default) => CallAsync(
        "Stop",
        cancellationToken,
        new XElement(OnvifSoap.Ptz + "PanTilt", "true"),
        new XElement(OnvifSoap.Ptz + "Zoom", "true"));

    /// <summary>The positions saved in the camera; none for a camera that saves none.</summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="UnauthorizedAccessException">The camera refused the credentials.</exception>
    /// <exception cref="HttpRequestException">The camera didn't answer, or answered with an error.</exception>
    /// <exception cref="InvalidDataException">An answer that isn't ONVIF's.</exception>
    public async Task<IReadOnlyList<OnvifPreset>> GetPresetsAsync(CancellationToken cancellationToken = default)
    {
        var presets = new List<OnvifPreset>();
        if (!_hasPresets)
        {
            return presets; // such a camera needn't have the operation (PTZ 5.4)
        }

        var answer = await CallAsync("GetPresets", cancellationToken).ConfigureAwait(false);
        foreach (var preset in OnvifSoap.Children(answer, "Preset"))
        {
            if (preset.Attribute("token")?.Value is { Length: > 0 } token)
            {
                presets.Add(new OnvifPreset(token, OnvifSoap.Children(preset, "Name").FirstOrDefault()?.Value.Trim() is { Length: > 0 } name ? name : token));
            }
        }

        return presets;
    }

    /// <summary>Moves to a saved position, at the camera's default speed.</summary>
    /// <param name="preset">One of <see cref="GetPresetsAsync"/>'s.</param>
    /// <param name="cancellationToken">Cancels the request, not the movement.</param>
    /// <exception cref="UnauthorizedAccessException">The camera refused the credentials.</exception>
    /// <exception cref="HttpRequestException">The camera didn't answer, or answered with an error (the preset was removed).</exception>
    /// <exception cref="InvalidDataException">An answer that isn't ONVIF's.</exception>
    public Task GoToPresetAsync(OnvifPreset preset, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preset);
        return CallAsync("GotoPreset", cancellationToken, new XElement(OnvifSoap.Ptz + "PresetToken", preset.Token));
    }

    /// <summary>
    /// Saves where the camera points as a new preset, for everyone who uses the camera. Most cameras refuse it while they
    /// move: <see cref="StopAsync"/> first.
    /// </summary>
    /// <param name="name">Its name. A camera may refuse one that is long (over 64 characters), or that another preset has.</param>
    /// <param name="cancellationToken">Cancels the request; the camera may have saved it all the same.</param>
    /// <returns>The preset, with the token the camera gave it.</returns>
    /// <exception cref="ArgumentException">An empty name.</exception>
    /// <exception cref="UnauthorizedAccessException">The camera refused the credentials (a user that may not change presets, perhaps).</exception>
    /// <exception cref="HttpRequestException">
    /// The camera didn't answer, or answered with an error (it moves, saves no presets, has no room for more or refuses the
    /// name).
    /// </exception>
    /// <exception cref="InvalidDataException">An answer that isn't ONVIF's.</exception>
    public Task<OnvifPreset> SavePresetAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("The preset's name is empty.", nameof(name));
        }

        return SaveNewPresetAsync(name, cancellationToken);
    }

    /// <summary>
    /// Saves where the camera points as this preset, instead of the position it had; its name stays. For everyone who uses
    /// the camera. Most cameras refuse it while they move: <see cref="StopAsync"/> first.
    /// </summary>
    /// <param name="preset">One of <see cref="GetPresetsAsync"/>'s.</param>
    /// <param name="cancellationToken">Cancels the request; the camera may have saved it all the same.</param>
    /// <exception cref="UnauthorizedAccessException">The camera refused the credentials (a user that may not change presets, perhaps).</exception>
    /// <exception cref="HttpRequestException">The camera didn't answer, or answered with an error (it moves, or the preset was removed).</exception>
    /// <exception cref="InvalidDataException">An answer that isn't ONVIF's.</exception>
    public Task OverwritePresetAsync(OnvifPreset preset, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preset);
        return CallAsync("SetPreset", cancellationToken, new XElement(OnvifSoap.Ptz + "PresetToken", preset.Token));
    }

    /// <summary>Removes a saved position from the camera, for everyone who uses it. It can't be undone.</summary>
    /// <param name="preset">One of <see cref="GetPresetsAsync"/>'s.</param>
    /// <param name="cancellationToken">Cancels the request; the camera may have removed it all the same.</param>
    /// <exception cref="UnauthorizedAccessException">The camera refused the credentials (a user that may not change presets, perhaps).</exception>
    /// <exception cref="HttpRequestException">The camera didn't answer, or answered with an error (the preset is gone already, or can't be removed).</exception>
    /// <exception cref="InvalidDataException">An answer that isn't ONVIF's.</exception>
    public Task RemovePresetAsync(OnvifPreset preset, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preset);
        return CallAsync("RemovePreset", cancellationToken, new XElement(OnvifSoap.Ptz + "PresetToken", preset.Token));
    }

    /// <summary>Moves to the camera's home position, at its default speed.</summary>
    /// <param name="cancellationToken">Cancels the request, not the movement.</param>
    /// <exception cref="UnauthorizedAccessException">The camera refused the credentials.</exception>
    /// <exception cref="HttpRequestException">The camera didn't answer, or answered with an error (it has no home position).</exception>
    /// <exception cref="InvalidDataException">An answer that isn't ONVIF's.</exception>
    public Task GoHomeAsync(CancellationToken cancellationToken = default) => CallAsync("GotoHomePosition", cancellationToken);

    /// <summary>
    /// Closes the connection to the camera. It doesn't stop a movement, which goes on until its timeout:
    /// <see cref="StopAsync"/> first.
    /// </summary>
    public void Dispose() => _client.Dispose();

    private async Task<OnvifPreset> SaveNewPresetAsync(string name, CancellationToken cancellationToken)
    {
        var answer = await CallAsync("SetPreset", cancellationToken, new XElement(OnvifSoap.Ptz + "PresetName", name)).ConfigureAwait(false);
        return OnvifSoap.Children(answer, "PresetToken").FirstOrDefault()?.Value is { Length: > 0 } token
            ? new OnvifPreset(token, name)
            : throw new InvalidDataException("The camera saved the preset without giving its token.");
    }

    // Shortest text that reads back as the same number (xs:float).
    private static string Number(float value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static void CheckSpeed(float speed, string name)
    {
        if (!(speed >= -1 && speed <= 1))
        {
            throw new ArgumentOutOfRangeException(name, "A speed is from -1 to 1.");
        }
    }

    // One call after another, in the order made: over connections of their own, a stop could reach the camera before the
    // move it is for, which would then go on.
    private async Task<XElement> CallAsync(string operation, CancellationToken cancellationToken, params XElement?[] arguments)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (_lock)
        {
            previous = _last;
            _last = done.Task;
        }

        try
        {
            await previous.ConfigureAwait(false); // never fails; not cancelled, so that the calls after this one keep their turn
            cancellationToken.ThrowIfCancellationRequested();
            var body = new XElement(OnvifSoap.Ptz + operation, new XElement(OnvifSoap.Ptz + "ProfileToken", _profile), arguments);
            return await _client.CallAsync(_service, OnvifSoap.Ptz.NamespaceName + "/" + operation, body, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            done.SetResult(true);
        }
    }
}
