using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.LiveTv.TunerHosts;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvrLive.Relay;

/// <summary>Which channels are relayed, and the address each one is relayed at.</summary>
public sealed class RelayRegistry
{
    private readonly ConcurrentDictionary<string, (string Url, string Name)> _channels = new(StringComparer.OrdinalIgnoreCase);
    private readonly IServerApplicationHost _appHost;

    public RelayRegistry(IServerApplicationHost appHost)
    {
        _appHost = appHost;
    }

    private static string Mode => Plugin.Instance?.Configuration.RelayMode ?? Configuration.PluginConfiguration.RelayManifests;

    /// <summary>Whether this channel of this tuner goes through the relay under the current setting.</summary>
    public static bool Applies(TunerHostInfo tuner, string path)
    {
        if (tuner.EnableStreamLooping || !Uri.TryCreate(path, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        var ext = Path.GetExtension(uri.AbsolutePath);
        return Mode switch
        {
            Configuration.PluginConfiguration.RelayManifests => ext.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) || ext.Equals(".m3u", StringComparison.OrdinalIgnoreCase),
            // Also addresses without an extension (proxies such as Dispatcharr): sniffed when opened,
            // passed through untouched when they aren't a playlist.
            Configuration.PluginConfiguration.RelayAll => ext.Length == 0 || ext.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) || ext.Equals(".m3u", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    /// <summary>Records the channel and returns the address Jellyfin should open instead.</summary>
    public string Register(string key, string url, string name)
    {
        _channels[key] = (url, name);
        return $"{_appHost.GetApiUrlForLocalAccess(allowHttps: false)}/JellyDvrLive/Relay/{key}/stream.ts";
    }

    public bool TryGet(string key, out (string Url, string Name) channel) => _channels.TryGetValue(key, out channel);
}

/// <summary>
/// Jellyfin's own M3U tuner, except that the streams it opens for HLS channels come from the relay.
/// Channel ids, guide mapping and everything else stay those of the M3U tuner: they come from the
/// channel's own address, which is untouched. Only the opened stream's address changes, and a relay
/// address ends in .ts, so Jellyfin shares one connection between everyone watching or recording.
/// </summary>
public sealed class RelayM3UTunerHost : M3UTunerHost
{
    private readonly RelayRegistry _registry;

    public RelayM3UTunerHost(
        IServerConfigurationManager config,
        IMediaSourceManager mediaSourceManager,
        ILogger<M3UTunerHost> logger,
        IFileSystem fileSystem,
        System.Net.Http.IHttpClientFactory httpClientFactory,
        IServerApplicationHost appHost,
        INetworkManager networkManager,
        IStreamHelper streamHelper,
        RelayRegistry registry)
        : base(config, mediaSourceManager, logger, fileSystem, httpClientFactory, appHost, networkManager, streamHelper)
    {
        _registry = registry;
    }

    protected override MediaSourceInfo CreateMediaSourceInfo(TunerHostInfo info, ChannelInfo channel)
    {
        var source = base.CreateMediaSourceInfo(info, channel);
        if (RelayRegistry.Applies(info, channel.Path))
        {
            source.Path = _registry.Register(source.Id, channel.Path, channel.Name ?? channel.Number ?? source.Id);

            // Jellyfin caches what it probed per media source, and a channel probed as a playlist keeps
            // "hls" as its container: ffmpeg would then read the relay's TS as HLS and fail. A relayed
            // source gets its own id, so its probe is its own; the channel id doesn't depend on it.
            source.Id = new Guid(System.Security.Cryptography.MD5.HashData(
                System.Text.Encoding.Unicode.GetBytes("jellydvr-relay:" + channel.Path))).ToString("N");
            source.SupportsDirectPlay = false;
        }

        return source;
    }
}

/// <summary>
/// Puts <see cref="RelayM3UTunerHost"/> in place of Jellyfin's M3U tuner when the server starts.
/// Jellyfin registers its tuners after the plugins have registered theirs, so the swap is made in the
/// tuner manager's list (the only holder of the tuners) rather than at registration.
/// </summary>
public sealed class RelayInstaller : IHostedService
{
    private readonly IServiceProvider _services;
    private readonly ILogger<RelayInstaller> _logger;

    public RelayInstaller(IServiceProvider services, ILogger<RelayInstaller> logger)
    {
        _services = services;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var manager = _services.GetRequiredService<ITunerHostManager>();
            if (manager.TunerHosts is not ITunerHost[] hosts)
            {
                _logger.LogWarning("Relay not installed: this Jellyfin keeps its tuners differently");
                return Task.CompletedTask;
            }

            var i = Array.FindIndex(hosts, h => h.GetType() == typeof(M3UTunerHost));
            if (i < 0)
            {
                _logger.LogWarning("Relay not installed: no M3U tuner found ({Types})", string.Join(", ", hosts.Select(h => h.GetType().Name)));
                return Task.CompletedTask;
            }

            hosts[i] = ActivatorUtilities.CreateInstance<RelayM3UTunerHost>(_services);
            _logger.LogInformation("Relay installed for M3U tuners (mode {Mode})", Plugin.Instance?.Configuration.RelayMode);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Relay not installed");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
