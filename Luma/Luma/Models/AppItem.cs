using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace Luma.Models;

public sealed class AppItem : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private string _path = string.Empty;
    private string _aliases = string.Empty;
    private string _arguments = string.Empty;
    private int _launchCount;
    private ImageSource? _iconImage;
    private bool _isSelected;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name
    {
        get => _name;
        set
        {
            if (_name != value)
            {
                _name = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(FallbackLetter));
            }
        }
    }

    public string Path
    {
        get => _path;
        set
        {
            if (_path != value)
            {
                _path = value;
                OnPropertyChanged();
            }
        }
    }

    public string Aliases
    {
        get => _aliases;
        set
        {
            if (_aliases != value)
            {
                _aliases = value;
                OnPropertyChanged();
            }
        }
    }

    public string Arguments
    {
        get => _arguments;
        set
        {
            if (_arguments != value)
            {
                _arguments = value;
                OnPropertyChanged();
            }
        }
    }

    public int LaunchCount
    {
        get => _launchCount;
        set
        {
            if (_launchCount != value)
            {
                _launchCount = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonIgnore]
    public ImageSource? IconImage
    {
        get => _iconImage;
        set
        {
            if (_iconImage != value)
            {
                _iconImage = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasIcon));
            }
        }
    }

    [JsonIgnore]
    public bool HasIcon => _iconImage is not null;

    [JsonIgnore]
    public string FallbackLetter => string.IsNullOrWhiteSpace(Name)
        ? "?"
        : Name.Trim()[0].ToString().ToUpperInvariant();

    [JsonIgnore]
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // Paths may be pasted with surrounding quotes; compare and launch them unquoted.
    public static string NormalizePath(string path) => path.Trim().Trim('"');

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
