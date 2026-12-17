using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvrLive.Relay;

/// <summary>
/// Turns one live HLS channel into one steady MPEG-TS stream, the way Channels DVR feeds its own
/// players: the best quality level only, each segment in one fixed PID layout, and a clock that never
/// jumps at ad breaks. Jellyfin's tuner reads that instead of the playlist, so its ffmpeg never sees
/// the things that stall or corrupt it (mixed quality levels, PID swaps, timestamp jumps).
/// Channels whose sound is a rendition of its own, or whose segments are fMP4 (TV Everywhere
/// channels such as AMC), are read by ffmpeg with -c copy into TS first and then smoothed.
/// Anything that turns out not to be a playlist is passed through untouched.
/// </summary>
public sealed partial class HlsRelay
{
    private const string UserAgent = "Mozilla/5.0";
    private const int LiveStartSegments = 3;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 10,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private readonly ILogger<HlsRelay> _logger;

    public HlsRelay(ILogger<HlsRelay> logger)
    {
        _logger = logger;
    }

    [GeneratedRegex("BANDWIDTH=(\\d+)")]
    private static partial Regex BandwidthRx();

    [GeneratedRegex("([A-Z0-9-]+)=(\"[^\"]*\"|[^,]*)")]
    private static partial Regex AttributeRx();

    private static Dictionary<string, string> Attributes(string line)
    {
        var colon = line.IndexOf(':', StringComparison.Ordinal);
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in AttributeRx().Matches(colon < 0 ? line : line[(colon + 1)..]))
        {
            d[m.Groups[1].Value] = m.Groups[2].Value.Trim('"');
        }

        return d;
    }

    private static async Task<(HttpResponseMessage Response, Uri Final)> GetAsync(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        return (resp, resp.RequestMessage?.RequestUri ?? new Uri(url));
    }

    private static async Task<(string Text, Uri Final)> GetTextAsync(string url, CancellationToken ct)
    {
        var (resp, final) = await GetAsync(url, ct).ConfigureAwait(false);
        using (resp)
        {
            resp.EnsureSuccessStatusCode();
            return (await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false), final);
        }
    }

    private static async Task<byte[]> GetBytesAsync(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Streams the channel at <paramref name="url"/> to <paramref name="output"/> until the client goes away.</summary>
    public async Task RunAsync(string url, string name, Stream output, Func<Task> startResponse, CancellationToken ct)
    {
        var (resp, final) = await GetAsync(url, ct).ConfigureAwait(false);
        Stream? body = null;
        try
        {
            resp.EnsureSuccessStatusCode();
            body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var head = new byte[7];
            var got = 0;
            while (got < head.Length)
            {
                var n = await body.ReadAsync(head.AsMemory(got), ct).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                got += n;
            }

            if (got < 7 || Encoding.ASCII.GetString(head, 0, 7) != "#EXTM3U")
            {
                _logger.LogInformation("Relay {Name}: not a playlist; passing it through", name);
                await startResponse().ConfigureAwait(false);
                await output.WriteAsync(head.AsMemory(0, got), ct).ConfigureAwait(false);
                await body.CopyToAsync(output, ct).ConfigureAwait(false);
                return;
            }

            using var reader = new StreamReader(body, Encoding.UTF8);
            var text = "#EXTM3U" + await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            await RelayPlaylistAsync(text, final, url, name, output, startResponse, ct).ConfigureAwait(false);
        }
        finally
        {
            body?.Dispose();
            resp.Dispose();
        }
    }

    private async Task RelayPlaylistAsync(string text, Uri final, string channelUrl, string name, Stream output, Func<Task> startResponse, CancellationToken ct)
    {
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        Uri variant = final;
        string? trimmedMaster = null;
        string? audioPlaylist = null;
        var bestIndex = -1;
        long bestBandwidth = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                var m = BandwidthRx().Match(lines[i]);
                var bw = m.Success ? long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
                if (bw > bestBandwidth)
                {
                    bestBandwidth = bw;
                    bestIndex = i;
                }
            }
        }

        if (bestIndex >= 0)
        {
            var uri = lines.Skip(bestIndex + 1).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
            if (uri is null)
            {
                throw new InvalidDataException("master playlist without a variant address");
            }

            variant = new Uri(final, uri);
            var group = Attributes(lines[bestIndex]).GetValueOrDefault("AUDIO");
            if (group is not null)
            {
                var inGroup = lines
                    .Where(l => l.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
                    .Select(l => (Line: l, A: Attributes(l)))
                    .Where(r => r.A.GetValueOrDefault("TYPE") == "AUDIO" && r.A.GetValueOrDefault("GROUP-ID") == group)
                    .ToList();
                var renditions = inGroup.Where(r => r.A.ContainsKey("URI")).ToList();

                // A rendition without an address is the sound inside the picture's own segments. When
                // that is the default (Pluto: "Original" in the picture, an audio-description track
                // apart), keep it: the separate one is the narrated track, and reading two playlists
                // lets them drift apart (The Andy Griffith Show: sound 74 s ahead after 15 min).
                var muxedDefault = inGroup.Any(r => !r.A.ContainsKey("URI")
                    && (r.A.GetValueOrDefault("DEFAULT") == "YES" || !inGroup.Any(o => o.A.GetValueOrDefault("DEFAULT") == "YES")));
                if (muxedDefault)
                {
                    renditions.Clear();
                }

                if (renditions.Count > 0)
                {
                    var pick = renditions.FirstOrDefault(r => r.A.GetValueOrDefault("DEFAULT") == "YES");
                    if (pick.Line is null)
                    {
                        pick = renditions[0];
                    }

                    var audioUri = new Uri(final, pick.A["URI"]).AbsoluteUri;
                    audioPlaylist = audioUri;
                    var media = Regex.Replace(pick.Line, "URI=\"[^\"]*\"", $"URI=\"{audioUri}\"");
                    var sb = new StringBuilder("#EXTM3U\n");
                    foreach (var l in lines.Where(l => l.StartsWith("#EXT-X-VERSION", StringComparison.Ordinal) || l.StartsWith("#EXT-X-INDEPENDENT-SEGMENTS", StringComparison.Ordinal)))
                    {
                        sb.Append(l).Append('\n');
                    }

                    sb.Append(media).Append('\n').Append(lines[bestIndex]).Append('\n').Append(variant.AbsoluteUri).Append('\n');
                    trimmedMaster = sb.ToString();
                }
            }
        }

        if (trimmedMaster is null)
        {
            // fMP4 segments need a real demuxer too.
            var (media, _) = bestIndex >= 0 ? await GetTextAsync(variant.AbsoluteUri, ct).ConfigureAwait(false) : (text, final);
            if (media.Contains("#EXT-X-MAP", StringComparison.Ordinal))
            {
                await Fmp4OrFfmpegAsync(variant.AbsoluteUri, null, null, name, output, startResponse, ct).ConfigureAwait(false);
                return;
            }

            await SegmentsAsync(variant, name, output, startResponse, c => ResolveVariantAsync(channelUrl, c), ct).ConfigureAwait(false);
            return;
        }

        await Fmp4OrFfmpegAsync(variant.AbsoluteUri, audioPlaylist, trimmedMaster, name, output, startResponse, ct).ConfigureAwait(false);
    }

    private async Task Fmp4OrFfmpegAsync(string variantUrl, string? audioUrl, string? trimmedMaster, string name, Stream output, Func<Task> startResponse, CancellationToken ct)
    {
        try
        {
            await OwnFmp4Async(variantUrl, audioUrl, name, output, startResponse, ct).ConfigureAwait(false);
        }
        catch (FallbackException e)
        {
            _logger.LogInformation("Relay {Name}: {Reason}; ffmpeg reads it instead", name, e.Message);
            await ViaFfmpegAsync(variantUrl, trimmedMaster, name, output, startResponse, ct).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ TS segments ----

    private sealed record Segment(long Seq, string Url, (string Method, string KeyUrl, byte[]? Iv)? Key);

    private static (long First, double Target, bool Ended, List<Segment> Segments) Parse(string text, Uri baseUri)
    {
        long seq = 0;
        double target = 5;
        var ended = false;
        var segs = new List<Segment>();
        (string, string, byte[]?)? key = null;
        var n = 0;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                seq = long.Parse(line[22..], CultureInfo.InvariantCulture);
            }
            else if (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.Ordinal))
            {
                target = double.Parse(line[22..], CultureInfo.InvariantCulture);
            }
            else if (line.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal))
            {
                ended = true;
            }
            else if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
            {
                var a = Attributes(line);
                var method = a.GetValueOrDefault("METHOD", "NONE");
                if (method == "NONE")
                {
                    key = null;
                }
                else
                {
                    var iv = a.GetValueOrDefault("IV");
                    key = (method, new Uri(baseUri, a.GetValueOrDefault("URI", string.Empty)).AbsoluteUri,
                        iv is null ? null : Convert.FromHexString(iv[2..]));
                }
            }
            else if (line.Length > 0 && !line.StartsWith('#'))
            {
                segs.Add(new Segment(seq + n, new Uri(baseUri, line).AbsoluteUri, key));
                n++;
            }
        }

        return (seq, target, ended, segs);
    }

    /// <summary>
    /// Opens the channel's own address again and returns the playlist to follow (the best quality
    /// level of a master playlist), or null if that fails. A new request gets a new session from
    /// services such as Uplynk, whose session playlist can stop advancing in an ad break.
    /// </summary>
    private async Task<Uri?> ResolveVariantAsync(string url, CancellationToken ct)
    {
        try
        {
            var (text, final) = await GetTextAsync(url, ct).ConfigureAwait(false);
            if (!text.StartsWith("#EXTM3U", StringComparison.Ordinal))
            {
                return null;
            }

            var lines = text.Split('\n').Select(l => l.Trim()).ToList();
            string? best = null;
            long bestBandwidth = -1;
            for (var i = 0; i < lines.Count; i++)
            {
                if (!lines[i].StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal))
                {
                    continue;
                }

                var m = BandwidthRx().Match(lines[i]);
                var bw = m.Success ? long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
                var uri = lines.Skip(i + 1).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
                if (uri is not null && bw > bestBandwidth)
                {
                    bestBandwidth = bw;
                    best = uri;
                }
            }

            return best is null ? final : new Uri(final, best);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogWarning("Relay: reopening {Url} failed: {Error}", new Uri(url).GetLeftPart(UriPartial.Path), e.Message);
            return null;
        }
    }

    private async Task SegmentsAsync(Uri variant, string name, Stream output, Func<Task> startResponse, Func<CancellationToken, Task<Uri?>>? reopen, CancellationToken ct)
    {
        _logger.LogInformation("Relay {Name}: following {Variant} (TS segments)", name, variant.GetLeftPart(UriPartial.Path));
        var remux = new TsRemuxer();
        remux.LayoutChanged += l => _logger.LogInformation("Relay {Name}: stream layout changed to {Layout}", name, l);
        var smoother = new TsSmoother();
        var keys = new Dictionary<string, byte[]>();
        var sent = new Queue<string>();
        var sentSet = new HashSet<string>();
        var resync = false;
        // Pluto names each segment by its path; Plex lists all of its under one path and tells them
        // apart by the query.
        var byPath = variant.AbsoluteUri.Contains("pluto", StringComparison.OrdinalIgnoreCase);
        long? nextSeq = null;
        var progress = Stopwatch.StartNew();
        var failures = 0;
        var started = false;
        var jumpsLogged = 0;
        var playlistUrl = variant.AbsoluteUri;
        var reopens = 0;
        var repeatsSkipped = 0;
        var loopLogged = false;
        string? lastText = null;
        var unchanged = Stopwatch.StartNew();

        while (!ct.IsCancellationRequested)
        {
            string text;
            try
            {
                (text, _) = await GetTextAsync(playlistUrl, ct).ConfigureAwait(false);
                failures = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                failures++;
                _logger.LogWarning("Relay {Name}: playlist error {Error} ({Failures})", name, e.Message, failures);
                if (failures > 30)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, failures * 2)), ct).ConfigureAwait(false);
                continue;
            }

            if (text != lastText)
            {
                lastText = text;
                unchanged.Restart();
            }

            var (first, target, ended, segs) = Parse(text, variant);
            if (nextSeq is null)
            {
                nextSeq = segs.Count > 0 ? segs[Math.Max(0, segs.Count - LiveStartSegments)].Seq : first;
                progress.Restart();
            }
            else if (segs.Count > 0 && nextSeq < segs[0].Seq)
            {
                _logger.LogInformation("Relay {Name}: skipped {Count} expired segments", name, segs[0].Seq - nextSeq);
                nextSeq = segs[0].Seq;
            }
            else if (segs.Count > 0 && segs[^1].Seq + 1 < nextSeq)
            {
                nextSeq = segs[0].Seq; // the sequence went back: carry on after what was sent (by name)
                resync = true;
            }
            else if (progress.Elapsed > TimeSpan.FromSeconds(Math.Max(20, 3 * target)))
            {
                _logger.LogWarning(
                    "Relay {Name}: playlist stalled at segment {Seq} ({Count} listed from {First}, {Repeats} skipped as already sent, playlist unchanged for {Unchanged:F0} s)",
                    name, nextSeq, segs.Count, first, repeatsSkipped, unchanged.Elapsed.TotalSeconds);
                if (reopen is null || reopens >= 3)
                {
                    return;
                }

                reopens++;
                var fresh = await reopen(ct).ConfigureAwait(false);
                if (fresh is null)
                {
                    return;
                }

                _logger.LogInformation("Relay {Name}: reopened the channel ({Count} of 3)", name, reopens);
                variant = fresh;
                playlistUrl = fresh.AbsoluteUri;
                nextSeq = null;
                lastText = null;
                sent.Clear();
                sentSet.Clear(); // a new session numbers and names its segments afresh
                progress.Restart();
                continue;
            }

            // A segment listed more than once in one playlist is a looping slate or ad, not a repeat
            // of something already sent: it is sent again at each of its places.
            var looping = segs
                .Select(sg => { var su = new Uri(sg.Url); return byPath ? su.AbsolutePath : su.PathAndQuery; })
                .GroupBy(x => x)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToHashSet();

            var gotAny = false;
            foreach (var seg in segs)
            {
                if (seg.Seq < nextSeq)
                {
                    continue;
                }

                var u = new Uri(seg.Url);
                var id = byPath ? u.AbsolutePath : u.PathAndQuery;
                nextSeq = seg.Seq + 1;
                // Names tell what was already sent only after the numbering went back. Otherwise the
                // number decides: Pluto plays the same bumper again a minute later, under the same
                // name, and skipping it left the playlist "stalled" and cost a reopen and ~20 s.
                if (resync && sentSet.Contains(id))
                {
                    if (!looping.Contains(id))
                    {
                        repeatsSkipped++;
                        continue;
                    }

                    if (!loopLogged)
                    {
                        loopLogged = true;
                        _logger.LogInformation("Relay {Name}: the playlist repeats segments (a looping slate or ad); sending each repeat", name);
                    }
                }

                if (sentSet.Add(id))
                {
                    sent.Enqueue(id);
                }

                if (sent.Count > 64)
                {
                    sentSet.Remove(sent.Dequeue());
                }

                byte[]? data = null;
                for (var attempt = 1; attempt <= 3 && data is null; attempt++)
                {
                    try
                    {
                        data = await GetBytesAsync(seg.Url, ct).ConfigureAwait(false);
                        if (seg.Key is { } key)
                        {
                            data = await DecryptAsync(data, key, seg.Seq, keys, ct).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception e)
                    {
                        data = null;
                        _logger.LogWarning("Relay {Name}: segment {Seq} attempt {Attempt}: {Error}", name, seg.Seq, attempt, e.Message);
                        await Task.Delay(1000, ct).ConfigureAwait(false);
                    }
                }

                progress.Restart();
                reopens = 0;
                repeatsSkipped = 0;
                resync = false;
                gotAny = true;
                if (data is null)
                {
                    continue;
                }

                var fixedBytes = smoother.Process(remux.Segment(data));
                if (!started)
                {
                    await startResponse().ConfigureAwait(false);
                    started = true;
                }

                await output.WriteAsync(fixedBytes, ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
                if (smoother.Jumps > jumpsLogged)
                {
                    jumpsLogged = smoother.Jumps;
                    _logger.LogInformation("Relay {Name}: clock jump smoothed ({Count} so far)", name, jumpsLogged);
                }
            }

            if (ended)
            {
                return;
            }

            if (!gotAny)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1.0, target / 2)), ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task<byte[]> DecryptAsync(byte[] data, (string Method, string KeyUrl, byte[]? Iv) key, long seq, Dictionary<string, byte[]> keys, CancellationToken ct)
    {
        if (key.Method != "AES-128")
        {
            throw new NotSupportedException($"key method {key.Method}");
        }

        if (!keys.TryGetValue(key.KeyUrl, out var k))
        {
            k = await GetBytesAsync(key.KeyUrl, ct).ConfigureAwait(false);
            if (keys.Count > 64)
            {
                keys.Clear();
            }

            keys[key.KeyUrl] = k;
        }

        var iv = key.Iv;
        if (iv is null)
        {
            iv = new byte[16];
            for (var b = 0; b < 8; b++)
            {
                iv[15 - b] = (byte)(seq >> (8 * b));
            }
        }

        using var aes = Aes.Create();
        aes.Key = k;
        return aes.DecryptCbc(data, iv, PaddingMode.PKCS7);
    }

    // ------------------------------------------------------------------ via ffmpeg ----

    private static string FfmpegPath()
    {
        const string Jellyfins = "/usr/lib/jellyfin-ffmpeg/ffmpeg";
        var configured = Plugin.Instance?.Configuration.MultiviewFfmpeg;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        return File.Exists(Jellyfins) ? Jellyfins : "ffmpeg";
    }

    private async Task ViaFfmpegAsync(string variantUrl, string? trimmedMaster, string name, Stream output, Func<Task> startResponse, CancellationToken ct)
    {
        string? masterFile = null;
        if (trimmedMaster is not null)
        {
            var dir = Path.Combine(Path.GetTempPath(), "jellydvr-relay");
            Directory.CreateDirectory(dir);
            masterFile = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".m3u8");
            await File.WriteAllTextAsync(masterFile, trimmedMaster, ct).ConfigureAwait(false);
        }

        _logger.LogInformation("Relay {Name}: following {Variant} via ffmpeg ({Kind})", name, new Uri(variantUrl).GetLeftPart(UriPartial.Path),
            masterFile is null ? "fMP4" : "picture and sound from separate playlists");
        var smoother = new TsSmoother();
        var started = false;
        var jumpsLogged = 0;
        var restarts = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var psi = new ProcessStartInfo(FfmpegPath())
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    UseShellExecute = false
                };
                foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-nostdin" })
                {
                    psi.ArgumentList.Add(a);
                }

                if (masterFile is not null)
                {
                    psi.ArgumentList.Add("-protocol_whitelist");
                    psi.ArgumentList.Add("file,http,https,tcp,tls,crypto");
                    psi.ArgumentList.Add("-i");
                    psi.ArgumentList.Add(masterFile);
                }
                else
                {
                    psi.ArgumentList.Add("-user_agent");
                    psi.ArgumentList.Add(UserAgent);
                    psi.ArgumentList.Add("-i");
                    psi.ArgumentList.Add(variantUrl);
                }

                foreach (var a in new[] { "-map", "0:v:0?", "-map", "0:a:0?", "-c", "copy", "-max_interleave_delta", "1000000", "-f", "mpegts", "pipe:1" })
                {
                    psi.ArgumentList.Add(a);
                }

                using var proc = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg did not start");
                var errors = new List<string>();
                var stderr = Task.Run(async () =>
                {
                    string? line;
                    while ((line = await proc.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
                    {
                        if (errors.Count < 20)
                        {
                            errors.Add(line);
                        }
                    }
                }, CancellationToken.None);

                var buffer = new byte[188 * 512];
                long total = 0;
                try
                {
                    var stdout = proc.StandardOutput.BaseStream;
                    int n;
                    while ((n = await stdout.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        total += n;
                        var fixedBytes = smoother.Process(buffer.AsSpan(0, n));
                        if (fixedBytes.Length == 0)
                        {
                            continue;
                        }

                        if (!started)
                        {
                            await startResponse().ConfigureAwait(false);
                            started = true;
                        }

                        await output.WriteAsync(fixedBytes, ct).ConfigureAwait(false);
                        await output.FlushAsync(ct).ConfigureAwait(false);
                        if (smoother.Jumps > jumpsLogged)
                        {
                            jumpsLogged = smoother.Jumps;
                            _logger.LogInformation("Relay {Name}: clock jump smoothed ({Count} so far)", name, jumpsLogged);
                        }
                    }
                }
                finally
                {
                    if (!proc.HasExited)
                    {
                        try
                        {
                            proc.Kill(true);
                        }
                        catch (InvalidOperationException)
                        {
                        }
                    }

                    await stderr.ConfigureAwait(false);
                }

                if (ct.IsCancellationRequested)
                {
                    return;
                }

                restarts++;
                _logger.LogWarning("Relay {Name}: ffmpeg stopped after {Bytes} bytes (restart {Restarts}): {Errors}", name, total, restarts, string.Join(" | ", errors));
                if (restarts > 10)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, restarts * 2)), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (masterFile is not null)
            {
                try
                {
                    File.Delete(masterFile);
                }
                catch (IOException)
                {
                }
            }
        }
    }
}
