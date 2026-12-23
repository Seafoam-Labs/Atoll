using System.Net;
using Atoll.Api.Extensions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions.Enums;

namespace Atoll.Api.Tests.Extensions;

public class ProxyOptionsTests
{
    private static ForwardedHeadersOptions BuildForwardedHeaders(IDictionary<string, string?> configuration)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(configuration).Build();

        services.AddAtollOptions(config);
        services.AddAtollInfrastructure();

        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
    }

    [Test]
    public async Task AddAtollInfrastructure_UnconfiguredProxy_KeepsFrameworkLoopbackDefaults()
    {
        var forwarded = BuildForwardedHeaders(new Dictionary<string, string?>(StringComparer.Ordinal));

        using (Assert.Multiple())
        {
            await Assert.That(forwarded.ForwardedHeaders).IsEqualTo(ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);
            await Assert.That(forwarded.ForwardedProtoHeaderName).IsEqualTo("X-Forwarded-Proto");
            await Assert.That(forwarded.ForwardLimit).IsEqualTo(1);
            var network = await Assert.That(forwarded.KnownIPNetworks).HasSingleItem();
            await Assert.That(network.BaseAddress).IsEqualTo(IPAddress.Parse("127.0.0.0"));
            await Assert.That(network.PrefixLength).IsEqualTo(8);
            await Assert.That(forwarded.KnownProxies.Select(p => p.ToString())).IsEquivalentTo(["::1"], CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task AddAtollInfrastructure_ConfiguredNetworksProxiesAndHeaders_ReplaceDefaults()
    {
        var forwarded = BuildForwardedHeaders(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Atoll:Proxy:KnownNetworks"] = "172.31.0.0/16,10.0.0.0/8",
            ["Atoll:Proxy:KnownProxies"] = "192.0.2.10",
            ["Atoll:Proxy:ForwardedProtoHeaderName"] = "CloudFront-Forwarded-Proto",
            ["Atoll:Proxy:ForwardLimit"] = "2"
        });

        using (Assert.Multiple())
        {
            await Assert.That(forwarded.KnownIPNetworks.Select(network => (network.BaseAddress.ToString(), network.PrefixLength))).IsEquivalentTo([("172.31.0.0", 16), ("10.0.0.0", 8)], CollectionOrdering.Matching);
            await Assert.That(forwarded.KnownProxies.Select(p => p.ToString())).IsEquivalentTo(["192.0.2.10"], CollectionOrdering.Matching);
            await Assert.That(forwarded.ForwardedProtoHeaderName).IsEqualTo("CloudFront-Forwarded-Proto");
            await Assert.That(forwarded.ForwardLimit).IsEqualTo(2);
        }
    }

    [Test]
    public async Task UseForwardedHeaders_TwoHopChain_RestoresSchemeAndClientIp()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Atoll:Proxy:KnownNetworks"] = "172.31.0.0/16",
            ["Atoll:Proxy:ForwardedProtoHeaderName"] = "CloudFront-Forwarded-Proto",
            ["Atoll:Proxy:ForwardLimit"] = "2"
        }).Build();

        services.AddAtollOptions(config);
        services.AddAtollInfrastructure();

        await using var provider = services.BuildServiceProvider();
        var app = new ApplicationBuilder(provider);
        app.UseForwardedHeaders();
        app.Run(_ => Task.CompletedTask);

        var context = new DefaultHttpContext
        {
            RequestServices = provider
        };
        context.Connection.RemoteIpAddress = IPAddress.Parse("172.31.0.50");
        context.Request.Scheme = "http";
        context.Request.Headers["X-Forwarded-For"] = "198.51.100.24, 172.31.0.20";
        context.Request.Headers["CloudFront-Forwarded-Proto"] = "https";

        await app.Build()(context);

        using (Assert.Multiple())
        {
            await Assert.That(context.Request.Scheme).IsEqualTo("https");
            await Assert.That(context.Connection.RemoteIpAddress).IsEqualTo(IPAddress.Parse("198.51.100.24"));
        }
    }

    [Test]
    [Arguments("172.31.0.0/33")]
    [Arguments("172.31.0.0")]
    [Arguments("172.31.0.1/16")]
    [Arguments("not-a-network/16")]
    [Arguments("172.31.0.0/")]
    [Arguments("/16")]
    public void KnownNetworks_InvalidCidr_FailsOptionsValidation(string knownNetworks)
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Atoll:Proxy:KnownNetworks"] = knownNetworks
        }).Build();

        services.AddAtollOptions(config);
        using var provider = services.BuildServiceProvider();

        Assert.ThrowsExactly<OptionsValidationException>(() =>
        {
            _ = provider.GetRequiredService<IOptions<ProxyOptions>>().Value;
        });
    }

    [Test]
    public void ForwardLimit_Zero_FailsOptionsValidation()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Atoll:Proxy:ForwardLimit"] = "0"
        }).Build();

        services.AddAtollOptions(config);
        using var provider = services.BuildServiceProvider();

        Assert.ThrowsExactly<OptionsValidationException>(() =>
        {
            _ = provider.GetRequiredService<IOptions<ProxyOptions>>().Value;
        });
    }
}
