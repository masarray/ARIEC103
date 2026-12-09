// Copyright 2026 Ari Sulistiono
// SPDX-License-Identifier: Apache-2.0

using System.Threading.Channels;
using ArIEC103.Core.Model;
using ArIEC103.Core.Parsing;
using ArIEC103.Master;
using ArIEC103.Master.Model;
using ArIEC103.Master.Protocol;
using ArIEC103.Master.Slave;
using ArIEC103.Master.Transport;

namespace ArIEC103.Protocol.Tests;

internal static class Program
{
    private static async Task<int> Main()
    {
        var tests = new (string Name, Func<Task> Run)[]
        {
            ("FT1.2 parser accepts valid fixed secondary NO DATA frame", TestParserAcceptsValidFixedNoData),
            ("FT1.2 parser detects checksum mismatch", TestParserDetectsChecksumMismatch),
            ("FT1.2 reader resynchronizes after noise bytes", TestReaderResynchronizesAfterNoise),
            ("Sanitized fixed-frame test vector decodes", TestVectorFixedNoData),
            ("Sanitized Type 1 event test vector decodes", TestVectorType1Event),
            ("Sanitized Type 5 identification test vector decodes", TestVectorType5Identification),
            ("Sanitized Type 8 GI-end test vector decodes", TestVectorType8GiEnd),
            ("Sanitized Type 9 measurand test vector decodes", TestVectorType9Measurand),
            ("Sanitized private ASDU test vector stays transparent", TestVectorPrivateAsdu),
            ("Master FCB is held after timeout and advances only after valid response", TestFcbHeldAfterTimeout),
            ("Master FCB is held after invalid checksum response", TestFcbHeldAfterInvalidChecksum),
            ("Slave simulator answers request status of link with status of link", TestSlaveAnswersStatusOfLink),
            ("Slave simulator identifies itself after reset CU and reset FCB", TestSlaveIdentifiesAfterReset),
            ("Slave simulator answers GI with its scan number", TestSlaveGiCarriesScanNumber),
            ("Slave simulator sends measurands as ASDU 9 with MEA", TestSlaveMeasurandsAreMea),
            ("Slave simulator confirms general commands", TestSlaveConfirmsCommands),
            ("Slave simulator confirms an addressed clock synchronization only", TestSlaveConfirmsClockSync)
        };

        var failed = 0;
        foreach (var test in tests)
        {
            try
            {
                await test.Run().ConfigureAwait(false);
                Console.WriteLine($"PASS {test.Name}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.Error.WriteLine($"FAIL {test.Name}");
                Console.Error.WriteLine("     " + ex.Message);
            }
        }

        Console.WriteLine(failed == 0
            ? $"Protocol smoke tests passed: {tests.Length}/{tests.Length}"
            : $"Protocol smoke tests failed: {failed}/{tests.Length}");

        return failed == 0 ? 0 : 1;
    }

    private static Task TestParserAcceptsValidFixedNoData()
    {
        var parser = new Ft12Parser();
        var frame = parser.Decode(SecondaryFixed(functionCode: 9, acd: false));

        AssertEqual(Ft12FrameFormat.FixedLength, frame.Format, "frame format");
        AssertTrue(frame.IsChecksumValid, "checksum must be valid");
        AssertNotNull(frame.LinkControl, "link control must decode");
        AssertFalse(frame.LinkControl!.Prm, "secondary response must have PRM=0");
        AssertEqual(9, frame.LinkControl.FunctionCode, "secondary function code");
        return Task.CompletedTask;
    }

    private static Task TestParserDetectsChecksumMismatch()
    {
        var parser = new Ft12Parser();
        var frame = SecondaryFixed(functionCode: 9, acd: false);
        frame[3] ^= 0x7F;
        var decoded = parser.Decode(frame);

        AssertFalse(decoded.IsChecksumValid, "checksum must be invalid");
        AssertTrue(decoded.Issues.Any(x => x.Contains("Checksum", StringComparison.OrdinalIgnoreCase)), "checksum issue must be recorded");
        return Task.CompletedTask;
    }

    private static async Task TestReaderResynchronizesAfterNoise()
    {
        await using var transport = new ScriptedTransport();
        transport.EnqueueIncoming(new byte[] { 0x00, 0xFF, 0x33 });
        transport.EnqueueIncoming(SecondaryFixed(functionCode: 9, acd: true));

        var reader = new Ft12StreamReader(transport);
        var raw = await reader.ReadFrameAsync(timeoutMs: 200, CancellationToken.None).ConfigureAwait(false);

        AssertNotNull(raw, "reader must return a frame after noise");
        AssertEqual(5, raw!.Length, "fixed frame length");
        AssertEqual((byte)0x10, raw[0], "first returned byte must be FT1.2 fixed-frame start");
    }

    private static Task TestVectorFixedNoData()
    {
        var parser = new Ft12Parser();
        var frame = parser.Decode(ReadTestVector("fixed-no-data.hex"));

        AssertEqual(Ft12FrameFormat.FixedLength, frame.Format, "test vector frame format");
        AssertTrue(frame.IsChecksumValid, "test vector checksum must be valid");
        AssertNotNull(frame.LinkControl, "link control must decode");
        AssertEqual(9, frame.LinkControl!.FunctionCode, "NO DATA secondary function code");
        return Task.CompletedTask;
    }

    private static Task TestVectorType1Event()
    {
        var frame = DecodeVector("class1-event-type1.hex");

        AssertEqual(Ft12FrameFormat.VariableLength, frame.Format, "Type 1 frame format");
        AssertTrue(frame.IsChecksumValid, "Type 1 checksum must be valid");
        AssertNotNull(frame.Asdu, "Type 1 ASDU must decode");
        AssertEqual(1, frame.Asdu!.TypeId, "Type 1 id");
        AssertEqual(192, frame.Asdu.FunctionType, "Type 1 FUN");
        AssertEqual(36, frame.Asdu.InformationNumber, "Type 1 INF");
        AssertEqual(2, frame.Asdu.Dpi, "Type 1 DPI");
        AssertNotNull(frame.Asdu.Time, "Type 1 relay time must decode");
        AssertEqual("14:34:12.345", frame.Asdu.Time!.DisplayTime, "Type 1 relay timestamp");
        return Task.CompletedTask;
    }

    private static Task TestVectorType5Identification()
    {
        var frame = DecodeVector("identification-type5.hex");

        AssertNotNull(frame.Asdu, "Type 5 ASDU must decode");
        AssertEqual(5, frame.Asdu!.TypeId, "Type 5 id");
        AssertTrue(frame.Asdu.IdentificationText?.Contains("ArIEC103 Relay Simulator", StringComparison.Ordinal) == true, "identification text must be extracted");
        return Task.CompletedTask;
    }

    private static Task TestVectorType8GiEnd()
    {
        var frame = DecodeVector("gi-end-type8.hex");

        AssertNotNull(frame.Asdu, "Type 8 ASDU must decode");
        AssertEqual(8, frame.Asdu!.TypeId, "Type 8 id");
        AssertEqual(10, frame.Asdu.CauseOfTransmission, "GI end COT");
        return Task.CompletedTask;
    }

    private static Task TestVectorType9Measurand()
    {
        var frame = DecodeVector("class2-measurand-type9.hex");

        AssertNotNull(frame.Asdu, "Type 9 ASDU must decode");
        AssertEqual(9, frame.Asdu!.TypeId, "Type 9 id");
        AssertEqual(1234d, frame.Asdu.NumericValue, "Type 9 first signed 16-bit value");
        return Task.CompletedTask;
    }

    private static Task TestVectorPrivateAsdu()
    {
        var frame = DecodeVector("unknown-private-type205.hex");

        AssertNotNull(frame.Asdu, "private ASDU must decode as transparent payload");
        AssertEqual(205, frame.Asdu!.TypeId, "private ASDU type id");
        AssertEqual(DecodeStatus.Unknown, frame.Asdu.Status, "private ASDU status");
        AssertTrue(frame.Asdu.DataBytes.Count >= 2, "private ASDU raw payload must be retained");
        return Task.CompletedTask;
    }

    private static Ft12FrameDecode DecodeVector(string fileName)
    {
        var parser = new Ft12Parser();
        var frame = parser.Decode(ReadTestVector(fileName));
        AssertTrue(frame.IsLengthValid, $"{fileName} length must be valid");
        AssertTrue(frame.IsChecksumValid, $"{fileName} checksum must be valid");
        return frame;
    }

    private static async Task TestFcbHeldAfterTimeout()
    {
        await using var transport = new ScriptedTransport();
        transport.ScriptWriteResponse(null); // first Class 2 request times out
        transport.ScriptWriteResponse(SecondaryFixed(functionCode: 9, acd: false)); // second request succeeds
        transport.ScriptWriteResponse(SecondaryFixed(functionCode: 9, acd: false)); // third request proves FCB advanced

        var session = CreateShortTimeoutSession(transport);
        await session.RequestClass2Async("timeout test - first", CancellationToken.None).ConfigureAwait(false);
        await session.RequestClass2Async("timeout test - second", CancellationToken.None).ConfigureAwait(false);
        await session.RequestClass2Async("timeout test - third", CancellationToken.None).ConfigureAwait(false);

        AssertEqual(3, transport.Writes.Count, "write count");
        AssertEqual((byte)0x5B, transport.Writes[0][1], "first Class 2 control must use FCB=0");
        AssertEqual((byte)0x5B, transport.Writes[1][1], "second Class 2 control must still use FCB=0 after timeout");
        AssertEqual((byte)0x7B, transport.Writes[2][1], "third Class 2 control must use FCB=1 after one valid response");
    }

    private static async Task TestFcbHeldAfterInvalidChecksum()
    {
        var badResponse = SecondaryFixed(functionCode: 9, acd: false);
        badResponse[3] ^= 0x11;

        await using var transport = new ScriptedTransport();
        transport.ScriptWriteResponse(badResponse);
        transport.ScriptWriteResponse(SecondaryFixed(functionCode: 9, acd: false));
        transport.ScriptWriteResponse(SecondaryFixed(functionCode: 9, acd: false));

        var session = CreateShortTimeoutSession(transport);
        await session.RequestClass2Async("invalid checksum test - first", CancellationToken.None).ConfigureAwait(false);
        await session.RequestClass2Async("invalid checksum test - second", CancellationToken.None).ConfigureAwait(false);
        await session.RequestClass2Async("invalid checksum test - third", CancellationToken.None).ConfigureAwait(false);

        AssertEqual(3, transport.Writes.Count, "write count");
        AssertEqual((byte)0x5B, transport.Writes[0][1], "first Class 2 control must use FCB=0");
        AssertEqual((byte)0x5B, transport.Writes[1][1], "second Class 2 control must still use FCB=0 after invalid response");
        AssertEqual((byte)0x7B, transport.Writes[2][1], "third Class 2 control must use FCB=1 after valid response");
    }

    private static async Task TestSlaveAnswersStatusOfLink()
    {
        var replies = await RunSlaveAsync(PrimaryFixed(9));
        AssertEqual(1, replies.Count, "reply count");
        AssertFalse(replies[0].LinkControl!.Prm, "reply must be secondary");
        AssertEqual(11, replies[0].LinkControl!.FunctionCode, "status of link function code");
    }

    private static async Task TestSlaveIdentifiesAfterReset()
    {
        var replies = await RunSlaveAsync(PrimaryFixed(0), PrimaryFixed(10), PrimaryFixed(7), PrimaryFixed(10));
        AssertEqual(4, replies.Count, "reply count");
        AssertEqual(0, replies[0].LinkControl!.FunctionCode, "reset CU is acknowledged");
        AssertEqual(true, replies[0].LinkControl!.Acd, "ACD announces the identification");
        AssertIdentification(replies[1].Asdu, cot: 4, inf: 3);
        AssertIdentification(replies[3].Asdu, cot: 3, inf: 2);
    }

    private static void AssertIdentification(AsduDecode? asdu, int cot, int inf)
    {
        AssertNotNull(asdu, "identification ASDU");
        AssertEqual(5, asdu!.TypeId, "identification type");
        AssertEqual(cot, asdu.CauseOfTransmission, "identification cause");
        AssertEqual(inf, asdu.InformationNumber, "identification INF");
        AssertEqual(13, asdu.DataBytes.Count, "COL, 8 characters and 4 octets of software identification");
        AssertEqual((byte)2, asdu.DataBytes[0], "compatibility level");
        AssertEqual("ARIEC103", System.Text.Encoding.ASCII.GetString(asdu.DataBytes.Skip(1).Take(8).ToArray()), "manufacturer");
    }

    private static async Task TestSlaveGiCarriesScanNumber()
    {
        var frames = new List<byte[]> { PrimaryVariable(new byte[] { 0x07, 0x81, 0x09, 0x01, 0xFF, 0x00, 42 }) };
        frames.AddRange(Enumerable.Range(0, 11).Select(_ => PrimaryFixed(10)));
        var replies = await RunSlaveAsync(frames.ToArray());
        var asdus = replies.Select(r => r.Asdu).Where(a => a is not null).Select(a => a!).ToList();
        AssertEqual(10, asdus.Count, "six indications, three measurands and the termination");
        foreach (var a in asdus.Where(a => a.TypeId == 1))
        {
            AssertEqual(9, a.CauseOfTransmission, "indication cause");
            AssertEqual(6, a.DataBytes.Count, "DPI, CP32Time2a and SIN");
            AssertEqual((byte)42, a.DataBytes[5], "SIN is the scan number");
        }

        var end = asdus.Last();
        AssertEqual(8, end.TypeId, "termination type");
        AssertEqual((byte)42, end.DataBytes[0], "termination carries the scan number");
        AssertEqual(9, replies.Last().LinkControl!.FunctionCode, "class 1 empty after the termination");
    }

    private static async Task TestSlaveMeasurandsAreMea()
    {
        var replies = await RunSlaveAsync(PrimaryFixed(11));
        var a = replies.Single().Asdu;
        AssertNotNull(a, "measurand ASDU");
        AssertEqual(9, a!.TypeId, "measurand type");
        AssertEqual((byte)0x01, a.Vsq, "SQ = 0, one measurand");
        AssertEqual(2, a.DataBytes.Count, "one MEA of two octets");
        var mea = a.DataBytes[0] | (a.DataBytes[1] << 8);
        AssertEqual(0, mea & 0x07, "OV, ER and RES clear");
        var amps = (short)mea / 8 / 4096.0 * 1200.0;
        AssertTrue(amps is > 90 and < 130, $"current in its range: {amps}");
    }

    private static async Task TestSlaveConfirmsCommands()
    {
        var replies = await RunSlaveAsync(
            PrimaryVariable(new byte[] { 0x14, 0x81, 0x14, 0x01, 255, 19, 2, 7 }), PrimaryFixed(10),
            PrimaryVariable(new byte[] { 0x14, 0x81, 0x14, 0x01, 160, 16, 1, 8 }), PrimaryFixed(10));
        AssertEqual(0, replies[0].LinkControl!.FunctionCode, "command acknowledged on the link");
        AssertCommandAck(replies[1].Asdu, cot: 20, fun: 255, inf: 19, dpi: 2, rii: 7);
        AssertCommandAck(replies[3].Asdu, cot: 21, fun: 160, inf: 16, dpi: 1, rii: 8);
    }

    private static void AssertCommandAck(AsduDecode? asdu, int cot, int fun, int inf, byte dpi, byte rii)
    {
        AssertNotNull(asdu, "command confirmation");
        AssertEqual(1, asdu!.TypeId, "confirmation type");
        AssertEqual(cot, asdu.CauseOfTransmission, "confirmation cause");
        AssertEqual(fun, asdu.FunctionType, "confirmation FUN");
        AssertEqual(inf, asdu.InformationNumber, "confirmation INF");
        AssertEqual(dpi, asdu.DataBytes[0], "DCO as DPI");
        AssertEqual(rii, asdu.DataBytes[5], "RII as SIN");
    }

    private static async Task TestSlaveConfirmsClockSync()
    {
        // 2030-01-02 (Wednesday) 03:04:05.678
        var cp56 = new byte[] { 0x2E, 0x16, 4, 3, 2 | (3 << 5), 1, 30 };
        var addressed = new byte[] { 0x06, 0x81, 0x08, 0x01, 0xFF, 0x00 }.Concat(cp56).ToArray();
        var replies = await RunSlaveAsync(PrimaryVariable(addressed), PrimaryFixed(10));
        AssertEqual(2, replies.Count, "reply count");
        var a = replies[1].Asdu;
        AssertNotNull(a, "clock synchronization confirmation");
        AssertEqual(6, a!.TypeId, "confirmation type");
        AssertEqual(8, a.CauseOfTransmission, "confirmation cause");
        AssertEqual(7, a.DataBytes.Count, "CP56Time2a");
        AssertEqual((byte)30, a.DataBytes[6], "year of the time set");
        AssertEqual((byte)1, a.DataBytes[5], "month of the time set");
        AssertEqual((byte)3, a.DataBytes[3], "hour of the time set");

        var broadcast = new byte[] { 0x06, 0x81, 0x08, 0xFF, 0xFF, 0x00 }.Concat(cp56).ToArray();
        var none = await RunSlaveAsync(Ft12FrameBuilder.Variable(Ft12FrameBuilder.BuildPrimaryControl(4), 255, broadcast));
        AssertEqual(0, none.Count, "a broadcast is not answered");
    }

    private static async Task<List<Ft12FrameDecode>> RunSlaveAsync(params byte[][] masterFrames)
    {
        await using var transport = new ScriptedTransport();
        foreach (var frame in masterFrames)
        {
            transport.EnqueueIncoming(frame);
        }

        var slave = new Iec103SlaveSimulatorSession(new Iec103SlaveSimulatorSettings
        {
            LinkAddress = 1,
            CommonAddress = 1,
            TurnaroundDelayMs = 0,
            ResponseTimeoutMs = 50,
            EnableProtectionBehavior = false
        }, transport);
        await slave.RunForAsync(TimeSpan.FromMilliseconds(500), CancellationToken.None).ConfigureAwait(false);
        var parser = new Ft12Parser();
        return transport.Writes.Select(w => parser.Decode(w)).ToList();
    }

    private static byte[] PrimaryFixed(int functionCode) =>
        Ft12FrameBuilder.Fixed(Ft12FrameBuilder.BuildPrimaryControl(functionCode, fcv: functionCode is 10 or 11), linkAddress: 1);

    private static byte[] PrimaryVariable(byte[] asdu) =>
        Ft12FrameBuilder.Variable(Ft12FrameBuilder.BuildPrimaryControl(3, fcv: true), linkAddress: 1, asdu);

    private static Iec103MasterSession CreateShortTimeoutSession(ScriptedTransport transport)
    {
        return new Iec103MasterSession(new Iec103MasterSettings
        {
            UseSimulatedSlave = true,
            ResponseTimeoutMs = 25,
            TimeoutRecoveryBackoffMs = 0,
            MaxConsecutiveTimeoutsBeforeResetFcb = 99,
            ResetFcbAfterTimeoutBurst = false,
            Class2PollIntervalMs = 100,
            LinkAddress = 1,
            CommonAddress = 1
        }, transport);
    }

    private static byte[] ReadTestVector(string fileName)
    {
        var root = FindRepositoryRoot();
        var path = Path.Combine(root, "samples", "test-vectors", fileName);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Test vector not found: {path}", path);
        }

        var bytes = new List<byte>();
        foreach (var line in File.ReadAllLines(path))
        {
            var clean = line.Split('#')[0].Trim();
            if (string.IsNullOrWhiteSpace(clean))
            {
                continue;
            }

            foreach (var token in clean.Split(new[] { ' ', '\t', ',', ';', ':' }, StringSplitOptions.RemoveEmptyEntries))
            {
                bytes.Add(Convert.ToByte(token, 16));
            }
        }

        if (bytes.Count == 0)
        {
            throw new InvalidOperationException($"Test vector is empty: {path}");
        }

        return bytes.ToArray();
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(Environment.CurrentDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "ArIEC103.sln")) &&
                Directory.Exists(Path.Combine(current.FullName, "samples", "test-vectors")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Unable to locate repository root containing ArIEC103.sln and samples/test-vectors.");
    }

    private static byte[] SecondaryFixed(int functionCode, bool acd)
    {
        var control = (byte)(functionCode & 0x0F);
        if (acd)
        {
            control |= 0x20;
        }

        return Ft12FrameBuilder.Fixed(control, linkAddress: 1);
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void AssertFalse(bool condition, string message) => AssertTrue(!condition, message);

    private static void AssertNotNull(object? value, string message)
    {
        if (value is null)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"{message}: expected={expected}, actual={actual}");
        }
    }

    private sealed class ScriptedTransport : IByteTransport
    {
        private readonly Queue<byte[]?> _scriptedResponses = new();
        private readonly Channel<byte> _rx = Channel.CreateUnbounded<byte>();
        private bool _isOpen = true;

        public bool IsOpen => _isOpen;
        public List<byte[]> Writes { get; } = new();

        public ValueTask OpenAsync(CancellationToken cancellationToken)
        {
            _isOpen = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask CloseAsync(CancellationToken cancellationToken)
        {
            _isOpen = false;
            return ValueTask.CompletedTask;
        }

        public void Dispose() => _isOpen = false;

        public ValueTask DisposeAsync()
        {
            _isOpen = false;
            return ValueTask.CompletedTask;
        }

        public void ScriptWriteResponse(byte[]? response) => _scriptedResponses.Enqueue(response);

        public void EnqueueIncoming(IReadOnlyList<byte> bytes)
        {
            foreach (var b in bytes)
            {
                _rx.Writer.TryWrite(b);
            }
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            Writes.Add(buffer.ToArray());
            if (_scriptedResponses.Count > 0)
            {
                var response = _scriptedResponses.Dequeue();
                if (response is not null)
                {
                    EnqueueIncoming(response);
                }
            }

            return ValueTask.CompletedTask;
        }

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (buffer.Length == 0)
            {
                return 0;
            }

            var first = await _rx.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            buffer.Span[0] = first;
            var count = 1;
            while (count < buffer.Length && _rx.Reader.TryRead(out var next))
            {
                buffer.Span[count++] = next;
            }

            return count;
        }
    }
}
