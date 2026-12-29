#if LIVE
using System.Net;
using ManagedCodecs.Playback;

namespace ManagedCodecs.Cli;

/// <summary>mcdec --onvif: the ONVIF cameras on the machine's networks, and their streams (docs/decisions/2026-11-27-live-onvif.md).</summary>
internal static class OnvifList
{
    public static int Run(TimeSpan wait, string? user, string? password)
    {
        var devices = OnvifDiscovery.FindAsync(wait).GetAwaiter().GetResult();
        Console.WriteLine($"{devices.Count} ONVIF device(s)");
        int failed = 0;
        foreach (var device in devices)
        {
            Console.WriteLine($"{device.Name ?? "(no name)"} | {device.Hardware ?? "(no hardware)"} | {device.Endpoint} | {string.Join(" ", device.Addresses.Select(a => a.OriginalString))}");
            if (user is null)
            {
                continue;
            }

            try
            {
                var credential = new NetworkCredential(user, password ?? "");
                foreach (var stream in device.GetStreamsAsync(credential).GetAwaiter().GetResult())
                {
                    Console.WriteLine($"  {stream}");
                    using var ptz = device.GetPtzAsync(stream, credential).GetAwaiter().GetResult();
                    if (ptz is not null)
                    {
                        // Only asks: it doesn't move the camera.
                        string moves = string.Join(", ", new[] { ptz.CanPanTilt ? "pan/tilt" : "", ptz.CanZoom ? "zoom" : "" }.Where(m => m.Length > 0));
                        Console.WriteLine($"    moves: {moves}; presets: {string.Join(", ", ptz.GetPresetsAsync().GetAwaiter().GetResult())}");
                    }
                }
            }
            catch (Exception e) when (e is HttpRequestException or UnauthorizedAccessException or InvalidDataException)
            {
                Console.WriteLine($"  streams: {e.Message}");
                failed++;
            }
        }

        return failed == 0 ? 0 : 1;
    }
}
#endif
