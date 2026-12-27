using NAudio.CoreAudioApi;
using InterviewPilot.Models;

namespace InterviewPilot.Services;

public static class AudioDeviceService
{
    public static IReadOnlyList<AudioDeviceOption> GetRenderDevices()
    {
        var result = new List<AudioDeviceOption>();

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string defaultId = string.Empty;
            if (enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
            {
                using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                defaultId = defaultDevice.ID;
            }

            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var device in devices)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(device.FriendlyName)) continue;
                    result.Add(new AudioDeviceOption(device.ID, device.FriendlyName, device.ID == defaultId));
                }
                finally
                {
                    device.Dispose();
                }
            }
        }
        catch
        {
            // Returning an empty list lets the UI show a friendly "no devices" message.
        }

        return result
            .OrderByDescending(d => d.IsDefault)
            .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static MMDevice? OpenDevice(string? deviceId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                return enumerator.GetDevice(deviceId);
            }

            return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }
        catch
        {
            return null;
        }
    }
}
