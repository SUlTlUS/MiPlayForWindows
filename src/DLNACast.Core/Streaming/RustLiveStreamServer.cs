using System.Net;
using System.Net.Sockets;
using DLNACast.Core.Abstractions;
using DLNACast.Core.Audio;
using DLNACast.Core.MiPlay;
using DLNACast.Core.Models;

namespace DLNACast.Core.Streaming;

/// <summary>
/// <see cref="ILiveStreamServer"/> that serves live PCM/WAV streams through the
/// zero-GC Rust HTTP server (<see cref="MiPlayRustDlnaServer"/>) when available,
/// and delegates MP3 fallback (or missing DLL) to <see cref="LiveStreamServer"/>.
/// </summary>
public sealed class RustLiveStreamServer : ILiveStreamServer
{
    private readonly LiveStreamServer _fallback = new();
    private readonly SemaphoreSlim _sessionLock = new(1, 1);
    private LiveStreamSession? _activeSession;

    public async Task<LiveStreamSession> StartSessionAsync(
        RendererDevice renderer,
        PcmFrameBuffer frames,
        StreamProfile profile,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(frames);

        if (profile != StreamProfile.PcmWave || !MiPlayRustCore.IsAvailable)
        {
            return await _fallback.StartSessionAsync(renderer, frames, profile, cancellationToken)
                .ConfigureAwait(false);
        }

        await _sessionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_activeSession is not null)
            {
                await _activeSession.DisposeAsync().ConfigureAwait(false);
            }

            var localAddress = IPAddress.IsLoopback(renderer.Address)
                ? IPAddress.Loopback
                : ResolveRouteAddress(renderer.Address);
            var server = new MiPlayRustDlnaServer(
                localAddress,
                PcmFrameBuffer.SampleRate,
                PcmFrameBuffer.Channels,
                PcmFrameBuffer.BitsPerSample);
            var port = StartOnPreferredOrEphemeralPort(server);
            var uri = new UriBuilder(Uri.UriSchemeHttp, localAddress.ToString(), port, "stream.wav").Uri;
            var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            LiveStreamSession? session = null;
            var pumpTask = Task.CompletedTask;
            session = new LiveStreamSession(uri, profile, lifetime, async () =>
            {
                lifetime.Cancel();
                server.Stop();
                try { await pumpTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                server.Dispose();
                lifetime.Dispose();
                if (ReferenceEquals(_activeSession, session))
                {
                    _activeSession = null;
                }
            });

            _activeSession = session;
            pumpTask = Task.Run(async () =>
            {
                var token = lifetime.Token;
                var connectedNotified = false;
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        if (!connectedNotified)
                        {
                            if (server.GetStats().Connected != 0)
                            {
                                connectedNotified = true;
                                session.MarkClientConnected();
                                frames.TrimToLatest(2);
                            }
                            else
                            {
                                await Task.Delay(5, token).ConfigureAwait(false);
                                continue;
                            }
                        }

                        var frame = await frames.ReadFrameOrSilenceAsync(token).ConfigureAwait(false);
                        server.PushPcm(frame);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }, lifetime.Token);

            return session;
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private static ushort StartOnPreferredOrEphemeralPort(MiPlayRustDlnaServer server)
    {
        for (var port = LiveStreamServer.FirstPort; port <= LiveStreamServer.LastPort; port++)
        {
            try
            {
                return server.Start((ushort)port);
            }
            catch (InvalidOperationException)
            {
            }
        }
        return server.Start(0);
    }

    private static IPAddress ResolveRouteAddress(IPAddress destination)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(new IPEndPoint(destination, 9));
        return ((IPEndPoint)socket.LocalEndPoint!).Address;
    }

    public async ValueTask DisposeAsync()
    {
        await _sessionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_activeSession is not null)
            {
                await _activeSession.DisposeAsync().ConfigureAwait(false);
                _activeSession = null;
            }
        }
        finally
        {
            _sessionLock.Release();
        }
        await _fallback.DisposeAsync().ConfigureAwait(false);
    }
}
