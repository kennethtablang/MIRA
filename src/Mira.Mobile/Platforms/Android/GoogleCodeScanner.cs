using Android.Gms.Common;
using Android.Gms.Tasks;
using Mira.Mobile.Core;
using Xamarin.Google.MLKit.Vision.Barcode.Common;
using Xamarin.Google.MLKit.Vision.CodeScanner;

namespace Mira.Mobile.Platforms.Android;

/// <summary>
/// QR scanning through Google's code scanner. Google Play services shows the camera UI, so MIRA needs no
/// camera permission. Devices without Play services can pair manually instead.
/// </summary>
public sealed class GoogleCodeScanner : IQrScanner
{
    public bool IsAvailable =>
        GoogleApiAvailability.Instance.IsGooglePlayServicesAvailable(global::Android.App.Application.Context) == ConnectionResult.Success;

    public Task<string?> ScanAsync()
    {
        var activity = Platform.CurrentActivity ?? throw new InvalidOperationException("No activity to scan from.");
        var options = new GmsBarcodeScannerOptions.Builder()
            .SetBarcodeFormats(Barcode.FormatQrCode, [])
            .EnableAutoZoom()
            .Build();
        var scanner = GmsBarcodeScanning.GetClient(activity, options);
        var result = new TaskCompletionSource<string?>();
        var listener = new Listener(result);
        scanner.StartScan()
            .AddOnSuccessListener(listener)
            .AddOnCanceledListener(listener)
            .AddOnFailureListener(listener);
        return result.Task;
    }

    private sealed class Listener(TaskCompletionSource<string?> result)
        : Java.Lang.Object, IOnSuccessListener, IOnCanceledListener, IOnFailureListener
    {
        public void OnSuccess(Java.Lang.Object? value) => result.TrySetResult((value as Barcode)?.RawValue);

        public void OnCanceled() => result.TrySetResult(null);

        public void OnFailure(Java.Lang.Exception e) => result.TrySetException(new InvalidOperationException(
            "The QR scanner isn't available on this phone right now. You can pair by typing the address and code instead.", e));
    }
}
