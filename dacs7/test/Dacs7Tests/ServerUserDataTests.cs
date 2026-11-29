using Dacs7.Alarms;
using Dacs7.DataProvider;
using Dacs7.Domain;
using Dacs7.Metadata;
using Dacs7.ReadWrite;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Dacs7.Tests
{
    /// <summary>
    /// The user data functions of the server (block functions and alarms), tested with the dacs7 client,
    /// and serving a connection a host accepted itself.
    /// </summary>
    public class ServerUserDataTests
    {
        private const string Localhost = "127.0.0.1";
        private static readonly TimeSpan _wait = TimeSpan.FromSeconds(10);

        #region blocks

        [Fact]
        public async Task ServerAnswersBlockInfo()
        {
            int port = GetFreePort();
            TestBlockProvider blocks = new();
            blocks.Add(PlcBlockType.Db, 7, info =>
            {
                info.Author = "INSITE";
                info.Family = "SIM";
                info.Name = "DATA";
                info.BlockLanguage = PlcBlockLanguage.Db;
                info.BlockFlags = PlcBlockAttributes.Linked;
                info.LengthLoadMemory = 1234;
                info.LocalDataSize = 0;
                info.CodeSize = 100;
                info.SSBLength = 20;
                info.ADDLength = 6;
                info.VersionHeaderMajor = 1;
                info.VersionHeaderMinor = 2;
                info.Checksum = 0xBEEF;
                info.LastCodeChange = new DateTime(2024, 5, 6, 7, 8, 9, 10);
                info.LastInterfaceChange = new DateTime(2023, 1, 2, 3, 4, 5, 0);
            });

            await WithServerAndClientAsync(port, s => s.BlockInfoProvider = blocks, async (server, client) =>
            {
                IPlcBlockInfo info = await client.ReadBlockInfoAsync(PlcBlockType.Db, 7);
                Assert.Equal(7, info.BlockNumber);
                Assert.Equal("INSITE", info.Author);
                Assert.Equal("SIM", info.Family);
                Assert.Equal("DATA", info.Name);
                Assert.Equal(PlcBlockLanguage.Db, info.BlockLanguage);
                Assert.Equal(PlcSubBlockType.Db, info.SubBlockType);
                Assert.Equal((uint)1234, info.LengthLoadMemory);
                Assert.Equal(100, info.CodeSize);
                Assert.Equal(20, info.SSBLength);
                Assert.Equal(6, info.ADDLength);
                Assert.Equal(1, info.VersionHeaderMajor);
                Assert.Equal(2, info.VersionHeaderMinor);
                Assert.Equal(0xBEEF, info.Checksum);
                Assert.Equal(new DateTime(2024, 5, 6, 7, 8, 9, 10), info.LastCodeChange);
                Assert.Equal(new DateTime(2023, 1, 2, 3, 4, 5, 0), info.LastInterfaceChange);
            });
        }

        [Fact]
        public async Task UnknownBlockIsAnsweredLikeAPlc()
        {
            int port = GetFreePort();
            byte[] answer = null;
            await WithServerAndClientAsync(port, s => s.BlockInfoProvider = new TestBlockProvider(), async (server, client) =>
            {
                // the dacs7 client reports the "block not found" answer (0xD209) of a plc as an empty block info
                IPlcBlockInfo info = await client.ReadBlockInfoAsync(PlcBlockType.Fb, 99);
                Assert.Equal(0, info.BlockNumber);
                Assert.True(string.IsNullOrEmpty(info.Name));
            });

            // the error code itself, read raw
            int rawPort = GetFreePort();
            Dacs7Server raw = new(rawPort, new SimulationPlcDataProvider());
            await raw.ConnectAsync();
            try
            {
                using TcpClient tcp = await RawConnectAsync(rawPort);
                NetworkStream stream = tcp.GetStream();
                await SendS7Async(stream, BuildUserDataRequest(0x43, 0x03, 0x0010, new byte[] { 0x30, 0x41, 0x30, 0x30, 0x30, 0x30, 0x31, 0x41 }));
                answer = await ReceiveS7Async(stream);
            }
            finally
            {
                await raw.DisconnectAsync();
            }
            Assert.Equal(0x07, answer[1]); // user data
            Assert.Equal(0x0010, BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(4)));
            Assert.Equal(0x83, answer[15]); // response, block functions
            Assert.Equal(0xD209, BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(20))); // block not found
        }

        [Fact]
        public async Task ServerAnswersBlockCountAndListIncludingFollowUps()
        {
            int port = GetFreePort();
            TestBlockProvider blocks = new();
            for (int i = 1; i <= 300; i++)
            {
                blocks.Add(PlcBlockType.Db, i, info => info.BlockLanguage = PlcBlockLanguage.Db);
            }
            blocks.Add(PlcBlockType.Ob, 1, info => info.BlockLanguage = PlcBlockLanguage.Scl);
            blocks.Add(PlcBlockType.Fc, 10, info => info.BlockLanguage = PlcBlockLanguage.Kop);
            blocks.Add(PlcBlockType.Fc, 11, info => info.BlockLanguage = PlcBlockLanguage.Fup);

            await WithServerAndClientAsync(port, s => s.BlockInfoProvider = blocks, async (server, client) =>
            {
                IPlcBlocksCount counts = await client.ReadBlocksCountAsync();
                Assert.Equal(300, counts.Db);
                Assert.Equal(1, counts.Ob);
                Assert.Equal(2, counts.Fc);
                Assert.Equal(0, counts.Fb);

                // 300 entries of 4 bytes do not fit into a pdu of 480, so the client fetches the rest
                List<IPlcBlock> dbs = (await client.ReadBlocksOfTypeAsync(PlcBlockType.Db)).ToList();
                Assert.Equal(Enumerable.Range(1, 300), dbs.Select(b => b.Number));
                Assert.All(dbs, b => Assert.Equal("DB", b.Language));

                List<IPlcBlock> fcs = (await client.ReadBlocksOfTypeAsync(PlcBlockType.Fc)).ToList();
                Assert.Equal(new[] { 10, 11 }, fcs.Select(b => b.Number));
                Assert.Empty(await client.ReadBlocksOfTypeAsync(PlcBlockType.Sfb));
            }, pduSize: 480);
        }

        [Fact]
        public async Task ServerWithoutBlockProviderHasNoBlocks()
        {
            int port = GetFreePort();
            await WithServerAndClientAsync(port, s => { }, async (server, client) =>
            {
                IPlcBlocksCount counts = await client.ReadBlocksCountAsync();
                Assert.Equal(0, counts.Db);
                Assert.Empty(await client.ReadBlocksOfTypeAsync(PlcBlockType.Db));
                Assert.Equal(0, (await client.ReadBlockInfoAsync(PlcBlockType.Db, 1)).BlockNumber);
            });
        }

        #endregion

        #region alarms

        [Fact]
        public async Task ServerAnswersPendingAlarms()
        {
            int port = GetFreePort();
            SimulationPlcAlarmProvider alarms = new();
            DateTime coming = new(2026, 3, 4, 5, 6, 7, 120);
            alarms.Raise(0x60000001, AlarmMessageType.AlarmS, new byte[] { 0x12, 0x34 }, coming);
            alarms.Raise(0x60000002, AlarmMessageType.AlarmSQ, null, coming);
            alarms.Raise(0x60000003, AlarmMessageType.AlarmSQ, new byte[] { 0x00, 0x00, 0x01, 0x02 }, coming);
            alarms.Clear(0x60000003, coming.AddSeconds(5)); // gone, not yet acknowledged: still pending

            await WithServerAndClientAsync(port, s => s.AlarmProvider = alarms, async (server, client) =>
            {
                List<IPlcAlarm> pending = (await client.ReadPendingAlarmsAsync()).OrderBy(a => a.MsgNumber).ToList();
                Assert.Equal(3, pending.Count);

                IPlcAlarm first = pending[0];
                Assert.Equal((uint)0x60000001, first.MsgNumber);
                Assert.Equal((ushort)0x0001, first.Id);
                Assert.Equal(AlarmMessageType.AlarmS, first.AlarmType);
                Assert.True(first.IsComing);
                Assert.Equal(1, first.AckStateComing); // ALARM_S is acknowledged implicitly
                Assert.Equal(new byte[] { 0x12, 0x34 }, first.Coming.AssotiatedValues.Data.ToArray());
                Assert.Equal(new DateTime(2026, 3, 4, 5, 6, 7), Truncate(first.Coming.Timestamp));

                IPlcAlarm second = pending[1];
                Assert.True(second.IsComing);
                Assert.Equal(0, second.AckStateComing);
                Assert.Equal(0, second.Coming.AssotiatedValues.Length);

                IPlcAlarm third = pending[2];
                Assert.True(third.IsGoing);
                Assert.Equal(0, third.AckStateGoing);
                Assert.Equal(new byte[] { 0x00, 0x00, 0x01, 0x02 }, third.Coming.AssotiatedValues.Data.ToArray());
                Assert.Equal(new DateTime(2026, 3, 4, 5, 6, 12), Truncate(third.Going.Timestamp));
            });
        }

        [Fact]
        public async Task ManyPendingAlarmsAreFetchedWithFollowUps()
        {
            int port = GetFreePort();
            SimulationPlcAlarmProvider alarms = new();
            for (uint i = 1; i <= 60; i++)
            {
                alarms.Raise(0x60000000 + i, AlarmMessageType.AlarmS, new byte[] { 0x00, (byte)i });
            }

            await WithServerAndClientAsync(port, s => s.AlarmProvider = alarms, async (server, client) =>
            {
                List<IPlcAlarm> pending = (await client.ReadPendingAlarmsAsync()).ToList();
                Assert.Equal(Enumerable.Range(1, 60).Select(i => (uint)(0x60000000 + i)), pending.Select(a => a.MsgNumber).OrderBy(n => n));
                Assert.All(pending, a => Assert.Equal((byte)a.Id, a.Coming.AssotiatedValues.Data.Span[1]));
            });
        }

        [Fact]
        public async Task ServerWithoutAlarmProviderHasNoPendingAlarms()
        {
            int port = GetFreePort();
            await WithServerAndClientAsync(port, s => { }, async (server, client) =>
            {
                Assert.Empty(await client.ReadPendingAlarmsAsync());
            });
        }

        [Fact]
        public async Task SubscribedClientReceivesAlarmIndications()
        {
            int port = GetFreePort();
            SimulationPlcAlarmProvider alarms = new();
            await WithServerAndClientAsync(port, s => s.AlarmProvider = alarms, async (server, client) =>
            {
                using AlarmSubscription subscription = client.CreateAlarmSubscription();
                using CancellationTokenSource cts = new(_wait);

                Task<AlarmUpdateResult> receive = subscription.ReceiveAlarmUpdatesAsync(cts.Token);
                await WaitUntilAsync(() => server.AlarmRegisteredConnectionCount == 1);

                DateTime coming = new(2026, 11, 28, 10, 11, 12, 0);
                alarms.Raise(0x60000010, AlarmMessageType.AlarmS, new byte[] { 0x00, 0x2A }, coming);
                AlarmUpdateResult result = await receive;
                IPlcAlarm alarm = Assert.Single(result.Alarms);
                Assert.Equal((uint)0x60000010, alarm.MsgNumber);
                Assert.Equal(AlarmMessageType.AlarmS, alarm.AlarmType);
                Assert.True(alarm.IsComing);
                Assert.Equal(new byte[] { 0x00, 0x2A }, alarm.Coming.AssotiatedValues.Data.ToArray());
                Assert.Equal(coming, Truncate(alarm.Coming.Timestamp));

                alarms.Clear(0x60000010, coming.AddSeconds(1));
                result = await subscription.ReceiveAlarmUpdatesAsync(cts.Token);
                alarm = Assert.Single(result.Alarms);
                Assert.True(alarm.IsGoing);
                Assert.Equal(coming.AddSeconds(1), Truncate(alarm.Going.Timestamp));
            });
        }

        [Fact]
        public async Task AcknowledgeReachesProviderAndSubscribers()
        {
            int port = GetFreePort();
            SimulationPlcAlarmProvider alarms = new();
            await WithServerAndClientAsync(port, s => s.AlarmProvider = alarms, async (server, client) =>
            {
                using AlarmSubscription subscription = client.CreateAlarmSubscription();
                using CancellationTokenSource cts = new(_wait);
                Task<AlarmUpdateResult> receive = subscription.ReceiveAlarmUpdatesAsync(cts.Token);
                await WaitUntilAsync(() => server.AlarmRegisteredConnectionCount == 1);

                alarms.Raise(0x60000020, AlarmMessageType.AlarmSQ);
                IPlcAlarm coming = Assert.Single((await receive).Alarms);
                Assert.Equal(AlarmMessageType.AlarmSQ, coming.AlarmType);
                Assert.Equal(0, coming.AckStateComing);

                IReadOnlyList<bool> results = await client.ProtocolHandler.AcknowledgeAlarmsAsync(new[] { (0x60000020u, true, false), (0x60000099u, true, false) });
                Assert.Equal(new[] { true, false }, results); // the second one is unknown

                IPlcAlarm ack = Assert.Single((await subscription.ReceiveAlarmUpdatesAsync(cts.Token)).Alarms);
                Assert.True(ack.IsAck);
                Assert.Equal((uint)0x60000020, ack.MsgNumber);
                Assert.Equal(1, ack.AckStateComing);

                PlcAlarmState state = Assert.Single(await alarms.GetPendingAlarmsAsync());
                Assert.True(state.ComingAcknowledged);
            });
        }

        [Fact]
        public async Task UnsubscribedClientReceivesNoIndications()
        {
            int port = GetFreePort();
            SimulationPlcAlarmProvider alarms = new();
            await WithServerAndClientAsync(port, s => s.AlarmProvider = alarms, async (server, client) =>
            {
                // the client reads, but did not register for alarm updates
                Assert.Empty(await client.ReadPendingAlarmsAsync());
                alarms.Raise(0x60000030);
                Assert.Equal(0, server.AlarmRegisteredConnectionCount);
                Assert.Single(await client.ReadPendingAlarmsAsync());
            });
        }

        #endregion

        #region raw frames of the ICON S7AlarmServer client

        /// <summary>
        /// The ICON S7AlarmServer sends its user data requests directly after the rfc1006 handshake (no setup
        /// communication), with fixed pdu references, and reads the answers at fixed offsets. This replays its requests.
        /// </summary>
        [Fact]
        public async Task RawAlarmClientWithoutSetupCommunicationIsServed()
        {
            int port = GetFreePort();
            SimulationPlcAlarmProvider alarms = new();
            DateTime coming = new(2026, 11, 28, 8, 9, 10, 0);
            alarms.Raise(0x60000041, AlarmMessageType.AlarmS, new byte[] { 0x01, 0x02 }, coming);
            Dacs7Server server = new(port, new SimulationPlcDataProvider()) { AlarmProvider = alarms };
            await server.ConnectAsync();
            try
            {
                using TcpClient tcp = await RawConnectAsync(port);
                NetworkStream stream = tcp.GetStream();

                // register callback: pdu reference 1536, data 86 00 "asmess" 00 00 09 00
                await SendS7Async(stream, BuildUserDataRequest(0x44, 0x02, 1536, new byte[] { 0x86, 0x00, 0x61, 0x73, 0x6d, 0x65, 0x73, 0x73, 0x00, 0x00, 0x09, 0x00 }));
                byte[] register = await ReceiveS7Async(stream);
                Assert.Equal(0x84, register[15]);
                Assert.Equal(0x02, register[16]);
                Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(register.AsSpan(20)));

                // pending alarms: pdu reference 1536, data 00 01 12 08 1a 00 01 34 00 00 00 04
                await SendS7Async(stream, BuildUserDataRequest(0x44, 0x13, 1536, new byte[] { 0x00, 0x01, 0x12, 0x08, 0x1a, 0x00, 0x01, 0x34, 0x00, 0x00, 0x00, 0x04 }));
                byte[] pending = await ReceiveS7Async(stream);
                Assert.Equal(0x13, pending[16]);
                // data part as the ICON wrapper sees it: after the header (10) and the parameter (12)
                byte[] b = pending.Skip(22).ToArray();
                int szlLength = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(2));
                byte[] sslData = b.Skip(4).Take(szlLength).Skip(6).ToArray();
                int entryLength = BitConverter.ToUInt16(sslData, 0); // little endian, like the wrapper reads it
                Assert.Equal(sslData.Length, entryLength + 2);
                Assert.Equal(0x60000041u, BinaryPrimitives.ReadUInt32BigEndian(sslData.AsSpan(4))); // msg number at 4
                Assert.Equal(0x01, sslData[8]);  // coming at 8
                Assert.Equal(0x01, sslData[11]); // acknowledged at 11
                Assert.Equal(0x10, sslData[23]); // 16 bit associated value
                Assert.Equal(0x0102, BinaryPrimitives.ReadUInt16BigEndian(sslData.AsSpan(24)));
                Assert.Equal(new byte[] { 0x26, 0x11, 0x28, 0x08, 0x09, 0x10 }, sslData.Skip(12).Take(6).ToArray()); // timestamp at 12

                // an indication is pushed to the registered connection
                alarms.Raise(0x60000042, AlarmMessageType.AlarmS, new byte[] { 0x00, 0x00, 0x00, 0x07 }, coming);
                byte[] push = await ReceiveS7Async(stream);
                Assert.Equal(0x07, push[1]);
                Assert.Equal(0x04, push[15]); // push, cpu functions
                Assert.Equal(0x12, push[16]); // ALARM_S
                int headerLength = 10 + BinaryPrimitives.ReadUInt16BigEndian(push.AsSpan(6));
                byte[] pb = push.Skip(headerLength).ToArray();
                byte[] update = pb.Skip(4).Take(BinaryPrimitives.ReadUInt16BigEndian(pb.AsSpan(2))).ToArray();
                Assert.Equal(0x60000042u, BinaryPrimitives.ReadUInt32BigEndian(update.AsSpan(14))); // msg number at 14
                Assert.Equal(0x01, update[18]); // coming at 18
                Assert.Equal(0x01, update[21]); // acknowledged at 21
                Assert.Equal(0x20, update[25]); // 32 bit associated value
                Assert.Equal(7u, BinaryPrimitives.ReadUInt32BigEndian(update.AsSpan(26)));

                // unregister: pdu reference 2304
                await SendS7Async(stream, BuildUserDataRequest(0x44, 0x02, 2304, new byte[] { 0x86, 0x00, 0x61, 0x73, 0x6d, 0x65, 0x73, 0x73, 0x00, 0x00, 0x08, 0x00 }));
                await ReceiveS7Async(stream);
                Assert.Equal(0, server.AlarmRegisteredConnectionCount);
            }
            finally
            {
                await server.DisconnectAsync();
            }
            Assert.Equal(0, server.ConnectionCount);
        }

        #endregion

        #region connections handed over by a host

        [Fact]
        public async Task HostHandsOverStreamAfterReadingTheConnectionRequest()
        {
            int port = GetFreePort();
            SimulationPlcDataProvider data = new();
            data.Register(PlcArea.DB, 10, 1);
            Dacs7Server server = new(port, data) { BlockInfoProvider = new TestBlockProvider().Add(PlcBlockType.Db, 1, i => i.Name = "DB1") };
            TcpListener listener = new(IPAddress.Loopback, port);
            listener.Start();
            Dacs7Client client = new($"{Localhost}:{port},0,1", PlcConnectionType.Pg, 5000);
            try
            {
                Task<TcpClient> accept = listener.AcceptTcpClientAsync();
                Task connect = client.ConnectAsync();
                TcpClient accepted = await accept;
                NetworkStream stream = accepted.GetStream();

                // the host decides by tsap before it hands the connection over (the server does not listen)
                Rfc1006ConnectionRequest cr = await Rfc1006ConnectionRequest.ReadAsync(stream);
                Assert.Equal(1, cr.ConnectionType); // PG
                Assert.Equal(0, cr.Rack);
                Assert.Equal(1, cr.Slot);
                Assert.Equal(new byte[] { 0x01, 0x01 }, cr.DestinationTsap.ToArray());
                Assert.Equal(1024, cr.TpduSize);
                Assert.False(server.IsListening);

                Task session = server.ServeConnectionAsync(stream, cr);
                await connect;

                Assert.Equal(ItemResponseRetValue.Success, (await client.WriteAsync(new KeyValuePair<string, object>("DB1.2,b", (byte)0x42))).Single());
                Assert.Equal((byte)0x42, (byte)(await client.ReadAsync("DB1.2,b")).Single().Value);
                Assert.Equal("DB1", (await client.ReadBlockInfoAsync(PlcBlockType.Db, 1)).Name);
                Assert.Equal(1, server.ConnectionCount);

                await client.DisconnectAsync();
                await AssertCompletesAsync(session);
                Assert.Equal(0, server.ConnectionCount);
            }
            finally
            {
                await client.DisconnectAsync();
                listener.Stop();
                await server.DisconnectAsync();
            }
        }

        [Fact]
        public async Task HostHandsOverSocketWithUnreadConnectionRequestAndCancelsIt()
        {
            int port = GetFreePort();
            SimulationPlcDataProvider data = new();
            data.Register(PlcArea.DB, 10, 1);
            Dacs7Server server = new(port, data);
            TcpListener listener = new(IPAddress.Loopback, port);
            listener.Start();
            Dacs7Client client = new($"{Localhost}:{port},0,2", PlcConnectionType.Pg, 5000);
            using CancellationTokenSource cts = new();
            try
            {
                Task<Socket> accept = listener.AcceptSocketAsync();
                Task connect = client.ConnectAsync();
                Socket socket = await accept;

                // peek the connection request, the server reads it itself
                byte[] peek = new byte[64];
                int peeked = 0;
                Rfc1006ConnectionRequest cr = null;
                for (int i = 0; i < 100 && !Rfc1006ConnectionRequest.TryParse(peek.AsSpan(0, peeked), out cr); i++)
                {
                    await Task.Delay(20);
                    peeked = socket.Receive(peek, SocketFlags.Peek);
                }
                Assert.NotNull(cr);
                Assert.Equal(2, cr.Slot);

                Task session = server.ServeConnectionAsync(socket, cancellationToken: cts.Token);
                await connect;
                Assert.Equal(ItemResponseRetValue.Success, (await client.WriteAsync(new KeyValuePair<string, object>("DB1.0,b", (byte)0x01))).Single());

                cts.Cancel(); // the host ends the session
                await AssertCompletesAsync(session);
                Assert.Equal(0, server.ConnectionCount);
            }
            finally
            {
                await client.DisconnectAsync();
                listener.Stop();
                await server.DisconnectAsync();
            }
        }

        [Fact]
        public async Task HostWhichConfirmedTheConnectionItselfHandsOverTheStream()
        {
            int port = GetFreePort();
            SimulationPlcAlarmProvider alarms = new();
            alarms.Raise(0x60000050);
            Dacs7Server server = new(port, new SimulationPlcDataProvider()) { AlarmProvider = alarms };
            TcpListener listener = new(IPAddress.Loopback, port);
            listener.Start();
            Dacs7Client client = new($"{Localhost}:{port},0,1", PlcConnectionType.Pg, 5000);
            try
            {
                Task<TcpClient> accept = listener.AcceptTcpClientAsync();
                Task connect = client.ConnectAsync();
                NetworkStream stream = (await accept).GetStream();
                Rfc1006ConnectionRequest cr = await Rfc1006ConnectionRequest.ReadAsync(stream);

                // connection confirm sent by the host: the tsaps and tpdu size of the request are echoed
                byte[] cc = BuildConnectionConfirm(cr);
                await stream.WriteAsync(cc, 0, cc.Length);

                Task session = server.ServeConnectionAsync(stream, cr, connectionConfirmed: true);
                await connect;
                Assert.Single(await client.ReadPendingAlarmsAsync());

                await server.DisconnectAsync(); // closes the served connections too
                await AssertCompletesAsync(session);
            }
            finally
            {
                await client.DisconnectAsync();
                listener.Stop();
                await server.DisconnectAsync();
            }
        }

        [Fact]
        public void ConnectionRequestIsParsed()
        {
            byte[] frame = { 0x03, 0x00, 0x00, 0x16, 0x11, 0xe0, 0x00, 0x00, 0x00, 0x01, 0x00, 0xc0, 0x01, 0x0a, 0xc1, 0x02, 0x01, 0x00, 0xc2, 0x02, 0x03, 0x22, 0xFF };
            Assert.Equal(0x16, Rfc1006ConnectionRequest.GetFrameLength(frame));
            Assert.True(Rfc1006ConnectionRequest.TryParse(frame, out Rfc1006ConnectionRequest cr));
            Assert.Equal(new byte[] { 0x01, 0x00 }, cr.SourceTsap.ToArray());
            Assert.Equal(new byte[] { 0x03, 0x22 }, cr.DestinationTsap.ToArray());
            Assert.Equal(3, cr.ConnectionType);
            Assert.Equal(1, cr.Rack);
            Assert.Equal(2, cr.Slot);
            Assert.Equal(1024, cr.TpduSize);
            Assert.Equal(0x16, cr.Frame.Length);

            Assert.False(Rfc1006ConnectionRequest.TryParse(frame.AsSpan(0, 10), out _)); // incomplete
            byte[] dt = { 0x03, 0x00, 0x00, 0x07, 0x02, 0xf0, 0x80 };
            Assert.False(Rfc1006ConnectionRequest.TryParse(dt, out _)); // data transfer, not a request
            Assert.Equal(-1, Rfc1006ConnectionRequest.GetFrameLength(new byte[] { 0x32, 0x01, 0x00, 0x00 }));
        }

        #endregion

        #region robustness

        [Fact]
        public async Task PushedIndicationsDoNotInterleaveWithReadResponses()
        {
            int port = GetFreePort();
            SimulationPlcAlarmProvider alarms = new();
            SimulationPlcDataProvider data = new();
            byte[] content = Enumerable.Range(0, 800).Select(i => (byte)i).ToArray();
            data.Register(PlcArea.DB, 800, content, 1);
            Dacs7Server server = new(port, data) { AlarmProvider = alarms };
            await server.ConnectAsync();
            Dacs7Client client = new($"{Localhost}:{port},0,1", PlcConnectionType.Pg, 5000);
            try
            {
                await client.ConnectAsync();
                using AlarmSubscription subscription = client.CreateAlarmSubscription();
                using CancellationTokenSource cts = new(_wait);
                Task<AlarmUpdateResult> first = subscription.ReceiveAlarmUpdatesAsync(cts.Token);
                await WaitUntilAsync(() => server.AlarmRegisteredConnectionCount == 1);

                const int count = 50;
                Task raise = Task.Run(() =>
                {
                    for (uint i = 1; i <= count; i++)
                    {
                        alarms.Raise(0x60000000 + i, AlarmMessageType.AlarmS, new byte[] { 0x00, (byte)i });
                    }
                });
                Task reads = Task.Run(async () =>
                {
                    for (int i = 0; i < count; i++)
                    {
                        byte[] read = (byte[])(await client.ReadAsync("DB1.0,b,800")).Single().Value;
                        Assert.Equal(content, read);
                    }
                });

                List<uint> received = new() { Assert.Single((await first).Alarms).MsgNumber };
                while (received.Count < count)
                {
                    received.AddRange((await subscription.ReceiveAlarmUpdatesAsync(cts.Token)).Alarms.Select(a => a.MsgNumber));
                }
                await raise;
                await reads;
                Assert.Equal(Enumerable.Range(1, count).Select(i => (uint)(0x60000000 + i)), received); // complete and in order
            }
            finally
            {
                await client.DisconnectAsync();
                await server.DisconnectAsync();
            }
        }

        [Fact]
        public async Task QuickChangesOfAnAlarmArriveInOrder()
        {
            int port = GetFreePort();
            SimulationPlcAlarmProvider alarms = new();
            await WithServerAndClientAsync(port, s => s.AlarmProvider = alarms, async (server, client) =>
            {
                using AlarmSubscription subscription = client.CreateAlarmSubscription();
                using CancellationTokenSource cts = new(_wait);
                Task<AlarmUpdateResult> first = subscription.ReceiveAlarmUpdatesAsync(cts.Token);
                await WaitUntilAsync(() => server.AlarmRegisteredConnectionCount == 1);

                for (uint i = 1; i <= 20; i++)
                {
                    alarms.Raise(0x60000100 + i);
                    alarms.Clear(0x60000100 + i);
                }

                List<IPlcAlarm> received = new((await first).Alarms);
                while (received.Count < 40)
                {
                    received.AddRange((await subscription.ReceiveAlarmUpdatesAsync(cts.Token)).Alarms);
                }
                for (int i = 0; i < 20; i++)
                {
                    Assert.Equal((uint)(0x60000101 + i), received[2 * i].MsgNumber);
                    Assert.True(received[2 * i].IsComing);
                    Assert.Equal((uint)(0x60000101 + i), received[(2 * i) + 1].MsgNumber);
                    Assert.True(received[(2 * i) + 1].IsGoing);
                }
            });
        }

        [Fact]
        public async Task OversizedAssociatedValueIsLeftOut()
        {
            int port = GetFreePort();
            SimulationPlcAlarmProvider alarms = new();
            alarms.Raise(0x60000201, AlarmMessageType.AlarmS, new byte[PlcAlarmState.MaxAssociatedValueLength + 1]);
            alarms.Raise(0x60000202, AlarmMessageType.AlarmS, new byte[PlcAlarmState.MaxAssociatedValueLength]);
            await WithServerAndClientAsync(port, s => s.AlarmProvider = alarms, async (server, client) =>
            {
                IPlcAlarm pending = Assert.Single(await client.ReadPendingAlarmsAsync());
                Assert.Equal((uint)0x60000202, pending.MsgNumber);
                Assert.Equal(PlcAlarmState.MaxAssociatedValueLength, pending.Coming.AssotiatedValues.Length);

                using AlarmSubscription subscription = client.CreateAlarmSubscription();
                using CancellationTokenSource cts = new(_wait);
                Task<AlarmUpdateResult> receive = subscription.ReceiveAlarmUpdatesAsync(cts.Token);
                await WaitUntilAsync(() => server.AlarmRegisteredConnectionCount == 1);
                alarms.Raise(0x60000203, AlarmMessageType.AlarmS, new byte[500]); // not pushed
                alarms.Raise(0x60000204, AlarmMessageType.AlarmS, new byte[] { 0x01, 0x02 });
                Assert.Equal((uint)0x60000204, Assert.Single((await receive).Alarms).MsgNumber);
            });
        }

        [Fact]
        public async Task MalformedAndUnknownFollowUpRequestsAreAnswered()
        {
            int port = GetFreePort();
            Dacs7Server server = new(port, new SimulationPlcDataProvider()) { AlarmProvider = new SimulationPlcAlarmProvider() };
            await server.ConnectAsync();
            try
            {
                using TcpClient tcp = await RawConnectAsync(port);
                NetworkStream stream = tcp.GetStream();

                // the header claims 100 bytes of data, the frame carries 4
                byte[] malformed = BuildUserDataRequest(0x44, 0x13, 0x0021, Array.Empty<byte>());
                malformed[9] = 100;
                await SendS7Async(stream, malformed);
                byte[] answer = await ReceiveS7Async(stream);
                Assert.Equal(0x0021, BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(4)));
                Assert.Equal(0x8104, BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(20)));

                // a follow-up with a sequence number the server never handed out
                byte[] followUp = BuildUserDataRequest(0x44, 0x13, 0x0022, Array.Empty<byte>());
                followUp[17] = 0x55;
                await SendS7Async(stream, followUp);
                answer = await ReceiveS7Async(stream);
                Assert.Equal(0x0022, BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(4)));
                Assert.Equal(0x011C, BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(20)));

                // the connection still works
                await SendS7Async(stream, BuildUserDataRequest(0x44, 0x13, 0x0023, new byte[] { 0x00, 0x01, 0x12, 0x08, 0x1a, 0x00, 0x01, 0x34, 0x00, 0x00, 0x00, 0x04 }));
                answer = await ReceiveS7Async(stream);
                Assert.Equal(0x0023, BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(4)));
                Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(answer.AsSpan(20)));
                Assert.Equal(1, server.ConnectionCount);
            }
            finally
            {
                await server.DisconnectAsync();
            }
        }

        [Fact]
        public async Task AlarmProviderIsReleasedOnDisconnect()
        {
            int port = GetFreePort();
            CountingAlarmProvider alarms = new();
            Dacs7Server server = new(port, new SimulationPlcDataProvider()) { AlarmProvider = alarms };
            Assert.Equal(0, alarms.HandlerCount); // not in use yet

            await server.ConnectAsync();
            Assert.Equal(1, alarms.HandlerCount);
            await server.DisconnectAsync();
            Assert.Equal(0, alarms.HandlerCount);

            await server.ConnectAsync(); // started again
            Assert.Equal(1, alarms.HandlerCount);
            SimulationPlcAlarmProvider other = new();
            server.AlarmProvider = other; // moves the subscription
            Assert.Equal(0, alarms.HandlerCount);
            Assert.True(server.IsAlarmProviderSubscribed);
            await server.DisconnectAsync();
            Assert.False(server.IsAlarmProviderSubscribed);
        }

        private sealed class CountingAlarmProvider : IPlcAlarmProvider
        {
            private EventHandler<PlcAlarmChangedEventArgs> _handlers;

            public int HandlerCount => _handlers?.GetInvocationList().Length ?? 0;

            public event EventHandler<PlcAlarmChangedEventArgs> AlarmChanged
            {
                add => _handlers += value;
                remove => _handlers -= value;
            }

            public Task<IEnumerable<PlcAlarmState>> GetPendingAlarmsAsync()
            {
                return Task.FromResult(Enumerable.Empty<PlcAlarmState>());
            }

            public Task<bool> AcknowledgeAsync(uint eventId, bool acknowledgeComing, bool acknowledgeGoing)
            {
                return Task.FromResult(false);
            }
        }

        #endregion

        #region helpers

        private static int GetFreePort()
        {
            TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static async Task WithServerAndClientAsync(int port, Action<Dacs7Server> configure, Func<Dacs7Server, Dacs7Client, Task> test, ushort pduSize = 960)
        {
            Dacs7Server server = new(port, new SimulationPlcDataProvider());
            configure(server);
            await server.ConnectAsync();
            Dacs7Client client = new($"{Localhost}:{port},0,1", PlcConnectionType.Pg, 5000) { PduSize = pduSize };
            try
            {
                await client.ConnectAsync();
                await test(server, client);
            }
            finally
            {
                await client.DisconnectAsync();
                await server.DisconnectAsync();
            }
        }

        private static DateTime Truncate(DateTime value)
        {
            return new DateTime(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second);
        }

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            DateTime end = DateTime.UtcNow + _wait;
            while (!condition())
            {
                if (DateTime.UtcNow > end)
                {
                    throw new TimeoutException("The condition was not reached.");
                }
                await Task.Delay(10);
            }
        }

        private static async Task AssertCompletesAsync(Task task)
        {
            Assert.Same(task, await Task.WhenAny(task, Task.Delay(_wait)));
            await task;
        }

        private static async Task<TcpClient> RawConnectAsync(int port)
        {
            TcpClient tcp = new();
            await tcp.ConnectAsync(Localhost, port);
            NetworkStream stream = tcp.GetStream();
            byte[] cr = { 0x03, 0x00, 0x00, 0x16, 0x11, 0xe0, 0x00, 0x00, 0x00, 0x01, 0x00, 0xc0, 0x01, 0x0a, 0xc1, 0x02, 0x01, 0x00, 0xc2, 0x02, 0x01, 0x02 };
            await stream.WriteAsync(cr, 0, cr.Length);
            byte[] cc = await ReadFrameAsync(stream);
            Assert.Equal(0xd0, cc[5]);
            return tcp;
        }

        private static byte[] BuildConnectionConfirm(Rfc1006ConnectionRequest cr)
        {
            List<byte> parameters = new() { 0xc0, 0x01, 0x0a, 0xc1, (byte)cr.SourceTsap.Length };
            parameters.AddRange(cr.SourceTsap.ToArray());
            parameters.Add(0xc2);
            parameters.Add((byte)cr.DestinationTsap.Length);
            parameters.AddRange(cr.DestinationTsap.ToArray());
            List<byte> cotp = new() { 0xd0, 0x00, 0x01, 0x00, 0x01, 0x00 };
            cotp.AddRange(parameters);
            List<byte> frame = new() { 0x03, 0x00, 0x00, 0x00, (byte)cotp.Count };
            frame.AddRange(cotp);
            byte[] result = frame.ToArray();
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(2), (ushort)result.Length);
            return result;
        }

        private static byte[] BuildUserDataRequest(byte typeAndGroup, byte subFunction, ushort reference, byte[] data)
        {
            List<byte> s7 = new() { 0x32, 0x07, 0x00, 0x00, (byte)(reference >> 8), (byte)reference, 0x00, 0x08, (byte)((data.Length + 4) >> 8), (byte)(data.Length + 4) };
            s7.AddRange(new byte[] { 0x00, 0x01, 0x12, 0x04, 0x11, typeAndGroup, subFunction, 0x00 });
            s7.AddRange(new byte[] { 0xff, 0x09, (byte)(data.Length >> 8), (byte)data.Length });
            s7.AddRange(data);
            return s7.ToArray();
        }

        private static async Task SendS7Async(NetworkStream stream, byte[] s7)
        {
            byte[] frame = new byte[7 + s7.Length];
            frame[0] = 0x03;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)frame.Length);
            frame[4] = 0x02;
            frame[5] = 0xf0;
            frame[6] = 0x80;
            s7.CopyTo(frame, 7);
            await stream.WriteAsync(frame, 0, frame.Length);
        }

        /// <summary>
        /// Receives one S7 pdu (reassembled from rfc1006 data transfer frames).
        /// </summary>
        private static async Task<byte[]> ReceiveS7Async(NetworkStream stream)
        {
            List<byte> payload = new();
            while (true)
            {
                byte[] frame = await ReadFrameAsync(stream);
                payload.AddRange(frame.Skip(7));
                if ((frame[6] & 0x80) != 0)
                {
                    return payload.ToArray();
                }
            }
        }

        private static async Task<byte[]> ReadFrameAsync(NetworkStream stream)
        {
            using CancellationTokenSource cts = new(_wait);
            byte[] header = new byte[4];
            await ReadExactlyAsync(stream, header, cts.Token);
            byte[] frame = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2))];
            header.CopyTo(frame, 0);
            await ReadExactlyAsync(stream, frame.AsMemory(4), cts.Token);
            return frame;
        }

        private static async Task ReadExactlyAsync(NetworkStream stream, Memory<byte> buffer, CancellationToken ct)
        {
            byte[] tmp = new byte[buffer.Length];
            int read = 0;
            while (read < tmp.Length)
            {
                int n = await stream.ReadAsync(tmp, read, tmp.Length - read, ct);
                if (n == 0)
                {
                    throw new EndOfStreamException();
                }
                read += n;
            }
            tmp.CopyTo(buffer);
        }

        private sealed class TestBlockProvider : IPlcBlockInfoProvider
        {
            private readonly Dictionary<(PlcBlockType, int), PlcBlockInfo> _blocks = new();

            public TestBlockProvider Add(PlcBlockType type, int number, Action<PlcBlockInfo> configure)
            {
                PlcBlockInfo info = new() { BlockNumber = (ushort)number };
                configure(info);
                _blocks[(type, number)] = info;
                return this;
            }

            public Task<IPlcBlockInfo> GetBlockInfoAsync(PlcBlockType type, int number)
            {
                return Task.FromResult<IPlcBlockInfo>(_blocks.TryGetValue((type, number), out PlcBlockInfo info) ? info : null);
            }

            public Task<IEnumerable<IPlcBlockInfo>> GetBlocksAsync(PlcBlockType type)
            {
                return Task.FromResult<IEnumerable<IPlcBlockInfo>>(_blocks.Where(kv => kv.Key.Item1 == type).Select(kv => kv.Value).ToList());
            }
        }

        #endregion
    }
}
