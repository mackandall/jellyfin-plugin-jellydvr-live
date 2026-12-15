using System;
using System.Threading.Tasks;
using Jellyfin.Plugin.DvrLive.Relay;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvrLive.Web;

/// <summary>
/// The relayed channels, read by Jellyfin's own tuner. Only channels of the server's M3U tuners are
/// known here (by their media source id), so this is no open proxy; it takes no login because
/// Jellyfin's stream reader sends none.
/// </summary>
[ApiController]
[Route("JellyDvrLive/Relay")]
public sealed class RelayController : ControllerBase
{
    private readonly RelayRegistry _registry;
    private readonly HlsRelay _relay;
    private readonly ILogger<RelayController> _logger;

    public RelayController(RelayRegistry registry, HlsRelay relay, ILogger<RelayController> logger)
    {
        _registry = registry;
        _relay = relay;
        _logger = logger;
    }

    [HttpGet("{key}/stream.ts")]
    [AllowAnonymous]
    public async Task Stream([FromRoute] string key)
    {
        if (!_registry.TryGet(key, out var channel))
        {
            Response.StatusCode = 404;
            return;
        }

        var ct = HttpContext.RequestAborted;
        Response.Headers.CacheControl = "no-cache";
        Task Start()
        {
            Response.ContentType = "video/mp2t";
            return Response.StartAsync(ct);
        }

        _logger.LogInformation("Relay {Name}: opened", channel.Name);
        try
        {
            await _relay.RunAsync(channel.Url, channel.Name, Response.Body, Start, ct).ConfigureAwait(false);
            _logger.LogInformation("Relay {Name}: source ended", channel.Name);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("Relay {Name}: closed", channel.Name);
        }
        catch (Exception e)
        {
            _logger.LogWarning("Relay {Name}: {Error}", channel.Name, e.Message);
            if (!Response.HasStarted)
            {
                Response.StatusCode = 502;
            }
        }
    }
}
