using Android.App;
using Android.Content;
using Android.Provider;
using Mira.Mobile.Core;
using AUri = Android.Net.Uri;

namespace Mira.Mobile.Platforms.Android;

/// <summary>
/// "Add files" (FR-BKP-006) through the system document picker. Each picked file is read through the
/// ContentResolver with the grant the picker gives. MAUI's FilePicker can hand back a plain path such as
/// /storage/emulated/0/Download/report.pdf and open that instead, which Android 11+ refuses for anything but photos
/// and videos, so documents failed to import.
/// </summary>
public sealed class AndroidDocumentPicker : IDocumentPicker
{
    private const int RequestCode = 0x4D31; // any value unique within MainActivity
    private static TaskCompletionSource<Intent?>? _pending;

    public async Task<IReadOnlyList<ImportSource>> PickAsync()
    {
        var activity = Platform.CurrentActivity ?? throw new InvalidOperationException("MIRA isn't open on screen.");
        var request = new TaskCompletionSource<Intent?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _pending, request)?.TrySetResult(null);

        var intent = new Intent(Intent.ActionOpenDocument)
            .AddCategory(Intent.CategoryOpenable)
            .SetType("*/*")
            .PutExtra(Intent.ExtraAllowMultiple, true);
#pragma warning disable CA1422, CS0618 // the AndroidX result API needs registering before the activity starts
        activity.StartActivityForResult(intent, RequestCode);
#pragma warning restore CA1422, CS0618

        var data = await request.Task;
        return data is null ? [] : Sources(activity.ContentResolver!, data);
    }

    /// <summary>Called from <see cref="MainActivity"/>. Returns true when the result was the picker's.</summary>
    public static bool OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        if (requestCode != RequestCode)
        {
            return false;
        }

        Interlocked.Exchange(ref _pending, null)?.TrySetResult(resultCode == Result.Ok ? data : null);
        return true;
    }

    private static List<ImportSource> Sources(ContentResolver resolver, Intent data)
    {
        var uris = new List<AUri>();
        if (data.ClipData is { } clip)
        {
            for (var i = 0; i < clip.ItemCount; i++)
            {
                if (clip.GetItemAt(i)?.Uri is { } uri)
                {
                    uris.Add(uri);
                }
            }
        }

        if (uris.Count == 0 && data.Data is { } single)
        {
            uris.Add(single);
        }

        return uris.DistinctBy(u => u.ToString())
            .Select(uri =>
            {
                var (name, size) = ContentFiles.Describe(resolver, uri);
                return new ImportSource(name ?? uri.LastPathSegment ?? "file", resolver.GetType(uri), size,
                    () => Task.FromResult(resolver.OpenInputStream(uri) ?? throw new FileNotFoundException(name)));
            })
            .ToList();
    }
}

/// <summary>Helpers for content:// files handed to MIRA by the picker or the share sheet.</summary>
internal static class ContentFiles
{
    /// <summary>Display name and size as the providing app reports them; either may be missing.</summary>
    public static (string? Name, long? Size) Describe(ContentResolver resolver, AUri uri)
    {
        try
        {
            using var cursor = resolver.Query(uri, [IOpenableColumns.DisplayName, IOpenableColumns.Size], null, null, null);
            if (cursor is null || !cursor.MoveToFirst())
            {
                return (null, null);
            }

            var nameIndex = cursor.GetColumnIndex(IOpenableColumns.DisplayName);
            var sizeIndex = cursor.GetColumnIndex(IOpenableColumns.Size);
            return (nameIndex >= 0 && !cursor.IsNull(nameIndex) ? cursor.GetString(nameIndex) : null,
                sizeIndex >= 0 && !cursor.IsNull(sizeIndex) ? cursor.GetLong(sizeIndex) : null);
        }
        catch (Java.Lang.Exception)
        {
            return (null, null); // some providers reject the query but still allow reading
        }
    }
}
