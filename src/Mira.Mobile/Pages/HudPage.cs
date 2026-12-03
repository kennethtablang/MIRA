using System.Runtime.CompilerServices;

namespace Mira.Mobile.Pages;

/// <summary>Base page: bindable properties on the page itself, and a coalesced refresh while the page is visible.</summary>
public abstract class HudPage : ContentPage
{
    private int _refreshQueued;
    private bool _visible;

    protected HudPage()
    {
        BindingContext = this;
    }

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(name);
        return true;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _visible = true;
        Subscribe();
        RequestRefresh();
    }

    protected override void OnDisappearing()
    {
        _visible = false;
        Unsubscribe();
        base.OnDisappearing();
    }

    protected abstract void Subscribe();

    protected abstract void Unsubscribe();

    protected abstract Task RefreshAsync();

    /// <summary>Thread-safe; many change events in a burst cause a single refresh on the UI thread.</summary>
    protected void RequestRefresh()
    {
        if (!_visible || Interlocked.Exchange(ref _refreshQueued, 1) == 1)
        {
            return;
        }

        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(150), async () =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            try
            {
                await RefreshAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Refresh failed: {ex}");
            }
        });
    }
}
