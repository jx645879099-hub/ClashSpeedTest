using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ClashSpeedTest.Tests;

public sealed class MihomoConnectionTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    private readonly List<string> _errors = new();
    private void Write(string yaml, string file = "clash-verge.yaml") =>
        File.WriteAllText(Path.Combine(_directory.FullName, file), yaml);

    private (string Address, string? Secret)[] Endpoints() =>
        MihomoConnection.TcpEndpoints(_directory.FullName, _errors).ToArray();

    public void Dispose() => _directory.Delete(true);

    [Fact]
    public void DetectsServiceSidecarAndLegacyPipes()
    {
        var pipes = MihomoConnection.PipeNames([
            @"\\.\pipe\verge-mihomo",
            @"\\.\pipe\verge-mihomo-production-abc123",
            @"\\.\pipe\verge-mihomo-sidecar-release-def456",
            @"\\.\pipe\verge-mihomo",
            @"\\.\pipe\clash-verge-service",
            @"\\.\pipe\verge-mihomoOther"
        ]);
        Assert.Equal(new[] { "verge-mihomo-production-abc123", "verge-mihomo",
            "verge-mihomo-sidecar-release-def456" }, pipes);
    }

    [Fact]
    public void OnlyConfiguredEndpointGetsTheSecret()
    {
        Write("external-controller: localhost:9097\nsecret: old", "config.yaml");
        Write("""
            external-controller: "0.0.0.0:12345" # "local"
            secret: 'test#it''s' # 'comment'
            proxies:
              - name: test
                secret: nested
            """);
        var endpoints = Endpoints();
        Assert.Equal(("127.0.0.1:12345", "test#it's"), endpoints[0]);
        Assert.Equal(new[] { "127.0.0.1:9097", "127.0.0.1:9090" }, endpoints.Skip(1).Select(e => e.Address));
        Assert.All(endpoints.Skip(1), e => Assert.Null(e.Secret));
        Assert.Empty(_errors);
    }

    [Fact]
    public void ConfigFallbackDoesNotRetryTheSamePortWithoutAuth()
    {
        Write("external-controller: localhost:9097\nsecret: demo # comment", "config.yaml");
        var endpoints = Endpoints();
        Assert.Equal(2, endpoints.Length);
        Assert.Equal(("127.0.0.1:9097", "demo"), endpoints[0]);
        Assert.Null(endpoints[1].Secret);
    }

    [Theory]
    [InlineData("example.invalid:9097")]
    [InlineData("127.0.0.1:9097@other.invalid")]
    [InlineData("127.0.0.1:65536")]
    [InlineData("127.0.0.1:0")]
    public void UntrustedOrInvalidAddressesNeverReceiveCredentials(string address)
    {
        Write($"external-controller: {address}\nsecret: demo");
        Assert.All(Endpoints(), e => Assert.Null(e.Secret));
        Assert.Single(_errors);
        Assert.DoesNotContain("demo", _errors[0]);
    }

    [Fact]
    public async Task ConfiguredClientAuthenticatesBothStateRequests()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = listener.LocalEndpoint.ToString()!;
        Write($"external-controller: {address}\nsecret: \"test#key\"");
        var endpoint = Endpoints()[0];
        Assert.Equal(address, endpoint.Address);
        using var client = new MihomoClient(endpoint.Address, endpoint.Secret);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        var read = client.GetStateAsync(ct);
        foreach (var (path, body) in new[] { ("/proxies", "{\"proxies\":{}}"), ("/configs", "{\"mixed-port\":7890}") })
        {
            using var socket = await listener.AcceptTcpClientAsync(ct);
            var stream = socket.GetStream();
            using var reader = new StreamReader(stream);
            Assert.Equal($"GET {path} HTTP/1.1", await reader.ReadLineAsync(ct));
            var headers = new List<string>();
            while (await reader.ReadLineAsync(ct) is { Length: > 0 } header) headers.Add(header);
            Assert.Contains("Authorization: Bearer test#key", headers);
            var response = $"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct);
        }
        Assert.Equal(7890, (await read).MixedPort);
    }
}
