using CSharpFunctionalExtensions;
using Deskbar.Core.Voice;
using NAudio.CoreAudioApi;

namespace Deskbar.Windows.Voice;

// THE MICROPHONES WINDOWS HAS (Deskbar task 7387962b; the choice itself is AppState.VoiceMicrophone, see
// Core.Voice.MicrophonePick's header). Read through NAudio's MMDeviceEnumerator, the same Core Audio API the recorder
// captures with, so an id listed here is one Recorder.Start can open.
//
// Only ACTIVE capture endpoints are listed: a disabled or unplugged one cannot record, and Windows keeps a long tail of
// them (every headset ever plugged in). Each call enumerates afresh, because devices come and go while the app runs and
// both Manage's box and the microphone's menu are opened rarely. Every call is wrapped: a sound service that is not
// running, or a driver that throws, gives an empty list or None rather than an exception into a click handler.
public static class Microphones
{
    /// <summary>The active microphones, in Windows' own order, as id and name. Empty when none, or on any failure.</summary>
    public static IReadOnlyList<Microphone> List() =>
        Result.Try(() =>
        {
            using var enumerator = new MMDeviceEnumerator();
            using var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            return (IReadOnlyList<Microphone>)Enumerable.Range(0, devices.Count)
                .Select(i =>
                {
                    using var device = devices[i];
                    return new Microphone(device.ID, NameOf(device));
                })
                .ToList();
        }).GetValueOrDefault([]);

    /// <summary>The name of the microphone Windows uses by default now, or None when it has no default microphone.</summary>
    public static Maybe<string> DefaultName() =>
        Result.Try(() =>
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!enumerator.TryGetDefaultAudioEndpoint(DataFlow.Capture, Role.Console, out var device)) return Maybe<string>.None;
            using (device) return Maybe.From(NameOf(device));
        }).GetValueOrDefault(Maybe<string>.None);

    /// <summary>
    /// The device to record from: the active endpoint with <paramref name="id"/>, or the Windows default (the Console
    /// role, which is what sound settings call "Default device") when <paramref name="id"/> is null. None when the
    /// named one is unplugged or disabled. Throws what Windows throws when there is no default at all (E_NOTFOUND),
    /// which the recorder explains as "No microphone was found". The caller owns and disposes the device.
    /// </summary>
    internal static Maybe<MMDevice> Open(string? id)
    {
        using var enumerator = new MMDeviceEnumerator();
        if (id is null) return Maybe.From(enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console));
        var device = Result.Try(() => enumerator.GetDevice(id)).GetValueOrDefault();
        if (device is null) return Maybe<MMDevice>.None;
        if (Result.Try(() => device.State).GetValueOrDefault(DeviceState.NotPresent) == DeviceState.Active) return Maybe.From(device);
        device.Dispose();
        return Maybe<MMDevice>.None;
    }

    /// <summary>The name sound settings show for <paramref name="device"/>, e.g. "Analogue 1 + 2 (2- Focusrite USB Audio)".</summary>
    internal static string NameOf(MMDevice device) => Result.Try(() => device.FriendlyName).GetValueOrDefault("Microphone");
}
