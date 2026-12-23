namespace Mira.Mobile.Hud;

/// <summary>A photo that can be pinched, double-tapped and dragged. The platform view is ZoomImageHandler's.</summary>
public sealed class ZoomImage : View
{
    public static readonly BindableProperty PathProperty = BindableProperty.Create(nameof(Path), typeof(string), typeof(ZoomImage));

    /// <summary>An image file on this phone.</summary>
    public string? Path { get => (string?)GetValue(PathProperty); set => SetValue(PathProperty, value); }

    /// <summary>A sideways fling while not zoomed in: +1 for the next photo, -1 for the previous one.</summary>
    public event Action<int>? Swiped;

    public event Action? Tapped;

    /// <summary>The file could not be shown.</summary>
    public event Action? Failed;

    public void SendSwiped(int direction) => Swiped?.Invoke(direction);

    public void SendTapped() => Tapped?.Invoke();

    public void SendFailed() => Failed?.Invoke();
}
