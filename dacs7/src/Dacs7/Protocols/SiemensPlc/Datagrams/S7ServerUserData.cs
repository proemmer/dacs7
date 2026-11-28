// Copyright (c) Benjamin Proemmer. All rights reserved.
// See License in the project root for license information.

using Dacs7.Alarms;
using Dacs7.DataProvider;
using Dacs7.Domain;
using Dacs7.Metadata;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Dacs7.Protocols.SiemensPlc.Datagrams
{
    /// <summary>
    /// Encoders and decoders of the user data telegrams a server sends and receives.
    /// They are the counterparts of the client side datagrams (<see cref="S7UserDataDatagram"/>,
    /// <see cref="S7PlcBlockInfoAckDatagram"/>, <see cref="S7PendingAlarmAckDatagram"/>, <see cref="S7AlarmMessage"/>, ...).
    /// </summary>
    internal static class S7ServerUserData
    {
        private const int _headerSize = 10;
        private const int _responseParameterSize = 12;
        private const int _dataHeaderSize = 4;
        private const byte _blockTypePrefix = 0x30; // ascii '0'
        private const byte _varSpec = 0x12;
        private const byte _syntaxAlarmInd = 0x16;
        private const byte _syntaxAlarmAck = 0x19;
        private const byte _alarmQueryTypeAlarmS = 0x04;
        public const int BlockInfoLength = 78;

        public static readonly PlcBlockType[] BlockTypesInCountOrder =
        {
            PlcBlockType.Ob, PlcBlockType.Fb, PlcBlockType.Fc, PlcBlockType.Sfb, PlcBlockType.Sfc, PlcBlockType.Db, PlcBlockType.Sdb
        };

        /// <summary>
        /// The user data a response can carry with the negotiated pdu size.
        /// </summary>
        public static int GetMaxResponseDataLength(SiemensPlcProtocolContext context)
        {
            return Math.Max(16, context.PduSize - _headerSize - _responseParameterSize - _dataHeaderSize);
        }

        /// <summary>
        /// Builds the response to a user data request (parameter of 8 bytes with data unit reference,
        /// last data unit and error code, like a plc sends it).
        /// </summary>
        public static S7UserDataDatagram BuildResponse(S7UserDataDatagram request,
                                                       Memory<byte> data,
                                                       ushort errorCode = 0,
                                                       byte sequenceNumber = 0,
                                                       bool moreFollows = false,
                                                       byte? returnCode = null,
                                                       byte? transportSize = null)
        {
            S7UserDataDatagram result = new()
            {
                Parameter = new S7UserDataParameter
                {
                    ParamDataLength = 8,
                    ParameterType = (byte)UserDataParamTypeType.Response,
                    TypeAndGroup = (byte)(((byte)UserDataFunctionType.Response << 4) | (request.Parameter.TypeAndGroup & 0x0F)),
                    SubFunction = request.Parameter.SubFunction,
                    SequenceNumber = sequenceNumber,
                    DataUnitReferenceNumber = 0,
                    LastDataUnit = moreFollows ? (byte)0x01 : (byte)0x00,
                    ParamErrorCode = errorCode
                },
                Data = new S7UserData
                {
                    ReturnCode = returnCode ?? (errorCode == 0 ? (byte)ItemResponseRetValue.Success : (byte)ItemResponseRetValue.DataError),
                    TransportSize = transportSize ?? (data.Length > 0 || errorCode == 0 ? (byte)DataTransportSize.OctetString : (byte)DataTransportSize.Null),
                    Data = data,
                    UserDataLength = (ushort)data.Length
                }
            };
            result.Header.ProtocolDataUnitReference = request.Header.ProtocolDataUnitReference;
            result.Header.ParamLength = _responseParameterSize;
            result.Header.DataLength = (ushort)(_dataHeaderSize + data.Length);
            return result;
        }

        /// <summary>
        /// Builds an unsolicited telegram (type push) of the cpu function group, e.g. an alarm indication.
        /// </summary>
        public static S7UserDataDatagram BuildCpuPush(byte subFunction, Memory<byte> data, ushort reference = 0)
        {
            S7UserDataDatagram result = new()
            {
                Parameter = new S7UserDataParameter
                {
                    ParamDataLength = 4,
                    ParameterType = (byte)UserDataParamTypeType.Request,
                    TypeAndGroup = (byte)UserDataFunctionGroup.Cpu, // type 0 = push
                    SubFunction = subFunction,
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
            result.Header.ProtocolDataUnitReference = reference;
            result.Header.ParamLength = 8;
            result.Header.DataLength = (ushort)(_dataHeaderSize + data.Length);
            return result;
        }

        #region blocks

        /// <summary>
        /// Decodes the data of a block info request: 0x30, block type, five ascii digits, file system ('A').
        /// </summary>
        public static bool TryDecodeBlockInfoRequest(Memory<byte> data, out PlcBlockType type, out int number)
        {
            type = default;
            number = 0;
            Span<byte> span = data.Span;
            if (span.Length < 7)
            {
                return false;
            }
            type = (PlcBlockType)span[1];
            string digits = Encoding.ASCII.GetString(span.Slice(2, 5).ToArray());
            return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number);
        }

        /// <summary>
        /// Decodes the block type of a "list blocks of type" request: 0x30, block type.
        /// </summary>
        public static bool TryDecodeBlockTypeRequest(Memory<byte> data, out PlcBlockType type)
        {
            type = default;
            if (data.Length < 2)
            {
                return false;
            }
            type = (PlcBlockType)data.Span[1];
            return true;
        }

        /// <summary>
        /// Encodes the block info like a plc (the layout <see cref="S7PlcBlockInfoAckDatagram.TranslateFromMemory"/> reads).
        /// </summary>
        public static byte[] EncodeBlockInfo(PlcBlockType type, int number, IPlcBlockInfo info)
        {
            byte[] result = new byte[BlockInfoLength];
            Span<byte> span = result;
            int offset = 0;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), (ushort)((_blockTypePrefix << 8) | (byte)type)); offset += 2;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), BlockInfoLength - 4); offset += 2; // length of info
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), 0x0001); offset += 2; // unknown
            span[offset++] = 0x70; // const 'p'
            span[offset++] = 0x70; // const 'p'
            span[offset++] = 0x00; // unknown
            span[offset++] = (byte)info.BlockFlags;
            span[offset++] = (byte)info.BlockLanguage;
            span[offset++] = info.SubBlockType != 0 ? (byte)info.SubBlockType : (byte)ToSubBlockType(type);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), info.BlockNumber != 0 ? info.BlockNumber : (ushort)number); offset += 2;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(offset, 4), info.LengthLoadMemory); offset += 4;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(offset, 4), info.BlockSecurity); offset += 4;
            WriteBlockTimestamp(span.Slice(offset, 6), info.LastCodeChange); offset += 6;
            WriteBlockTimestamp(span.Slice(offset, 6), info.LastInterfaceChange); offset += 6;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), info.SSBLength); offset += 2;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), info.ADDLength); offset += 2;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), info.LocalDataSize); offset += 2;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), info.CodeSize); offset += 2;
            WriteAscii(span.Slice(offset, 8), info.Author); offset += 8;
            WriteAscii(span.Slice(offset, 8), info.Family); offset += 8;
            WriteAscii(span.Slice(offset, 8), info.Name); offset += 8;
            span[offset++] = (byte)(((info.VersionHeaderMajor & 0x0F) << 4) | (info.VersionHeaderMinor & 0x0F));
            span[offset++] = 0x00; // unknown
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset, 2), info.Checksum); offset += 2;
            // reserved 1 and 2 stay zero
            return result;
        }

        /// <summary>
        /// Encodes the block counts: per type 0x30, block type, count (word).
        /// </summary>
        public static byte[] EncodeBlocksCount(IReadOnlyList<(PlcBlockType Type, int Count)> counts)
        {
            byte[] result = new byte[counts.Count * 4];
            Span<byte> span = result;
            for (int i = 0; i < counts.Count; i++)
            {
                span[i * 4] = _blockTypePrefix;
                span[(i * 4) + 1] = (byte)counts[i].Type;
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice((i * 4) + 2, 2), (ushort)Math.Min(ushort.MaxValue, Math.Max(0, counts[i].Count)));
            }
            return result;
        }

        /// <summary>
        /// Encodes a block list: per block number (word), flags, language.
        /// </summary>
        public static byte[] EncodeBlockList(IEnumerable<IPlcBlockInfo> blocks)
        {
            List<IPlcBlockInfo> list = blocks?.Where(b => b != null).OrderBy(b => b.BlockNumber).ToList() ?? new List<IPlcBlockInfo>();
            byte[] result = new byte[list.Count * 4];
            Span<byte> span = result;
            for (int i = 0; i < list.Count; i++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(i * 4, 2), list[i].BlockNumber);
                span[(i * 4) + 2] = (byte)list[i].BlockFlags;
                span[(i * 4) + 3] = (byte)list[i].BlockLanguage;
            }
            return result;
        }

        public static PlcSubBlockType ToSubBlockType(PlcBlockType type)
        {
            return type switch
            {
                PlcBlockType.Ob => PlcSubBlockType.Ob,
                PlcBlockType.Db => PlcSubBlockType.Db,
                PlcBlockType.Sdb => PlcSubBlockType.Sdb,
                PlcBlockType.Fc => PlcSubBlockType.Fc,
                PlcBlockType.Sfc => PlcSubBlockType.Sfc,
                PlcBlockType.Fb => PlcSubBlockType.Fb,
                PlcBlockType.Sfb => PlcSubBlockType.Sfb,
                _ => 0
            };
        }

        /// <summary>
        /// Writes the 6 byte block timestamp: milliseconds since midnight (dword), days since 1984-01-01 (word).
        /// </summary>
        public static void WriteBlockTimestamp(Span<byte> span, DateTime value)
        {
            DateTime epoch = new(1984, 1, 1, 0, 0, 0, 0);
            if (value < epoch)
            {
                span.Slice(0, 6).Clear();
                return;
            }
            TimeSpan diff = value - epoch;
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(0, 4), (uint)(diff - TimeSpan.FromDays(diff.Days)).TotalMilliseconds);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(4, 2), (ushort)Math.Min(ushort.MaxValue, diff.Days));
        }

        private static void WriteAscii(Span<byte> span, string value)
        {
            span.Clear();
            if (!string.IsNullOrEmpty(value))
            {
                byte[] bytes = Encoding.ASCII.GetBytes(value);
                bytes.AsSpan(0, Math.Min(bytes.Length, span.Length)).CopyTo(span);
            }
        }

        #endregion

        #region alarms

        /// <summary>
        /// Encodes the answer to the pending alarm query (cpu subfunction 0x13), the layout
        /// <see cref="S7PendingAlarmAckDatagram.TranslateFromSslData"/> reads:
        /// header (function identifier, number of messages, return code, transport size, complete length),
        /// then per alarm: length of the entry without the first two bytes, 0x00, 0x00 (unknown),
        /// alarm type (4 = ALARM_S), event id (dword), event state, state, ack state going, ack state coming,
        /// coming timestamp and associated value, going timestamp and associated value.
        /// Both the coming and the going part are always sent, because the dacs7 client reads the entries without
        /// using their length.
        /// </summary>
        /// <param name="alarms">The pending alarms.</param>
        /// <param name="skipped">
        /// The number of alarms left out, because their associated value is longer than
        /// <see cref="PlcAlarmState.MaxAssociatedValueLength"/> (the entry length is one byte) or the list would exceed
        /// the 16 bit complete length.
        /// </param>
        public static byte[] EncodePendingAlarms(IEnumerable<PlcAlarmState> alarms, out int skipped)
        {
            List<byte[]> entries = new();
            skipped = 0;
            int total = 0;
            foreach (PlcAlarmState alarm in alarms ?? Enumerable.Empty<PlcAlarmState>())
            {
                if (alarm == null)
                {
                    continue;
                }
                int candidateLength = 12 + (2 * (8 + GetAssociatedValueSize(alarm.AssociatedValue ?? Array.Empty<byte>())));
                if ((alarm.AssociatedValue?.Length ?? 0) > PlcAlarmState.MaxAssociatedValueLength || total + candidateLength > ushort.MaxValue - 6)
                {
                    skipped++;
                    continue;
                }
                total += candidateLength;
                byte[] value = alarm.AssociatedValue ?? Array.Empty<byte>();
                int valueLength = GetAssociatedValueSize(value);
                int entryLength = 12 + (2 * (8 + valueLength));
                byte[] entry = new byte[entryLength];
                Span<byte> span = entry;
                span[0] = (byte)(entryLength - 2);
                span[1] = 0x00;
                span[2] = 0x00;
                span[3] = _alarmQueryTypeAlarmS;
                BinaryPrimitives.WriteUInt32BigEndian(span.Slice(4, 4), alarm.EventId);
                span[8] = alarm.IsComing ? (byte)0x01 : (byte)0x00;
                span[9] = 0x00;
                span[10] = alarm.GoingAcknowledged ? (byte)0x01 : (byte)0x00;
                span[11] = alarm.ComingAcknowledged ? (byte)0x01 : (byte)0x00;
                int offset = 12;
                WriteS7DateTime(span.Slice(offset, 8), alarm.ComingTimestamp); offset += 8;
                offset += WriteAssociatedValue(span.Slice(offset), value);
                WriteS7DateTime(span.Slice(offset, 8), alarm.IsComing ? default : alarm.GoingTimestamp); offset += 8;
                WriteAssociatedValue(span.Slice(offset), value);
                entries.Add(entry);
            }

            int dataLength = entries.Sum(e => e.Length);
            byte[] result = new byte[6 + dataLength];
            result[0] = 0x00; // function identifier
            result[1] = 0x01; // number of messages
            result[2] = (byte)ItemResponseRetValue.Success;
            result[3] = (byte)DataTransportSize.OctetString;
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(4, 2), (ushort)dataLength);
            int pos = 6;
            foreach (byte[] entry in entries)
            {
                entry.CopyTo(result, pos);
                pos += entry.Length;
            }
            return result;
        }

        /// <summary>
        /// Encodes an alarm indication (cpu subfunction 0x11 ALARM_SQ / 0x12 ALARM_S), the layout
        /// <see cref="S7AlarmMessage.TranslateFromMemory"/> reads: timestamp, function identifier, number of messages,
        /// then variable specification, length, syntax id 0x16, number of associated values, event id, event state,
        /// state, ack state going, ack state coming and the associated value.
        /// </summary>
        /// <returns>The data, or null if the associated value is longer than <see cref="PlcAlarmState.MaxAssociatedValueLength"/>.</returns>
        public static byte[] EncodeAlarmIndication(PlcAlarmState alarm, DateTime timestamp)
        {
            byte[] value = alarm.AssociatedValue ?? Array.Empty<byte>();
            if (value.Length > PlcAlarmState.MaxAssociatedValueLength)
            {
                return null;
            }
            int valueLength = GetAssociatedValueSize(value);
            byte[] result = new byte[10 + 12 + valueLength];
            Span<byte> span = result;
            WriteS7DateTime(span.Slice(0, 8), timestamp);
            span[8] = 0x00; // function identifier
            span[9] = 0x01; // number of messages
            span[10] = _varSpec;
            span[11] = (byte)(10 + valueLength); // length of the following item
            span[12] = _syntaxAlarmInd;
            span[13] = value.Length > 0 ? (byte)0x01 : (byte)0x00; // number of associated values
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(14, 4), alarm.EventId);
            span[18] = alarm.IsComing ? (byte)0x01 : (byte)0x00;
            span[19] = 0x00;
            span[20] = alarm.GoingAcknowledged ? (byte)0x01 : (byte)0x00;
            span[21] = alarm.ComingAcknowledged ? (byte)0x01 : (byte)0x00;
            WriteAssociatedValue(span.Slice(22), value);
            return result;
        }

        /// <summary>
        /// Encodes an alarm acknowledge indication (cpu subfunction 0x0c): timestamp, function identifier,
        /// number of messages, variable specification, length, syntax id 0x19, number of associated values,
        /// event id, ack state going, ack state coming.
        /// </summary>
        public static byte[] EncodeAckIndication(PlcAlarmState alarm, DateTime timestamp)
        {
            byte[] result = new byte[20];
            Span<byte> span = result;
            WriteS7DateTime(span.Slice(0, 8), timestamp);
            span[8] = 0x00; // function identifier
            span[9] = 0x01; // number of messages
            span[10] = _varSpec;
            span[11] = 0x08; // length of the following item
            span[12] = _syntaxAlarmAck;
            span[13] = 0x00; // number of associated values
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(14, 4), alarm.EventId);
            span[18] = alarm.GoingAcknowledged ? (byte)0x01 : (byte)0x00;
            span[19] = alarm.ComingAcknowledged ? (byte)0x01 : (byte)0x00;
            return result;
        }

        /// <summary>
        /// Encodes an acknowledge request (cpu subfunction 0x0b) of a client: function identifier, number of
        /// messages, then per message variable specification, length, syntax id 0x19, number of associated values,
        /// event id, ack state going, ack state coming.
        /// </summary>
        public static byte[] EncodeAckRequest(IReadOnlyList<(uint EventId, bool AckComing, bool AckGoing)> acks)
        {
            byte[] result = new byte[2 + (acks.Count * 10)];
            Span<byte> span = result;
            span[0] = 0x09; // function identifier: acknowledge
            span[1] = (byte)acks.Count;
            for (int i = 0; i < acks.Count; i++)
            {
                int offset = 2 + (i * 10);
                span[offset] = _varSpec;
                span[offset + 1] = 0x08;
                span[offset + 2] = _syntaxAlarmAck;
                span[offset + 3] = 0x00;
                BinaryPrimitives.WriteUInt32BigEndian(span.Slice(offset + 4, 4), acks[i].EventId);
                span[offset + 8] = acks[i].AckGoing ? (byte)0x01 : (byte)0x00;
                span[offset + 9] = acks[i].AckComing ? (byte)0x01 : (byte)0x00;
            }
            return result;
        }

        /// <summary>
        /// Decodes an acknowledge request, see <see cref="EncodeAckRequest"/>.
        /// </summary>
        public static List<(uint EventId, bool AckComing, bool AckGoing)> DecodeAckRequest(Memory<byte> data)
        {
            List<(uint, bool, bool)> result = new();
            Span<byte> span = data.Span;
            if (span.Length < 2)
            {
                return result;
            }
            int count = span[1];
            int offset = 2;
            for (int i = 0; i < count && offset + 2 <= span.Length; i++)
            {
                int length = span[offset + 1];
                if (offset + 2 + length > span.Length || length < 8)
                {
                    break;
                }
                uint eventId = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(offset + 4, 4));
                bool ackGoing = span[offset + 8] != 0;
                bool ackComing = span[offset + 9] != 0;
                result.Add((eventId, ackComing, ackGoing));
                offset += 2 + length;
            }
            return result;
        }

        /// <summary>
        /// The answer to an acknowledge request: function identifier, number of messages, a return code per message.
        /// </summary>
        public static byte[] EncodeAckResponse(IReadOnlyList<bool> results)
        {
            byte[] result = new byte[2 + results.Count];
            result[0] = 0x09;
            result[1] = (byte)results.Count;
            for (int i = 0; i < results.Count; i++)
            {
                result[2 + i] = results[i] ? (byte)ItemResponseRetValue.Success : (byte)ItemResponseRetValue.DataError;
            }
            return result;
        }

        /// <summary>
        /// The answer to the registration for alarm updates (cpu subfunction 0x02, message service):
        /// result (the subscribed events), reserved, alarm type, reserved.
        /// </summary>
        public static byte[] EncodeMessageServiceResponse(byte subscribedEvents, byte alarmType)
        {
            return new byte[] { subscribedEvents, 0x00, alarmType, 0x00 };
        }

        private static int GetAssociatedValueSize(byte[] value)
        {
            return 4 + value.Length;
        }

        /// <summary>
        /// Writes return code, transport size, length and the value. Values of 2 or 4 bytes are sent as
        /// BYTE/WORD/DWORD with the length in bits like a plc (clients read the low byte of the length, 0x10 or 0x20),
        /// other values as octet string with the length in bytes.
        /// </summary>
        private static int WriteAssociatedValue(Span<byte> span, byte[] value)
        {
            bool word = value.Length == 2 || value.Length == 4 || value.Length == 1;
            span[0] = (byte)ItemResponseRetValue.Success;
            span[1] = word ? (byte)DataTransportSize.Byte : (byte)DataTransportSize.OctetString;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(2, 2), (ushort)(word ? value.Length * 8 : value.Length));
            value.AsSpan().CopyTo(span.Slice(4));
            return 4 + value.Length;
        }

        /// <summary>
        /// Writes an S7 DATE_AND_TIME (BCD: year, month, day, hour, minute, second, milliseconds and weekday).
        /// The default value is written as zeros.
        /// </summary>
        public static void WriteS7DateTime(Span<byte> span, DateTime value)
        {
            if (value == default)
            {
                span.Slice(0, 8).Clear();
                return;
            }
            int year = value.Year % 100;
            span[0] = ToBcd(year);
            span[1] = ToBcd(value.Month);
            span[2] = ToBcd(value.Day);
            span[3] = ToBcd(value.Hour);
            span[4] = ToBcd(value.Minute);
            span[5] = ToBcd(value.Second);
            span[6] = ToBcd(value.Millisecond / 10);
            span[7] = (byte)(((value.Millisecond % 10) << 4) | ((int)value.DayOfWeek + 1));
        }

        private static byte ToBcd(int value)
        {
            return (byte)(((value / 10) << 4) | (value % 10));
        }

        #endregion
    }
}
