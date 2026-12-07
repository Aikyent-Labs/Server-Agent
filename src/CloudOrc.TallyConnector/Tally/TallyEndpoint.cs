using CloudOrc.TallyConnector.Configuration;
using Microsoft.Extensions.Options;

namespace CloudOrc.TallyConnector.Tally;

/// <summary>
/// The Tally HTTP address the connector talks to. Starts at TallyHost:TallyPort; on a hosted (multi-user)
/// server <see cref="TallyPortDiscovery"/> moves it to the port the customer's own Tally is listening on.
/// </summary>
public sealed class TallyEndpoint
{
    private readonly string _host;
    private volatile Uri _uri;

    public TallyEndpoint(IOptions<TallyConnectorOptions> options)
    {
        var o = options.Value;
        _host = string.IsNullOrWhiteSpace(o.TallyHost) ? "127.0.0.1" : o.TallyHost.Trim();
        ConfiguredPort = o.TallyPort is > 0 and < 65536 ? o.TallyPort : 9000;
        _uri = Build(ConfiguredPort);
    }

    public int ConfiguredPort { get; }

    public Uri Uri => _uri;

    public int Port => _uri.Port;

    public string Host => _host;

    /// <summary>Returns true when the port changed.</summary>
    public bool UsePort(int port)
    {
        if (port is <= 0 or >= 65536 || port == _uri.Port)
        {
            return false;
        }

        _uri = Build(port);
        return true;
    }

    private Uri Build(int port) => new UriBuilder(Uri.UriSchemeHttp, _host, port).Uri;
}
