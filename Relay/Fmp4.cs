using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace Jellyfin.Plugin.DvrLive.Relay;

/// <summary>One picture or sound frame, ready for MPEG-TS (Annex B / ADTS), on the source's 90 kHz clock.</summary>
internal sealed record Sample(bool Video, long Dts, long Pts, long Duration, bool Key, byte[] Data, long Piece);

/// <summary>A track of an fMP4 init segment, as much of it as MPEG-TS needs.</summary>
internal sealed class Fmp4Track
{
    public uint Id;
    public bool Video;
    public uint Timescale = 90000;
    public string Codec = string.Empty;     // avc, hevc, aac, ac3, eac3
    public int NalLengthSize = 4;
    public List<byte[]> ParameterSets = new(); // SPS/PPS (or VPS/SPS/PPS), Annex B order
    public int AacObjectType = 2, AacFreqIndex = 4, AacChannels = 2;
    public uint DefaultDuration, DefaultSize, DefaultFlags;

    public int StreamType => Codec switch
    {
        "avc" => 0x1B,
        "hevc" => 0x24,
        "aac" => 0x0F,
        "ac3" => 0x81,
        "eac3" => 0x87,
        _ => 0
    };
}

/// <summary>
/// Reads fragmented MP4 (CMAF) HLS segments: the init segment's tracks, then each media segment's
/// samples, converted to what MPEG-TS carries (H.264/HEVC in Annex B with parameter sets on key frames,
/// AAC with ADTS headers, AC-3 / E-AC-3 as they are).
/// </summary>
internal static class Fmp4
{
    private static uint U32(ReadOnlySpan<byte> b, int i) => BinaryPrimitives.ReadUInt32BigEndian(b[i..]);

    private static IEnumerable<(string Type, int Start, int Size)> Boxes(byte[] d, int start, int end)
    {
        var i = start;
        while (i + 8 <= end)
        {
            long size = U32(d, i);
            var type = System.Text.Encoding.ASCII.GetString(d, i + 4, 4);
            var header = 8;
            if (size == 1 && i + 16 <= end)
            {
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(i + 8));
                header = 16;
            }
            else if (size == 0)
            {
                size = end - i;
            }

            if (size < header || i + size > end)
            {
                yield break;
            }

            yield return (type, i + header, (int)size - header);
            i += (int)size;
        }
    }

    private static (string, int, int)? Find(byte[] d, int start, int size, string type)
    {
        foreach (var b in Boxes(d, start, start + size))
        {
            if (b.Type == type)
            {
                return b;
            }
        }

        return null;
    }

    /// <summary>The tracks of an init segment. Throws for what can't be carried (encrypted, unknown codec).</summary>
    public static Dictionary<uint, Fmp4Track> ReadInit(byte[] d)
    {
        var tracks = new Dictionary<uint, Fmp4Track>();
        var moov = Find(d, 0, d.Length, "moov") ?? throw new InvalidDataException("no moov");
        var defaults = new Dictionary<uint, (uint Dur, uint Size, uint Flags)>();
        if (Find(d, moov.Item2, moov.Item3, "mvex") is { } mvex)
        {
            foreach (var b in Boxes(d, mvex.Item2, mvex.Item2 + mvex.Item3))
            {
                if (b.Type == "trex")
                {
                    defaults[U32(d, b.Start + 4)] = (U32(d, b.Start + 12), U32(d, b.Start + 16), U32(d, b.Start + 20));
                }
            }
        }

        foreach (var trak in Boxes(d, moov.Item2, moov.Item2 + moov.Item3))
        {
            if (trak.Type != "trak")
            {
                continue;
            }

            var t = new Fmp4Track();
            var tkhd = Find(d, trak.Start, trak.Size, "tkhd") ?? throw new InvalidDataException("no tkhd");
            t.Id = d[tkhd.Item2] == 1 ? U32(d, tkhd.Item2 + 20) : U32(d, tkhd.Item2 + 12);
            var mdia = Find(d, trak.Start, trak.Size, "mdia") ?? throw new InvalidDataException("no mdia");
            var mdhd = Find(d, mdia.Item2, mdia.Item3, "mdhd") ?? throw new InvalidDataException("no mdhd");
            t.Timescale = d[mdhd.Item2] == 1 ? U32(d, mdhd.Item2 + 20) : U32(d, mdhd.Item2 + 12);
            var hdlr = Find(d, mdia.Item2, mdia.Item3, "hdlr") ?? throw new InvalidDataException("no hdlr");
            var handler = System.Text.Encoding.ASCII.GetString(d, hdlr.Item2 + 8, 4);
            if (handler != "vide" && handler != "soun")
            {
                continue; // subtitles, metadata
            }

            t.Video = handler == "vide";
            var minf = Find(d, mdia.Item2, mdia.Item3, "minf") ?? throw new InvalidDataException("no minf");
            var stbl = Find(d, minf.Item2, minf.Item3, "stbl") ?? throw new InvalidDataException("no stbl");
            var stsd = Find(d, stbl.Item2, stbl.Item3, "stsd") ?? throw new InvalidDataException("no stsd");
            var entry = Boxes(d, stsd.Item2 + 8, stsd.Item2 + stsd.Item3).GetEnumerator();
            if (!entry.MoveNext())
            {
                throw new InvalidDataException("empty stsd");
            }

            var (fmt, es, esSize) = entry.Current;
            switch (fmt)
            {
                case "avc1" or "avc3":
                    t.Codec = "avc";
                    var avcC = Find(d, es + 78, esSize - 78, "avcC") ?? throw new InvalidDataException("no avcC");
                    ReadAvcC(d, avcC.Item2, t);
                    break;
                case "hvc1" or "hev1":
                    t.Codec = "hevc";
                    var hvcC = Find(d, es + 78, esSize - 78, "hvcC") ?? throw new InvalidDataException("no hvcC");
                    ReadHvcC(d, hvcC.Item2, t);
                    break;
                case "mp4a":
                    t.Codec = "aac";
                    var esds = Find(d, es + 28, esSize - 28, "esds") ?? throw new InvalidDataException("no esds");
                    ReadEsds(d, esds.Item2, esds.Item3, t);
                    break;
                case "ac-3":
                    t.Codec = "ac3";
                    break;
                case "ec-3":
                    t.Codec = "eac3";
                    break;
                default:
                    throw new NotSupportedException($"track format {fmt}"); // encv/enca: encrypted
            }

            if (defaults.TryGetValue(t.Id, out var df))
            {
                (t.DefaultDuration, t.DefaultSize, t.DefaultFlags) = df;
            }

            tracks[t.Id] = t;
        }

        return tracks;
    }

    private static readonly byte[] StartCode = { 0, 0, 0, 1 };

    private static byte[] Prefixed(byte[] d, int at, int len)
    {
        var o = new byte[4 + len];
        StartCode.CopyTo(o, 0);
        Buffer.BlockCopy(d, at, o, 4, len);
        return o;
    }

    private static void ReadAvcC(byte[] d, int p, Fmp4Track t)
    {
        t.NalLengthSize = (d[p + 4] & 3) + 1;
        var i = p + 5;
        var sps = d[i++] & 0x1F;
        for (var k = 0; k < sps; k++)
        {
            var len = (d[i] << 8) | d[i + 1];
            t.ParameterSets.Add(Prefixed(d, i + 2, len));
            i += 2 + len;
        }

        var pps = d[i++];
        for (var k = 0; k < pps; k++)
        {
            var len = (d[i] << 8) | d[i + 1];
            t.ParameterSets.Add(Prefixed(d, i + 2, len));
            i += 2 + len;
        }
    }

    private static void ReadHvcC(byte[] d, int p, Fmp4Track t)
    {
        t.NalLengthSize = (d[p + 21] & 3) + 1;
        var arrays = d[p + 22];
        var i = p + 23;
        for (var a = 0; a < arrays; a++)
        {
            var n = (d[i + 1] << 8) | d[i + 2];
            i += 3;
            for (var k = 0; k < n; k++)
            {
                var len = (d[i] << 8) | d[i + 1];
                t.ParameterSets.Add(Prefixed(d, i + 2, len));
                i += 2 + len;
            }
        }
    }

    private static void ReadEsds(byte[] d, int p, int size, Fmp4Track t)
    {
        // Walk the descriptors to DecoderSpecificInfo (tag 5): the AudioSpecificConfig.
        var end = p + size;
        var i = p + 4;
        while (i < end)
        {
            var tag = d[i++];
            var len = 0;
            for (var k = 0; k < 4 && i < end; k++)
            {
                var b = d[i++];
                len = (len << 7) | (b & 0x7F);
                if ((b & 0x80) == 0)
                {
                    break;
                }
            }

            switch (tag)
            {
                case 3:
                    var flags = d[i + 2];
                    i += 3 + ((flags & 0x80) != 0 ? 2 : 0) + ((flags & 0x40) != 0 ? 1 + d[i + 3] : 0) + ((flags & 0x20) != 0 ? 2 : 0);
                    continue;
                case 4:
                    i += 13;
                    continue;
                case 5:
                    t.AacObjectType = d[i] >> 3;
                    t.AacFreqIndex = ((d[i] & 7) << 1) | (d[i + 1] >> 7);
                    t.AacChannels = (d[i + 1] >> 3) & 0xF;
                    if (t.AacFreqIndex == 15)
                    {
                        throw new NotSupportedException("AAC with an explicit sample rate");
                    }

                    return;
                default:
                    i += len;
                    continue;
            }
        }
    }

    /// <summary>The samples of one media segment (every moof/mdat pair in it), on the 90 kHz clock.</summary>
    public static List<Sample> ReadSegment(byte[] d, Dictionary<uint, Fmp4Track> tracks, long piece)
    {
        var samples = new List<Sample>();
        foreach (var moof in Boxes(d, 0, d.Length))
        {
            if (moof.Type != "moof")
            {
                continue;
            }

            var moofStart = moof.Start - 8;
            foreach (var traf in Boxes(d, moof.Start, moof.Start + moof.Size))
            {
                if (traf.Type != "traf")
                {
                    continue;
                }

                Fmp4Track? t = null;
                long baseOffset = moofStart;
                uint dDur = 0, dSize = 0, dFlags = 0;
                long time = 0;
                foreach (var b in Boxes(d, traf.Start, traf.Start + traf.Size))
                {
                    if (b.Type == "tfhd")
                    {
                        var fl = U32(d, b.Start) & 0xFFFFFF;
                        if (!tracks.TryGetValue(U32(d, b.Start + 4), out t))
                        {
                            break;
                        }

                        (dDur, dSize, dFlags) = (t.DefaultDuration, t.DefaultSize, t.DefaultFlags);
                        var j = b.Start + 8;
                        if ((fl & 0x1) != 0)
                        {
                            baseOffset = (long)BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(j));
                            j += 8;
                        }

                        if ((fl & 0x2) != 0)
                        {
                            j += 4;
                        }

                        if ((fl & 0x8) != 0)
                        {
                            dDur = U32(d, j);
                            j += 4;
                        }

                        if ((fl & 0x10) != 0)
                        {
                            dSize = U32(d, j);
                            j += 4;
                        }

                        if ((fl & 0x20) != 0)
                        {
                            dFlags = U32(d, j);
                        }
                    }
                    else if (b.Type == "tfdt" && t is not null)
                    {
                        time = d[b.Start] == 1 ? (long)BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(b.Start + 4)) : U32(d, b.Start + 4);
                    }
                    else if (b.Type == "trun" && t is not null)
                    {
                        var version = d[b.Start];
                        var fl = U32(d, b.Start) & 0xFFFFFF;
                        var count = U32(d, b.Start + 4);
                        var j = b.Start + 8;
                        long dataAt = baseOffset;
                        if ((fl & 0x1) != 0)
                        {
                            dataAt += BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(j));
                            j += 4;
                        }

                        uint? firstFlags = null;
                        if ((fl & 0x4) != 0)
                        {
                            firstFlags = U32(d, j);
                            j += 4;
                        }

                        for (var s = 0; s < count; s++)
                        {
                            var dur = dDur;
                            var size = dSize;
                            var flags = s == 0 && firstFlags is { } ff ? ff : dFlags;
                            long cto = 0;
                            if ((fl & 0x100) != 0)
                            {
                                dur = U32(d, j);
                                j += 4;
                            }

                            if ((fl & 0x200) != 0)
                            {
                                size = U32(d, j);
                                j += 4;
                            }

                            if ((fl & 0x400) != 0)
                            {
                                flags = U32(d, j);
                                j += 4;
                            }

                            if ((fl & 0x800) != 0)
                            {
                                cto = version == 0 ? U32(d, j) : BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(j));
                                j += 4;
                            }

                            if (dataAt + size > d.Length)
                            {
                                break;
                            }

                            var key = !t.Video || (flags & 0x10000) == 0;
                            var data = t.Video
                                ? AnnexB(d, (int)dataAt, (int)size, t, key)
                                : t.Codec == "aac" ? Adts(d, (int)dataAt, (int)size, t) : d.AsSpan((int)dataAt, (int)size).ToArray();
                            var dts = To90k(time, t.Timescale);
                            var pts = To90k(time + cto, t.Timescale);
                            samples.Add(new Sample(t.Video, dts, pts, To90k(dur, t.Timescale), key, data, piece));
                            time += dur;
                            dataAt += size;
                        }
                    }
                }
            }
        }

        return samples;
    }

    /// <summary>Source ticks to 90 kHz without overflow: some channels count from 1970 (10^14 ticks).</summary>
    private static long To90k(long ticks, uint timescale) =>
        timescale == 90000 ? ticks : (ticks / timescale * 90000) + (ticks % timescale * 90000 / timescale);

    private static byte[] AnnexB(byte[] d, int at, int size, Fmp4Track t, bool key)
    {
        using var o = new MemoryStream(size + 64);
        var avc = t.Codec == "avc";
        // Access unit delimiter first, as ffmpeg's TS muxer writes it.
        o.Write(avc ? new byte[] { 0, 0, 0, 1, 0x09, 0xF0 } : new byte[] { 0, 0, 0, 1, 0x46, 0x01, 0x50 });
        var hasParams = false;
        var nals = new List<(int At, int Len)>();
        var i = at;
        var end = at + size;
        while (i + t.NalLengthSize <= end)
        {
            var len = 0;
            for (var k = 0; k < t.NalLengthSize; k++)
            {
                len = (len << 8) | d[i + k];
            }

            i += t.NalLengthSize;
            if (len <= 0 || i + len > end)
            {
                break;
            }

            var type = avc ? d[i] & 0x1F : (d[i] >> 1) & 0x3F;
            if (avc ? type == 7 : type is 32 or 33)
            {
                hasParams = true;
            }

            if (!(avc ? type == 9 : type == 35))
            {
                nals.Add((i, len));
            }

            i += len;
        }

        if (key && !hasParams)
        {
            foreach (var ps in t.ParameterSets)
            {
                o.Write(ps);
            }
        }

        foreach (var (a, l) in nals)
        {
            o.Write(StartCode);
            o.Write(d, a, l);
        }

        return o.ToArray();
    }

    private static byte[] Adts(byte[] d, int at, int size, Fmp4Track t)
    {
        var len = size + 7;
        var o = new byte[len];
        o[0] = 0xFF;
        o[1] = 0xF1;
        o[2] = (byte)(((t.AacObjectType - 1) & 3) << 6 | (t.AacFreqIndex << 2) | ((t.AacChannels >> 2) & 1));
        o[3] = (byte)(((t.AacChannels & 3) << 6) | ((len >> 11) & 3));
        o[4] = (byte)((len >> 3) & 0xFF);
        o[5] = (byte)(((len & 7) << 5) | 0x1F);
        o[6] = 0xFC;
        Buffer.BlockCopy(d, at, o, 7, size);
        return o;
    }
}

/// <summary>A minimal MPEG-TS muxer: PAT/PMT, one picture and one sound stream, PCR on the picture.</summary>
internal sealed class TsWriter
{
    private const int PmtPid = 0x1000, VideoPid = 0x100, AudioPid = 0x101;
    private readonly Dictionary<int, int> _cc = new();
    private readonly int _videoType, _audioType;
    private long _lastTables = long.MinValue;

    public TsWriter(int videoType, int audioType)
    {
        _videoType = videoType;
        _audioType = audioType;
    }

    private int Cc(int pid)
    {
        var v = _cc.TryGetValue(pid, out var c) ? (c + 1) & 0xF : 0;
        _cc[pid] = v;
        return v;
    }

    private static void Section(MemoryStream o, int pid, byte[] body, int cc)
    {
        var crc = Ts.Crc32(body);
        var p = new byte[Ts.PacketSize];
        Array.Fill(p, (byte)0xFF);
        p[0] = 0x47;
        p[1] = (byte)(0x40 | (pid >> 8));
        p[2] = (byte)pid;
        p[3] = (byte)(0x10 | cc);
        p[4] = 0;
        body.CopyTo(p, 5);
        p[5 + body.Length] = (byte)(crc >> 24);
        p[6 + body.Length] = (byte)(crc >> 16);
        p[7 + body.Length] = (byte)(crc >> 8);
        p[8 + body.Length] = (byte)crc;
        o.Write(p);
    }

    private void Tables(MemoryStream o)
    {
        Section(o, 0, new byte[] { 0x00, 0xB0, 13, 0x00, 0x01, 0xC1, 0, 0, 0x00, 0x01, 0xE0 | (PmtPid >> 8), PmtPid & 0xFF }, Cc(0));
        var streams = new List<byte>();
        var pcrPid = _videoType != 0 ? VideoPid : AudioPid;
        if (_videoType != 0)
        {
            streams.AddRange(new byte[] { (byte)_videoType, 0xE0 | (VideoPid >> 8), VideoPid & 0xFF, 0xF0, 0 });
        }

        if (_audioType != 0)
        {
            streams.AddRange(new byte[] { (byte)_audioType, 0xE0 | (AudioPid >> 8), AudioPid & 0xFF, 0xF0, 0 });
        }

        var length = 9 + streams.Count + 4;
        var pmt = new List<byte> { 0x02, (byte)(0xB0 | (length >> 8)), (byte)length, 0x00, 0x01, 0xC1, 0, 0, (byte)(0xE0 | (pcrPid >> 8)), (byte)pcrPid, 0xF0, 0 };
        pmt.AddRange(streams);
        Section(o, PmtPid, pmt.ToArray(), Cc(PmtPid));
    }

    private static void Stamp(List<byte> h, int prefix, long ts)
    {
        h.Add((byte)((prefix << 4) | (int)(((ts >> 30) & 7) << 1) | 1));
        h.Add((byte)(ts >> 22));
        h.Add((byte)(((ts >> 14) & 0xFE) | 1));
        h.Add((byte)(ts >> 7));
        h.Add((byte)(((ts << 1) & 0xFE) | 1));
    }

    /// <summary>Writes one frame as a PES (timestamps already on the output clock, 0..2^33).</summary>
    public void Write(MemoryStream o, bool video, long pts, long dts, bool key, byte[] data)
    {
        if (_lastTables == long.MinValue || key && video || Ts.Delta(dts, _lastTables) > 45000 || Ts.Delta(dts, _lastTables) < 0)
        {
            Tables(o);
            _lastTables = dts;
        }

        var pid = video ? VideoPid : AudioPid;
        var streamId = video ? 0xE0 : _audioType is 0x81 or 0x87 ? 0xBD : 0xC0;
        var h = new List<byte> { 0, 0, 1, (byte)streamId, 0, 0, 0x80 };
        var withDts = video && dts != pts;
        h.Add((byte)(withDts ? 0xC0 : 0x80));
        h.Add((byte)(withDts ? 10 : 5));
        Stamp(h, withDts ? 3 : 2, pts);
        if (withDts)
        {
            Stamp(h, 1, dts);
        }

        var pesLength = h.Count - 6 + data.Length;
        if (!video && pesLength <= 0xFFFF)
        {
            h[4] = (byte)(pesLength >> 8);
            h[5] = (byte)pesLength;
        }

        var payload = new byte[h.Count + data.Length];
        h.CopyTo(payload);
        data.CopyTo(payload, h.Count);
        var pcr = video || _videoType == 0 ? Ts.Mod(dts - 63000) : -1;
        var pos = 0;
        var first = true;
        var packet = new byte[Ts.PacketSize];
        while (pos < payload.Length)
        {
            Array.Fill(packet, (byte)0xFF);
            packet[0] = 0x47;
            packet[1] = (byte)((first ? 0x40 : 0) | (pid >> 8));
            packet[2] = (byte)pid;
            var af = new List<byte>();
            var needAf = false;
            if (first && (pcr >= 0 || key))
            {
                needAf = true;
                af.Add((byte)((key ? 0x40 : 0) | (pcr >= 0 ? 0x10 : 0)));
                if (pcr >= 0)
                {
                    af.Add((byte)(pcr >> 25));
                    af.Add((byte)(pcr >> 17));
                    af.Add((byte)(pcr >> 9));
                    af.Add((byte)(pcr >> 1));
                    af.Add((byte)(((pcr & 1) << 7) | 0x7E));
                    af.Add(0);
                }
            }

            var left = payload.Length - pos;
            var afTotal = needAf ? 1 + af.Count : 0;
            if (left < 184 - afTotal)
            {
                // Stuff the adaptation field so the payload ends exactly at the packet's end.
                afTotal = 184 - left;
                if (!needAf)
                {
                    needAf = true;
                    if (afTotal >= 2)
                    {
                        af.Add(0x00);
                    }
                }

                while (1 + af.Count < afTotal)
                {
                    af.Add(0xFF);
                }
            }

            var k = 4;
            if (needAf)
            {
                packet[3] = (byte)(0x30 | Cc(pid));
                packet[4] = (byte)af.Count;
                af.CopyTo(packet, 5);
                k = 5 + af.Count;
            }
            else
            {
                packet[3] = (byte)(0x10 | Cc(pid));
            }

            var n = Math.Min(Ts.PacketSize - k, left);
            Buffer.BlockCopy(payload, pos, packet, k, n);
            pos += n;
            o.Write(packet);
            first = false;
        }
    }
}
