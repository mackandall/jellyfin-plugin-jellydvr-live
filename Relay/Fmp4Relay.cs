using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvrLive.Relay;

public sealed partial class HlsRelay
{
    private const double StartFromEndSeconds = 6;
    private static readonly TimeSpan WaitForOther = TimeSpan.FromSeconds(8);

    /// <summary>Thrown before any output when the channel needs the ffmpeg fallback.</summary>
    private sealed class FallbackException : Exception
    {
        public FallbackException(string message) : base(message)
        {
        }
    }

    private sealed record FSegment(long Seq, string Url, double Duration, long Piece, string? Map);

    private static (double Target, bool Ended, List<FSegment> Segments) ParseFmp4(string text, Uri baseUri)
    {
        long seq = 0;
        long piece = -1; // a piece is named by the media sequence of its first segment; -1 = began before the window
        var pendingDisc = false;
        double target = 6, duration = 0;
        var ended = false;
        string? map = null;
        var segs = new List<FSegment>();
        var n = 0;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                seq = long.Parse(line[22..], CultureInfo.InvariantCulture);
            }
            else if (line == "#EXT-X-DISCONTINUITY")
            {
                pendingDisc = true;
            }
            else if (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.Ordinal))
            {
                target = double.Parse(line[22..], CultureInfo.InvariantCulture);
            }
            else if (line.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal))
            {
                ended = true;
            }
            else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var v = line[8..].Split(',')[0];
                duration = double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var dd) ? dd : target;
            }
            else if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                var a = Attributes(line);
                if (a.ContainsKey("BYTERANGE"))
                {
                    throw new FallbackException("init segment by byte range");
                }

                map = new Uri(baseUri, a.GetValueOrDefault("URI", string.Empty)).AbsoluteUri;
            }
            else if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal) && Attributes(line).GetValueOrDefault("METHOD", "NONE") != "NONE")
            {
                throw new FallbackException("encrypted fMP4");
            }
            else if (line.StartsWith("#EXT-X-BYTERANGE", StringComparison.Ordinal))
            {
                throw new FallbackException("segments by byte range");
            }
            else if (line.Length > 0 && !line.StartsWith('#'))
            {
                if (pendingDisc)
                {
                    piece = seq + n;
                    pendingDisc = false;
                }

                segs.Add(new FSegment(seq + n, new Uri(baseUri, line).AbsoluteUri, duration, piece, map));
                n++;
            }
        }

        return (target, ended, segs);
    }

    /// <summary>Follows one fMP4 playlist and queues its samples, segment by segment, in time order.</summary>
    private async Task FollowAsync(string playlistUrl, string name, string what, ChannelWriter<Sample> output, TaskCompletionSource<Dictionary<uint, Fmp4Track>?> ready, CancellationToken ct)
    {
        Dictionary<uint, Fmp4Track>? tracks = null;
        string? trackMap = null;
        long? nextSeq = null;
        long lastPiece = -1;
        var progress = Stopwatch.StartNew();
        var failures = 0;
        var baseUri = new Uri(playlistUrl);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                string text;
                try
                {
                    (text, baseUri) = await GetTextAsync(playlistUrl, ct).ConfigureAwait(false);
                    failures = 0;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e) when (e is not FallbackException)
                {
                    if (++failures > 30)
                    {
                        _logger.LogWarning("Relay {Name}: {What} playlist keeps failing ({Error})", name, what, e.Message);
                        return;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, failures * 2)), ct).ConfigureAwait(false);
                    continue;
                }

                var (target, ended, segs) = ParseFmp4(text, baseUri);
                if (nextSeq is null)
                {
                    // Start about six seconds from the live end, like a player would.
                    var start = segs.Count - 1;
                    double total = 0;
                    while (start > 0 && total < StartFromEndSeconds)
                    {
                        total += segs[start].Duration;
                        start--;
                    }

                    nextSeq = segs.Count > 0 ? segs[Math.Max(0, start)].Seq : 0;
                    progress.Restart();
                }
                else if (segs.Count > 0 && nextSeq < segs[0].Seq)
                {
                    _logger.LogInformation("Relay {Name}: {What} skipped {Count} expired segments", name, what, segs[0].Seq - nextSeq);
                    nextSeq = segs[0].Seq;
                }
                else if (progress.Elapsed > TimeSpan.FromSeconds(Math.Max(30, 4 * target)))
                {
                    _logger.LogWarning("Relay {Name}: {What} playlist stalled", name, what);
                    return;
                }

                var got = false;
                foreach (var seg in segs)
                {
                    if (seg.Seq < nextSeq)
                    {
                        continue;
                    }

                    nextSeq = seg.Seq + 1;
                    var segPiece = seg.Piece < 0 ? lastPiece : seg.Piece;
                    lastPiece = segPiece;
                    if (seg.Map is null)
                    {
                        throw new FallbackException("fMP4 playlist without an init segment");
                    }

                    if (seg.Map != trackMap)
                    {
                        tracks = Fmp4.ReadInit(await GetBytesAsync(seg.Map, ct).ConfigureAwait(false));
                        trackMap = seg.Map;
                        ready.TrySetResult(tracks);
                    }

                    byte[] data;
                    try
                    {
                        data = await GetBytesAsync(seg.Url, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception e)
                    {
                        _logger.LogWarning("Relay {Name}: {What} segment {Seq}: {Error}", name, what, seg.Seq, e.Message);
                        continue;
                    }

                    progress.Restart();
                    got = true;
                    foreach (var s in Fmp4.ReadSegment(data, tracks!, segPiece).OrderBy(s => s.Dts))
                    {
                        await output.WriteAsync(s, ct).ConfigureAwait(false);
                    }
                }

                if (ended)
                {
                    return;
                }

                if (!got)
                {
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(1.0, target / 2)), ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception e) when (e is FallbackException or NotSupportedException or InvalidDataException)
        {
            ready.TrySetException(e is FallbackException ? e : new FallbackException(e.Message));
        }
        finally
        {
            output.TryComplete();
            ready.TrySetResult(null);
        }
    }

    /// <summary>
    /// fMP4 channels, picture and sound from one or two playlists, read without ffmpeg. Samples of the
    /// two playlists are put in order by ad piece (the playlists' discontinuity count) and time, and
    /// every piece gets one clock offset shared by picture and sound, so ad breaks neither jump the
    /// clock nor pull them apart.
    /// </summary>
    private async Task OwnFmp4Async(string videoUrl, string? audioUrl, string name, Stream output, Func<Task> startResponse, CancellationToken outer)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        var ct = cts.Token;
        var queues = new List<(Channel<Sample> Q, Task Run, TaskCompletionSource<Dictionary<uint, Fmp4Track>?> Ready)>();
        foreach (var (url, what) in new[] { (videoUrl, "picture"), (audioUrl, "sound") })
        {
            if (url is null)
            {
                continue;
            }

            var q = Channel.CreateBounded<Sample>(new BoundedChannelOptions(4000) { SingleReader = true, SingleWriter = true });
            var ready = new TaskCompletionSource<Dictionary<uint, Fmp4Track>?>(TaskCreationOptions.RunContinuationsAsynchronously);
            queues.Add((q, FollowAsync(url, name, what, q.Writer, ready, ct), ready));
        }

        try
        {
            // Anything this reader can't carry shows in the init segments: then ffmpeg takes over.
            var trackSets = new List<Dictionary<uint, Fmp4Track>?>();
            foreach (var x in queues)
            {
                trackSets.Add(await x.Ready.Task.ConfigureAwait(false));
            }

            var videoType = trackSets[0]?.Values.FirstOrDefault(t => t.Video)?.StreamType ?? 0;
            var soundTracks = (audioUrl is null ? trackSets[0] : trackSets[^1])?.Values.Where(t => !t.Video);
            var audioType = soundTracks?.FirstOrDefault()?.StreamType ?? 0;
            if (videoType == 0 && audioType == 0)
            {
                throw new FallbackException("no picture or sound track");
            }

            var writer = new TsWriter(videoType, audioType);

            _logger.LogInformation("Relay {Name}: following {Variant} (fMP4{Sound})", name, new Uri(videoUrl).GetLeftPart(UriPartial.Path),
                audioUrl is null ? string.Empty : ", sound from its own playlist");

            var offsets = new Dictionary<long, long>();
            long? end = null;
            var heads = new Sample?[queues.Count];
            var done = new bool[queues.Count];
            var started = false;
            var batch = new MemoryStream();
            var lastFlush = Stopwatch.StartNew();
            var piecesLogged = 0;

            while (!ct.IsCancellationRequested)
            {
                // Fill each head; wait a little for a stream that has nothing yet.
                for (var i = 0; i < queues.Count; i++)
                {
                    if (heads[i] is null && !done[i] && !queues[i].Q.Reader.TryRead(out heads[i]))
                    {
                        if (batch.Length > 0)
                        {
                            await FlushAsync().ConfigureAwait(false);
                        }

                        var others = heads.Where((h, k) => k != i && h is not null).Any();
                        var wait = queues[i].Q.Reader.WaitToReadAsync(ct).AsTask();
                        var finished = others ? await Task.WhenAny(wait, Task.Delay(WaitForOther, ct)).ConfigureAwait(false) == wait : true;
                        if (finished)
                        {
                            if (!await wait.ConfigureAwait(false))
                            {
                                done[i] = true;
                            }
                            else
                            {
                                queues[i].Q.Reader.TryRead(out heads[i]);
                            }
                        }
                    }
                }

                if (heads.All(h => h is null))
                {
                    if (done.All(d => d))
                    {
                        break;
                    }

                    continue;
                }

                var pick = -1;
                for (var i = 0; i < heads.Length; i++)
                {
                    if (heads[i] is { } h && (pick < 0 || h.Piece < heads[pick]!.Piece || (h.Piece == heads[pick]!.Piece && h.Dts < heads[pick]!.Dts)))
                    {
                        pick = i;
                    }
                }

                var s = heads[pick]!;
                heads[pick] = null;
                if (!offsets.TryGetValue(s.Piece, out var offset))
                {
                    offset = end is null ? 0 : end.Value - s.Dts;
                    offsets[s.Piece] = offset;
                    if (end is not null)
                    {
                        piecesLogged++;
                        if (piecesLogged <= 3 || piecesLogged % 50 == 0)
                        {
                            _logger.LogInformation("Relay {Name}: ad boundary joined ({Count} so far)", name, piecesLogged);
                        }
                    }

                    // Keep the newest pieces: the slower stream may still be in an earlier one.
                    while (offsets.Count > 8)
                    {
                        offsets.Remove(offsets.Keys.Min());
                    }
                }

                // Sound comes from its own playlist when there is one; the picture playlist's is dropped.
                if (s.Video ? pick != 0 : audioUrl is not null && pick == 0)
                {
                    continue;
                }

                var dts = s.Dts + offset;
                var pts = s.Pts + offset;
                writer.Write(batch, s.Video, Ts.Mod(pts), Ts.Mod(dts), s.Key, s.Data);
                end = Math.Max(end ?? long.MinValue, dts + s.Duration);
                if (batch.Length > 256 * 1024 || lastFlush.ElapsedMilliseconds > 200)
                {
                    await FlushAsync().ConfigureAwait(false);
                }
            }

            if (batch.Length > 0)
            {
                await FlushAsync().ConfigureAwait(false);
            }

            async Task FlushAsync()
            {
                if (!started)
                {
                    await startResponse().ConfigureAwait(false);
                    started = true;
                }

                batch.Position = 0;
                await batch.CopyToAsync(output, ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
                batch.SetLength(0);
                lastFlush.Restart();
            }
        }
        finally
        {
            await cts.CancelAsync().ConfigureAwait(false);
            foreach (var x in queues)
            {
                try
                {
                    await x.Run.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }
}
