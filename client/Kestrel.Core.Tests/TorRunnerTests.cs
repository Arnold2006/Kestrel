using Kestrel.Core.Net;
using Xunit;

namespace Kestrel.Core.Tests;

public class TorRunnerTests
{
    [Theory]
    [InlineData("Dec 29 13:00:00.000 [notice] Bootstrapped 100% (done): Done", 100)]
    [InlineData("Dec 29 13:00:00.000 [notice] Bootstrapped 45% (handshake): Handshaking with a relay", 45)]
    [InlineData("Dec 29 13:00:00.000 [notice] Bootstrapped 10% (conn_done): Connected to a relay", 10)]
    public void Reads_bootstrap_percent_from_tor_log(string line, int expected)
    {
        Assert.Equal(expected, TorRunner.ParseBootstrapPercent(line));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Dec 29 13:00:00.000 [notice] Socks listener running on 127.0.0.1:9000")]
    public void Returns_minus_one_when_line_has_no_bootstrap(string? line)
    {
        Assert.Equal(-1, TorRunner.ParseBootstrapPercent(line));
    }
}
