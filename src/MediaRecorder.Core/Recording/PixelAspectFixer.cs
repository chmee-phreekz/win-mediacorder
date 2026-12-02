using System;
using System.Collections.Generic;
using System.IO;

namespace MediaRecorder.Core.Recording;

/// <summary>Ergebnis von <see cref="PixelAspectFixer.Fix"/>; <see cref="Details"/> ist fürs Protokoll gedacht.</summary>
public sealed record PixelAspectFixResult(bool Changed, string Details);

/// <summary>
/// Setzt das Pixel-Seitenverhältnis einer fertigen MP4/MOV-Datei auf 1:1 (quadratische Pixel), ohne das Bild neu zu kodieren.
/// Hintergrund: Manche Grabber melden Windows ein falsches Pixel-Seitenverhältnis (z. B. 16:9 statt 1:1); Media Foundation
/// übernimmt das in die Aufnahme, und Premiere zeigt die Datei dann verzerrt an. Korrigiert werden nur Metadaten, alle an
/// Ort und Stelle und ohne Längenänderung:
/// <list type="bullet">
/// <item>„pasp“-Box im Sample-Eintrag (avc1/avc3/hvc1/hev1),</item>
/// <item>VUI-Feld sample_aspect_ratio im H.264-/HEVC-SPS (in avcC/hvcC und in den Keyframes im mdat),</item>
/// <item>Anzeigebreite/-höhe im „tkhd“ der Videospur.</item>
/// </list>
/// Dateien mit quadratischen Pixeln bleiben unverändert. Wirft nie; Fehler stehen in <see cref="PixelAspectFixResult.Details"/>.
/// </summary>
public static class PixelAspectFixer
{
    public static PixelAspectFixResult Fix(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            return FixCore(fs);
        }
        catch (Exception ex)
        {
            return new PixelAspectFixResult(false, $"Pixel-Seitenverhältnis nicht prüfbar: {ex.Message}");
        }
    }

    internal static PixelAspectFixResult FixCore(FileStream fs)
    {
        // moov auf oberster Ebene suchen
        long pos = 0, len = fs.Length;
        long moovStart = -1, moovSize = 0;
        int headerSize = 0;
        var header = new byte[16];
        while (pos + 8 <= len)
        {
            fs.Position = pos;
            ReadExactly(fs, header, 8);
            long size = ReadU32(header, 0);
            string type = System.Text.Encoding.ASCII.GetString(header, 4, 4);
            int hs = 8;
            if (size == 1)
            {
                ReadExactly(fs, header, 8);
                size = (long)ReadU64(header, 0);
                hs = 16;
            }
            else if (size == 0) size = len - pos;
            if (size < hs || pos + size > len) break;
            if (type == "moov") { moovStart = pos; moovSize = size; headerSize = hs; break; }
            pos += size;
        }
        if (moovStart < 0) return new PixelAspectFixResult(false, "Keine MP4-Datei (kein moov), Pixel-Seitenverhältnis nicht geprüft.");
        if (moovSize > 256L * 1024 * 1024) return new PixelAspectFixResult(false, "moov zu groß, Pixel-Seitenverhältnis nicht geprüft.");

        var moov = new byte[moovSize];
        fs.Position = moovStart;
        ReadExactly(fs, moov, moov.Length);

        var log = new List<string>();
        bool moovChanged = false, mdatChanged = false;
        foreach (var (trakStart, trakEnd) in Children(moov, headerSize, moov.Length, "trak"))
        {
            var r = FixTrack(fs, moov, trakStart, trakEnd, log);
            moovChanged |= r.MoovChanged;
            mdatChanged |= r.MdatChanged;
        }

        if (moovChanged)
        {
            fs.Position = moovStart;
            fs.Write(moov, 0, moov.Length);
        }
        if (moovChanged || mdatChanged) fs.Flush(true);

        bool changed = moovChanged || mdatChanged;
        string details = log.Count == 0 ? "Pixel-Seitenverhältnis: keine Videospur gefunden."
                       : "Pixel-Seitenverhältnis: " + string.Join("; ", log) + (changed ? " → auf 1:1 korrigiert." : ".");
        return new PixelAspectFixResult(changed, details);
    }

    private static (bool MoovChanged, bool MdatChanged) FixTrack(FileStream fs, byte[] m, int trakStart, int trakEnd, List<string> log)
    {
        int tkhd = FindChild(m, trakStart, trakEnd, "tkhd");
        int mdia = FindChild(m, trakStart, trakEnd, "mdia");
        if (mdia < 0) return default;
        int mdiaEnd = mdia + (int)ReadU32(m, mdia);
        int hdlr = FindChild(m, mdia + 8, mdiaEnd, "hdlr");
        if (hdlr < 0 || System.Text.Encoding.ASCII.GetString(m, hdlr + 16, 4) != "vide") return default;
        int minf = FindChild(m, mdia + 8, mdiaEnd, "minf");
        if (minf < 0) return default;
        int minfEnd = minf + (int)ReadU32(m, minf);
        int stbl = FindChild(m, minf + 8, minfEnd, "stbl");
        if (stbl < 0) return default;
        int stblEnd = stbl + (int)ReadU32(m, stbl);
        int stsd = FindChild(m, stbl + 8, stblEnd, "stsd");
        if (stsd < 0) return default;
        int stsdEnd = stsd + (int)ReadU32(m, stsd);

        bool moovChanged = false, mdatChanged = false, nonSquare = false;
        int codedW = 0, codedH = 0, nalLengthSize = 4;
        bool? hevc = null;

        // stsd: FullBox (4) + entry_count (4), dann Sample-Einträge
        for (int e = stsd + 16; e + 8 <= stsdEnd;)
        {
            int eSize = (int)ReadU32(m, e);
            if (eSize < 8 || e + eSize > stsdEnd) break;
            string eType = System.Text.Encoding.ASCII.GetString(m, e + 4, 4);
            bool isAvc = eType is "avc1" or "avc3";
            bool isHevc = eType is "hvc1" or "hev1";
            if ((isAvc || isHevc) && eSize >= 86)
            {
                hevc = isHevc;
                codedW = ReadU16(m, e + 32);
                codedH = ReadU16(m, e + 34);
                for (int c = e + 86; c + 8 <= e + eSize;)
                {
                    int cSize = (int)ReadU32(m, c);
                    if (cSize < 8 || c + cSize > e + eSize) break;
                    string cType = System.Text.Encoding.ASCII.GetString(m, c + 4, 4);
                    if (cType == "pasp" && cSize >= 16)
                    {
                        uint h = ReadU32(m, c + 8), v = ReadU32(m, c + 12);
                        log.Add($"pasp {h}:{v}");
                        if (h != v)
                        {
                            nonSquare = true;
                            WriteU32(m, c + 8, 1);
                            WriteU32(m, c + 12, 1);
                            moovChanged = true;
                        }
                    }
                    else if (cType == "avcC" && isAvc)
                    {
                        var r = FixAvcC(m, c + 8, c + cSize, log);
                        nalLengthSize = r.NalLengthSize;
                        nonSquare |= r.NonSquare;
                        moovChanged |= r.Changed;
                    }
                    else if (cType == "hvcC" && isHevc)
                    {
                        var r = FixHvcC(m, c + 8, c + cSize, log);
                        nalLengthSize = r.NalLengthSize;
                        nonSquare |= r.NonSquare;
                        moovChanged |= r.Changed;
                    }
                    c += cSize;
                }
            }
            e += eSize;
        }
        if (hevc is null) return default;

        // Parameter-Sets können zusätzlich im Datenstrom stehen (vor jedem Keyframe): dort ebenfalls korrigieren.
        try
        {
            var r = FixInBandSps(fs, m, stbl + 8, stblEnd, nalLengthSize, hevc.Value, log);
            nonSquare |= r.NonSquare;
            mdatChanged |= r.Changed;
        }
        catch (Exception ex)
        {
            log.Add($"SPS im Datenstrom nicht prüfbar ({ex.Message})");
        }

        // tkhd: Anzeigegröße = Speichergröße, sobald die Pixel quadratisch sind (nur ohne Drehung).
        if (nonSquare && tkhd >= 0 && codedW > 0 && codedH > 0)
        {
            int version = m[tkhd + 8];
            int matrix = tkhd + 8 + (version == 1 ? 52 : 40);
            int width = matrix + 36;
            bool identity = ReadU32(m, matrix) == 0x00010000 && ReadU32(m, matrix + 4) == 0
                         && ReadU32(m, matrix + 12) == 0 && ReadU32(m, matrix + 16) == 0x00010000;
            if (identity && width + 8 <= trakEnd)
            {
                uint wantW = (uint)codedW << 16, wantH = (uint)codedH << 16;
                uint haveW = ReadU32(m, width), haveH = ReadU32(m, width + 4);
                if (haveW != wantW || haveH != wantH)
                {
                    log.Add($"tkhd {haveW / 65536.0:0.##}x{haveH / 65536.0:0.##} → {codedW}x{codedH}");
                    WriteU32(m, width, wantW);
                    WriteU32(m, width + 4, wantH);
                    moovChanged = true;
                }
            }
        }
        return (moovChanged, mdatChanged);
    }

    // ---------------------------------------------------------------- avcC / hvcC

    private static (bool Changed, bool NonSquare, int NalLengthSize) FixAvcC(byte[] m, int p, int end, List<string> log)
    {
        if (p + 6 > end) return (false, false, 4);
        int nalLen = (m[p + 4] & 3) + 1;
        int numSps = m[p + 5] & 0x1F;
        int q = p + 6;
        bool changed = false, nonSquare = false;
        for (int i = 0; i < numSps && q + 2 <= end; i++)
        {
            int l = ReadU16(m, q);
            q += 2;
            if (q + l > end) break;
            var r = PatchSps(m.AsSpan(q, l), hevc: false);
            Note(log, "avcC", r);
            changed |= r.Changed;
            nonSquare |= r.NonSquare;
            q += l;
        }
        return (changed, nonSquare, nalLen);
    }

    private static (bool Changed, bool NonSquare, int NalLengthSize) FixHvcC(byte[] m, int p, int end, List<string> log)
    {
        if (p + 23 > end) return (false, false, 4);
        int nalLen = (m[p + 21] & 3) + 1;
        int numArrays = m[p + 22];
        int q = p + 23;
        bool changed = false, nonSquare = false;
        for (int a = 0; a < numArrays && q + 3 <= end; a++)
        {
            int nalType = m[q] & 0x3F;
            int numNalus = ReadU16(m, q + 1);
            q += 3;
            for (int i = 0; i < numNalus && q + 2 <= end; i++)
            {
                int l = ReadU16(m, q);
                q += 2;
                if (q + l > end) return (changed, nonSquare, nalLen);
                if (nalType == 33)
                {
                    var r = PatchSps(m.AsSpan(q, l), hevc: true);
                    Note(log, "hvcC", r);
                    changed |= r.Changed;
                    nonSquare |= r.NonSquare;
                }
                q += l;
            }
        }
        return (changed, nonSquare, nalLen);
    }

    private static void Note(List<string> log, string where, SpsPatch r)
    {
        if (r.Sar is { } sar) log.Add($"SPS ({where}) {sar}");
        else if (r.Error is { } err) log.Add($"SPS ({where}) {err}");
        else log.Add($"SPS ({where}) ohne Angabe");
    }

    // ---------------------------------------------------------------- SPS im Datenstrom

    private static (bool Changed, bool NonSquare) FixInBandSps(FileStream fs, byte[] m, int start, int end, int nalLengthSize, bool hevc, List<string> log)
    {
        int stsz = FindChild(m, start, end, "stsz");
        int stsc = FindChild(m, start, end, "stsc");
        int stco = FindChild(m, start, end, "stco");
        int co64 = FindChild(m, start, end, "co64");
        int stss = FindChild(m, start, end, "stss");
        if (stsz < 0 || stsc < 0 || (stco < 0 && co64 < 0)) return default;

        uint fixedSize = ReadU32(m, stsz + 12);
        int sampleCount = (int)ReadU32(m, stsz + 16);
        int SampleSize(int i) => (int)(fixedSize != 0 ? fixedSize : ReadU32(m, stsz + 20 + 4 * i));

        bool is64 = co64 >= 0;
        int co = is64 ? co64 : stco;
        int chunkCount = (int)ReadU32(m, co + 12);
        long ChunkOffset(int i) => is64 ? (long)ReadU64(m, co + 16 + 8 * i) : ReadU32(m, co + 16 + 4 * i);

        // Keyframes (1-basiert); ohne stss ist jedes Sample ein Keyframe, dann reicht ein Blick auf die ersten.
        var sync = new HashSet<int>();
        if (stss >= 0)
        {
            int n = (int)ReadU32(m, stss + 12);
            for (int i = 0; i < n; i++) sync.Add((int)ReadU32(m, stss + 16 + 4 * i));
        }

        int stscCount = (int)ReadU32(m, stsc + 12);
        bool changed = false, nonSquare = false;
        string? first = null;
        int sample = 0;
        for (int entry = 0; entry < stscCount; entry++)
        {
            int e = stsc + 16 + 12 * entry;
            int firstChunk = (int)ReadU32(m, e) - 1;
            int perChunk = (int)ReadU32(m, e + 4);
            int lastChunk = entry + 1 < stscCount ? (int)ReadU32(m, e + 12) - 1 : chunkCount;
            for (int chunk = firstChunk; chunk < lastChunk && chunk < chunkCount; chunk++)
            {
                long off = ChunkOffset(chunk);
                for (int s = 0; s < perChunk && sample < sampleCount; s++, sample++)
                {
                    int size = SampleSize(sample);
                    bool isSync = stss >= 0 ? sync.Contains(sample + 1) : sample < 3;
                    if (isSync)
                    {
                        var r = FixSample(fs, off, size, nalLengthSize, hevc);
                        if (r.Sar is not null) first ??= r.Sar;
                        changed |= r.Changed;
                        nonSquare |= r.NonSquare;
                    }
                    off += size;
                }
            }
        }
        if (first is not null) log.Add($"SPS (Datenstrom) {first}");
        return (changed, nonSquare);
    }

    private static SpsPatch FixSample(FileStream fs, long off, int size, int nalLengthSize, bool hevc)
    {
        var buf = new byte[4];
        long p = off, end = off + size;
        var result = new SpsPatch(false, false, null, null);
        while (p + nalLengthSize + 2 <= end)
        {
            fs.Position = p;
            ReadExactly(fs, buf, nalLengthSize);
            long l = 0;
            for (int i = 0; i < nalLengthSize; i++) l = (l << 8) | buf[i];
            long nal = p + nalLengthSize;
            if (l <= 0 || nal + l > end) break;
            ReadExactly(fs, buf, 1);
            int type = hevc ? (buf[0] >> 1) & 0x3F : buf[0] & 0x1F;
            bool isSps = hevc ? type == 33 : type == 7;
            bool isVcl = hevc ? type < 32 : type is >= 1 and <= 5;
            if (isVcl) break; // Parameter-Sets stehen vor den Bilddaten
            if (isSps && l < 4096)
            {
                var data = new byte[l];
                fs.Position = nal;
                ReadExactly(fs, data, data.Length);
                var r = PatchSps(data, hevc);
                if (r.Changed)
                {
                    fs.Position = nal;
                    fs.Write(data, 0, data.Length);
                }
                result = new SpsPatch(result.Changed | r.Changed, result.NonSquare | r.NonSquare, result.Sar ?? r.Sar, r.Error);
            }
            p = nal + l;
        }
        return result;
    }

    // ---------------------------------------------------------------- SPS-Parser

    internal sealed record SpsPatch(bool Changed, bool NonSquare, string? Sar, string? Error);

    /// <summary>
    /// Sucht im SPS (komplette NAL-Einheit inkl. Kopf) das VUI-Feld sample_aspect_ratio und setzt es auf 1:1, sofern die
    /// Länge der NAL-Einheit dabei gleich bleibt. Ändert <paramref name="nal"/> nur bei Erfolg.
    /// </summary>
    internal static SpsPatch PatchSps(Span<byte> nal, bool hevc)
    {
        int headerLen = hevc ? 2 : 1;
        if (nal.Length <= headerLen) return new SpsPatch(false, false, null, "zu kurz");
        var rbsp = Unescape(nal[headerLen..]);
        int bitPos;
        try
        {
            var br = new BitReader(rbsp);
            if (hevc) SkipHevcSpsToVui(br); else SkipAvcSpsToVui(br);
            if (br.Bit() == 0) return new SpsPatch(false, false, null, null);      // keine VUI
            if (br.Bit() == 0) return new SpsPatch(false, false, null, null);      // kein aspect_ratio_info
            bitPos = br.Position;
        }
        catch (Exception)
        {
            return new SpsPatch(false, false, null, "nicht lesbar");
        }

        var r2 = new BitReader(rbsp) { Position = bitPos };
        int idc = (int)r2.Bits(8);
        string sar;
        bool nonSquare;
        var w = new BitWriter(rbsp);
        if (idc == 255)
        {
            int sw = (int)r2.Bits(16), sh = (int)r2.Bits(16);
            sar = $"{sw}:{sh}";
            nonSquare = sw != sh && sw != 0 && sh != 0;
            if (nonSquare)
            {
                w.Write(bitPos + 8, 16, 1);
                w.Write(bitPos + 24, 16, 1);
            }
        }
        else
        {
            sar = idc == 0 ? "nicht angegeben" : idc == 1 ? "1:1" : $"Index {idc}";
            nonSquare = idc > 1;
            if (nonSquare) w.Write(bitPos, 8, 1);
        }
        if (!nonSquare) return new SpsPatch(false, false, sar, null);

        var escaped = Escape(rbsp);
        if (escaped.Length != nal.Length - headerLen)
            return new SpsPatch(false, true, sar, "Länge würde sich ändern, nicht korrigiert");
        escaped.CopyTo(nal[headerLen..]);
        return new SpsPatch(true, true, sar, null);
    }

    private static void SkipAvcSpsToVui(BitReader r)
    {
        int profile = (int)r.Bits(8);
        r.Bits(16); // constraint flags + level
        r.Ue();     // seq_parameter_set_id
        if (profile is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            uint chroma = r.Ue();
            if (chroma == 3) r.Bit();
            r.Ue(); r.Ue(); r.Bit();
            if (r.Bit() == 1)
            {
                for (int i = 0; i < (chroma != 3 ? 8 : 12); i++)
                {
                    if (r.Bit() == 0) continue;
                    int size = i < 6 ? 16 : 64, last = 8, next = 8;
                    for (int j = 0; j < size; j++)
                    {
                        if (next != 0) next = (last + r.Se() + 256) % 256;
                        last = next == 0 ? last : next;
                    }
                }
            }
        }
        r.Ue(); // log2_max_frame_num_minus4
        uint pocType = r.Ue();
        if (pocType == 0) r.Ue();
        else if (pocType == 1)
        {
            r.Bit(); r.Se(); r.Se();
            uint n = r.Ue();
            for (uint i = 0; i < n; i++) r.Se();
        }
        r.Ue(); r.Bit(); r.Ue(); r.Ue();
        if (r.Bit() == 0) r.Bit(); // frame_mbs_only_flag / mb_adaptive_frame_field_flag
        r.Bit();
        if (r.Bit() == 1) { r.Ue(); r.Ue(); r.Ue(); r.Ue(); }
    }

    private static void SkipHevcSpsToVui(BitReader r)
    {
        r.Bits(4);
        int maxSub = (int)r.Bits(3);
        r.Bit();
        // profile_tier_level
        r.Bits(32); r.Bits(32); r.Bits(32); // general_* (96 Bit)
        var profilePresent = new bool[maxSub];
        var levelPresent = new bool[maxSub];
        for (int i = 0; i < maxSub; i++) { profilePresent[i] = r.Bit() == 1; levelPresent[i] = r.Bit() == 1; }
        if (maxSub > 0) for (int i = maxSub; i < 8; i++) r.Bits(2);
        for (int i = 0; i < maxSub; i++)
        {
            if (profilePresent[i]) { r.Bits(32); r.Bits(32); r.Bits(24); }
            if (levelPresent[i]) r.Bits(8);
        }
        r.Ue(); // sps_seq_parameter_set_id
        if (r.Ue() == 3) r.Bit();
        r.Ue(); r.Ue();
        if (r.Bit() == 1) { r.Ue(); r.Ue(); r.Ue(); r.Ue(); }
        r.Ue(); r.Ue();
        int log2MaxPocLsb = (int)r.Ue() + 4;
        bool orderingAll = r.Bit() == 1;
        for (int i = orderingAll ? 0 : maxSub; i <= maxSub; i++) { r.Ue(); r.Ue(); r.Ue(); }
        for (int i = 0; i < 6; i++) r.Ue();
        if (r.Bit() == 1 && r.Bit() == 1)
        {
            for (int sizeId = 0; sizeId < 4; sizeId++)
                for (int matrixId = 0; matrixId < 6; matrixId += sizeId == 3 ? 3 : 1)
                {
                    if (r.Bit() == 0) { r.Ue(); continue; }
                    int coefNum = Math.Min(64, 1 << (4 + (sizeId << 1)));
                    if (sizeId > 1) r.Se();
                    for (int k = 0; k < coefNum; k++) r.Se();
                }
        }
        r.Bit(); r.Bit();
        if (r.Bit() == 1) { r.Bits(4); r.Bits(4); r.Ue(); r.Ue(); r.Bit(); }
        int numRps = (int)r.Ue();
        var numDeltaPocs = new int[numRps];
        for (int i = 0; i < numRps; i++)
        {
            bool interPred = i != 0 && r.Bit() == 1;
            if (interPred)
            {
                r.Bit(); r.Ue();
                int count = 0;
                for (int j = 0; j <= numDeltaPocs[i - 1]; j++)
                {
                    bool used = r.Bit() == 1;
                    bool useDelta = used || r.Bit() == 1;
                    if (useDelta) count++;
                }
                numDeltaPocs[i] = count;
            }
            else
            {
                int neg = (int)r.Ue(), pos = (int)r.Ue();
                for (int j = 0; j < neg + pos; j++) { r.Ue(); r.Bit(); }
                numDeltaPocs[i] = neg + pos;
            }
        }
        if (r.Bit() == 1)
        {
            int n = (int)r.Ue();
            for (int i = 0; i < n; i++) { r.Bits(log2MaxPocLsb); r.Bit(); }
        }
        r.Bit(); r.Bit();
    }

    // ---------------------------------------------------------------- Hilfen

    private static byte[] Unescape(ReadOnlySpan<byte> src)
    {
        var dst = new List<byte>(src.Length);
        int zeros = 0;
        foreach (var b in src)
        {
            if (zeros >= 2 && b == 3) { zeros = 0; continue; }
            dst.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return dst.ToArray();
    }

    private static byte[] Escape(byte[] src)
    {
        var dst = new List<byte>(src.Length + 4);
        int zeros = 0;
        foreach (var b in src)
        {
            if (zeros >= 2 && b <= 3) { dst.Add(3); zeros = 0; }
            dst.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return dst.ToArray();
    }

    private sealed class BitReader(byte[] data)
    {
        public int Position { get; set; }

        public int Bit()
        {
            if (Position >= data.Length * 8) throw new EndOfStreamException();
            int b = (data[Position >> 3] >> (7 - (Position & 7))) & 1;
            Position++;
            return b;
        }

        public uint Bits(int n)
        {
            uint v = 0;
            for (int i = 0; i < n; i++) v = (v << 1) | (uint)Bit();
            return v;
        }

        public uint Ue()
        {
            int zeros = 0;
            while (Bit() == 0) if (++zeros > 31) throw new InvalidDataException();
            return zeros == 0 ? 0 : ((1u << zeros) - 1) + Bits(zeros);
        }

        public int Se()
        {
            uint k = Ue();
            return (k & 1) == 1 ? (int)((k + 1) / 2) : -(int)(k / 2);
        }
    }

    private sealed class BitWriter(byte[] data)
    {
        public void Write(int bitPos, int n, uint value)
        {
            for (int i = 0; i < n; i++)
            {
                int bit = (int)(value >> (n - 1 - i)) & 1;
                int p = bitPos + i, mask = 1 << (7 - (p & 7));
                if (bit == 1) data[p >> 3] |= (byte)mask; else data[p >> 3] &= (byte)~mask;
            }
        }
    }

    private static IEnumerable<(int Start, int End)> Children(byte[] m, int start, int end, string type)
    {
        for (int p = start; p + 8 <= end;)
        {
            int size = (int)ReadU32(m, p);
            if (size < 8 || p + size > end) yield break;
            if (System.Text.Encoding.ASCII.GetString(m, p + 4, 4) == type) yield return (p + 8, p + size);
            p += size;
        }
    }

    private static int FindChild(byte[] m, int start, int end, string type)
    {
        for (int p = start; p + 8 <= end;)
        {
            int size = (int)ReadU32(m, p);
            if (size < 8 || p + size > end) return -1;
            if (System.Text.Encoding.ASCII.GetString(m, p + 4, 4) == type) return p;
            p += size;
        }
        return -1;
    }

    private static void ReadExactly(Stream s, byte[] buf, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = s.Read(buf, read, count - read);
            if (n <= 0) throw new EndOfStreamException();
            read += n;
        }
    }

    private static uint ReadU32(byte[] b, int p) => (uint)(b[p] << 24 | b[p + 1] << 16 | b[p + 2] << 8 | b[p + 3]);
    private static ulong ReadU64(byte[] b, int p) => (ulong)ReadU32(b, p) << 32 | ReadU32(b, p + 4);
    private static int ReadU16(byte[] b, int p) => b[p] << 8 | b[p + 1];

    private static void WriteU32(byte[] b, int p, uint v)
    {
        b[p] = (byte)(v >> 24); b[p + 1] = (byte)(v >> 16); b[p + 2] = (byte)(v >> 8); b[p + 3] = (byte)v;
    }
}
