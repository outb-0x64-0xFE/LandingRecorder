using System.Collections.ObjectModel;
using System.Windows.Input;
using LandingRecorder.Models;
using LandingRecorder.Mvvm;

namespace LandingRecorder.ViewModels;

/// <summary>
/// Editable list of plot lines (add/remove/reorder, the selected line's editor), shared by the Settings window
/// (the default plot lines in settings.json) and the recording plot lines window (the lines stored in a
/// recording). <see cref="VariableCatalog"/> decides which devices/axes the joystick pickers offer: attached
/// game controllers for the defaults, the recorded ones for a recording.
/// </summary>
public sealed class PlotLinesEditorViewModel : ObservableObject
{
    private readonly VariableCatalog _catalog;
    private PlotLineEditorViewModel? _selectedPlotLine;

    public PlotLinesEditorViewModel(IEnumerable<PlotLineSettings> lines, VariableCatalog catalog)
    {
        _catalog = catalog;
        ReplaceLines(lines);

        AddPlotLineCommand = new RelayCommand(() =>
        {
            var line = new PlotLineEditorViewModel(new PlotLineSettings
            {
                Name = $"Line {PlotLines.Count + 1}",
                ShortName = $"L{PlotLines.Count + 1}",
                Variables = [new PlotVariable()],
            }, _catalog);
            AddPlotLineEditor(line);
            SelectedPlotLine = line;
            OnChanged();
        });
        RemovePlotLineCommand = new RelayCommand(RemoveSelectedPlotLine, () => SelectedPlotLine is not null);
        MovePlotLineUpCommand = new RelayCommand(() => MoveSelectedPlotLine(-1), () => SelectedPlotLine is not null && PlotLines.IndexOf(SelectedPlotLine) > 0);
        MovePlotLineDownCommand = new RelayCommand(() => MoveSelectedPlotLine(1), () => SelectedPlotLine is not null && PlotLines.IndexOf(SelectedPlotLine) < PlotLines.Count - 1);
    }

    /// <summary>Raised on any edit, so the owner can re-validate.</summary>
    public event EventHandler? Changed;

    public ObservableCollection<PlotLineEditorViewModel> PlotLines { get; } = [];

    public PlotLineEditorViewModel? SelectedPlotLine
    {
        get => _selectedPlotLine;
        set
        {
            if (SetProperty(ref _selectedPlotLine, value))
            {
                OnPropertyChanged(nameof(HasSelectedPlotLine));
            }
        }
    }

    public bool HasSelectedPlotLine => SelectedPlotLine is not null;

    public ICommand AddPlotLineCommand { get; }

    public ICommand RemovePlotLineCommand { get; }

    public ICommand MovePlotLineUpCommand { get; }

    public ICommand MovePlotLineDownCommand { get; }

    /// <summary>Replaces every line with editors for <paramref name="lines"/> (e.g. "Use default plot lines").</summary>
    public void ReplaceLines(IEnumerable<PlotLineSettings> lines)
    {
        PlotLines.Clear();
        foreach (var line in lines)
        {
            AddPlotLineEditor(new PlotLineEditorViewModel(line, _catalog));
        }

        SelectedPlotLine = PlotLines.FirstOrDefault();
        OnChanged();
    }

    /// <summary>Updates every variable row's device/axis pickers after the catalog was refreshed.</summary>
    public void RefreshDevices()
    {
        foreach (var variable in PlotLines.SelectMany(line => line.Variables))
        {
            variable.RefreshDevices();
        }
    }

    /// <summary>First problem with the lines, or null if they're valid.</summary>
    public string? Validate()
    {
        // Each simvar is requested from SimConnect (and recorded) once, so it can only have one units string.
        var unitsByName = new Dictionary<string, (string Units, string LineName)>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in PlotLines)
        {
            if (line.Validate() is string lineError)
            {
                return $"Plot line '{line.Name}': {lineError}";
            }

            foreach (var variable in line.Variables.Where(variable => variable.IsSimVar))
            {
                var name = variable.Name.Trim();
                var units = variable.Units.Trim();

                if (unitsByName.TryGetValue(name, out var existing) && !string.Equals(existing.Units, units, StringComparison.OrdinalIgnoreCase))
                {
                    return $"'{name}' is used with units '{existing.Units}' in '{existing.LineName}' and '{units}' in '{line.Name}'; use the same units.";
                }

                unitsByName[name] = (units, line.Name);
            }
        }

        return null;
    }

    /// <summary>Only valid after <see cref="Validate"/> returned null.</summary>
    public IReadOnlyList<PlotLineSettings> ToSettings() => PlotLines.Select(line => line.ToSettings()).ToList();

    private void AddPlotLineEditor(PlotLineEditorViewModel line)
    {
        line.Changed += (_, _) => OnChanged();
        PlotLines.Add(line);
    }

    private void RemoveSelectedPlotLine()
    {
        if (SelectedPlotLine is not { } line)
        {
            return;
        }

        var index = PlotLines.IndexOf(line);
        PlotLines.Remove(line);
        SelectedPlotLine = PlotLines.Count == 0 ? null : PlotLines[Math.Min(index, PlotLines.Count - 1)];
        OnChanged();
    }

    private void MoveSelectedPlotLine(int offset)
    {
        if (SelectedPlotLine is not { } line)
        {
            return;
        }

        var index = PlotLines.IndexOf(line);
        var newIndex = index + offset;
        if (newIndex < 0 || newIndex >= PlotLines.Count)
        {
            return;
        }

        PlotLines.Move(index, newIndex);
        SelectedPlotLine = line;
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
