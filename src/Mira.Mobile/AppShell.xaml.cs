using Mira.Mobile.Pages;

namespace Mira.Mobile;

public partial class AppShell : Shell
{
    public AppShell()
    {
        InitializeComponent();
        Routing.RegisterRoute("pair", typeof(PairPage));
    }
}
