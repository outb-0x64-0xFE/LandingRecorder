using System.Runtime.InteropServices;
using LandingRecorder.Models;
using Microsoft.FlightSimulator.SimConnect;

namespace LandingRecorder.Services;

/// <summary>
/// Owns the SimConnect connection and its connect/retry policy (retries every 5s on failure).
///
/// Two kinds of data are requested every visual frame:
/// - A fixed control definition (PLANE ALT ABOVE GROUND in feet, SIM ON GROUND) that's always monitored
///   for auto-capture/touchdown logic, regardless of plot-line settings. Exposed as typed properties;
///   it's not recorded unless a plot line also references those simvars.
/// - The configurable recorded variables (<see cref="SetRecordedVariables"/>), each registered as its own
///   single-FLOAT64 data definition. One definition per variable means an unrecognized simvar name only
///   loses that variable (SimConnect reports it via an exception, which is logged by name) instead of
///   breaking the whole block. Latest values are exposed via <see cref="GetRecordedValuesSnapshot"/>.
/// - A fixed position definition (lat/lon, true heading, ground velocity, wind, AGL, on-ground) for the runway
///   view, exposed as <see cref="LatestPosition"/>.
///
/// Runway geometry comes from the facilities API: <see cref="RequestNearbyAirports"/> lists the airports the sim
/// has loaded around the aircraft, and each one nearby that wasn't fetched before gets a facility-data request
/// for its runways. Results accumulate in <see cref="KnownRunways"/> for the whole session (airports don't move).
/// </summary>
public sealed class SimConnectService : IDisposable
{
    // SimConnect's managed API takes IDs as Enum; these are cast from arbitrary uints for the dynamic definitions.
    private enum DataId : uint
    {
        Control = 1,
        Position = 2,
        AirportFacility = 3,
        AirportList = 4,
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct ControlData
    {
        public double heightAboveGroundFeet;
        public double simOnGround;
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

    private const uint FirstDynamicId = 100;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly Dictionary<uint, string> _definitionNames = [];
    private readonly Dictionary<uint, string> _sentPacketDescriptions = [];
    private readonly Dictionary<string, double> _latestValues = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<PlotVariable> _recordedVariables = [];
    private uint _nextDynamicId = FirstDynamicId;
    private readonly Dictionary<uint, PendingAirport> _pendingAirports = [];
    private readonly HashSet<string> _requestedAirports = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RunwayInfo> _knownRunways = [];
    private uint _nextFacilityRequestId = FirstFacilityRequestId;
    private IntPtr _ownerWindowHandle;
    private SimConnect? _simConnect;
    private DateTime _nextRetryUtc = DateTime.MinValue;
    // Failed attempts since the last successful connection (or start/disconnect). Only the first attempt of a
    // retry streak logs "initializing"/"failed", so a sim that isn't running doesn't spam app.log every 5s.
    private int _failedConnectAttempts;
    private bool _quitReceived;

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
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Failed to re-register recorded simvars: {ex.Message}");
            Disconnect();
        }
    }

    /// <summary>Latest value of each recorded simvar that has delivered data since (re)registration.</summary>
    public Dictionary<string, double> GetRecordedValuesSnapshot() => new(_latestValues, StringComparer.OrdinalIgnoreCase);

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

    public void Pump()
    {
        if (IsConnected)
        {
            DropStaleFacilityRequests();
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

            // Disconnected here rather than in the callback, which runs inside ReceiveMessage.
            if (_quitReceived)
            {
                AppLogger.WriteLine("Simulator closed the SimConnect connection.");
                Disconnect();
            }
        }
        else if (DateTime.UtcNow >= _nextRetryUtc)
        {
            TryConnect();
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

            _simConnect = new SimConnect("LandingRecorder", _ownerWindowHandle, 0x402, null, 0);
            _simConnect.OnRecvQuit += (_, _) => _quitReceived = true;
            _simConnect.OnRecvSimobjectData += OnRecvSimobjectData;
            _simConnect.OnRecvException += OnRecvException;
            _simConnect.OnRecvAirportList += OnRecvAirportList;
            _simConnect.OnRecvFacilityData += OnRecvFacilityData;
            _simConnect.OnRecvFacilityDataEnd += OnRecvFacilityDataEnd;

            AddDatum(DataId.Control, "PLANE ALT ABOVE GROUND", "feet");
            AddDatum(DataId.Control, "SIM ON GROUND", "Bool");
            _simConnect.RegisterDataDefineStruct<ControlData>(DataId.Control);
            _simConnect.RequestDataOnSimObject(DataId.Control, DataId.Control, SimConnect.SIMCONNECT_OBJECT_ID_USER, SIMCONNECT_PERIOD.VISUAL_FRAME, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);

            AddDatum(DataId.Position, "PLANE LATITUDE", "degrees");
            AddDatum(DataId.Position, "PLANE LONGITUDE", "degrees");
            AddDatum(DataId.Position, "PLANE HEADING DEGREES TRUE", "degrees");
            AddDatum(DataId.Position, "VELOCITY WORLD Z", "feet per second");
            AddDatum(DataId.Position, "VELOCITY WORLD X", "feet per second");
            AddDatum(DataId.Position, "AMBIENT WIND DIRECTION", "degrees");
            AddDatum(DataId.Position, "AMBIENT WIND VELOCITY", "knots");
            AddDatum(DataId.Position, "PLANE ALT ABOVE GROUND", "feet");
            AddDatum(DataId.Position, "SIM ON GROUND", "Bool");
            _simConnect.RegisterDataDefineStruct<PositionData>(DataId.Position);
            _simConnect.RequestDataOnSimObject(DataId.Position, DataId.Position, SimConnect.SIMCONNECT_OBJECT_ID_USER, SIMCONNECT_PERIOD.VISUAL_FRAME, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);

            RegisterFacilityDefinition();

            RegisterDynamicDefinitions();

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
            AppLogger.WriteLine($"Airport {airport.Icao} runways: {string.Join(", ", runways.Select(r => $"{r.PrimaryDesignator}/{r.SecondaryDesignator} {r.LengthFeet:0}x{r.WidthFeet:0} ft hdg {r.HeadingTrue:0.0}T thr {r.PrimaryDisplacedThresholdFeet:0}/{r.SecondaryDisplacedThresholdFeet:0} ft"))}");
    }

    /// <summary>Forgets requests that never completed, so they don't hold up a save and can be retried.</summary>
    private void DropStaleFacilityRequests()
    {
        foreach (var (requestId, airport) in _pendingAirports.Where(pair => DateTime.UtcNow - pair.Value.RequestedUtc > FacilityRequestTimeout).ToList())
        {
            AppLogger.WriteLine($"Runway request for {airport.Icao} timed out.");
            _pendingAirports.Remove(requestId);
            _requestedAirports.Remove(airport.Icao);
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

    /// <summary>Records what the last sent packet was, so a later SimConnect exception can name the culprit.</summary>
    private void RememberLastPacket(string description)
    {
        try
        {
            var sendId = _simConnect!.GetLastSentPacketID();
            _sentPacketDescriptions[sendId] = description;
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
        _definitionNames.Clear();
        _sentPacketDescriptions.Clear();
        _latestValues.Clear();
    }

    private void OnRecvSimobjectData(SimConnect sender, SIMCONNECT_RECV_SIMOBJECT_DATA data)
    {
        if (data.dwData is not { Length: > 0 })
        {
            return;
        }

        if (data.dwDefineID == (uint)DataId.Control)
        {
            var control = (ControlData)data.dwData[0];
            HeightAboveGroundFeet = control.heightAboveGroundFeet;
            SimOnGround = control.simOnGround != 0;
        }
        else if (data.dwDefineID == (uint)DataId.Position)
        {
            var position = (PositionData)data.dwData[0];
            LatestPosition = new PositionSample(
                position.latitude,
                position.longitude,
                position.headingTrue,
                position.velocityNorthFps,
                position.velocityEastFps,
                position.windDirectionTrue,
                position.windSpeedKnots,
                position.heightAboveGroundFeet,
                position.simOnGround != 0);
        }
        else if (_definitionNames.TryGetValue(data.dwDefineID, out var name))
        {
            _latestValues[name] = ((SingleValue)data.dwData[0]).value;
        }
    }

    public void Dispose() => DisposeSimConnect();
}
