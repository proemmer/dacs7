// Copyright (c) Benjamin Proemmer. All rights reserved.
// See License in the project root for license information.


using Dacs7.Protocols;
using Microsoft.Extensions.Logging;
using System;
using System.Buffers;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace Dacs7.Communication
{
    /// <summary>
    /// </summary>
    internal abstract class SocketBase
    {
        public delegate Task OnConnectionStateChangedHandler(string socketHandle, bool connected);
        public delegate Task<int> OnDataReceivedHandler(string socketHandle, Memory<byte> aBuffer);
        public delegate Task OnSocketShutdownHandler(string socketHandle);
        protected readonly IConfiguration _configuration;

        protected readonly ILogger _logger;
        protected bool _disableReconnect;
        protected bool _shutdown;
        protected string _identity;


        public bool IsConnected { get; protected set; }
        public bool Shutdown => _shutdown;
        public int ReceiveBufferSize => _configuration.ReceiveBufferSize;


        public OnConnectionStateChangedHandler OnConnectionStateChanged;
        public OnDataReceivedHandler OnRawDataReceived;
        public OnNewSocketConnected OnNewSocketConnected;

        public abstract string Identity { get; }



        public SocketBase(IConfiguration configuration, ILogger logger)
        {
            _configuration = configuration;
            _logger = logger;
        }

        public virtual Task OpenAsync()
        {
            _shutdown = false;
            _disableReconnect = true;
            return Task.CompletedTask;
        }

        public virtual Task CloseAsync()
        {
            _shutdown = _disableReconnect = true;
            return Task.CompletedTask;
        }

        public void EnableAutoReconnectReconnect()
        {
            _disableReconnect = _configuration.AutoconnectTime <= 0; // we have a connection, so enable reconnect if configured
        }

        protected abstract Task InternalOpenAsync(bool internalCall = false);

        public abstract Task<SocketError> SendAsync(Memory<byte> data);

        protected virtual Task HandleSocketDown()
        {
            return PublishConnectionStateChanged(false);
        }

        protected Task PublishConnectionStateChanged(bool state, string identity = null)
        {
            if (IsConnected != state)
            {
                IsConnected = state;
                if (OnConnectionStateChanged != null)
                {
                    return OnConnectionStateChanged?.Invoke(identity ?? Identity, IsConnected);
                }
            }
            return Task.CompletedTask;
        }

        /// <summary>
        /// Process the incomimgn data
        /// </summary>
        /// <param name="receivedData"></param>
        /// <param name="identity"></param>
        /// <returns>the processed number of bytes</returns>
        protected Task<int> ProcessData(Memory<byte> receivedData, string identity = null)
        {
            return OnRawDataReceived?.Invoke(identity ?? Identity, receivedData);
        }

        /// <summary>
        /// Receives data until the connection ends and passes it to <see cref="ProcessData"/>.
        /// Received but not yet processed data (an incomplete datagram) is kept at the start of the buffer
        /// and the next receive appends to it.
        /// </summary>
        /// <param name="receiveAsync">Receives into the given segment, returns the number of received bytes, 0 at the end of the connection.</param>
        /// <param name="bufferSize">The size of the receive buffer, the largest datagram which can be received.</param>
        /// <param name="connectionInfo">Names the connection in log messages.</param>
        /// <param name="isRunning">Checked before each receive, the loop ends if it returns false.</param>
        protected async Task RunReceiveLoopAsync(Func<ArraySegment<byte>, Task<int>> receiveAsync, int bufferSize, string connectionInfo, Func<bool> isRunning)
        {
            byte[] receiveBuffer = ArrayPool<byte>.Shared.Rent(bufferSize);
            int buffered = 0; // received but not yet processed bytes, always at the start of the receive buffer
            Memory<byte> span = new(receiveBuffer);
            try
            {
                while (isRunning())
                {
                    try
                    {
                        if (buffered >= bufferSize)
                        {
                            _logger?.LogError("Socket receive buffer ({0}): received datagram is larger than the receive buffer size of {1}.", connectionInfo, bufferSize);
                            return;
                        }

                        ArraySegment<byte> buffer = new(receiveBuffer, buffered, bufferSize - buffered);
                        int received = await receiveAsync(buffer).ConfigureAwait(false);

                        if (received == 0)
                        {
                            return;
                        }

                        int available = buffered + received;
                        int processed = 0;
                        while (processed < available)
                        {
                            int proc = await ProcessData(span.Slice(processed, available - processed)).ConfigureAwait(false);
                            if (proc == 0)
                            {
                                break; // incomplete datagram, wait for more data
                            }
                            processed += proc;
                        }

                        processed = Math.Min(processed, available);
                        buffered = available - processed;
                        if (buffered > 0 && processed > 0)
                        {
                            // move the incomplete datagram to the start of the buffer, the next receive appends to it
                            span.Slice(processed, buffered).CopyTo(span);
                        }
                    }
                    catch (Exception ex)
                    {
                        buffered = 0; // the buffered data can not be processed anymore
                        if (!_shutdown)
                        {
                            if (_logger?.IsEnabled(LogLevel.Debug) == true)
                            {
                                _logger?.LogError("Socket exception ({0}): {1} - Stacktrace {2}", connectionInfo, ex.Message, ex.StackTrace);
                            }
                            else
                            {
                                _logger?.LogError("Socket exception ({0}): {1}", connectionInfo, ex.Message);
                            }
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(receiveBuffer);
            }
        }

        protected virtual async Task HandleReconnectAsync()
        {
            if (!_disableReconnect && _configuration.AutoconnectTime > 0)
            {
                await Task.Delay(_configuration.AutoconnectTime).ConfigureAwait(false);
                if (!_disableReconnect)
                {
                    await InternalOpenAsync(true).ConfigureAwait(false);
                }
            }
        }
    }
}
