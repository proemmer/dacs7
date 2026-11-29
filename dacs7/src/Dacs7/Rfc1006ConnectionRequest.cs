// Copyright (c) Benjamin Proemmer. All rights reserved.
// See License in the project root for license information.

using Dacs7.Protocols.Rfc1006;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Dacs7
{
    /// <summary>
    /// An RFC1006 (ISO on TCP) connection request (COTP CR) of a client, with the TSAPs it carries.
    /// A host which accepts tcp connections itself reads (or peeks) it to decide by TSAP who serves the connection,
    /// and hands it with the connection to <see cref="Dacs7Server.ServeConnectionAsync(Stream, Rfc1006ConnectionRequest, bool, CancellationToken)"/>.
    /// </summary>
    public sealed class Rfc1006ConnectionRequest
    {
        private const int _tpktHeaderSize = 4;
        private const byte _crPduType = 0xe0;
        private const int _maximumFrameLength = 1024;

        private Rfc1006ConnectionRequest(byte[] frame, byte[] sourceTsap, byte[] destinationTsap, int tpduSize)
        {
            Frame = frame;
            SourceTsap = sourceTsap;
            DestinationTsap = destinationTsap;
            TpduSize = tpduSize;
        }

        /// <summary>
        /// The complete frame (TPKT header and COTP connection request).
        /// </summary>
        public ReadOnlyMemory<byte> Frame { get; }

        /// <summary>
        /// The TSAP of the calling client (parameter 0xC1), e.g. 0x01 0x00. Empty if the request has none.
        /// </summary>
        public ReadOnlyMemory<byte> SourceTsap { get; }

        /// <summary>
        /// The TSAP the client addressed (parameter 0xC2). For an S7 connection it is two bytes: the connection type
        /// (1 = PG, 2 = OP, 3 = basic) and rack * 32 + slot, e.g. 0x01 0x02 for PG, rack 0, slot 2.
        /// Empty if the request has none.
        /// </summary>
        public ReadOnlyMemory<byte> DestinationTsap { get; }

        /// <summary>
        /// The TPDU size the client asked for in bytes (parameter 0xC0), 128 if the request does not name one.
        /// </summary>
        public int TpduSize { get; }

        /// <summary>
        /// The connection type of an S7 destination TSAP (first byte: 1 = PG, 2 = OP, 3 = basic), -1 if the TSAP is not two bytes.
        /// </summary>
        public int ConnectionType => DestinationTsap.Length == 2 ? DestinationTsap.Span[0] : -1;

        /// <summary>
        /// The rack of an S7 destination TSAP (second byte / 32), -1 if the TSAP is not two bytes.
        /// </summary>
        public int Rack => DestinationTsap.Length == 2 ? DestinationTsap.Span[1] >> 5 : -1;

        /// <summary>
        /// The slot of an S7 destination TSAP (second byte % 32), -1 if the TSAP is not two bytes.
        /// </summary>
        public int Slot => DestinationTsap.Length == 2 ? DestinationTsap.Span[1] & 0x1f : -1;

        /// <summary>
        /// Returns the length of the TPKT frame which starts with the given bytes (at least 4 are needed),
        /// or -1 if they are not the start of a TPKT frame (version 3). Use it to know how much to read or peek.
        /// </summary>
        public static int GetFrameLength(ReadOnlySpan<byte> header)
        {
            if (header.Length < _tpktHeaderSize || header[0] != 0x03 || header[1] != 0x00)
            {
                return -1;
            }
            return BinaryPrimitives.ReadUInt16BigEndian(header.Slice(2, 2));
        }

        /// <summary>
        /// Parses a connection request from the start of the given data (e.g. bytes peeked from a socket).
        /// </summary>
        /// <param name="data">The received bytes, starting with the TPKT header. Further bytes are ignored.</param>
        /// <param name="request">The connection request.</param>
        /// <returns>False if the data does not start with a complete connection request.</returns>
        public static bool TryParse(ReadOnlySpan<byte> data, out Rfc1006ConnectionRequest request)
        {
            request = null;
            int frameLength = GetFrameLength(data);
            if (frameLength < _tpktHeaderSize + 7 || data.Length < frameLength || data[5] != _crPduType)
            {
                return false;
            }

            ReadOnlySpan<byte> frame = data.Slice(0, frameLength);
            int li = frame[4];
            int end = Math.Min(frameLength, _tpktHeaderSize + 1 + li);
            byte[] sourceTsap = Array.Empty<byte>();
            byte[] destinationTsap = Array.Empty<byte>();
            int tpduSize = 128;
            for (int offset = 11; offset + 2 <= end;)
            {
                byte code = frame[offset];
                int length = frame[offset + 1];
                if (offset + 2 + length > end)
                {
                    return false;
                }
                ReadOnlySpan<byte> value = frame.Slice(offset + 2, length);
                switch (code)
                {
                    case 0xc0:
                        if (length == 1 && value[0] < 31)
                        {
                            tpduSize = 1 << value[0];
                        }
                        break;
                    case 0xc1:
                        sourceTsap = value.ToArray();
                        break;
                    case 0xc2:
                        destinationTsap = value.ToArray();
                        break;
                }
                offset += 2 + length;
            }

            request = new Rfc1006ConnectionRequest(frame.ToArray(), sourceTsap, destinationTsap, tpduSize);
            return true;
        }

        /// <summary>
        /// Reads exactly one connection request from the stream (nothing more), e.g. from a freshly accepted connection.
        /// </summary>
        /// <param name="stream">The connected stream.</param>
        /// <param name="cancellationToken">Cancels the read.</param>
        /// <returns>The request.</returns>
        /// <exception cref="InvalidDataException">The stream does not start with a connection request.</exception>
        /// <exception cref="EndOfStreamException">The stream ended before a complete request was read.</exception>
        public static async Task<Rfc1006ConnectionRequest> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
        {
            if (stream == null)
            {
                throw new ArgumentNullException(nameof(stream));
            }

            byte[] header = new byte[_tpktHeaderSize];
            await ReadExactlyAsync(stream, header, 0, header.Length, cancellationToken).ConfigureAwait(false);
            int frameLength = GetFrameLength(header);
            if (frameLength < _tpktHeaderSize + 7 || frameLength > _maximumFrameLength)
            {
                throw new InvalidDataException("The stream does not start with an RFC1006 frame.");
            }

            byte[] frame = new byte[frameLength];
            header.CopyTo(frame, 0);
            await ReadExactlyAsync(stream, frame, _tpktHeaderSize, frameLength - _tpktHeaderSize, cancellationToken).ConfigureAwait(false);
            if (!TryParse(frame, out Rfc1006ConnectionRequest request))
            {
                throw new InvalidDataException("The first RFC1006 frame of the stream is not a connection request.");
            }
            return request;
        }

        internal ConnectionRequestDatagram CreateDatagram()
        {
            byte[] frame = Frame.ToArray();
            return ConnectionRequestDatagram.TranslateFromMemory(frame, out _);
        }

        private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            while (count > 0)
            {
                int read = await stream.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new EndOfStreamException("The stream ended before the connection request was complete.");
                }
                offset += read;
                count -= read;
            }
        }
    }
}
