using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace OotModStudio.Sound.Audio;

/// What Windows itself decodes (Media Foundation: .mp3, .flac, .m4a/.aac, .wma, compressed .wav), read to 16-bit PCM
/// at the file's own rate and channel count. The COM objects are called through their tables, as only a few calls of
/// each are needed (indexes from mfreadwrite.h and mfobjects.h).
static unsafe class WindowsAudio
{
    const uint FirstAudioStream = 0xFFFFFFFD, AllStreams = 0xFFFFFFFE;
    const uint EndOfStream = 2, Error = 1, TypeChanged = 0x20;
    static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), SubType = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5"),
        Audio = new("73647561-0000-0010-8000-00aa00389b71"), PcmFormat = new("00000001-0000-0010-8000-00aa00389b71"),
        ChannelCount = new("37e48bf5-645e-4c5b-89de-ada9e29b696a"), SampleRate = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba"), Bits = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");

    [SupportedOSPlatform("windows")] [DllImport("mfplat.dll")] static extern int MFStartup(uint version, uint flags);
    [SupportedOSPlatform("windows")] [DllImport("mfplat.dll")] static extern int MFShutdown();
    [SupportedOSPlatform("windows")] [DllImport("mfplat.dll")] static extern int MFCreateMediaType(out IntPtr type);
    [SupportedOSPlatform("windows")] [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] static extern int MFCreateSourceReaderFromURL(string url, IntPtr attributes, out IntPtr reader);

    /// The file's sound. <see cref="InvalidDataException"/> when Windows can't decode it (or it has no sound).
    public static AudioImport.Pcm Read(string file)
    {
        string name = Path.GetFileName(file);
        if (!OperatingSystem.IsWindows())
            throw new NotSupportedException($"{name}: decoding audio formats other than .wav and .ogg requires Windows Media Foundation. Convert the file to .wav or .ogg.");
        // Media Foundation's objects want a multi-threaded apartment: a thread of its own when called from the window's
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return Task.Run(() => Read(file)).GetAwaiter().GetResult();
        try
        {
            Check(MFStartup(0x00020070, 1), name);
            try { return Decode(Path.GetFullPath(file), name); }
            finally { MFShutdown(); }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new NotSupportedException($"{name}: this Windows has no media decoders (an N edition needs the Media Feature Pack). Convert the file to .wav or .ogg.", e);
        }
    }

    static void** Table(IntPtr o) => *(void***)o;
    static void Check(int hr, string name) { if (hr < 0) throw new InvalidDataException($"{name} isn't a sound file Windows can decode (0x{hr:X8})."); }
    static void Release(ref IntPtr o) { if (o != IntPtr.Zero) Marshal.Release(o); o = IntPtr.Zero; }
    static void Set(IntPtr type, Guid key, Guid value) => Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, int>)Table(type)[24])(type, &key, &value));
    static void Set(IntPtr type, Guid key, uint value) => Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint, int>)Table(type)[21])(type, &key, value));
    static uint Get(IntPtr type, Guid key) { uint v; return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint*, int>)Table(type)[7])(type, &key, &v) < 0 ? 0 : v; }

    [SupportedOSPlatform("windows")]
    static AudioImport.Pcm Decode(string path, string name)
    {
        IntPtr reader = IntPtr.Zero, want = IntPtr.Zero;
        try
        {
            Check(MFCreateSourceReaderFromURL(path, IntPtr.Zero, out reader), name);
            var r = Table(reader);
            ((delegate* unmanaged[Stdcall]<IntPtr, uint, int, int>)r[4])(reader, AllStreams, 0);          // SetStreamSelection: the sound only
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, int, int>)r[4])(reader, FirstAudioStream, 1), name);
            Marshal.ThrowExceptionForHR(MFCreateMediaType(out want));
            Set(want, MajorType, Audio); Set(want, SubType, PcmFormat); Set(want, Bits, 16);
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint*, IntPtr, int>)r[7])(reader, FirstAudioStream, null, want), name);   // SetCurrentMediaType

            var (channels, rate) = Format(reader, name);
            using var pcm = new MemoryStream();
            while (true)
            {
                uint actual, flags; long time; IntPtr sample;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint*, uint*, long*, IntPtr*, int>)r[9])(reader, FirstAudioStream, 0, &actual, &flags, &time, &sample), name);
                try
                {
                    if ((flags & Error) != 0) throw new InvalidDataException($"{name} breaks off: its sound can't be decoded to the end.");
                    // an AAC file can say its real channels and rate only with the first samples
                    if ((flags & TypeChanged) != 0)
                    {
                        var now = Format(reader, name);
                        if (pcm.Length > 0 && now != (channels, rate)) throw new InvalidDataException($"{name} changes its channels or rate on the way.");
                        (channels, rate) = now;
                    }
                    if (sample != IntPtr.Zero) Append(sample, pcm);
                }
                finally { Release(ref sample); }
                if ((flags & EndOfStream) != 0) break;
                if (pcm.Length > int.MaxValue - (64 << 20)) throw new InvalidDataException($"{name} is too long.");
            }
            int count = (int)(pcm.Length / 2);
            count -= count % channels;
            if (count == 0) throw new InvalidDataException($"{name} has no sound in it.");
            return new AudioImport.Pcm(MemoryMarshal.Cast<byte, short>(pcm.GetBuffer().AsSpan(0, count * 2)).ToArray(), channels, rate);
        }
        finally { Release(ref want); Release(ref reader); }
    }

    static (int Channels, int Rate) Format(IntPtr reader, string name)
    {
        IntPtr type = IntPtr.Zero;
        try
        {
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Table(reader)[6])(reader, FirstAudioStream, &type), name);   // GetCurrentMediaType
            int ch = (int)Get(type, ChannelCount), rate = (int)Get(type, SampleRate);
            if (ch <= 0 || rate <= 0 || Get(type, Bits) != 16) throw new InvalidDataException($"{name}: its sound format can't be read.");
            return (ch, rate);
        }
        finally { Release(ref type); }
    }

    static void Append(IntPtr sample, MemoryStream to)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Table(sample)[41])(sample, &buffer));   // ConvertToContiguousBuffer
            byte* data; uint max, length;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, uint*, int>)Table(buffer)[3])(buffer, &data, &max, &length));   // Lock
            try { to.Write(new ReadOnlySpan<byte>(data, (int)length)); }
            finally { ((delegate* unmanaged[Stdcall]<IntPtr, int>)Table(buffer)[4])(buffer); }
        }
        finally { Release(ref buffer); }
    }
}
