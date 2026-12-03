using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ManagedBass;
using Xunit;

namespace SimpleAudio.Tests;

// 验证 SimpleAudioPlayer 的锁粒度与可中止加载：慢速流打开不会占用全局 BassDeviceGate，且 Stop 能立即打断正在打开中的流。
[Collection("BASS")]
public sealed class SimpleAudioConcurrencyTests
{
    [Fact]
    public async Task StopOnAnotherPlayer_IsNotBlockedWhileStreamOpenIsWaiting()
    {
        SimpleAudioPlayer.Initialize(0);
        try
        {
            using var playerA = new SimpleAudioPlayer();
            using var playerB = new SimpleAudioPlayer();
            using var blockingStream = new BlockingAbortableStream();

            var loadTask = Task.Run(() => playerA.Load(blockingStream, 65536, "test://blocking.mp3", blockingStream, useUnbuffered: true));

            Assert.True(blockingStream.WaitUntilReadEntered(TimeSpan.FromSeconds(5)), "未能进入慢速流读取回调。");

            var sw = Stopwatch.StartNew();
            playerB.Stop();
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"另一个播放器 Stop 被慢速 Load 阻塞了 {sw.Elapsed.TotalMilliseconds:F0}ms");

            // 停止 playerA 应立刻触发 Abort 并解除后台 Load。
            var stopSw = Stopwatch.StartNew();
            playerA.Stop();
            var loaded = await loadTask.WaitAsync(TimeSpan.FromSeconds(3));
            stopSw.Stop();

            Assert.False(loaded);
            Assert.True(blockingStream.WasAborted);
            Assert.True(stopSw.Elapsed < TimeSpan.FromSeconds(1), $"中止进行中的 Load 耗时过长: {stopSw.Elapsed.TotalMilliseconds:F0}ms");
            Assert.True(playerA.IsStopped);
        }
        finally
        {
            SimpleAudioPlayer.Free();
            if (Bass.GetDeviceInfo(0, out var noSoundInfo) && noSoundInfo.IsInitialized)
            {
                Bass.CurrentDevice = 0;
                Bass.Free();
            }
        }
    }

    [Fact]
    public async Task ProgressiveDownload_StalledConnection_RecoversAfterChunkTimeoutViaRange()
    {
        var originalChunkTimeout = ProgressiveDownloadSession.ChunkReadTimeout;
        var originalBackoff = ProgressiveDownloadSession.ResumeBaseBackoff;
        ProgressiveDownloadSession.ChunkReadTimeout = TimeSpan.FromMilliseconds(400);
        ProgressiveDownloadSession.ResumeBaseBackoff = TimeSpan.FromMilliseconds(50);

        var payload = new byte[128 * 1024];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 17 + 3) & 0xFF);
        }

        var stalledFirstConnection = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumedViaRange = 0;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource();

        var acceptTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(serverCts.Token);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var netStream = client.GetStream())
                    {
                        try
                        {
                            var headerBytes = new byte[4096];
                            var received = await netStream.ReadAsync(headerBytes, serverCts.Token);
                            var requestText = Encoding.ASCII.GetString(headerBytes, 0, received);
                            var rangeLine = requestText.Split("\r\n")
                                .FirstOrDefault(l => l.StartsWith("Range:", StringComparison.OrdinalIgnoreCase));

                            if (rangeLine != null && rangeLine.Contains("bytes=", StringComparison.OrdinalIgnoreCase))
                            {
                                Interlocked.Increment(ref resumedViaRange);
                                var startStr = rangeLine.Split("bytes=", 2)[1].Split('-', 2)[0].Trim();
                                var start = int.Parse(startStr);
                                var sliceLen = payload.Length - start;
                                var rangeHeader =
                                    $"HTTP/1.1 206 Partial Content\r\n" +
                                    $"Accept-Ranges: bytes\r\n" +
                                    $"Content-Range: bytes {start}-{payload.Length - 1}/{payload.Length}\r\n" +
                                    $"Content-Length: {sliceLen}\r\n" +
                                    $"Connection: close\r\n\r\n";
                                await netStream.WriteAsync(Encoding.ASCII.GetBytes(rangeHeader), serverCts.Token);
                                await netStream.WriteAsync(payload.AsMemory(start, sliceLen), serverCts.Token);
                                await netStream.FlushAsync(serverCts.Token);
                                return;
                            }

                            var fullHeader =
                                $"HTTP/1.1 200 OK\r\n" +
                                $"Accept-Ranges: bytes\r\n" +
                                $"Content-Length: {payload.Length}\r\n" +
                                $"Connection: close\r\n\r\n";
                            await netStream.WriteAsync(Encoding.ASCII.GetBytes(fullHeader), serverCts.Token);
                            // 先发送首块 48KB 让流开播，随后静默挂起模拟半开 TCP 连接。
                            await netStream.WriteAsync(payload.AsMemory(0, 48 * 1024), serverCts.Token);
                            await netStream.FlushAsync(serverCts.Token);
                            stalledFirstConnection.TrySetResult(true);
                            await Task.Delay(TimeSpan.FromSeconds(15), serverCts.Token);
                        }
                        catch
                        {
                        }
                    }
                });
            }
        });

        try
        {
            var url = $"http://127.0.0.1:{port}/stalled-{Guid.NewGuid():N}.mp3";
            using var httpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var playbackSource = await RemoteAudioCache.OpenPlaybackSourceAsync(url, httpClient);
            Assert.NotNull(playbackSource.Stream);
            await stalledFirstConnection.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var actual = new byte[payload.Length];
            var totalRead = 0;
            var sw = Stopwatch.StartNew();
            while (totalRead < actual.Length)
            {
                var n = playbackSource.Stream!.Read(actual, totalRead, Math.Min(16 * 1024, actual.Length - totalRead));
                if (n <= 0)
                {
                    break;
                }

                totalRead += n;
            }
            sw.Stop();

            Assert.Equal(payload.Length, totalRead);
            Assert.Equal(payload, actual);
            Assert.True(Volatile.Read(ref resumedViaRange) >= 1, "静默卡死后应触发单块超时并自动 Range 续传。");
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"恢复耗时过长: {sw.Elapsed.TotalMilliseconds:F0}ms");
        }
        finally
        {
            ProgressiveDownloadSession.ChunkReadTimeout = originalChunkTimeout;
            ProgressiveDownloadSession.ResumeBaseBackoff = originalBackoff;
            serverCts.Cancel();
            listener.Stop();
            try { await acceptTask; } catch { }
        }
    }

    private sealed class BlockingAbortableStream : Stream, IAbortableStreamSource
    {
        private readonly ManualResetEventSlim _readEntered = new(false);
        private readonly ManualResetEventSlim _aborted = new(false);
        private long _position;

        public bool WasAborted => _aborted.IsSet;

        public override bool CanRead => !_aborted.IsSet;
        public override bool CanSeek => !_aborted.IsSet;
        public override bool CanWrite => false;
        public override long Length => 65536;
        public override long Position
        {
            get => _position;
            set => _position = Math.Clamp(value, 0, Length);
        }

        public bool WaitUntilReadEntered(TimeSpan timeout) => _readEntered.Wait(timeout);

        public void Abort() => _aborted.Set();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            _readEntered.Set();
            _aborted.Wait(TimeSpan.FromSeconds(15));
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            _position = Math.Clamp(target, 0, Length);
            return _position;
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _aborted.Set();
                _readEntered.Dispose();
                _aborted.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
