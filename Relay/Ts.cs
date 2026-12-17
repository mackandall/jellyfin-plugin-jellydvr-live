using System;
using System.Collections.Generic;
using System.IO;

namespace Jellyfin.Plugin.DvrLive.Relay;

/// <summary>MPEG-TS packet helpers shared by the remuxer and the clock smoother.</summary>
internal static class Ts
{
    public const int PacketSize = 188;
    public const long Wrap = 1L << 33;
    public const long Half = Wrap / 2;

    public static int Pid(byte[] b, int i) => ((b[i + 1] & 0x1F) << 8) | b[i + 2];

    public static bool StartsUnit(byte[] b, int i) => (b[i + 1] & 0x40) != 0;

    /// <summary>Offset of the payload from the packet start, or -1 when the packet has none.</summary>
    public static int PayloadOffset(byte[] b, int i)
    {
        var afc = (b[i + 3] >> 4) & 3;
        if ((afc & 1) == 0)
        {
            return -1;
        }

        var off = (afc & 2) != 0 ? 5 + b[i + 4] : 4;
        return off < PacketSize ? off : -1;
    }

    public static long ReadTimestamp(byte[] b, int i)
        => ((long)((b[i] >> 1) & 7) << 30) | ((long)b[i + 1] << 22) | ((long)(b[i + 2] >> 1) << 15) | ((long)b[i + 3] << 7) | ((long)b[i + 4] >> 1);

    public static void WriteTimestamp(byte[] b, int i, long ts)
    {
        b[i] = (byte)((b[i] & 0xF1) | (int)((ts >> 29) & 0x0E));
        b[i + 1] = (byte)((ts >> 22) & 0xFF);
        b[i + 2] = (byte)(((ts >> 14) & 0xFE) | 1);
        b[i + 3] = (byte)((ts >> 7) & 0xFF);
        b[i + 4] = (byte)(((ts << 1) & 0xFE) | 1);
    }

    /// <summary>Offsets (from the packet start) of the PTS and DTS fields when the packet starts a PES.</summary>
    public static (int Pts, int Dts) PesTimestamps(byte[] b, int i)
    {
        if (!StartsUnit(b, i))
        {
            return (-1, -1);
        }

        var off = PayloadOffset(b, i);
        if (off < 0 || off + 19 > PacketSize || b[i + off] != 0 || b[i + off + 1] != 0 || b[i + off + 2] != 1)
        {
            return (-1, -1);
        }

        var streamId = b[i + off + 3];
        if (streamId is 0xBC or 0xBE or 0xBF or 0xF0 or 0xF1 or 0xF2 or 0xF8 or 0xFF)
        {
            return (-1, -1);
        }

        var flags = b[i + off + 7] >> 6;
        return flags switch
        {
            2 => (off + 9, -1),
            3 => (off + 9, off + 14),
            _ => (-1, -1)
        };
    }

    /// <summary>Offset of the PCR (from the packet start), or -1.</summary>
    public static int PcrOffset(byte[] b, int i)
        => ((b[i + 3] >> 4) & 2) != 0 && b[i + 4] >= 7 && (b[i + 5] & 0x10) != 0 ? 6 : -1;

    public static long ReadPcrBase(byte[] b, int j)
        => ((long)b[j] << 25) | ((long)b[j + 1] << 17) | ((long)b[j + 2] << 9) | ((long)b[j + 3] << 1) | ((long)b[j + 4] >> 7);

    public static void WritePcrBase(byte[] b, int j, long v)
    {
        b[j] = (byte)((v >> 25) & 0xFF);
        b[j + 1] = (byte)((v >> 17) & 0xFF);
        b[j + 2] = (byte)((v >> 9) & 0xFF);
        b[j + 3] = (byte)((v >> 1) & 0xFF);
        b[j + 4] = (byte)((int)((v & 1) << 7) | (b[j + 4] & 0x7F));
    }

    /// <summary>Signed distance a - b on the 33-bit clock.</summary>
    public static long Delta(long a, long b) => Mod(a - b + Half) - Half;

    public static long Mod(long v) => ((v % Wrap) + Wrap) % Wrap;

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var x in data)
        {
            crc ^= (uint)x << 24;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
            }
        }

        return crc;
    }
}

/// <summary>
/// Rewrites each HLS segment to one fixed layout: PAT, PMT on 0x1000, video on 0x100, sound on 0x101,
/// continuity counters renumbered. Pluto's ad clips swap the show's PIDs, and ffmpeg follows streams by
/// PID, so without this the picture of the show lands on the sound's PID after every ad.
/// </summary>
internal sealed class TsRemuxer
{
    private const int PmtPid = 0x1000;
    private const int VideoPid = 0x100;
    private const int AudioPid = 0x101;
    private static readonly HashSet<int> VideoTypes = new() { 0x01, 0x02, 0x10, 0x1B, 0x24 };
    private static readonly HashSet<int> AudioTypes = new() { 0x03, 0x04, 0x0F, 0x11, 0x81, 0x87 };

    private readonly Dictionary<int, int> _cc = new();
    private string _layout = string.Empty;
    private int _version;
    private byte[] _pmtSection = Array.Empty<byte>();

    public event Action<string>? LayoutChanged;

    private int NextCc(int pid)
    {
        var v = _cc.TryGetValue(pid, out var c) ? (c + 1) & 0xF : 0;
        _cc[pid] = v;
        return v;
    }

    private static byte[] SectionPacket(int pid, byte[] section, int cc)
    {
        var p = new byte[Ts.PacketSize];
        Array.Fill(p, (byte)0xFF);
        p[0] = 0x47;
        p[1] = (byte)(0x40 | (pid >> 8));
        p[2] = (byte)(pid & 0xFF);
        p[3] = (byte)(0x10 | cc);
        p[4] = 0; // pointer field
        Buffer.BlockCopy(section, 0, p, 5, section.Length);
        return p;
    }

    private static byte[] WithCrc(List<byte> body)
    {
        var crc = Ts.Crc32(body.ToArray());
        body.Add((byte)(crc >> 24));
        body.Add((byte)(crc >> 16));
        body.Add((byte)(crc >> 8));
        body.Add((byte)crc);
        return body.ToArray();
    }

    private void WriteTables(Stream out_)
    {
        var pat = WithCrc(new List<byte>
        {
            0x00, 0xB0, 13, 0x00, 0x01, (byte)(0xC1 | ((_version << 1) & 0x3E)), 0, 0,
            0x00, 0x01, (byte)(0xE0 | (PmtPid >> 8)), PmtPid & 0xFF
        });
        out_.Write(SectionPacket(0, pat, NextCc(0)));
        out_.Write(SectionPacket(PmtPid, _pmtSection, NextCc(PmtPid)));
    }

    private void BuildPmt(List<(int Pid, int Type, byte[] Es)> streams, int pcrPid)
    {
        var layout = string.Join(",", streams.ConvertAll(s => $"{s.Pid:x}:{s.Type:x}"));
        if (layout != _layout)
        {
            if (_layout.Length > 0)
            {
                _version = (_version + 1) & 0x1F;
                LayoutChanged?.Invoke(layout);
            }

            _layout = layout;
        }

        var body = new List<byte> { 0x00, 0x01, (byte)(0xC1 | (_version << 1)), 0, 0, (byte)(0xE0 | (pcrPid >> 8)), (byte)(pcrPid & 0xFF), 0xF0, 0x00 };
        foreach (var (pid, type, es) in streams)
        {
            body.AddRange(new[] { (byte)type, (byte)(0xE0 | (pid >> 8)), (byte)(pid & 0xFF), (byte)(0xF0 | (es.Length >> 8)), (byte)(es.Length & 0xFF) });
            body.AddRange(es);
        }

        var length = body.Count + 4;
        var section = new List<byte> { 0x02, (byte)(0xB0 | (length >> 8)), (byte)(length & 0xFF) };
        section.AddRange(body);
        _pmtSection = WithCrc(section);
    }

    private (int Type, byte[] Es)? _audio;

    /// <summary>One segment in, the same segment in the fixed layout out.</summary>
    public byte[] Segment(byte[] data)
    {
        using var out_ = new MemoryStream(data.Length + 1024);
        var pmtPid = -1;
        var pidMap = new Dictionary<int, int>();
        for (var i = 0; i + Ts.PacketSize <= data.Length; i += Ts.PacketSize)
        {
            if (data[i] != 0x47)
            {
                continue;
            }

            var pid = Ts.Pid(data, i);
            if (pid == 0)
            {
                var off = Ts.PayloadOffset(data, i);
                if (off < 0 || !Ts.StartsUnit(data, i))
                {
                    continue;
                }

                var s = i + off + 1 + data[i + off];
                if (s + 3 > i + Ts.PacketSize)
                {
                    continue;
                }

                var length = ((data[s + 1] & 0x0F) << 8) | data[s + 2];
                for (var j = s + 8; j + 4 <= s + 3 + length - 4 && j + 4 <= i + Ts.PacketSize; j += 4)
                {
                    if (((data[j] << 8) | data[j + 1]) != 0)
                    {
                        pmtPid = ((data[j + 2] & 0x1F) << 8) | data[j + 3];
                        break;
                    }
                }

                continue;
            }

            if (pid == pmtPid)
            {
                var off = Ts.PayloadOffset(data, i);
                if (off < 0 || !Ts.StartsUnit(data, i))
                {
                    continue;
                }

                var s = i + off + 1 + data[i + off];
                if (s + 12 > i + Ts.PacketSize)
                {
                    continue;
                }

                var length = ((data[s + 1] & 0x0F) << 8) | data[s + 2];
                var end = Math.Min(s + 3 + length - 4, i + Ts.PacketSize);
                var srcPcr = ((data[s + 8] & 0x1F) << 8) | data[s + 9];
                var j = s + 12 + (((data[s + 10] & 0x0F) << 8) | data[s + 11]);
                (int Pid, int Type, byte[] Es)? video = null, audio = null;
                while (j + 5 <= end)
                {
                    var type = data[j];
                    var epid = ((data[j + 1] & 0x1F) << 8) | data[j + 2];
                    var esLen = ((data[j + 3] & 0x0F) << 8) | data[j + 4];
                    var es = data.AsSpan(j + 5, Math.Max(0, Math.Min(esLen, end - j - 5))).ToArray();
                    if (VideoTypes.Contains(type) && video is null)
                    {
                        video = (epid, type, es);
                    }
                    else if (AudioTypes.Contains(type) && audio is null)
                    {
                        audio = (epid, type, es);
                    }

                    j += 5 + esLen;
                }

                var streams = new List<(int, int, byte[])>();
                pidMap = new Dictionary<int, int>();
                if (video is { } v)
                {
                    pidMap[v.Pid] = VideoPid;
                    streams.Add((VideoPid, v.Type, v.Es));
                }

                if (audio is { } a)
                {
                    pidMap[a.Pid] = AudioPid;
                    streams.Add((AudioPid, a.Type, a.Es));
                    _audio = (a.Type, a.Es);
                }
                else if (video is not null && _audio is { } last)
                {
                    // A clip with no sound (Pluto's promos): keep announcing the sound track, empty
                    // for a while, rather than change the layout under the player and back again.
                    streams.Add((AudioPid, last.Type, last.Es));
                }

                if (streams.Count > 0)
                {
                    BuildPmt(streams, pidMap.TryGetValue(srcPcr, out var p) ? p : streams[0].Item1);
                    WriteTables(out_);
                }

                continue;
            }

            if (!pidMap.TryGetValue(pid, out var newPid))
            {
                continue;
            }

            var pkt = data.AsSpan(i, Ts.PacketSize).ToArray();
            pkt[1] = (byte)((pkt[1] & 0xE0) | (newPid >> 8));
            pkt[2] = (byte)(newPid & 0xFF);
            if (((pkt[3] >> 4) & 1) != 0)
            {
                pkt[3] = (byte)((pkt[3] & 0xF0) | NextCc(newPid));
            }
            else
            {
                pkt[3] = (byte)((pkt[3] & 0xF0) | (_cc.TryGetValue(newPid, out var c) ? c : 0));
            }

            out_.Write(pkt);
        }

        return out_.ToArray();
    }
}

/// <summary>
/// Keeps the clock of a live MPEG-TS stream continuous. Ad-inserted streams (Pluto, Plex, Brightcove
/// SSAI on TV Everywhere channels) jump their timestamps at every ad: hours either way, or back to
/// zero for each ad clip. ffmpeg in Jellyfin's live command (-copyts -re) then waits for the wall
/// clock to catch up and stops putting out frames. Each jump of more than two seconds starts a new
/// "piece"; a piece's offset makes it carry on where the stream had got to. Streams that jump at
/// slightly different moments (sound a little before the picture) join the same piece, so they stay
/// in step.
/// </summary>
internal sealed class TsSmoother
{
    private const long Jump = 2 * 90000;
    private const long Gap = 3000;            // ~33 ms between the last piece and the next

    private readonly List<long> _offsets = new() { 0 };
    private readonly Dictionary<int, PidState> _pids = new();
    private readonly byte[] _carry = new byte[Ts.PacketSize];
    private int _carryLength;
    private long _maxOut = long.MinValue;
    private bool _haveRef;
    private long _refRaw;
    private long _refUnwrapped;

    public int Jumps { get; private set; }

    private sealed class PidState
    {
        public bool Has;
        public long LastRaw;
        public long LastUnwrapped;
        public int Piece;
        public long LastOut;
    }

    /// <summary>Takes any bytes (not necessarily whole packets), returns the whole packets fixed.</summary>
    public byte[] Process(ReadOnlySpan<byte> input)
    {
        var buf = new byte[_carryLength + input.Length];
        Buffer.BlockCopy(_carry, 0, buf, 0, _carryLength);
        input.CopyTo(buf.AsSpan(_carryLength));
        var outBuf = new MemoryStream(buf.Length);
        var i = 0;
        while (i + Ts.PacketSize <= buf.Length)
        {
            if (buf[i] != 0x47)
            {
                i++; // lost sync: find the next packet start
                continue;
            }

            FixPacket(buf, i);
            outBuf.Write(buf, i, Ts.PacketSize);
            i += Ts.PacketSize;
        }

        _carryLength = buf.Length - i;
        Buffer.BlockCopy(buf, i, _carry, 0, _carryLength);
        return outBuf.ToArray();
    }

    private long Unwrap(PidState st, long raw)
    {
        if (st.Has)
        {
            return st.LastUnwrapped + Ts.Delta(raw, st.LastRaw);
        }

        return _haveRef ? _refUnwrapped + Ts.Delta(raw, _refRaw) : raw;
    }

    private void FixPacket(byte[] b, int i)
    {
        var pid = Ts.Pid(b, i);
        var (ptsOff, dtsOff) = Ts.PesTimestamps(b, i);
        if (!_pids.TryGetValue(pid, out var st))
        {
            st = new PidState { Piece = _offsets.Count - 1 };
            if (ptsOff < 0 && Ts.PcrOffset(b, i) < 0)
            {
                return; // tables and other streams: nothing to fix
            }

            _pids[pid] = st;
        }

        if (ptsOff >= 0)
        {
            var keyRaw = Ts.ReadTimestamp(b, i + (dtsOff >= 0 ? dtsOff : ptsOff));
            var keyU = Unwrap(st, keyRaw);
            if (st.Has && Math.Abs(keyU - st.LastUnwrapped) > Jump)
            {
                if (st.Piece < _offsets.Count - 1)
                {
                    // Another stream already started the newest piece: join it. Not simply the next
                    // one, as a stream can miss whole pieces (Pluto's promo clips have no sound, so
                    // the sound skips the clip's piece and comes back in the one after it).
                    st.Piece = _offsets.Count - 1;
                }
                else
                {
                    var start = _maxOut == long.MinValue ? keyU : _maxOut + Gap;
                    _offsets.Add(start - keyU);
                    st.Piece = _offsets.Count - 1;
                    Jumps++;
                }
            }

            var offset = _offsets[st.Piece];
            foreach (var pos in new[] { ptsOff, dtsOff })
            {
                if (pos < 0)
                {
                    continue;
                }

                var raw = Ts.ReadTimestamp(b, i + pos);
                var u = keyU + Ts.Delta(raw, keyRaw) + offset;
                Ts.WriteTimestamp(b, i + pos, Ts.Mod(u));
                if (u > _maxOut)
                {
                    _maxOut = u;
                }
            }

            st.Has = true;
            st.LastRaw = keyRaw;
            st.LastUnwrapped = keyU;
            st.LastOut = keyU + offset;
            _haveRef = true;
            _refRaw = keyRaw;
            _refUnwrapped = keyU;
        }

        var pcr = Ts.PcrOffset(b, i);
        if (pcr >= 0)
        {
            var j = i + pcr;
            var raw = Ts.ReadPcrBase(b, j);
            long outU;
            if (st.Has)
            {
                outU = st.LastUnwrapped + Ts.Delta(raw, st.LastRaw) + _offsets[st.Piece];
                // A clock reference that belongs to the next piece before its first frame arrives:
                // keep it near the picture rather than let it jump.
                if (Math.Abs(outU - st.LastOut) > Jump)
                {
                    outU = st.LastOut;
                }
            }
            else
            {
                outU = Unwrap(st, raw) + _offsets[st.Piece];
            }

            Ts.WritePcrBase(b, j, Ts.Mod(outU));
        }
    }
}
