using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace Mira.Mobile;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout |
                           ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window?.SetStatusBarColor(Android.Graphics.Color.ParseColor("#03070D"));
        Window?.SetNavigationBarColor(Android.Graphics.Color.ParseColor("#050C14"));
    }

#pragma warning disable CA1422, CS0618, CS0672 // pairs with StartActivityForResult in AndroidDocumentPicker
    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        Platforms.Android.AndroidDocumentPicker.OnActivityResult(requestCode, resultCode, data);
    }
#pragma warning restore CA1422, CS0618, CS0672
}
