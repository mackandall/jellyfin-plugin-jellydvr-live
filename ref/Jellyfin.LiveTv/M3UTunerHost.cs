// Signatures copied from Jellyfin's src/Jellyfin.LiveTv/TunerHosts/M3UTunerHost.cs (GPL-2.0).
// Only members the relay touches are declared; the bodies never run.
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.LiveTv.TunerHosts;

public class M3UTunerHost : ITunerHost, IConfigurableTunerHost
{
    public M3UTunerHost(
        IServerConfigurationManager config,
        IMediaSourceManager mediaSourceManager,
        ILogger<M3UTunerHost> logger,
        IFileSystem fileSystem,
        IHttpClientFactory httpClientFactory,
        IServerApplicationHost appHost,
        INetworkManager networkManager,
        IStreamHelper streamHelper) => throw new NotSupportedException();

    public string Name => throw new NotSupportedException();

    public string Type => throw new NotSupportedException();

    public bool IsSupported => throw new NotSupportedException();

    protected virtual MediaSourceInfo CreateMediaSourceInfo(TunerHostInfo info, ChannelInfo channel) => throw new NotSupportedException();

    public Task<List<ChannelInfo>> GetChannels(bool enableCache, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ILiveStream> GetChannelStream(string channelId, string streamId, IList<ILiveStream> currentLiveStreams, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<List<MediaSourceInfo>> GetChannelStreamMediaSources(string channelId, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<List<TunerHostInfo>> DiscoverDevices(int discoveryDurationMs, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task Validate(TunerHostInfo info) => throw new NotSupportedException();
}
