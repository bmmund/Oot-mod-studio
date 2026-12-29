using System.Runtime.CompilerServices;
using OotModStudio.Sound;
using OotModStudio.Sound.Audio;

namespace OotModStudio.Gui;

/// Wires <see cref="VoicePreview"/> playback hooks to Windows' <see cref="WavePlayer"/> (winmm).
internal static class WindowsAudioHost
{
    static readonly object PlayGate = new();
    static readonly WavePlayer Player = new();

    [ModuleInitializer]
    internal static void Register()
    {
        VoicePreview.PlayHook = Play;
        VoicePreview.StopHook = Stop;
    }

    static bool Play(byte[] wav)
    {
        lock (PlayGate)
        {
            if (wav == null || wav.Length <= 44 || !Player.Load(wav)) return false;
            Player.Play();
            return Player.Ok;
        }
    }

    static void Stop()
    {
        lock (PlayGate) Player.Stop();
    }
}
