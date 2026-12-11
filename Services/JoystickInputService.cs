using LandingRecorder.Models;
using SharpDX.DirectInput;

namespace LandingRecorder.Services;

/// <summary>
/// DirectInput game controllers: enumeration, per-device axis discovery, and reading the axes plot lines use.
/// Any number of devices can be acquired at once (e.g. stick + throttle + pedals); devices are identified by
/// product name, made unique with a " (2)", " (3)"... suffix (in InstanceGuid order) when identical devices are attached.
/// </summary>
public sealed class JoystickInputService : IDisposable
{
    private readonly List<DeviceInstance> _deviceInstances = [];
    private readonly List<string> _deviceNames = [];
    private readonly Dictionary<string, Joystick> _acquired = [];
    // Reused by ReadAxes: each device is polled once per frame however many of its axes are read.
    private readonly Dictionary<string, JoystickState?> _tickStates = [];
    // Devices whose last read failed (e.g. unplugged), with when to try re-acquiring them next: polling a lost device
    // throws, so it isn't polled on every frame but retried about once a second until it works again.
    private readonly Dictionary<string, DateTime> _lostDevicesRetryUtc = [];
    private static readonly TimeSpan LostDeviceRetryInterval = TimeSpan.FromSeconds(1);
    private DirectInput? _directInput;

    /// <summary>Names of the attached game controllers, in enumeration order.</summary>
    public IReadOnlyList<string> DeviceNames => _deviceNames;

    /// <summary>Whether <paramref name="deviceName"/> is attached and acquired, i.e. its axes are being read.</summary>
    public bool IsAcquired(string deviceName) => _acquired.ContainsKey(deviceName);

    /// <summary>Re-enumerates the attached devices, then acquires <paramref name="devicesToAcquire"/> (see <see cref="AcquireDevices"/>).</summary>
    public void RefreshDevices(IEnumerable<string> devicesToAcquire)
    {
        ReleaseAll();
        _deviceInstances.Clear();
        _deviceNames.Clear();

        try
        {
            _directInput ??= new DirectInput();
            // Every game controller (joysticks, gamepads, yokes, throttles, pedals), not just one device type.
            // Identical devices are numbered in InstanceGuid order rather than enumeration order: the GUID of a
            // device stays the same on a PC, while the enumeration order may change between sessions, which would
            // let "Name (2)" swap devices.
            _deviceInstances.AddRange(_directInput.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly)
                .OrderBy(device => device.ProductName ?? device.InstanceName, StringComparer.Ordinal)
                .ThenBy(device => device.InstanceGuid));

            foreach (var device in _deviceInstances)
            {
                var baseName = device.ProductName ?? device.InstanceName;
                var name = baseName;
                for (var number = 2; _deviceNames.Contains(name); number++)
                {
                    name = $"{baseName} ({number})";
                }

                _deviceNames.Add(name);
            }
        }
        catch (Exception ex)
        {
            _deviceInstances.Clear();
            _deviceNames.Clear();
            AppLogger.WriteLine($"Failed to enumerate game controllers: {ex.Message}");
        }

        AcquireDevices(devicesToAcquire);
    }

    /// <summary>
    /// Releases every device, then acquires those of <paramref name="deviceNames"/> that are attached. A device
    /// that isn't attached is just skipped (logged), so its axes aren't recorded rather than read as zero.
    /// </summary>
    public void AcquireDevices(IEnumerable<string> deviceNames)
    {
        ReleaseAll();

        foreach (var deviceName in deviceNames.Distinct())
        {
            var index = _deviceNames.IndexOf(deviceName);
            if (index < 0)
            {
                AppLogger.WriteLine($"Game controller '{deviceName}' is not attached; its axes won't be recorded.");
                continue;
            }

            Joystick? device = null;
            try
            {
                _directInput ??= new DirectInput();
                device = new Joystick(_directInput, _deviceInstances[index].InstanceGuid);
                device.Acquire();
                _acquired[deviceName] = device;
            }
            catch (Exception ex)
            {
                device?.Dispose();
                AppLogger.WriteLine($"Failed to acquire game controller '{deviceName}': {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Polls each acquired device once and writes each requested axis, as percent of full deflection, into
    /// <paramref name="values"/> under its <see cref="JoystickAxisRef.RecordKey"/>. Raw 0..65535 maps to -100..+100
    /// for every axis, keeping DirectInput's own direction (no inversion; a plot line inverts in its formula,
    /// e.g. "-x1"). Axes of devices that aren't acquired, or whose read failed, get no value at this point.
    /// </summary>
    public void ReadAxes(IReadOnlyCollection<JoystickAxisRef> axes, IDictionary<string, double> values)
    {
        if (axes.Count == 0 || _acquired.Count == 0)
        {
            return;
        }

        _tickStates.Clear();
        foreach (var axis in axes)
        {
            if (!_acquired.TryGetValue(axis.Device, out var device))
            {
                continue;
            }

            if (!_tickStates.TryGetValue(axis.Device, out var state))
            {
                state = TryReadState(axis.Device, device);
                _tickStates[axis.Device] = state;
            }

            if (state is not null)
            {
                values[axis.RecordKey] = ToPercent(RawValue(state, axis.Axis));
            }
        }
    }

    /// <summary>
    /// Reads a device's state; null (no value rather than a made-up centered one) if it fails. A device that failed
    /// (e.g. unplugged) is only retried — re-acquired, then polled — about once a second, so a lost device doesn't
    /// throw on every frame, and a re-plugged one is picked up again within a second, mid-recording.
    /// </summary>
    private JoystickState? TryReadState(string deviceName, Joystick device)
    {
        var lost = _lostDevicesRetryUtc.TryGetValue(deviceName, out var retryUtc);
        if (lost && DateTime.UtcNow < retryUtc)
        {
            return null;
        }

        try
        {
            if (lost)
            {
                device.Acquire();
            }

            device.Poll();
            var state = device.GetCurrentState();
            if (lost)
            {
                _lostDevicesRetryUtc.Remove(deviceName);
                AppLogger.WriteLine($"Game controller '{deviceName}' is readable again.");
            }

            return state;
        }
        catch (Exception ex)
        {
            if (!lost)
            {
                AppLogger.WriteLine($"Game controller '{deviceName}' can't be read ({ex.Message}); retrying about once a second.");
            }

            _lostDevicesRetryUtc[deviceName] = DateTime.UtcNow + LostDeviceRetryInterval;
            return null;
        }
    }

    /// <summary>
    /// Axes present on the attached device with this name (empty if it isn't attached). Uses the device
    /// directly when it's acquired, otherwise opens it briefly just to enumerate its objects.
    /// </summary>
    public IReadOnlyList<JoystickAxis> GetAvailableAxes(string? deviceName)
    {
        var index = deviceName is null ? -1 : _deviceNames.IndexOf(deviceName);
        if (index < 0)
        {
            return [];
        }

        Joystick? temporary = null;
        try
        {
            var device = _acquired.TryGetValue(deviceName!, out var acquired)
                ? acquired
                : temporary = new Joystick(_directInput ??= new DirectInput(), _deviceInstances[index].InstanceGuid);

            var axes = new List<JoystickAxis>();
            var sliderCount = 0;
            foreach (var deviceObject in device.GetObjects(DeviceObjectTypeFlags.AbsoluteAxis))
            {
                JoystickAxis? axis =
                    deviceObject.ObjectType == ObjectGuid.XAxis ? JoystickAxis.X
                    : deviceObject.ObjectType == ObjectGuid.YAxis ? JoystickAxis.Y
                    : deviceObject.ObjectType == ObjectGuid.ZAxis ? JoystickAxis.Z
                    : deviceObject.ObjectType == ObjectGuid.RxAxis ? JoystickAxis.RotationX
                    : deviceObject.ObjectType == ObjectGuid.RyAxis ? JoystickAxis.RotationY
                    : deviceObject.ObjectType == ObjectGuid.RzAxis ? JoystickAxis.RotationZ
                    : deviceObject.ObjectType == ObjectGuid.Slider ? (sliderCount++ == 0 ? JoystickAxis.Slider1 : JoystickAxis.Slider2)
                    : null;

                if (axis is not null && !axes.Contains(axis.Value))
                {
                    axes.Add(axis.Value);
                }
            }

            axes.Sort();
            return axes;
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Failed to enumerate axes of game controller '{deviceName}': {ex.Message}");
            return [];
        }
        finally
        {
            temporary?.Dispose();
        }
    }

    private static double ToPercent(int raw) => (raw / 65535.0) * 200.0 - 100.0;

    private static int RawValue(JoystickState state, JoystickAxis axis) => axis switch
    {
        JoystickAxis.X => state.X,
        JoystickAxis.Y => state.Y,
        JoystickAxis.Z => state.Z,
        JoystickAxis.RotationX => state.RotationX,
        JoystickAxis.RotationY => state.RotationY,
        JoystickAxis.RotationZ => state.RotationZ,
        JoystickAxis.Slider1 => state.Sliders.Length > 0 ? state.Sliders[0] : 0,
        JoystickAxis.Slider2 => state.Sliders.Length > 1 ? state.Sliders[1] : 0,
        _ => 0,
    };

    private void ReleaseAll()
    {
        foreach (var device in _acquired.Values)
        {
            try
            {
                device.Unacquire();
                device.Dispose();
            }
            catch
            {
                // Device may already be gone (unplugged); nothing more to release.
            }
        }

        _acquired.Clear();
        _lostDevicesRetryUtc.Clear();
    }

    public void Dispose()
    {
        ReleaseAll();
        _directInput?.Dispose();
        _directInput = null;
    }
}
