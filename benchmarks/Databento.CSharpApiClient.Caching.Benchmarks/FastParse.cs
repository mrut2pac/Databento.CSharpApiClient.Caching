using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

using Databento.CSharpApiClient.DataModel;
using Databento.CSharpApiClient.DataModel.Dbn;

namespace Databento.CSharpApiClient.Caching.Benchmarks
{
    /// <summary>
    /// A prototype of a parser of CBBO records from DBN already in memory (issue #71): each record read from its bytes in place, with none
    /// of the client's per-record byte array, stream and reader, into the same <see cref="CbboRecordDbn"/> objects with the same values,
    /// its symbol mapped from the metadata as the client maps it.
    /// </summary>
    internal static class FastParse
    {
        private const int RecordLength = 80;

        public static CbboRecordDbn[] Cbbo(ReadOnlySpan<byte> dbn)
        {
            int start = 8 + (int)BinaryPrimitives.ReadUInt32LittleEndian(dbn[4..]);
            DbnMetadata metadata;
            using(BinaryReader reader = new(new MemoryStream(dbn[..start].ToArray(), writable: false)))
            {
                metadata = DbnMetadata.FromBinaryReader(reader);
            }

            Dictionary<uint, List<(uint Start, uint End, string Symbol)>> map = new();
            foreach(DbnSymbolMapping mapping in metadata.Mappings)
            {
                foreach(DbnMappingInterval interval in mapping.Intervals)
                {
                    if(uint.TryParse(interval.Symbol, NumberStyles.None, CultureInfo.InvariantCulture, out uint instrumentId))
                    {
                        if(!map.TryGetValue(instrumentId, out List<(uint, uint, string)> intervals))
                        {
                            map[instrumentId] = intervals = new List<(uint, uint, string)>();
                        }

                        intervals.Add((interval.StartDate, interval.EndDate, mapping.RawSymbol));
                    }
                }
            }

            ReadOnlySpan<byte> body = dbn[start..];
            if(body.Length % RecordLength != 0)
            {
                throw new InvalidDataException("Records not of 80 bytes.");
            }

            CbboRecordDbn[] records = new CbboRecordDbn[body.Length / RecordLength];
            uint lastInstrument = uint.MaxValue;
            uint lastDate = 0;
            string lastSymbol = null;
            for(int i = 0; i < records.Length; ++i)
            {
                ReadOnlySpan<byte> r = body.Slice(i * RecordLength, RecordLength);
                if(r[0] * 4 != RecordLength)
                {
                    throw new InvalidDataException("A record not of 80 bytes.");
                }

                RType type = (RType)r[1];
                if(type != RType.Cbbo1S && type != RType.Cbbo1M)
                {
                    throw new InvalidDataException("Unexpected rtype.");
                }

                CbboRecordDbn record = new()
                {
                    RecordType = type,
                    PublisherId = BinaryPrimitives.ReadUInt16LittleEndian(r[2..]),
                    InstrumentId = BinaryPrimitives.ReadUInt32LittleEndian(r[4..]),
                    TsEventUtc = Time(BinaryPrimitives.ReadUInt64LittleEndian(r[8..])),
                    Price = Price(BinaryPrimitives.ReadInt64LittleEndian(r[16..])),
                    Size = BinaryPrimitives.ReadUInt32LittleEndian(r[24..]),
                    Side = Side(r[29]),
                    Flags = (MessageInfoBits)r[30],
                    TsReceivedUtc = Time(BinaryPrimitives.ReadUInt64LittleEndian(r[32..])),
                    BidPrice = Price(BinaryPrimitives.ReadInt64LittleEndian(r[48..])),
                    AskPrice = Price(BinaryPrimitives.ReadInt64LittleEndian(r[56..])),
                    BidSize = BinaryPrimitives.ReadUInt32LittleEndian(r[64..]),
                    AskSize = BinaryPrimitives.ReadUInt32LittleEndian(r[68..]),
                    BidPublisherId = BinaryPrimitives.ReadUInt16LittleEndian(r[72..]),
                    AskPublisherId = BinaryPrimitives.ReadUInt16LittleEndian(r[76..]),
                };

                // the client's symbol map: by instrument and the date of ts_recv, or of ts_event when ts_recv is undefined
                DateTime index = record.TsReceivedUtc == DateTime.MinValue ? record.TsEventUtc : record.TsReceivedUtc;
                uint date = (uint)((index.Year * 10000) + (index.Month * 100) + index.Day);
                if(record.InstrumentId != lastInstrument || date != lastDate)
                {
                    lastInstrument = record.InstrumentId;
                    lastDate = date;
                    lastSymbol = null;
                    if(map.TryGetValue(record.InstrumentId, out List<(uint Start, uint End, string Symbol)> intervals))
                    {
                        foreach((uint from, uint to, string symbol) in intervals)
                        {
                            if(from <= date && date < to)
                            {
                                lastSymbol = symbol;
                                break;
                            }
                        }
                    }
                }

                record.Symbol = lastSymbol;
                records[i] = record;
            }

            return records;
        }

        /// <summary>
        /// Tells whether two records hold the same values in every property, and which differs first
        /// </summary>
        public static string Difference(CbboRecordDbn a, CbboRecordDbn b)
        {
            if(a.RecordType != b.RecordType) { return "rtype"; }
            if(a.PublisherId != b.PublisherId) { return "publisher"; }
            if(a.InstrumentId != b.InstrumentId) { return "instrument"; }
            if(a.TsEventUtc != b.TsEventUtc || a.TsEventUtc.Kind != b.TsEventUtc.Kind) { return "ts_event"; }
            if(a.TsReceivedUtc != b.TsReceivedUtc || a.TsReceivedUtc.Kind != b.TsReceivedUtc.Kind) { return "ts_recv"; }
            if(!a.Price.Equals(b.Price)) { return "price"; }
            if(a.Size != b.Size) { return "size"; }
            if(a.Side != b.Side) { return "side"; }
            if(a.Flags != b.Flags) { return "flags"; }
            if(!a.BidPrice.Equals(b.BidPrice)) { return "bid_px"; }
            if(!a.AskPrice.Equals(b.AskPrice)) { return "ask_px"; }
            if(a.BidSize != b.BidSize) { return "bid_sz"; }
            if(a.AskSize != b.AskSize) { return "ask_sz"; }
            if(a.BidPublisherId != b.BidPublisherId) { return "bid_pb"; }
            if(a.AskPublisherId != b.AskPublisherId) { return "ask_pb"; }
            if(!string.Equals(a.Symbol, b.Symbol, StringComparison.Ordinal)) { return "symbol"; }
            return null;
        }

        private static DateTime Time(ulong ns)
        {
            return ns == 0UL || ns == ulong.MaxValue ? DateTimeOffset.MinValue.UtcDateTime : DateTimeOffset.UnixEpoch.AddTicks((long)(ns / 100UL)).UtcDateTime;
        }

        private static double Price(long nano)
        {
            return nano == long.MinValue || nano == long.MaxValue ? double.NaN : nano / 1e9;
        }

        private static TradeAggressor Side(byte side)
        {
            return (char)side switch
            {
                'A' => TradeAggressor.Seller,
                'B' => TradeAggressor.Buyer,
                'N' => TradeAggressor.None,
                _ => throw new InvalidDataException("Unexpected side value: " + side),
            };
        }
    }
}
