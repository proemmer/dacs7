// Copyright (c) Benjamin Proemmer. All rights reserved.
// See License in the project root for license information.

using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Dacs7.Communication
{
    /// <summary>
    /// A connection on a stream which was connected by someone else (e.g. a host which accepted a tcp connection
    /// and handed it to the server). It can not be opened or reconnected, it ends when the stream ends.
    /// </summary>
    internal sealed class StreamConnection : SocketBase, IDisposable
    {
        private readonly SemaphoreSlim _sendLock = new(1);
        private readonly string _connectionIdentity;
        private Stream _stream;
        private CancellationTokenSource _tokenSource;
        private Task _receivingTask;

        public StreamConnection(ClientSocketConfiguration configuration, ILoggerFactory loggerFactory, string identity)
            : base(configuration, loggerFactory?.CreateLogger<StreamConnection>())
        {
            _connectionIdentity = identity ?? "stream";
        }

        public sealed override string Identity => _connectionIdentity;

        public async Task UseStreamAsync(Stream stream)
        {
            try
            {
                _disableReconnect = true; // the stream can not be reestablished from this side
                _stream = stream;
                _tokenSource = new CancellationTokenSource();
                _receivingTask = Task.Factory.StartNew(() => StartReceive(), _tokenSource.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
                await PublishConnectionStateChanged(true).ConfigureAwait(false);
            }
            catch (Exception)
            {
                await DisposeStreamAsync().ConfigureAwait(false);
                await HandleSocketDown().ConfigureAwait(false);
            }
        }

        public sealed override Task OpenAsync()
        {
            return Task.CompletedTask; // the stream is already connected
        }

        protected sealed override Task InternalOpenAsync(bool internalCall = false)
        {
            return Task.CompletedTask;
        }

        public sealed override async Task<SocketError> SendAsync(Memory<byte> data)
        {
            Stream stream = _stream;
            if (stream == null)
            {
                return SocketError.Fault;
            }

            try
            {
                await _sendLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    byte[] buffer = data.ToArray();
                    await stream.WriteAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                }
                finally
                {
                    _sendLock.Release();
                }
            }
            catch (Exception)
            {
                return SocketError.Fault;
            }
            return SocketError.Success;
        }

        public sealed override async Task CloseAsync()
        {
            await base.CloseAsync().ConfigureAwait(false);
            await DisposeStreamAsync().ConfigureAwait(false);
        }

        private async Task StartReceive()
        {
            Stream stream = _stream;
            CancellationToken token = _tokenSource?.Token ?? CancellationToken.None;
            _logger?.LogDebug("Stream connection receive loop started. ({0})", _connectionIdentity);
            try
            {
                await RunReceiveLoopAsync(async segment =>
                                          {
                                              try
                                              {
                                                  return await stream.ReadAsync(segment.Array, segment.Offset, segment.Count, token).ConfigureAwait(false);
                                              }
                                              catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is OperationCanceledException || ex is SocketException)
                                              {
                                                  return 0; // the stream ended
                                              }
                                          },
                                          _configuration.ReceiveBufferSize,
                                          _connectionIdentity,
                                          () => _stream != null && !token.IsCancellationRequested).ConfigureAwait(false);
            }
            finally
            {
                _ = HandleSocketDown();
                _logger?.LogDebug("Stream connection receive loop ended. ({0})", _connectionIdentity);
                try
                {
                    stream.Dispose(); // never reconnected, so release it here
                }
                catch (ObjectDisposedException) { }
            }
        }

        private async ValueTask DisposeStreamAsync()
        {
            Stream stream = _stream;
            CancellationTokenSource tokenSource = _tokenSource;
            Task receivingTask = _receivingTask;
            _stream = null;

            try
            {
                tokenSource?.Cancel();
            }
            catch (ObjectDisposedException) { }

            if (stream != null)
            {
                try
                {
                    stream.Dispose();
                }
                catch (ObjectDisposedException) { }
            }

            if (receivingTask != null)
            {
                try
                {
                    await receivingTask.ConfigureAwait(false);
                }
                catch (Exception) { }
            }

            tokenSource?.Dispose();
            _tokenSource = null;
            _receivingTask = null;
        }

        public void Dispose()
        {
            DisposeStreamAsync().ConfigureAwait(false).GetAwaiter().GetResult();
        }
    }
}
