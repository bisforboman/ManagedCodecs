using System.Net;
using ManagedCodecs.Playback;

namespace ManagedCodecs.Tests.Playback;

/// <summary>
/// Moving an ONVIF camera (issue #527; docs/decisions/2026-12-29-live-ptz.md) against <see cref="OnvifTestDevice"/>'s PTZ
/// service, which refuses a request that names no space or another than the generic ones.
/// </summary>
public class OnvifPtzTests
{
    private static readonly NetworkCredential Credential = new(OnvifTestDevice.User, OnvifTestDevice.Password);

    [Theory]
    [InlineData(OnvifMedia.Media, OnvifAuth.Digest, false)]
    [InlineData(OnvifMedia.Media, OnvifAuth.UsernameToken, false)]
    [InlineData(OnvifMedia.Media2, OnvifAuth.Digest, false)]
    [InlineData(OnvifMedia.Media, OnvifAuth.Digest, true)] // an older device: GetCapabilities
    public async Task MovesStopsAndGoesToPresetsAndHome(OnvifMedia services, OnvifAuth auth, bool noGetServices)
    {
        using var device = new OnvifTestDevice { Moves = OnvifMoves.PanTiltZoom, Services = services, Auth = auth, NoGetServices = noGetServices };
        using var ptz = await PtzOf(device);
        Assert.NotNull(ptz);
        Assert.True(ptz.CanPanTilt && ptz.CanZoom);

        await ptz.MoveAsync(0.5f, -0.25f, 0);
        await ptz.MoveAsync(-1, 1, 1e-5f, TimeSpan.FromSeconds(2.5));
        await ptz.StopAsync();
        var presets = await ptz.GetPresetsAsync();
        Assert.Equal([("1", "Gate & road"), ("2", "2")], presets.Select(p => (p.Token, p.Name)));
        await ptz.GoToPresetAsync(presets[1]);
        await ptz.GoHomeAsync();
        Assert.Equal(["ContinuousMove PanTilt 0.5 -0.25 Zoom 0", "ContinuousMove PanTilt -1 1 Zoom 1E-05 PT2.5S", "Stop true true", "GotoPreset 2", "GotoHomePosition"], device.Movements);
    }

    [Fact]
    public async Task SavesOverwritesAndRemovesPresets()
    {
        using var device = new OnvifTestDevice { Moves = OnvifMoves.PanTiltZoom };
        using var ptz = await PtzOf(device);
        Assert.NotNull(ptz);
        var saved = await ptz.SavePresetAsync("Yard <north> & åker");
        Assert.Equal(("new2", "Yard <north> & åker"), (saved.Token, saved.Name));
        await ptz.OverwritePresetAsync(saved); // its own token: no new preset, and the name stays
        Assert.Equal([("1", "Gate & road"), ("2", "2"), ("new2", saved.Name)], (await ptz.GetPresetsAsync()).Select(p => (p.Token, p.Name)));

        await ptz.RemovePresetAsync(saved);
        Assert.Equal(["1", "2"], (await ptz.GetPresetsAsync()).Select(p => p.Token));
        Assert.Equal(["SetPreset new2", "SetPreset new2", "RemovePreset new2"], device.Movements);

        // Removed: none of the three finds it, and saving doesn't make it anew.
        foreach (var call in new Func<Task>[] { () => ptz.OverwritePresetAsync(saved), () => ptz.RemovePresetAsync(saved), () => ptz.GoToPresetAsync(saved) })
        {
            Assert.Contains("NoToken", (await Assert.ThrowsAnyAsync<HttpRequestException>(call)).Message, StringComparison.Ordinal);
        }

        Assert.Equal(2, device.Presets.Count);
    }

    [Fact]
    public async Task SaysWhyACameraRefusesToSaveAPreset()
    {
        using var device = new OnvifTestDevice { Moves = OnvifMoves.PanTiltZoom };
        using var ptz = await PtzOf(device);
        Assert.NotNull(ptz);
        Assert.Contains("PresetExist", (await Assert.ThrowsAnyAsync<HttpRequestException>(() => ptz.SavePresetAsync("Gate & road"))).Message, StringComparison.Ordinal);
        await ptz.MoveAsync(1, 0, 0);
        Assert.Contains("MovingPTZ", (await Assert.ThrowsAnyAsync<HttpRequestException>(() => ptz.SavePresetAsync("Yard"))).Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => { _ = ptz.SavePresetAsync(" "); });
        Assert.Equal(2, device.Presets.Count);
    }

    [Fact]
    public async Task ASavedPresetNeedsItsToken()
    {
        using var device = new OnvifTestDevice { Moves = OnvifMoves.PanTiltZoom, NoPresetToken = true };
        using var ptz = await PtzOf(device);
        Assert.NotNull(ptz);
        await Assert.ThrowsAsync<InvalidDataException>(() => ptz.SavePresetAsync("Yard"));
    }

    [Fact]
    public async Task LeavesOutWhatTheCameraCannotMove()
    {
        using var device = new OnvifTestDevice { Moves = OnvifMoves.Zoom };
        using var ptz = await PtzOf(device);
        Assert.NotNull(ptz);
        Assert.Equal((false, true), (ptz.CanPanTilt, ptz.CanZoom));
        await ptz.MoveAsync(1, 1, 0.5f);
        Assert.Equal(["ContinuousMove Zoom 0.5"], device.Movements);
        Assert.Empty(await ptz.GetPresetsAsync()); // it saves none, and answers GetPresets with a fault
    }

    [Theory]
    [InlineData(OnvifMoves.None, false)]
    [InlineData(OnvifMoves.None, true)]
    [InlineData(OnvifMoves.Nothing, false)]
    public async Task GivesNoneForACameraThatDoesNotMove(OnvifMoves moves, bool noGetServices)
    {
        using var device = new OnvifTestDevice { Moves = moves, NoGetServices = noGetServices };
        Assert.Null(await PtzOf(device));
    }

    [Theory]
    [InlineData(OnvifMedia.Media)]
    [InlineData(OnvifMedia.Media2)]
    public async Task GivesNoneForAProfileWithoutPtz(OnvifMedia services)
    {
        using var device = new OnvifTestDevice { Moves = OnvifMoves.PanTiltZoom, Services = services };
        Assert.Null(await PtzOf(device, stream: 1));
    }

    [Fact]
    public async Task ThrowsRatherThanGivesNoneWhereItCannotTell()
    {
        // Nothing listens any more: not a camera without PTZ.
        OnvifStream stream;
        OnvifDevice camera;
        using (var device = new OnvifTestDevice { Moves = OnvifMoves.PanTiltZoom })
        {
            camera = new OnvifDevice(device.DeviceService);
            stream = (await camera.GetStreamsAsync(Credential))[0];
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => camera.GetPtzAsync(stream, new NetworkCredential(OnvifTestDevice.User, "wrong")));
        }

        await Assert.ThrowsAsync<HttpRequestException>(() => camera.GetPtzAsync(stream, Credential));
    }

    [Fact]
    public async Task AStopNeverOvertakesTheMoveBeforeIt()
    {
        // The camera is slow over a move; the button is released before it has answered.
        using var device = new OnvifTestDevice { Moves = OnvifMoves.PanTiltZoom, MoveDelay = TimeSpan.FromMilliseconds(300) };
        using var ptz = await PtzOf(device);
        Assert.NotNull(ptz);
        var move = ptz.MoveAsync(1, 0, 0);
        var stop = ptz.StopAsync();
        await Task.WhenAll(move, stop);
        Assert.Equal(["ContinuousMove PanTilt 1 0 Zoom 0", "Stop true true"], device.Movements);
    }

    [Fact]
    public async Task ACallThatFailsOrIsCancelledDoesNotHoldUpTheNext()
    {
        using var device = new OnvifTestDevice { Moves = OnvifMoves.PanTiltZoom, NoHome = true };
        using var ptz = await PtzOf(device);
        Assert.NotNull(ptz);
        var e = await Assert.ThrowsAnyAsync<HttpRequestException>(() => ptz.GoHomeAsync());
        Assert.Contains("NoHomePosition", e.Message, StringComparison.Ordinal);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ptz.MoveAsync(1, 0, 0, cancellationToken: new CancellationToken(true)));
        await ptz.StopAsync();
        Assert.Equal(["Stop true true"], device.Movements);
    }

    [Fact]
    public async Task RefusesSpeedsAndTimeoutsOutOfRange()
    {
        using var device = new OnvifTestDevice { Moves = OnvifMoves.PanTiltZoom };
        using var ptz = await PtzOf(device);
        Assert.NotNull(ptz);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = ptz.MoveAsync(1.01f, 0, 0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = ptz.MoveAsync(0, -1.01f, 0); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = ptz.MoveAsync(0, 0, float.NaN); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = ptz.MoveAsync(0, 0, 0, TimeSpan.Zero); });
        Assert.Empty(device.Movements);
    }

    [Fact]
    public async Task MovesOverHttpsWithThePinnedCertificate()
    {
        using var certificate = LiveRtspsTests.SelfSigned("camera");
        using var device = new OnvifTestDevice { Moves = OnvifMoves.PanTiltZoom, Certificate = certificate };
        var camera = new OnvifDevice(device.DeviceService) { CertificateHash = LiveRtspsTests.Hash(certificate) };
        using var ptz = await camera.GetPtzAsync((await camera.GetStreamsAsync(Credential))[0], Credential);
        Assert.NotNull(ptz);
        await ptz.GoHomeAsync();
        Assert.Equal(["GotoHomePosition"], device.Movements);
    }

    private static async Task<OnvifPtz?> PtzOf(OnvifTestDevice device, int stream = 0)
    {
        var camera = new OnvifDevice(device.DeviceService);
        return await camera.GetPtzAsync((await camera.GetStreamsAsync(Credential))[stream], Credential);
    }
}
