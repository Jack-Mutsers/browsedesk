using System.ComponentModel;

namespace BrowseDesk.App.Views;

/// <summary>One type of output in the Outputs panel's dropdown, with what is chosen there ("2 speakers ticked").</summary>
public sealed class OutputTypeItem(string key, string label) : INotifyPropertyChanged
{
    public const string Google = "google";

    public const string ThisPc = "this-pc";

    private string summary = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Key { get; } = key;

    public string Label { get; } = label;

    public string Summary
    {
        get => summary;
        set
        {
            if (summary != value)
            {
                summary = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary)));
            }
        }
    }
}
