using System.ComponentModel;

namespace BrowseDesk.App.Views;

/// <summary>One choice under "On this PC" in the Outputs panel: silent, this PC, or an output such as a Bluetooth speaker.</summary>
public sealed class LocalChoice(string id, string label, string? detail, string? hint) : INotifyPropertyChanged
{
    private bool isChecked;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>A <see cref="BrowseDesk.Core.Outputs.LocalTarget"/> value.</summary>
    public string Id { get; } = id;

    public string Label { get; } = label;

    public string? Detail { get; } = detail;

    public bool HasDetail => !string.IsNullOrEmpty(Detail);

    public string? Hint { get; } = hint;

    public bool IsChecked
    {
        get => isChecked;
        set
        {
            if (isChecked != value)
            {
                isChecked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
            }
        }
    }
}
