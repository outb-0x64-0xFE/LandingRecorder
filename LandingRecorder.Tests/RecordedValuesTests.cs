using System.Text.Json;
using LandingRecorder.Models;
using Xunit;

namespace LandingRecorder.Tests;

public class RecordedValuesTests
{
    [Fact]
    public void BehavesLikeACaseInsensitiveDictionaryOfThePresentValues()
    {
        var layout = new RecordedValueLayout(["PLANE PITCH DEGREES", "G FORCE", "JoyY@Stick"]);
        var values = RecordedValues.From(layout, new Dictionary<string, double> { ["plane pitch degrees"] = -2.5, ["JoyY@Stick"] = 40 });

        Assert.Equal(2, values.Count);
        Assert.Equal(-2.5, values["PLANE PITCH DEGREES"]);
        Assert.True(values.TryGetValue("joyy@stick", out var joy));
        Assert.Equal(40, joy);
        Assert.False(values.ContainsKey("G FORCE"));   // in the layout, but no value at this point
        Assert.False(values.ContainsKey("UNKNOWN"));   // not in the layout at all
        Assert.Throws<KeyNotFoundException>(() => values["G FORCE"]);
        Assert.Equal(["PLANE PITCH DEGREES", "JoyY@Stick"], values.Keys);
        Assert.Equal([-2.5, 40], values.Values);
    }

    [Fact]
    public void NewNamesAreAppendedToTheSharedLayout()
    {
        var layout = new RecordedValueLayout(["A"]);
        var early = RecordedValues.From(layout, new Dictionary<string, double> { ["A"] = 1 });
        var late = RecordedValues.From(layout, new Dictionary<string, double> { ["A"] = 2, ["B"] = 3 });

        Assert.Equal(2, layout.Count);
        Assert.Equal(1, layout.SlotOf("b"));
        Assert.Equal(3, late["B"]);
        // A point made before "B" existed simply doesn't have it.
        Assert.False(early.ContainsKey("B"));
        Assert.Single(early);
    }

    [Fact]
    public void SerializesExactlyLikeADictionary()
    {
        var layout = new RecordedValueLayout(["X", "Y", "Z"]);
        var point = new DataPoint(1.5, RecordedValues.From(layout, new Dictionary<string, double> { ["X"] = 1, ["Z"] = 3 }));
        var plain = new DataPoint(1.5, new Dictionary<string, double> { ["X"] = 1, ["Z"] = 3 });

        Assert.Equal(JsonSerializer.Serialize(plain), JsonSerializer.Serialize(point));
        Assert.Contains("\"Values\":{\"X\":1,\"Z\":3}", JsonSerializer.Serialize(point));
    }

    [Fact]
    public void LoadedRecordingsUseTheCompactForm()
    {
        var path = Path.Combine(Path.GetTempPath(), $"recording-test-{Guid.NewGuid():N}.json");
        try
        {
            new Recording(
                new Dictionary<string, string> { ["G FORCE"] = "GForce" },
                [
                    new DataPoint(0, new Dictionary<string, double> { ["G FORCE"] = 1 }),
                    new DataPoint(0.1, new Dictionary<string, double> { ["Extra"] = 7 }), // not in the header
                ]).Save(path);

            var loaded = Recording.Load(path);
            Assert.All(loaded.Points, point => Assert.IsType<RecordedValues>(point.Values));
            Assert.Equal(1, loaded.Points[0].Values["g force"]);
            Assert.Equal(7, loaded.Points[1].Values["EXTRA"]);
            Assert.False(loaded.Points[1].Values.ContainsKey("G FORCE"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
