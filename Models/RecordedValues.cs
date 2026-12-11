using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace LandingRecorder.Models;

/// <summary>
/// The variable names of one recording mapped to slots (case-insensitive), shared by all its points so each point
/// only stores an array of numbers (<see cref="RecordedValues"/>) instead of its own dictionary. Append-only: a
/// name never changes slot, so points made before a name was added simply don't have it.
/// </summary>
public sealed class RecordedValueLayout
{
    private readonly Dictionary<string, int> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _names = [];

    public RecordedValueLayout(IEnumerable<string>? names = null)
    {
        foreach (var name in names ?? [])
        {
            SlotOf(name);
        }
    }

    public int Count => _names.Count;

    public string NameAt(int slot) => _names[slot];

    public bool TryGetSlot(string name, out int slot) => _slots.TryGetValue(name, out slot);

    /// <summary>The slot of <paramref name="name"/>, adding it if it's new.</summary>
    public int SlotOf(string name)
    {
        if (!_slots.TryGetValue(name, out var slot))
        {
            slot = _names.Count;
            _slots[name] = slot;
            _names.Add(name);
        }

        return slot;
    }
}

/// <summary>
/// One point's raw values in a compact form: a number per slot of the recording's <see cref="RecordedValueLayout"/>,
/// NaN where the variable had no value at that moment (it then isn't listed, just as a missing key in a dictionary).
/// About a third of the memory of a dictionary per point, which matters for recordings without a length limit.
/// Serializes to JSON exactly like a dictionary (declared as <see cref="IReadOnlyDictionary{TKey,TValue}"/> in
/// <see cref="DataPoint"/>), so the file format is unchanged.
/// </summary>
public sealed class RecordedValues : IReadOnlyDictionary<string, double>
{
    private readonly RecordedValueLayout _layout;
    private readonly double[] _values;

    private RecordedValues(RecordedValueLayout layout, double[] values)
    {
        _layout = layout;
        _values = values;
    }

    /// <summary>Packs <paramref name="values"/> into <paramref name="layout"/> (adding any new names to it).</summary>
    public static RecordedValues From(RecordedValueLayout layout, IEnumerable<KeyValuePair<string, double>> values)
    {
        var pairs = values.ToList();
        foreach (var (name, _) in pairs)
        {
            layout.SlotOf(name);
        }

        var array = new double[layout.Count];
        Array.Fill(array, double.NaN);
        foreach (var (name, value) in pairs)
        {
            array[layout.SlotOf(name)] = value;
        }

        return new RecordedValues(layout, array);
    }

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out double value)
    {
        if (_layout.TryGetSlot(key, out var slot) && slot < _values.Length && !double.IsNaN(_values[slot]))
        {
            value = _values[slot];
            return true;
        }

        value = default;
        return false;
    }

    public double this[string key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);

    public bool ContainsKey(string key) => TryGetValue(key, out _);

    public IEnumerable<string> Keys => this.Select(pair => pair.Key);

    public IEnumerable<double> Values => this.Select(pair => pair.Value);

    public int Count => _values.Count(value => !double.IsNaN(value));

    public IEnumerator<KeyValuePair<string, double>> GetEnumerator()
    {
        for (var slot = 0; slot < _values.Length; slot++)
        {
            if (!double.IsNaN(_values[slot]))
            {
                yield return new KeyValuePair<string, double>(_layout.NameAt(slot), _values[slot]);
            }
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
