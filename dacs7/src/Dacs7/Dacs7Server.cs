// Copyright (c) Benjamin Proemmer. All rights reserved.
// See License in the project root for license information.

using Dacs7.Communication;
using Dacs7.Communication.Socket;
using Dacs7.DataProvider;
using Dacs7.Protocols;
using Dacs7.Protocols.Rfc1006;
using Dacs7.Protocols.SiemensPlc;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Dacs7
{

    public sealed partial class Dacs7Server : IServerSessionHost
    {
        private Dictionary<string, ReadItem> _registeredTags = new();
        private Dacs7ConnectionState _state = Dacs7ConnectionState.Closed;
        private readonly ILogger? _logger;
        private readonly ILoggerFactory _loggerFactory;
        private readonly IPlcDataProvider _provider;
        private readonly List<ProtocolHandler> _handler = new();
        private readonly object _handlerLock = new();
        private readonly ConcurrentDictionary<ProtocolHandler, TaskCompletionSource<bool>> _sessionEnds = new();
        private ServerSocketConfiguration _serverConfig;
        private readonly object _alarmSubscriptionLock = new();
        private IPlcAlarmProvider _alarmProvider;
        private bool _alarmSubscribed;
        private int _streamSessionCount;

        internal ProtocolHandler ProtocolHandler { get; private set; }
        internal Dictionary<string, ReadItem> RegisteredTags => _registeredTags;
        internal SiemensPlcProtocolContext S7Context { get; private set; }

        /// <summary>
        /// The default address the server listens on, if no other address is given.
        /// </summary>
        public const string DefaultBindAddress = "127.0.0.1";

        /// <summary>
        /// The local address the server listens on.
        /// </summary>
        public string BindAddress { get; }

        /// <summary>
        /// The port the server listens on.
        /// </summary>
        public int Port { get; }

        /// <summary>
        /// True if the connection is fully applied
        /// </summary>
        public bool IsConnected => ProtocolHandler != null && ProtocolHandler?.ConnectionState == ConnectionState.Opened;

        /// <summary>
        /// True while the server socket is bound and accepting clients.
        /// Use this and not <see cref="IsConnected"/> to check if the server was started,
        /// because a listening server has no plc connection of its own.
        /// </summary>
        public bool IsListening => ProtocolHandler?.IsTransportConnected == true;

        /// <summary>
        /// Maximum number of clients connected at the same time. 0 (the default) means unlimited.
        /// Further connections are closed directly after they were accepted.
        /// </summary>
        public int MaxConnections
        {
            get => _serverConfig.MaxConnections;
            set
            {
                if (_state == Dacs7ConnectionState.Closed)
                {
                    _serverConfig.MaxConnections = value;
                }
                else
                {
                    ThrowHelper.ThrowCouldNotChangeValueWhileConnectionIsOpen(nameof(MaxConnections));
                }
            }
        }

        /// <summary>
        /// Enables tcp keep alive on accepted connections, so connections of clients which vanished
        /// without closing them (e.g. a broken network link) are detected. Disabled by default.
        /// </summary>
        public bool KeepAlive
        {
            get => _serverConfig.KeepAlive;
            set
            {
                if (_state == Dacs7ConnectionState.Closed)
                {
                    _serverConfig.KeepAlive = value;
                }
                else
                {
                    ThrowHelper.ThrowCouldNotChangeValueWhileConnectionIsOpen(nameof(KeepAlive));
                }
            }
        }

        /// <summary>
        /// Maximum Jobs calling
        /// </summary>
        public ushort MaxAmQCalling
        {
            get => S7Context.MaxAmQCalling;
            set
            {
                if (_state == Dacs7ConnectionState.Closed)
                {
                    S7Context.MaxAmQCalling = value;
                }
                else
                {
                    ThrowHelper.ThrowCouldNotChangeValueWhileConnectionIsOpen(nameof(MaxAmQCalling));
                }
            }
        }

        /// <summary>
        /// Maximum Jos waiting for response
        /// </summary>
        public ushort MaxAmQCalled
        {
            get => S7Context.MaxAmQCalled;
            set
            {
                if (_state == Dacs7ConnectionState.Closed)
                {
                    S7Context.MaxAmQCalled = value;
                }
                else
                {
                    ThrowHelper.ThrowCouldNotChangeValueWhileConnectionIsOpen(nameof(MaxAmQCalled));
                }
            }
        }

        /// <summary>
        /// The negotiated pdu size.
        /// </summary>
        public ushort PduSize
        {
            get => S7Context.PduSize;
            set
            {
                if (_state == Dacs7ConnectionState.Closed)
                {
                    S7Context.PduSize = value;
                }
                else
                {
                    ThrowHelper.ThrowCouldNotChangeValueWhileConnectionIsOpen(nameof(PduSize));
                }
            }
        }

        /// <summary>
        /// Provides the block metadata the server reports (get block info, list blocks, list blocks of type).
        /// By default the <see cref="IPlcDataProvider"/> of the server, if it implements <see cref="IPlcBlockInfoProvider"/>.
        /// Without one the server behaves like a plc without blocks: block info is answered with the parameter error
        /// 0xD209 (block not found), the counts are zero and the lists are empty.
        /// </summary>
        public IPlcBlockInfoProvider BlockInfoProvider { get; set; }

        /// <summary>
        /// Provides the alarms the server reports (pending alarm query, alarm indications pushed to clients which
        /// registered for alarm updates, acknowledgements). By default the <see cref="IPlcDataProvider"/> of the server,
        /// if it implements <see cref="IPlcAlarmProvider"/>. Without one there are no pending alarms.
        /// The server handles <see cref="IPlcAlarmProvider.AlarmChanged"/> while it is in use: from
        /// <see cref="ConnectAsync"/> or the first served connection until <see cref="DisconnectAsync"/> or <see cref="Dispose"/>.
        /// </summary>
        public IPlcAlarmProvider AlarmProvider
        {
            get => _alarmProvider;
            set
            {
                lock (_alarmSubscriptionLock)
                {
                    IPlcAlarmProvider old = _alarmProvider;
                    if (old == value)
                    {
                        return;
                    }
                    if (_alarmSubscribed)
                    {
                        if (old != null)
                        {
                            old.AlarmChanged -= OnAlarmChanged;
                        }
                        if (value != null)
                        {
                            value.AlarmChanged += OnAlarmChanged;
                        }
                    }
                    _alarmProvider = value;
                }
            }
        }

        /// <summary>
        /// True while the server handles the alarm changes of its provider.
        /// </summary>
        internal bool IsAlarmProviderSubscribed
        {
            get
            {
                lock (_alarmSubscriptionLock)
                {
                    return _alarmSubscribed && _alarmProvider != null;
                }
            }
        }

        private void SubscribeAlarmProvider()
        {
            lock (_alarmSubscriptionLock)
            {
                if (!_alarmSubscribed)
                {
                    _alarmSubscribed = true;
                    if (_alarmProvider != null)
                    {
                        _alarmProvider.AlarmChanged += OnAlarmChanged;
                    }
                }
            }
        }

        private void UnsubscribeAlarmProvider()
        {
            lock (_alarmSubscriptionLock)
            {
                if (_alarmSubscribed)
                {
                    _alarmSubscribed = false;
                    if (_alarmProvider != null)
                    {
                        _alarmProvider.AlarmChanged -= OnAlarmChanged;
                    }
                }
            }
        }

        /// <summary>
        /// The number of client connections the server currently serves (accepted by its listener or handed over by
        /// <see cref="ServeConnectionAsync(Socket, Rfc1006ConnectionRequest, bool, CancellationToken)"/>).
        /// </summary>
        public int ConnectionCount
        {
            get
            {
                lock (_handlerLock)
                {
                    return _handler.Count;
                }
            }
        }

        /// <summary>
        /// Register to the connection state events
        /// </summary>
        public event ConnectionStateChangedEventHandler ConnectionStateChanged;


        /// <summary>
        /// Constructor of Dacs7Server. The server only listens on the loopback interface (127.0.0.1),
        /// so only clients on the same machine can connect.
        /// Use <see cref="Dacs7Server(string, int, IPlcDataProvider, ILoggerFactory)"/> to listen on the network.
        /// </summary>
        /// <param name="port">The port to listen on.</param>
        /// <param name="provider">The <see cref="IPlcDataProvider"/> which provides the data of the simulated plc.</param>
        /// <param name="loggerFactory">The <see cref="ILoggerFactory"/> used for logging.</param>
        public Dacs7Server(int port, IPlcDataProvider provider, ILoggerFactory loggerFactory = null)
            : this(DefaultBindAddress, port, provider, loggerFactory)
        {
        }

        /// <summary>
        /// Constructor of Dacs7Server with a configurable bind address.
        /// </summary>
        /// <param name="bindAddress">
        /// The local address to listen on. This is an ip address (e.g. 127.0.0.1, 192.168.0.10, ::1), a hostname,
        /// or one of the wildcards "*" and "any" to listen on every interface of the machine.
        /// The server is not authenticated, so everyone who can reach the given address can read and write
        /// the simulated data blocks. Therefore only leave the loopback address if this is intended.
        /// </param>
        /// <param name="port">The port to listen on.</param>
        /// <param name="provider">The <see cref="IPlcDataProvider"/> which provides the data of the simulated plc.</param>
        /// <param name="loggerFactory">The <see cref="ILoggerFactory"/> used for logging.</param>
        public Dacs7Server(string bindAddress, int port, IPlcDataProvider provider, ILoggerFactory loggerFactory = null)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            _logger = loggerFactory?.CreateLogger<Dacs7Client>();
            S7Context = new SiemensPlcProtocolContext();
            BindAddress = string.IsNullOrWhiteSpace(bindAddress) ? DefaultBindAddress : bindAddress.Trim();
            Port = port;
            ProtocolHandler = new ProtocolHandler(InitializeTransport(BindAddress, port), S7Context, UpdateConnectionState, loggerFactory, NewSocketConnected);
            _loggerFactory = loggerFactory;
            _provider = provider;
            BlockInfoProvider = provider as IPlcBlockInfoProvider;
            AlarmProvider = provider as IPlcAlarmProvider;
        }

        /// <summary>
        /// Connect to the plc
        /// </summary>
        /// <returns></returns>
        public Task ConnectAsync()
        {
            SubscribeAlarmProvider();
            return ProtocolHandler?.OpenAsync();
        }

        /// <summary>
        /// Disconnect from the plc
        /// </summary>
        /// <returns></returns>
        public async Task DisconnectAsync()
        {
            // Close the client connections before the listener, because closing the listener
            // closes the accepted sockets underneath the client connections.
            await CloseClientHandlersAsync().ConfigureAwait(false);

            if (ProtocolHandler != null)
            {
                await ProtocolHandler.CloseAsync().ConfigureAwait(false);
            }

            // clients accepted while closing
            await CloseClientHandlersAsync().ConfigureAwait(false);

            UnsubscribeAlarmProvider();
        }

        private async Task CloseClientHandlersAsync()
        {
            // CloseAsync removes the handler from _handler via ClientConnectionStateChanged, so work on a snapshot.
            foreach (ProtocolHandler item in TakeAllHandlers())
            {
                if (item != null)
                {
                    await item.CloseAsync().ConfigureAwait(false);
                    item.Dispose();
                    CompleteSession(item);
                }
            }
        }

        /// <summary>
        /// Dispose the ressources
        /// </summary>
        public void Dispose()
        {
            UnsubscribeAlarmProvider();
            ProtocolHandler?.Dispose();

            foreach (ProtocolHandler item in TakeAllHandlers())
            {
                item.Dispose();
                CompleteSession(item);
            }
        }

        private List<ProtocolHandler> TakeAllHandlers()
        {
            lock (_handlerLock)
            {
                List<ProtocolHandler> handlers = new(_handler);
                _handler.Clear();
                return handlers;
            }
        }

        /// <summary>
        /// Create a readitem for the given tag or reuse an existing one for this tag.
        /// </summary>
        /// <param name="tag">the absolute adress</param>
        /// <returns></returns>
        internal ReadItem RegisteredOrGiven(string tag)
        {
            return _registeredTags.TryGetValue(tag, out ReadItem nodeId) ? nodeId : ReadItem.CreateFromTag(tag);
        }

        /// <summary>
        /// Updates the ReadItem registration (add and/or remove items)
        /// </summary>
        /// <param name="toAdd">add this registrations</param>
        /// <param name="toRemove">remove this registrations</param>
        internal void UpdateRegistration(List<KeyValuePair<string, ReadItem>> toAdd, List<KeyValuePair<string, ReadItem>> toRemove)
        {
            Dictionary<string, ReadItem> origin;
            Dictionary<string, ReadItem> newDict;
            do
            {
                origin = _registeredTags;
                IEnumerable<KeyValuePair<string, ReadItem>> tmp = origin;
                if (toAdd != null)
                {
                    tmp = tmp.Union(toAdd);
                }

                if (toRemove != null)
                {
                    tmp = tmp.Except(toRemove);
                }

                newDict = tmp.ToDictionary(pair => pair.Key, pair => pair.Value);
            } while (Interlocked.CompareExchange(ref _registeredTags, newDict, origin) != origin);
        }

        /// <summary>
        /// Updates the internal connection state, and publish a change to <see cref="ConnectionStateChanged"/>
        /// </summary>
        /// <param name="state">The new connection state</param>
        private void UpdateConnectionState(ProtocolHandler handler, ConnectionState state)
        {
            Dacs7ConnectionState dacs7State = Dacs7ConnectionState.Closed;
            switch (state)
            {
                case ConnectionState.Closed: dacs7State = Dacs7ConnectionState.Closed; break;
                case ConnectionState.PendingOpenTransport: dacs7State = Dacs7ConnectionState.Connecting; break;
                case ConnectionState.TransportOpened: dacs7State = Dacs7ConnectionState.Connecting; break;
                case ConnectionState.PendingOpenPlc: dacs7State = Dacs7ConnectionState.Connecting; break;
                case ConnectionState.Opened: dacs7State = Dacs7ConnectionState.Opened; break;
            }
            if (_state != dacs7State)
            {
                _state = dacs7State;
                //ConnectionStateChanged?.Invoke(this, dacs7State);
            }
        }


        /// <summary>
        /// Serves a client connection which a host accepted itself (instead of the listener of this server, which
        /// does not have to be started for this). The S7 session runs on it like on a connection the listener
        /// accepted: setup communication, read, write and the user data functions, with the providers of this server.
        /// The server owns the socket from now on and closes it when the session ends.
        /// </summary>
        /// <param name="socket">The connected tcp socket.</param>
        /// <param name="connectionRequest">
        /// The connection request the host already read from the socket (e.g. with <see cref="Rfc1006ConnectionRequest.ReadAsync"/>
        /// to decide by TSAP), or null if it is still unread (or was only peeked), then the server reads it itself.
        /// </param>
        /// <param name="connectionConfirmed">
        /// True if the host also sent the connection confirm already, false to let the server confirm the given request.
        /// </param>
        /// <param name="cancellationToken">Closes the connection when it is cancelled.</param>
        /// <returns>A task which completes when the connection is closed (by the client, the server or the token).</returns>
        public Task ServeConnectionAsync(Socket socket, Rfc1006ConnectionRequest connectionRequest = null, bool connectionConfirmed = false, CancellationToken cancellationToken = default)
        {
            if (socket == null)
            {
                throw new ArgumentNullException(nameof(socket));
            }
            return RunSessionAsync(() => CreateSocketTransport(socket), socket.Dispose, connectionRequest, connectionConfirmed, cancellationToken);
        }

        /// <summary>
        /// Serves a client connection on a stream a host connected itself (e.g. a <see cref="NetworkStream"/> of an
        /// accepted connection). Works like <see cref="ServeConnectionAsync(Socket, Rfc1006ConnectionRequest, bool, CancellationToken)"/>,
        /// the server owns the stream from now on and disposes it when the session ends.
        /// </summary>
        /// <param name="stream">The connected stream.</param>
        /// <param name="connectionRequest">The connection request the host already read, or null if the server reads it.</param>
        /// <param name="connectionConfirmed">True if the host also sent the connection confirm already.</param>
        /// <param name="cancellationToken">Closes the connection when it is cancelled.</param>
        /// <returns>A task which completes when the connection is closed.</returns>
        public Task ServeConnectionAsync(Stream stream, Rfc1006ConnectionRequest connectionRequest = null, bool connectionConfirmed = false, CancellationToken cancellationToken = default)
        {
            if (stream == null)
            {
                throw new ArgumentNullException(nameof(stream));
            }
            string identity = $"stream-{Interlocked.Increment(ref _streamSessionCount)}";
            return RunSessionAsync(() => new TcpTransport(new Rfc1006ProtocolContext(), new ClientSocketConfiguration { Hostname = identity }, stream, identity),
                                   stream.Dispose, connectionRequest, connectionConfirmed, cancellationToken);
        }

        private async Task RunSessionAsync(Func<TcpTransport> createTransport,
                                           Action closeConnection,
                                           Rfc1006ConnectionRequest connectionRequest,
                                           bool connectionConfirmed,
                                           CancellationToken cancellationToken)
        {
            ProtocolHandler handler = null;
            Task sessionEnd;
            ConnectionRequestDatagram cr = null;
            try
            {
                cr = connectionRequest?.CreateDatagram();
                TcpTransport transport = createTransport();
                if (cr != null)
                {
                    // before the session starts receiving, so its first answer already uses the frame size of the client
                    transport.ApplyConnectionRequest(cr);
                }

                sessionEnd = StartSession(transport, out handler);
                if (cr != null && !connectionConfirmed)
                {
                    await transport.ConfirmConnectionRequestAsync(cr).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // the session could not be set up: release the connection and the session, then report the error
                _logger?.LogWarning(ex, "Could not set up the session of a handed over connection.");
                if (handler != null)
                {
                    await CloseSessionAsync(handler).ConfigureAwait(false);
                }
                try
                {
                    closeConnection();
                }
                catch (ObjectDisposedException) { }
                throw;
            }
            finally
            {
                cr?.Dispose();
            }

            using (cancellationToken.Register(() => _ = CloseSessionAsync(handler)))
            {
                await sessionEnd.ConfigureAwait(false);
            }
        }

        private void NewSocketConnected(Socket clientSocket)
        {
            StartSession(CreateSocketTransport(clientSocket), out _);
        }

        private static TcpTransport CreateSocketTransport(Socket clientSocket)
        {
            ClientSocketConfiguration config = ClientSocketConfiguration.FromSocket(clientSocket);
            return new TcpTransport(new Rfc1006ProtocolContext(), config, clientSocket);
        }

        /// <summary>
        /// Starts the S7 session on a client connection. Used for the connections of the listener and for the
        /// connections a host hands over, so both behave the same.
        /// </summary>
        /// <returns>A task which completes when the session ended.</returns>
        private Task StartSession(TcpTransport transport, out ProtocolHandler handler)
        {
            SiemensPlcProtocolContext s7Context = new()
            {
                Timeout = S7Context.Timeout,
                PduSize = S7Context.PduSize,
                MaxAmQCalling = S7Context.MaxAmQCalling,
                MaxAmQCalled = S7Context.MaxAmQCalled
            };
            SubscribeAlarmProvider();
            TaskCompletionSource<bool> sessionEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
            handler = new(transport, s7Context, ClientConnectionStateChanged, _loggerFactory, null, _provider, this);
            _sessionEnds[handler] = sessionEnd;
            int count;
            lock (_handlerLock)
            {
                _handler.Add(handler);
                count = _handler.Count;
            }
            if (!handler.IsTransportConnected)
            {
                // the connection ended while the session was set up, before it was registered
                ClientConnectionStateChanged(handler, ConnectionState.Closed);
            }
            _logger?.LogInformation("New client was connected to server, total connection is {connections}", count);
            return sessionEnd.Task;
        }

        private async Task CloseSessionAsync(ProtocolHandler handler)
        {
            try
            {
                await handler.CloseAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Error while closing a client connection.");
            }
            ClientConnectionStateChanged(handler, ConnectionState.Closed);
        }

        private void CompleteSession(ProtocolHandler handler)
        {
            if (_sessionEnds.TryRemove(handler, out TaskCompletionSource<bool> sessionEnd))
            {
                sessionEnd.TrySetResult(true);
            }
        }

        private void ClientConnectionStateChanged(ProtocolHandler handler, ConnectionState state)
        {
            if (state == ConnectionState.Closed)
            {
                bool removed;
                int count;
                lock (_handlerLock)
                {
                    removed = _handler.Remove(handler);
                    count = _handler.Count;
                }

                if (removed)
                {
                    handler.Dispose();
                    _logger?.LogInformation("Client was disconnected from server, total connection is {connections}", count);
                }
                CompleteSession(handler);
            }
        }

        /// <summary>
        /// Pushes an alarm change to every client connection which registered for alarm updates.
        /// </summary>
        private void OnAlarmChanged(object sender, PlcAlarmChangedEventArgs e)
        {
            if (e == null)
            {
                return;
            }
            List<ProtocolHandler> handlers;
            lock (_handlerLock)
            {
                handlers = _handler.Where(h => h.AlarmUpdatesRegistered).ToList();
            }
            foreach (ProtocolHandler handler in handlers)
            {
                // queued synchronously, so every connection gets the changes in the order they were raised
                _ = handler.EnqueueAlarmChange(e);
            }
        }

        /// <summary>
        /// Number of client connections which registered for alarm updates.
        /// </summary>
        internal int AlarmRegisteredConnectionCount
        {
            get
            {
                lock (_handlerLock)
                {
                    return _handler.Count(h => h.AlarmUpdatesRegistered);
                }
            }
        }

        private TcpTransport InitializeTransport(string bindAddress, int port)
        {
            _logger?.LogDebug("Start configuring dacs7 with Socket interface");
            _serverConfig = new ServerSocketConfiguration
            {
                Hostname = bindAddress,
                ServiceName = port
            };
            TcpTransport transport = new(
                new Rfc1006ProtocolContext
                {
                    //DestTsap = Rfc1006ProtocolContext.CalcRemoteTsap((ushort)connectionType, rack, slot),
                },
                _serverConfig
            );
            _logger?.LogDebug("Transport-Configuration: {0}.", transport.Configuration);
            return transport;
        }
    }
}
