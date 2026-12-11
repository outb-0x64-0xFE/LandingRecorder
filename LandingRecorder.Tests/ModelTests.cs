using System.Text.Json;
using LandingRecorder.Formulas;
using LandingRecorder.Models;
using Xunit;

namespace LandingRecorder.Tests;

public class ModelTests
{
    [Fact]
    public void DefaultPlotLinesHaveValidFormulasAndRanges()
    {
        foreach (var line in AppSettings.DefaultPlotLines)
        {
            Assert.True(Formula.TryCompile(line.Formula, line.Variables.Count, out _, out var error), $"{line.Name}: {error}");
            Assert.True(line.Min < line.Max, line.Name);
            Assert.False(string.IsNullOrWhiteSpace(line.ShortName), line.Name);
        }
    }

    [Fact]
    public void RecordedSimVarsAndAxesAreUniqueAndSeparated()
    {
        var settings = new AppSettings
        {
            PlotLines =
            [
                new() { Name = "A", Variables = [PlotVariable.SimVar("G FORCE", "GForce"), PlotVariable.Joystick(JoystickAxis.Y, device: "Stick")] },
                new()
                {
                    Name = "B",
                    Variables =
                    [
                        PlotVariable.SimVar("g force", "GForce"), PlotVariable.SimVar("PLANE PITCH DEGREES", "degrees"),
                        PlotVariable.Joystick(JoystickAxis.Y, device: "Stick"), PlotVariable.Joystick(JoystickAxis.Z, device: "Throttle"),
                        PlotVariable.Joystick(JoystickAxis.X), // no device chosen: not recorded
                    ],
                },
            ],
        };

        Assert.Equal(["G FORCE", "PLANE PITCH DEGREES"], settings.GetRecordedSimVars().Select(variable => variable.Name).ToList());
        Assert.Equal([new JoystickAxisRef("Stick", JoystickAxis.Y), new JoystickAxisRef("Throttle", JoystickAxis.Z)], settings.GetRecordedJoystickAxes());
        Assert.Equal(["Stick", "Throttle"], settings.GetJoystickDevices());
    }

    [Theory]
    [InlineData(JoystickAxis.X, "JoyX")]
    [InlineData(JoystickAxis.Y, "JoyY")]      // matches the key in recordings made before axes were selectable
    [InlineData(JoystickAxis.RotationZ, "JoyRz")]
    [InlineData(JoystickAxis.Slider2, "JoySlider2")]
    public void JoystickAxesHaveStableRecordKeys(JoystickAxis axis, string expectedKey)
    {
        Assert.Equal(expectedKey, PlotVariable.Joystick(axis).RecordKey);
        Assert.Equal($"{expectedKey}@T.16000M", PlotVariable.Joystick(axis, device: "T.16000M").RecordKey);
        Assert.Equal($"{expectedKey}@T.16000M", new JoystickAxisRef("T.16000M", axis).RecordKey);
        // Recordings from before multiple devices are still matched through the legacy key.
        Assert.Equal(expectedKey, PlotVariable.Joystick(axis, device: "T.16000M").LegacyRecordKey);
    }

    [Fact]
    public void SimVarsHaveNoLegacyRecordKey()
    {
        Assert.Null(PlotVariable.SimVar("G FORCE", "GForce").LegacyRecordKey);
        Assert.Null(PlotVariable.SimVar("G FORCE", "GForce").AxisRef);
    }

    [Fact]
    public void LegacyJoystickNameMovesOntoVariablesWithoutDevice()
    {
        var json = """
            {
              "JoystickName": "Old Stick",
              "PlotLines": [
                { "Name": "A", "Variables": [ { "Source": "JoystickAxis", "Axis": "Y" }, { "Source": "JoystickAxis", "Axis": "Z", "Device": "Throttle" } ] },
                { "Name": "B", "Variables": [ { "Source": "SimVar", "Name": "G FORCE", "Units": "GForce" } ] }
              ]
            }
            """;

        var settings = JsonSerializer.Deserialize<AppSettings>(json)!.MigrateLegacyJoystick();

        Assert.Null(settings.JoystickName);
        Assert.Equal("Old Stick", settings.PlotLines[0].Variables[0].Device);
        Assert.Equal("Throttle", settings.PlotLines[0].Variables[1].Device);
        Assert.Null(settings.PlotLines[1].Variables[0].Device);
        Assert.DoesNotContain("JoystickName", JsonSerializer.Serialize(settings));
    }

    [Fact]
    public void SettingsWithoutLegacyJoystickNameAreNotChangedByMigration()
    {
        var settings = new AppSettings();
        Assert.Same(settings, settings.MigrateLegacyJoystick());
    }

    [Fact]
    public void PlotVariablesSerializeOnlyTheirSourceFields()
    {
        var simVarJson = JsonSerializer.Serialize(PlotVariable.SimVar("G FORCE", "GForce"));
        var percentAxisJson = JsonSerializer.Serialize(PlotVariable.Joystick(JoystickAxis.Y));
        var degreesAxisJson = JsonSerializer.Serialize(PlotVariable.Joystick(JoystickAxis.Y, AxisScale.Degrees, 30));

        Assert.Equal("""{"Source":"SimVar","Name":"G FORCE","Units":"GForce"}""", simVarJson);
        Assert.Equal("""{"Source":"JoystickAxis","Axis":"Y","Scale":"Percent"}""", percentAxisJson);
        Assert.Equal("""{"Source":"JoystickAxis","Axis":"Y","Scale":"Degrees","MaxDeflectionDeg":30}""", degreesAxisJson);
        Assert.Equal(PlotVariable.Joystick(JoystickAxis.Y, AxisScale.Degrees, 30), JsonSerializer.Deserialize<PlotVariable>(degreesAxisJson));

        var deviceAxisJson = JsonSerializer.Serialize(PlotVariable.Joystick(JoystickAxis.Z, device: "Throttle"));
        Assert.Equal("""{"Source":"JoystickAxis","Device":"Throttle","Axis":"Z","Scale":"Percent"}""", deviceAxisJson);
    }

    [Fact]
    public void DisplayFactorConvertsRecordedPercentForDegreeAxesOnly()
    {
        Assert.Equal(1.0, PlotVariable.SimVar("G FORCE", "GForce").DisplayFactor);
        Assert.Equal(1.0, PlotVariable.Joystick(JoystickAxis.X).DisplayFactor);
        Assert.Equal(0.25, PlotVariable.Joystick(JoystickAxis.X, AxisScale.Degrees, 25).DisplayFactor); // 100 % -> 25 deg
    }

    [Fact]
    public void SettingsWithoutPlotLinesFallBackToDefaults()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("""{ "AutoStartHeightFeet": 50 }""")!;
        Assert.Equal(50, settings.AutoStartHeightFeet);
        Assert.Equal(AppSettings.DefaultPlotLines.Count, settings.PlotLines.Count);
    }

    [Fact]
    public void NullsInAHandEditedSettingsFileAreRepaired()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("""{ "PlotLines": null, "SimProcessName": null }""")!.Normalized();
        Assert.Equal(AppSettings.DefaultPlotLines.Count, settings.PlotLines.Count);
        Assert.Equal(new AppSettings().SimProcessName, settings.SimProcessName);

        settings = JsonSerializer.Deserialize<AppSettings>(
            """{ "PlotLines": [ null, { "Name": null, "ShortName": null, "Color": null, "Variables": null, "Formula": null, "Unit": null } ] }""")!.Normalized();
        var line = Assert.Single(settings.PlotLines);
        Assert.Equal("", line.Name);
        Assert.Equal("", line.ShortName);
        Assert.Equal("#FFFFFF", line.Color);
        Assert.Empty(line.Variables);
        Assert.Equal("", line.Formula);
        Assert.Equal("", line.Unit);
        Assert.Empty(settings.GetRecordedSimVars());
    }

    [Theory]
    [InlineData(-1, 1, true)]
    [InlineData(1, 1, false)]
    [InlineData(2, 1, false)]
    [InlineData(double.NaN, 1, false)]
    [InlineData(0, double.PositiveInfinity, false)]
    public void PlotLineRangeValidity(double min, double max, bool valid)
    {
        Assert.Equal(valid, new PlotLineSettings { Min = min, Max = max }.HasValidRange);
    }

    [Fact]
    public void LoadedRecordingPlotLinesAreRepairedToo()
    {
        var path = Path.Combine(Path.GetTempPath(), $"recording-test-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """
                { "Variables": {}, "Points": [ { "TimeSeconds": 0, "Values": null } ],
                  "PlotLines": [ null, { "Name": "Bad", "Variables": null, "Min": 5, "Max": 1 } ] }
                """);

            var recording = Recording.Load(path);
            var line = Assert.Single(recording.PlotLines!);
            Assert.Empty(line.Variables);
            Assert.False(line.HasValidRange); // kept as is: shown as unavailable with the reason, not silently changed
            Assert.Empty(recording.Points[0].Values);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RecordingsFolderDefaultsToExecutableFolder()
    {
        Assert.Null(new AppSettings().RecordingsFolder);
        Assert.Equal(AppContext.BaseDirectory, new AppSettings().GetRecordingsFolder());
        Assert.Equal(AppContext.BaseDirectory, new AppSettings { RecordingsFolder = "  " }.GetRecordingsFolder());
        Assert.Equal(@"D:\Recordings", new AppSettings { RecordingsFolder = @"D:\Recordings" }.GetRecordingsFolder());
    }

    [Fact]
    public void SettingsRoundTripKeepsPlotLines()
    {
        var original = new AppSettings
        {
            PlotLines = [new() { Name = "Bank", ShortName = "Bank", Variables = [PlotVariable.SimVar("PLANE BANK DEGREES", "degrees")], ScaleMode = ScrollScaleMode.MinOnly }],
        };

        var json = JsonSerializer.Serialize(original);
        Assert.Contains("\"MinOnly\"", json); // enum stored by name
        var loaded = JsonSerializer.Deserialize<AppSettings>(json)!;

        var line = Assert.Single(loaded.PlotLines);
        Assert.Equal("Bank", line.Name);
        Assert.Equal(ScrollScaleMode.MinOnly, line.ScaleMode);
        Assert.Equal("PLANE BANK DEGREES", Assert.Single(line.Variables).Name);
    }

    [Fact]
    public void RecordingRoundTripsAndLooksUpNamesCaseInsensitively()
    {
        var path = Path.Combine(Path.GetTempPath(), $"recording-test-{Guid.NewGuid():N}.json");
        try
        {
            new Recording(
                new Dictionary<string, string> { ["G FORCE"] = "GForce" },
                [
                    new DataPoint(0.0, new Dictionary<string, double> { ["G FORCE"] = 1.0 }),
                    new DataPoint(0.1, new Dictionary<string, double> { ["G FORCE"] = 1.5 }, TouchdownSim: true),
                ]).Save(path);

            var json = File.ReadAllText(path);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(json, "TouchdownSim")); // only written when true

            var loaded = Recording.Load(path);
            Assert.Equal("GForce", loaded.Variables["g force"]);
            Assert.Equal(2, loaded.Points.Count);
            Assert.Equal(1.5, loaded.Points[1].Values["g force"]);
            Assert.False(loaded.Points[0].TouchdownSim);
            Assert.True(loaded.Points[1].TouchdownSim);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RecordingRoundTripsPositionsAndRunways()
    {
        var path = Path.Combine(Path.GetTempPath(), $"recording-test-{Guid.NewGuid():N}.json");
        try
        {
            var position = new PositionSample(47.1, 8.2, 161.5, -150, 30, 240, 14, 12.5, false);
            var runway = new RunwayInfo("LSZH", "16", "34", 47.4, 8.5, 154.2, 12139, 197, 0, 500);
            new Recording(
                new Dictionary<string, string>(),
                [
                    new DataPoint(0.0, new Dictionary<string, double>(), Position: position),
                    new DataPoint(0.1, new Dictionary<string, double>()),
                ],
                [runway]).Save(path);

            var loaded = Recording.Load(path);
            Assert.Equal(position, loaded.Points[0].Position);
            Assert.Null(loaded.Points[1].Position);
            Assert.Equal(runway, Assert.Single(loaded.Runways!));

            // Without runway data neither key is written.
            new Recording(new Dictionary<string, string>(), [new DataPoint(0.0, new Dictionary<string, double>())]).Save(path);
            var json = File.ReadAllText(path);
            Assert.DoesNotContain("Position", json);
            Assert.DoesNotContain("Runways", json);
            Assert.Null(Recording.Load(path).Runways);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RecordingRoundTripsItsPlotLines()
    {
        var path = Path.Combine(Path.GetTempPath(), $"recording-test-{Guid.NewGuid():N}.json");
        try
        {
            var lines = new List<PlotLineSettings>
            {
                new() { Name = "Throttle", ShortName = "Thr", Formula = "x1 / 2", Variables = [PlotVariable.Joystick(JoystickAxis.Z, AxisScale.Degrees, 30, "TWCS Throttle")] },
                new() { Name = "Pitch", ShortName = "P", Formula = "-x1", Variables = [PlotVariable.SimVar("PLANE PITCH DEGREES", "degrees")] },
            };
            new Recording(new Dictionary<string, string>(), [new DataPoint(0.0, new Dictionary<string, double>())], PlotLines: lines).Save(path);

            var loaded = Recording.Load(path).PlotLines!;
            Assert.Equal(2, loaded.Count);
            Assert.Equal(lines[0] with { Variables = [] }, loaded[0] with { Variables = [] });
            Assert.Equal(lines[0].Variables, loaded[0].Variables);
            Assert.Equal(lines[1].Variables, loaded[1].Variables);

            // A file without them (older format) loads with none, and none are written when there are none.
            new Recording(new Dictionary<string, string>(), [new DataPoint(0.0, new Dictionary<string, double>())]).Save(path);
            Assert.DoesNotContain("PlotLines", File.ReadAllText(path));
            Assert.Null(Recording.Load(path).PlotLines);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("JoyY@T.16000M", true, JoystickAxis.Y, "T.16000M")]
    [InlineData("JoySlider1@TWCS Throttle (2)", true, JoystickAxis.Slider1, "TWCS Throttle (2)")]
    [InlineData("JoyRz", true, JoystickAxis.RotationZ, null)]      // legacy key: no device
    [InlineData("joyy@Stick", true, JoystickAxis.Y, "Stick")]      // keys are matched case-insensitively
    [InlineData("PLANE PITCH DEGREES", false, JoystickAxis.X, null)]
    [InlineData("JoyY@", false, JoystickAxis.X, null)]
    [InlineData("JoyW@Stick", false, JoystickAxis.X, null)]
    public void JoystickRecordKeysParseBack(string key, bool isAxis, JoystickAxis expectedAxis, string? expectedDevice)
    {
        Assert.Equal(isAxis, PlotVariable.TryParseJoystickRecordKey(key, out var axis, out var device));
        if (isAxis)
        {
            Assert.Equal(expectedAxis, axis);
            Assert.Equal(expectedDevice, device);
        }
        else
        {
            Assert.Null(device);
        }
    }

    [Fact]
    public void JoystickRecordKeysRoundTrip()
    {
        foreach (var axis in Enum.GetValues<JoystickAxis>())
        {
            Assert.True(PlotVariable.TryParseJoystickRecordKey(new JoystickAxisRef("Stick", axis).RecordKey, out var parsedAxis, out var device));
            Assert.Equal((axis, "Stick"), (parsedAxis, device));
        }
    }

    [Fact]
    public void RunwaySituationSettingsDefaults()
    {
        var settings = new AppSettings();
        Assert.True(settings.RecordRunwaySituation);
        Assert.Equal(500, settings.AirportLookupMaxHeightFeet);
        Assert.Equal(AimingPointStandard.Auto, settings.AimingPointStandard);
        Assert.Contains("\"Fixed\"", System.Text.Json.JsonSerializer.Serialize(settings with { AimingPointStandard = AimingPointStandard.Fixed }));
    }

    [Fact]
    public void LoadingOldFormatRecordingFails()
    {
        var path = Path.Combine(Path.GetTempPath(), $"recording-test-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """[ { "TimeSeconds": 0, "Height": 100 } ]""");
            Assert.ThrowsAny<Exception>(() => Recording.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
