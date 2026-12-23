using System.Net;

namespace Minnex.Node.Client.Tests;

public sealed class Http2NegotiationTests
{
    [Fact]
    public void Tcp_url_endpoint_enables_http2_negotiation_while_socket_stays_http11()
    {
        using var urlClient = NodeApi.CreateHttp(
            NodeEndpoint.ForUrl(new Uri("https://127.0.0.1:54321"), "test-token"),
            TimeSpan.FromSeconds(10));
        Assert.Equal(HttpVersion.Version20, urlClient.DefaultRequestVersion);
        Assert.Equal(HttpVersionPolicy.RequestVersionOrLower, urlClient.DefaultVersionPolicy);

        using var socketClient = NodeApi.CreateHttp(
            NodeEndpoint.ForSocket(@"\\.\pipe\minnex-node-test"),
            TimeSpan.FromSeconds(10));
        Assert.Equal(HttpVersion.Version11, socketClient.DefaultRequestVersion);
    }
}
