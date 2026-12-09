// Copyright 2026 Ari Sulistiono
// SPDX-License-Identifier: Apache-2.0

using ArIEC103.Core.Model;
using ArIEC103.Core.Parsing;
using ArIEC103.Master.Protocol;
using ArIEC103.Master.Transport;

namespace ArIEC103.Master.Slave;

/// <summary>
/// Deterministic IEC 60870-5-103 slave simulator for testing ArIEC103 master behavior.
///
/// The simulator behaves like a simple protection relay slave:
/// - ACK startup commands.
/// - Accept GI and expose Class 1 data through ACD=1.
/// - Use Class 2 as background/measurement polling when no Class 1 event is pending.
/// - Generate latched protection pickup/trip events with relay timestamps.
/// - Reset latched protection states by IEC-103 reset command or by auto reset.
///
/// It is intentionally a test simulator, not a vendor relay model.
/// </summary>
public sealed class Iec103SlaveSimulatorSession
{
    private const int MaxRetainedEvents = 2000;

    private readonly Iec103SlaveSimulatorSettings _settings;
    private readonly IByteTransport _transport;
    private readonly Ft12Parser _parser = new();
    private readonly Queue<byte[]> _class1Queue = new();
    private readonly List<Iec103SlaveSimulatorEvent> _events = new();
    private readonly Iec103SlaveSimulatorCounters _counters = new();
    private readonly Random _random;

    private int _class2Polls;
    private DateTime _nextFaultUtc;
    private DateTime? _tripDueUtc;
    private DateTime? _autoResetDueUtc;
    private ProtectionPhase? _activePhase;
    private bool _pickupLatched;
    private bool _tripLatched;
    private double _currentAngle;
    private TimeSpan _clockOffset;

    public Iec103SlaveSimulatorSession(Iec103SlaveSimulatorSettings settings, IByteTransport transport)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _random = new Random(_settings.RandomSeed);
        _nextFaultUtc = DateTime.UtcNow.AddSeconds(Math.Max(1, _settings.InitialFaultDelaySeconds));
    }

    public event EventHandler<Iec103SlaveSimulatorEvent>? EventRaised;

    public async Task<Iec103SlaveSimulatorRunResult> RunForAsync(TimeSpan duration, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(duration);
        return await RunAsync(timeout.Token).ConfigureAwait(false);
    }

    public async Task<Iec103SlaveSimulatorRunResult> RunAsync(CancellationToken cancellationToken)
    {
        var started = DateTime.UtcNow;
        var completion = "Stopped by cancellation or requested duration.";
        var completedNormally = true;

        try
        {
            AddEvent("STATE", "-", "Opening IEC-103 slave simulator", _settings.SerialSummary);
            await _transport.OpenAsync(cancellationToken).ConfigureAwait(false);
            AddEvent("STATE", "-", "Slave simulator ready", "Waiting for IEC-103 master frames.");
            AddEvent("STATE", "Protection", "Protection behavior armed", $"First pickup after {_settings.InitialFaultDelaySeconds}s, trip delay={_settings.TripDelayMs}ms, auto reset={_settings.AutoResetSeconds}s, repeat={_settings.FaultRepeatDelaySeconds}s.");

            var reader = new Ft12StreamReader(_transport);
            while (!cancellationToken.IsCancellationRequested)
            {
                var raw = await reader.ReadFrameAsync(_settings.ResponseTimeoutMs, cancellationToken).ConfigureAwait(false);
                if (raw is null || raw.Length == 0)
                {
                    continue;
                }

                await HandleMasterFrameAsync(raw, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            completion = "Stopped by cancellation or requested duration.";
        }
        catch (Exception ex)
        {
            completedNormally = false;
            completion = "Fault: " + ex.Message;
            AddEvent("DIAG", "-", "Slave simulator fault", ex.ToString());
        }
        finally
        {
            try
            {
                await _transport.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                completedNormally = false;
                AddEvent("DIAG", "-", "Transport close warning", ex.ToString());
            }

            AddEvent("STATE", "-", "Slave simulator stopped", completion);
        }

        return new Iec103SlaveSimulatorRunResult
        {
            Settings = _settings,
            Counters = _counters,
            Events = _events.ToArray(),
            StartedUtc = started,
            FinishedUtc = DateTime.UtcNow,
            CompletedNormally = completedNormally,
            CompletionReason = completion
        };
    }

    private async Task HandleMasterFrameAsync(byte[] raw, CancellationToken cancellationToken)
    {
        _counters.RxFrames++;
        var decoded = _parser.Decode(raw);
        AddEvent("RX", ClassFromRequest(decoded), decoded.ShortMeaning, ToHex(raw));

        if (decoded.LinkAddress == BroadcastLinkAddress)
        {
            // IEC 60870-5-2 / IEC 60870-5-103 7.4.2: a broadcast (link address 255) is SEND/NO REPLY. A broadcast
            // clock synchronization sets the clock; nothing is answered.
            if (decoded.LinkControl is { Prm: true, FunctionCode: 4 } && decoded.Asdu?.TypeId == 6)
            {
                _counters.ClockSyncRequests++;
                ApplyClockSync(decoded.Asdu);
            }

            return;
        }

        if (decoded.LinkAddress.HasValue && decoded.LinkAddress.Value != _settings.LinkAddress)
        {
            AddEvent("STATE", "-", "Frame ignored", $"Link address mismatch. Expected {_settings.LinkAddress}, received {decoded.LinkAddress.Value}.");
            return;
        }

        if (decoded.Format == Ft12FrameFormat.Malformed || decoded.LinkControl is null)
        {
            _counters.MalformedRxFrames++;
            await SendFixedAsync(functionCode: 1, acd: HasClass1Pending, dfc: false, "NACK malformed request", "Link", cancellationToken).ConfigureAwait(false);
            return;
        }

        var link = decoded.LinkControl;
        if (!link.Prm)
        {
            await SendFixedAsync(functionCode: 1, acd: HasClass1Pending, dfc: false, "NACK non-primary request", "Link", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_settings.SilentMode)
        {
            AddEvent("STATE", ClassFromRequest(decoded), "Silent mode", "Configured not to respond. Useful for master timeout/recovery tests.");
            return;
        }

        if (decoded.Format == Ft12FrameFormat.VariableLength && decoded.Asdu is not null)
        {
            await RespondToVariableCommandAsync(decoded.Asdu, cancellationToken).ConfigureAwait(false);
            return;
        }

        await RespondToFixedCommandAsync(link.FunctionCode, cancellationToken).ConfigureAwait(false);
    }

    private bool HasClass1Pending => _class1Queue.Count > 0;

    private async Task RespondToFixedCommandAsync(int functionCode, CancellationToken cancellationToken)
    {
        UpdateProtectionModel(DateTime.UtcNow);

        switch (functionCode)
        {
            case 0: // reset remote link
                _counters.ResetLinkRequests++;
                // IEC 60870-5-103 7.4.1, table 8: reset CU is acknowledged and followed by the identification
                // (ASDU 5, cause 4, INF 3) in class 1.
                EnqueueIdentification(cot: 4, inf: 3);
                await SendFixedAsync(0, acd: HasClass1Pending, dfc: false, "ACK reset remote link", "Link", cancellationToken).ConfigureAwait(false);
                return;

            case 7: // reset FCB
                _counters.ResetFcbRequests++;
                // IEC 60870-5-103 7.4.1, table 8: reset FCB is followed by the identification (ASDU 5, cause 3, INF 2).
                EnqueueIdentification(cot: 3, inf: 2);
                await SendFixedAsync(0, acd: HasClass1Pending, dfc: false, "ACK reset FCB", "Link", cancellationToken).ConfigureAwait(false);
                return;

            case 9: // request link status
                // IEC 60870-5-103 6.3 and IEC 60870-5-2 5.1: request status of link (function 9) is answered with
                // status of link (function 11), not with ACK.
                await SendFixedAsync(11, acd: HasClass1Pending, dfc: _settings.DfcBusyMode, "Status of link", "Link", cancellationToken).ConfigureAwait(false);
                return;

            case 10: // request class 1
                _counters.Class1Requests++;
                if (_settings.DfcBusyMode)
                {
                    await SendFixedAsync(9, acd: HasClass1Pending, dfc: true, "DFC busy during Class 1 request", "Class 1", cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (_class1Queue.Count > 0)
                {
                    var asdu = _class1Queue.Dequeue();
                    await SendUserDataAsync(asdu, acd: HasClass1Pending, "Class 1 data response", "Class 1", cancellationToken).ConfigureAwait(false);
                    return;
                }

                await SendFixedAsync(9, acd: false, dfc: false, "NO DATA - Class 1 queue empty", "Class 1", cancellationToken).ConfigureAwait(false);
                return;

            case 11: // request class 2
                _counters.Class2Requests++;
                _class2Polls++;
                UpdateProtectionModel(DateTime.UtcNow);
                if (_settings.DfcBusyMode)
                {
                    await SendFixedAsync(9, acd: HasClass1Pending, dfc: true, "DFC busy during Class 2 request", "Class 2", cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (HasClass1Pending)
                {
                    await SendFixedAsync(9, acd: true, dfc: false, "Class 2 response / ACD indicates pending protection event", "Class 2", cancellationToken).ConfigureAwait(false);
                    return;
                }

                await SendUserDataAsync(BuildAnimatedCurrentAsdu(), acd: false, "Class 2 animated current measurand", "Class 2", cancellationToken).ConfigureAwait(false);
                return;

            default:
                _counters.UnknownRequests++;
                await SendFixedAsync(1, acd: HasClass1Pending, dfc: false, $"NACK unsupported primary function {functionCode}", "Link", cancellationToken).ConfigureAwait(false);
                return;
        }
    }

    private async Task RespondToVariableCommandAsync(AsduDecode asdu, CancellationToken cancellationToken)
    {
        UpdateProtectionModel(DateTime.UtcNow);

        switch (asdu.TypeId)
        {
            case 7: // General Interrogation
                _counters.GiRequests++;
                SeedGeneralInterrogationBurst(scn: asdu.DataBytes.Count >= 1 ? asdu.DataBytes[0] : (byte)0);
                await SendFixedAsync(0, acd: HasClass1Pending, dfc: false, "ACK General Interrogation; ACD raised", "Class 2", cancellationToken).ConfigureAwait(false);
                return;

            case 6: // Clock Sync
                _counters.ClockSyncRequests++;
                // IEC 60870-5-103 7.4.2: an addressed clock synchronization is confirmed by ASDU 6, cause 8, with the
                // station's time after the synchronization, in class 1.
                ApplyClockSync(asdu);
                _class1Queue.Enqueue(ClockSyncConfirmation());
                MarkQueueDepth();
                await SendFixedAsync(0, acd: HasClass1Pending, dfc: false, "ACK Clock Synchronization", "Class 2", cancellationToken).ConfigureAwait(false);
                return;

            case 20: // General command / user command. Used by simulator as protection reset command.
                // IEC 60870-5-103 7.4.4: a general command is confirmed by ASDU 1 with the FUN and INF of the
                // command, cause 20 (positive) or 21 (negative), the DCO as DPI and the RII as SIN, in class 1; a
                // change of state it causes follows with cause 12 (remote operation).
                var dco = asdu.DataBytes.Count >= 1 ? asdu.DataBytes[0] : (byte)0;
                var rii = asdu.DataBytes.Count >= 2 ? asdu.DataBytes[1] : (byte)0;
                var fun = (byte)(asdu.FunctionType ?? 0);
                var inf = (byte)(asdu.InformationNumber ?? 0);
                if (asdu.FunctionType == _settings.ResetCommandFun && asdu.InformationNumber == _settings.ResetCommandInf)
                {
                    _class1Queue.Enqueue(DpiTimeTagged(fun, inf, dco, cot: 20, sin: rii));
                    MarkQueueDepth();
                    ResetProtectionLatch("master reset command", DateTime.UtcNow, cot: 12);
                    _counters.CommandResets++;
                    await SendFixedAsync(0, acd: HasClass1Pending, dfc: false, "ACK protection reset command", "Command", cancellationToken).ConfigureAwait(false);
                    return;
                }

                _counters.UnknownRequests++;
                _class1Queue.Enqueue(DpiTimeTagged(fun, inf, dco, cot: 21, sin: rii));
                MarkQueueDepth();
                await SendFixedAsync(0, acd: HasClass1Pending, dfc: false, $"ACK unsupported command FUN={asdu.FunctionType}, INF={asdu.InformationNumber}", "Command", cancellationToken).ConfigureAwait(false);
                return;

            default:
                _counters.UnknownRequests++;
                await SendFixedAsync(0, acd: HasClass1Pending, dfc: false, $"ACK variable ASDU Type {asdu.TypeId}", "Class 2", cancellationToken).ConfigureAwait(false);
                return;
        }
    }

    private void SeedGeneralInterrogationBurst(byte scn)
    {
        // IEC 60870-5-103 7.4.3: the indications answer with cause 9 and the scan number of the interrogation as
        // SIN, and the termination (ASDU 8) carries the same scan number.
        EnqueueProtectionSnapshot(cot: 9, sin: scn);
        EnqueueCurrentSnapshot(cot: 9);
        if (_settings.SeedGiEnd)
        {
            _class1Queue.Enqueue(GiEnd(scn));
        }

        MarkQueueDepth();
        AddEvent("STATE", "Class 1", "GI data queue seeded", $"Queue depth={_class1Queue.Count}; GI END={(_settings.SeedGiEnd ? "enabled" : "disabled")}.");
    }

    private void UpdateProtectionModel(DateTime utcNow)
    {
        if (!_settings.EnableProtectionBehavior)
        {
            return;
        }

        if (_pickupLatched && !_tripLatched && _tripDueUtc.HasValue && utcNow >= _tripDueUtc.Value)
        {
            _tripLatched = true;
            var phase = _activePhase ?? ProtectionPhase.A;
            _class1Queue.Enqueue(DpiTimeTagged(FunTrip, InfForPhase(phase), DpiOn, cot: 1));
            _counters.TripEvents++;
            _tripDueUtc = null;
            AddEvent("STATE", "Protection", $"Trip {PhaseText(phase)} ON queued", $"Trip followed pickup after {_settings.TripDelayMs} ms. Signals stay latched until reset.");
            MarkQueueDepth();
        }

        if ((_pickupLatched || _tripLatched) && _autoResetDueUtc.HasValue && utcNow >= _autoResetDueUtc.Value)
        {
            ResetProtectionLatch("auto reset timeout", utcNow);
            _counters.AutoResets++;
            return;
        }

        if (!_pickupLatched && !_tripLatched && utcNow >= _nextFaultUtc)
        {
            StartProtectionFault(utcNow);
        }
    }

    private void StartProtectionFault(DateTime utcNow)
    {
        var phase = PickRandomPhase();
        _activePhase = phase;
        _pickupLatched = true;
        _tripLatched = false;
        _tripDueUtc = utcNow.AddMilliseconds(Math.Max(1, _settings.TripDelayMs));
        _autoResetDueUtc = utcNow.AddSeconds(Math.Max(1, _settings.AutoResetSeconds));
        _nextFaultUtc = DateTime.MaxValue;

        _class1Queue.Enqueue(DpiTimeTagged(FunPickup, InfForPhase(phase), DpiOn, cot: 1));
        _counters.ProtectionCycles++;
        _counters.PickupEvents++;
        AddEvent("STATE", "Protection", $"Pickup {PhaseText(phase)} ON queued", $"Trip will be queued after {_settings.TripDelayMs} ms. Auto reset in {_settings.AutoResetSeconds} s unless master sends reset command FUN={_settings.ResetCommandFun}, INF={_settings.ResetCommandInf}.");
        MarkQueueDepth();
    }

    private void ResetProtectionLatch(string reason, DateTime utcNow, byte cot = 1)
    {
        if (!_pickupLatched && !_tripLatched)
        {
            _nextFaultUtc = utcNow.AddSeconds(Math.Max(1, _settings.FaultRepeatDelaySeconds));
            return;
        }

        var phase = _activePhase ?? ProtectionPhase.A;
        if (_tripLatched)
        {
            _class1Queue.Enqueue(DpiTimeTagged(FunTrip, InfForPhase(phase), DpiOff, cot));
        }

        if (_pickupLatched)
        {
            _class1Queue.Enqueue(DpiTimeTagged(FunPickup, InfForPhase(phase), DpiOff, cot));
        }

        _pickupLatched = false;
        _tripLatched = false;
        _tripDueUtc = null;
        _autoResetDueUtc = null;
        _activePhase = null;
        _nextFaultUtc = utcNow.AddSeconds(Math.Max(1, _settings.FaultRepeatDelaySeconds));

        AddEvent("STATE", "Protection", "Protection latch reset", $"Reason={reason}. Next pickup cycle after {_settings.FaultRepeatDelaySeconds} s.");
        MarkQueueDepth();
    }

    private void EnqueueProtectionSnapshot(byte cot, byte sin)
    {
        foreach (var phase in new[] { ProtectionPhase.A, ProtectionPhase.B, ProtectionPhase.V })
        {
            var pickupOn = _pickupLatched && _activePhase == phase;
            var tripOn = _tripLatched && _activePhase == phase;
            _class1Queue.Enqueue(DpiTimeTagged(FunPickup, InfForPhase(phase), pickupOn ? DpiOn : DpiOff, cot, sin));
            _class1Queue.Enqueue(DpiTimeTagged(FunTrip, InfForPhase(phase), tripOn ? DpiOn : DpiOff, cot, sin));
        }
    }

    private void EnqueueCurrentSnapshot(byte cot)
    {
        foreach (var asdu in BuildCurrentAsdus(cot))
        {
            _class1Queue.Enqueue(asdu);
        }
    }

    private byte[] BuildAnimatedCurrentAsdu()
    {
        var phase = NextCurrentPhase();
        _counters.CurrentFrames++;
        return Measurand(fun: FunCurrent, inf: InfForPhase(phase), amps: CurrentValueForPhase(phase), cot: 2);
    }

    private IEnumerable<byte[]> BuildCurrentAsdus(byte cot)
    {
        yield return Measurand(fun: FunCurrent, inf: 1, amps: CurrentValueForPhase(ProtectionPhase.A), cot: cot);
        yield return Measurand(fun: FunCurrent, inf: 2, amps: CurrentValueForPhase(ProtectionPhase.B), cot: cot);
        yield return Measurand(fun: FunCurrent, inf: 3, amps: CurrentValueForPhase(ProtectionPhase.V), cot: cot);
    }

    private ProtectionPhase NextCurrentPhase()
    {
        var index = _class2Polls % 3;
        return index == 1 ? ProtectionPhase.A : index == 2 ? ProtectionPhase.B : ProtectionPhase.V;
    }

    private double CurrentValueForPhase(ProtectionPhase phase)
    {
        _currentAngle += 0.29;
        var baseAmp = 110.0 + 12.0 * Math.Sin(_currentAngle + (int)phase);
        if ((_pickupLatched || _tripLatched) && _activePhase == phase)
        {
            baseAmp = _tripLatched ? 680.0 : 420.0;
            baseAmp += 35.0 * Math.Sin(_currentAngle * 3.0);
        }

        return baseAmp;
    }

    private async Task SendFixedAsync(int functionCode, bool acd, bool dfc, string summary, string dataClass, CancellationToken cancellationToken)
    {
        var control = (byte)(functionCode & 0x0F);
        if (dfc) control |= 0x10;
        if (acd) control |= 0x20;
        var frame = Ft12FrameBuilder.Fixed(control, _settings.LinkAddress);
        await SendFrameAsync(frame, summary, dataClass, cancellationToken).ConfigureAwait(false);

        if (functionCode == 0) _counters.AckResponses++;
        if (functionCode == 9) _counters.NoDataResponses++;
        if (dfc) _counters.DfcBusyResponses++;
    }

    private async Task SendUserDataAsync(IReadOnlyList<byte> asdu, bool acd, string summary, string dataClass, CancellationToken cancellationToken)
    {
        var control = (byte)0x08;
        if (acd) control |= 0x20;
        var frame = Ft12FrameBuilder.Variable(control, _settings.LinkAddress, asdu);
        await SendFrameAsync(frame, summary, dataClass, cancellationToken).ConfigureAwait(false);
        _counters.UserDataResponses++;
    }

    private async Task SendFrameAsync(byte[] frame, string summary, string dataClass, CancellationToken cancellationToken)
    {
        if (_settings.BadChecksumMode && frame.Length >= 5)
        {
            frame[^2] = unchecked((byte)(frame[^2] + 1));
            _counters.BadChecksumResponses++;
        }

        if (_settings.TurnaroundDelayMs > 0)
        {
            await Task.Delay(_settings.TurnaroundDelayMs, cancellationToken).ConfigureAwait(false);
        }

        await _transport.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        _counters.TxFrames++;
        AddEvent("TX", dataClass, summary, ToHex(frame));
    }

    // ASDU 1 (IEC 60870-5-103 7.3.1.1): DPI, CP32Time2a (four octets), SIN.
    private byte[] DpiTimeTagged(byte fun, byte inf, byte dpi, byte cot, byte sin = 0)
    {
        var time = Iec103AsduBuilder.EncodeCp32Time2a(StationTime);
        return new[]
        {
            (byte)0x01, (byte)0x81, cot, _settings.CommonAddress, fun, inf, dpi,
            time[0], time[1], time[2], time[3], sin
        };
    }

    // ASDU 9 (IEC 60870-5-103 7.3.1.8): VSQ with SQ = 0 and the number of measurands, then one MEA of two octets per
    // measurand. MEA (7.2.6.8): OV in bit 1, ER in bit 2, MVAL in bits 4 to 16, a 13-bit two's complement fraction of
    // the full scale (CurrentFullScaleAmps).
    private byte[] Measurand(byte fun, byte inf, double amps, byte cot)
    {
        var mval = (int)Math.Round(amps / _settings.CurrentFullScaleAmps * 4096.0);
        var overflow = mval > 4095 || mval < -4096;
        mval = Math.Clamp(mval, -4096, 4095);
        var mea = (ushort)(((mval << 3) & 0xFFF8) | (overflow ? 0x01 : 0x00));
        return new[]
        {
            (byte)0x09, (byte)0x01, cot, _settings.CommonAddress, fun, inf,
            (byte)(mea & 0xFF), (byte)(mea >> 8)
        };
    }

    // ASDU 5 (IEC 60870-5-103 7.3.1.5): COL, eight ASCII characters, four octets of software identification; cause
    // and INF from table 8.
    private byte[] Identification(byte cot, byte inf)
    {
        var version = typeof(Iec103SlaveSimulatorSession).Assembly.GetName().Version ?? new Version(0, 0);
        return new byte[] { 0x05, 0x81, cot, _settings.CommonAddress, IdentificationFun, inf, CompatibilityLevel }
            .Concat(System.Text.Encoding.ASCII.GetBytes(IdentificationText.PadRight(8).Substring(0, 8)))
            .Concat(new[] { (byte)version.Major, (byte)version.Minor, (byte)Math.Max(0, version.Build), (byte)Math.Max(0, version.Revision) })
            .ToArray();
    }

    private void EnqueueIdentification(byte cot, byte inf)
    {
        _class1Queue.Enqueue(Identification(cot, inf));
        MarkQueueDepth();
    }

    // ASDU 8 (IEC 60870-5-103 7.3.1.7): the scan number of the general interrogation it terminates.
    private byte[] GiEnd(byte scn) => new[]
    {
        (byte)0x08, (byte)0x81, (byte)0x0A, _settings.CommonAddress, (byte)0xFF, (byte)0x00, scn
    };

    private DateTime StationTime => DateTime.Now + _clockOffset;

    // ASDU 6 (IEC 60870-5-103 7.3.1.6, 7.4.2): the clock is set to the CP56Time2a received; a time flagged invalid
    // (IV) or not a date is not applied.
    private void ApplyClockSync(AsduDecode asdu)
    {
        var b = asdu.DataBytes;
        if (b.Count < 7 || (b[2] & 0x80) != 0)
        {
            AddEvent("STATE", "Class 2", "Clock synchronization not applied", "Time missing or flagged invalid.");
            return;
        }

        try
        {
            var received = new DateTime(2000 + (b[6] & 0x7F), b[5] & 0x0F, b[4] & 0x1F, b[3] & 0x1F, b[2] & 0x3F, 0, DateTimeKind.Local)
                .AddMilliseconds(b[0] | (b[1] << 8));
            _clockOffset = received - DateTime.Now;
            AddEvent("STATE", "Class 2", "Clock synchronized", $"Station time {received:yyyy-MM-dd HH:mm:ss.fff}.");
        }
        catch (ArgumentOutOfRangeException)
        {
            AddEvent("STATE", "Class 2", "Clock synchronization not applied", "Time is not a valid date.");
        }
    }

    private byte[] ClockSyncConfirmation()
    {
        var t = StationTime;
        var ms = (ushort)(t.Second * 1000 + t.Millisecond);
        var dayOfWeek = t.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)t.DayOfWeek;
        return new[]
        {
            (byte)0x06, (byte)0x81, (byte)0x08, _settings.CommonAddress, (byte)0xFF, (byte)0x00,
            (byte)(ms & 0xFF), (byte)(ms >> 8), (byte)t.Minute, (byte)t.Hour, (byte)(t.Day | (dayOfWeek << 5)),
            (byte)t.Month, (byte)(t.Year % 100)
        };
    }

    private void MarkQueueDepth() => _counters.Class1QueueMaxDepth = Math.Max(_counters.Class1QueueMaxDepth, _class1Queue.Count);

    private ProtectionPhase PickRandomPhase()
    {
        var value = _random.Next(0, 3);
        return value == 0 ? ProtectionPhase.A : value == 1 ? ProtectionPhase.B : ProtectionPhase.V;
    }

    private static byte InfForPhase(ProtectionPhase phase) => phase switch
    {
        ProtectionPhase.A => 1,
        ProtectionPhase.B => 2,
        ProtectionPhase.V => 3,
        _ => 1
    };

    private static string PhaseText(ProtectionPhase phase) => phase switch
    {
        ProtectionPhase.A => "phase A",
        ProtectionPhase.B => "phase B",
        ProtectionPhase.V => "phase V/C",
        _ => "phase ?"
    };

    private static string ClassFromRequest(Ft12FrameDecode frame)
    {
        if (frame.LinkControl?.IsPrimaryRequestClass1 == true) return "Class 1";
        if (frame.LinkControl?.IsPrimaryRequestClass2 == true) return "Class 2";
        if (frame.Asdu?.TypeId == 7) return "Class 2";
        if (frame.Asdu?.TypeId == 6) return "Class 2";
        if (frame.Asdu?.TypeId == 20) return "Command";
        return "Link";
    }

    private void AddEvent(string direction, string dataClass, string summary, string detail)
    {
        var item = new Iec103SlaveSimulatorEvent
        {
            TimestampUtc = DateTime.UtcNow,
            Direction = direction,
            DataClass = dataClass,
            Summary = summary,
            Detail = detail,
            RawHex = LooksLikeHex(detail) ? detail : string.Empty
        };

        _events.Add(item);
        if (_events.Count > MaxRetainedEvents)
        {
            _events.RemoveAt(0);
        }

        EventRaised?.Invoke(this, item);
    }

    private static bool LooksLikeHex(string value) => value.Length >= 2 && value.All(c => char.IsWhiteSpace(c) || Uri.IsHexDigit(c));

    private static string ToHex(IReadOnlyList<byte> bytes) => string.Join(" ", bytes.Select(x => x.ToString("X2")));

    private const byte BroadcastLinkAddress = 255;
    private const byte IdentificationFun = 100;
    private const byte CompatibilityLevel = 2;
    private const string IdentificationText = "ARIEC103";
    private const byte FunPickup = 160;
    private const byte FunTrip = 161;
    private const byte FunCurrent = 144;
    private const byte DpiOff = 1;
    private const byte DpiOn = 2;

    private enum ProtectionPhase
    {
        A = 1,
        B = 2,
        V = 3
    }
}
