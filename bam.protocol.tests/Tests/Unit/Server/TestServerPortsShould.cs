using System.Net;
using Bam.Protocol.Server;
using Bam.Server;
using Bam.Test;

namespace Bam.Protocol.Tests;

/// <summary>
/// Pins bam.protocol#364: a test server set up through <see cref="TestServerPorts.UseFreePorts(BamServerOptions)"/> or
/// <see cref="TestServerPorts.UseFreePorts(BamServerBuilder)"/> binds TCP and UDP to loopback, so Windows Defender
/// Firewall never prompts for a test run, while <see cref="BamServerOptions"/> keeps <see cref="IPAddress.Any"/> as the
/// production default.
/// </summary>
[UnitTestMenu("Test server ports should")]
public class TestServerPortsShould : UnitTestMenuContainer
{
    [UnitTest]
    public void BindTcpAndUdpToLoopbackForBothOverloads()
    {
        When.A<BamServerOptions>("starts a server through each UseFreePorts overload",
            () => new BamServerOptions(),
            (defaults) =>
            {
                BamServer fromOptions = new BamServer(new BamServerOptions().UseFreePorts());
                BamServer fromBuilder = new BamServerBuilder().UseFreePorts().Build();
                try
                {
                    fromOptions.Start();
                    fromBuilder.Start();
                    return new LoopbackOutcome(
                        defaults.TcpIPAddress!,
                        defaults.UdpIPAddress,
                        fromOptions.TcpIPAddress,
                        fromOptions.UdpIPAddress,
                        fromBuilder.TcpIPAddress,
                        fromBuilder.UdpIPAddress);
                }
                finally
                {
                    fromOptions.TryStop();
                    fromBuilder.TryStop();
                }
            })
        .TheTest
        .ShouldPass<LoopbackOutcome>((because, outcome) =>
        {
            because.ItsTrue($"the production TCP default stays Any ({outcome.DefaultTcp})", IPAddress.Any.Equals(outcome.DefaultTcp));
            because.ItsTrue($"the production UDP default stays Any ({outcome.DefaultUdp})", IPAddress.Any.Equals(outcome.DefaultUdp));
            because.ItsTrue($"the options overload binds TCP to loopback ({outcome.OptionsTcp})", IPAddress.Loopback.Equals(outcome.OptionsTcp));
            because.ItsTrue($"the options overload binds UDP to loopback ({outcome.OptionsUdp})", IPAddress.Loopback.Equals(outcome.OptionsUdp));
            because.ItsTrue($"the builder overload binds TCP to loopback ({outcome.BuilderTcp})", IPAddress.Loopback.Equals(outcome.BuilderTcp));
            because.ItsTrue($"the builder overload binds UDP to loopback ({outcome.BuilderUdp})", IPAddress.Loopback.Equals(outcome.BuilderUdp));
        })
        .SoBeHappy()
        .UnlessItFailed();
    }

    private sealed record LoopbackOutcome(
        IPAddress DefaultTcp,
        IPAddress DefaultUdp,
        IPAddress OptionsTcp,
        IPAddress OptionsUdp,
        IPAddress BuilderTcp,
        IPAddress BuilderUdp);
}
