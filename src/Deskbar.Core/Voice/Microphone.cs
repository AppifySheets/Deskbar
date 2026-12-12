using CSharpFunctionalExtensions;

namespace Deskbar.Core.Voice;

/// <summary>
/// A microphone a voice note can record from: Windows' endpoint id for it (stable while the device stays plugged into
/// the same port) and the name Windows' sound settings show, e.g. "Analogue 1 + 2 (2- Focusrite USB Audio)".
/// </summary>
public sealed record Microphone(string Id, string Name);

// WHICH MICROPHONE A VOICE NOTE RECORDS FROM (Deskbar task 7387962b, Petre: "microphone picks up no[thing], let's add a
// microphone selection"). Voice notes first recorded from the Windows default capture device only. On a PC with more
// than one input (Petre's has a USB capture interface and a Focusrite), the default is often the wrong one: the note
// then records silence and the line says "No words were heard". AppState.VoiceMicrophone names the chosen one; null
// means "Windows default", which follows whatever Windows' sound settings say at the moment a note starts.
//
// The list of devices is the Windows layer's (Deskbar.Windows.Voice.Microphones, NAudio's MMDeviceEnumerator); this
// file holds only the part that needs no device: turning what a person typed after `voice-microphone` into a choice.
public static class MicrophonePick
{
    /// <summary>
    /// What <c>voice-microphone &lt;word&gt;</c> picks from <paramref name="present"/>: <c>default</c> is None (Windows
    /// default); otherwise an exact id, an exact name (any case), or the one name containing the word. Two or more names
    /// containing it, or none, is a failure naming the choices, so a script never records from a guess.
    /// </summary>
    public static Result<Maybe<Microphone>> Resolve(IReadOnlyList<Microphone> present, string word)
    {
        var wanted = word.Trim();
        if (wanted.Equals("default", StringComparison.OrdinalIgnoreCase)) return Result.Success(Maybe<Microphone>.None);
        var exact = present.FirstOrDefault(m => m.Id == wanted || m.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return Result.Success(Maybe.From(exact));
        var partial = present.Where(m => m.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        return partial.Count == 1
            ? Result.Success(Maybe.From(partial[0]))
            : Result.Failure<Maybe<Microphone>>(
                (partial.Count == 0 ? $"No microphone is called \"{wanted}\"." : $"\"{wanted}\" matches more than one microphone.")
                + (present.Count == 0 ? " Windows reports no microphone." : $" The microphones: {string.Join("; ", present.Select(m => m.Name))}."));
    }
}
