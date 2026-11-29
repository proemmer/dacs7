// Copyright (c) Benjamin Proemmer. All rights reserved.
// See License in the project root for license information.

using Dacs7.Alarms;
using Dacs7.DataProvider;
using Dacs7.Domain;
using Dacs7.Metadata;
using Dacs7.Protocols.SiemensPlc;
using Dacs7.Protocols.SiemensPlc.Datagrams;
using Microsoft.Extensions.Logging;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Dacs7.Protocols
{
    /// <summary>
    /// What a server session needs from its server to answer user data requests.
    /// </summary>
    internal interface IServerSessionHost
    {
        IPlcBlockInfoProvider BlockInfoProvider { get; }
        IPlcAlarmProvider AlarmProvider { get; }
    }

    /// <summary>
    /// Server side of the user data functions (block functions and alarms).
    /// The requests are answered in every connection state, also before a communication setup, because some
    /// alarm clients send their user data requests directly after the rfc1006 handshake.
    /// </summary>
    internal sealed partial class ProtocolHandler
    {
        private const ushort _errorNotImplemented = (ushort)ErrorParameter.NotImplementedOrFrameError; // 0x8104
        private const ushort _errorBlockNotFound = (ushort)ErrorParameter.AtLeatOneOfTheGivenBlocksNotFound; // 0xD209
        private const ushort _errorInvalidSzlId = (ushort)ErrorParameter.L7InvalidSzlID; // 0xD401
        private const ushort _errorResource = (ushort)ErrorParameter.PlcResourceError; // 0x011B
        private const int _userDataRequestMinimumSize = 10 + 8 + 4;

        private const ushort _errorProtocol = (ushort)ErrorParameter.ProtocolError; // 0x011C
        private const int _maxConcurrentUserDataRequests = 4;
        private const int _maxStoredFragments = 16;
        private static readonly TimeSpan _fragmentLifetime = TimeSpan.FromSeconds(60);

        private readonly SemaphoreSlim _serverSendLock = new(1);
        private readonly SemaphoreSlim _userDataRequestSlots = new(_maxConcurrentUserDataRequests);
        private readonly ConcurrentDictionary<byte, ServerFragment> _serverFragments = new();
        private readonly object _pushLock = new();
        private Task _pushChain = Task.CompletedTask;
        private int _serverSequenceNumber;
        private volatile bool _alarmUpdatesRegistered;

        /// <summary>
        /// The rest of an answer which did not fit into one pdu, fetched by follow-up requests.
        /// </summary>
        private sealed class ServerFragment
        {
            public ServerFragment(byte typeAndGroup, byte subFunction, ReadOnlyMemory<byte> data, int entryOffset)
            {
                Group = (byte)(typeAndGroup & 0x0F);
                SubFunction = subFunction;
                Data = data;
                EntryOffset = entryOffset;
                Created = DateTime.UtcNow;
            }

            public byte Group { get; }
            public byte SubFunction { get; }
            public ReadOnlyMemory<byte> Data { get; }
            public int EntryOffset { get; }
            public DateTime Created { get; }
        }

        /// <summary>
        /// True if the client of this server session registered for alarm updates.
        /// </summary>
        internal bool AlarmUpdatesRegistered => _alarmUpdatesRegistered;

        private bool IsServerSession => _serverHost != null;

        private static bool IsUserDataRequest(Memory<byte> payload)
        {
            Span<byte> span = payload.Span;
            return span.Length >= _userDataRequestMinimumSize &&
                   span[0] == 0x32 &&
                   span[1] == (byte)PduType.UserData &&
                   (span[15] >> 4) == (byte)UserDataFunctionType.Request;
        }

        private async Task<bool> ReceivedUserDataRequest(Memory<byte> buffer)
        {
            S7UserDataDatagram request = null;
            try
            {
                S7HeaderDatagram header = S7HeaderDatagram.TranslateFromMemory(buffer);
                if (header.GetMemorySize() <= buffer.Length && header.ParamLength >= 8 && header.DataLength >= 4 &&
                    buffer.Span[13] + 4 <= header.ParamLength)
                {
                    request = S7UserDataDatagram.TranslateFromMemory(buffer);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Could not decode a user data request.");
                request = null;
            }

            if (request == null)
            {
                // answer like a plc answers a frame it can not read, so the client does not wait for a timeout
                S7UserDataDatagram malformed = BuildMalformedRequestStub(buffer);
                _logger?.LogWarning("Received a malformed user data request {reference}.", malformed.Header.ProtocolDataUnitReference);
                _ = SendUserDataErrorAsync(malformed, _errorNotImplemented);
                return true;
            }

            // At most a few requests of one connection are handled at the same time; waiting here holds the receive
            // loop (back pressure). The receive buffer is fully converted, so the handling runs on its own task.
            await _userDataRequestSlots.WaitAsync().ConfigureAwait(false);
            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleUserDataRequestAsync(request).ConfigureAwait(false);
                }
                finally
                {
                    _userDataRequestSlots.Release();
                }
            });
            return true;
        }

        /// <summary>
        /// The parts of a malformed request an error answer needs (pdu reference, function group, subfunction).
        /// </summary>
        private static S7UserDataDatagram BuildMalformedRequestStub(Memory<byte> buffer)
        {
            Span<byte> span = buffer.Span;
            S7UserDataDatagram stub = new()
            {
                Parameter = new S7UserDataParameter
                {
                    TypeAndGroup = span.Length > 15 ? span[15] : (byte)0,
                    SubFunction = span.Length > 16 ? span[16] : (byte)0
                },
                Data = new S7UserData()
            };
            stub.Header.ProtocolDataUnitReference = span.Length >= 6 ? (ushort)((span[4] << 8) | span[5]) : (ushort)0;
            return stub;
        }

        private async Task HandleUserDataRequestAsync(S7UserDataDatagram request)
        {
            try
            {
                byte sequenceNumber = request.Parameter.SequenceNumber;
                if (sequenceNumber != 0)
                {
                    // a follow-up request fetches the rest of an earlier answer of the same function
                    if (_serverFragments.TryGetValue(sequenceNumber, out ServerFragment fragment) &&
                        fragment.Group == (request.Parameter.TypeAndGroup & 0x0F) &&
                        fragment.SubFunction == request.Parameter.SubFunction &&
                        _serverFragments.TryRemove(sequenceNumber, out fragment))
                    {
                        await SendFragmentedResponseAsync(request, fragment.Data, sequenceNumber, fragment.EntryOffset).ConfigureAwait(false);
                    }
                    else
                    {
                        _logger?.LogWarning("Received a follow-up request {reference} with the unknown sequence number {sequence}.", request.Header.ProtocolDataUnitReference, sequenceNumber);
                        await SendUserDataErrorAsync(request, _errorProtocol).ConfigureAwait(false);
                    }
                    return;
                }

                switch ((UserDataFunctionGroup)(request.Parameter.TypeAndGroup & 0x0F))
                {
                    case UserDataFunctionGroup.Block:
                        await HandleBlockRequestAsync(request).ConfigureAwait(false);
                        return;
                    case UserDataFunctionGroup.Cpu:
                        await HandleCpuRequestAsync(request).ConfigureAwait(false);
                        return;
                }

                await SendUserDataErrorAsync(request, _errorNotImplemented).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error while handling user data request {reference}.", request.Header.ProtocolDataUnitReference);
                try
                {
                    // the client always needs an answer, otherwise it runs into a timeout
                    await SendUserDataErrorAsync(request, _errorResource).ConfigureAwait(false);
                }
                catch (Exception sendEx)
                {
                    _logger?.LogError(sendEx, "Error while sending the error response for user data request {reference}.", request.Header.ProtocolDataUnitReference);
                }
            }
        }

        #region blocks

        private async Task HandleBlockRequestAsync(S7UserDataDatagram request)
        {
            IPlcBlockInfoProvider provider = _serverHost.BlockInfoProvider;
            switch ((UserDataSubFunctionBlock)request.Parameter.SubFunction)
            {
                case UserDataSubFunctionBlock.BlockInfo:
                    {
                        if (!S7ServerUserData.TryDecodeBlockInfoRequest(request.Data.Data, out PlcBlockType type, out int number))
                        {
                            await SendUserDataErrorAsync(request, _errorNotImplemented).ConfigureAwait(false);
                            return;
                        }

                        IPlcBlockInfo info = provider != null ? await provider.GetBlockInfoAsync(type, number).ConfigureAwait(false) : null;
                        if (info == null)
                        {
                            // like a plc: the block does not exist on the module
                            await SendUserDataErrorAsync(request, _errorBlockNotFound).ConfigureAwait(false);
                            return;
                        }
                        await SendUserDataResponseAsync(request, S7ServerUserData.EncodeBlockInfo(type, number, info)).ConfigureAwait(false);
                        return;
                    }
                case UserDataSubFunctionBlock.List:
                    {
                        List<(PlcBlockType, int)> counts = new();
                        foreach (PlcBlockType type in S7ServerUserData.BlockTypesInCountOrder)
                        {
                            IEnumerable<IPlcBlockInfo> blocks = provider != null ? await provider.GetBlocksAsync(type).ConfigureAwait(false) : null;
                            counts.Add((type, blocks?.Count(b => b != null) ?? 0));
                        }
                        await SendUserDataResponseAsync(request, S7ServerUserData.EncodeBlocksCount(counts)).ConfigureAwait(false);
                        return;
                    }
                case UserDataSubFunctionBlock.ListType:
                    {
                        if (!S7ServerUserData.TryDecodeBlockTypeRequest(request.Data.Data, out PlcBlockType type))
                        {
                            await SendUserDataErrorAsync(request, _errorNotImplemented).ConfigureAwait(false);
                            return;
                        }
                        IEnumerable<IPlcBlockInfo> blocks = provider != null ? await provider.GetBlocksAsync(type).ConfigureAwait(false) : null;
                        await SendFragmentedResponseAsync(request, S7ServerUserData.EncodeBlockList(blocks), 0, -1).ConfigureAwait(false);
                        return;
                    }
            }
            await SendUserDataErrorAsync(request, _errorNotImplemented).ConfigureAwait(false);
        }

        #endregion

        #region cpu functions (alarms)

        private async Task HandleCpuRequestAsync(S7UserDataDatagram request)
        {
            IPlcAlarmProvider provider = _serverHost.AlarmProvider;
            switch ((UserDataSubFunctionCpu)request.Parameter.SubFunction)
            {
                case UserDataSubFunctionCpu.AlarmInit: // pending alarm query (0x13)
                    {
                        IEnumerable<PlcAlarmState> alarms = provider != null ? await provider.GetPendingAlarmsAsync().ConfigureAwait(false) : null;
                        byte[] data = S7ServerUserData.EncodePendingAlarms(alarms, out int skipped);
                        if (skipped > 0)
                        {
                            _logger?.LogWarning("{count} pending alarms were left out of the answer, because their associated value is longer than {max} bytes or the list exceeds 64 KB.", skipped, PlcAlarmState.MaxAssociatedValueLength);
                        }
                        await SendFragmentedResponseAsync(request, data, 0, 6).ConfigureAwait(false);
                        return;
                    }
                case UserDataSubFunctionCpu.Msgs: // message service: register / unregister alarm updates (0x02)
                    {
                        (byte subscribedEvents, byte alarmType) = ReadMessageServiceRequest(request.Data.Data);
                        // alarm types: 0x09 ALARM_S initiate, 0x08 ALARM_S abort (odd values initiate)
                        bool register = (alarmType & 0x01) != 0;
                        if (!register)
                        {
                            _alarmUpdatesRegistered = false; // no further pushes, also not before the answer
                        }
                        await SendUserDataResponseAsync(request, S7ServerUserData.EncodeMessageServiceResponse(subscribedEvents, alarmType)).ConfigureAwait(false);
                        if (register)
                        {
                            // only after the answer, so the first indication never overtakes it
                            _alarmUpdatesRegistered = true;
                        }
                        _logger?.LogDebug("Alarm updates {state} for the server session (alarm type 0x{type:X2}).", register ? "registered" : "unregistered", alarmType);
                        return;
                    }
                case UserDataSubFunctionCpu.AlarmAck1: // acknowledge (0x0b)
                    {
                        List<(uint EventId, bool AckComing, bool AckGoing)> acks = S7ServerUserData.DecodeAckRequest(request.Data.Data);
                        List<bool> results = new(acks.Count);
                        foreach ((uint eventId, bool ackComing, bool ackGoing) in acks)
                        {
                            results.Add(provider != null && await provider.AcknowledgeAsync(eventId, ackComing, ackGoing).ConfigureAwait(false));
                        }
                        await SendUserDataResponseAsync(request, S7ServerUserData.EncodeAckResponse(results)).ConfigureAwait(false);
                        return;
                    }
                case UserDataSubFunctionCpu.ReadSsl:
                    // system status lists are not simulated, a plc answers unknown ones with this code
                    await SendUserDataErrorAsync(request, _errorInvalidSzlId).ConfigureAwait(false);
                    return;
            }
            await SendUserDataErrorAsync(request, _errorNotImplemented).ConfigureAwait(false);
        }

        /// <summary>
        /// Queues an alarm change for the client, if it registered for alarm updates. The changes of one connection
        /// are sent one after the other in the order they were queued.
        /// </summary>
        internal Task EnqueueAlarmChange(PlcAlarmChangedEventArgs change)
        {
            if (!_alarmUpdatesRegistered || _closeCalled)
            {
                return Task.CompletedTask;
            }
            lock (_pushLock)
            {
                _pushChain = _pushChain.ContinueWith(_ => PushAlarmChangeAsync(change),
                                                     CancellationToken.None,
                                                     TaskContinuationOptions.None,
                                                     TaskScheduler.Default).Unwrap();
                return _pushChain;
            }
        }

        private async Task PushAlarmChangeAsync(PlcAlarmChangedEventArgs change)
        {
            try
            {
                if (!_alarmUpdatesRegistered || _closeCalled || !IsTransportConnected)
                {
                    return;
                }

                byte subFunction;
                byte[] data;
                if (change.Change == PlcAlarmChange.Acknowledged)
                {
                    subFunction = (byte)UserDataSubFunctionCpu.AlarmAck2; // 0x0c ALARM ack indication
                    data = S7ServerUserData.EncodeAckIndication(change.Alarm, change.Timestamp);
                }
                else
                {
                    subFunction = change.Alarm.Type == AlarmMessageType.AlarmSQ ? (byte)UserDataSubFunctionCpu.AlarmSQInd : (byte)UserDataSubFunctionCpu.AlarmInd;
                    data = S7ServerUserData.EncodeAlarmIndication(change.Alarm, change.Timestamp);
                }

                S7UserDataDatagram push = data == null ? null : S7ServerUserData.BuildCpuPush(subFunction, data);
                if (push == null || push.Header.GetMemorySize() > _s7Context.PduSize)
                {
                    _logger?.LogWarning("The alarm change of event {eventId:X8} was not pushed, its associated value is longer than {max} bytes or the indication exceeds the pdu size.", change.Alarm.EventId, PlcAlarmState.MaxAssociatedValueLength);
                    return;
                }
                await SendServerDatagramAsync(push).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Could not push an alarm change to a client.");
            }
        }

        #endregion

        #region sending

        private Task<bool> SendUserDataErrorAsync(S7UserDataDatagram request, ushort errorCode)
        {
            return SendServerDatagramAsync(S7ServerUserData.BuildResponse(request, Memory<byte>.Empty, errorCode,
                                                                          returnCode: (byte)ItemResponseRetValue.DataError,
                                                                          transportSize: (byte)DataTransportSize.Null));
        }

        private Task<bool> SendUserDataResponseAsync(S7UserDataDatagram request, byte[] data)
        {
            return SendServerDatagramAsync(S7ServerUserData.BuildResponse(request, data));
        }

        /// <summary>
        /// Sends data which may not fit into one pdu. The first part is sent, the rest is kept under a sequence
        /// number, the client fetches it with follow-up requests carrying this sequence number (last data unit 0x01
        /// means more data follows).
        /// </summary>
        /// <param name="request">The request to answer.</param>
        /// <param name="data">The data to send.</param>
        /// <param name="sequenceNumber">The sequence number of a follow-up request, 0 for the first request.</param>
        /// <param name="entryOffset">
        /// -1 for a list of 4 byte entries (blocks). Otherwise the offset of the first entry of a list whose entries
        /// start with their length without the first two bytes (pending alarms), so a part ends at an entry boundary
        /// and a client which reads only the first part (as raw alarm clients do) gets complete entries.
        /// </param>
        private async Task<bool> SendFragmentedResponseAsync(S7UserDataDatagram request, ReadOnlyMemory<byte> data, byte sequenceNumber, int entryOffset)
        {
            int max = S7ServerUserData.GetMaxResponseDataLength(_s7Context);
            if (data.Length <= max)
            {
                return await SendServerDatagramAsync(S7ServerUserData.BuildResponse(request, data.ToArray(), sequenceNumber: sequenceNumber)).ConfigureAwait(false);
            }

            if (sequenceNumber == 0)
            {
                sequenceNumber = NextServerSequenceNumber();
            }
            int partLength = GetPartLength(data.Span, max, entryOffset);
            StoreFragment(sequenceNumber, new ServerFragment(request.Parameter.TypeAndGroup, request.Parameter.SubFunction, data.Slice(partLength), entryOffset < 0 ? -1 : 0));
            return await SendServerDatagramAsync(S7ServerUserData.BuildResponse(request, data.Slice(0, partLength).ToArray(), sequenceNumber: sequenceNumber, moreFollows: true)).ConfigureAwait(false);
        }

        /// <summary>
        /// Keeps the rest of an answer; parts a client did not fetch are dropped after a while or when too many are kept.
        /// </summary>
        private void StoreFragment(byte sequenceNumber, ServerFragment fragment)
        {
            DateTime now = DateTime.UtcNow;
            foreach (KeyValuePair<byte, ServerFragment> item in _serverFragments)
            {
                if (now - item.Value.Created > _fragmentLifetime)
                {
                    _serverFragments.TryRemove(item.Key, out _);
                }
            }
            while (_serverFragments.Count >= _maxStoredFragments)
            {
                KeyValuePair<byte, ServerFragment> oldest = _serverFragments.OrderBy(f => f.Value.Created).FirstOrDefault();
                if (!_serverFragments.TryRemove(oldest.Key, out _))
                {
                    break;
                }
            }
            _serverFragments[sequenceNumber] = fragment;
        }

        /// <summary>
        /// The number of answer parts which wait for a follow-up request.
        /// </summary>
        internal int StoredFragmentCount => _serverFragments.Count;

        private static (byte SubscribedEvents, byte AlarmType) ReadMessageServiceRequest(Memory<byte> payload)
        {
            Span<byte> data = payload.Span;
            return (data.Length > 0 ? data[0] : (byte)0, data.Length > 10 ? data[10] : (byte)0);
        }

        private static List<bool> ReadAckResults(Memory<byte> payload)
        {
            Span<byte> span = payload.Span;
            List<bool> results = new();
            for (int i = 2; i < span.Length; i++)
            {
                results.Add(span[i] == (byte)ItemResponseRetValue.Success);
            }
            return results;
        }

        private static int GetPartLength(ReadOnlySpan<byte> data, int max, int entryOffset)
        {
            if (entryOffset < 0)
            {
                return max - (max % 4); // block lists consist of 4 byte entries
            }

            int end = entryOffset;
            while (end < data.Length)
            {
                int next = end + data[end] + 2;
                if (next > max)
                {
                    break;
                }
                end = next;
            }
            return end > 0 ? end : max; // an entry larger than a part is split anyway
        }

        private byte NextServerSequenceNumber()
        {
            byte sequence;
            do
            {
                sequence = unchecked((byte)Interlocked.Increment(ref _serverSequenceNumber));
            } while (sequence == 0);
            return sequence;
        }

        private async Task<bool> SendServerDatagramAsync(S7UserDataDatagram datagram)
        {
            using (IMemoryOwner<byte> dg = S7UserDataDatagram.TranslateToMemory(datagram, out int memoryLength))
            {
                using (IMemoryOwner<byte> sendData = _transport.Build(dg.Memory.Slice(0, memoryLength), out int sendLength))
                {
                    return await SendSerializedAsync(sendData.Memory.Slice(0, sendLength)).ConfigureAwait(false) == SocketError.Success;
                }
            }
        }

        /// <summary>
        /// Every send of a server session goes through here: answers (setup, read, write, user data) and pushed
        /// indications are sent from different tasks, and the frames of two of them must not interleave.
        /// </summary>
        private async Task<SocketError> SendSerializedAsync(Memory<byte> data)
        {
            await _serverSendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                return await _transport.Connection.SendAsync(data).ConfigureAwait(false);
            }
            finally
            {
                _serverSendLock.Release();
            }
        }

        #endregion

        #region client side acknowledge

        /// <summary>
        /// Client side: acknowledges alarms (cpu subfunction 0x0b) and returns the result per alarm.
        /// Used by the tests of the server; the format follows the protocol description, it is not verified
        /// against a plc.
        /// </summary>
        internal async Task<IReadOnlyList<bool>> AcknowledgeAlarmsAsync(IReadOnlyList<(uint EventId, bool AckComing, bool AckGoing)> acks)
        {
            if (_closeCalled || ConnectionState != ConnectionState.Opened)
            {
                ThrowHelper.ThrowNotConnectedException();
            }

            ushort id = GetNextReferenceId();
            byte[] data = S7ServerUserData.EncodeAckRequest(acks);
            S7UserDataDatagram request = new()
            {
                Parameter = new S7UserDataParameter
                {
                    ParamDataLength = 4,
                    ParameterType = (byte)UserDataParamTypeType.Request,
                    TypeAndGroup = ((byte)UserDataFunctionType.Request << 4) | (byte)UserDataFunctionGroup.Cpu,
                    SubFunction = (byte)UserDataSubFunctionCpu.AlarmAck1,
                    SequenceNumber = 0
                },
                Data = new S7UserData
                {
                    ReturnCode = (byte)ItemResponseRetValue.Success,
                    TransportSize = (byte)DataTransportSize.OctetString,
                    Data = data,
                    UserDataLength = (ushort)data.Length
                }
            };
            request.Header.ProtocolDataUnitReference = id;
            request.Header.ParamLength = 8;
            request.Header.DataLength = (ushort)(4 + data.Length);

            CallbackHandler<S7UserDataDatagram> cbh = new(id);
            _ackHandler[id] = cbh;
            try
            {
                using (IMemoryOwner<byte> dg = S7UserDataDatagram.TranslateToMemory(request, out int memoryLength))
                using (IMemoryOwner<byte> sendData = _transport.Build(dg.Memory.Slice(0, memoryLength), out int sendLength))
                {
                    if (await _transport.Connection.SendAsync(sendData.Memory.Slice(0, sendLength)).ConfigureAwait(false) != SocketError.Success)
                    {
                        ThrowHelper.ThrowNotConnectedException();
                    }
                }
                S7UserDataDatagram response = null;
                try
                {
                    response = await cbh.Event.WaitAsync(_s7Context.Timeout).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException || ex is AggregateException)
                {
                    // timeout, handled below
                }
                if (response == null)
                {
                    ThrowHelper.ThrowReadTimeoutException($"Alarm acknowledge timeout for job {id}");
                }
                if (response.Parameter.ParamErrorCode != 0)
                {
                    throw new Dacs7ParameterException(response.Parameter.ParamErrorCode);
                }
                return ReadAckResults(response.Data.Data);
            }
            finally
            {
                _ackHandler.TryRemove(id, out _);
            }
        }

        private readonly ConcurrentDictionary<ushort, CallbackHandler<S7UserDataDatagram>> _ackHandler = new();

        /// <summary>
        /// Client side: a response to an acknowledge request (0x0b, type response) is detected as alarm indication,
        /// because the client also maps 0x0b to it. Returns true if it was the response of a pending acknowledge.
        /// </summary>
        private bool TryReceiveAckResponse(Memory<byte> buffer)
        {
            Span<byte> span = buffer.Span;
            if (_ackHandler.IsEmpty || span.Length < _userDataRequestMinimumSize ||
                span[16] != (byte)UserDataSubFunctionCpu.AlarmAck1 || (span[15] >> 4) != (byte)UserDataFunctionType.Response)
            {
                return false;
            }
            S7UserDataDatagram response = S7UserDataDatagram.TranslateFromMemory(buffer);
            if (_ackHandler.TryGetValue(response.Header.ProtocolDataUnitReference, out CallbackHandler<S7UserDataDatagram> cbh))
            {
                cbh.Event.Set(response);
                return true;
            }
            return false;
        }

        #endregion
    }
}
