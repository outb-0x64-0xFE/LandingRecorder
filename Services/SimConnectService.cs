using System.Diagnostics;
using System.Runtime.InteropServices;
using LandingRecorder.Models;
using Microsoft.FlightSimulator.SimConnect;

namespace LandingRecorder.Services;

/// <summary>One sim frame: when it was received, where the aircraft was, and the recorded simvars' values then.</summary>
/// <param name="Timestamp">Receipt time on the <see cref="Stopwatch"/> (QPC) clock, the clock video frames are stamped with.</param>
public sealed record SimFrame(long Timestamp, PositionSample Position, IReadOnlyDictionary<string, double> Values);

/// <summary>
/// Owns the SimConnect connection and its connect/retry policy (retries every 5s on failure).
///
/// Data is requested every visual frame:
/// - The configurable recorded variables (<see cref="SetRecordedVariables"/>), each registered as its own
///   single-FLOAT64 data definition. One definition per variable means an unrecognized simvar name only
///   loses that variable (SimConnect reports it via an exception, which is logged by name) instead of
///   breaking the whole block.
/// - A fixed position definition (lat/lon, true heading, ground velocity, wind, AGL, on-ground), always requested:
///   it drives auto-capture/touchdown logic (<see cref="HeightAboveGroundFeet"/>/<see cref="SimOnGround"/>) and the
///   runway view (<see cref="LatestPosition"/>), and it marks the end of each frame: it's registered after the simvar
///   definitions (and re-registered after them whenever they change), so SimConnect, which sends a frame's data in
///   request order, delivers it last; its arrival raises <see cref="FrameReceived"/> with that frame's values.
///
/// Messages are received when SimConnect posts <see cref="WindowMessageId"/> to the owner window
/// (<see cref="ReceiveMessages"/>), so each frame is handled — and timestamped — as soon as it arrives; <see cref="Pump"/>
/// also receives, as a fallback, and handles (re)connecting.
///
/// Runway geometry comes from the facilities API: <see cref="RequestNearbyAirports"/> lists the airports the sim
/// has loaded around the aircraft, and each one nearby that wasn't fetched before gets a facility-data request
/// for its runways. Results accumulate in <see cref="KnownRunways"/> for the whole session (airports don't move).
/// </summary>
public sealed class SimConnectService : IDisposable
{
    /// <summary>The window message SimConnect posts to the owner window when messages are waiting.</summary>
    public const int WindowMessageId = 0x0402;

    // SimConnect's managed API takes IDs as Enum; these are cast from arbitrary uints for the dynamic definitions.
    private enum DataId : uint
    {
        AirportFacility = 3,
        AirportList = 4,
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct SingleValue
    {
        public double value;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct PositionData
    {
        public double latitude;
        public double longitude;
        public double headingTrue;
        public double velocityNorthFps;
        public double velocityEastFps;
        public double windDirectionTrue;
        public double windSpeedKnots;
        public double heightAboveGroundFeet;
        public double simOnGround;
    }

    // Facility-data structs: fields in the order they're added to the facility definition (RegisterFacilityDefinition).
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct FacilityAirport
    {
        public double latitude;
        public double longitude;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct FacilityRunway
    {
        public double latitude;
        public double longitude;
        public float headingTrue;
        public float lengthMeters;
        public float widthMeters;
        public int primaryNumber;
        public int primaryDesignator;
        public int secondaryNumber;
        public int secondaryDesignator;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct FacilityPavement
    {
        public float lengthMeters;
    }

    /// <summary>An airport whose facility data is being received; its runways keyed by their UniqueRequestId.</summary>
    private sealed class PendingAirport(string icao, DateTime requestedUtc)
    {
        public string Icao { get; } = icao;
        public DateTime RequestedUtc { get; } = requestedUtc;
        public Dictionary<uint, RunwayBuilder> Runways { get; } = [];
    }

    private sealed class RunwayBuilder(FacilityRunway data)
    {
        public FacilityRunway Data { get; } = data;
        public int ThresholdsReceived { get; set; }
        public float PrimaryThresholdMeters { get; set; }
        public float SecondaryThresholdMeters { get; set; }
    }

    // Airports the sim has loaded but that are farther than this aren't fetched.
    private const double AirportSearchRadiusFeet = 15_000 / RunwayGeometry.MetersPerFoot;
    private const uint FirstFacilityRequestId = 1_000_000;
    private static readonly TimeSpan FacilityRequestTimeout = TimeSpan.FromSeconds(10);
    // An airport whose runway request timed out this often isn't requested again this session.
    private const int MaxFacilityTimeouts = 3;
    // Only the most recent sent packets are remembered for naming the culprit of a SimConnect exception.
    private const int MaxRememberedPackets = 500;

    private const uint FirstDynamicId = 100;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly Dictionary<uint, string> _definitionNames = [];
    private readonly Dictionary<uint, string> _sentPacketDescriptions = [];
    private readonly Queue<uint> _sentPacketOrder = new();
    private readonly Dictionary<string, double> _latestValues = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<PlotVariable> _recordedVariables = [];
    private uint _nextDynamicId = FirstDynamicId;
    // The position definition's (and request's) current ID; a fresh one each time it's re-registered, see the class remarks.
    private uint? _positionDefineId;
    private readonly Dictionary<uint, PendingAirport> _pendingAirports = [];
    private readonly HashSet<string> _requestedAirports = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _facilityTimeouts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RunwayInfo> _knownRunways = [];
    private uint _nextFacilityRequestId = FirstFacilityRequestId;
    private IntPtr _ownerWindowHandle;
    private SimConnect? _simConnect;
    private DateTime _nextRetryUtc = DateTime.MinValue;
    // Failed attempts since the last successful connection (or start/disconnect). Only the first attempt of a
    // retry streak logs "initializing"/"failed", so a sim that isn't running doesn't spam app.log every 5s.
    private int _failedConnectAttempts;
    private bool _quitReceived;
    // Set while ReceiveMessage is dispatching, see ReceiveMessages.
    private bool _receiving;

    public bool IsConnected { get; private set; }

    /// <summary>Latest height AGL; NaN until the first sample of the current connection.</summary>
    public double HeightAboveGroundFeet { get; private set; } = double.NaN;

    /// <summary>Latest SIM ON GROUND; null until the first sample of the current connection.</summary>
    public bool? SimOnGround { get; private set; }

    /// <summary>Latest aircraft position/motion sample, or null before the first one after connecting.</summary>
    public PositionSample? LatestPosition { get; private set; }

    /// <summary>Runways of every airport fetched this session; append-only.</summary>
    public IReadOnlyList<RunwayInfo> KnownRunways => _knownRunways;

    /// <summary>True while facility data for some airport is still on its way.</summary>
    public bool HasPendingRunwayRequests => _pendingAirports.Count > 0;

    public event EventHandler<bool>? ConnectionStateChanged;

    /// <summary>Raised once per sim frame, on the thread receiving messages (the UI thread), when the frame is complete.</summary>
    public event EventHandler<SimFrame>? FrameReceived;

    public void Connect(IntPtr ownerWindowHandle)
    {
        _ownerWindowHandle = ownerWindowHandle;
        TryConnect();
    }

    /// <summary>
    /// Sets the simvars to request and record (joystick-axis variables are ignored). If connected,
    /// the previous dynamic definitions are cleared and the new ones registered immediately.
    /// </summary>
    public void SetRecordedVariables(IReadOnlyList<PlotVariable> variables)
    {
        _recordedVariables = variables.Where(variable => !variable.IsJoystickAxis && !string.IsNullOrEmpty(variable.Name)).ToList();
        if (_simConnect is null || !IsConnected)
        {
            return;
        }

        try
        {
            ClearDynamicDefinitions();
            RegisterDynamicDefinitions();
            RegisterPositionDefinition();
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Failed to re-register recorded simvars: {ex.Message}");
            Disconnect();
        }
    }

    /// <summary>
    /// Asks the sim for the airports it has loaded around the aircraft; those within
    /// <see cref="AirportSearchRadiusFeet"/> that weren't fetched yet get their runways requested.
    /// </summary>
    public void RequestNearbyAirports()
    {
        if (_simConnect is null || !IsConnected)
        {
            return;
        }

        try
        {
            _simConnect.RequestFacilitiesList_EX1(SIMCONNECT_FACILITY_LIST_TYPE.AIRPORT, DataId.AirportList);
            AppLogger.WriteLine(LatestPosition is { } position
                ? $"Runway search: requesting nearby airports at {position.Latitude:0.00000}, {position.Longitude:0.00000}, {position.HeightAglFeet:0} ft AGL."
                : "Runway search: requesting nearby airports.");
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Failed to request nearby airports: {ex.Message}");
        }
    }

    /// <summary>Periodic housekeeping: (re)connects when due, drops stale facility requests, and receives as a fallback.</summary>
    public void Pump()
    {
        if (IsConnected)
        {
            DropStaleFacilityRequests();
            ReceiveMessages();
        }
        else if (DateTime.UtcNow >= _nextRetryUtc)
        {
            TryConnect();
        }
    }

    /// <summary>
    /// Dispatches the waiting SimConnect messages (call on <see cref="WindowMessageId"/>). Not re-entrant: a frame
    /// handler can block the UI thread (e.g. starting video capture), and a blocking wait there may pump window
    /// messages, so this can be called again from inside a dispatch; that nested call is skipped (SimConnect posts its
    /// message again while data is waiting, and the timer's Pump receives anyway).
    /// </summary>
    public void ReceiveMessages()
    {
        if (!IsConnected || _receiving)
        {
            return;
        }

        _receiving = true;
        try
        {
            _simConnect?.ReceiveMessage();
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"SimConnect receive failed: {ex.Message}");
            Disconnect();
            return;
        }
        finally
        {
            _receiving = false;
        }

        // Disconnected here rather than in the callback, which runs inside ReceiveMessage.
        if (_quitReceived)
        {
            AppLogger.WriteLine("Simulator closed the SimConnect connection.");
            Disconnect();
        }
    }

    private void TryConnect()
    {
        try
        {
            if (_failedConnectAttempts == 0)
            {
                AppLogger.WriteLine("SimConnect initializing...");
            }

            _simConnect = new SimConnect("LandingRecorder", _ownerWindowHandle, WindowMessageId, null, 0);
            _simConnect.OnRecvQuit += (_, _) => _quitReceived = true;
            _simConnect.OnRecvSimobjectData += OnRecvSimobjectData;
            _simConnect.OnRecvException += OnRecvException;
            _simConnect.OnRecvAirportList += OnRecvAirportList;
            _simConnect.OnRecvFacilityData += OnRecvFacilityData;
            _simConnect.OnRecvFacilityDataEnd += OnRecvFacilityDataEnd;

            RegisterFacilityDefinition();
            RegisterDynamicDefinitions();
            RegisterPositionDefinition();

            AppLogger.WriteLine(_failedConnectAttempts == 0
                ? "SimConnect initialized successfully."
                : $"SimConnect initialized successfully after {_failedConnectAttempts + 1} attempts.");
            _failedConnectAttempts = 0;
            SetConnected(true);
        }
        catch (Exception ex)
        {
            if (_failedConnectAttempts == 0)
            {
                AppLogger.WriteLine($"Failed to initialize SimConnect: {ex.Message} (retrying every {RetryDelay.TotalSeconds:0}s, further failures not logged)");
            }
            _failedConnectAttempts++;
            DisposeSimConnect();
            SetConnected(false);
            _nextRetryUtc = DateTime.UtcNow.Add(RetryDelay);
        }
    }

    /// <summary>
    /// (Re)registers the position definition and request under a fresh ID, after the simvar requests, so it's the
    /// last request and therefore the last data of each frame (see the class remarks).
    /// </summary>
    private void RegisterPositionDefinition()
    {
        var simConnect = _simConnect!;
        if (_positionDefineId is uint previous)
        {
            simConnect.RequestDataOnSimObject((DataId)previous, (DataId)previous, SimConnect.SIMCONNECT_OBJECT_ID_USER, SIMCONNECT_PERIOD.NEVER, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);
            simConnect.ClearDataDefinition((DataId)previous);
        }

        var defineId = (DataId)_nextDynamicId;
        _positionDefineId = _nextDynamicId++;
        AddDatum(defineId, "PLANE LATITUDE", "degrees");
        AddDatum(defineId, "PLANE LONGITUDE", "degrees");
        AddDatum(defineId, "PLANE HEADING DEGREES TRUE", "degrees");
        AddDatum(defineId, "VELOCITY WORLD Z", "feet per second");
        AddDatum(defineId, "VELOCITY WORLD X", "feet per second");
        AddDatum(defineId, "AMBIENT WIND DIRECTION", "degrees");
        AddDatum(defineId, "AMBIENT WIND VELOCITY", "knots");
        AddDatum(defineId, "PLANE ALT ABOVE GROUND", "feet");
        AddDatum(defineId, "SIM ON GROUND", "Bool");
        simConnect.RegisterDataDefineStruct<PositionData>(defineId);
        simConnect.RequestDataOnSimObject(defineId, defineId, SimConnect.SIMCONNECT_OBJECT_ID_USER, SIMCONNECT_PERIOD.VISUAL_FRAME, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);
        RememberLastPacket("position request");
    }

    /// <summary>
    /// Airport → runways → each end's displaced threshold. The thresholds arrive as PAVEMENT children of their
    /// runway, primary first (definition order); the facility data carries no other way to tell them apart.
    /// </summary>
    private void RegisterFacilityDefinition()
    {
        var simConnect = _simConnect!;
        foreach (var field in new[]
        {
            "OPEN AIRPORT", "LATITUDE", "LONGITUDE",
            "OPEN RUNWAY", "LATITUDE", "LONGITUDE", "HEADING", "LENGTH", "WIDTH",
            "PRIMARY_NUMBER", "PRIMARY_DESIGNATOR", "SECONDARY_NUMBER", "SECONDARY_DESIGNATOR",
            "OPEN PRIMARY_THRESHOLD", "LENGTH", "CLOSE PRIMARY_THRESHOLD",
            "OPEN SECONDARY_THRESHOLD", "LENGTH", "CLOSE SECONDARY_THRESHOLD",
            "CLOSE RUNWAY", "CLOSE AIRPORT",
        })
        {
            simConnect.AddToFacilityDefinition(DataId.AirportFacility, field);
            RememberLastPacket($"facility field '{field}'");
        }

        simConnect.RegisterFacilityDataDefineStruct<FacilityAirport>(SIMCONNECT_FACILITY_DATA_TYPE.AIRPORT);
        simConnect.RegisterFacilityDataDefineStruct<FacilityRunway>(SIMCONNECT_FACILITY_DATA_TYPE.RUNWAY);
        simConnect.RegisterFacilityDataDefineStruct<FacilityPavement>(SIMCONNECT_FACILITY_DATA_TYPE.PAVEMENT);
    }

    private void OnRecvAirportList(SimConnect sender, SIMCONNECT_RECV_AIRPORT_LIST data)
    {
        if (LatestPosition is not { } position || data.rgData is null)
        {
            return;
        }

        var airports = data.rgData.OfType<SIMCONNECT_DATA_FACILITY_AIRPORT>().ToList();
        var nearby = airports
            .Where(airport => !string.IsNullOrWhiteSpace(airport.Ident)
                && RunwayGeometry.DistanceFeet(position.Latitude, position.Longitude, airport.Latitude, airport.Longitude) <= AirportSearchRadiusFeet)
            .ToList();
        var toRequest = nearby.Where(airport => !_requestedAirports.Contains(airport.Ident)).ToList();
        AppLogger.WriteLine($"Airport list (part {data.dwEntryNumber + 1}/{data.dwOutOf}): {airports.Count} loaded in sim, {nearby.Count} within {AirportSearchRadiusFeet * RunwayGeometry.MetersPerFoot / 1000:0} km"
            + (nearby.Count > 0 ? $" ({string.Join(", ", nearby.Select(airport => airport.Ident))})" : "")
            + (toRequest.Count > 0 ? $"; requesting runways of {string.Join(", ", toRequest.Select(airport => airport.Ident))}" : "; nothing new to request"));

        foreach (var airport in toRequest)
        {
            var requestId = _nextFacilityRequestId++;
            try
            {
                _simConnect!.RequestFacilityData(DataId.AirportFacility, (DataId)requestId, airport.Ident, airport.Region ?? "");
                RememberLastPacket($"facility request for '{airport.Ident}'");
            }
            catch (Exception ex)
            {
                AppLogger.WriteLine($"Failed to request runways of {airport.Ident}: {ex.Message}");
                continue;
            }

            _requestedAirports.Add(airport.Ident);
            _pendingAirports[requestId] = new PendingAirport(airport.Ident, DateTime.UtcNow);
        }
    }

    private void OnRecvFacilityData(SimConnect sender, SIMCONNECT_RECV_FACILITY_DATA data)
    {
        if (!_pendingAirports.TryGetValue(data.UserRequestId, out var airport) || data.Data is not { Length: > 0 })
        {
            return;
        }

        switch ((SIMCONNECT_FACILITY_DATA_TYPE)data.Type)
        {
            case SIMCONNECT_FACILITY_DATA_TYPE.RUNWAY:
                airport.Runways[data.UniqueRequestId] = new RunwayBuilder((FacilityRunway)data.Data[0]);
                break;

            case SIMCONNECT_FACILITY_DATA_TYPE.PAVEMENT when airport.Runways.TryGetValue(data.ParentUniqueRequestId, out var runway):
                var lengthMeters = ((FacilityPavement)data.Data[0]).lengthMeters;
                if (runway.ThresholdsReceived++ == 0)
                {
                    runway.PrimaryThresholdMeters = lengthMeters;
                }
                else
                {
                    runway.SecondaryThresholdMeters = lengthMeters;
                }
                break;
        }
    }

    private void OnRecvFacilityDataEnd(SimConnect sender, SIMCONNECT_RECV_FACILITY_DATA_END data)
    {
        if (!_pendingAirports.Remove(data.RequestId, out var airport))
        {
            return;
        }

        var runways = airport.Runways.Values.Select(builder => new RunwayInfo(
                airport.Icao,
                RunwayInfo.FormatDesignator(builder.Data.primaryNumber, builder.Data.primaryDesignator),
                RunwayInfo.FormatDesignator(builder.Data.secondaryNumber, builder.Data.secondaryDesignator),
                builder.Data.latitude,
                builder.Data.longitude,
                builder.Data.headingTrue,
                builder.Data.lengthMeters / RunwayGeometry.MetersPerFoot,
                builder.Data.widthMeters / RunwayGeometry.MetersPerFoot,
                Math.Max(0, builder.PrimaryThresholdMeters) / RunwayGeometry.MetersPerFoot,
                Math.Max(0, builder.SecondaryThresholdMeters) / RunwayGeometry.MetersPerFoot))
            .Where(runway => runway.LengthFeet > 0)
            .ToList();

        _knownRunways.AddRange(runways);
        if (runways.Count > 0)
        {
            AppLogger.WriteLine($"Airport {airport.Icao} runways: {string.Join(", ", runways.Select(r => $"{r.PrimaryDesignator}/{r.SecondaryDesignator} {r.LengthFeet:0}x{r.WidthFeet:0} ft hdg {r.HeadingTrue:0.0}T thr {r.PrimaryDisplacedThresholdFeet:0}/{r.SecondaryDisplacedThresholdFeet:0} ft"))}");
        }
    }

    /// <summary>
    /// Forgets requests that never completed, so they don't hold up a save and can be retried — up to
    /// <see cref="MaxFacilityTimeouts"/> times per airport, after which it isn't requested again this session.
    /// </summary>
    private void DropStaleFacilityRequests()
    {
        foreach (var (requestId, airport) in _pendingAirports.Where(pair => DateTime.UtcNow - pair.Value.RequestedUtc > FacilityRequestTimeout).ToList())
        {
            _pendingAirports.Remove(requestId);
            var timeouts = _facilityTimeouts[airport.Icao] = _facilityTimeouts.GetValueOrDefault(airport.Icao) + 1;
            if (timeouts < MaxFacilityTimeouts)
            {
                AppLogger.WriteLine($"Runway request for {airport.Icao} timed out (will be retried).");
                _requestedAirports.Remove(airport.Icao);
            }
            else
            {
                // Left in _requestedAirports, so it isn't requested again.
                AppLogger.WriteLine($"Runway request for {airport.Icao} timed out {timeouts} times; not requesting it again this session.");
            }
        }
    }

    private void RegisterDynamicDefinitions()
    {
        var simConnect = _simConnect!;
        foreach (var variable in _recordedVariables)
        {
            var id = _nextDynamicId++;
            var defineId = (DataId)id;
            AddDatum(defineId, variable.Name!, variable.Units ?? "");
            simConnect.RegisterDataDefineStruct<SingleValue>(defineId);
            simConnect.RequestDataOnSimObject(defineId, defineId, SimConnect.SIMCONNECT_OBJECT_ID_USER, SIMCONNECT_PERIOD.VISUAL_FRAME, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);
            RememberLastPacket($"request for '{variable.Name}'");
            _definitionNames[id] = variable.Name!;
        }

        if (_recordedVariables.Count > 0)
        {
            AppLogger.WriteLine($"Recording simvars: {string.Join(", ", _recordedVariables.Select(v => $"{v.Name} [{v.Units}]"))}");
        }
    }

    private void ClearDynamicDefinitions()
    {
        var simConnect = _simConnect!;
        foreach (var id in _definitionNames.Keys)
        {
            var defineId = (DataId)id;
            simConnect.RequestDataOnSimObject(defineId, defineId, SimConnect.SIMCONNECT_OBJECT_ID_USER, SIMCONNECT_PERIOD.NEVER, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);
            simConnect.ClearDataDefinition(defineId);
        }

        _definitionNames.Clear();
        _latestValues.Clear();
    }

    private void AddDatum(DataId defineId, string name, string units)
    {
        _simConnect!.AddToDataDefinition(defineId, name, units, SIMCONNECT_DATATYPE.FLOAT64, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        RememberLastPacket($"'{name}' [{units}]");
    }

    /// <summary>
    /// Records what the last sent packet was, so a later SimConnect exception can name the culprit. Only the
    /// most recent <see cref="MaxRememberedPackets"/> are kept; exceptions refer to recent packets anyway.
    /// </summary>
    private void RememberLastPacket(string description)
    {
        try
        {
            var sendId = _simConnect!.GetLastSentPacketID();
            if (_sentPacketDescriptions.TryAdd(sendId, description))
            {
                _sentPacketOrder.Enqueue(sendId);
            }
            else
            {
                _sentPacketDescriptions[sendId] = description;
            }

            while (_sentPacketOrder.Count > MaxRememberedPackets)
            {
                _sentPacketDescriptions.Remove(_sentPacketOrder.Dequeue());
            }
        }
        catch
        {
            // Diagnostics only.
        }
    }

    private void OnRecvException(SimConnect sender, SIMCONNECT_RECV_EXCEPTION data)
    {
        var exception = (SIMCONNECT_EXCEPTION)data.dwException;
        var culprit = _sentPacketDescriptions.TryGetValue(data.dwSendID, out var description) ? description : $"packet {data.dwSendID}";
        AppLogger.WriteLine($"SimConnect exception {exception} for {culprit} (index {data.dwIndex}).");
    }

    private void Disconnect()
    {
        DisposeSimConnect();
        SetConnected(false);
        _nextRetryUtc = DateTime.UtcNow.Add(RetryDelay);
    }

    private void SetConnected(bool connected)
    {
        if (IsConnected == connected)
        {
            return;
        }

        IsConnected = connected;
        ConnectionStateChanged?.Invoke(this, connected);
    }

    private void DisposeSimConnect()
    {
        try
        {
            _simConnect?.Dispose();
        }
        catch
        {
            // Best-effort cleanup only.
        }

        _simConnect = null;
        // Unfinished airport requests are retried after reconnecting; completed ones stay cached.
        if (_pendingAirports.Count > 0)
        {
            AppLogger.WriteLine($"Runway requests dropped on disconnect (will be retried): {string.Join(", ", _pendingAirports.Values.Select(airport => airport.Icao))}");
        }

        foreach (var airport in _pendingAirports.Values)
        {
            _requestedAirports.Remove(airport.Icao);
        }

        _pendingAirports.Clear();
        _quitReceived = false;
        // Unknown until the next connection delivers data, so values from before a disconnect can't combine
        // with the first ones after it into a fake touchdown or auto-start (e.g. after a sim restart).
        HeightAboveGroundFeet = double.NaN;
        SimOnGround = null;
        LatestPosition = null;
        _positionDefineId = null;
        _definitionNames.Clear();
        _sentPacketDescriptions.Clear();
        _sentPacketOrder.Clear();
        _latestValues.Clear();
    }

    private void OnRecvSimobjectData(SimConnect sender, SIMCONNECT_RECV_SIMOBJECT_DATA data)
    {
        if (data.dwData is not { Length: > 0 })
        {
            return;
        }

        if (data.dwDefineID == _positionDefineId)
        {
            // Stamped first thing, as close to its arrival as possible.
            var timestamp = Stopwatch.GetTimestamp();
            var position = (PositionData)data.dwData[0];
            var sample = new PositionSample(
                position.latitude,
                position.longitude,
                position.headingTrue,
                position.velocityNorthFps,
                position.velocityEastFps,
                position.windDirectionTrue,
                position.windSpeedKnots,
                position.heightAboveGroundFeet,
                position.simOnGround != 0);
            LatestPosition = sample;
            HeightAboveGroundFeet = sample.HeightAglFeet;
            SimOnGround = sample.OnGround;

            // The position is the last data of a frame, so the simvars' latest values are this frame's.
            FrameReceived?.Invoke(this, new SimFrame(timestamp, sample, new Dictionary<string, double>(_latestValues, StringComparer.OrdinalIgnoreCase)));
        }
        else if (_definitionNames.TryGetValue(data.dwDefineID, out var name))
        {
            _latestValues[name] = ((SingleValue)data.dwData[0]).value;
        }
    }

    public void Dispose() => DisposeSimConnect();
}
