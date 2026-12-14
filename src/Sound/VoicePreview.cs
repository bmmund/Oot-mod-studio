using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using OotModStudio.Mods;
using OotModStudio.Sound.Audio;

namespace OotModStudio.Sound;

/// Plays a voice cue for the editor: decodes its BWAV (DSP-ADPCM, see <see cref="DspAdpcm"/>) to a 16-bit WAV and
/// plays it on the host's player (<c>WavePlayer</c> on Windows). Decoded WAVs go in the cache the audio editor's
/// sounds share (<see cref="WavCache"/>), keyed by what the bank and stream reads would return, so a mod rebuilt since
/// plays its new version. The first lookup of a
/// cue that isn't Link's (Vo_PlChild_/Vo_PlAdult_) or named after its NV_ bank reads every voice bank once per dump,
/// which takes a moment: call Wav off the UI thread.
public static class VoicePreview
{
    const string Res = "Sound/Resource/";
    const int BankCacheSize = 4;

    static readonly object Gate = new();
    static readonly ConditionalWeakTable<Studio, Index> Indexes = new();
    static readonly LinkedList<(string Stamp, Audio.AudioBars Bars)> Banks = new();

    /// Which voice banks a dump has, and which bank holds each cue (by the game's own banks).
    sealed class Index
    {
        public required string DumpKey { get; init; }
        public required List<string> Paths { get; init; }                  // Player_Child, Player_Adult, then NV_*
        public Dictionary<string, string> CueBank { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Scanned { get; } = new(StringComparer.Ordinal);
        public bool Full { get; set; }
    }

    /// The cue as a WAV: found in whichever voice bank holds it (Player_Child/Adult, NV_*), read through the mod
    /// (<paramref name="modRoot"/>, so a rebuilt cue plays as the mod has it) else the game; a streamed cue (type 3)
    /// from Sound/Resource/Stream/&lt;cue&gt;.bwav. Null when no bank has it.
    public static byte[]? Wav(Studio studio, string cue, string? modRoot = null)
    {
        if (string.IsNullOrWhiteSpace(cue) || studio.Vanilla == null) return null;
        lock (Gate)
        {
            if (BankOf(studio, cue) is not { } bankPath) return null;
            string streamPath = $"{Res}Stream/{cue}.bwav";
            string bankStamp = ModdedRomfs.Stamp(studio, bankPath, modRoot);
            string key = $"{cue}\n{bankStamp}\n{ModdedRomfs.Stamp(studio, streamPath, modRoot)}";
            if (WavCache.Find("voice|" + key) is { } hit) return hit;

            var bars = LoadBank(studio, bankPath, modRoot, bankStamp);
            var e = bars?.Find(cue);
            if (e?.Bwav == null) return null;
            byte[] bwav = e.Bwav;
            if (e.Type == 3 && ModdedRomfs.Read(studio, streamPath, modRoot)?.Plain is { } stream && BwavInfo.Read(stream) != null)
                bwav = stream;                                   // else the prefetch: the start of the clip
            var (pcm, ch, rate) = DspAdpcm.Decode(bwav);
            var wav = DspAdpcm.ToWav(pcm, ch, rate);
            WavCache.Keep("voice|" + key, wav);
            return wav;
        }
    }

    // ------------------------------------------------------------------ finding the bank

    static Index IndexFor(Studio studio)
    {
        string dump = studio.DumpKey;
        if (Indexes.TryGetValue(studio, out var idx) && idx.DumpKey == dump) return idx;
        var nv = studio.Vanilla!.Paths
            .Where(p => p.StartsWith(Res + "NV_", StringComparison.Ordinal) && p.EndsWith(".bars.zs", StringComparison.Ordinal) && !p.Contains("/Stream/", StringComparison.Ordinal))
            .OrderBy(p => p, StringComparer.Ordinal);
        var paths = new List<string>();
        foreach (var p in new[] { $"{Res}Player_Child.bars.zs", $"{Res}Player_Adult.bars.zs" })
            if (studio.Vanilla.Exists(p)) paths.Add(p);
        paths.AddRange(nv);
        idx = new Index { DumpKey = dump, Paths = paths };
        Indexes.AddOrUpdate(studio, idx);
        return idx;
    }

    /// The game bank holding the cue: first the banks its name points at (Vo_PlChild_ -> Player_Child,
    /// NV_Malon_Child_Angry00 -> NV_Malon_Child), then every voice bank.
    static string? BankOf(Studio studio, string cue)
    {
        var idx = IndexFor(studio);
        if (idx.CueBank.TryGetValue(cue, out var known)) return known;
        if (idx.Full) return null;

        var guesses = new List<string>();
        if (cue.StartsWith("Vo_PlChild_", StringComparison.Ordinal)) guesses.Add($"{Res}Player_Child.bars.zs");
        if (cue.StartsWith("Vo_PlAdult_", StringComparison.Ordinal)) guesses.Add($"{Res}Player_Adult.bars.zs");
        guesses.AddRange(idx.Paths.Where(p => cue.StartsWith(BankName(p) + "_", StringComparison.Ordinal)).OrderByDescending(p => p.Length));
        foreach (var p in guesses.Where(idx.Paths.Contains))
        {
            Scan(studio, idx, p);
            if (idx.CueBank.TryGetValue(cue, out var hit)) return hit;
        }
        foreach (var p in idx.Paths) Scan(studio, idx, p);
        idx.Full = true;
        return idx.CueBank.GetValueOrDefault(cue);
    }

    static string BankName(string path) => Path.GetFileName(path).Split('.')[0];

    static void Scan(Studio studio, Index idx, string path)
    {
        if (!idx.Scanned.Add(path)) return;
        try
        {
            var plain = ModdedRomfs.ReadGame(studio, path)?.Plain;
            if (plain == null) return;
            foreach (var name in Names(plain)) idx.CueBank.TryAdd(name, path);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException or IOException) { }
    }

    /// The cue names of a BARS bank, read from the AMTAs only.
    static IEnumerable<string> Names(byte[] b)
    {
        if (b.Length < 0x10 || !b.AsSpan(0, 4).SequenceEqual("BARS"u8)) yield break;
        int n = (int)BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(0x0C));
        int tbl = 0x10 + 4 * n;
        for (int i = 0; i < n; i++)
        {
            int ao = (int)BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(tbl + 8 * i));
            if (ao < 0 || ao + 0x28 > b.Length || !b.AsSpan(ao, 4).SequenceEqual("AMTA"u8)) continue;
            int at = ao + 0x24 + (int)BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(ao + 0x24));
            if (at < 0 || at >= b.Length) continue;
            int z = b.AsSpan(at).IndexOf((byte)0);
            yield return Encoding.UTF8.GetString(b, at, z < 0 ? b.Length - at : z);
        }
    }

    static Audio.AudioBars? LoadBank(Studio studio, string path, string? modRoot, string stamp)
    {
        for (var node = Banks.First; node != null; node = node.Next)
            if (node.Value.Stamp == stamp) { Banks.Remove(node); Banks.AddFirst(node); return node.Value.Bars; }
        var plain = ModdedRomfs.Read(studio, path, modRoot)?.Plain;
        if (plain == null) return null;
        var bars = Audio.AudioBars.Parse(plain);
        Banks.AddFirst((stamp, bars));
        while (Banks.Count > BankCacheSize) Banks.RemoveLast();
        return bars;
    }

    // ------------------------------------------------------------------ playing

    internal static Func<byte[], bool>? PlayHook;
    internal static Action? StopHook;

    /// Plays a WAV and returns at once; the sound plays in the background. On Windows it plays on the app's one
    /// player (<c>WavePlayer</c>), wired by <c>Gui.WindowsAudioHost</c>, so whatever else was playing (another ▶,
    /// the Audio tab's bar) stops. Never throws for a bad device, bad data, or missing audio host: returns false.
    public static bool Play(byte[] wav) => PlayHook?.Invoke(wav) ?? false;

    public static void Stop() => StopHook?.Invoke();
}
