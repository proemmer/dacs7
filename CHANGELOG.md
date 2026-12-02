# Changelog

## 2.3.4

The library code is unchanged compared with the 2.3.3 on nuget.org. The new number exists because an earlier, different build (2026-10-05, without the user data functions of the server) was published as 2.3.3 on a development feed. Use 2.3.4 instead of 2.3.3.

### Build only

- A release goes to the `public` and the `dev` feed with the same package files, keeps them as the artifact `packages` of the run, and fails when one of the feeds already holds the version.
- CI builds from master are prereleases again: `<prefix>-<build>` (for example `2.3.3-1234`), no longer the plain release version. `Dacs7.csproj` sets `VersionPrefix` instead of `Version`, so `--version-suffix` takes effect. A release bumps `VersionPrefix`.

## 2.3.3

### Server (`Dacs7Server`)

- **The server answers user data requests.** Before, they were not dispatched at all, so a client asking for block info or alarms ran into a timeout. The requests are answered in every connection state, also without a preceding setup communication, because some alarm clients send them directly after the RFC1006 handshake.
- **Block functions: get block info, list blocks (counts) and list blocks of type**, with the data of the new optional `IPlcBlockInfoProvider` (`Dacs7Server.BlockInfoProvider`). An unknown block is answered with the parameter error `0xD209` like a PLC; without a provider the server has no blocks. A block list larger than the PDU is sent in parts which the client fetches with follow-up requests. `PlcBlockInfo` has public setters now, so a provider can return it.
- **Alarms: pending alarm query (cpu function `0x13`), registration for alarm updates (`0x02`), alarm indications pushed to the registered connections (ALARM_S `0x12`, ALARM_SQ `0x11`, acknowledge `0x0c`) and acknowledgements of clients (`0x0b`)**, with the data of the new optional `IPlcAlarmProvider` (`Dacs7Server.AlarmProvider`, event `AlarmChanged`, `GetPendingAlarmsAsync`, `AcknowledgeAsync`). `SimulationPlcAlarmProvider` keeps alarms in memory (`Raise`, `Clear`). A pending alarm list larger than the PDU is sent in parts. The answers follow the layout the dacs7 client reads and the fixed offsets of raw alarm clients (both the coming and the going part of a pending alarm are always sent, an entry starts with its length).
- If the `IPlcDataProvider` of the server also implements `IPlcBlockInfoProvider` or `IPlcAlarmProvider`, it is used for it.
- **New `Dacs7Server.ServeConnectionAsync(Socket | Stream, Rfc1006ConnectionRequest, connectionConfirmed, CancellationToken)`** serves a connection a host accepted itself; the listener of the server does not have to run. The host can read the connection request first (`Rfc1006ConnectionRequest.ReadAsync`, or `TryParse` on peeked bytes) to decide by TSAP (`SourceTsap`, `DestinationTsap`, `ConnectionType`, `Rack`, `Slot`, `TpduSize`), and either let the server confirm it or confirm it itself. Connections of the listener and handed over connections use the same session code. The returned task completes when the connection is closed.
- **New `Dacs7Server.ConnectionCount`.**
- **All sends of a served connection are serialized** (setup, read and write answers, user data answers and pushed indications), so an alarm indication can not interleave with a read response. The indications of one connection are sent in the order the provider raised them; `SimulationPlcAlarmProvider` raises `AlarmChanged` inside its lock.
- **The server handles `AlarmChanged` of its alarm provider only while it is in use** (from `ConnectAsync` or the first served connection until `DisconnectAsync` or `Dispose`).
- **An associated value longer than `PlcAlarmState.MaxAssociatedValueLength` (108 bytes) is not sent**: the alarm is left out of the pending alarms and not pushed, which is logged. A malformed user data request and a follow-up request with an unknown sequence number are answered with an error (0x8104, 0x011C); unfetched answer parts are dropped after 60 s. At most 4 user data requests of a connection are handled at the same time.
- **A served connection which ends before a setup communication is released.** Before, it stayed in the list of client connections until the server stopped, because its state never left "closed".
- **The address the server listens on can be configured.** `new Dacs7Server(bindAddress, port, provider)` takes an ip address, a hostname, or the wildcards `*` and `any` to listen on every interface. Before, the server always listened on `127.0.0.1`, so only clients on the same machine could reach the simulated PLC and there was no way to change it.
  The default is unchanged: `new Dacs7Server(port, provider)` still listens on `127.0.0.1` only. The server is not authenticated, everyone who can reach it can read and write the simulated data blocks, so leaving the loopback interface has to be an explicit decision.
- **A server which listens on all interfaces serves IPv4 and IPv6 clients** (dual mode, where the platform supports it). An IPv6 address can also be given directly.
- **Starting on a port which is already in use fails with `Dacs7NotConnectedException` and names the endpoint.** Before, the error was swallowed and the socket was put into listening state without a binding, which on unix silently binds a random port on every interface.
- **A server can be started again after it was stopped.** Before, `ConnectAsync` after a `DisconnectAsync` returned without doing anything and the server was not listening, without any error.
- **New `Dacs7Server.IsListening`, `BindAddress` and `Port`.** Use `IsListening` to check whether the server was started; `IsConnected` refers to the PLC connection of a client and is always false for a server. `IsConnected` itself is deliberately unchanged, because code which polls it (`while (!IsConnected)`) or guards a stop with it would change its behaviour.
- **A listening server no longer sends an RFC1006 connection request into its own listening socket.** Every accepted client socket does its own handshake. The send could never be transmitted, it only produced a failed send on each start.
- **New `Dacs7Server.MaxConnections`** (0, unlimited, by default), which is worth setting when the server does not listen on the loopback interface. Connections above the limit are closed directly after they were accepted.
- **New `Dacs7Server.KeepAlive`** (off by default), which enables TCP keep alive on accepted connections, so clients which vanished without closing the connection are detected.
- **The list of accepted client sockets is guarded by a lock.** It was written by the accept loop while it was read and cleared by the thread closing the server.
- **The `serve` command of `Dacs7Cli` has a `-b | --bind` option**, and it prints "Started serving" after the server actually started, not before. Its `--tags` option is now `-g`, because `-t` was taken by `--trace`.

### Client

- **An IPv6 PLC or server can be reached.** The client created an IPv4 socket in every case, and the address of a PLC was split on the first colon, so an IPv6 address could not even be written down. An IPv6 address is now given in brackets (`[::1]:102,0,2`), a bare address without parameters is accepted as well, and the socket uses the address family of the target. For an IPv4 target, including a hostname which resolves to IPv4, nothing changes.
- **`ClientSocketConfiguration.FromSocket` reports the keep alive state of the socket.** It read the option from the wrong socket level and reported `true` in every case, because it only checked the returned object for null.

### Build

- **The package declares its licence as the SPDX expression `Apache-2.0`.** Before, the nuspec carried only the deprecated licence URL, which licence scanners and SBOM tools cannot read. The licence itself is unchanged.
- **The library compiles with C# 13 and later.** `Converter.ToBinString` and `Converter.ToHexString` called `Enumerable.Reverse` through a `byte[]`, which resolves to the (void returning) span overload since C# 13, so the build failed with the current SDKs.

## 2.3.0

This release changes behaviour only where 2.2.7 failed or returned wrong data. Every read and write that worked with 2.2.7 sends exactly the same requests to the PLC as before.

### Client

- **Arrays of INT, WORD, DINT, DWORD, REAL, LINT and LWORD are sized in bytes.** The size of such an array was counted in elements instead of bytes. As a result:
  - Reads and writes larger than a PDU were not split correctly and failed with an exception.
  - Requests that exceeded the PDU were rejected by the PLC (error class 0x85). A write like that also made the PLC close the connection.
  
  Now these items are split into parts that fit into the PDU.
- **If one part of a split item fails, the item reports the error.** Before, the return code of the last part was used.
- **New tag types:** `li` (LINT), `si` (SINT), `ws` (WSTRING) and `wc` (WCHAR). Before, these tags could not be parsed.
- **`lw` (LWORD) works.** Before, every LWORD access failed.
- **LINT and LWORD arrays return all 8 bytes of each element.**
- **WSTRING (`PlcEncoding.Unicode` strings) reads and writes work.**
  - Reads return only the actual characters.
  - Writes set the maximum length correctly.
  - `ReadItem.NumberOfItems` of a WSTRING now counts its 4 header bytes as 2 items of 2 bytes, instead of 4 items.
- **`WriteItem.CreateChild` takes the length in items, as documented.** It sliced the data in bytes before.
- **Messages larger than the negotiated TPDU size are sent in several fragments, and fragmented messages are reassembled.** Before, only the first fragment was sent, and reassembling threw an exception.
- **A connection that breaks while a fragmented message is received no longer blocks the client from reconnecting.** Before, every later connect of that client instance failed.
- **Alarm updates are registered again after a reconnect.** Before, the client kept the registration of the old connection, and subscriptions waited forever.

### Server (`Dacs7Server`)

- **The negotiated PDU size and number of parallel jobs of the communication setup are used.** Before, the values the client requested were used.
- **Read and write jobs which do not fit into the negotiated PDU are rejected like a PLC does**, with an ack with error class 0x85. Before, they were answered.

## 2.2.7

Bugfix release. No public API was removed or renamed, and the client's behaviour is unchanged except for the bugs fixed below.

**Strong name:** the assemblies are public signed with the public key of the original key pair. They keep the identity of the previous packages (`PublicKeyToken=3d20fc192b993b99`), so references compiled against older versions still bind. .NET Core and .NET 5+ do not check strong name signatures. .NET Framework applications running in full trust load the assemblies as well, because they skip the verification by default (strong name bypass). Public signed assemblies cannot be installed into the GAC, and they do not load if strong name bypass is disabled on the machine.

### Client

- **Replies split across TCP reads no longer corrupt the connection.** Before, after a reply arrived in more than one TCP read, the following replies on that connection were parsed from stale data and ran into timeouts until the connection was dropped. This mostly affected VPN/WAN links and many parallel jobs. On a LAN, where replies arrive complete, the receive loop behaves exactly as before.
- **`ConnectAsync` no longer times out now and then when the PLC answers very fast.** The client now updates its connection state before it sends the connection request, not after. Otherwise a fast connection confirm could arrive first, get ignored, and `ConnectAsync` ran into its timeout (about 1 in 100 connects under load).
- **A connection confirm with an unknown parameter no longer hangs the receive thread.** Unknown COTP parameters are now skipped. Before, the parser looped forever at 100% CPU.
- **`ReadBlocksOfTypeAsync` now returns the last block of the list, and `ReadBlocksCountAsync` now returns the count of the last block type in the reply.** Both parsers stopped one entry early. An unknown block type in the count reply no longer shifts the parsing of the following entries.
- Fixed a `NullReferenceException` when an ack for an alarm indication subscription is received.

### Server (`Dacs7Server`)

- **Bit requests.**
  - `RequestItem.TransportSize` is now public, so data providers can distinguish bit requests from byte requests. For a bit request, `Offset` is the bit address (byte offset * 8 + bit number).
  - `RequestItem.ToTag()` now renders bit requests as bit tags. For example, a request for bit 3 of byte 2 becomes `DB100.2,x3,1`; before it was `DB100.19,B,1`. Other requests render as before. This also fixes bit access through `RelayPlcDataProvider`.
- **Connections accepted under load are no longer dropped.** A client's connection request could be processed before the connection was fully set up, so the connection confirm was never sent.
- **A connection that fails during setup is closed and logged as a warning.** It no longer stops the server from accepting further connections.
- **`DisconnectAsync` no longer throws "Collection was modified".** The list of client connections is now synchronized. On stop, the client connections are closed before the listener.
- **Stopping the server no longer logs `Critical` or `Error`.**
- **The server no longer tries to reconnect to clients which disconnected, and closes their connection.** Before, it kept dialing the client's old address and port every 5 seconds, even after the server was stopped.
- **The server always answers read, write and communication setup jobs.** If the data provider throws, or returns a different number of results than requested, every item is answered with `HardwareFault` and the error is logged. Before, the client got no answer and ran into its timeout.
- **A connection request with an unknown parameter is now accepted.** The unknown COTP parameter is skipped. Before, it hung the server's receive thread.

## 2.2.6

- read item size calculation bug fixed
- Server bithandling fixed
- Added Handling of ACKDatagram (e.g. in case of Putget deactivated)
- removed snap7 testserver
