// Copyright (c) Benjamin Proemmer. All rights reserved.
// See License in the project root for license information.

using Dacs7.Protocols;
using Dacs7.Protocols.Rfc1006;
using Microsoft.Extensions.Logging;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace Dacs7.Communication.Socket
{
    internal sealed class TcpTransport : Transport
    {
        private readonly Rfc1006ProtocolContext _context;
        private readonly System.Net.Sockets.Socket _socket;
        private readonly System.IO.Stream _stream;
        private readonly string _streamIdentity;
        private readonly bool _isServer;

        /// <summary>
        /// True if the transport runs on a connection which was accepted (by the server or by a host),
        /// so it neither connects nor reconnects itself.
        /// </summary>
        private bool IsAcceptedConnection => _socket != null || _stream != null;

        public TcpTransport(Rfc1006ProtocolContext context, ClientSocketConfiguration config, System.Net.Sockets.Socket usedSocket = null) : base(context, config)
        {
            _context = context;
            _socket = usedSocket;
        }

        /// <summary>
        /// A transport on an already connected stream (the server side of a connection a host accepted).
        /// </summary>
        public TcpTransport(Rfc1006ProtocolContext context, ClientSocketConfiguration config, System.IO.Stream usedStream, string identity) : base(context, config)
        {
            _context = context;
            _stream = usedStream;
            _streamIdentity = identity;
        }
        public TcpTransport(Rfc1006ProtocolContext context, ServerSocketConfiguration config) : base(context, config)
        {
            _context = context;
            _isServer = true;
        }

        public sealed override void ConfigureClient(ILoggerFactory loggerFactory)
        {
            if (_stream != null)
            {
                StreamConnection streamConnection = new(Configuration as ClientSocketConfiguration, loggerFactory, _streamIdentity)
                {
                    OnRawDataReceived = OnTcpSocketRawDataReceived,
                    OnConnectionStateChanged = OnTcpSocketConnectionStateChanged
                };
                // assign the connection before receiving starts, because the answer to a received request is sent using it
                Connection = streamConnection;
                _ = streamConnection.UseStreamAsync(_stream);
                return;
            }

            ClientSocket clientSocket = new(Configuration as ClientSocketConfiguration, loggerFactory)
            {
                OnRawDataReceived = OnTcpSocketRawDataReceived,
                OnConnectionStateChanged = OnTcpSocketConnectionStateChanged
            };

            // assign the connection before receiving starts, because the answer to a received request is sent using it
            Connection = clientSocket;

            if (_socket != null)
            {
                _ = clientSocket.UseSocketAsync(_socket);
            }
        }

        public sealed override void ConfigureServer(ILoggerFactory loggerFactory)
        {
            Connection = new ServerSocket(Configuration as ServerSocketConfiguration, loggerFactory)
            {
                OnRawDataReceived = OnTcpSocketRawDataReceived,
                OnConnectionStateChanged = OnTcpSocketConnectionStateChanged,
                OnNewSocketConnected = OnNewSocketConnected
            };
        }


        public sealed override IMemoryOwner<byte> Build(Memory<byte> buffer, out int length)
        {
            // if the buffer is larger than the frame size, it is sent in several datagrams
            List<DataTransferDatagram> datagrams = DataTransferDatagram.Build(_context, buffer).ToList();
            try
            {
                length = datagrams.Sum(dg => (int)DataTransferDatagram.GetRawDataLength(dg));
                IMemoryOwner<byte> resultBuffer = MemoryPool<byte>.Shared.Rent(length);
                try
                {
                    int offset = 0;
                    foreach (DataTransferDatagram dg in datagrams)
                    {
                        int datagramLength = DataTransferDatagram.GetRawDataLength(dg);
                        DataTransferDatagram.TranslateToMemory(dg, resultBuffer.Memory.Slice(offset, datagramLength));
                        offset += datagramLength;
                    }
                }
                catch (Exception)
                {
                    // we have to dispose the buffer when we got an exception, because we are the owner.
                    resultBuffer.Dispose();
                    throw;
                }
                return resultBuffer;
            }
            finally
            {
                foreach (DataTransferDatagram dg in datagrams)
                {
                    dg.Dispose();
                }
            }
        }


        private Task<int> OnTcpSocketRawDataReceived(string socketHandle, Memory<byte> buffer)
        {
            if (buffer.Length > Rfc1006ProtocolContext.MinimumBufferSize)
            {
                if (Rfc1006ProtocolContext.TryDetectDatagramType(buffer, out Type type))
                {
                    return Rfc1006DatagramReceived(type, buffer);
                }
                // unknown datagram
            }
            else
            {
                return Task.FromResult(0); // no data processed, buffer is to short
            }
            return Task.FromResult(1); // move forward
        }

        private Task OnTcpSocketConnectionStateChanged(string socketHandle, bool connected)
        {
            // fragments of a datagram from a previous connection must not be combined with new data
            DataTransferDatagram.ClearFrameBuffer(_context.FrameBuffer);

            ConnectionState? state = OnGetConnectionState?.Invoke();
            if (state == ConnectionState.Closed && connected && !IsAcceptedConnection)
            {
                if (_isServer)
                {
                    // A listening server has no rfc1006 connection of its own, every accepted client socket gets
                    // its own transport which does the handshake. Sending a connection request here would push it
                    // into the listening socket, where it can never be transmitted.
                    return OnUpdateConnectionState?.Invoke(ConnectionState.PendingOpenTransport) ?? Task.CompletedTask;
                }

                return SendTcpConnectionRequest();
            }

            if ((state != ConnectionState.Closed || IsAcceptedConnection) && !connected)
            {
                // an accepted connection reports its end also if it never left the state closed
                return OnUpdateConnectionState?.Invoke(ConnectionState.Closed); // close in any case
            }

            return Task.CompletedTask;
        }


        private async Task<int> Rfc1006DatagramReceived(Type datagramType, Memory<byte> buffer)
        {
            int processed = 0;
            Rfc1006ProtocolContext context = _context;
            if (datagramType == typeof(ConnectionConfirmedDatagram))
            {
                using (ConnectionConfirmedDatagram res = ConnectionConfirmedDatagram.TranslateFromMemory(buffer, out processed))
                {
                    context.UpdateFrameSize(res);
                    await (OnUpdateConnectionState?.Invoke(ConnectionState.TransportOpened)).ConfigureAwait(false);
                }
            }
            else if (datagramType == typeof(ConnectionRequestDatagram))
            {
                using (ConnectionRequestDatagram res = ConnectionRequestDatagram.TranslateFromMemory(buffer, out processed))
                {
                    context.UpdateFrameSize(res);
                    await SendTcpConnectionConfirmed(res).ConfigureAwait(false);
                }
            }
            else if (datagramType == typeof(DataTransferDatagram))
            {
                using (DataTransferDatagram datagram = DataTransferDatagram.TranslateFromMemory(buffer, context, out bool needMoreData, out processed))
                {
                    if (!needMoreData)
                    {
                        await (OnDetectAndReceive?.Invoke(datagram.Payload)).ConfigureAwait(false);
                    }
                }
            }

            return processed;
        }

        /// <summary>
        /// Takes over a connection request a host received before it handed the connection over:
        /// the frame size is taken from it. Call this before the connection is used.
        /// </summary>
        internal void ApplyConnectionRequest(ConnectionRequestDatagram cr)
        {
            if (cr.SizeTpduReceiving.Length > 0)
            {
                _context.UpdateFrameSize(cr);
            }
        }

        /// <summary>
        /// Confirms a connection request a host received (and did not confirm) before it handed the connection over.
        /// </summary>
        internal Task ConfirmConnectionRequestAsync(ConnectionRequestDatagram cr)
        {
            return SendTcpConnectionConfirmed(cr);
        }

        private async Task SendTcpConnectionConfirmed(ConnectionRequestDatagram cr)
        {
            using (IMemoryOwner<byte> datagram = ConnectionConfirmedDatagram.TranslateToMemory(ConnectionConfirmedDatagram.BuildCc(_context, cr), out int memoryLegth))
            {
                SocketError result = await Connection.SendAsync(datagram.Memory.Slice(0, memoryLegth)).ConfigureAwait(false);
                if (result == SocketError.Success)
                {
                    OnUpdateConnectionState?.Invoke(ConnectionState.TransportOpened);
                }
            }
        }

        private async Task SendTcpConnectionRequest()
        {
            using (IMemoryOwner<byte> datagram = ConnectionRequestDatagram.TranslateToMemory(ConnectionRequestDatagram.BuildCr(_context), out int memoryLegth))
            {
                // Update the state before sending, because the connection confirmed can be received before
                // the send call returns, and it is only accepted in the state PendingOpenTransport.
                // If the send fails, the socket goes down and this sets the state back to closed.
                await (OnUpdateConnectionState?.Invoke(ConnectionState.PendingOpenTransport) ?? Task.CompletedTask).ConfigureAwait(false);
                await Connection.SendAsync(datagram.Memory.Slice(0, memoryLegth)).ConfigureAwait(false);
            }
        }
    }
}
