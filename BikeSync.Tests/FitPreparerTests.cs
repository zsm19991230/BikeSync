using System.Buffers.Binary;
using BikeSync.Core.Models;
using BikeSync.Core.Providers;
using BikeSync.Core.Services;

namespace BikeSync.Tests;

public sealed class FitPreparerTests
{
    [Fact]
    public void Prepare_rewrites_session_end_and_power_metrics()
    {
        var raw = Fixture(Enumerable.Repeat(200UL, 60).ToArray(), 60);

        var prepared = FitPreparer.Prepare(raw, TimeZoneInfo.Utc, 250);

        FitPreparer.Validate(prepared.Content, PlatformId.IGpsport);
        Assert.True(prepared.MetricsCalculated);
        Assert.Contains("NP=200", prepared.Summary);
        Assert.True(prepared.Content.Length > raw.Length);
    }

    [Fact]
    public void ActivityTrackReader_reads_fit_records()
    {
        var raw = Fixture(new ulong[] { 100, 200, 300 }, 3);

        var track = ActivityTrackReader.Read(raw, ActivityFileFormat.Fit, DateTimeOffset.UtcNow);

        Assert.Equal(3, track.Points.Count);
        Assert.Equal(3, track.GpsPointCount);
        Assert.Equal(200d, track.AveragePowerWatts);
        Assert.Equal(300d, track.MaxPowerWatts);
    }

    [Fact]
    public void Prepare_rebuilds_session_summary_from_records()
    {
        var raw = SummaryFixture();

        var prepared = FitPreparer.Prepare(raw, TimeZoneInfo.Utc, 200);

        FitPreparer.Validate(prepared.Content, PlatformId.IGpsport);
        var session = ReadSession(prepared.Content);
        Assert.Equal(10000UL, session[14]); // 1000 m / 100 s = 10 m/s
        Assert.Equal(12000UL, session[15]); // peak record speed
        Assert.Equal(145UL, session[16]);   // average heart rate
        Assert.Equal(150UL, session[17]);   // max heart rate
        Assert.Equal(80UL, session[18]);    // average cadence
        Assert.Equal(80UL, session[19]);    // max cadence stays one byte
        Assert.InRange(session[20], 200UL, 201UL); // average power
        Assert.Equal(250UL, session[21]);   // max power
        Assert.Equal(20UL, session[22]);    // ascent from altitude records
    }

    [Fact]
    public void Prepare_keeps_mywhoosh_session_layout_used_by_igpsport()
    {
        var raw = SummaryFixture(manufacturer: 331);

        var prepared = FitPreparer.Prepare(raw, TimeZoneInfo.Utc, 200);

        FitPreparer.Validate(prepared.Content, PlatformId.IGpsport);
        var session = ReadSession(prepared.Content);
        Assert.Equal(10000UL, session[14]); // iGPSPORT reads the average speed from 14
        Assert.Equal(12000UL, session[15]); // and the maximum speed from 15
        Assert.Equal(145UL, session[16]);   // average heart rate
        Assert.Equal(150UL, session[17]);   // max heart rate
        Assert.Equal(80UL, session[18]);    // average cadence
        Assert.Equal(80UL, session[19]);    // max cadence stays one byte
        Assert.InRange(session[20], 200UL, 201UL); // average power
        Assert.Equal(250UL, session[21]);   // max power
        Assert.Equal(50UL, session[22]);    // existing ascent is kept
    }

    [Fact]
    public void Prepare_uses_the_same_layout_for_a_normal_mywhoosh_export()
    {
        // A first-time export already carries its averages; a re-uploaded activity only
        // loses field 14 (average speed). Both must land on the same session layout.
        var raw = SummaryFixture(manufacturer: 331, averageSpeed: 6698);

        var prepared = FitPreparer.Prepare(raw, TimeZoneInfo.Utc, 200);

        FitPreparer.Validate(prepared.Content, PlatformId.IGpsport);
        var session = ReadSession(prepared.Content);
        Assert.Equal(10000UL, session[14]); // distance / timer wins over the stored value
        Assert.Equal(12000UL, session[15]);
        Assert.Equal(145UL, session[16]);
        Assert.Equal(80UL, session[18]);
        Assert.Equal(50UL, session[22]);
    }

    private static byte[] SummaryFixture(ulong manufacturer = 1, ulong averageSpeed = 0)
    {
        const ulong begin = 1161259925;
        var payload = new List<byte>();
        payload.AddRange(Message(0, new (byte, byte, byte, ulong)[]
        {
            (0, 1, 0, 4), (1, 2, 0x84, manufacturer),
        }));
        for (var i = 0; i < 100; i++)
        {
            payload.AddRange(Message(20, new (byte, byte, byte, ulong)[]
            {
                (253, 4, 0x86, begin + (ulong)i),
                (3, 1, 0x02, i % 2 == 0 ? 140UL : 150UL),
                (4, 1, 0x02, 80),
                (5, 4, 0x86, (ulong)(i * 1000)),
                (2, 2, 0x84, (ulong)(2500 + i)),
                (6, 2, 0x84, i == 50 ? 12000UL : 10000UL),
                (7, 2, 0x84, i == 60 ? 250UL : 200UL),
            }));
        }

        // MyWhoosh writes the summary shifted by one field: 14 = average speed
        // (zero after a re-upload), 16/17 = heart rate, 19 = max cadence (1 byte).
        payload.AddRange(Message(18, new (byte, byte, byte, ulong)[]
        {
            (253, 4, 0x86, begin),
            (2, 4, 0x86, begin),
            (7, 4, 0x86, 100000),
            (8, 4, 0x86, 100000),
            (9, 4, 0x86, 100000),
            (14, 2, 0x84, averageSpeed),
            (16, 1, 0x02, 140),
            (17, 1, 0x02, 150),
            (18, 1, 0x02, 80),
            (19, 1, 0x02, 90),
            (20, 2, 0x84, 200),
            (21, 2, 0x84, 250),
            (22, 2, 0x84, 50),
        }));
        payload.AddRange(Message(34, new (byte, byte, byte, ulong)[]
        {
            (253, 4, 0x86, begin),
            (5, 4, 0x86, 1792329152),
        }));

        return Finish(payload);
    }

    private static Dictionary<byte, ulong> ReadSession(byte[] raw)
    {
        var definitions = new Dictionary<int, List<(byte Id, byte Size)>>();
        var result = new Dictionary<byte, ulong>();
        var pos = (int)raw[0];
        var end = raw.Length - 2;
        var recording = false;
        while (pos < end)
        {
            var header = raw[pos++];
            var local = header & 0x0F;
            if ((header & 0x40) != 0)
            {
                var global = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(pos + 2, 2));
                var fieldCount = raw[pos + 4];
                pos += 5;
                var fields = new List<(byte, byte)>(fieldCount);
                for (var i = 0; i < fieldCount; i++)
                {
                    fields.Add((raw[pos], raw[pos + 1]));
                    pos += 3;
                }

                definitions[local] = fields;
                recording = global == 18;
                continue;
            }

            var definition = definitions[local];
            var length = definition.Sum(field => (int)field.Size);
            if (recording)
            {
                var offset = pos;
                foreach (var (id, size) in definition)
                {
                    ulong value = size switch
                    {
                        1 => raw[offset],
                        2 => BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(offset, 2)),
                        4 => BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(offset, 4)),
                        _ => 0,
                    };
                    result[id] = value;
                    offset += size;
                }
            }

            pos += length;
        }

        return result;
    }

    private static byte[] Finish(List<byte> payload)
    {
        var header = new byte[14];
        header[0] = 14;
        header[1] = 0x20;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), (uint)payload.Count);
        ".FIT"u8.CopyTo(header.AsSpan(8, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12, 2), Crc(header.AsSpan(0, 12)));

        var output = new byte[header.Length + payload.Count + 2];
        header.CopyTo(output, 0);
        payload.CopyTo(output, header.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(
            output.AsSpan(output.Length - 2, 2),
            Crc(output.AsSpan(0, output.Length - 2)));
        return output;
    }

    private static byte[] Fixture(ulong[] powers, ulong duration)
    {
        const ulong begin = 1161259925;
        var payload = new List<byte>();
        payload.AddRange(Message(0, new (byte Id, byte Size, byte Base, ulong Value)[]
        {
            (0, 1, 0, 4), (1, 2, 0x84, 1),
        }));
        for (var i = 0; i < powers.Length; i++)
        {
            payload.AddRange(Message(20, new (byte, byte, byte, ulong)[]
            {
                (253, 4, 0x86, begin + (ulong)i),
                (6, 2, 0x84, 8394),
                (7, 2, 0x84, powers[i]),
                (0, 4, 0x85, 471254495),
                (1, 4, 0x85, 1619872000),
            }));
        }

        payload.AddRange(Message(18, new (byte, byte, byte, ulong)[]
        {
            (253, 4, 0x86, begin),
            (2, 4, 0x86, begin),
            (7, 4, 0x86, duration * 1000),
            (8, 4, 0x86, duration * 1000),
            (9, 4, 0x86, 2698005),
            (22, 2, 0x84, 33),
        }));
        payload.AddRange(Message(34, new (byte, byte, byte, ulong)[]
        {
            (253, 4, 0x86, begin),
            (5, 4, 0x86, 1792329152),
        }));

        var header = new byte[14];
        header[0] = 14;
        header[1] = 0x20;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), (uint)payload.Count);
        ".FIT"u8.CopyTo(header.AsSpan(8, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12, 2), Crc(header.AsSpan(0, 12)));

        var output = new byte[header.Length + payload.Count + 2];
        header.CopyTo(output, 0);
        payload.CopyTo(output, header.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(
            output.AsSpan(output.Length - 2, 2),
            Crc(output.AsSpan(0, output.Length - 2)));
        return output;
    }

    private static byte[] Message(ushort global, (byte Id, byte Size, byte Base, ulong Value)[] fields)
    {
        var result = new List<byte> { 0x40, 0, 0 };
        result.Add((byte)global);
        result.Add((byte)(global >> 8));
        result.Add((byte)fields.Length);
        foreach (var field in fields)
        {
            result.Add(field.Id);
            result.Add(field.Size);
            result.Add(field.Base);
        }

        result.Add(0); // data message header, local message type 0
        foreach (var field in fields)
        {
            var buffer = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(buffer, field.Value);
            result.AddRange(buffer[..field.Size]);
        }

        return result.ToArray();
    }

    private static ushort Crc(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (ushort)((crc >> 1) ^ ((crc & 1) != 0 ? 0xA001 : 0));
            }
        }

        return crc;
    }
}
