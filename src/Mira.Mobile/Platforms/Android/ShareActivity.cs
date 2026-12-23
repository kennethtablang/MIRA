using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Provider;
using Android.Util;
using Android.Views;
using Android.Widget;
using Android.Window;
using Mira.Mobile.Core;
using Mira.Mobile.Hud;
using AColor = Android.Graphics.Color;
using AUri = Android.Net.Uri;
using Button = Android.Widget.Button;
using ProgressBar = Android.Widget.ProgressBar;

namespace Mira.Mobile.Platforms.Android;

/// <summary>
/// "Share › MIRA" from any app (FR-BKP-006). A small dialog copies the shared files into the queue while the sending
/// app's access grant is still valid, then closes with a toast. The upload then runs like any other, in the app or
/// through WorkManager, and shows in the progress notification. A dialog rather than an invisible activity, because
/// an invisible full-screen window would swallow touches and make a long copy look like a frozen phone.
/// </summary>
// Not NoHistory: switching apps mid-copy would finish the activity, and with it the sender's read grant.
[Activity(Name = "app.mira.mobile.ShareActivity", Label = "MIRA", Exported = true, ExcludeFromRecents = true,
    TaskAffinity = "", Theme = "@android:style/Theme.DeviceDefault.Dialog.NoActionBar",
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout |
                           ConfigChanges.SmallestScreenSize | ConfigChanges.Density | ConfigChanges.KeyboardHidden | ConfigChanges.Keyboard)]
[IntentFilter([Intent.ActionSend, Intent.ActionSendMultiple], Categories = [Intent.CategoryDefault],
    DataMimeTypes = ["image/*", "video/*", "audio/*", "application/*", "text/*"])]
public sealed class ShareActivity : Activity
{
    private static readonly AColor Cyan = AColor.ParseColor("#00E5FF");
    private static readonly AColor Text = AColor.ParseColor("#D8F6FF");
    private static readonly AColor Dim = AColor.ParseColor("#8CC7D3");

    private readonly CancellationTokenSource _cancel = new();
    private TextView? _title, _detail;
    private ProgressBar? _bar;
    private BackCallback? _back;
    private bool _finished;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var services = IPlatformApplication.Current?.Services;
        var sources = services is null ? [] : ReadShared(Intent);
        if (services is null || sources.Count == 0)
        {
            Done("There was nothing MIRA could back up in what was shared.");
            return;
        }

        SetFinishOnTouchOutside(false);
        BuildDialog(sources.Count);
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            _back = new BackCallback(_cancel.Cancel);
            OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(IOnBackInvokedDispatcher.PriorityDefault, _back);
        }

        // Created on the UI thread, so reports arrive on the UI thread.
        var progress = new Progress<ImportProgress>(ShowProgress);
        _ = Task.Run(async () =>
        {
            string message;
            try
            {
                var result = await services.GetRequiredService<FileImporter>().ImportAsync(sources, progress, _cancel.Token);
                var settings = services.GetRequiredService<AppSettings>();
                if (result.Added > 0 && settings.Connection is not null)
                {
                    // Manual: shared files upload even if automatic backup is off. Wi-Fi/charging limits still apply.
                    services.GetRequiredService<IBackupScheduler>().RunSoon(settings, manual: true);
                }

                message = (result.Added, result.Failed.Count) switch
                {
                    (0, _) when result.Cancelled => "Cancelled. Nothing was added to MIRA.",
                    (0, _) => sources.Count == 1 ? "MIRA couldn't read the shared file." : "MIRA couldn't read the shared files.",
                    (var added, _) when result.Cancelled => $"Cancelled. {Files(added)} had already been added to MIRA.",
                    (var added, 0) when settings.Connection is null =>
                        $"Added {Files(added)}. They'll upload once this phone is paired with a MIRA server.",
                    (var added, 0) => $"Added {Files(added)} to the MIRA backup queue.",
                    (var added, var failed) => $"Added {Files(added)} to the MIRA backup queue. {Files(failed)} couldn't be read.",
                };
            }
            catch (Exception)
            {
                message = "MIRA couldn't add the shared files.";
            }

            RunOnUiThread(() => Done(message));
        });
    }

    private void Done(string message)
    {
        if (_finished)
        {
            return;
        }

        _finished = true;
        Toast.MakeText(global::Android.App.Application.Context, message, ToastLength.Long)!.Show();
        Finish();
    }

#pragma warning disable CS0672, CS0618 // Android 12 and older; newer versions use the OnBackInvoked callback
    public override void OnBackPressed() => _cancel.Cancel();
#pragma warning restore CS0672, CS0618

    protected override void OnDestroy()
    {
        // The sender's read grant ends with this activity, so an unfinished copy can't continue anyway.
        _cancel.Cancel();
        if (_back is not null && OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            OnBackInvokedDispatcher.UnregisterOnBackInvokedCallback(_back);
        }

        base.OnDestroy();
    }

    private void ShowProgress(ImportProgress p)
    {
        if (_finished || _title is null || _detail is null || _bar is null)
        {
            return;
        }

        _title.Text = p.FileCount == 1 ? "Adding 1 file to MIRA" : $"Adding {p.FileNumber} of {p.FileCount} to MIRA";
        _detail.Text = p.SizeBytes > 0 ? $"{p.Name}\n{Format.Bytes(p.CopiedBytes)} of {Format.Bytes(p.SizeBytes)}" : $"{p.Name}\n{Format.Bytes(p.CopiedBytes)}";
        _bar.Indeterminate = p.SizeBytes <= 0;
        _bar.Progress = p.SizeBytes > 0 ? (int)Math.Clamp(p.CopiedBytes * 1000 / p.SizeBytes, 0, 1000) : 0;
    }

    /// <summary>A plain view in the HUD colours; this activity runs without MAUI so it opens instantly.</summary>
    private void BuildDialog(int count)
    {
        var density = Resources!.DisplayMetrics!.Density;
        int Dp(float value) => (int)(value * density);

        var frame = new GradientDrawable();
        frame.SetColor(AColor.ParseColor("#050C14"));
        frame.SetStroke(Dp(1), AColor.ParseColor("#6600E5FF"));
        Window?.SetBackgroundDrawable(frame);

        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.SetPadding(Dp(24), Dp(20), Dp(24), Dp(12));
        root.SetMinimumWidth(Dp(300));

        var eyebrow = new TextView(this) { Text = "MIRA · BACKUP" };
        eyebrow.SetTextColor(Cyan);
        eyebrow.SetTypeface(global::Android.Graphics.Typeface.Monospace, global::Android.Graphics.TypefaceStyle.Normal);
        eyebrow.SetTextSize(ComplexUnitType.Sp, 11);
        eyebrow.LetterSpacing = 0.15f;
        root.AddView(eyebrow);

        _title = new TextView(this) { Text = count == 1 ? "Adding 1 file to MIRA" : $"Adding {count} files to MIRA" };
        _title.SetTextColor(Text);
        _title.SetTextSize(ComplexUnitType.Sp, 18);
        _title.SetPadding(0, Dp(8), 0, Dp(4));
        root.AddView(_title);

        _detail = new TextView(this) { Text = "Opening…" };
        _detail.SetTextColor(Dim);
        _detail.SetTextSize(ComplexUnitType.Sp, 14);
        _detail.SetMaxLines(2);
        _detail.Ellipsize = global::Android.Text.TextUtils.TruncateAt.Middle;
        root.AddView(_detail);

        _bar = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal) { Max = 1000, Indeterminate = true };
        _bar.ProgressTintList = global::Android.Content.Res.ColorStateList.ValueOf(Cyan);
        _bar.IndeterminateTintList = global::Android.Content.Res.ColorStateList.ValueOf(Cyan);
        root.AddView(_bar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(16)) { TopMargin = Dp(14) });

        var cancel = new Button(this, null, global::Android.Resource.Attribute.BorderlessButtonStyle) { Text = "CANCEL" };
        cancel.SetTextColor(Cyan);
        cancel.Click += (_, _) => _cancel.Cancel();
        root.AddView(cancel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.End,
            TopMargin = Dp(8),
        });

        SetContentView(root);
    }

    private sealed class BackCallback(Action onBack) : Java.Lang.Object, IOnBackInvokedCallback
    {
        public void OnBackInvoked() => onBack();
    }

    private List<ImportSource> ReadShared(Intent? intent)
    {
        var uris = new List<AUri>();
        if (intent?.ClipData is { } clip)
        {
            for (var i = 0; i < clip.ItemCount; i++)
            {
                if (clip.GetItemAt(i)?.Uri is { } uri)
                {
                    uris.Add(uri);
                }
            }
        }

        if (uris.Count == 0 && intent is not null)
        {
#pragma warning disable CA1422, CS0618 // the typed overloads need API 33; these still work everywhere
            if (intent.Action == Intent.ActionSend && intent.GetParcelableExtra(Intent.ExtraStream) is AUri single)
            {
                uris.Add(single);
            }
            else if (intent.Action == Intent.ActionSendMultiple && intent.GetParcelableArrayListExtra(Intent.ExtraStream) is { } many)
            {
                uris.AddRange(many.OfType<AUri>());
            }
#pragma warning restore CA1422, CS0618
        }

        var resolver = ContentResolver!;
        var sources = new List<ImportSource>();
        foreach (var uri in uris.DistinctBy(u => u.ToString()))
        {
            // Only content:// shares from other apps. A file:// or MIRA-owned URI could point the app at its own
            // private files (the classic share-target confused-deputy bug), so those are refused.
            if (!IsForeignContentUri(uri))
            {
                continue;
            }

            var (name, size) = ContentFiles.Describe(resolver, uri);
            var mime = resolver.GetType(uri) ?? (intent?.Type is { } t && !t.Contains('*') ? t : null);
            sources.Add(new ImportSource(name ?? uri.LastPathSegment ?? "shared-file", mime, size,
                () => Task.FromResult(resolver.OpenInputStream(uri) ?? throw new FileNotFoundException(name))));
        }

        return sources;
    }

    /// <summary>
    /// True for a content:// URI served by another app's provider. Android accepts a user-id prefix in the authority
    /// ("content://0@app.mira.mobile.fileProvider/…") and still routes it to the named provider, so cross-user
    /// authorities are refused outright, and the provider is resolved to check which package actually owns it.
    /// </summary>
    private bool IsForeignContentUri(AUri uri)
    {
        if (uri.Scheme != ContentResolver.SchemeContent || uri.Authority is not { Length: > 0 } authority || authority.Contains('@'))
        {
            return false;
        }

        if (authority.StartsWith(PackageName!, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            // Null means the provider isn't visible to MIRA; opening it would fail anyway, and it can't be MIRA's own.
            var provider = PackageManager!.ResolveContentProvider(authority, 0);
            return provider?.PackageName != PackageName;
        }
        catch (Java.Lang.Exception)
        {
            return false;
        }
    }

    private static string Files(int count) => count == 1 ? "1 file" : $"{count:N0} files";
}
