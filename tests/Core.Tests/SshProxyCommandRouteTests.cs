using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Resesh.Core.Models;
using Resesh.Core.Ssh;

namespace Resesh.Core.Tests;

/// <summary>Exit, drain and failure reporting behaviour of local ProxyCommand routes.</summary>
[Collection("ProcessState")]
public sealed class SshProxyCommandRouteTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ssh-proxy-tests").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private SshProxyCommandRoute OpenRoute(string name, string script)
    {
        var path = Path.Combine(_dir, name + ".ps1");
        File.WriteAllText(path, script);
        var session = new Session
        {
            Name = name,
            Host = "127.0.0.1",
            Port = 22,
            Username = "test",
            ProxyCommand = $"powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"{path}\"",
        };
        return SshProxyCommandRoute.Open(session, CancellationToken.None)
            ?? throw new InvalidOperationException("Expected a ProxyCommand route.");
    }

    [Fact]
    public async Task ExitingProxyCommandDrainsStdoutBeforeClosingASlowClient()
    {
        const int payloadBytes = 1024 * 1024;
        using var route = OpenRoute("drain", $$"""
            $out = [Console]::OpenStandardOutput()
            $bytes = [byte[]]::new({{payloadBytes}})
            $chunk = 16384
            for ($offset = 0; $offset -lt $bytes.Length; $offset += $chunk) {
                $count = [Math]::Min($chunk, $bytes.Length - $offset)
                $out.Write($bytes, $offset, $count)
            }
            $out.Flush()
            """);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, route.Port).WaitAsync(TimeSpan.FromSeconds(5));
        var stream = client.GetStream();
        var buffer = new byte[16 * 1024];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            if (read == 0)
                break;
            total += read;
            await Task.Delay(2);
        }

        Assert.Equal(payloadBytes, total);
    }

    [Fact]
    public async Task ProxyCommandFailureReportsItsExitCodeAndStderrAfterTheClientEnds()
    {
        using var route = OpenRoute("failure", """
            [Console]::Error.Write(('x' * 32768) + 'proxy exploded')
            [Console]::Error.Flush()
            exit 7
            """);
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, route.Port).WaitAsync(TimeSpan.FromSeconds(5));
            var stream = client.GetStream();
            var buffer = new byte[256];
            while (await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5)) > 0)
            {
            }
        }
        catch (Exception exception) when (exception is SocketException or IOException)
        {
        }

        var failure = route.Failure;

        Assert.NotNull(failure);
        Assert.Contains("exit code 7", failure!);
        Assert.Contains("proxy exploded", failure!);
    }

    [Fact]
    public async Task FastExitWithoutAClientKeepsItsExitCodeAndStderr()
    {
        using var route = OpenRoute("fast-exit", """
            [Console]::Error.Write('early stderr')
            [Console]::Error.Flush()
            exit 9
            """);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (route.Failure is null && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        var failure = route.Failure;

        Assert.NotNull(failure);
        Assert.Contains("exit code 9", failure!);
        Assert.Contains("early stderr", failure!);
        // Binding the port checks listener cleanup without waiting for Windows' TCP retries.
        using var listener = new TcpListener(IPAddress.Loopback, route.Port) { ExclusiveAddressUse = true };
        listener.Start();
        Assert.Equal(route.Port, ((IPEndPoint)listener.LocalEndpoint).Port);
    }

    [Fact]
    public async Task DisposeStopsALongRunningProxyCommandPromptly()
    {
        using var route = OpenRoute("dispose", """
            [Console]::Out.Write('ready')
            [Console]::Out.Flush()
            Start-Sleep -Seconds 30
            """);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, route.Port).WaitAsync(TimeSpan.FromSeconds(5));
        var stream = client.GetStream();
        var ready = new byte[5];
        await stream.ReadExactlyAsync(ready).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ready", System.Text.Encoding.UTF8.GetString(ready));

        var stopwatch = Stopwatch.StartNew();
        route.Dispose();
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Dispose took {stopwatch.Elapsed}.");
    }
}
