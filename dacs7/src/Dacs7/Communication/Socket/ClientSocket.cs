// Copyright (c) Benjamin Proemmer. All rights reserved.
// See License in the project root for license information.

using Microsoft.Extensions.Logging;
using System;
using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Dacs7.Communication
{

    internal sealed class ClientSocket : SocketBase, IDisposable
    {
        private System.Net.Sockets.Socket _socket;
        private readonly ClientSocketConfiguration _config;
        private CancellationTokenSource _tokenSource;
        private Task _receivingTask;
        private bool _isAcceptedSocket;


        public sealed override string Identity
        {
            get
            {

                if (_identity == null)
                {
                    System.Net.Sockets.Socket socket = _socket;
                    if (socket != null)
                    {
                        IPEndPoint epLocal = socket.LocalEndPoint as IPEndPoint;
                        try
                        {
                            IPEndPoint epRemote = socket.RemoteEndPoint as IPEndPoint;
                            _identity = $"{epLocal.Address}:{epLocal.Port}-{(epRemote != null ? epRemote.Address.ToString() : _config.Hostname)}:{(epRemote != null ? epRemote.Port : _config.ServiceName)}";
                        }
                        catch (Exception)
                        {
                            return string.Empty;
                        }
                    }
                    else
                    {
                        return string.Empty;
                    }
                }
                return _identity;
            }
        }

        public ClientSocket(ClientSocketConfiguration configuration, ILoggerFactory loggerFactory) : base(configuration, loggerFactory?.CreateLogger<ClientSocket>())
        {
            _config = configuration;
        }


        public async Task UseSocketAsync(System.Net.Sockets.Socket socket)
        {

            try
            {
                // an accepted connection can not be reestablished from this side, so never try to reconnect it
                _disableReconnect = true;
                _isAcceptedSocket = true;
                _socket = socket;
                _tokenSource = new CancellationTokenSource();
                _receivingTask = Task.Factory.StartNew(() => StartReceive(), _tokenSource.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                await PublishConnectionStateChanged(true).ConfigureAwait(false);
            }
            catch (Exception)
            {
                await DisposeSocketAsync().ConfigureAwait(false);
                await HandleSocketDown().ConfigureAwait(false);
            }
        }


        /// <summary>
        /// Starts the server such that it is listening for 
        /// incoming connection requests.    
        /// </summary>
        public sealed override async Task OpenAsync()
        {
            await base.OpenAsync().ConfigureAwait(false);
            await InternalOpenAsync().ConfigureAwait(false);
        }

        protected sealed override async Task InternalOpenAsync(bool internalCall = false)
        {
            try
            {
                if (_shutdown || IsConnected)
                {
                    return;
                }

                await DisposeSocketAsync().ConfigureAwait(false);
                _identity = null;
                IPAddress[] addresses = await ResolveTargetAsync(_config.Hostname).ConfigureAwait(false);
                _socket = new System.Net.Sockets.Socket(addresses[0].AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    ReceiveBufferSize = _configuration.ReceiveBufferSize,
                    NoDelay = true
                };
                _logger?.LogDebug("Socket connecting. ({0}:{1})", _config.Hostname, _config.ServiceName);
                await _socket.ConnectAsync(addresses, _config.ServiceName).ConfigureAwait(false);
                EnsureConnected();
                _logger?.LogDebug("Socket connected. ({0}:{1})", _config.Hostname, _config.ServiceName);
                if (_config.KeepAlive)
                {
                    _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, 1);
                }

                if (internalCall)
                {
                    EnableAutoReconnectReconnect();
                }

                _tokenSource = new CancellationTokenSource();
                _receivingTask = Task.Factory.StartNew(() => StartReceive(), _tokenSource.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                await PublishConnectionStateChanged(true).ConfigureAwait(false);
            }
            catch (Exception)
            {
                await DisposeSocketAsync().ConfigureAwait(false);
                await HandleSocketDown().ConfigureAwait(false);
                if (!internalCall)
                {
                    throw;
                }
            }
        }

        public sealed override async Task<SocketError> SendAsync(Memory<byte> data)
        {
            // Write the locally buffered data to the network.
            try
            {
                if (_socket != null)
                {
                    int result = await _socket.SendAsync(new ArraySegment<byte>(data.ToArray()), SocketFlags.None).ConfigureAwait(false);
                    if (result != data.Length)
                    {
                        return SocketError.Fault;
                    }
                }
                else
                {
                    return SocketError.Fault;
                }
            }
            catch (Exception)
            {
                //TODO
                // If this is an unknown status it means that the error if fatal and retry will likely fail.
                //if (SocketError.GetStatus(exception.HResult) == SocketErrorStatus.Unknown)
                //{
                //    throw;
                //}
                return SocketError.Fault;
            }
            return SocketError.Success;
        }

        public sealed override async Task CloseAsync()
        {
            await base.CloseAsync().ConfigureAwait(false);
            await DisposeSocketAsync().ConfigureAwait(false);
        }

        private async ValueTask DisposeSocketAsync()
        {
            _tokenSource?.Cancel();

            if (_socket != null)
            {
                try
                {
                    _socket?.Dispose();
                }
                catch (ObjectDisposedException) { }
            }

            if (_tokenSource != null)
            {
                try
                {
                    _tokenSource.Dispose();
                }
                catch (ObjectDisposedException) { }
            }

            if (_receivingTask != null)
            {
                await _receivingTask.ConfigureAwait(false);
            }

            _socket = null;
            _tokenSource = null;
            _receivingTask = null;
        }

        /// <summary>
        /// Resolves the configured hostname to the addresses to connect to.
        /// IPv4 is preferred, an IPv6 only target (or an IPv6 address) is connected over IPv6.
        /// </summary>
        private async Task<IPAddress[]> ResolveTargetAsync(string hostname)
        {
            if (IPAddress.TryParse(hostname, out IPAddress literal))
            {
                return new[] { literal };
            }

            IPAddress[] resolved = await Dns.GetHostAddressesAsync(hostname).ConfigureAwait(false);
            IPAddress[] addresses = Array.FindAll(resolved, a => a.AddressFamily == AddressFamily.InterNetwork);

            if (addresses.Length == 0)
            {
                addresses = Array.FindAll(resolved, a => a.AddressFamily == AddressFamily.InterNetworkV6);
            }

            if (addresses.Length == 0)
            {
                ThrowHelper.ThrowCouldNotResolveHostname(hostname);
            }

            return addresses;
        }

        private async Task StartReceive()
        {
            System.Net.Sockets.Socket socket = _socket;
            string connectionInfo = _socket.RemoteEndPoint.ToString();
            _logger?.LogDebug("Socket connection receive loop started. ({0})", connectionInfo);
            try
            {
                // Partial is Windows-only: Linux rejects it ("Operation not supported")
                await RunReceiveLoopAsync(segment => socket.ReceiveAsync(segment, SocketFlags.None),
                                          socket.ReceiveBufferSize,
                                          connectionInfo,
                                          () => _socket != null && _socket.Connected && _tokenSource != null && !_tokenSource.IsCancellationRequested).ConfigureAwait(false);
            }
            finally
            {
                _ = HandleSocketDown();
                _logger?.LogDebug("Socket connection receive loop ended. ({0})", connectionInfo);

                if (_isAcceptedSocket)
                {
                    // An accepted socket is never reconnected, so close it here. Otherwise it stays open until the server stops.
                    _ = Identity; // the identity is determined from the socket, so ensure it is cached before
                    try
                    {
                        socket.Dispose();
                    }
                    catch (ObjectDisposedException) { }
                }
            }

        }

        protected sealed override Task HandleSocketDown()
        {
            _ = HandleReconnectAsync();
            return PublishConnectionStateChanged(false);
        }

        private void EnsureConnected()
        {
            bool blocking = true;

            try
            {
                blocking = _socket.Blocking;
                _socket.Blocking = false;
                _socket.Send(Array.Empty<byte>(), 0, 0);
            }
            catch (SocketException se)
            {
                // 10035 == WSAEWOULDBLOCK
                if (!se.SocketErrorCode.Equals(10035))
                {
                    throw;   //Throw the Exception for handling in OnConnectedToServer
                }
            }

            //restore blocking mode
            _socket.Blocking = blocking;
        }

        public void Dispose()
        {
            DisposeSocketAsync().ConfigureAwait(false).GetAwaiter().GetResult();
        }
    }
}
