using System.Buffers.Binary;

namespace OotModStudio.Dialogue.TextBox;

/// One glyph's metrics in font units: its glyph index, advance width and whether it has no outline (e.g. space).
public sealed class GameGlyph
{
    public ushort GlyphId;
    public float Advance;
    public bool Empty;
}

/// A scalable font of the game (.bfotf / .bfttf), read from memory. The file is the classic Nintendo wrapper:
/// big-endian u32 words XORed with 0xA6018502; word 0 is the magic 0x7F9A0218, word 1 the payload length and the
/// rest an ordinary sfnt (OpenType/CFF "OTTO" or TrueType). Metrics (head, hhea, cmap, hmtx) are parsed directly
/// in managed code; vector outlines for Windows rendering are built lazily on the Windows host from <see cref="SfntBytes"/>.
public sealed class GameFont : IDisposable
{
    public const uint Key = 0xA6018502, Magic = 0x7F9A0218;

    /// Removes the wrapper. Throws when the data is not a wrapped sfnt.
    public static byte[] Deobfuscate(ReadOnlySpan<byte> file)
    {
        if (file.Length < 12) throw new InvalidDataException("font file too short");
        if ((BinaryPrimitives.ReadUInt32BigEndian(file) ^ Key) != Magic) throw new InvalidDataException("not a wrapped game font (magic mismatch)");
        uint len = BinaryPrimitives.ReadUInt32BigEndian(file[4..]) ^ Key;
        if (len > file.Length - 8) throw new InvalidDataException("font length field is larger than the file");
        var o = new byte[len];
        int i = 0;
        for (; i + 4 <= len; i += 4) BinaryPrimitives.WriteUInt32BigEndian(o.AsSpan(i), BinaryPrimitives.ReadUInt32BigEndian(file[(8 + i)..]) ^ Key);
        for (int k = 0; i < len; i++, k++) o[i] = (byte)(file[8 + i] ^ (byte)(Key >> (24 - 8 * k)));
        if (!IsSfnt(o)) throw new InvalidDataException("the unwrapped font is not an sfnt");
        return o;
    }

    /// True for a plausible sfnt (or TTC): known version tag and a table directory that lies inside the data.
    public static bool IsSfnt(ReadOnlySpan<byte> f) => TryFindTableDirectory(f, out _);

    internal static bool TryFindTableDirectory(ReadOnlySpan<byte> f, out int dirOffset)
    {
        dirOffset = 0;
        if (f.Length < 12) return false;
        uint tag = BinaryPrimitives.ReadUInt32BigEndian(f);
        if (tag == 0x74746366) // 'ttcf' TrueType Collection
        {
            if (f.Length < 16) return false;
            uint numFonts = BinaryPrimitives.ReadUInt32BigEndian(f[8..]);
            if (numFonts == 0) return false;
            uint first = BinaryPrimitives.ReadUInt32BigEndian(f[12..]);
            if (first > (uint)(f.Length - 12)) return false;
            dirOffset = (int)first;
            tag = BinaryPrimitives.ReadUInt32BigEndian(f[dirOffset..]);
        }
        if (tag != 0x4F54544F && tag != 0x00010000 && tag != 0x74727565) return false;
        int n = BinaryPrimitives.ReadUInt16BigEndian(f[(dirOffset + 4)..]);
        if (n == 0 || (ulong)dirOffset + 12 + (ulong)n * 16 > (ulong)f.Length) return false;
        for (int i = 0; i < n; i++)
        {
            int e = dirOffset + 12 + i * 16;
            uint off = BinaryPrimitives.ReadUInt32BigEndian(f[(e + 8)..]), len = BinaryPrimitives.ReadUInt32BigEndian(f[(e + 12)..]);
            if ((ulong)off + len > (ulong)f.Length) return false;
        }
        return true;
    }

    public string Name { get; }
    public int UnitsPerEm { get; } = 1000;
    /// hhea ascender / descender (descender negative), in font units.
    public int Ascender { get; }
    public int Descender { get; }
    /// The deobfuscated sfnt bytes (for platform hosts that build vector outlines).
    public ReadOnlyMemory<byte> SfntBytes => _sfnt;

    readonly byte[] _sfnt;
    readonly int _dirOffset;
    readonly int _numHMetrics, _numGlyphs;
    readonly int _hmtxOff, _hmtxLen;
    readonly int _cmapSubOff, _cmapSubLen, _cmapFormat;
    readonly int _locaOff, _locaLen, _indexToLocFormat;
    readonly int _cffOff, _cffLen, _csCount, _csOffSize, _csOffPos, _csDataBase;
    readonly object _lock = new();
    readonly Dictionary<int, GameGlyph?> _glyphs = [];

    public GameFont(string name, byte[] sfnt)
    {
        if (!TryFindTableDirectory(sfnt, out _dirOffset)) throw new InvalidDataException($"{name}: not an sfnt font");
        Name = name; _sfnt = sfnt;
        _indexToLocFormat = -1;
        if (TryTable(0x68656164u /*head*/, out int headOff, out int headLen) && headLen >= 20)
        {
            UnitsPerEm = Math.Max(16, (int)BinaryPrimitives.ReadUInt16BigEndian(_sfnt.AsSpan(headOff + 18)));
            if (headLen >= 52) _indexToLocFormat = BinaryPrimitives.ReadInt16BigEndian(_sfnt.AsSpan(headOff + 50));
        }
        if (TryTable(0x68686561u /*hhea*/, out int hheaOff, out int hheaLen) && hheaLen >= 10)
        {
            Ascender = BinaryPrimitives.ReadInt16BigEndian(_sfnt.AsSpan(hheaOff + 4));
            Descender = BinaryPrimitives.ReadInt16BigEndian(_sfnt.AsSpan(hheaOff + 6));
            if (hheaLen >= 36) _numHMetrics = BinaryPrimitives.ReadUInt16BigEndian(_sfnt.AsSpan(hheaOff + 34));
        }
        else { Ascender = (int)(UnitsPerEm * 0.8f); Descender = -(int)(UnitsPerEm * 0.2f); }
        if (TryTable(0x6D617870u /*maxp*/, out int maxpOff, out int maxpLen) && maxpLen >= 6)
            _numGlyphs = BinaryPrimitives.ReadUInt16BigEndian(_sfnt.AsSpan(maxpOff + 4));
        TryTable(0x686D7478u /*hmtx*/, out _hmtxOff, out _hmtxLen);
        if (TryTable(0x636D6170u /*cmap*/, out int cmapOff, out int cmapLen) && cmapLen >= 4)
            (_cmapSubOff, _cmapSubLen, _cmapFormat) = SelectCmap(_sfnt, cmapOff, cmapLen);
        if (TryTable(0x6C6F6361u /*loca*/, out int locaOff, out int locaLen) && TryTable(0x676C7966u /*glyf*/, out _, out _))
        {
            _locaOff = locaOff; _locaLen = locaLen;
        }
        else if (TryTable(0x43464620u /*CFF */, out int cffOff, out int cffLen) && cffLen >= 4)
        {
            _cffOff = cffOff; _cffLen = cffLen;
            (_csCount, _csOffSize, _csOffPos, _csDataBase) = InitCffCharStrings(_sfnt.AsSpan(cffOff, cffLen));
        }
    }

    bool TryTable(uint tag, out int off, out int len)
    {
        int n = BinaryPrimitives.ReadUInt16BigEndian(_sfnt.AsSpan(_dirOffset + 4));
        for (int i = 0; i < n; i++)
        {
            int e = _dirOffset + 12 + i * 16;
            if (BinaryPrimitives.ReadUInt32BigEndian(_sfnt.AsSpan(e)) != tag) continue;
            off = (int)BinaryPrimitives.ReadUInt32BigEndian(_sfnt.AsSpan(e + 8));
            len = (int)BinaryPrimitives.ReadUInt32BigEndian(_sfnt.AsSpan(e + 12));
            return true;
        }
        off = len = 0;
        return false;
    }

    static (int SubOff, int SubLen, int Format) SelectCmap(byte[] sfnt, int cmapOff, int cmapLen)
    {
        var cmap = sfnt.AsSpan(cmapOff, cmapLen);
        int numSub = BinaryPrimitives.ReadUInt16BigEndian(cmap[2..]);
        int bestRank = int.MaxValue, bestOff = 0, bestLen = 0, bestFmt = 0;
        for (int i = 0; i < numSub && 4 + i * 8 + 8 <= cmapLen; i++)
        {
            int r = 4 + i * 8;
            int platform = BinaryPrimitives.ReadUInt16BigEndian(cmap[r..]);
            int encoding = BinaryPrimitives.ReadUInt16BigEndian(cmap[(r + 2)..]);
            uint relOff = BinaryPrimitives.ReadUInt32BigEndian(cmap[(r + 4)..]);
            if (relOff > (uint)cmapLen - 2) continue;
            int subRel = (int)relOff, avail = cmapLen - subRel;
            int fmt = BinaryPrimitives.ReadUInt16BigEndian(cmap[subRel..]);
            int subLen;
            if (fmt == 12)
            {
                if (avail < 16) continue;
                uint rawLen = BinaryPrimitives.ReadUInt32BigEndian(cmap[(subRel + 4)..]);
                subLen = rawLen >= 16 && rawLen <= (uint)avail ? (int)rawLen : avail;
            }
            else if (fmt == 4)
            {
                if (avail < 16) continue;
                int rawLen = BinaryPrimitives.ReadUInt16BigEndian(cmap[(subRel + 2)..]);
                subLen = rawLen >= 16 && rawLen <= avail ? rawLen : avail;
            }
            else continue;

            int rank = (platform, encoding, fmt) switch
            {
                (3, 10, 12) => 0,
                (0, 4, 12) => 1,
                (3, 1, 4) => 2,
                (0, 3, 4) => 3,
                (0 or 3, _, 12) => 4,
                (_, _, 12) => 5,
                (0 or 3, _, 4) => 6,
                _ => 7,
            };
            if (rank < bestRank)
            {
                bestRank = rank;
                bestOff = cmapOff + subRel;
                bestLen = subLen;
                bestFmt = fmt;
            }
        }
        return (bestOff, bestLen, bestFmt);
    }

    public bool Has(int codepoint) => Glyph(codepoint) != null;

    /// The glyph metrics of a character; null when the font has none.
    public GameGlyph? Glyph(int codepoint)
    {
        if (codepoint is < 0 or > 0x10FFFF) return null;
        lock (_lock)
        {
            if (_glyphs.TryGetValue(codepoint, out var g)) return g;
            ushort gid = LookupGlyphId(codepoint);
            if (gid == 0 || (_numGlyphs > 0 && gid >= _numGlyphs)) g = null;
            else g = new GameGlyph { GlyphId = gid, Advance = AdvanceWidth(gid), Empty = IsEmptyGlyph(gid) };
            _glyphs[codepoint] = g;
            return g;
        }
    }

    ushort LookupGlyphId(int codepoint)
    {
        if (_cmapSubLen == 0) return 0;
        var sub = _sfnt.AsSpan(_cmapSubOff, _cmapSubLen);
        return _cmapFormat == 12 ? LookupFormat12(sub, (uint)codepoint) : LookupFormat4(sub, codepoint);
    }

    static ushort LookupFormat4(ReadOnlySpan<byte> sub, int codepoint)
    {
        if (codepoint is < 0 or > 0xFFFF || sub.Length < 16) return 0;
        int segCountX2 = BinaryPrimitives.ReadUInt16BigEndian(sub[6..]);
        int segCount = segCountX2 >> 1;
        if (segCount == 0 || 16 + 4 * segCountX2 > sub.Length) return 0;
        int endOff = 14, startOff = 16 + segCountX2, deltaOff = 16 + 2 * segCountX2, rangeOff = 16 + 3 * segCountX2;

        int lo = 0, hi = segCount - 1, seg = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int end = BinaryPrimitives.ReadUInt16BigEndian(sub[(endOff + mid * 2)..]);
            if (end >= codepoint) { seg = mid; hi = mid - 1; }
            else lo = mid + 1;
        }
        if (seg < 0) return 0;
        int start = BinaryPrimitives.ReadUInt16BigEndian(sub[(startOff + seg * 2)..]);
        if (codepoint < start) return 0;
        short delta = BinaryPrimitives.ReadInt16BigEndian(sub[(deltaOff + seg * 2)..]);
        int roPos = rangeOff + seg * 2;
        int ro = BinaryPrimitives.ReadUInt16BigEndian(sub[roPos..]);
        if (ro == 0) return unchecked((ushort)(codepoint + delta));
        int gidPos = roPos + ro + (codepoint - start) * 2;
        if (gidPos < 0 || gidPos + 2 > sub.Length) return 0;
        ushort gid = BinaryPrimitives.ReadUInt16BigEndian(sub[gidPos..]);
        return gid == 0 ? (ushort)0 : unchecked((ushort)(gid + delta));
    }

    static ushort LookupFormat12(ReadOnlySpan<byte> sub, uint codepoint)
    {
        if (sub.Length < 16) return 0;
        uint rawGroups = BinaryPrimitives.ReadUInt32BigEndian(sub[12..]);
        int count = (int)Math.Min(rawGroups, (uint)((sub.Length - 16) / 12));
        int lo = 0, hi = count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int g = 16 + mid * 12;
            uint start = BinaryPrimitives.ReadUInt32BigEndian(sub[g..]);
            uint end = BinaryPrimitives.ReadUInt32BigEndian(sub[(g + 4)..]);
            if (codepoint < start) hi = mid - 1;
            else if (codepoint > end) lo = mid + 1;
            else
            {
                uint gid = BinaryPrimitives.ReadUInt32BigEndian(sub[(g + 8)..]) + (codepoint - start);
                return gid <= 0xFFFF ? (ushort)gid : (ushort)0;
            }
        }
        return 0;
    }

    float AdvanceWidth(ushort gid)
    {
        if (_hmtxLen < 4 || _numHMetrics <= 0) return 0;
        int maxIdx = Math.Min(_numHMetrics, _hmtxLen / 4) - 1;
        if (maxIdx < 0) return 0;
        int idx = gid <= maxIdx ? gid : maxIdx;
        return BinaryPrimitives.ReadUInt16BigEndian(_sfnt.AsSpan(_hmtxOff + idx * 4));
    }

    bool IsEmptyGlyph(ushort gid)
    {
        if (_locaLen > 0)
        {
            var loca = _sfnt.AsSpan(_locaOff, _locaLen);
            if (_indexToLocFormat == 0)
            {
                int pos = gid * 2;
                if (pos + 4 <= loca.Length)
                    return BinaryPrimitives.ReadUInt16BigEndian(loca[pos..]) >= BinaryPrimitives.ReadUInt16BigEndian(loca[(pos + 2)..]);
            }
            else if (_indexToLocFormat == 1)
            {
                int pos = gid * 4;
                if (pos + 8 <= loca.Length)
                    return BinaryPrimitives.ReadUInt32BigEndian(loca[pos..]) >= BinaryPrimitives.ReadUInt32BigEndian(loca[(pos + 4)..]);
            }
        }
        if (_csCount > 0)
        {
            if (gid >= _csCount) return true;
            var cs = CffIndexItem(_sfnt.AsSpan(_cffOff, _cffLen), _csOffSize, _csOffPos, _csDataBase, gid);
            return IsEmptyCffCharString(cs);
        }
        return false;
    }

    // ------------------------------------------------------------------ CFF CharStrings (empty-glyph check)

    static (int Count, int OffSize, int OffPos, int DataBase) InitCffCharStrings(ReadOnlySpan<byte> cff)
    {
        if (cff[0] != 1) return default;
        int hdr = cff[2];
        if (hdr < 4 || hdr >= cff.Length) return default;
        if (!TryCffIndex(cff, hdr, out _, out _, out _, out _, out int p)) return default; // Name INDEX
        if (!TryCffIndex(cff, p, out int topCount, out int topOffSize, out int topOffPos, out int topDataBase, out _) || topCount < 1) return default; // Top DICT INDEX
        var topDict = CffIndexItem(cff, topOffSize, topOffPos, topDataBase, 0);
        int csOff = -1, lastInt = 0;
        bool hasInt = false;
        for (int i = 0; i < topDict.Length;)
        {
            byte b0 = topDict[i++];
            if (b0 <= 21)
            {
                if (b0 == 12) { if (i < topDict.Length) i++; }
                else if (b0 == 17 && hasInt) { csOff = lastInt; break; }
                hasInt = false;
            }
            else if (b0 == 28 && i + 2 <= topDict.Length) { lastInt = BinaryPrimitives.ReadInt16BigEndian(topDict[i..]); i += 2; hasInt = true; }
            else if (b0 == 29 && i + 4 <= topDict.Length) { lastInt = BinaryPrimitives.ReadInt32BigEndian(topDict[i..]); i += 4; hasInt = true; }
            else if (b0 == 30)
            {
                while (i < topDict.Length) { byte nb = topDict[i++]; if ((nb >> 4) == 0xF || (nb & 0xF) == 0xF) break; }
                hasInt = false;
            }
            else if (b0 is >= 32 and <= 246) { lastInt = b0 - 139; hasInt = true; }
            else if (b0 is >= 247 and <= 250 && i < topDict.Length) { lastInt = (b0 - 247) * 256 + topDict[i++] + 108; hasInt = true; }
            else if (b0 is >= 251 and <= 254 && i < topDict.Length) { lastInt = -(b0 - 251) * 256 - topDict[i++] - 108; hasInt = true; }
            else break;
        }
        if (csOff > 0 && TryCffIndex(cff, csOff, out int count, out int offSize, out int offPos, out int dataBase, out _) && count > 0)
            return (count, offSize, offPos, dataBase);
        return default;
    }

    static bool TryCffIndex(ReadOnlySpan<byte> cff, int pos, out int count, out int offSize, out int offsetsPos, out int dataBase, out int nextPos)
    {
        count = offSize = offsetsPos = dataBase = nextPos = 0;
        if (pos < 0 || pos + 2 > cff.Length) return false;
        count = BinaryPrimitives.ReadUInt16BigEndian(cff[pos..]);
        if (count == 0) { nextPos = pos + 2; return true; }
        if (pos + 3 > cff.Length) return false;
        offSize = cff[pos + 2];
        if (offSize is < 1 or > 4) return false;
        offsetsPos = pos + 3;
        long offsetsBytes = (long)(count + 1) * offSize;
        if (offsetsPos + offsetsBytes > cff.Length) return false;
        dataBase = offsetsPos + (int)offsetsBytes - 1;
        int lastOff = ReadCffOffset(cff, offsetsPos + count * offSize, offSize);
        if (lastOff < 1 || (long)dataBase + lastOff > cff.Length) return false;
        nextPos = dataBase + lastOff;
        return true;
    }

    static int ReadCffOffset(ReadOnlySpan<byte> b, int pos, int offSize)
    {
        int v = 0;
        for (int i = 0; i < offSize; i++) v = (v << 8) | b[pos + i];
        return v;
    }

    static ReadOnlySpan<byte> CffIndexItem(ReadOnlySpan<byte> cff, int offSize, int offsetsPos, int dataBase, int index)
    {
        int o0 = ReadCffOffset(cff, offsetsPos + index * offSize, offSize);
        int o1 = ReadCffOffset(cff, offsetsPos + (index + 1) * offSize, offSize);
        return o0 >= 1 && o1 >= o0 && dataBase + o1 <= cff.Length ? cff.Slice(dataBase + o0, o1 - o0) : default;
    }

    /// A Type 2 CharString with no path (such as space) holds only an optional width operand followed by endchar (14).
    static bool IsEmptyCffCharString(ReadOnlySpan<byte> cs)
    {
        int ops = 0, i = 0;
        while (i < cs.Length)
        {
            byte b0 = cs[i++];
            if (b0 == 28 && i + 2 <= cs.Length) { i += 2; ops++; }
            else if (b0 is >= 32 and <= 246) ops++;
            else if (b0 is >= 247 and <= 254 && i < cs.Length) { i++; ops++; }
            else if (b0 == 255 && i + 4 <= cs.Length) { i += 4; ops++; }
            else return b0 == 14 && ops <= 1;
        }
        return true;
    }

    public void Dispose() { }
}
