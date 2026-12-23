using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Net.Dispatcher.Tests.TestInfrastructure;

/// <summary>Stands between an app and a server on the network, so a test can break their connection.</summary>
public sealed class TcpProxy : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, port: 0);
    private readonly ConcurrentBag<TcpClient> clients = [];
    private readonly CancellationTokenSource stopping = new();
    private readonly Task accepting;
    private readonly Uri server;

    public TcpProxy(Uri server)
    {
        this.server = server;
        listener.Start();
        accepting = AcceptAsync();
    }

    /// <summary>The address of the server, through this proxy.</summary>
    public Uri Uri => new UriBuilder(server) { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port }.Uri;

    /// <summary>How many connections the app made.</summary>
    public int Connections { get; private set; }

    /// <summary>Breaks every connection, as a network does: without a goodbye.</summary>
    public void Break()
    {
        while (clients.TryTake(out var client))
        {
            client.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        listener.Stop();
        await accepting;
        Break();
        listener.Dispose();
        stopping.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var app = await listener.AcceptTcpClientAsync(stopping.Token);
                var target = new TcpClient();
                clients.Add(app);
                clients.Add(target);
                await target.ConnectAsync(server.Host, server.Port is -1 ? 5672 : server.Port, stopping.Token);
                Connections++;
                _ = CopyAsync(app, target);
                _ = CopyAsync(target, app);
            }
        }
        catch (Exception) when (stopping.IsCancellationRequested)
        {
            // The test is over.
        }
    }

    private static async Task CopyAsync(TcpClient from, TcpClient to)
    {
        try
        {
            await from.GetStream().CopyToAsync(to.GetStream());
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Broken, on either side.
        }
        finally
        {
            from.Dispose();
            to.Dispose();
        }
    }
}
